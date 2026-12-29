using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Build.Construction;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Execution;

namespace Sfah.Worker;

/// <summary>Элемент MSBuild, который добавляет или убирает файлы. Свойства уже раскрыты.</summary>
/// <remarks><c>@Тип</c> вместо маски — все файлы другого типа, <c>?Тип</c> — их преобразование, которое заранее не посчитать.</remarks>
internal sealed record ItemOperation(string Type, bool Sdk, string[] Include, string[] Exclude, string[] Remove);

/// <summary>От чего зависит план одного проекта. По этой записи план обновляется без MSBuild или только для затронутых проектов.</summary>
internal sealed record ProjectInputs
{
    /// <summary>Импортированные файлы, кроме тех, что пришли с SDK.</summary>
    public string[] Imports { get; init; } = [];

    public ItemOperation[] Items { get; init; } = [];

    /// <summary>Маски файлов, которые цели раскрывают во время сборки.</summary>
    public string[] TargetGlobs { get; init; } = [];

    /// <summary>Пути, существование которых проверяют условия.</summary>
    public string[] Watched { get; init; } = [];

    /// <summary>Имена файлов, которые MSBuild ищет вверх от проекта.</summary>
    public string[] NamesAbove { get; init; } = [];

    /// <summary>Файлы, содержимое которых читают сами проектные файлы.</summary>
    public string[] Reads { get; init; } = [];

    /// <summary>Какими из списков Compile, None и Content пользуются проектные файлы не из SDK.</summary>
    public string[] Mentioned { get; init; } = [];

    /// <summary>Почему набор файлов нельзя посчитать без MSBuild.</summary>
    public string? Uncertain { get; init; }

    public string[] ProjectReferences { get; init; } = [];

    /// <summary>Сборки, которые ждёт проект от других проектов.</summary>
    public string[] References { get; init; } = [];

    /// <summary>Папка obj проекта.</summary>
    public string Intermediate { get; init; } = "";

    /// <summary>Хеш всего, что видят в проекте зависимые от него: выходы, ссылки и описание для NuGet.</summary>
    public string Export { get; init; } = "";
}

[JsonSerializable(typeof(ProjectInputs))]
internal sealed partial class InputsJson : JsonSerializerContext;

/// <summary>
/// Задача MSBuild. Выполняется внутри него, пока он планирует проект, и записывает, как этот проект выбирает файлы.
/// </summary>
public sealed partial class CollectInputs : Microsoft.Build.Utilities.Task
{
    // Знак вместо «@» в @(…): ExpandString раскрыл бы и сами списки файлов.
    private const char ListMark = '\u0001';

    [Microsoft.Build.Framework.Required]
    public string Project { get; set; } = "";

    [Microsoft.Build.Framework.Required]
    public string Output { get; set; } = "";

    /// <summary>Папка dotnet: файлы оттуда меняются только вместе с SDK.</summary>
    [Microsoft.Build.Framework.Required]
    public string DotnetRoot { get; set; } = "";

    public override bool Execute()
    {
        ProjectInputs inputs;
        try
        {
            inputs = new Collector(Evaluate(), Path.TrimEndingDirectorySeparator(Path.GetFullPath(DotnetRoot)) + Path.DirectorySeparatorChar).Collect();
        }
        catch (Exception e)
        {
            // Без этой записи план остаётся верным, только обновлять его придётся через MSBuild.
            inputs = new ProjectInputs { Uncertain = $"could not read project: {e.Message}" };
        }
        File.WriteAllBytes(Output, JsonSerializer.SerializeToUtf8Bytes(inputs, InputsJson.Default.ProjectInputs));
        return true;
    }

    // Узел MSBuild обходит много проектов. Разобранные файлы SDK и результаты поиска SDK у них общие.
    private static readonly ProjectCollection Projects = new();
    private static readonly EvaluationContext Shared = EvaluationContext.Create(EvaluationContext.SharingPolicy.SharedSDKCache);
    private static readonly Lock Guard = new();

