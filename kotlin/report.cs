#!/usr/bin/env dotnet
// Собирает docs/kotlinc-worktrees.md и kotlin/results.md из результатов замера и сверки с паспортами. Все числа, и в тексте тоже, берутся из данных.
//
//   mise run kotlin:report               пересоздать оба документа
//   mise run kotlin:report -- --check    убедиться, что они соответствуют данным, ничего не записывая
#:property PublishAot=false
#:include lib/Subjects.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.Text;

return Host.Script(() =>
{
    var options = new Options(args, "mise run kotlin:report -- [--check]", [], ["--check"]);
    var folder = Host.At("kotlin/results");
    Project[] projects = [.. Subject.All().Values.Select(s => new Project(s, folder))];
    foreach (var (path, text) in new[] { ("docs/kotlinc-worktrees.md", Page.Render(projects, new Verification(folder, "sample"))), ("kotlin/results.md", Details.Render(projects)) })
    {
        var target = Host.At(path);
        if (!options.Has("--check"))
            File.WriteAllText(target, text);
        else if (!File.Exists(target) || File.ReadAllText(target) != text)
            throw new Refusal($"{path}: не соответствует данным, пересоздайте: mise run kotlin:report");
        Console.WriteLine(options.Has("--check") ? $"{path}: соответствует данным" : target);
    }
});

internal sealed record Spread(double Median, double Min, double Max, int Count);

