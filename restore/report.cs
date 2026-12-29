#!/usr/bin/env dotnet
// Строит docs/restore.md по таблицам из restore/results. Ничего не измеряет.
//   mise run restore:report               переписать документ
//   mise run restore:report -- --check    отказ, если документ не соответствует данным
//
// Каждое число документа считается здесь. Вывод словами проверяется тем же кодом: разошёлся с данными — отказ.
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

return Provenance.Run(() =>
{
    if (args is not ([] or ["--check"]))
        throw new Refusal("параметр один: --check");
    var text = new Document().Build();
    var file = Path.Combine(Provenance.Root, "docs/restore.md");
    if (args.Length == 0)
        File.WriteAllText(file, text, new UTF8Encoding(false));
    else if (!File.Exists(file) || File.ReadAllText(file) != text)
        throw new Refusal("docs/restore.md не соответствует данным: mise run restore:report");
    Console.WriteLine(args.Length == 0 ? file : "документ соответствует данным");
});

internal sealed class Table
{
    private readonly Dictionary<string, int> columns;
    public string[][] Rows { get; }
    public JsonObject Passport { get; }

    /// <summary><paramref name="first"/> — файл, рядом с которым лежит паспорт, если он не свой.</summary>
    public Table(string name, string? first = null)
    {
        string At(string file) => Path.Combine(Provenance.Root, "restore/results", file);
        Passport = first is null ? Provenance.Load(At(name)) : Provenance.Load(At(first), At(name));
        foreach (var old in Provenance.Outdated(Passport))
            Console.WriteLine($"{name}: после замера изменилось {old}");
        var lines = File.ReadAllLines(At(name));
        columns = lines[0].Split('\t').Select((column, at) => (column, at)).ToDictionary(p => p.column, p => p.at);
        Rows = [.. lines.Skip(1).Select(line => line.Split('\t'))];
    }

    public string Text(string[] row, string column) => columns[column] < row.Length ? row[columns[column]] : "";
    public double Number(string[] row, string column) => double.Parse(Text(row, column), CultureInfo.InvariantCulture);
    public string Session(string name) => (string?)Passport["sessions"]!.AsArray()[^1]![name] ?? "";
}

internal sealed class Document
{
    private const double Target = 5;
    private static readonly (string Name, string Title, double Seconds)[] Cases =
        [("unchanged", "nothing changed", 0.3), ("worktree", "new worktree, packages known", 1), ("changed", "one version changed", 1)];
    private static readonly int[] Speeds = [100, 300, 1000];

    private readonly Table runs = new("runs.tsv"), phases = new("phases.tsv", "runs.tsv"), corpus = new("corpus.tsv"), bytes = new("bytes.tsv"),
        mutations = new("mutations.tsv"), planted = new("planted.tsv"), together = new("together.tsv"), closed = new("private.tsv"), rivals = new("rivals.tsv");
    private readonly StringBuilder text = new();

    private string[] Subjects => [.. runs.Rows.Select(r => r[0]).Distinct()];

    private static void Check(bool isTrue, string claim)
    {
        if (!isTrue)
            throw new Refusal($"данные этого не подтверждают: {claim}");
    }

    private void Say(string line) => text.Append(line).Append("\n\n");

    private void Rows(string header, IEnumerable<string> rows)
    {
        text.Append("| ").Append(header).Append(" |\n|").Append(string.Concat(Enumerable.Repeat("---|", header.Split('|').Length))).Append('\n');
        foreach (var row in rows)
            text.Append("| ").Append(row).Append(" |\n");
        text.Append('\n');
    }

    private double[] Values(string subject, string name, int speed, string tool, string column) =>
        [.. runs.Rows.Where(r => r[0] == subject && r[1] == name && r[2] == $"{speed}" && r[3] == tool && runs.Text(r, "run") != "0").Select(r => runs.Number(r, column))];