    /// <summary>
    /// Проект с теми же глобальными свойствами, что и в сборке. Он вычисляется ещё раз: элементы, из которых сложились
    /// списки файлов, MSBuild запоминает только по просьбе, а попросить его об этом для самой сборки нельзя.
    /// </summary>
    private ProjectInstance Evaluate()
    {
        var properties = ((Microsoft.Build.Framework.IBuildEngine6)BuildEngine).GetGlobalProperties();
        lock (Guard)
        {
            return ProjectInstance.FromFile(Project, new ProjectOptions
            {
                GlobalProperties = properties.ToDictionary(pair => pair.Key, pair => pair.Value),
                ProjectCollection = Projects,
                EvaluationContext = Shared,
                LoadSettings = ProjectLoadSettings.RecordEvaluatedItemElements,
            });
        }
    }

    /// <summary>Что нашлось в тексте одного файла. Свойства не раскрыты: у каждого проекта они свои.</summary>
    private sealed record Scan(string[] Exists, string[] Reads, string[] Above, string[] TargetGlobs, string[] Mentioned, bool Lists);

    private static readonly ConcurrentDictionary<(string Path, long Ticks), Scan> Scans = new();

    /// <summary>
    /// Пакеты, которые читают Compile, но исходники по нему не выбирают: SourceLink вкладывает неотслеживаемые файлы в PDB,
    /// а Microsoft.NET.Test.Sdk убирает только собственный Program.
    /// </summary>
    private static readonly string[] KnownReaders = [Path.DirectorySeparatorChar + "microsoft.build.tasks.git" + Path.DirectorySeparatorChar, Path.DirectorySeparatorChar + "microsoft.net.test.sdk" + Path.DirectorySeparatorChar];

    private static readonly string Own = Path.GetDirectoryName(typeof(CollectInputs).Assembly.Location) + Path.DirectorySeparatorChar;

    private sealed class Collector(ProjectInstance project, string sdk)
    {
        private readonly Dictionary<(string Raw, string File), string> _expanded = [];
        private string? _uncertain;

        public ProjectInputs Collect()
        {
            if (project.EvaluatedItemElements.Count == 0)
                throw new InvalidOperationException("MSBuild did not report project items");
            var imports = project.ImportPaths.Append(project.FullPath).Where(path => !IsSdk(path)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var scans = imports.Where(File.Exists).Select(path => (path, scan: Scans.GetOrAdd((path, File.GetLastWriteTimeUtc(path).Ticks), static key => ScanFile(key.Path)))).ToArray();
            string[] Expanded(Func<Scan, string[]> what) =>
                [.. scans.SelectMany(s => what(s.scan).Select(raw => Expand(raw, s.path))).Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

            string[] Paths(Func<Scan, string[]> what) =>
                [.. Expanded(what).Where(value => value.IndexOfAny(['%', '@', '*', '\0']) < 0).Select(Absolute).Distinct(StringComparer.Ordinal)];

            if (scans.FirstOrDefault(s => s.scan.Lists).path is { } lister)
                _uncertain = $"{lister} enumerates files itself";
            return new ProjectInputs
            {
                Imports = imports,
                Items = Items(),
                TargetGlobs = [.. Expanded(s => s.TargetGlobs).SelectMany(Fragments).Where(value => value.Contains('*')).Distinct(StringComparer.Ordinal)],
                Watched = Paths(s => s.Exists),
                NamesAbove = [.. Expanded(s => s.Above).Select(value => Path.GetFileName(Slashes(value))).Distinct(StringComparer.Ordinal)],
                Reads = Paths(s => s.Reads),
                Mentioned = [.. scans.Where(s => !KnownReaders.Any(package => s.path.Contains(package, StringComparison.OrdinalIgnoreCase))).SelectMany(s => s.scan.Mentioned).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                Uncertain = _uncertain,
            };
        }

        private bool IsSdk(string path) => path.StartsWith(sdk, StringComparison.OrdinalIgnoreCase) || path.StartsWith(Own, StringComparison.OrdinalIgnoreCase);

        private string Absolute(string path)
        {
            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Slashes(path), project.Directory));
            }
            catch (ArgumentException)
            {
                return "";
            }
        }

