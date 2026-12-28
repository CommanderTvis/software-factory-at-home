#!/usr/bin/env dotnet
// Собирает docs/build-engine.md из данных с паспортом в engine/data. Все числа, и в тексте тоже, берутся из данных.
//   mise run engine:report               пересоздать документ
//   mise run engine:report -- --check    убедиться, что он соответствует данным, ничего не записывая
#:property PublishAot=false
#:include ../scripts/lib/Host.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run engine:report -- [--check]", [], ["--check"]);
    const string path = "docs/build-engine.md";
    var text = Page.Render();
    if (!options.Has("--check"))
        File.WriteAllText(Host.At(path), text);
    else if (!File.Exists(Host.At(path)) || File.ReadAllText(Host.At(path)) != text)
        throw new Refusal($"{path}: не соответствует данным, пересоздайте: mise run engine:report");
    Console.WriteLine(options.Has("--check") ? $"{path}: соответствует данным" : Host.At(path));
});

/// <summary>Таблица из engine/data. Без паспорта или с чужим содержимым не открывается.</summary>
internal sealed class Table
{
    public Dictionary<string, string>[] Rows { get; }

    /// <summary>Машина последнего захода из паспорта: числа разных машин в одну таблицу не попадают.</summary>
    public string Machine { get; }

    /// <param name="passport">Первый файл того же замера: паспорт лежит рядом с ним.</param>
    public Table(string name, string? passport = null)
    {
        var file = Host.At($"engine/data/{name}.tsv");
        var loaded = Provenance.Load(Host.At($"engine/data/{passport ?? name}.tsv"), file);
        var machine = loaded["sessions"]!.AsArray()[^1]!["machine"]!;
        Machine = FormattableString.Invariant($"{machine["cpu"]}, {machine["cores"]} cores, {machine["memory_gb"]} GB");
        var lines = File.ReadAllLines(file);
        var header = lines[0].Split('\t');
        Rows = [.. lines.Skip(1).Select(line => header.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }

    public Dictionary<string, string>[] Where(params (string Column, string Value)[] filter) => [.. Rows.Where(row => filter.All(f => row[f.Column] == f.Value))];

    public static double Number(Dictionary<string, string> row, string column) => double.Parse(row[column], CultureInfo.InvariantCulture);

    public double Sum(string column, params (string, string)[] filter) => Where(filter).Sum(row => Number(row, column));

    public double Median(string column, params (string, string)[] filter)
    {
        double[] sorted = [.. Where(filter).Select(row => Number(row, column)).Order()];
        if (sorted.Length == 0)
            throw new Refusal($"нет данных: {column} {string.Join(' ', filter)}");
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }
}

internal static class Page
{
    private static string Text(FormattableString text) => FormattableString.Invariant(text).ReplaceLineEndings("\n");

    private static string Seconds(double value) => value switch
    {
        < 0.095 => Text($"{value:0.00} s"),
        < 10 => Text($"{value:0.0} s"),
        _ => Text($"{value:0} s"),
    };

    private static string Memory(double megabytes) => megabytes >= 1000 ? Text($"{megabytes / 1024:0.0} GB") : Text($"{megabytes:0} MB");

    private static readonly (string Name, string Title)[] Hits =
    [
        ("nothing changed", "a. Same worktree, nothing changed"), ("nothing changed, everything restarted", "a. The same after the daemon was stopped"), ("outputs deleted", "b. Outputs deleted"),
        ("another worktree, equal content", "c. New worktree, equal content"), ("next worktree, equal content", "c. The next new worktree"), ("new commit, equal content", "c. New commit, equal content"),
        ("the previous commit again", "c. Back to the previous commit"),
    ];

    private static readonly (string Name, string Title)[] Everyday =
    [
        ("from zero", "First build, nothing cached"), ("method body, Nop.Core", "Method body in Nop.Core, which every project uses"), ("method body, Nop.Services", "Method body in Nop.Services"),
        ("method body, Nop.Web", "Method body in Nop.Web"), ("page, Nop.Web", "Razor page in Nop.Web"), ("new source file, Nop.Services", "New source file in Nop.Services"),
        ("project file, Nop.Core", "Edited project file of Nop.Core"), ("new worktree with one changed line", "New worktree that differs by one line"),
    ];

    private static readonly (string Name, string Title)[] OrchardSteps =
    [
        ("from zero", "First build, nothing cached"), ("nothing changed", "a. Same worktree, nothing changed"), ("another worktree, equal content", "c. New worktree, equal content"),
        ("another worktree, nothing changed", "The new worktree again"), ("method body, OrchardCore.Abstractions", "Method body in OrchardCore.Abstractions"), ("one test class", "One test class from the output folder"),
    ];

    /// <summary>Почему сборка ушла в цели: первая причина из записи, без путей.</summary>
    private static string Cause(string problem)
    {
        if (problem.Length == 0)
            return "";
        var reasons = new List<string>();
        foreach (Match match in Regex.Matches(problem, @"the task ([\w.]+) of \S*?/packages/([^/]+)/|the task ([\w.]+) of |it is not known what this program reads: \S*?/([^/ ,]+)[ ,]"))
            reasons.Add(match.Groups[4].Success ? $"`{match.Groups[4].Value}` uses the network or is unknown" : match.Groups[1].Success ? $"`{match.Groups[1].Value.Split('.')[^1]}` of {match.Groups[2].Value}" : $"`{match.Groups[3].Value.Split('.')[^1]}`, its own task");
        if (reasons.Count == 0)
            reasons.Add(Regex.Replace(problem.Contains(" s; ", StringComparison.Ordinal) ? problem[(problem.IndexOf(" s; ", StringComparison.Ordinal) + 4)..] : problem, @"/\S*/", ""));
        return string.Join("; ", reasons.Distinct()).Replace("|", "\\|");
    }

    public static string Render()
    {
        Table build = new("build"), memory = new("memory", "build"), parts = new("breakdown", "build"), clean = new("clean"), coverage = new("coverage"), evaluation = new("evaluation"),
            series = new("series"), faults = new("faults", "series"), repositories = new("repositories"), projects = new("projects", "repositories"), tasks = new("tasks", "repositories"),
            orchard = new("hits"), stock = new("stock");
        double Time(string side, string name) => build.Median("seconds", ("side", side), ("scenario", name));
        double Held(string state, string process) => memory.Where(("state", $"engine, {state}"), ("process", process)).Length == 0 ? 0 : memory.Median("mb", ("state", $"engine, {state}"), ("process", process));
        double Part(string scenario, string kind, string? name = null) => name is null ? parts.Sum("seconds", ("scenario", scenario), ("kind", kind)) : parts.Sum("seconds", ("scenario", scenario), ("kind", kind), ("name", name));
        var runs = build.Where(("side", "engine"), ("scenario", "from zero")).Length;
        var page = new StringBuilder();
        void Line(FormattableString text) => page.Append(Text(text)).Append('\n');

        Line($"# A build engine instead of MSBuild's");
        Line($"");
        Line($"Built by `mise run engine:report` from `engine/data/`, do not edit. Numbers are medians of {runs} runs unless a table says otherwise. The timings of nopCommerce come from {build.Machine}; a section measured elsewhere names its machine. Numbers of different machines are never compared.");
        Line($"");
        Line($"The engine serves `dotnet build` and `dotnet test` where a project puts our stand-in for `dotnet` first in PATH; `sfah build` calls it directly, and that is what the tables time. It reads the same project files as `dotnet build` and leaves the same files on disk. It keeps what it learned about a build and next time does only the work that a change needs. It works on Linux; elsewhere the stand-in replaces only the compiler.");
        Line($"");

        var slowest = Hits.MaxBy(hit => Time("engine", hit.Name));
        var over = Hits.Where(hit => Time("engine", hit.Name) > 5).ToArray();
        Line($"## When nothing relevant changed");
        Line($"");
        Line($"The rule is 5 seconds for the whole command. nopCommerce, 40 projects.");
        Line($"");
        Line($"| | `dotnet build` | `sfah build` |");
        Line($"|---|--:|--:|");
        foreach (var (name, title) in Hits)
            Line($"| {title} | {Seconds(Time("stock", name))} | {Seconds(Time("engine", name))} |");
        Line($"");
        if (over.Length == 0)
            Line($"All of them are inside the rule. The slowest takes {Seconds(Time("engine", slowest.Name))}.");
        else
            Line($"{over.Length} of {Hits.Length} break the rule, the slowest with {Seconds(Time("engine", slowest.Name))}. A new worktree or commit has another path or commit id in every assembly, so each one is rewritten and copied to all folders that use it. That is where the time goes.");
        Line($"");

        double Orchard(string side, string name) => orchard.Median("seconds", ("side", side), ("scenario", name));
        var orchardRuns = orchard.Where(("side", "engine"), ("scenario", "from zero")).Length;
        Line($"## OrchardCore: the same and another worktree, then an edit, a build and one test");
        Line($"");
        Line($"OrchardCore, {coverage.Where(("name", "orchard")).Select(row => row["projects"]).FirstOrDefault("?")} project builds, medians of {orchardRuns} runs on {orchard.Machine}. The edit is a statement inside `TextHelper.Truncate` in `OrchardCore.Abstractions`, which almost every project references; the test is the class `TextHelperTests`, started from the output folder.");
        Line($"");
        Line($"| | `dotnet build` | `sfah build` |");
        Line($"|---|--:|--:|");
        foreach (var (name, title) in OrchardSteps)
            Line($"| {title} | {Seconds(Orchard("stock", name))} | {Seconds(Orchard("engine", name))} |");
        double Cycle(string side) => Orchard(side, "method body, OrchardCore.Abstractions") + Orchard(side, "one test class");
        Line($"| Edit, build and one test together | {Seconds(Cycle("stock"))} | {Seconds(Cycle("engine"))} |");
        const string agent = "new worktree, edit, build, one test class";
        Line($"| **New worktree, the same edit, `dotnet build` and one test** | {Seconds(Orchard("stock", agent))} | {Seconds(Orchard("engine", agent))} |");
        var crowd = orchard.Rows.Select(row => row["scenario"]).First(name => name.EndsWith("at once, edit, build, one test class", StringComparison.Ordinal));
        var together = Orchard("engine", crowd);
        Line($"| **{crowd[..crowd.IndexOf(' ')]} new worktrees at once, each the same, until the last is ready** | not run | {Seconds(together)} |");
        Line($"");
        Line($"The plan is 4 minutes for a change, a build and a few tests in any number of worktrees. {crowd[..crowd.IndexOf(' ')]} at once {(together <= 240 ? "are inside it" : "break it")}; the processes held at most {Memory(orchard.Median("peak_mb", ("side", "engine"), ("scenario", crowd)))}.");
        Line($"");
        string[] hits = ["nothing changed", "another worktree, equal content"];
        var broke = hits.Where(name => Orchard("engine", name) > 5).ToArray();
        Line($"{(broke.Length == 0 ? $"Both full hits are inside the 5 seconds, the slower takes {Seconds(hits.Max(name => Orchard("engine", name)))}." : $"{string.Join(" and ", broke)} {(broke.Length == 1 ? "breaks" : "break")} the 5 seconds with {Seconds(broke.Max(name => Orchard("engine", name)))}.")} What the engine did is in the `work` column of `engine/data/hits.tsv`.");
        Line($"");
        Line($"On other repositories a new worktree can take longer: see [what is handed over](#what-the-engine-hands-over).");
        Line($"");

        Line($"## Everyday builds");
        Line($"");
        Line($"| nopCommerce | Target | `dotnet build` | `sfah build` | Faster |");
        Line($"|---|--:|--:|--:|--:|");
        foreach (var (name, title) in Everyday)
        {
            var goal = name.StartsWith("method body", StringComparison.Ordinal) ? "2 s" : name.StartsWith("new worktree", StringComparison.Ordinal) ? "5 s" : "";
            Line($"| {title} | {goal} | {Seconds(Time("stock", name))} | {Seconds(Time("engine", name))} | {Time("stock", name) / Time("engine", name):0.0}× |");
        }
        Line($"");
        Line($"New files, project files, resources and files that a target of the project reads still run MSBuild's targets, in a process that stays in memory. The edited project file shows what that costs.");
        Line($"");

        string[] states = ["one worktree", "two worktrees", "three worktrees", "four worktrees"];
        Line($"## Memory");
        Line($"");
        Line($"| Built worktrees | Engine host | Daemon | Worker with the compiler | Task processes |");
        Line($"|--:|--:|--:|--:|--:|");
        for (var i = 0; i < states.Length; i++)
            Line($"| {i + 1} | {Memory(Held(states[i], "engine host"))} | {Memory(Held(states[i], "daemon"))} | {Memory(Held(states[i], "worker with the compiler"))} | {Memory(Held(states[i], "MSBuild nodes"))} |");
        Line($"");
        Line($"The target was 300 MB for the first worktree and 50 MB for each next one, without the compiler. The records of what a build read live in the worker, together with the compiler, and are not measured apart. The compiler keeps within a quarter of the machine's memory.");
        Line($"");

        var largest = clean.Rows.Where(row => row["side"] == "engine" && row["case"] == "first").OrderByDescending(row => Table.Number(row, "lines")).ToArray();
        double Clean(string name, string side, string kind, string column = "seconds") => clean.Median(column, ("name", name), ("side", side), ("case", kind));
        var names = largest.Select(row => row["name"]).Distinct().ToArray();
        var broken = names.Where(name => Clean(name, "engine", "first") > 300).ToArray();
        Line($"## First builds and the five-minute rule");
        Line($"");
        Line($"No build may take longer than 5 minutes on 4 cores and 16 GB, a first one with an empty cache included. Packages are downloaded before the clock starts. One run each on {clean.Machine}.");
        Line($"");
        Line($"| Repository | C# lines | Project builds | `dotnet build` | `sfah build` | The same in warm processes | Compiler's CPU time | Peak memory | 5 minutes at about |");
        Line($"|---|--:|--:|--:|--:|--:|--:|--:|--:|");
        foreach (var name in names)
        {
            var (lines, first) = (Clean(name, "engine", "first", "lines"), Clean(name, "engine", "first"));
            Line($"| {name} | {lines:#,0} | {Clean(name, "engine", "first", "projects"):0} | {Seconds(Clean(name, "stock", "first"))} | {Seconds(first)} | {Seconds(Clean(name, "engine", "warm processes"))} | {Clean(name, "engine", "first", "compile_cpu") / Clean(name, "engine", "first", "cpu"):0%} | {Memory(Clean(name, "engine", "first", "peak_mb"))} | {Math.Round(lines * 300 / first / 10000) * 10000:#,0} lines |");
        }
        Line($"");
        Line($"{(broken.Length == 0 ? "None of them breaks the rule." : $"{string.Join(", ", broken)} {(broken.Length == 1 ? "breaks" : "break")} the rule.")} The last column assumes that time grows with the lines, which is rough: analyzers, source generators and the number of target frameworks matter as much as size.");
        Line($"");
        Line($"A first build is not faster with the engine: it runs every target, watches what each one reads and stores the result.");
        Line($"");

        Line($"## Where a stock build spends its time");
        Line($"");
        Line($"One run with a log, nopCommerce. Evaluation, tasks and targets are summed over all cores, so they exceed the wall time.");
        Line($"");
        Line($"| | Wall time | Evaluation | Five largest tasks |");
        Line($"|---|--:|--:|---|");
        foreach (var scenario in new[] { "from zero", "nothing changed", "method body, Nop.Core", "new worktree with one changed line" })
            Line($"| {char.ToUpperInvariant(scenario[0])}{scenario[1..]} | {Seconds(Part(scenario, "build"))} | {Seconds(Part(scenario, "evaluation"))} | {string.Join(", ", parts.Where(("scenario", scenario), ("kind", "task")).Take(5).Select(row => $"{row["name"]} {Seconds(Table.Number(row, "seconds"))}"))} |");
        Line($"");

        var all = projects.Rows.Length;
        bool None(Dictionary<string, string> row, params string[] columns) => columns.All(column => row[column] == "0");
        Line($"## What real projects use");
        Line($"");
        Line($"{repositories.Rows.Length} open repositories, {all} project builds, a project counted once for each target framework (surveyed on {repositories.Machine}).");
        Line($"");
        Line($"| | Project builds | Share |");
        Line($"|---|--:|--:|");
        foreach (var (title, count) in new[]
        {
            ("Only the targets of the SDK, nothing added by packages or the repository", projects.Rows.Count(row => None(row, "package_targets", "repository_targets", "execs", "foreign_tasks"))),
            ("No task from outside the SDK and no program started by a target", projects.Rows.Count(row => None(row, "execs", "foreign_tasks"))),
            ("At least one task from a package or the repository", projects.Rows.Count(row => row["foreign_tasks"] != "0")),
            ("At least one program started by a target", projects.Rows.Count(row => row["execs"] != "0")),
        })
            Line($"| {title} | {count} | {(double)count / all:0%} |");
        Line($"");
        Line($"The most common tasks from outside the SDK: {string.Join(", ", tasks.Rows.Where(row => row["origin"] != "sdk").OrderByDescending(row => Table.Number(row, "repositories")).ThenByDescending(row => Table.Number(row, "projects")).Take(6).Select(row => $"`{row["task"].Split('.')[^1]}` ({row["repositories"]} repositories, {row["projects"]} project builds)"))}.");
        Line($"");

        Line($"## The options");
        Line($"");
        Line($"| Option | Best it could do for \"nothing changed\" | What it covers | What each SDK release costs |");
        Line($"|---|---|---|---|");
        Line($"| Rewrite the evaluator and the targets in Rust | As fast as comparing files, {Seconds(Time("engine", "nothing changed"))} here | {(double)projects.Rows.Count(row => None(row, "package_targets", "repository_targets", "execs", "foreign_tasks")) / all:0%} of the project builds. Every other one needs MSBuild anyway | Port every changed target, task and property function |");
        Line($"| Keep MSBuild's evaluator, replace the scheduler and the common targets | Evaluation alone is {Seconds(Part("nothing changed", "evaluation"))} of CPU time, so more than {Seconds(Part("nothing changed", "evaluation") / 4)} on 4 cores unless its result is reused | The same {(double)projects.Rows.Count(row => None(row, "package_targets", "repository_targets", "execs", "foreign_tasks")) / all:0%} for the native targets | Port the common targets |");
        Line($"| **Keep MSBuild's evaluator and targets in memory, record what they read, reuse the result** | {Seconds(Time("engine", "nothing changed"))} measured | Every project; the reuse is as wide as the table below | Check a list of facts about SDK tasks |");
        Line($"");
        Line($"We built the last one. Once a build is recorded, an unchanged build needs neither evaluation nor targets, so a faster evaluator would save time only where the targets run. The edited project file above, {Seconds(Time("engine", "project file, Nop.Core"))}, is the most that native targets could still improve.");
        Line($"");

        Line($"## How it works");
        Line($"");
        Line($"A Rust daemon answers the command. One C# worker per SDK version holds the compiler and the records of past builds. A second process, the engine host, runs MSBuild's own evaluator and targets from that SDK.");
        Line($"");
        Line($"During a build with targets, a small library notes every file that the host and the programs it starts read, look for, list or write. Together with the parameters of each task this gives a record: inputs, outputs, compiler commands and copies. The results go to a store by content that all worktrees share. The next build takes the first of these that fits:");
        Line($"");
        Line($"1. Nothing in the record changed: answer at once. If only outputs are missing, put them back from the store.");
        Line($"2. Only sources or copied files changed: compile those projects, compile the projects that depend on them if the public part changed, and copy the results.");
        Line($"3. The worktree is new, or on a new commit: take the outputs of a built one, replace its path and commit id everywhere, then go on as in 2.");
        Line($"4. Anything else: run MSBuild's targets in the host. The engine says why.");
        Line($"");
        Line($"When the engine cannot tell what a file affects, it goes to step 4. If the host itself fails, plain `dotnet build` runs, and the command says so.");
        Line($"");

        var built = coverage.Where(("stock", "builds"));
        int Count(string column, string value) => built.Count(row => row[column] == value);
        var refused = built.Count(row => row["engine"] != "builds");
        Line($"## What the engine hands over");
        Line($"");
        if (built.Any(row => row["edit_same"].StartsWith("as a second", StringComparison.Ordinal)))
            Line($"\"As a second stock build\" means that a clean stock build differs, and stock MSBuild that builds, takes the edit and builds again writes the same files as the engine: the project creates a folder during its first build, and the next build lists it.");
        Line($"{built.Length} of {coverage.Rows.Length} repositories build with `dotnet build` here; the others fail without us too: {string.Join(", ", coverage.Rows.Where(row => row["stock"] != "builds").Select(row => row["name"]))}. The engine refused {refused} of the {built.Length}.");
        Line($"");
        Line($"The reuse is narrower. After an edit inside a method {Count("edit", "quick")} of {built.Length} repositories avoid the targets, in a new worktree {Count("worktree", "quick")}. For the rest MSBuild's targets run: the result is right, but slow.");
        Line($"");
        Line($"| Repository | Project builds | Nothing changed | Edit | New worktree | Files that differ from stock | Why the targets run |");
        Line($"|---|--:|---|---|---|--:|---|");
        foreach (var row in built)
            Line($"| {row["name"]} | {row["projects"]} | {(row["again"] == "nothing" ? "reused" : row["again"])} | {(row["edit"] == "quick" ? "reused" : row["edit"])} | {(row["worktree"] == "quick" ? "reused" : row["worktree"])} | {row["differences"]}{(row["edit_same"] == "yes" && row["worktree_same"] == "yes" ? "" : $", edit: {row["edit_same"]}, worktree: {row["worktree_same"]}")} | {Cause(row["problem"])} |");
        Line($"");

        Line($"## Is the result the same");
        Line($"");
        Line($"Every comparison is with a clean `dotnet build` at the same path. Everything in `bin` and everything in `obj` that anyone but MSBuild itself reads must be equal byte for byte. Files that two stock builds write differently are compared by what is not random in them.");
        Line($"");
        Line($"| Check | Size | Result |");
        Line($"|---|---|---|");
        Line($"| Properties, items and packages against `dotnet msbuild -getProperty -getItem` | {evaluation.Rows.Length} repositories, {evaluation.Sum("evaluations"):#,0} evaluations, {evaluation.Sum("properties"):#,0} properties, {evaluation.Sum("items"):#,0} items | {evaluation.Sum("differences"):0} differences |");
        Line($"| First build, edit and new worktree of real repositories | {built.Length} repositories | {built.Count(row => row["differences"] != "0" || row["edit_same"].StartsWith("no", StringComparison.Ordinal) || row["worktree_same"].StartsWith("no", StringComparison.Ordinal))} with a difference |");
        Line($"| Random edits in two worktrees at once, with builds killed in between, SDK {string.Join(" and ", series.Rows.Select(row => row["sdk"]).Distinct())} | {series.Rows.Select(row => (row["sdk"], row["seed"])).Distinct().Count()} series, {series.Sum("builds"):#,0} builds, {series.Sum("interrupted"):0} killed | {series.Sum("compared"):#,0} compared, {series.Where(("wrong", "1")).Select(row => (row["sdk"], row["seed"])).Distinct().Count()} series wrong, {series.Sum("refused"):0} refused |");
        Line($"| Bugs planted in the engine | {faults.Where(("planted", "yes")).Length} | {faults.Where(("planted", "yes"), ("found", "yes")).Length} found, {faults.Where(("planted", "no"), ("found", "yes")).Length} false alarms |");
        Line($"");
        Line($"A file is compared loosely only where repeated clean stock builds of that very file came out different. Then the comparison looks at what stays the same: the type, member and reference names of an assembly, a JSON file without hashes and times. The table shows it for the repositories where stock was suspected to be random, {stock.Rows.Select(row => row["runs"]).FirstOrDefault("?")} clean stock builds each on {stock.Machine}, alternating a shared compiler server with a new compiler process per project.");
        Line($"");
        Line($"| Repository | Output files | Files that differ between stock builds | Compared by presence only | Loose part differs too |");
        Line($"|---|--:|---|--:|--:|");
        foreach (var group in stock.Rows.GroupBy(row => row["name"]))
        {
            var varying = group.Where(row => row["file"] != "-").ToArray();
            var listed = string.Join(", ", varying.Take(6).Select(row => $"`{row["file"].Replace("|", "\\|")}` ({row["versions"]} versions)")) + (varying.Length > 6 ? $" and {varying.Length - 6} more" : "");
            Line($"| {group.Key} | {group.First()["outputs"]} | {(varying.Length == 0 ? "none" : listed)} | {varying.Count(row => row["compared_by"] == "presence only")} | {varying.Count(row => row["loose_versions"] != "1")} |");
        }
        Line($"");
        Line($"Files compared by presence only, and files whose loose part still differs between stock builds, are where a difference of the engine would go unseen.");
        Line($"");

        Line($"## What a new SDK release needs");
        Line($"");
        Line($"The host is MSBuild itself, so nothing of its language is ported. These facts about the SDK are written in our code and have to be checked again:");
        Line($"");
        Line($"- which SDK tasks look at file names only, at types only or at versions only (`engine/host/src/Knowledge.cs`);");
        Line($"- where a path or commit is hidden in a hash: the `Hash` task, the folder of package sources, the namespace of the xUnit entry point (`worker/src/Engine/PlaceHash.cs`). The engine recomputes the old value first and refuses if it does not match;");
        Line($"- how `CopyRefAssembly`, `WriteCodeFragment`, Source Link and the SDK's own generators behave;");
        Line($"- the parts of MSBuild that we replace: `TargetBuilder` and `TaskBuilder` (`engine/host/src`);");
        Line($"- which library calls a package task may make and still count as harmless (`TaskCode.cs`).");
        Line($"");
        Line($"The proof below is the check: it fails when one of them no longer holds.");
        Line($"");

        Line($"## Limits");
        Line($"");
        Line($"- Watching files works on Linux only. On macOS and Windows the stand-in does not use the engine. Nothing was tested there.");
        Line($"- An assembly with its debug data embedded cannot be moved to another worktree yet, it is compiled again.");
        Line($"- The SDK writes the time of every file under `wwwroot` into its lists of static web assets. In a new worktree these lists keep the times of the worktree they came from. The names, sizes, content hashes and the hash of the list are those of a clean build.");
        Line($"- When one project needs the targets, they run for the whole solution.");
        Line($"- A target that runs a program on every build does not run it again when nothing it read has changed.");
        Line($"- The store is never cleaned.");
        Line($"");

        Line($"## Repeat it");
        Line($"");
        Line($"| Command | What it does |");
        Line($"|---|---|");
        Line($"| `mise run engine:study -- survey` | Builds the repositories with a log and counts targets and tasks |");
        Line($"| `mise run engine:study -- measure --runs {runs}` | Times and memory on nopCommerce |");
        Line($"| `mise run engine:study -- hits --runs {orchardRuns}` | Full hits and edit-build-test on OrchardCore |");
        Line($"| `mise run engine:study -- clean {string.Join(' ', names)}` | First builds of large repositories |");
        Line($"| `mise run engine:proof -- all` | Random series and planted bugs |");
        Line($"| `mise run engine:proof -- repositories` | Real repositories, several hours |");
        Line($"| `mise run engine:proof -- evaluation` | Properties, items and packages |");
        Line($"| `mise run engine:proof -- stock --runs {stock.Rows.Select(row => row["runs"]).FirstOrDefault("4")} {string.Join(' ', stock.Rows.Select(row => row["name"]).Distinct())}` | Repeated clean stock builds for randomness |");
        Line($"| `mise run engine:report -- --check` | Compares this page with the data |");
        return page.ToString();
    }
}
