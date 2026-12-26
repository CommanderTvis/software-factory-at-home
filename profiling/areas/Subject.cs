// Готовит проект для замера в artifacts/profiling/areas/<имя>: папка root с собранным проектом, её копия worktree
// и case — аргументы его компиляции. Проект собирает и стоковый csc, и sfah check, поэтому аргументы у них одни и те же.
using System.Text;
using System.Text.RegularExpressions;

internal static class Subject
{
    public static void Prepare(string name)
    {
        var work = Path.Combine(Study.Work, name);
        var tree = Path.Combine(work, "root");
        Shell.Delete(work);
        Directory.CreateDirectory(tree);
        var (project, assembly) = name switch
        {
            "roslyn" or "roslyn-asis" => (Roslyn(tree, name == "roslyn-asis"), "Microsoft.CodeAnalysis.CSharp"),
            "mudblazor" => (Clone(tree, name), "MudBlazor"),
            "quartz" => (Clone(tree, name), "Quartz"),
            _ => throw new Refusal($"нет проекта {name}"),
        };
        var capture = Path.Combine(work, "capture");
        Toolchain.BuildAndCapture(capture, Path.GetDirectoryName(Path.Combine(tree, project))!, Path.GetFileName(project), Path.Combine(work, "build.log"), "-m:3");
        Shell.Run("dotnet", [Toolchain.Tool, "prepare", capture, Path.Combine(work, "cases"), Path.Combine(work, "out")]);
        Directory.Move(Path.Combine(work, "cases", assembly), Path.Combine(work, "case"));
        File.WriteAllText(Path.Combine(work, "project"), project + "\n");
        Shell.Copy(tree, Path.Combine(work, "worktree"));
        Console.WriteLine($"{name}: {File.ReadLines(Path.Combine(work, "case/args.rsp")).Count(line => line.Trim('"').EndsWith(".cs", StringComparison.Ordinal))} файлов, {work}");
    }

    public static int Files(Series series) => File.ReadLines(Path.Combine(series.Base, "case/args.rsp")).Count(line => line.Trim('"').EndsWith(".cs", StringComparison.Ordinal));

    /// <summary>Откуда взяты исходники, для паспорта.</summary>
    public static string Source(string name) =>
        name.StartsWith("roslyn", StringComparison.Ordinal) ? $"https://github.com/dotnet/dotnet@{Toolchain.RoslynCommit}" : Toolchain.Subject(name) is var (url, commit, _, _) ? $"{url}@{commit}" : "";

    private static string Clone(string tree, string name)
    {
        var (url, commit, project, options) = Toolchain.Subject(name);
        Toolchain.Checkout(tree, url, commit);
        // Проверяется один целевой фреймворк, он записан в subjects.txt: стоковая компиляция тоже одна.
        Replace(Path.Combine(tree, project), text => Regex.Replace(text, "<TargetFrameworks>.*</TargetFrameworks>", $"<TargetFramework>{options[^1]}</TargetFramework>"));
        return project;
    }

    /// <summary>Компилятор C# внутри одной папки, без сборки зависимого проекта: Microsoft.CodeAnalysis.dll берётся готовой.</summary>
    private static string Roslyn(string tree, bool asis)
    {
        Toolchain.PrepareRoslyn();
        var source = Path.Combine(Toolchain.RoslynSource, "src/roslyn/src/Compilers");
        var compilers = Path.Combine(tree, "src/roslyn/src/Compilers");
        var prepared = Directory.CreateDirectory(Path.Combine(tree, "prepared")).FullName;
        Shell.Copy(Path.Combine(source, "CSharp"), Path.Combine(compilers, "CSharp"));
        Directory.CreateDirectory(Path.Combine(compilers, "Core/Portable"));
        foreach (var config in new[] { ".editorconfig", "src/.editorconfig", "src/roslyn/.editorconfig", "src/roslyn/src/Compilers/.editorconfig", "src/roslyn/src/Compilers/Core/Portable/BannedSymbols.CompilerLibraries.txt" })
        {
            if (File.Exists(Path.Combine(Toolchain.RoslynSource, config)))
                File.Copy(Path.Combine(Toolchain.RoslynSource, config), Path.Combine(tree, config));
        }
        string[] files = [.. new[] { "CSharpResources.cs", "Microsoft.CodeAnalysis.CSharp.props", "Microsoft.CodeAnalysis.CSharp.snk" }.Select(file => Path.Combine(Toolchain.Prepared, file)),
            Path.Combine(Toolchain.Repo, $"artifacts/roslyn/{Toolchain.Sdk}/Microsoft.CodeAnalysis.dll"), Path.Combine(Toolchain.Repo, "roslyn/build/Compiler.props"), Path.Combine(Toolchain.Repo, "roslyn/build/Compiler.targets")];
        foreach (var file in files)
            File.Copy(file, Path.Combine(prepared, Path.GetFileName(file)));

        var portable = Path.Combine(compilers, "CSharp/Portable");
        File.WriteAllText(Path.Combine(portable, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <PreparedDir>$([MSBuild]::NormalizePath('$(MSBuildThisFileDirectory)../../../../../../prepared'))</PreparedDir>
                <CompilerObj>$([MSBuild]::NormalizePath('$(MSBuildThisFileDirectory)../../../../../../obj'))</CompilerObj>
                <ImportDirectoryPackagesProps>false</ImportDirectoryPackagesProps>
                <DotNetBuildSourceOnly>true</DotNetBuildSourceOnly>
              </PropertyGroup>
              <Import Project="$(PreparedDir)/Compiler.props" />
              <PropertyGroup>
                <DebugType>portable</DebugType>
                <ProduceReferenceAssembly>true</ProduceReferenceAssembly>
              </PropertyGroup>
            </Project>

            """);
        File.Copy(Path.Combine(prepared, "Compiler.targets"), Path.Combine(portable, "Directory.Build.targets"));
        var project = Path.Combine(portable, "Microsoft.CodeAnalysis.CSharp.csproj");
        Replace(project, text => Regex.Replace(
            Regex.Replace(text, "<TargetFrameworks>.*?</TargetFrameworks>", "<TargetFramework>net10.0</TargetFramework>"),
            @"<ProjectReference Include=""\.\.\\\.\.\\Core.*?/>", "<Reference Include=\"$$(PreparedDir)/Microsoft.CodeAnalysis.dll\" />"));
        // Воркер не делает корнем проект, где в исходнике встретился текст «<include», даже в обычном комментарии. Здесь таких
        // комментариев два. Для roslyn они исправлены у всех сценариев, и у стоковых тоже, а roslyn-asis остаётся как есть.
        if (!asis)
        {
            foreach (var file in new[] { "Compiler/DocumentationCommentCompiler.cs", "Symbols/Symbol.cs" })
                Replace(Path.Combine(portable, file), text => text.Replace("<include>", "< include>"));
        }
        // Свой git: иначе sfah нашёл бы папку sfah.
        Shell.Run("git", ["init", "-q", tree]);
        return Path.GetRelativePath(tree, project);
    }

    // Байты, а не текст: метка порядка байтов и концы строк остаются прежними.
    public static string Read(string file) => Encoding.Latin1.GetString(File.ReadAllBytes(file));

    public static void Write(string file, string text) => File.WriteAllBytes(file, Encoding.Latin1.GetBytes(text));

    private static void Replace(string file, Func<string, string> edit) => Write(file, edit(Read(file)));

    /// <summary>Возвращает worktree к корню и вносит правку.</summary>
    public static void Apply(Series series)
    {
        var folder = Path.GetDirectoryName(File.ReadAllText(Path.Combine(series.Base, "project")).Trim())!;
        string At(string tree, string file) => Path.Combine(series.Base, tree, folder, file);
        RestoreFirst(series);
        foreach (var other in Study.Edits.Where(e => e.Key.Subject == series.Subject).Select(e => e.Value).Concat(Study.AgentEdits.Where(e => e.Key.Subject == series.Subject).Select(e => e.Value)))
            File.Copy(At("root", other.File), At("worktree", other.File), overwrite: true);
        MovePaths(Path.Combine(series.Base, "root"), Path.Combine(series.Base, "worktree"));
        Apply(series, Study.Edits[(series.Subject, series.Edit == "agents" ? "body" : series.Edit)], "worktree");
        // Воркер не запоминает хеш файла, записанного только что.
        Thread.Sleep(1200);
    }

    /// <summary>Вносит правку в одно из рабочих деревьев.</summary>
    public static void Apply(Series series, Edit edit, string tree)
    {
        var path = Path.Combine(Path.GetDirectoryName(File.ReadAllText(Path.Combine(series.Base, "project")).Trim())!, edit.File);
        var file = Path.Combine(series.Base, tree, path);
        if (tree == "root")
        {
            var original = Path.Combine(series.Base, "originals", path);
            Directory.CreateDirectory(Path.GetDirectoryName(original)!);
            if (!File.Exists(original))
                File.Copy(file, original);
        }
        var text = Read(file);
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var before = edit.Before.Replace("\n", newline);
        var at = text.IndexOf(before, StringComparison.Ordinal);
        if (at < 0)
            throw new Refusal($"{edit.File}: место правки не найдено");
        Write(file, text[..at] + edit.After.Replace("\n", newline) + text[(at + before.Length)..]);
    }

    /// <summary>Возвращает первое дерево к исходному виду: правят его только два агента, а оригиналы они откладывают.</summary>
    public static void RestoreFirst(Series series)
    {
        var originals = Path.Combine(series.Base, "originals");
        if (Directory.Exists(originals))
            Shell.Copy(originals, Path.Combine(series.Base, "root"));
        Shell.Delete(originals);
    }

    // Настройки анализаторов, которые MSBuild создал в первом дереве, называют файлы полным путём. Со старым путём генератор
    // не узнаёт файлов второго дерева: у MudBlazor так пропадает класс ресурсов.
    private static void MovePaths(string root, string worktree)
    {
        foreach (var file in Directory.EnumerateFiles(worktree, "*.GeneratedMSBuildEditorConfig.editorconfig", SearchOption.AllDirectories))
        {
            var text = Read(file);
            if (text.Contains(root + "/", StringComparison.Ordinal))
                Write(file, text.Replace(root + "/", worktree + "/"));
        }
    }
}
