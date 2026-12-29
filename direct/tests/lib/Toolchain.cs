// Из IL в исполняемый файл: опубликованным ILC и проверяемым, с аргументами, которые составил SDK.
#:include Suite.cs

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

/// <summary>Команды одной публикации. Folder — откуда они запускались: пути в них относительные.</summary>
internal sealed record Recipe(string Folder, string[] Ilc, string[] Link, string Publish)
{
    public string Hash { get; } = Store.Hash([.. Ilc.Select(a => a.StartsWith("-r:", StringComparison.Ordinal) ? Path.GetFileName(a) : a), .. Link.Select(a => Path.GetFileName(a))]);

    /// <summary>Публикует проект опубликованным компилятором и запоминает аргументы ILC и линкера.</summary>
    public static Recipe Load(string project)
    {
        var name = Path.GetFileName(project);
        var key = Store.Hash(Store.HashFolder(project), Store.HashFile(Links), Store.HashFile(Suite.Support[0]), Direct.Version);
        var folder = Store.At($"publish/{name}-{key}");
        if (!Directory.Exists(folder))
        {
            var fresh = Store.At($"publish/{name}.new");
            Host.Delete(fresh);
            Directory.CreateDirectory(Path.GetDirectoryName(fresh)!);
            Host.Copy(project, fresh, "bin", "obj");
            File.Copy(Suite.Support[0], Path.Combine(fresh, "Stress.cs"));
            // Проект в artifacts не должен подхватить чужие Directory.Build.*.
            foreach (var empty in new[] { "Directory.Build.props", "Directory.Build.targets" })
                if (!File.Exists(Path.Combine(fresh, empty)))
                    File.WriteAllText(Path.Combine(fresh, empty), "<Project />\n");
            Probe.Run("dotnet", ["publish", "-c", "Release", "-r", "linux-x64", "-nodeReuse:false", "-p:UseSharedCompilation=false", $"-p:CustomAfterMicrosoftCommonTargets={Links}", "-v", "q"], fresh,
                [("DOTNET_CLI_USE_MSBUILD_SERVER", "0"), ("MSBUILDDISABLENODEREUSE", "1"), ("SfahDisabled", "true")]).Require();
            Directory.Move(fresh, folder);
        }
        var native = Path.Combine(folder, "obj/Release/net11.0/linux-x64/native");
        return new Recipe(folder, File.ReadAllLines(Directory.GetFiles(native, "*.ilc.rsp").Single()), File.ReadAllLines(Path.Combine(native, "link.txt")), Path.Combine(folder, "bin/Release/net11.0/linux-x64/publish"));
    }

    private static string Links => Host.At("direct/tests/template/Link.targets");

    private static readonly Lazy<Recipe> s_template = new(() => Load(Host.At("direct/tests/template")));

    /// <summary>Аргументы для программ, у которых нет своего проекта.</summary>
    public static Recipe Template => s_template.Value;
}

internal enum Outcome { Built, Refused, Failed }

internal sealed record Executable(string File, Outcome Outcome, string Text, double IlcSeconds, double LinkSeconds);

/// <summary>Компилятор и то, с чем его запускать.</summary>
/// <param name="Links">Сам пишет исполняемый файл: линкер не нужен.</param>
internal sealed record Compiler(string Name, string Folder, (string Name, string? Value)[] Environment, bool Links)
{
    public static readonly Compiler Stock = new("stock", Direct.Stock, [], false);

    /// <summary>Все методы без встраивания: полные стеки, с ними сверяется стек, где у компиляторов встроено разное.</summary>
    public static readonly Compiler Plain = new("plain", Direct.Stock, [], false);

    /// <summary>Слова, которыми проверяемый компилятор отказывается от программы. Всё остальное с ненулевым кодом — ошибка.</summary>
    private static readonly Regex s_refusal = new("^.*(not supported by the direct compiler|direct: not supported).*$", RegexOptions.Multiline);

    public string Log(string output) => Path.Combine(output, "methods.log");