        private ItemOperation[] Items()
        {
            var all = new List<ItemOperation>();
            foreach (var element in project.EvaluatedItemElements)
            {
                // Update меняет только метаданные.
                if (element.Update.Length > 0)
                    continue;
                var file = element.ContainingProject.FullPath;
                string[] Values(string raw) => raw.Length == 0 ? [] : [.. Fragments(Expand(raw, file))];
                var operation = new ItemOperation(element.ItemType, IsSdk(file), Values(element.Include), Values(element.Exclude), Values(element.Remove));
                if (operation is { Include: [], Remove: [] })
                    continue;
                if (element.ItemType == "Compile" && (element.MatchOnMetadata.Length > 0 || HidesList(element)))
                    _uncertain ??= $"{file}: Compile items are defined via metadata or a property holding a list";
                all.Add(operation);
            }

            // Compile может складываться из других списков, те из следующих, и каждый нужен целиком.
            var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Compile" };
            for (var count = 0; count != needed.Count;)
            {
                count = needed.Count;
                foreach (var operation in all.Where(o => needed.Contains(o.Type)).ToArray())
                    needed.UnionWith(Parts(operation).Where(IsList).Select(part => part[1..]));
            }
            if (all.Where(o => needed.Contains(o.Type)).SelectMany(Parts).Any(part => part[0] == '?'))
                _uncertain ??= "Compile items are defined by transforming another item list";
            return [.. all.Where(o => needed.Contains(o.Type) || Parts(o).Any(part => part.Contains('*') || part.Contains('?') && (!IsList(part) || !o.Sdk) || part[0] == '@' && !o.Sdk))];
        }

        private static IEnumerable<string> Parts(ItemOperation operation) => operation.Include.Concat(operation.Exclude).Concat(operation.Remove);

        private static bool IsList(string part) => part[0] is '@' or '?';

        private bool HidesList(ProjectItemElement element) => PropertyReference().Matches(element.Include + element.Exclude + element.Remove)
            .Any(match => project.GetPropertyValue(match.Groups[1].Value).Contains("@(", StringComparison.Ordinal));

        private static IEnumerable<string> Fragments(string value)
        {
            // Точка с запятой внутри @(…) разделителем не бывает: выражение остаётся целым.
            foreach (var part in FragmentPattern().Matches(value).Select(m => m.Value.Trim()).Where(part => part.Length > 0))
            {
                if (SimpleList().Match(part) is { Success: true } simple)
                    yield return "@" + simple.Groups[1].Value;
                else if (part.Contains(ListMark))
                    foreach (Match list in AnyList().Matches(part))
                        yield return "?" + list.Groups[1].Value;
                else
                    yield return Slashes(part);
            }
        }

        private static string Slashes(string path) => Path.DirectorySeparatorChar == '/' ? path.Replace('\\', '/') : path.Replace('/', '\\');

        private string Expand(string raw, string file)
        {
            if (_expanded.TryGetValue((raw, file), out var known))
                return known;
            // Эти свойства зависят от файла, где они написаны, а после вычисления указывают на сам проект.
            var directory = Path.GetDirectoryName(file) + Path.DirectorySeparatorChar;
            var text = ThisFile().Replace(raw, match => match.Groups[1].Value.ToLowerInvariant() switch
            {
                "directory" => directory,
                "fullpath" => file,
                "name" => Path.GetFileNameWithoutExtension(file),
                "extension" => Path.GetExtension(file),
                "" => Path.GetFileName(file),
                _ => match.Value,
            });
            string value;
            try
            {
                value = project.ExpandString(text.Replace("@(", ListMark + "(", StringComparison.Ordinal));
            }
            catch (Exception e) when (e is Microsoft.Build.Exceptions.InvalidProjectFileException or ArgumentException)
            {
                value = "";
            }
            return _expanded[(raw, file)] = value;
        }
    }

