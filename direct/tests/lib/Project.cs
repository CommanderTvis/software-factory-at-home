// Разбор проектов из src/tests без MSBuild: свойства, файлы, ссылки и простые условия. Чего не понимает, то называет, а не угадывает.
#:include Store.cs

using System.Text.RegularExpressions;
using System.Xml.Linq;

/// <summary>Проект теста. Skip — почему его нельзя собрать.</summary>
internal sealed class Project
{
    public required string File { get; init; }
    public string Folder => Path.GetDirectoryName(File)!;
    public string Name => Path.GetRelativePath(Store.Tests, File);
    public Dictionary<string, string> Properties { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Sources { get; private set; } = [];
    public List<(string File, string Alias)> References { get; } = [];
    public List<string> Native { get; } = [];
    public string? Skip { get; private set; }
    /// <summary>Программа целиком, с кодом вне методов. Становится известно после сборки.</summary>
    public bool Whole { get; set; }

    public string this[string property] => Properties.GetValueOrDefault(property, "");
    public bool Is(string property) => this[property].Equals("true", StringComparison.OrdinalIgnoreCase);
    public string Assembly => this["AssemblyName"] is { Length: > 0 } name ? name : Path.GetFileNameWithoutExtension(File);

    private static readonly (string, string)[] s_given =
    [
        ("TargetOS", "linux"), ("TargetArchitecture", "x64"), ("TargetBits", "64"), ("RuntimeFlavor", "coreclr"), ("TestBuildMode", "nativeaot"), ("Configuration", "Release"),
        ("OS", "Unix"), ("TargetsWindows", "false"), ("CLRTestPriorityToBuild", "1"), ("TargetsMobile", "false"), ("MSBuildRuntimeType", "Core"), ("DefineConstants", "TRACE;XUNIT_PERF"),
        ("AllowUnsafeBlocks", "true"), ("BuildAsStandalone", "false"),
    ];

    /// <summary>Читает проект вместе с Directory.Build.* его папок. Общий для всех тестов не читается: он про сборку самого runtime.</summary>
    public static Project Load(string file)
    {
        var project = new Project { File = file };
        foreach (var (name, value) in s_given)
            project.Properties[name] = value;
        project.Properties["TestSourceDir"] = Store.Tests + "/";
        project.Properties["TestLibraryProjectPath"] = Path.Combine(Store.Tests, "Common/CoreCLRTestLibrary/CoreCLRTestLibrary.csproj");
        project.Properties["MSBuildProjectName"] = Path.GetFileNameWithoutExtension(file);
        project.Properties["MSBuildThisFileName"] = Path.GetFileNameWithoutExtension(file);
        project.Properties["Language"] = file.EndsWith(".ilproj", StringComparison.Ordinal) ? "IL" : "C#";
        var folders = new List<string>();
        for (var folder = Path.GetDirectoryName(file)!; folder.Length > Store.Tests.Length; folder = Path.GetDirectoryName(folder)!)
            folders.Add(folder);
        folders.Reverse();
        try
        {
            foreach (var folder in folders)
                project.Read(Path.Combine(folder, "Directory.Build.props"), optional: true, followImports: false);
            project.Read(file, optional: false, followImports: true);
            foreach (var folder in folders)
                project.Read(Path.Combine(folder, "Directory.Build.targets"), optional: true, followImports: false);
        }
        catch (Exception error) when (error is NotSupportedException or System.Xml.XmlException)
        {
            project.Skip = $"project not understood: {error.Message}";
        }
        project.Sources = [.. project.Sources.Distinct()];
        return project;
    }

    private void Read(string file, bool optional, bool followImports)
    {
        if (!System.IO.File.Exists(file))
        {
            if (optional)
                return;
            throw new NotSupportedException($"no file {Path.GetFileName(file)}");
        }
        var here = Path.GetDirectoryName(file)! + "/";
        Properties["MSBuildThisFileDirectory"] = here;
        foreach (var element in XDocument.Load(file).Root!.Elements())
        {
            if (element.Name.LocalName is "Target" or "UsingTask" || !Holds(element))
                continue;
            if (element.Name.LocalName == "Import" && followImports)
            {
                var path = element.Attribute("Project")!.Value;
                if (path.EndsWith("MergedTestRunner.targets", StringComparison.Ordinal))
                    continue;
                Read(Path.GetFullPath(Expand(path).Replace('\\', '/'), here), optional: false, followImports: true);
                Properties["MSBuildThisFileDirectory"] = here;
            }
            else if (element.Name.LocalName == "PropertyGroup")
            {
                foreach (var property in element.Elements().Where(Holds))
                    if (!property.Value.Contains("$(["))
                        Properties[property.Name.LocalName] = Expand(property.Value).Trim();
            }
            else if (element.Name.LocalName == "ItemGroup")
            {
                foreach (var item in element.Elements().Where(Holds))
                    Add(item, Path.GetDirectoryName(File)!);
            }
        }
    }

    private void Add(XElement item, string from)
    {
        var name = item.Name.LocalName;
        if (name is not ("Compile" or "ProjectReference" or "CMakeProjectReference" or "PackageReference" or "EmbeddedResource" or "Reference"))
            return;
        var remove = item.Attribute("Remove") is not null;
        var except = (item.Attribute("Exclude")?.Value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(e => Path.GetFullPath(Expand(e).Replace('\\', '/'), from)).ToArray();
        foreach (var part in (item.Attribute("Include") ?? item.Attribute("Remove"))?.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [])
        {
            var path = Expand(part).Replace('\\', '/');
            switch (name)
            {
                case "Compile":
                    foreach (var found in Glob(Path.GetFullPath(path, from)).Where(f => !except.Contains(f)))
                        if (remove)
                            Sources.Remove(found);
                        else
                            Sources.Add(found);
                    break;
                case "ProjectReference" when item.Attribute("OutputItemType")?.Value == "Analyzer" || item.Elements().Any(e => e.Name.LocalName == "OutputItemType"):
                    throw new NotSupportedException("source generator of its own");
                case "ProjectReference" when (item.Attribute("ReferenceOutputAssembly") ?? null)?.Value == "false":
                    break;
                case "ProjectReference":
                    References.Add((Path.GetFullPath(path, from), item.Attribute("Aliases")?.Value ?? item.Elements().FirstOrDefault(e => e.Name.LocalName == "Aliases")?.Value ?? ""));
                    break;
                case "CMakeProjectReference":
                    Native.Add(Path.GetFullPath(path, from));
                    break;
                case "EmbeddedResource":
                case "PackageReference" when path.StartsWith("xunit", StringComparison.OrdinalIgnoreCase):
                    break;
                default:
                    throw new NotSupportedException(name);
            }
        }
    }

    private static IEnumerable<string> Glob(string path)
    {
        if (!path.Contains('*'))
            return System.IO.File.Exists(path) ? [path] : throw new NotSupportedException($"no source {Path.GetFileName(path)}");
        var fixedPart = path[..path.IndexOf('*')];
        var folder = fixedPart[..fixedPart.LastIndexOf('/')];
        if (!Directory.Exists(folder))
            return [];
        var pattern = new Regex("^" + Regex.Escape(path).Replace(@"\*\*/", "(.*/)?").Replace(@"\*", "[^/]*") + "$");
        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(f => pattern.IsMatch(f)).Order(StringComparer.Ordinal);
    }

    private string Expand(string text)
    {
        if (text.Contains("$([") || text.Contains("@(") || text.Contains("%("))
            throw new NotSupportedException("MSBuild function in an item");
        return Regex.Replace(text, @"\$\(([A-Za-z_][\w]*)\)", match => this[match.Groups[1].Value]);
    }

    private bool Holds(XElement element) => element.Attribute("Condition") is not { } condition || new Condition(condition.Value, this).Value();

    /// <summary>Сравнения, and, or, ! и скобки. Вызов функции — отказ.</summary>
    private sealed class Condition(string text, Project project)
    {
        private readonly string[] tokens = [.. Regex.Matches(text, @"'[^']*'|==|!=|\(|\)|!|\$\([^)]*\)|[\w.]+|\S").Select(m => m.Value)];
        private int at;

        public bool Value()
        {
            if (text.Contains("$([") || text.Contains("@(") || text.Contains(".StartsWith") || text.Contains(".Contains") || text.Contains("Exists"))
                return Unknown();
            var value = Or();
            return at == tokens.Length ? value : throw new NotSupportedException($"condition {text}");
        }

        // Такие условия стоят только у правил сборки самого runtime. Если от них зависит тест, он не соберётся и попадёт в список отказов.
        private static bool Unknown() => false;

        private bool Next(string token)
        {
            if (at < tokens.Length && tokens[at].Equals(token, StringComparison.OrdinalIgnoreCase))
            {
                at++;
                return true;
            }
            return false;
        }

        private bool Or()
        {
            var value = And();
            while (Next("or"))
                value |= And();
            return value;
        }

        private bool And()
        {
            var value = Term();
            while (Next("and"))
                value &= Term();
            return value;
        }

        private bool Term()
        {
            if (Next("!"))
                return !Term();
            if (Next("("))
            {
                var value = Or();
                return Next(")") ? value : throw new NotSupportedException($"condition {text}");
            }
            var left = Operand();
            if (Next("=="))
                return left.Equals(Operand(), StringComparison.OrdinalIgnoreCase);
            if (Next("!="))
                return !left.Equals(Operand(), StringComparison.OrdinalIgnoreCase);
            return left.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        private string Operand() => at < tokens.Length ? project.Expand(tokens[at++].Trim('\'')) : throw new NotSupportedException($"condition {text}");
    }
}