    private static double Median(double[] values)
    {
        double[] sorted = [.. values.Order()];
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    private double Seconds(string subject, string name, int speed, string tool) => Median(Values(subject, name, speed, tool, "seconds"));
    private double Megabytes(string subject, string name, int speed, string tool) => Median(Values(subject, name, speed, tool, "bytes")) / 1e6;

    private static string Show(double seconds) => seconds.ToString(seconds < 10 ? "0.00" : "0.0");

    private string Spread(string subject, string name, int speed, string tool)
    {
        var values = Values(subject, name, speed, tool, "seconds");
        return $"{Show(Median(values))} ({Show(values.Min())}–{Show(values.Max())})";
    }

    /// <summary>Время, за которое столько мегабайт проходит по каналу.</summary>
    private static double Wire(double megabytes, int speed) => megabytes * 8 / speed;

    private static double Limit(double megabytes, int speed) => Math.Max(Target, Wire(megabytes, speed) * 1.2);

    public string Build()
    {
        text.Append("<!-- Built by `mise run restore:report` from restore/results. Do not edit by hand. -->\n");
        Say("# Package restore without MSBuild and NuGet");
        Summary();
        FourCases();
        StockTime();
        EmptyCache();
        Rivals();
        Methods();
        Works();
        Proof();
        HandedOver();
        Repeat();
        return text.ToString().TrimEnd('\n') + "\n";
    }

    private void Summary()
    {
        var pairs = Cases.SelectMany(c => Subjects.Select(s => (Case: c, Subject: s, Engine: Seconds(s, c.Name, 300, "engine"), Stock: Seconds(s, c.Name, 300, "stock")))).ToArray();
        var warm = pairs.Max(p => p.Engine);
        Check(warm <= Target, "с пакетами на машине restore не дольше пяти секунд");
        Say($"`sfah restore` does the work of `dotnet restore` with its own engine: the same project files, the same `nuget.config`, the same packages, the same files on disk. On five large open solutions, 4 CPUs and a 300 Mbit/s connection, every restore that had its packages on the machine, or all but the changed one, took at most {Show(warm)} s. `dotnet restore` took {Show(pairs.Min(p => p.Stock))} to {Show(pairs.Max(p => p.Stock))} s for the same.");
        var smallest = Subjects.Min(s => Megabytes(s, "empty", 100, "engine"));
        var slowest = Subjects.Min(s => Wire(Megabytes(s, "empty", 100, "engine"), 100));
        Check(slowest > Target, "на 100 Мбит/с одни байты идут дольше пяти секунд");
        Say($"With an empty package cache five seconds are impossible on most connections, whoever writes the engine: the smallest of the five downloads {smallest:N0} MB, which is {Show(slowest)} s of pure transfer at 100 Mbit/s. There the engine is measured against the wire.");
    }

    private void FourCases()
    {
        Say("## The first three cases");
        Say($"Wall time in seconds, median of {runs.Session("runs")} runs (range), network at 300 Mbit/s with 20 ms to each answer. The changed package is not on the machine and is downloaded.");
        foreach (var (name, title, target) in Cases)
        {
            var met = Subjects.Count(s => Seconds(s, name, 300, "engine") <= target);
            Say($"{char.ToUpperInvariant(title[0])}{title[1..]}, target {target:0.#} s{(name == "changed" ? " plus the download" : "")}. Met by {met} of {Subjects.Length}:");
            Rows("Solution | Projects | `dotnet restore` | `sfah restore` | Times faster" + (name == "changed" ? " | Downloaded, MB" : ""), Subjects.Select(s =>
            {
                var projects = runs.Text(runs.Rows.First(r => r[0] == s), "projects");
                var row = $"{s} | {projects} | {Spread(s, name, 300, "stock")} | {Spread(s, name, 300, "engine")} | {Seconds(s, name, 300, "stock") / Seconds(s, name, 300, "engine"):0}";
                return name == "changed" ? $"{row} | {Megabytes(s, name, 300, "engine"):0.0}" : row;
            }));
        }
    }

    private void StockTime()
    {
        Say("## Where `dotnet restore` spends the time");
        Say("One run per row, seconds. NuGet reports its steps as events, and a millisecond in which several steps ran at once is divided between them. Evaluation is everything before NuGet starts on the first project: the start of `dotnet`, MSBuild, and the collection of the graph.");
        Rows("Solution | Case | Mbit/s | Total | Evaluation | Resolving | Network | Unpacking | Writing", phases.Rows.Select(r => string.Join(" | ", r)));
        var warm = phases.Rows.Where(r => r[1] is "unchanged" or "worktree").ToArray();
        var share = warm.Sum(r => phases.Number(r, "evaluation")) / warm.Sum(r => phases.Number(r, "seconds"));
        Check(share > 0.5, "больше половины времени без загрузки уходит на вычисление MSBuild");
        Say($"With all packages on the machine, evaluation is {share:P0} of the time. That is the real cost. A faster resolver alone would leave most of it in place, so the engine keeps the evaluated graph and shares it between worktrees.");
    }

    private void EmptyCache()
    {
        Say("## An empty package cache");
        Say("Wire is the time the engine's own downloads need at this speed if nothing else took any. The target is 5 s or wire plus 20 %, whichever is larger. The second engine column starts knowing nothing about the solution and has to run MSBuild once; packages whose versions stand in the project files download meanwhile. The first already has the graph from another worktree.");
        Rows("Solution | Mbit/s | Stock, MB | Engine, MB | Wire | `dotnet restore` | `sfah restore`, graph known | `sfah restore`, nothing known | Target | Met", Subjects.SelectMany(s => Speeds.Select(v =>
        {
            var size = Megabytes(s, "empty", v, "engine");
            var (known, nothing) = (Seconds(s, "empty", v, "engine-graph"), Seconds(s, "empty", v, "engine"));
            var limit = Limit(size, v);
            return $"{s} | {v:N0} | {Megabytes(s, "empty", v, "stock"):N0} | {size:N0} | {Show(Wire(size, v))} | {Show(Seconds(s, "empty", v, "stock"))} | {Show(known)} | {Show(nothing)} | {Show(limit)} | {(nothing <= limit ? "yes" : known <= limit ? "with a known graph" : "no")}";
        })));
        Say("What need not be downloaded? Two things. NuGet also downloads versions that lose to a higher one during resolving; the engine reads only their `.nuspec`, and that is the difference between the two MB columns. The rest is inside the packages:");
        Rows("Solution | Packages | MB | Needed by the build | XML documentation | Other frameworks and platforms | Everything else", bytes.Rows.Select(r =>
        {
            var all = bytes.Number(r, "bytes");
            string Part(string column) => $"{bytes.Number(r, column) / 1e6:N0} ({bytes.Number(r, column) / all:P0})";
            return $"{r[0]} | {r[1]} | {all / 1e6:N0} | {Part("used_bytes")} | {Part("docs_bytes")} | {Part("other_framework_bytes")} | {Part("other_bytes")}";
        }));
        var saved = 1 - bytes.Rows.Sum(r => bytes.Number(r, "used_bytes")) / bytes.Rows.Sum(r => bytes.Number(r, "bytes"));
        Say($"A `.nupkg` is a zip file, so single files can be fetched with range requests, which would save {saved:P0} of the bytes. But the signature covers the whole archive, and other tools expect the whole package in the global folder. The engine does not do this. It is a decision for the architect, below.");
    }

    private double[] Values(string tool, string name, int speed, string column) =>
        [.. rivals.Rows.Where(r => r[0] == tool && r[1] == name && r[2] == $"{speed}" && rivals.Text(r, "run") != "0").Select(r => rivals.Number(r, column))];

    private void Rivals()
    {
        Say("## Next to uv and Bun");
        string[] largest = [.. Subjects.OrderByDescending(s => Megabytes(s, "empty", 1000, "engine")).Take(2)];
        Say($"The same machine, the same mirror, the same four cases. uv {rivals.Session("uv").Split(' ')[1]} and Bun {rivals.Session("bun")} install a list of real packages from PyPI and npm (`restore/rivals`), chosen to come near our largest solutions in packages and megabytes. The jobs are not the same: uv and Bun link files into the project; a restore links nothing, but writes its files for every project, checks a signature on every package and keeps the archive next to the unpacked files. Install scripts of npm packages are off.");
        // У каждого свои слова для одного и того же: пустой кэш и версии не известны.
        double Of(string who, string name, int speed, string column) => largest.Contains(who.Split('/')[0])
            ? Median(Values(who.Split('/')[0], name, speed, who.Split('/')[1] == "stock" ? "stock" : name == "empty" ? "engine-graph" : "engine", column == "archives" ? "packages" : column))
            : Median(Values(who, name, speed, column));
        string[] all = [.. largest.Select(s => $"{s}/engine"), "uv", "bun", .. largest.Select(s => $"{s}/stock")];
        string Title(string who) => who switch { "uv" => "uv", "bun" => "Bun", _ when who.EndsWith("stock", StringComparison.Ordinal) => $"`dotnet restore`, {who.Split('/')[0]}", _ => $"`sfah restore`, {who.Split('/')[0]}" };
        Say("Seconds, median. One changed version means a different download for each, given in MB:");
        Rows("Tool | Packages | MB | Nothing changed | New worktree | One version changed | its MB", all.Select(w =>
            $"{Title(w)} | {Of(w, "empty", 1000, "archives"):N0} | {Of(w, "empty", 1000, "bytes") / 1e6:N0} | {Show(Of(w, "unchanged", 300, "seconds"))} | {Show(Of(w, "worktree", 300, "seconds"))} | {Show(Of(w, "changed", 300, "seconds"))} | {Of(w, "changed", 300, "bytes") / 1e6:0.0}"));
        Say("An empty cache, versions resolved anew, for `sfah restore` with the graph of projects known. Seconds, packages per second, MB per second. The last column has no speed limit, only the 20 ms: there the program is the limit, not the line.");
        Rows("Tool | 100 Mbit/s | 300 Mbit/s | 1,000 Mbit/s | no limit", all.Select(w => $"{Title(w)} | " + string.Join(" | ", new[] { 100, 300, 1000, 0 }.Select(v =>
        {
            var seconds = Of(w, "empty", v, "seconds");
            return $"{Show(seconds)} s, {Of(w, "empty", v, "archives") / seconds:N0}/s, {Of(w, "empty", v, "bytes") / 1e6 / seconds:N0} MB/s";
        }))));
        // Сколько процессора уходит на мегабайт: этим и объясняется разница без предела скорости.
        double Cost(string who) => Of(who, "empty", 0, "cpu_seconds") / (Of(who, "empty", 0, "bytes") / 1e6) * 1000;
        double Rate(string who) => Of(who, "empty", 0, "bytes") / 1e6 / Of(who, "empty", 0, "seconds");
        Say($"CPU per MB of download without a speed limit, ms: {string.Join(", ", all.Select(w => $"{Title(w)} {Cost(w):0.0}"))}.");
        var ours = all.Where(w => w.EndsWith("engine", StringComparison.Ordinal)).ToArray();
        Check(ours.All(w => Rate(w) > Rate("uv")), "движок качает и ставит больше мегабайт в секунду, чем uv");
        Check(ours.All(w => Rate(w) < Rate("bun") && Cost(w) > Cost("bun")), "движок без предела скорости медленнее Bun и тратит больше процессора");
        Check(ours.All(w => Of(w, "worktree", 300, "seconds") > Of("bun", "worktree", 300, "seconds")), "новая копия у движка дольше, чем у Bun");
        Say("Where we are slower, and why. Without a speed limit Bun moves more megabytes per second. A profile of the engine showed two SHA-512 passes over each package as its largest cost; they are now one. What is left on top of Bun's work is asked for by NuGet's formats: a second hash and an RSA check for the signature, and the archive itself, which is written to disk beside its files. In a new worktree the engine is slower than Bun because it writes files for every project, including a copy of the project graph in each, over a gigabyte in abp; `dotnet restore` writes the same.");
        Say("Parts that do not know NuGet, and could serve the engine for Maven repositories as well: `http.rs` (connections, retries, answers kept with an age, passwords sent only when asked), the queue of downloads with a memory limit in `feed.rs`, the lock and the rename that make a package appear whole in `install.rs`, `restore/mirror.cs`, `Lab.cs` and `Cage.cs`. Unpacking is only partly common: a jar is not unpacked, and the hashes and signatures are other ones. Credential providers (`plugin.rs`) are a NuGet protocol.");
    }

    private void Methods()
    {
        Say("## What was taken from uv and bun");
        Say("""
            | Method | Used here |
            |---|---|
            | Metadata without the package: uv reads the metadata of a version, not its files | Yes. NuGet downloads the whole package to learn its dependencies. The engine asks for the `.nuspec` alone, and takes the package only if its version wins |
            | One global cache, clones or hard links into the project | Not needed. NuGet builds read packages from the global folder directly, nothing is copied into a project |
            | Resolving in parallel with fetching | Yes. Metadata of likely versions is requested ahead, projects are resolved on all cores and share one memory of packages |
            | Unpacking while downloading | Partly. The hash is computed while the bytes arrive and packages unpack in parallel with other downloads, but one package is unpacked after its last byte: nothing may appear before hash and signature are checked. bun buffers whole archives too |
            | A lock file as the answer | The stored graph takes its place. A NuGet lock file is honoured under NuGet's own rules |
            | Parsed metadata in a compact form | Yes, for `.nuspec` files and for the evaluated graph |
            """);
    }

    private void Works()
    {
        Say("## How it works");
        Say("The graph of projects comes from MSBuild once, through the targets that `dotnet restore` uses. It is stored by the content of everything that evaluation could read, with a mark in place of the worktree's root, so a second worktree with the same inputs takes it without MSBuild. If only literal package versions differ, the engine changes them in the stored graph. Worktrees that start together wait for one evaluation.");
        Say("While MSBuild evaluates, the engine downloads the packages whose versions are written literally in the project files. It asks only nuget.org, and only if every `nuget.config` in reach chooses that source for the package. The archives wait in memory, at most 512 MB, and only those that the solved graph asks for are checked and installed.");
        Say("Only the evaluated graph is stored by content. Resolved results are not: resolving again takes less time than checking that nothing in the package folder and the feeds has changed.");
        Say("Resolving, choice of files, warnings and the written files follow NuGet.Client, version by version of the rules in SDK 10.0.4xx and 11.0.1xx. Code carried over keeps its licence notice, `src/restore/LICENSE-NuGet.txt`. Files are written only after every project has succeeded. A package is unpacked in a folder of its own and appears under its name with one rename, `.nupkg.metadata` last, so a killed restore leaves nothing that NuGet would take for a package. A lock per package makes parallel restores download it once.");
        Say("Passwords come from `nuget.config`, from `NuGetPackageSourceCredentials_…` or from a NuGet credential provider, in NuGet's order. They are sent only after the feed asks, only over https, and appear in no message and no stored file.");
        Say("The interface for the build engine that replaces MSBuild is the hidden command `sfah restore-graph GRAPH`: it takes the package references of every project per target framework, in the format of NuGet's own `*.nuget.dgspec.json`, and writes the files. Nothing else in the engine knows about MSBuild.");
    }

    private void Proof()
    {
        Say("## Proof that the result is the same");
        var rows = corpus.Rows;
        int Count(string result) => rows.Count(r => corpus.Text(r, "engine") == result);
        var equal = rows.Where(r => corpus.Text(r, "engine") == "equal").ToArray();
        Check(Count("different") == 0 && rows.Length == Count("equal") + Count("handed over") + Count("stock fails"), "ни один проект не получил других файлов");
        Say($"{rows.Length} open repositories at fixed commits. For each: both restores with an empty package folder, then both in a new worktree; every written file and every unpacked package compared byte for byte. {equal.Length} are equal: {equal.Sum(r => corpus.Number(r, "projects")):N0} projects, {equal.Sum(r => corpus.Number(r, "files")):N0} files, {equal.Sum(r => corpus.Number(r, "packages")):N0} packages. {Count("handed over")} went to `dotnet restore`, {Count("stock fails")} cannot be restored by either. None was different.");
        var others = rows.Where(r => corpus.Text(r, "engine") != "equal").ToArray();
        if (others.Length > 0)
            Rows("Solution | Result | Reason", others.Select(r => $"{r[0]} | {corpus.Text(r, "engine")} | {corpus.Text(r, "reason").Replace("|", "\\|")}"));
        var skipped = equal.Sum(r => corpus.Number(r, "bytes_only_stock")) / 1e6;
        Say($"One difference is deliberate: superseded versions are not downloaded, {equal.Sum(r => corpus.Number(r, "packages_only_stock")):N0} packages and {skipped:N0} MB in these repositories. Someone who later runs `dotnet restore --force` offline would miss them.");
        Say($"`dotnet restore` does not always agree with itself. Two runs may list a package with the same name as a project differently in `project.nuget.cache`, may take a package from whichever of two feeds answers first, and with static graph evaluation may keep another of several evaluations. Such files, {equal.Sum(r => corpus.Number(r, "varies")):N0} here, were compared without the varying part or on the graph of that very run.");
        var results = mutations.Rows.GroupBy(r => mutations.Text(r, "outcome")).ToDictionary(g => g.Key, g => g.Count());
        Check(!results.ContainsKey("different") && results.GetValueOrDefault("equal") > 0, "случайные правки не нашли расхождений");
        Say($"Random changes: {mutations.Rows.Length} edits of generated solutions, to versions, ranges, floating versions, sources, target frameworks, runtime identifiers, central package files, lock files and SDKs. {results["equal"]} gave equal files, {results.GetValueOrDefault("stock fails")} make `dotnet restore` fail and the engine hand over, {results.GetValueOrDefault("handed over")} were handed over though stock succeeds. None was different.");
        var control = planted.Rows.Single(r => r[0] == "00-none");
        var bugs = planted.Rows.Where(r => r != control).ToArray();
        Check(planted.Text(control, "found") == "no" && bugs.All(r => planted.Number(r, "steps") <= planted.Number(control, "steps")), "без нарочных ошибок расхождений нет");
        var found = bugs.Count(r => planted.Text(r, "found") == "yes");
        Say($"Would a wrong version be noticed? {bugs.Length} bugs were planted in the engine, one at a time, and the same random check was run until it saw a difference, or a hand-over where the right engine has none. Without a bug {planted.Text(control, "steps")} edits show none. It found {found}{(found == bugs.Length ? "" : $" and missed {bugs.Length - found}")}:");
        Rows("Planted bug | Found | Edits", bugs.Select(r => $"{r[1]} | {r[2]} | {r[3]}"));
        Check(together.Rows.All(r => r[2] == "ok"), "параллельные и убитые восстановления");
        Say($"Restores at the same time and killed restores ({(string?)together.Passport["sessions"]!.AsArray()[^1]!["sources"]!.AsObject().First().Key}):");
        Rows("Check | Number", together.Rows.Select(r => $"{r[0]} | {double.Parse(r[1], CultureInfo.InvariantCulture):N0}"));
        Check(closed.Rows.All(r => r[3] == "ok"), "закрытый источник");
        Say("A feed that wants a password. The password was searched for in the output and in everything the engine stores, and was not there:");
        Rows("Case | `dotnet restore` | `sfah restore`", closed.Rows.Select(r => $"{r[0]} | {r[1]} | {r[2]}"));
    }

    private void HandedOver()
    {
        Say("## What still goes to `dotnet restore`");
        Say("When the engine meets something it does not do, it writes no file, says why and starts `dotnet restore`. Each such case is counted in `restore/handed-over.tsv` of the `sfah` home folder. With `--strict` it stops instead. These are the cases:");
        Say("""
            - SDKs other than 10.0.4xx and 11.0.1xx, the ones Software Factory at Home supports.
            - Every restore that ends in an error: a missing package, a version conflict, an incompatible framework, a locked restore with a stale lock file. The user sees NuGet's own message.
            - Feeds of the old v2 protocol, feeds without https, a proxy set in `nuget.config`.
            - Client certificates, encrypted passwords, sign-in other than basic, providers of protocol version 1.
            - The properties `RestoreNoCache`, `RestoreNoHttpCache`, `RestoreIgnoreFailedSources`, `RestoreForceEvaluate`, `RestorePackagesConfig`, `NuGetInteractive` and an own `NuGetRestoreTargets`.
            - `packages.config`, `project.json`, the legacy resolver, `PackageTargetFallback`, two aliases of one framework, two projects with one name in a graph.
            - Lock files of format version 3; `trustedSigners` in several files; a revoked signing certificate, or one whose revocation cannot be learned when signatures are required.
            - Archives in zip64 or encrypted, and `NUGET_XMLDOC_MODE=compress`.
            """);
        var handed = corpus.Rows.Count(r => corpus.Text(r, "engine") == "handed over");
        Say($"How often: {handed} of the {corpus.Rows.Length} repositories.");
        Say("## Not verified");
        Say("macOS and Windows. Real private feeds and real credential providers: the feed and the provider of the check are our own. A real slow or lossy network: the speed is set by a mirror on the same machine. Machines with many more cores, where NuGet orders one list in `project.nuget.cache` differently under static graph evaluation.");
        Say("## Decisions for the architect");
        Say("""
            1. Fetch single files of packages with range requests. It is the only way to five seconds with an empty cache on a slower line, but the signature of the whole archive could not be checked, and `dotnet` tools would find incomplete packages. Recommendation: no, unless the empty cache matters more than checking signatures.
            2. Skip superseded versions, as now. Recommendation: keep.
            3. The interface to the build engine: NuGet's graph format, as `sfah restore-graph` takes it. Recommendation: agree on it, and later pass it in memory.
            4. Put `sfah restore` in front of `dotnet build` and `dotnet test` in the skill of the agent. Recommendation: yes, after some days of use on the owner's own projects.
            """);
    }

    private void Repeat()
    {
        Say("## Measure again");
        var machine = runs.Passport["sessions"]!.AsArray()[^1]!["machine"]!;
        Say($"Machine: {machine["cpu"]}, {machine["cores"]} cores, {machine["memory_gb"]} GB, {machine["system"]}. Memory of each measured restore was limited to {runs.Session("memory_limit_gb")} GB. The packages came from `restore/mirror.cs`, a proxy on the same machine that keeps every answer of nuget.org and the other feeds, so the feeds saw each request once. It limits the total speed and delays each answer by 20 ms. Both restores used it in the same way. Each measured series starts with one run that is not counted.");
        Say("""
            Linux with cgroup v1, root, 4 cores, 16 GB and about 60 GB of disk (`SFAH_RESTORE_LAB` names the folder):

                mise run restore:measure      # the four cases
                mise run restore:rivals       # uv and Bun in the same cases; both must be in PATH
                mise run restore:bytes        # what the build needs of the download
                mise run restore:verify       # 50 repositories
                mise run restore:mutate       # random changes, then again with -- --planted
                mise run restore:together     # parallel and killed restores
                mise run restore:private      # a feed with a password
                mise run restore:report       # this page; -- --check compares it with the data
            """);
    }
}