internal static class Table
{
    /// <summary>Строки таблицы. Паспорт сверяется с файлом: данные, изменённые после замера, не принимаются.</summary>
    public static List<Dictionary<string, string>> Rows(string path)
    {
        var lines = File.ReadAllLines(path);
        var names = lines[0].Split('\t');
        return [.. lines.Skip(1).Select(line => names.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }

    public static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
}

/// <summary>Замер одного проекта.</summary>
internal sealed class Project
{
    public const string Shared = "shared", Prototype = "worker";
    private readonly List<Dictionary<string, string>> rows;

    public Subject Subject { get; }
    public Verification Verified { get; }
    public int Modules { get; }
    public int Files { get; }
    public double Lines { get; }

    public Project(Subject subject, string folder)
    {
        Subject = subject;
        Verified = new(folder, subject.Name);
        string runs = Path.Combine(folder, $"{subject.Name}.runs.tsv"), size = Path.Combine(folder, $"{subject.Name}.size.tsv");
        Provenance.Load(runs, size);
        rows = Table.Rows(runs);
        var one = Table.Rows(size)[0];
        (Modules, Files, Lines) = ((int)Table.Number(one["modules"]), (int)Table.Number(one["files"]), Table.Number(one["lines"]));
    }

    public string[] Cases => [.. rows.Select(r => r["case"]).Distinct()];
    public string[] Setups => [.. rows.Select(r => r["setup"]).Distinct()];

    /// <summary>Способ, с которым проект не собрался вовсе.</summary>
    public bool Fails(string setup) => rows.Any(r => r["setup"] == setup && r["case"] == "first" && r["code"] != "0");

    public Spread? Of(string setup, string name, string column)
    {
        double[] sorted = [.. rows.Where(r => r["setup"] == setup && r["case"] == name).Select(r => Table.Number(r[column])).Order()];
        if (sorted.Length == 0 || Fails(setup))
            return null;
        var middle = sorted.Length / 2;
        return new(sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2, sorted[0], sorted[^1], sorted.Length);
    }

    public double Seconds(string setup, string name) => Of(setup, name, "seconds")!.Median;
    public double Memory(string setup, string name) => Of(setup, name, "peak_pss_mb")!.Median;
    public double Value(string setup, string name, string column) => Of(setup, name, column)!.Median;

    /// <summary>Самый быстрый способ Gradle в этом случае, свой для каждого случая.</summary>
    public double Best(string name) => Setups.Where(s => s != Prototype).Select(s => Of(s, name, "seconds")?.Median ?? double.MaxValue).Min();

    /// <summary>Во сколько раз прототип быстрее лучшего Gradle.</summary>
    public double Gain(string name) => Best(name) / Seconds(Prototype, name);
}

/// <summary>Сверка с чистой сборкой: одна строка без нарочной ошибки и по строке на каждую.</summary>
internal sealed class Verification
{
    private readonly List<Dictionary<string, string>> rows;

    public Verification(string folder, string name)
    {
        var file = Path.Combine(folder, $"{name}.verify.tsv");
        Provenance.Load(file);
        rows = Table.Rows(file);
    }

    private int Honest(string column) => (int)Table.Number(rows.Single(r => r["fault"].Length == 0)[column]);
    public int Compared => Honest("compared");
    public int Green => Honest("green");
    public int Refused => Honest("refused");
    public int Mismatches => Honest("mismatches");
    public (string Fault, int First)[] Faults => [.. rows.Where(r => r["fault"].Length > 0).Select(r => (r["fault"], (int)Table.Number(r["first"])))];
}

internal static class Text
{
    public static string Seconds(double s) => $"{s.ToString(s < 0.995 ? "0.00" : s < 9.95 ? "0.0" : "0", CultureInfo.InvariantCulture)} s";
    public static string Memory(double mb) => mb < 1023.5 ? $"{mb:0} MB" : $"{(mb / 1024).ToString("0.0", CultureInfo.InvariantCulture)} GB";
    public static string Times(double x) => $"{x.ToString(x < 9.95 ? "0.0" : "0", CultureInfo.InvariantCulture)}x";
    public static string Count(double n) => n.ToString("#,0", CultureInfo.InvariantCulture);
    public static string Setup(string setup) => setup switch
    {
        "plain" => "Gradle, no caches", "shared" => "Gradle, build and configuration cache", "inprocess" => "the same, compiler inside Gradle",
        "isolated" => "the same, isolated projects", "worker" => "Prototype", _ => setup,
    };

    public static string Case(string name) => name switch
    {
        "first" => "First worktree, from zero", "second" => "New worktree, one line changed", "edit" => "Next edit inside a function", "api" => "Edit of a function signature",
        "error" => "Edit with an error in the same file", "break" => "Edit that breaks other files", "prime" => "New worktree, nothing changed", "primed-edit" => "First edit after that",
        "pair" => "Two agents at once, each in a new worktree", _ => name,
    };

    public static void Table(StringBuilder text, string[] header, IEnumerable<string[]> rows)
    {
        text.Append("| ").AppendJoin(" | ", header).Append(" |\n|").Append(string.Concat(Enumerable.Repeat("---|", header.Length))).Append('\n');
        foreach (var row in rows)
            text.Append("| ").AppendJoin(" | ", row).Append(" |\n");
        text.Append('\n');
    }
}

internal static class Details
{
    public static string Render(Project[] projects)
    {
        var text = new StringBuilder("# Kotlin in many worktrees: every measured row\n\nBuilt by `mise run kotlin:report` from `kotlin/results/`, do not edit. Medians, the fastest and the slowest run in brackets. Memory is the peak of the sum of PSS over all processes: a page shared by several processes counts once. \"Before\" is the time until the first task: starting Gradle and configuring the build, or the plan for the prototype. Analysis and code generation are summed over modules that compile in parallel, so they can exceed the elapsed time; the prototype does not report them. The conclusions are in [docs/kotlinc-worktrees.md](../docs/kotlinc-worktrees.md).\n\n");
        foreach (var p in projects)
        {
            text.Append($"## {p.Subject.Title}\n\n[{p.Subject.Url.Replace("https://github.com/", "")}]({p.Subject.Url}/tree/{p.Subject.Commit}), {Count(p)}. Command: `{string.Join(' ', p.Subject.Tasks)}`.\n\n");
            foreach (var broken in p.Setups.Where(p.Fails))
                text.Append($"{Text.Setup(broken)}: the project does not build.\n\n");
            Text.Table(text, ["Case", "Setup", "Runs", "Time", "CPU time", "Peak memory", "Before", "Analysis", "Code generation", "Modules compiled", "Warnings shown"],
                from one in p.Cases from setup in p.Setups where p.Of(setup, one, "seconds") is not null
                let gradle = setup != Project.Prototype
                select new[]
                {
                    Text.Case(one), Text.Setup(setup), $"{p.Of(setup, one, "seconds")!.Count}", Spread(p.Of(setup, one, "seconds")!, Text.Seconds), Spread(p.Of(setup, one, "cpu_s")!, Text.Seconds),
                    Spread(p.Of(setup, one, "peak_pss_mb")!, Text.Memory), Text.Seconds(p.Value(setup, one, "before_s")), gradle ? Text.Seconds(p.Value(setup, one, "analysis_s")) : "",
                    gradle ? Text.Seconds(p.Value(setup, one, "backend_s")) : "", $"{p.Value(setup, one, "executed"):0}", $"{p.Value(setup, one, "warnings"):0}",
                });
        }
        return text.ToString().TrimEnd('\n') + "\n";
    }

    public static string Count(Project p) => $"{p.Modules} {(p.Modules == 1 ? "module" : "modules")}, {Text.Count(p.Files)} files, {Text.Count(Math.Round(p.Lines / 1000) * 1000)} lines without tests";

    private static string Spread(Spread s, Func<double, string> format) => $"{format(s.Median)} ({format(s.Min)}–{format(s.Max)})";
}

internal static class Page
{
    /// <summary>Фраза документа держится на данных: если новый замер её не подтверждает, документ не собирается.</summary>
    private static void Holds(bool fact, string claim)
    {
        if (!fact)
            throw new Refusal($"данные больше не подтверждают фразу «{claim}», перепишите её в kotlin/report.cs");
    }

    public static string Render(Project[] projects, Verification sample)
    {
        var (service, detekt) = (projects.Single(p => p.Subject.Name == "service"), projects.Single(p => p.Subject.Name == "detekt"));
        const string shared = Project.Shared, prototype = Project.Prototype;
        var text = new StringBuilder();
        void Say(string paragraph) => text.Append(paragraph.ReplaceLineEndings("\n")).Append("\n\n");
        string Cell(Project p, string setup, string name) => $"{Text.Seconds(p.Seconds(setup, name))}, {Text.Memory(p.Memory(setup, name))}";
        string Range(Func<Project, double> value, Func<double, string> format) => format(projects.Min(value)) is var low && format(projects.Max(value)) is var high && low == high ? low : $"{low} to {high}";

        Holds(projects.All(p => p.Gain("second") >= 5), "новый worktree не меньше чем в пять раз быстрее");
        Holds(projects.All(p => p.Gain("edit") >= 1 && p.Gain("api") >= 1 && p.Gain("error") >= 1), "правка не медленнее");
        Holds(service.Gain("break") < 1 && detekt.Gain("break") >= 1, "правка, ломающая другие файлы, медленнее только в большом модуле");
        Holds(projects.All(p => p.Verified.Mismatches == 0) && sample.Mismatches == 0 && sample.Refused == 0, "расхождений нет");
        Holds(sample.Faults.Length > 0 && sample.Faults.All(f => f.First > 0), "все нарочные ошибки найдены");

        Say("# Kotlin with many worktrees: what can be reused?");
        Say($"A new worktree with one changed line can be checked in {Range(p => p.Seconds(prototype, "second"), Text.Seconds)} instead of {Range(p => p.Best("second"), Text.Seconds)}, {Text.Times(projects.Min(p => p.Gain("second")))} to {Text.Times(projects.Max(p => p.Gain("second")))} faster than Gradle with its best settings. That is a prototype, but it needs no changes to the Kotlin compiler. For a project with large modules, existing tools can win back much of the time if a new worktree is built once before the first edit.");
        Say($"One case got worse: when an edit breaks other files of a large module, the prototype needs {Text.Seconds(service.Seconds(prototype, "break"))} where Gradle needs {Text.Seconds(service.Seconds(shared, "break"))}. The reason and the choice it leaves are explained below.");
        Say("The question measured here is \"does it compile\": the errors and warnings an agent needs after an edit. Tests and packaging are left out. Thirty agents in thirty git worktrees of one repository ask it all day, and their worktrees are almost identical.");

        Say("## What users pay today");
        Say($"Two open-source Kotlin/JVM projects at pinned commits, both on Kotlin 2.5: a Spring service that is one large module ({Text.Count(Math.Round(service.Lines / 1000) * 1000)} lines without tests) and detekt, which compiles {detekt.Value("plain", "first", "executed"):0} modules ({Text.Count(Math.Round(detekt.Lines / 1000) * 1000)} lines in the repository without tests). Gradle runs with its best working settings: a build cache shared by all worktrees, the configuration cache, and parallel modules. Time, then peak memory of all processes together:");
        string[] cases = ["first", "second", "edit", "api", "error", "break", "pair"];
        Text.Table(text, ["", "Service, Gradle", "Service, prototype", "detekt, Gradle", "detekt, prototype"],
            cases.Select(name => new[] { Text.Case(name), Cell(service, shared, name), Cell(service, prototype, name), Cell(detekt, shared, name), Cell(detekt, prototype, name) }));
        Say($"The table shows medians of {service.Of(shared, "first", "seconds")!.Count} runs on 4 cores with a 14 GB limit. Memory shared between processes is counted once: it is the sum of PSS. [Every row and every setup](../kotlin/results.md), [how to repeat it](../kotlin/README.md).");
        Holds(service.Value(shared, "second", "analysis_s") > 3 * service.Value(shared, "second", "before_s"), "в сервисе время уходит на компилятор");
        Holds(detekt.Value(shared, "second", "executed") == 1, "в detekt компилируется один модуль");
        Say($"In the service's new worktree the time goes to the compiler: {Text.Seconds(service.Value(shared, "second", "before_s"))} before the first task, then {Text.Seconds(service.Value(shared, "second", "analysis_s"))} of analysis and {Text.Seconds(service.Value(shared, "second", "backend_s"))} of code generation, because one changed line makes Gradle compile the whole module. In detekt Gradle takes all modules but one from the cache, so the loss is smaller. After that Gradle is quick: of the {Text.Seconds(service.Seconds(shared, "edit"))} for the service's next edit, analysis and code generation take {Text.Seconds(service.Value(shared, "edit", "analysis_s") + service.Value(shared, "edit", "backend_s"))}.");

        Say("## Which guesses were true");
        Holds(projects.All(p => p.Value(shared, "pair", "gradle_daemons") == 2 && p.Value(shared, "pair", "kotlin_daemons") == p.Value(shared, "first", "kotlin_daemons")), "демон Kotlin общий, демонов Gradle два");
        Say($"""
            - Incremental state belongs to one worktree: true in practice. The compiler can already move its state between folders, and Gradle's build cache stores it. But Gradle takes it from the cache only when nothing in the module differs.
            - Every parallel build brings its own daemons: half true. Two builds at once start two Gradle daemons but share the Kotlin daemons, {service.Value(shared, "pair", "kotlin_daemons"):0} for the service and {detekt.Value(shared, "pair", "kotlin_daemons"):0} for detekt.
            - An agent that only wants errors pays for code generation: true but unimportant. After an edit only a few files go through it, and some errors, such as two functions with the same JVM signature, are found only there. The prototype therefore keeps it.
            """);

        Say("## Where the existing setups stop helping");
        Holds(service.Seconds("isolated", "second") > 0.9 * service.Seconds(shared, "second"), "isolated projects ничего не даёт сервису");
        Holds(detekt.Fails("isolated") && !service.Fails("isolated"), "isolated projects не работает в detekt");
        Holds(service.Seconds("inprocess", "pair") > 1.3 * service.Seconds(shared, "pair"), "компилятор внутри Gradle замедляет двух агентов");
        Holds(service.Value(shared, "edit", "warnings") < service.Value(shared, "first", "warnings") / 10, "частичная сборка теряет предупреждения");
        Say($"""
            - The shared build cache works between worktrees at different paths, but its unit is a module. One changed line is a miss.
            - The configuration cache belongs to one folder: a new worktree configures the build again.
            - Compile avoidance works between worktrees too. This is why detekt loses less than the service.
            - The compiler inside the Gradle process saves memory for one agent ({Text.Memory(service.Memory("inprocess", "second"))} against {Text.Memory(service.Memory(shared, "second"))}), but two agents no longer share a warm compiler: {Text.Seconds(service.Seconds("inprocess", "pair"))} against {Text.Seconds(service.Seconds(shared, "pair"))}.
            - Isolated projects gave the service nothing and does not work with detekt's build scripts.
            - Copying `build` and `.gradle` into the new worktree does not help: Gradle's history is tied to the path, and it compiles the module again. This was tried by hand, not measured.
            - An incremental Gradle build prints warnings only for the files it recompiled: {service.Value(shared, "edit", "warnings"):0} of the service's {service.Value(shared, "first", "warnings"):0}.
            """);

        Say("## The free improvement");
        double Primed(Project p) => p.Seconds(shared, "prime") + p.Seconds(shared, "primed-edit");
        Holds(Primed(service) < 0.5 * service.Seconds(shared, "second") && Math.Abs(Primed(detekt) / detekt.Seconds(shared, "second") - 1) < 0.1, "сборка заранее помогает сервису, а для detekt ничего не меняет");
        Holds(projects.All(p => p.Seconds(shared, "prime") < 10), "сборка нетронутого worktree быстрая");
        Say($"If the base commit is in the shared build cache, building the new worktree before the first edit takes {Text.Seconds(service.Seconds(shared, "prime"))} for the service and {Text.Seconds(detekt.Seconds(shared, "prime"))} for detekt. Gradle then has the compiler's state in place, and the first edit takes {Text.Seconds(service.Seconds(shared, "primed-edit"))} and {Text.Seconds(detekt.Seconds(shared, "primed-edit"))}. Together that is {Text.Seconds(Primed(service))} instead of {Text.Seconds(service.Seconds(shared, "second"))} for the service. For detekt the sum does not change, {Text.Seconds(Primed(detekt))} against {Text.Seconds(detekt.Seconds(shared, "second"))}, but the first part can be done before the agent starts waiting. Whatever creates worktrees for agents can do this today, without any new code of ours. It stops working when the base commit was never built or the agent edits first.");
        Say($"Against that recipe the prototype is {Text.Times(projects.Min(p => Primed(p) / p.Seconds(prototype, "second")))} to {Text.Times(projects.Max(p => Primed(p) / p.Seconds(prototype, "second")))} faster in a new worktree. Its larger advantage is with several agents: two at once peak at {Text.Memory(service.Memory(prototype, "pair"))} against {Text.Memory(service.Memory(shared, "pair"))} for the service and {Text.Memory(detekt.Memory(prototype, "pair"))} against {Text.Memory(detekt.Memory(shared, "pair"))} for detekt, because Gradle needs a process of its own for each parallel build.");

        Say("## How the prototype works");
        Say("One long-living process hosts the compiler for all worktrees. It asks Gradle once how each module is compiled and remembers the answer until a build file changes. For each module it keeps the compiled classes and the compiler's incremental state, stored by content. A new worktree starts from the nearest state, whichever worktree made it: the process copies that state and lets the compiler's own incremental mode compile the difference.");
        Text.Table(text, ["Reused between worktrees", "Not reused"],
        [
            ["The compiler process: warm code, open library files, compiler plugins", "The answer from Gradle, when something the build scripts read changes"],
            ["Compiled classes and incremental state of every module", "Which files the compiler has open: a restarted process starts with cold code"],
            ["Answers for modules with the same content, including errors", "A module whose edit breaks other files: the full list of errors needs a full compile"],
            ["Warnings of files that were not recompiled", "Parsed and analysed sources in memory: the compiler has no public way to share them"],
        ]);
        Say($"Asking Gradle is slow: it took {Text.Seconds(service.Value(prototype, "first", "before_s"))} for the service and {Text.Seconds(detekt.Value(prototype, "first", "before_s"))} for detekt. When this was measured, it asked again after a change to any file that is not a source, even a README. Now it takes the inputs of the build scripts from the report of Gradle's configuration cache and asks again only when one of them changes, or when a file appears or disappears.");
        Say($"An edit that breaks other files is the one measured case where the prototype can be slower than Gradle: {Text.Seconds(service.Seconds(prototype, "break"))} against {Text.Seconds(service.Seconds(shared, "break"))} in the service. The incremental compiler stops at the first round with errors and may not have seen the rest. Gradle stops there too. The prototype compiles the module whole, so its list is the same as a clean build's. `sfah check` now gives the first errors at once and says so when the list may be incomplete; `--limit 0` gives the full one. In small modules this costs little: {Text.Seconds(detekt.Seconds(prototype, "break"))} in detekt.");

        Say("## Is the answer the same as the stock compiler's?");
        Say($"Yes in every comparison made. A checker edits three worktrees in turn and after each step compares the exit code and all errors and warnings with a clean Gradle build. The edits cover function bodies, signatures, new, deleted and moved files, dependencies and compiler options.");
        Text.Table(text, ["Project", "Steps compared", "Of them compile", "Refused", "Differences"],
            [["Sample, three modules", $"{sample.Compared}", $"{sample.Green}", $"{sample.Refused}", $"{sample.Mismatches}"], .. projects.Select(p => new[] { p.Subject.Title, $"{p.Verified.Compared}", $"{p.Verified.Green}", $"{p.Verified.Refused}", $"{p.Verified.Mismatches}" })]);
        string Fault(string name) => name switch
        {
            "options" => "compiler options left out of the key", "upstream" => "changes in other modules left out of the key", "warnings" => "old warnings kept for a recompiled file",
            "red" => "errors of a partial compilation trusted", "library" => "a library replaced under the same name", "inputs" => "a file the build scripts read left out",
            "damaged" => "damaged states on disk used", "hasty" => "the first errors called the full list", _ => throw new Refusal($"у нарочной ошибки {name} нет описания"),
        };
        Say($"To test the checker itself, {sample.Faults.Length} bugs were planted in the cache one at a time. It found all of them: {string.Join("; ", sample.Faults.Select(f => $"{Fault(f.Fault)}, at step {f.First}"))}. The replaced library showed itself as a compiler crash, not as a wrong answer. Some steps return to an earlier content, so the steps are not all different.");
        Say("This does not prove that no difference exists. The compiler's incremental mode is the same code Gradle users rely on, and any bug in it would reach us too.");

        Say("## What the prototype refuses or does not see");
        Say("""
            - Modules where Java and Kotlin are compiled together, and modules with KSP or kapt. Those need Java compilation or a source generator first, and Gradle has to answer. Sources generated only from build files, as in detekt, work.
            - Compiler options that point at a file inside the worktree, and library files stored inside the repository.
            - Android and Multiplatform, which were not studied. Android adds resource classes, a variant for each build type, and usually KSP. Multiplatform compiles shared source sets for several targets, and only the JVM part has this kind of incremental state.
            - Sources generated by the build are taken from the first worktree. If a generator writes the worktree's own path into them, the prototype does not notice.
            - Dependencies that change without a change in any file, such as snapshot versions, are noticed only when the plan is asked for again.
            - A build whose scripts start other programs or read something Gradle does not name: the plan is asked for again after any change to a file that is not a source.
            """);
        Say("The prototype only answers the question. It does not put classes into the worktree's `build` folder, so running tests still needs Gradle.");

        Say("## What a real product takes");
        Say("""
            The worker is now part of Software Factory at Home: the daemon starts it, `sfah check` recognises a Gradle build and runs Gradle when the worker refuses, and states survive a restart. How this works is in [architecture.md](architecture.md). What is left, roughly in this order:

            - Java next to Kotlin, then KSP. Many real projects need these, so without them the product covers few users.
            - The plan depends on internal members of the Kotlin Gradle plugin. Each plugin version needs a test, or JetBrains has to offer a public way.
            - Full builds: a Gradle plugin that takes classes from the worker, so that tests start sooner.

            As a rough estimate, not a measurement: Java and KSP are months of work for one developer.
            """);

        Say("## Upstream");
        Say("Checked in the sources of Kotlin 2.5.0 and in the main branch as of December 24, 2026. The public Build Tools API already offers what the prototype uses: a compiler session that stays open, incremental state that can be moved, and compilation without Gradle. Nothing was found there that starts a changed module from another worktree's state. The natural place for it is the Kotlin Gradle plugin: on a cache miss it could take the nearest cached state instead of compiling from zero.");

        Say("## Decisions for the architect");
        Say("""
            - Is it enough to build each new worktree once before handing it to an agent? This costs almost nothing and helps projects with large modules. It does not help with memory or with several agents at once.
            - If not, should Java and KSP support come before anything else? The measured projects need neither, which flatters the prototype.
            - Should the idea be proposed to JetBrains for the Gradle plugin? Nothing has been posted.
            """);
        return text.ToString().TrimEnd('\n') + "\n";
    }
}
