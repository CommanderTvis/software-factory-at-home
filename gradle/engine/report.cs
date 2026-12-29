#!/usr/bin/env dotnet
// Собирает docs/gradle-builds.md из результатов замера и сверки с паспортами. Все числа, и в тексте тоже, берутся из данных.
//
//   mise run gradle:report               пересоздать документ
//   mise run gradle:report -- --check    убедиться, что он соответствует данным, ничего не записывая
#:property PublishAot=false
#:include lib/Work.cs
#:include ../../scripts/lib/Options.cs

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:report -- [--check]", [], ["--check"]);
    var text = Page.Render();
    var target = Host.At("docs/gradle-builds.md");
    if (!options.Has("--check"))
        File.WriteAllText(target, text);
    else if (!File.Exists(target) || File.ReadAllText(target) != text)
        throw new Refusal("docs/gradle-builds.md: не соответствует данным, пересоздайте: mise run gradle:report");
    Console.WriteLine(options.Has("--check") ? "docs/gradle-builds.md: соответствует данным" : target);
});

internal static class Data
{
    private static string Folder => Host.At("gradle/engine/results");

    /// <summary>Строки таблицы. Без паспорта или с изменёнными данными — отказ.</summary>
    public static List<Dictionary<string, string>> Rows(string name, string? passport = null)
    {
        var path = Path.Combine(Folder, name);
        if (!File.Exists(path))
            return [];
        Provenance.Load(Path.Combine(Folder, passport ?? name));
        var lines = File.ReadAllLines(path);
        var names = lines[0].Split('\t');
        // Сообщение о расхождении бывает в несколько строк, продолжения колонок не имеют.
        return [.. lines.Skip(1).Where(line => line.Split('\t').Length == names.Length).Select(line => names.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }

    public static double Number(this Dictionary<string, string> row, string name) => double.Parse(row[name], CultureInfo.InvariantCulture);

    public static double Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        return sorted.Length == 0 ? double.NaN : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
    }

    public static string Seconds(double value) => double.IsNaN(value) ? "–" : value.ToString(value < 1 ? "0.00" : value < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + " s";

    public static string Gb(double megabytes) => double.IsNaN(megabytes) ? "–" : (megabytes / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    public static string Times(double value) => double.IsNaN(value) ? "–" : value.ToString(value < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + "x";
}

/// <summary>Замер одного проекта: сток и движок.</summary>
internal sealed class Measured(Project project)
{
    public Project Project { get; } = project;
    private readonly List<Dictionary<string, string>> stock = Data.Rows($"{project.Name}.stock.tsv"), engine = Data.Rows($"{project.Name}.engine.tsv");
    private readonly List<Dictionary<string, string>> stockSplit = Data.Rows($"{project.Name}.stock.split.tsv", $"{project.Name}.stock.tsv"), engineSplit = Data.Rows($"{project.Name}.engine.split.tsv", $"{project.Name}.engine.tsv");

    public bool Exists => stock.Count > 0 && engine.Count > 0;

    public double Of(bool ours, string name, int worktrees = 1, string column = "seconds") =>
        Data.Median((ours ? engine : stock).Where(r => r["case"] == name && r["worktrees"] == $"{worktrees}").Select(r => r.Number(column)));

    public double Most(bool ours, int worktrees, string column) =>
        (ours ? engine : stock).Where(r => r["worktrees"] == $"{worktrees}" && r["case"] is "edit" or "group-first" && r["worktrees"] == $"{worktrees}").Select(r => r.Number(column)).DefaultIfEmpty(double.NaN).Max();

    /// <summary>Доли одного шага: по каждой части медиана, затем все вместе.</summary>
    public List<(string Part, string Class, double Seconds)> Split(bool ours)
    {
        var rows = ours ? engineSplit : stockSplit;
        var steps = rows.Select(r => (r["round"], r["step"])).Distinct().ToArray();
        return [.. rows.GroupBy(r => (r["part"], r["class"]))
            .Select(g => (g.Key.Item1, g.Key.Item2, Data.Median(steps.Select(s => g.Where(r => (r["round"], r["step"]) == s).Sum(r => r.Number("seconds"))))))
            .Where(p => p.Item3 > 0).OrderByDescending(p => p.Item3)];
    }
}

/// <summary>Чья это часть времени. Правило общее: по тому, чей класс у задачи.</summary>
internal static class Owner
{
    public static string Kind(string part, string type) => part switch
    {
        "client and connection" => "client",
        "configuration" => "configuration",
        "start of the test JVM" or "end of the test JVM and reports" => "test JVM",
        "search for tests" => "finding tests",
        "the tests themselves" => "tests",
        "end of the build" or "between tasks" => "rest of Gradle",
        _ when type.Contains("Compile", StringComparison.Ordinal) => "compilers",
        _ when type.StartsWith("org.gradle.", StringComparison.Ordinal) => "rest of Gradle",
        _ => "plugins",
    };
}

internal static class Page
{
    private static readonly int[] Counts = [1, 2, 4, 8];

    public static string Render()
    {
        Measured[] all = [.. Project.All().Where(p => p.Tasks.Length > 0).Select(p => new Measured(p)).Where(m => m.Exists)];
        if (all.Length == 0)
            throw new Refusal("в gradle/engine/results нет замеров");
        var largest = all.First(m => m.Project.Name == "otel");
        var text = new StringBuilder();
        void Line(string line = "") => text.Append(line).Append('\n');
        void Table(string[] head, IEnumerable<string[]> rows)
        {
            Line($"| {string.Join(" | ", head)} |");
            Line($"|{string.Concat(head.Select(_ => "---|"))}");
            foreach (var row in rows)
                Line($"| {string.Join(" | ", row)} |");
            Line();
        }
        string Both(Measured m, string name, int worktrees = 1) => $"{Data.Seconds(m.Of(false, name, worktrees))} → {Data.Seconds(m.Of(true, name, worktrees))}";

        Line("# Gradle builds for many worktrees");
        Line();
        Line($"`sfah gradle` runs a project's own build scripts and plugins in a patched Gradle {Pins.GradleVersion}. One process serves all worktrees of a repository, and a worktree takes from its neighbours what they have already done. The tables compare it with stock Gradle at its best settings (build cache, configuration cache, parallel, warm daemon) on 4 cores with a 14 GB limit. Every cell is stock → `sfah gradle`, the median of all runs.");
        Line();
        Line("## Nothing changed");
        Line();
        Line($"The bar is 5 s for the whole command, whatever the size of the project. The largest project here is first. \"New worktree\" is another worktree with the same files, never built. Both sides run with Gradle's own build cache on, so with the outputs deleted and in a new worktree the test itself does not run: its result comes from that cache, with stock Gradle and with ours. In all tables with an edit the tests run.");
        Line();
        Measured[] ordered = [largest, .. all.Where(m => m != largest)];
        Measured[] hitOnly = [.. Project.All().Where(p => p.Tasks.Length == 0 && p.HitTasks.Length > 0).Select(p => new Measured(p)).Where(m => m.Exists)];
        Measured[] hitsOrdered = [.. hitOnly, .. ordered];
        Table(["Project", "Same worktree", "Outputs deleted", "New worktree"], hitsOrdered.Select(m => new[] { m.Project.Title, Both(m, "hit-same-warm"), Both(m, "hit-deleted-warm"), Both(m, "hit-worktree-warm") }));
        Line("The same after the background process was stopped, so that the command has to start it first:");
        Line();
        Table(["Project", "Same worktree", "Outputs deleted", "New worktree"], hitsOrdered.Select(m => new[] { m.Project.Title, Both(m, "hit-same-restarted"), Both(m, "hit-deleted-restarted"), Both(m, "hit-worktree-restarted") }));
        text.Append(Notes.Hits(hitsOrdered));
        Line("## One line changed, build, a few tests");
        Line();
        Line("Time until the last of the worktrees is done, each with an edit of its own:");
        Line();
        Table(["Project", .. Counts.Select(n => n == 1 ? "1 worktree" : $"{n} worktrees")], ordered.Select(m => (string[])[m.Project.Title, .. Counts.Select(n => Both(m, "edit", n))]));
        Line("Peak memory of all processes together during those steps, and the number of Gradle processes at the end with the most worktrees:");
        Line();
        Table(["Project", .. Counts.Select(n => n == 1 ? "1 worktree" : $"{n} worktrees"), "Processes"], ordered.Select(m => (string[])[m.Project.Title,
            .. Counts.Select(n => $"{Data.Gb(m.Most(false, n, "peak_pss_mb"))} → {Data.Gb(m.Most(true, n, "peak_pss_mb"))}"), $"{m.Most(false, Largest(m, false), "daemons")} → {m.Most(true, Largest(m, true), "daemons")}"]));
        text.Append(Notes.Steps(ordered));
        Line("## The first edit in a new worktree");
        Line();
        Line("A neighbour is built, the new worktree has one changed line. The first build on the machine, with an empty cache and without a neighbour, stands beside it.");
        Line();
        Table(["Project", "New worktree, one line changed", "First build of all"], ordered.Select(m => new[] { m.Project.Title, Both(m, "new-edit"), Both(m, "first") }));
        text.Append(Notes.New(ordered));
        Line("## Where the time of a step goes");
        Line();
        Line("One worktree, warm, from Gradle's own log of operations. \"Ours\" is Gradle, the start of processes, compilers and the search for tests. \"Theirs\" is the tests themselves and tasks whose class belongs to a plugin.");
        Line();
        string[] kinds = ["client", "configuration", "compilers", "test JVM", "finding tests", "rest of Gradle", "tests", "plugins"];
        Table(["Project", "", .. kinds.Select(k => k is "tests" or "plugins" ? $"theirs: {k}" : k)], ordered.SelectMany(m => new[] { false, true }.Select(ours => (string[])[ours ? "" : m.Project.Title, ours ? "`sfah gradle`" : "stock",
            .. kinds.Select(k => Data.Seconds(m.Split(ours).Where(p => Owner.Kind(p.Part, p.Class) == k).Sum(p => p.Seconds)))])));
        text.Append(Notes.Split(ordered));
        text.Append(Notes.Clean());
        text.Append(Notes.How());
        text.Append(Notes.Proof());
        text.Append(Notes.Left(ordered));
        Line("## Repeat it");
        Line();
        Line("On Linux x64 with 4 cores and 16 GB: `mise run gradle:measure` repeats the tables, with `-- --clean` the clean builds, with `-- --hits` the full-hit subjects, `mise run gradle:verify` the comparison, with `-- --bugs` the planted bugs. On macOS and Linux: `mise run gradle:test` runs the cross-platform end-to-end checks. `mise run gradle:report -- --check` checks this page against the data in [`gradle/engine/results`](../gradle/engine/results).");
        return text.ToString();
    }

    private static int Largest(Measured m, bool ours) => Counts.Last(n => !double.IsNaN(m.Most(ours, n, "daemons")));
}

/// <summary>Текст между таблицами. Утверждение, которое зависит от чисел, проверяет их и меняется вместе с ними.</summary>
internal static class Notes
{
    private static readonly string[] HitCases = ["hit-same-warm", "hit-deleted-warm", "hit-worktree-warm", "hit-same-restarted", "hit-deleted-restarted", "hit-worktree-restarted"];

    private static string Said(string name) => name switch
    {
        "hit-same-warm" => "same worktree",
        "hit-deleted-warm" => "outputs deleted",
        "hit-worktree-warm" => "new worktree",
        "hit-same-restarted" => "same worktree after a restart",
        "hit-deleted-restarted" => "outputs deleted after a restart",
        _ => "new worktree after a restart",
    };

    public static string Hits(Measured[] all)
    {
        var over = all.SelectMany(m => HitCases.Select(c => (m.Project.Title, Case: c, Seconds: m.Of(true, c)))).Where(x => x.Seconds > 5).OrderByDescending(x => x.Seconds).ToArray();
        var settle = all.Select(m => (m.Project.Title, Seconds: m.Of(true, "settle"))).MaxBy(x => x.Seconds);
        var warm = over.Any(x => x.Case.EndsWith("warm", StringComparison.Ordinal));
        return (over.Length == 0
                ? "All of them stay below 5 s.\n\n"
                : $"{over.Length} of {all.Length * HitCases.Length} cases are above 5 s, each of them a defect: {string.Join("; ", over.Select(x => $"{x.Title}, {Said(x.Case)}: {Data.Seconds(x.Seconds)}"))}." +
                    (warm ? "" : " All of them start a new process first: the JVM loads and compiles Gradle's own code again. That part belongs to the work on [Gradle as a native image](../gradle/native).") + "\n\n") +
            $"A configuration is shared only after a proof, which runs while the machine is idle after the first build and took up to {Data.Seconds(settle.Seconds)} ({settle.Title}). A new worktree that builds earlier configures itself, as with stock Gradle.\n\n";
    }

    public static string Steps(Measured[] all)
    {
        var half = all.Count(m => m.Of(true, "edit") <= m.Of(false, "edit") / 2);
        var worst = all.Where(m => !double.IsNaN(m.Of(true, "edit", 8))).MaxBy(m => m.Of(true, "edit", 8));
        var text = $"The target was half of stock's time for one worktree. {(half == 0 ? "No project" : $"{half} of {all.Length} projects")} reach{(half <= 1 ? "es" : "")} it; the split below shows what the rest is.";
        if (worst is not null)
            text += $" The slowest group of 8 is {worst.Project.Title}: {Data.Seconds(worst.Of(true, "edit", 8))}, against a target of 240 s.";
        // Память на каждый следующий worktree: у стока это доля нового демона.
        var parts = all.Select(m => (m.Project.Title, Stock: (m.Most(false, 4, "peak_pss_mb") - m.Most(false, 1, "peak_pss_mb")) / 3, Ours: (m.Most(true, 4, "peak_pss_mb") - m.Most(true, 1, "peak_pss_mb")) / 3))
            .Where(p => !double.IsNaN(p.Stock) && !double.IsNaN(p.Ours)).ToArray();
        if (parts.Length > 0)
            text += $" From 1 to 4 worktrees each further one adds {string.Join(", ", parts.Select(p => $"{Data.Gb(p.Stock)} → {Data.Gb(p.Ours)} ({p.Title})"))}.";
        return text + " A dash means that stock ran out of the 14 GB.\n\n";
    }

    public static string New(Measured[] all)
    {
        var over = all.Where(m => m.Of(true, "new-edit") - m.Of(true, "edit") > 5).ToArray();
        return $"The target was 5 s plus the work of the edit itself. {(over.Length == 0 ? "All projects reach it." : $"Above it: {string.Join(", ", over.Select(m => $"{m.Project.Title} ({Data.Seconds(m.Of(true, "new-edit"))}, the edit alone {Data.Seconds(m.Of(true, "edit"))})"))}.")}\n\n";
    }

    public static string Split(Measured[] all)
    {
        var plugins = all.SelectMany(m => m.Split(true).Where(p => Owner.Kind(p.Part, p.Class) == "plugins" && p.Seconds >= 0.1).Select(p => (m.Project.Title, p.Part, p.Class, p.Seconds))).ToArray();
        return (plugins.Length == 0
                ? "No task of a plugin takes 0.1 s or more in this step.\n\n"
                : $"Tasks of plugins that take 0.1 s or more: {string.Join("; ", plugins.Select(p => $"`{p.Part}` of {p.Title}, class `{p.Class}`, {Data.Seconds(p.Seconds)}"))}.\n\n") +
            "The time of parallel tasks is divided between them, so every row adds up to the whole step. The log itself costs time, therefore the sums are a little above the tables before.\n\n";
    }

    public static string Clean()
    {
        var rows = Project.All().Where(p => p.CleanTasks.Length > 0)
            .Select(p => (Project: p, Stock: Data.Rows($"{p.Name}.clean.stock.tsv"), Engine: Data.Rows($"{p.Name}.clean.engine.tsv"))).Where(r => r.Stock.Count > 0 || r.Engine.Count > 0).ToArray();
        if (rows.Length == 0)
            return "";
        var text = new StringBuilder("## A whole project from nothing\n\nThe bar is 5 minutes, with everything downloaded but nothing built, no cache and no running process.\n\n| Project | Stock | `sfah gradle` | CPU time of `sfah gradle` | Peak memory of `sfah gradle` |\n|---|---|---|---|---|\n");
        double Of(List<Dictionary<string, string>> data, string column) => Data.Median(data.Select(r => r.Number(column)));
        foreach (var (project, stock, engine) in rows)
            text.Append($"| {project.Title} | {Data.Seconds(Of(stock, "seconds"))} | {Data.Seconds(Of(engine, "seconds"))} | {Data.Seconds(Of(engine, "cpu_s"))} | {Data.Gb(Of(engine, "peak_pss_mb"))} |\n");
        text.Append('\n');
        foreach (var (project, _, _) in rows)
        {
            var split = Data.Rows($"{project.Name}.clean.engine.split.tsv", $"{project.Name}.clean.engine.tsv");
            if (split.Count == 0)
                continue;
            var rounds = split.Select(r => r["round"]).Distinct().Count();
            var parts = split.GroupBy(r => r["part"] is "configuration" or "client and connection" or "end of the build" or "between tasks" ? r["part"] : r["class"].Split('.')[^1])
                .Select(g => (Name: g.Key, Seconds: g.Sum(r => r.Number("seconds")) / rounds)).OrderByDescending(p => p.Seconds).Take(6);
            text.Append($"{project.Title}, by size: {string.Join(", ", parts.Select(p => $"{(p.Name.Contains(' ') || p.Name == "configuration" ? p.Name : $"`{p.Name}`")} {Data.Seconds(p.Seconds)}"))}.\n\n");
        }
        return text.ToString();
    }

    public static string How() => """
        ## How it works

        - The command is a small native program. It sends the build to the running Gradle process over a local socket. It uses a protocol of its own, not that of stock Gradle's client, because that one is made of serialized Java objects. The first build of a process and unusual cases go through stock Gradle's client.
        - One process builds for all worktrees, one build after another. A second process starts only for other JVM settings or for a build that is started by a build. If less than 4 GB is free, builds of different processes wait for each other, at most 60 s.
        - A configuration (what Gradle remembers after running the build scripts) is stored without the folder's path. Before a neighbour may use it, two copies of the worktree in different folders are configured, and their results have to be equal except for the path. Everything the build scripts read is checked again at every use.
        - An output is taken from a neighbour when all inputs are equal and the author of the task promises that the declared inputs are complete: the task is cacheable, or it is only not worth caching. If an input contains the path of the worktree, the task has to give the same bytes twice, in two folders. An output that contains the path of its worktree is never shared.
        - Tests, `Exec`, `JavaExec` and verification tasks of plugins never take a result from a neighbour, because they can depend on the clock, the network or files that nobody declared. A test is skipped only where stock Gradle skips it: its inputs have not changed in this worktree, or the user has switched on Gradle's own build cache and it has the result.
        - A process for the next tests starts in advance and waits with Gradle's own classes loaded. It is used only if command, environment and every file on its class path are the same as when it started. A process never runs tests twice.


        """;

    public static string Proof()
    {
        var folder = Host.At("gradle/engine/results");
        var files = Directory.GetFiles(folder, "verify.*.tsv").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray();
        var rows = files.SelectMany(f => Data.Rows(f)).ToArray();
        var wrong = rows.Count(r => r["difference"] != "");
        var bugs = Data.Rows("bugs.tsv");
        string[] own = ["traps", "sample", "java", "service"];
        // У файлов сверки с другой версией Gradle она в конце имени: проект от этого не становится другим.
        var projects = files.Select(f => Regex.Replace(f["verify.".Length..^".tsv".Length], @"-\d+\.\d+(\.\d+)?$", "")).Distinct().ToArray();
        var open = projects.Count(n => !own.Contains(n));
        return "## Is the result the same?\n\n" +
            $"`mise run gradle:verify` makes random edits in three worktrees that take work from each other and compares each step with a clean stock build of the same files under the same path: exit code, task outcomes, messages, test results and every output file. {projects.Length} projects, {open} of them other open projects with their own plugins, {rows.Length} steps, {rows.Sum(r => (long)r.Number("files")):N0} file comparisons, {(wrong == 0 ? "no difference" : $"{wrong} steps with a difference")}. {rows.Sum(r => (long)r.Number("unstable")):N0} files could not be compared byte for byte, because stock Gradle does not repeat them itself. Lines of test reports are compared without their order, because tests that run at the same time are written in any order.\n\n" +
            $"In {rows.Count(r => r.GetValueOrDefault("lost_by_cache", "0") != "0")} steps files were missing that stock Gradle's own cache does not return either. In {rows.Count(r => r.GetValueOrDefault("incremental", "0") != "0")} steps class files differed from a clean build but were byte for byte what stock Gradle's incremental compiler writes after the same edit.\n\n" +
            (bugs.Count == 0 ? "" : $"{bugs.Count} bugs were planted into the engine one at a time, among them stale outputs, a wrong path and success where stock fails. The comparison found {bugs.Count(b => b["difference"] != "NOT FOUND")} of them.\n\n") +
            Coverage();
    }

    /// <summary>Что сверяется и что проекту нужно: по verify.json, чтобы таблица не расходилась с ним.</summary>
    private static string Coverage()
    {
        var rows = JsonNode.Parse(File.ReadAllText(Host.At("gradle/engine/verify.json")))!.AsObject().Select(p =>
        {
            var subject = p.Value!.AsObject();
            var gradle = (string?)subject["gradle"] ?? Pins.Primary;
            var jdk = (string?)subject["jdk"] ?? (string?)Pins.Versions[gradle]?["jdk"] ?? "25";
            var tests = subject["tasks"]!.AsArray().Any(t => Regex.IsMatch((string)t!, "(^|:)(test|jvmTest)$"));
            return $"| {p.Key} | {gradle}{(Pins.Versions.ContainsKey(gradle) ? "" : " (not covered)")} | {jdk} | {(tests ? "yes" : "no")} | {(string?)subject["note"] ?? ""} |";
        });
        return "The subjects of [`verify.json`](../gradle/engine/verify.json). Gradle is the version the subject is compared with, JDK the one Gradle runs on.\n\n" +
            "| Subject | Gradle | JDK | Runs tests | Known obstacle or limit |\n|---|---|---|---|---|\n" + string.Join('\n', rows) + "\n\n";
    }

    public static string Left(Measured[] all)
    {
        var rows = Directory.GetFiles(Host.At("gradle/engine/results"), "verify.*.tsv").SelectMany(f => Data.Rows(Path.GetFileName(f))).Where(r => r["exit"] == "0").ToArray();
        var later = rows.Where(r => r["step"] != "1").ToArray();
        return "## What is still left to stock Gradle\n\n" +
            $"- Configuring: {later.Count(r => r["configuration"] == "calculated")} of {later.Length} steps after the first one ran the build scripts, because one of them had changed, because the project does not support the configuration cache, or because the proof had failed or was not finished. A proof fails, for example, when a script writes a time, a random number or the name of its folder into the configuration.\n" +
            "- Tests and other checks, tasks that declare no inputs or outputs, and tasks that do not promise complete inputs: they run in every worktree.\n" +
            "- Builds without Gradle's build cache, which is Gradle's default, get no outputs of tasks from neighbours. Compilers still start from the nearest state.\n" +
            "- Tests with a Java agent other than JaCoCo's start a new process, and so does the first test run after another module's jar has changed while JaCoCo is on.\n" +
            "- Folders whose path has characters outside `A-Z a-z 0-9 / . _ ~ + -` do not share configurations.\n" +
            $"- Projects pinned to a Gradle version that is not covered are built by their own Gradle, and the command says so. Covered are all releases of {string.Join(", ", Pins.Versions.Select(v => string.Join('.', v.Key.Split('.')[..2])).Distinct().OrderBy(v => Version.Parse(v)))}.\n\n";
    }
}