    private static Scan ScanFile(string path)
    {
        List<string> exists = [], reads = [], above = [], globs = [];
        var mentioned = new HashSet<string>(StringComparer.Ordinal);
        var lists = false;
        void Text(string value, bool countLists)
        {
            foreach (Match match in ConditionExists().Matches(value))
                exists.Add(match.Groups[1].Value);
            foreach (Match match in FileFunction().Matches(value))
            {
                var arguments = Arguments(value, match.Index + match.Length);
                var name = match.Groups[1].Value;
                if (name.StartsWith("Exists", StringComparison.OrdinalIgnoreCase))
                    exists.Add(arguments[0]);
                else if (name.StartsWith("Read", StringComparison.OrdinalIgnoreCase))
                    reads.Add(arguments[0]);
                else if (name.StartsWith("GetPathOf", StringComparison.OrdinalIgnoreCase))
                    above.Add(arguments[0]);
                else if (name.StartsWith("GetDirectoryNameOf", StringComparison.OrdinalIgnoreCase))
                    above.Add(arguments[^1]);
                else
                    lists = true;
            }
            if (countLists)
                mentioned.UnionWith(ListMention().Matches(value).Select(match => match.Groups[1].Value));
        }

        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, IgnoreComments = true });
        var target = -1;
        while (reader.Read())
        {
            if (target == reader.Depth && reader.NodeType == XmlNodeType.EndElement)
                target = -1;
            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
                Text(reader.Value, countLists: true);
            if (reader.NodeType != XmlNodeType.Element)
                continue;
            var (element, depth, empty) = (reader.LocalName, reader.Depth, reader.IsEmptyElement);
            while (reader.MoveToNextAttribute())
            {
                Text(reader.Value, countLists: reader.LocalName != "Update");
                if (reader.Value.Contains('*') && (target >= 0 ? reader.LocalName == "Include" : element == "Import" && reader.LocalName == "Project"))
                    globs.Add(reader.Value);
            }
            if (element == "Target" && target < 0 && !empty)
                target = depth;
        }
        return new Scan([.. exists], [.. reads], [.. above], [.. globs], [.. mentioned], lists);
    }

    /// <summary>Аргументы вызова, который начинается сразу за открывающей скобкой, без кавычек.</summary>
    private static List<string> Arguments(string text, int start)
    {
        var result = new List<string>();
        var depth = 0;
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '(')
                depth++;
            if (text[i] == ',' && depth == 0 || text[i] == ')' && depth-- == 0)
            {
                result.Add(text[start..i].Trim().Trim('\'', '"', '`'));
                start = i + 1;
                if (text[i] == ')')
                    break;
            }
        }
        return result.Count > 0 ? result : [""];
    }

    [GeneratedRegex(@"\$\(MSBuildThisFile(\w*)\)", RegexOptions.IgnoreCase)]
    private static partial Regex ThisFile();

    [GeneratedRegex(@"\$\((\w+)\)")]
    private static partial Regex PropertyReference();

    [GeneratedRegex(@"(?:\u0001\([^)]*(?:\([^)]*\)[^)]*)*\)|[^;])+")]
    private static partial Regex FragmentPattern();

    [GeneratedRegex(@"^\u0001\(\s*([\w.-]+)\s*\)$")]
    private static partial Regex SimpleList();

    [GeneratedRegex(@"\u0001\(\s*([\w.-]+)")]
    private static partial Regex AnyList();

    [GeneratedRegex(@"[@%]\(\s*(Compile|None|Content)\s*(?=[-).,])")]
    private static partial Regex ListMention();

    [GeneratedRegex(@"(?<!:)Exists\s*\(\s*'([^']*)'\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex ConditionExists();

    [GeneratedRegex(@"(?:::|\.)(Exists|ReadAllText|ReadAllLines|ReadLines|ReadAllBytes|GetPathOfFileAbove|GetDirectoryNameOfFileAbove|GetFiles|GetDirectories|GetFileSystemEntries|EnumerateFiles|EnumerateDirectories|EnumerateFileSystemEntries)\(", RegexOptions.IgnoreCase)]
    private static partial Regex FileFunction();
}
