#!/usr/bin/env dotnet
// Собирает docs/gradle-restore.md из результатов замеров и сверки с паспортами. Все числа берутся из данных.
//
//   mise run gradle:restore:report               пересоздать документ
//   mise run gradle:restore:report -- --check    убедиться, что он соответствует данным, ничего не записывая
#:property PublishAot=false
#:include lib/Lab.cs
#:include lib/Split.cs

using System.Globalization;
using System.Text;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:restore:report -- [--check]", [], ["--check"]);
    var target = Host.At("docs/gradle-restore.md");
    var text = new Page(Host.At("gradle/restore/results")).Render();
    if (!options.Has("--check"))
        File.WriteAllText(target, text);
    else if (!File.Exists(target) || File.ReadAllText(target) != text)
        throw new Refusal("docs/gradle-restore.md: не соответствует данным, пересоздайте: mise run gradle:restore:report");
    Console.WriteLine(options.Has("--check") ? "docs/gradle-restore.md: соответствует данным" : target);
});

/// <summary>Таблица с паспортом: данные, изменённые после замера, не принимаются.</summary>
internal sealed class Data
{
    private readonly List<Dictionary<string, string>> rows;

    public Data(string folder, string first, string? name = null)
    {
        var path = Path.Combine(folder, name ?? first);
        Provenance.Load(name is null ? [path] : [Path.Combine(folder, first), path]);
        var lines = File.ReadAllLines(path);
        var names = lines[0].Split('\t');
        rows = [.. lines.Skip(1).Select(line => names.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }

    public IEnumerable<Dictionary<string, string>> Where(params (string Column, string Value)[] filter) => rows.Where(r => filter.All(f => r[f.Column] == f.Value));

    public double? Median(string column, params (string, string)[] filter)
    {
        var values = Where(filter).Select(r => Number(r[column])).ToArray();
        return values.Length == 0 ? null : Lab.Median(values);
    }

    public double Sum(string column, params (string, string)[] filter) => Where(filter).Sum(r => Number(r[column]));

    public static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
}

internal sealed class Page(string folder)
{
    // Сама работа с зависимостями; остальные части — Gradle вокруг неё.
    private static readonly string[] Restore = ["download", "metadata", "instrument", "transform", "graph", "files"];
    private static readonly (string Name, string Title)[] Cases =
        [("unchanged", "Nothing changed"), ("worktree", "New worktree, everything on the machine"), ("changed", "One new version"), ("warm", "Empty cache, warm Gradle daemon"), ("empty", "Empty cache, new Gradle daemon"), ("known", "New Gradle home and daemon, the store knows every file")];

    // Без замера нынешнего загрузчика разделов о времени в документе нет.
    private readonly bool isMeasured = File.Exists(Path.Combine(folder, "runs.tsv"));
    private Data runs => field ??= OfLoader(folder, "runs.tsv");
    private Data parts => field ??= new(folder, "runs.tsv", "parts.tsv");
    private Data owners => field ??= new(folder, "runs.tsv", "owners.tsv");
    private Data waits => field ??= new(folder, "runs.tsv", "waits.tsv");
    private readonly Data rivals = new(folder, "rivals.tsv");
    private readonly StringBuilder text = new();

    /// <summary>Сверка и замер другого загрузчика о нынешнем не говорят ничего: так однажды осталась незамеченной потеря исключений.</summary>
    private static Data OfLoader(string folder, string name) => Lab.IsOfThisLoader(Provenance.Load(Path.Combine(folder, name))) ? new(folder, name)
        : throw new Refusal($"{name}: получено с другим загрузчиком ({string.Join(", ", Lab.Loader)}), повторите или удалите");

    private static string S(double? seconds) => seconds is not { } s ? "–" : s < 10 ? s.ToString("0.00", CultureInfo.InvariantCulture) : s.ToString("0.0", CultureInfo.InvariantCulture);
    private static string N(double number) => number.ToString("#,0", CultureInfo.InvariantCulture);
    private static string D(double number) => number.ToString("0.0", CultureInfo.InvariantCulture);
    private static string Mb(double? bytes) => bytes is not { } b ? "–" : (b / 1e6).ToString("#,0", CultureInfo.InvariantCulture);

    private double? Spent(string subject, string name, string tool) =>
        parts.Where(("subject", subject), ("case", name), ("tool", tool)).Select(r => (double?)Restore.Sum(p => Data.Number(r[p]))).FirstOrDefault();

    private void Line(string line = "") => text.Append(line).Append('\n');

    private void Table(string[] header, IEnumerable<string[]> rows)
    {
        var all = rows.ToArray();
        // Числа вправо, слова влево.
        bool IsNumber(int column) => all.All(r => r[column].Length == 0 || char.IsDigit(r[column][0]) || r[column] == "–");
        Line($"| {string.Join(" | ", header)} |");
        Line($"|{string.Concat(header.Select((_, i) => i == 0 || !IsNumber(i) ? "---|" : "---:|"))}");
        foreach (var row in all)
            Line($"| {string.Join(" | ", row)} |");
        Line();
    }

    public string Render()
    {
        var subjects = !isMeasured ? [] : Subject.All.Where(s => runs.Where(("subject", s.Name)).Any()).ToArray();
        Line("<!-- Generated by `mise run gradle:restore:report` from gradle/restore/results. Do not edit. -->");
        Line("# Gradle dependencies through the daemon");
        Line();
        Line("Gradle takes its dependencies from Maven repositories. Software Factory at Home leaves every decision to Gradle (versions, variants, rules, locks, verification) and replaces what is under it: the downloads. The daemon fetches each file once for all builds of the machine, walks the dependency tree ahead of Gradle, and answers from its own store. It is experimental and off by default. `SFAH_MAVEN=on` turns it on for `sfah gradle`. For the stock `gradle`, `sfah maven on` connects the Gradle home of the user and `sfah maven off` disconnects it. `sfah maven status` shows the counters. When the daemon cannot be reached, Gradle downloads itself and says so in one line.");
        Line();
        if (isMeasured)
            Four(subjects);
        Rivals(subjects);
        if (isMeasured)
            Split(subjects);
        Design();
        Proof();
        Left();
        Repeat();
        return text.ToString();
    }

    private void Four(Subject[] subjects)
    {
        Line("## The cases");
        Line();
        Line("The command resolves every resolvable configuration of every project and gets all files. \"Whole\" is the time of the whole command, median. \"Restore\" is the part spent on dependencies, from the journal of Gradle's operations: metadata, downloads, graph, files, transforms and instrumentation of plugin files. The rest is Gradle around it. With a warm daemon Gradle has done the same work four times under other home folders, so its code is compiled, but every folder is empty. The last case has no stock column: stock has no store, and for it this is an empty cache.");
        Line();
        foreach (var (name, title) in Cases)
        {
            Line($"### {title}");
            Line();
            Table(["Project", "Stock, whole", "Ours, whole", "Stock, restore", "Ours, restore", "Requests, stock", "Requests, ours", "MB, stock", "MB, ours"], subjects.Select(s =>
            {
                double? Of(string tool, string column) => runs.Median(column, ("subject", s.Name), ("case", name), ("tool", tool));
                return new[] { s.Title, S(Of("stock", "seconds")), S(Of("sfah", "seconds")), S(Spent(s.Name, name, "stock")), S(Spent(s.Name, name, "sfah")), Of("stock", "requests") is { } asked ? N(asked) : "–", N(Of("sfah", "requests") ?? 0), Mb(Of("stock", "bytes")), Mb(Of("sfah", "bytes")) };
            }));
        }
    }

    private void Rivals(Subject[] subjects)
    {
        Line("## Against uv and Bun");
        Line();
        Line("The same machine, mirror and network. `empty-locked` has a lock file, `empty` does not, as the Gradle projects do not. A package of Gradle is a module in its cache: one group, name and version, usually a description, often a second one and sometimes a file.");
        Line();
        string[] Row(string title, double seconds, double packages, double requests, double bytes) =>
            [title, S(seconds), N(packages), N(requests), Mb(bytes), D(1000 * seconds / packages), N(packages / seconds), N(bytes / 1e6 / seconds)];
        string[] header = ["Tool and case", "Seconds", "Packages", "Requests", "MB", "ms per package", "Packages/s", "MB/s"];
        Table(header, rivals.Where().Select(r => (Tool: r["tool"], Case: r["case"])).Distinct().Select(k =>
        {
            double Of(string column) => rivals.Median(column, ("tool", k.Tool), ("case", k.Case))!.Value;
            return Row($"{k.Tool}, {k.Case}", Of("seconds"), Of("packages"), Of("requests"), Of("bytes"));
        }));
        if (!isMeasured)
        {
            Line("The present loader has not been measured against them yet.");
            Line();
            return;
        }
        Line("Gradle with an empty cache, with a warm and with a new daemon. The whole command also compiles build scripts and configures projects, and with a new daemon it starts a cold JVM. The restore is the part spent on dependencies. The waiting is the part of the restore in which Gradle has asked for a description or a file and has no answer yet: this is what the daemon can shorten.");
        Line();
        Table(header, subjects.SelectMany(s => Colds.SelectMany(c => new[] { (Tool: "stock", Title: "stock"), (Tool: "sfah", Title: "ours") }.SelectMany(t =>
        {
            double Of(string column) => runs.Median(column, ("subject", s.Name), ("case", c.Name), ("tool", t.Tool))!.Value;
            return new[] { (Name: "whole", Seconds: Of("seconds")), (Name: "restore", Seconds: Spent(s.Name, c.Name, t.Tool)!.Value), (Name: "waiting", Seconds: Waiting(s.Name, c.Name, t.Tool)) }
                .Select(p => Row($"{s.Name}, {c.Title}, {t.Title}, {p.Name}", p.Seconds, Of("packages"), Of("requests"), Of("bytes")));
        }))));
        double PerPackage(string tool) => 1000 * rivals.Median("seconds", ("tool", tool), ("case", "empty"))!.Value / rivals.Median("packages", ("tool", tool), ("case", "empty"))!.Value;
        string Range(Func<Subject, double> value) => D(subjects.Min(value)) is var least && D(subjects.Max(value)) is var most && least == most ? least : $"{least} to {most}";
        double Ours(Subject s, string name, string column) => runs.Median(column, ("subject", s.Name), ("case", name), ("tool", "sfah"))!.Value;
        double Each(Subject s, string name, double seconds) => 1000 * seconds / Ours(s, name, "packages");
        Line($"With an empty cache uv needs {D(PerPackage("uv"))} ms per package and Bun {D(PerPackage("bun"))} ms.");
        Line();
        foreach (var (name, title) in Colds)
            Line($"- Ours, {title}: the waiting is {Range(s => Each(s, name, Waiting(s.Name, name, "sfah")))} ms, the restore {Range(s => Each(s, name, Spent(s.Name, name, "sfah")!.Value))} ms and the whole command {Range(s => Each(s, name, Ours(s, name, "seconds")))} ms.");
        Line();
        Line($"The bytes alone take {Range(s => Each(s, "warm", 8 * Ours(s, "warm", "bytes") / 1e6 / Ours(s, "warm", "mbit")))} ms at the bandwidth of the test. Without any wait the restore of a warm Gradle still takes {Range(s => Each(s, "warm", Spent(s.Name, "warm", "sfah")!.Value - Waiting(s.Name, "warm", "sfah")))} ms: the graph and the instrumentation of plugin files. This is Gradle's own work, not the loader's. The last of the cases above shows the same from the other side: a store that already knows every file makes a cold build no faster than an empty one.");
        Line();
        Line("What the waiting consists of, from Gradle's journal laid over the journal of the mirror. When several waits overlap, the moment belongs to the first column that has one.");
        Line();
        Table(["Project, case, tool", "Not at the repository yet", "Round trip", "Trips after a redirect", "Bytes", "Answered already", "Named first by Gradle", "On the way when Gradle asked"], subjects.SelectMany(s => Colds.SelectMany(c => new[] { "stock", "sfah" }.SelectMany(t =>
            waits.Where(("subject", s.Name), ("case", c.Name), ("tool", t)).Select(r => (string[])[$"{s.Name}, {c.Title}, {(t == "stock" ? "stock" : "ours")}", .. Waits.Names.Select(n => S(Data.Number(r[n]))), r["asked_first_by_gradle"], r["on_the_way"]])))));
        Line("Maven's format forces round trips: a parent or a dependency is named only in the description that needs it, so a chain of descriptions costs a trip for each link. The daemon walks these chains while Gradle works, and only what Gradle overtakes is left (\"on the way\"). A name that Gradle says first costs a trip too: the declared dependencies come only from Gradle, because the hook does not read configurations. The plugin portal answers most files with a redirect, which costs a second trip. \"Not at the repository yet\" is the start of the daemon, connections and queues. \"Answered already\" is the handing over and Gradle's own copying of the file into its cache.");
        Line();
    }

    private static readonly (string Name, string Title)[] Colds = [("warm", "warm daemon"), ("empty", "new daemon")];

    private double Waiting(string subject, string name, string tool) =>
        parts.Where(("subject", subject), ("case", name), ("tool", tool)).Sum(r => Data.Number(r["download"]) + Data.Number(r["metadata"]));

    private void Split(Subject[] subjects)
    {
        Line("## Where the time goes");
        Line();
        Line("One more run of each case with Gradle's journal and a JFR profile, so the times are a little above those in the tables before. When several operations run at once, the moment belongs to the first of them in the order of the columns.");
        Line();
        string[] columns = ["download", "metadata", "instrument", "transform", "graph", "files", "scripts", "configure", "cache", "rest"];
        Table(["Project, case, tool", .. columns], subjects.SelectMany(s => Cases.SelectMany(c => new[] { "stock", "sfah" }.SelectMany(t =>
            parts.Where(("subject", s.Name), ("case", c.Name), ("tool", t)).Select(r => (string[])[$"{s.Name}, {c.Name}, {(t == "stock" ? "stock" : "ours")}", .. columns.Select(p => S(Data.Number(r[p])))])))));
        Line("Who owns the processor time of the Gradle daemon, by the profile. *Ours* is Gradle, the JVM, resolution and code that is slow only because it is cold; it is ours to remove. *Theirs* is compiled code of plugins and build scripts, named here for whoever maintains them, in processor seconds of the measured run.");
        Line();
        Table(["Project, case", "Ours", "Largest of ours", "Theirs", "Largest of theirs"], subjects.SelectMany(s => Cases.Select(c =>
        {
            var all = owners.Where(("subject", s.Name), ("case", c.Name), ("tool", "sfah")).ToArray();
            if (all.Length == 0)
                return null;
            var cpu = runs.Median("cpu_s", ("subject", s.Name), ("case", c.Name), ("tool", "sfah")) ?? 0;
            string Sum(string owner) => $"{100 * all.Where(r => r["owner"] == owner).Sum(r => Data.Number(r["share"])):0} %";
            string Top(string owner) => string.Join(", ", all.Where(r => r["owner"] == owner).Take(3).Select(r => $"{r["what"]} {S(Data.Number(r["share"]) * cpu)} s"));
            return new[] { $"{s.Name}, {c.Name}", Sum("ours"), Top("ours"), Sum("theirs"), Top("theirs") };
        })).OfType<string[]>());
    }

    private void Design()
    {
        Line("## Why it is built this way");
        Line();
        Line("Stock Gradle spends an empty cache on waiting. It learns the next dependency only from the description of the previous one, so it asks for descriptions in long chains, each paying the delay of the network, and it asks for changing files (snapshots, version lists) one after another on every build. Neither needs another resolver. So the connector under Gradle's resolver asks the daemon, and the daemon reads the descriptions itself and fetches what they name before Gradle gets there.");
        Line();
        Line("The guesses of the daemon decide nothing. Gradle asks for every file by its address, as before, and gets the bytes the repository gave for exactly this address and this password. A wrong guess costs traffic, never a wrong version. This is why rules written in build scripts, which are code, keep working.");
        Line();
        Line("A name may be private, and a build can keep it from a repository with a filter. So the daemon sends no name on its own judgement. The hook reports the repositories of a configuration, in order, once Gradle has fixed them: after the first use of a repository Gradle refuses to change its filter. For every name the daemon finds in a description that Gradle asked for, it asks the hook, and the hook runs Gradle's own filter. A later repository learns a name only after the earlier ones have answered \"not found\". A repository that the daemon cannot ask, or a filter that depends on the configuration, stops the name there. No answer means no. The same check applies to snapshots and version lists that an earlier build asked for.");
        Line();
        Line("The hook never creates or reads a configuration. Plugins add dependencies and exclusions in the moment Gradle resolves it, and an earlier look changes the result: a former version listed the declared dependencies ahead and silently lost the exclusions of the Spring dependency-management plugin. So the first names always come from Gradle itself.");
        Line();
    }

    private void Proof()
    {
        Line("## Comparison with stock");
        Line();
        Line("`gradle/restore/verify.cs` resolves every resolvable configuration with stock and with ours, each from an empty Gradle home, and compares the graph with the reasons of every choice, attributes, capabilities, every error text, the files and their SHA-256.");
        Line();
        var results = Path.Combine(folder, "real");
        var projects = Directory.Exists(results) ? Directory.GetFiles(results, "*.tsv").Order(StringComparer.Ordinal).SelectMany(f => OfLoader(results, Path.GetFileName(f)).Where()).ToArray() : [];
        double Sum(string column) => projects.Sum(r => Data.Number(r[column]));
        Line(projects.Length == 0 ? "No open project has been compared with the present loader in this form yet; Spring PetClinic is in the last table of this section."
            : $"On open projects: {projects.Length} projects, {N(Sum("configurations"))} configurations, {N(Sum("files"))} different files, {projects.Count(r => r["different"] != "0")} projects with a difference.");
        Line();
        if (projects.Length > 0)
            Table(["Project", "Gradle", "Configurations", "Refused by stock", "Files", "Different", "Requests to the daemon", "Ready before Gradle asked", "Left to Gradle"],
            projects.Select(r => new[] { r["subject"], r["gradle"], N(Data.Number(r["configurations"])), r["failed_in_stock"], N(Data.Number(r["files"])), r["different"], N(Data.Number(r["asked"])), N(Data.Number(r["ready"])), r["left_to_gradle"].Length == 0 ? "0" : r["left_to_gradle"] }));
        Line("On invented builds: random repositories (order, filters, passwords, redirects, a failing one), versions, ranges, constraints, platforms, exclusions, capabilities, snapshots, relocations, substitution and rules in scripts. Each series has three steps: empty folders; the repositories got new versions and snapshots; a new Gradle home while the daemon knows every file but the passwords are wrong. In the second step one repository is also closed to a group it used to serve.");
        Line();
        Line("The requests that reach the repositories are compared too. A leak is a name that arrived at a repository although no project of the build lets it: a filter refuses the name, or an earlier repository has the version, and stock did not send it either.");
        Line();
        var files = Directory.GetFiles(folder, "verify-*.tsv").Where(f => Path.GetFileName(f) != "verify-crowd.tsv").Order(StringComparer.Ordinal).Select(f => (Version: Path.GetFileNameWithoutExtension(f)["verify-".Length..], Data: OfLoader(folder, Path.GetFileName(f)))).ToArray();
        Table(["Gradle", "Series", "Configurations compared", "Refused by stock", "Different", "Stock against stock, different", "Leaked names"], files.Select(f => new[]
        {
            f.Version.Replace("-engine", ", sfah gradle", StringComparison.Ordinal), $"{f.Data.Where(("fault", "none")).Select(r => r["seed"]).Distinct().Count()}", N(f.Data.Sum("configurations", ("fault", "none"))), N(f.Data.Sum("failed_in_stock", ("fault", "none"))),
            N(f.Data.Sum("different", ("fault", "none"))), N(f.Data.Sum("different", ("fault", "stock again"))), N(f.Data.Sum("leaked", ("fault", "none"))),
        }));
        var faults = files.SelectMany(f => f.Data.Where()).Where(r => r["fault"] is not ("none" or "stock again")).GroupBy(r => r["fault"]).ToArray();
        Line($"{faults.Length} bugs were planted in the daemon one at a time, {faults.Count(g => g.Any(IsFound))} of them were found.");
        Line();
        Table(["Planted bug", "What it does", "Found in step", "Different configurations", "Leaked names"], faults.Select(g => (g.Key, Row: g.FirstOrDefault(IsFound))).Select(p => new[] { p.Key, Meaning[p.Key], p.Row?["step"] ?? "not found", p.Row?["different"] ?? "0", p.Row?["leaked"] ?? "0" }));
        Line("Many builds at once, interrupted and damaged, on Spring PetClinic. A killed daemon is started again by the next request; a build that meets a second dead daemon in the same request goes on without it and says so.");
        Line();
        Table(["Check", "Number", "As it must be"], OfLoader(folder, "verify-crowd.tsv").Where().Select(r => new[] { r["check"], r["number"], r["good"] }));
    }

    private static bool IsFound(Dictionary<string, string> row) => row["different"] != "0" || row["leaked"] != "0";

    private static readonly Dictionary<string, string> Meaning = new()
    {
        ["missing"] = "a quarter of the descriptions is said to be absent",
        ["no-module"] = "Gradle module metadata is said to be absent",
        ["server-error"] = "a failing server is taken for \"no such file\"",
        ["order"] = "a file absent in one repository comes from another",
        ["truncated"] = "a file is one byte short",
        ["flipped"] = "one bit of a file is wrong",
        ["classifier"] = "the main file instead of the one with a classifier",
        ["versions"] = "the newest version is missing from the list",
        ["version"] = "the description of another version",
        ["stale"] = "a changed file is not asked for again",
        ["kept-missing"] = "\"no such file\" is remembered for ever",
        ["password"] = "a file fetched with one password is given to another",
        ["filter"] = "names go ahead past the filters of the build",
        ["eager"] = "names go ahead to all repositories at once, not in order",
        ["trail"] = "snapshots of the previous build are asked for past a new filter",
    };

    private void Left()
    {
        Line("## What is left to stock");
        Line();
        Line("These cases go through Gradle's own connector; `sfah maven status` counts them by reason. The column \"Left to Gradle\" above is their frequency in open projects.");
        Line();
        foreach (var it in new[]
        {
            "The graph itself, transforms and instrumentation of plugin files: Gradle's own code, only the waiting under it is gone.",
            "Repositories without https, on S3 and GCS, client certificates, NTLM and digest logins, a password inside the address.",
            "Any answer that is not a plain success or \"not found\": Gradle repeats the request itself, so its error is the usual one.",
            "A repository that refuses without a login: Gradle asks it again itself, which costs one more request each time.",
            "Gradle on Java older than 17, and Windows: one printed line says so.",
            "Gradle started by the tests of plugins (TestKit) with its own Gradle home.",
            "Files taken from a folder (`file:` repositories, flat directories, the local Maven repository) never touch the network and are read by Gradle.",
        })
            Line($"- {it}");
        Line();
    }

    private void Repeat()
    {
        Line("## Repeating it");
        Line();
        Line("The network is `gradle/restore/mirror.cs`: a proxy on the same machine with a set bandwidth and a delay before each answer, both written in the passports next to the data. It asks the real repositories once; the measurements run without the internet. Linux with cgroup v1 and root are needed.");
        Line();
        Line("```");
        foreach (var command in new[] { "install", "measure", "rivals", "verify -- --save", "verify -- --engine --save", "verify -- --real --subject petclinic --save", "verify -- --crowd --save", "report" })
            Line($"mise run gradle:restore:{command}");
        Line("```");
    }
}