    /// <param name="only">Какие методы отдать нашему генератору, если не все.</param>
    public Executable Build(TestProgram program, Recipe recipe, string output, string? only = null)
    {
        Host.Delete(output);
        Directory.CreateDirectory(output);
        var assembled = Path.Combine(output, "app.o");
        var executable = Path.Combine(output, "app");
        var native = "obj/Release/net11.0/linux-x64/native/";
        var arguments = new List<string>();
        foreach (var argument in recipe.Ilc)
        {
            if (!argument.StartsWith('-') && program.Main.Length > 0)
                arguments.Add(program.Main);
            else if (argument.StartsWith("-o:", StringComparison.Ordinal))
                arguments.Add("-o:" + (Links ? executable : assembled));
            else if (argument.StartsWith("--exportsfile:", StringComparison.Ordinal))
                arguments.Add("--exportsfile:" + Path.Combine(output, "app.exports"));
            else if (argument == "-g" || (this == Plain && argument == "-O"))
                continue;
            else
                arguments.Add(argument);
        }
        arguments.AddRange(program.References.Select(r => "-r:" + r));
        arguments.AddRange(program.IlcArguments);
        var response = Path.Combine(output, "app.ilc.rsp");
        File.WriteAllLines(response, arguments);
        var link = new List<string>();
        foreach (var argument in recipe.Link.Skip(1))
        {
            // Свой компоновщик пишет программу сам: объектного файла, имени результата и сценария для lld среди его параметров нет, как и в DirectLink.targets.
            if (argument == "-g" || Links && (argument.StartsWith("-Wl,-T", StringComparison.Ordinal) || argument.StartsWith("-o ", StringComparison.Ordinal) || argument.StartsWith('"') && argument.EndsWith(".o\"", StringComparison.Ordinal)))
                continue;
            link.Add(argument.StartsWith('"') && argument.EndsWith(".o\"", StringComparison.Ordinal) ? assembled
                : argument.StartsWith("-o ", StringComparison.Ordinal) ? $"-o \"{executable}\""
                : argument.StartsWith("-Wl,--version-script", StringComparison.Ordinal) ? $"-Wl,--version-script=\"{Path.Combine(output, "app.exports")}\""
                : argument.Replace(native, Path.Combine(recipe.Folder, native)));
        }
        var linkFile = Path.Combine(output, "link.rsp");
        File.WriteAllLines(linkFile, link);
        // Предел кучи: программа, на которой компилятор разрастается без конца, должна дать ошибку, а не занять всю память машины.
        List<(string, string?)> environment = [("DOTNET_ROOT", Store.DotnetRoot), ("DOTNET_GCHeapHardLimit", "C0000000"), .. Environment];
        if (this != Stock && this != Plain)
            environment.Add(("SFAH_DIRECT_LOG", Log(output)));
        // Компилятор, который линкует сам, берёт библиотеки и параметры отсюда.
        if (Links)
            environment.Add(("SFAH_DIRECT_LINK", linkFile));
        if (only is not null)
            environment.Add(("SFAH_DIRECT_ONLY", only));
        var ilc = Probe.Run(Path.Combine(Folder, "ilc"), ["@" + response], recipe.Folder, environment, 1200);
        if (ilc.Code != 0)
            return new Executable(executable, s_refusal.Match(ilc.Text) is { Success: true } refusal ? Outcome.Refused : Outcome.Failed, s_refusal.Match(ilc.Text) is { Success: true } line ? line.Value.Trim() : $"ilc: код {ilc.Code}\n{ilc.Text}", ilc.Seconds, 0);
        if (Links)
            return new Executable(executable, Outcome.Built, ilc.Text, ilc.Seconds, 0);
        var linked = Probe.Run(recipe.Link[0], ["@" + linkFile], recipe.Folder, seconds: 600);
        if (linked.Code == 0)
            File.Delete(assembled);
        return new Executable(executable, linked.Code == 0 ? Outcome.Built : Outcome.Failed, linked.Code == 0 ? ilc.Text : $"link: код {linked.Code}\n{linked.Text}", ilc.Seconds, linked.Seconds);
    }

    /// <summary>Программу не собирает сам опубликованный компилятор: сравнивать не с чем, остальные программы проверяются дальше.</summary>
    public const string StockFails = "опубликованный компилятор не справился";

    /// <summary>Готовая программа эталона, построенная один раз на содержимое.</summary>
    public string Reuse(TestProgram program, Recipe recipe)
    {
        var folder = Store.At($"{Name}/{Key(program, recipe)}");
        if (!Directory.Exists(folder))
        {
            var fresh = $"{folder}.{System.Environment.ProcessId}.new";
            var built = Build(program, recipe, fresh);
            if (built.Outcome != Outcome.Built)
                throw new Refusal($"{program.Name}: {(built.Text.StartsWith("ilc: код 137", StringComparison.Ordinal) || built.Text.StartsWith("ilc: код 143", StringComparison.Ordinal) ? "опубликованный компилятор убит снаружи" : StockFails)}\n{built.Text}");
            File.WriteAllText(Path.Combine(fresh, "seconds"), $"{Direct.Number(built.IlcSeconds)} {Direct.Number(built.LinkSeconds)}");
            Directory.Move(fresh, folder);
        }
        return folder;
    }

    private static string Key(TestProgram program, Recipe recipe) =>
        Store.Hash([recipe.Hash, recipe.Folder == Recipe.Template.Folder ? "" : Path.GetFileName(recipe.Folder), .. program.IlcArguments, .. (program.Main.Length > 0 ? program.References.Append(program.Main).Select(Store.HashFile) : [])]);
}
