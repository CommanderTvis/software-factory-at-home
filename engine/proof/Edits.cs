/// <summary>Случайные правки: то, что делают с репозиторием человек, агент и git.</summary>
internal sealed class Edits(string root, Random random)
{
    private int _number;

    private string At(string path) => Path.Combine(root, path);

    private string[] Sources() => [.. new[] { "Core", "Data", "Web", "App", "Plugin", "Tests" }.SelectMany(project => Directory.GetFiles(At(project), "*.cs", SearchOption.AllDirectories))
        .Where(path => !Generated(path)).Order(StringComparer.Ordinal)];

    private static bool Generated(string path) => path.Split(Path.DirectorySeparatorChar) is var parts && (parts.Contains("obj") || parts.Contains("bin") || parts.Contains("plugins"));

    private string Git(params string[] arguments) =>
        Probe.Run("git", ["-C", root, "-c", "user.name=proof", "-c", "user.email=proof@localhost", "-c", "commit.gpgsign=false", .. arguments]).Text;

    private T Pick<T>(IReadOnlyList<T> values) => values[random.Next(values.Count)];

    private void Replace(string path, string from, string to)
    {
        var text = File.ReadAllText(At(path));
        File.WriteAllText(At(path), text.Contains(from) ? text.Replace(from, to) : text);
    }

    private string Append(string path, string text)
    {
        File.AppendAllText(At(path), text);
        return path;
    }

    private const string Oops = "oops";
    private static readonly string[] Edited = ["App/Program.cs", "Data/Store.cs", "Core/Entity.cs"];

    /// <summary>Делает одну правку и называет её.</summary>
    public string Next()
    {
        _number++;
        var all = new (int Weight, Func<string> Make)[]
        {
            (8, () => { var path = Pick(Sources()); File.AppendAllText(path, $"// {_number}\n"); return $"comment in {Path.GetFileName(path)}"; }),
            (8, () => { Replace("Core/Entity.cs", "return \"", $"return \"{_number} "); return "body in Core"; }),
            (4, () => { Replace("Core/Entity.cs", "    public int Id", $"    public int P{_number} => {_number};\n    public int Id"); return "public member in Core"; }),
            (4, () => { File.WriteAllText(At("Old/Base.cs"), System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(At("Old/Base.cs")), @"Size = \d+", $"Size = {_number}")); return "constant in Old"; }),
            (2, () => { Replace("Old/Base.cs", "return \"", $"return \"{_number} "); return "body in Old"; }),
            (3, () => { Replace("Speed/Loading.cs", "return \"", $"return \"{_number} "); return "body in Speed"; }),
            (4, () => { File.WriteAllText(At($"{Pick(["Core", "Data", "App", "Plugin"])}/New{_number}.cs"), $"namespace Added;\n\npublic class New{_number};\n"); return "new source"; }),
            (4, () => { var added = Sources().Where(path => Path.GetFileName(path).StartsWith("New", StringComparison.Ordinal)).ToArray(); if (added.Length == 0) return "nothing"; File.Delete(Pick(added)); return "deleted source"; }),
            (3, () => { File.WriteAllText(At("Core/Strings.resx"), Zoo.Resx("Hello", $"Hello {_number}")); return "resource"; }),
            (3, () => { File.WriteAllText(At("Core/Strings.de.resx"), Zoo.Resx("Hello", $"Hallo {_number}")); return "translation"; }),
            (3, () => { File.WriteAllText(At("Core/Templates/Greeting.txt"), $"hello {_number}\n"); return "template"; }),
            (1, () => { File.WriteAllText(At($"Core/Templates/More{_number}.txt"), $"more {_number}\n"); return "new template"; }),
            (1, () => { var added = Directory.GetFiles(At("Core/Templates"), "More*.txt"); if (added.Length == 0) return "nothing"; File.Delete(Pick(added)); return "deleted template"; }),
            (3, () => { File.WriteAllText(At("Data/seed.json"), $"{{ \"items\": [{_number}] }}\n"); return "copied file"; }),
            (2, () => { File.WriteAllText(At("Data/files/a.txt"), $"a {_number}\n"); return "always copied file"; }),
            (2, () => { File.WriteAllText(At($"Data/files/deep/n{_number}.txt"), "n\n"); return "new content file"; }),
            (2, () => { var added = Directory.GetFiles(At("Data/files/deep"), "n*.txt"); if (added.Length == 0) return "nothing"; File.Delete(Pick(added)); return "deleted content file"; }),
            (2, () => { File.WriteAllText(At("Data/schema.sql"), $"create table t{_number} (id int);\n"); return "embedded file"; }),
            (3, () => { Append("Web/Pages/Index.cshtml", $"<p>{_number}</p>\n"); return "page"; }),
            (1, () => { File.WriteAllText(At($"Web/Pages/Page{_number}.cshtml"), $"@page\n<p>{_number}</p>\n"); return "new page"; }),
            (2, () => { Append("Web/Pages/Index.cshtml.css", $"p {{ margin: {_number}px; }}\n"); return "scoped style"; }),
            (2, () => { Append("Web/wwwroot/site.js", $"console.log({_number});\n"); return "script"; }),
            (1, () => { File.WriteAllText(At($"Web/wwwroot/f{_number}.txt"), "f\n"); return "new static file"; }),
            (2, () => { File.WriteAllText(At("Web/appsettings.json"), $"{{ \"Mode\": \"{_number}\" }}\n"); return "settings"; }),
            (2, () => { File.WriteAllText(At("build/Version.props"), $"<Project><PropertyGroup><Version>1.2.{_number}</Version></PropertyGroup></Project>\n"); return "version"; }),
            (1, () => { if (File.Exists(At("build/Version.props"))) File.Delete(At("build/Version.props")); else File.WriteAllText(At("build/Version.props"), "<Project><PropertyGroup><Version>9.9.9</Version></PropertyGroup></Project>\n"); return "conditional import"; }),
            (2, () => { File.WriteAllText(At("build/motto.txt"), $"motto {_number}\n"); return "file read in evaluation"; }),
            (1, () => { var props = File.ReadAllText(At("Directory.Build.props")); File.WriteAllText(At("Directory.Build.props"), props.Contains(">plain<") ? props.Replace(">plain<", ">loud<") : props.Replace(">loud<", ">plain<")); return "condition"; }),
            (1, () => { var props = File.ReadAllText(At("Directory.Packages.props")); File.WriteAllText(At("Directory.Packages.props"), props.Contains("13.0.3") ? props.Replace("13.0.3", "13.0.4") : props.Replace("13.0.4", "13.0.3")); return "package version"; }),
            (1, () => { Replace("App/App.csproj", "<OutputType>Exe</OutputType>", $"<OutputType>Exe</OutputType><AssemblyTitle>t{_number}</AssemblyTitle>"); return "project property"; }),
            (2, () => { var path = Pick(Sources()); File.SetLastWriteTimeUtc(path, DateTime.UtcNow); return "touched source"; }),
            (2, () => { var path = At("Data/Store.cs"); File.AppendAllText(path, $"// old {_number}\n"); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddYears(-1)); return "source with an old time"; }),
            (2, () => { var path = At("Data/seed.json"); File.WriteAllText(path, $"{{ \"old\": {_number} }}\n"); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddYears(-1)); return "copied file with an old time"; }),
            (2, () => { var path = Pick(Outputs()); if (path is null) return "nothing"; File.Delete(path); return $"deleted output {Path.GetRelativePath(root, path)}"; }),
            (2, () => { var path = Pick(Outputs()); if (path is null) return "nothing"; var time = File.GetLastWriteTimeUtc(path); var bytes = File.ReadAllBytes(path); if (bytes.Length == 0) return "nothing"; bytes[bytes.Length / 2] ^= 1; File.WriteAllBytes(path, bytes); File.SetLastWriteTimeUtc(path, time); return $"corrupted output {Path.GetRelativePath(root, path)}"; }),
            (5, () => { Git("add", "-A", "--", ".", ":!plugins", ":!*/plugins"); Git("commit", "-q", "--allow-empty", "-m", $"{_number}"); return "commit"; }),
            (2, () => { Git("checkout", "-q", "-B", $"b{Path.GetFileName(root)}{_number}"); return "new branch"; }),
            (3, () => { Git("reset", "-q", "--hard"); return "undone edits"; }),
            (3, () => { if (Git("rev-list", "--count", "HEAD").Trim() == "1") return "nothing"; Git("reset", "-q", "--hard", "HEAD~1"); return "previous commit"; }),
            (3, () => { Git("reset", "-q", "--hard", "ORIG_HEAD"); return "the commit before that"; }),
            (3, () => { foreach (var path in Outputs().OfType<string>()) File.Delete(path); return "deleted all outputs"; }),
            (2, () => { File.WriteAllText(At("Core/Broken.cs"), "class {"); return "compile error"; }),
            // Соседний проект при этом компилируется, и его новый результат остаётся на диске, хотя сборка не удалась.
            (5, () => { var file = Edited[random.Next(Edited.Length)]; Replace("Old/Base.cs", "return \"", $"return \"{_number} "); Append(file, Oops); return $"body in Old and a compile error in {file}"; }),
            (1, () => { Append("App/App.csproj", "<oops>"); return "broken project"; }),
        };
        // Ошибка живёт до следующей правки, иначе остаток прогона ничего бы не собирал.
        if (Edited.FirstOrDefault(path => File.ReadAllText(At(path)).Contains(Oops)) is { } broken)
        {
            Replace(broken, Oops, "");
            return $"fixed the compile error in {broken}";
        }
        if (File.Exists(At("Core/Broken.cs")))
        {
            File.Delete(At("Core/Broken.cs"));
            return "fixed compile error";
        }
        if (File.ReadAllText(At("App/App.csproj")).EndsWith("<oops>", StringComparison.Ordinal))
        {
            Replace("App/App.csproj", "<oops>", "");
            return "fixed project";
        }
        var place = random.Next(all.Sum(edit => edit.Weight));
        foreach (var (weight, make) in all)
        {
            if ((place -= weight) < 0)
                return make();
        }
        throw new InvalidOperationException();
    }

    private IReadOnlyList<string?> Outputs()
    {
        string[] found = [.. Directory.GetFiles(root, "*", SearchOption.AllDirectories).Where(path => Generated(path) && Path.GetExtension(path) is ".dll" or ".pdb" or ".json" or ".txt" && !path.Contains("project.assets")).Order(StringComparer.Ordinal)];
        return found.Length == 0 ? [null] : [.. found];
    }
}
