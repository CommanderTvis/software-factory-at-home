#!/usr/bin/env dotnet
// Что стоят анализаторы в sfah check и совпадает ли его ответ с dotnet build: стоковая сборка, прежняя версия sfah и эта
// на решениях с многими анализаторами (Linux с cgroup v1, root, около трёх часов).
//
//   mise run bench:analyzers -- --before beeeae5                    собрать прежнюю версию из коммита и замерить, 3 круга
//   mise run bench:analyzers -- --before beeeae5 --runs 1 --project quartz   пробный прогон
//   mise run bench:analyzers:report                                 docs/analyzers.md по данным, -- --check сверяет
//
// Круг: стоковая полная сборка и сборка после правки тела, затем каждая версия sfah с пустым кэшем: первая проверка и проверка после той же правки.
// В первом круге ещё сверяются диагностики после подложенных нарушений, правки .editorconfig и смены версии анализатора, а в конце
// первая проверка и проверка после правки повторяются с SFAH_TRACE: на что ушло время. В замеры времени эти два ответа не входят.
#:include ../scripts/lib/Probe.cs
#:include lib/Shell.cs
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

const string Sdk = "11.0.100";
const int CapMb = 12288;
Subject[] subjects =
[
    new("quartz", "Quartz.NET", "https://github.com/quartznet/quartznet", "12c8a2598aa9c7862061d31b4658cba970853526", "Quartz.slnx",
        "src/Quartz/JobKey.cs", "        return base.CompareTo(other);", "        System.GC.KeepAlive(other);", "src/Quartz",
        ".editorconfig", "Directory.Packages.props", "Include=\"Meziantou.Analyzer\" Version=\"3.0.359\"", "Include=\"Meziantou.Analyzer\" Version=\"2.0.201\""),
    new("jellyfin", "Jellyfin (StyleCop)", "https://github.com/jellyfin/jellyfin", "8d9b2e8f7a75476ef4a9830960d8a38991f7144a", "Jellyfin.slnx",
        "MediaBrowser.Controller/Entities/Folder.cs", "                _linkedChildren = value;", "                System.GC.KeepAlive(value);", "src/Jellyfin.Extensions",
        ".editorconfig", "Directory.Packages.props", "Include=\"StyleCop.Analyzers\" Version=\"1.3.180\"", "Include=\"StyleCop.Analyzers\" Version=\"1.2.0-beta.556\""),
    // Свои анализаторы MudBlazor собираются из того же решения, и их обновление — это правка их кода, а не версии пакета.
    new("mudblazor", "MudBlazor", "https://github.com/MudBlazor/MudBlazor", "ae24f03a893481baebcb3804df19a54c4c9ff463", "src/MudBlazor.slnx",
        "src/MudBlazor/Extensions/EnumerableExtensions.cs", "        return source switch", "        System.GC.KeepAlive(source);", "src/MudBlazor",
        "src/.editorconfig", null, null, null),
];
const string Planted = """
    namespace Planted;

    public class planted_type
    {
        private int unused;
        public int Field;

        public int Constant() { return 1; }

        public void Run(string name)
        {
            int count = name.Length;
            if (name == null) throw new System.ArgumentNullException("name");
            var text = string.Format("{0}", name.ToUpper());
            System.Console.WriteLine(text.IndexOf("a") != -1 ? count : 0);
        }
    }

    """;
var work = Host.At("artifacts/analyzers-bench");
Cgroup? cgroup = null;

return Host.Script(() =>
{
    if (args is ["report", ..])
    {
        Report(check: args.Contains("--check"));
        return;
    }
    string Option(string name, string fallback) => Array.IndexOf(args, name) is >= 0 and var at && at + 1 < args.Length ? args[at + 1] : fallback;
    var runs = int.Parse(Option("--runs", "3"));
    var chosen = Option("--project", string.Join(',', subjects.Select(s => s.Name))).Split(',');
    var before = Option("--before", "") is { Length: > 0 } revision ? Git("--short=7", revision) : throw new Refusal("нужен --before <коммит>");
    Provenance.Require([.. Provenance.Code, "bench/analyzers.cs"]);
    Directory.CreateDirectory(work);
    var programs = new[] { ("before", BuildBefore(before)), ("after", Host.At("artifacts/dist/bin/sfah")) };
    cgroup = new Cgroup(CapMb);
    try
    {
        foreach (var subject in subjects.Where(s => chosen.Contains(s.Name)))
        {
            var rows = new List<string> { "version\trun\tstep\tseconds\texit\tdiagnostics\tmissing\textra" };
            var profile = new List<string> { "version\tstep\tstage\tseconds\tprojects" };
            var tree = Prepare(subject);
            for (var run = 1; run <= runs; run++)
                Round(subject, tree, run, programs, rows);
            Profile(subject, tree, programs, profile);
            if (runs < 3)
                continue;
            var data = Data(subject);
            Directory.CreateDirectory(Path.GetDirectoryName(data)!);
            File.WriteAllLines(data, rows);
            File.WriteAllLines(Stages(subject), profile);
            Console.WriteLine(Provenance.Write([data, Stages(subject)], $"mise run bench:analyzers -- --before {before} --project {subject.Name} --runs {runs}",
                [(subject.Name, $"{subject.Url}@{subject.Commit}")], [("sdk", Sdk), ("runs", $"{runs}"), ("cap_mb", $"{CapMb}"), ("before", before)]));
        }
    }
    finally
    {
        cgroup.Close();
    }
});

string Prepare(Subject subject)
{
    var tree = Path.Combine(work, subject.Name);
    if (!Directory.Exists(tree))
    {
        Directory.CreateDirectory(tree);
        Host.Run("git", ["init", "-q"], directory: tree);
        Host.Run("git", ["fetch", "-q", "--depth", "1", subject.Url, subject.Commit], directory: tree);
        Host.Run("git", ["checkout", "-q", "FETCH_HEAD"], directory: tree);
    }
    return tree;
}

void Reset(string tree, Subject subject)
{
    Host.Run("git", ["checkout", "-q", "--", "."], directory: tree);
    Host.Run("git", ["clean", "-xdffq"], directory: tree);
    File.WriteAllText(Path.Combine(tree, "global.json"), "{\"sdk\":{\"version\":\"" + Sdk + "\",\"rollForward\":\"disable\"}}");
    Restore(tree, subject);
}

void Restore(string tree, Subject subject) => Require(Command(tree, ["dotnet", "restore", subject.Solution, "-v:q"]));

void Round(Subject subject, string tree, int run, (string Version, string Sfah)[] programs, List<string> rows)
{
    // Шаги сверки: что изменить в дереве перед ответом.
    (string Step, Action Change)[] changes = run > 1 ? [] :
    [
        ("planted", () => File.WriteAllText(Path.Combine(tree, subject.PlantedFolder, "Planted.cs"), Planted.ReplaceLineEndings("\n"))),
        ("editorconfig", () => File.AppendAllText(Path.Combine(tree, subject.EditorConfig),
            "\n[*.cs]\ndotnet_diagnostic.CA1822.severity = warning\ndotnet_diagnostic.CA1304.severity = warning\ndotnet_diagnostic.IDE0007.severity = warning\n")),
        .. subject.PackagesFile is null ? [] : new (string, Action)[] { ("update", () => { Replace(Path.Combine(tree, subject.PackagesFile), subject.From!, subject.To!); Restore(tree, subject); }) },
    ];
    var stock = new Dictionary<string, HashSet<string>>();

    void Add(string version, string step, Outcome outcome)
    {
        var (missing, extra) = ("", "");
        if (version == "stock")
            stock[step] = outcome.Diagnostics;
        // После правки тела стоковая сборка называет только перекомпилированное, и сверять с ней нечего.
        else if (stock.TryGetValue(step, out var expected) && step != "body")
        {
            (missing, extra) = ($"{expected.Except(outcome.Diagnostics).Count()}", $"{outcome.Diagnostics.Except(expected).Count()}");
            var log = Path.Combine(work, $"{subject.Name}-{version}-{step}.diff");
            File.WriteAllLines(log, [.. expected.Except(outcome.Diagnostics).Select(l => "- " + l), .. outcome.Diagnostics.Except(expected).Select(l => "+ " + l)]);
        }
        rows.Add(string.Create(CultureInfo.InvariantCulture, $"{version}\t{run}\t{step}\t{outcome.Seconds:0.00}\t{outcome.Exit}\t{outcome.Diagnostics.Count}\t{missing}\t{extra}"));
        Console.WriteLine($"{subject.Name}\t{rows[^1]}");
    }

    Outcome Build(bool incremental) => Command(tree, ["dotnet", "build", subject.Solution, .. incremental ? Array.Empty<string>() : ["--no-incremental"],
        "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:SfahDisabled=true", "-nologo", "-tl:off"]);

    Reset(tree, subject);
    Add("stock", "cold", Ran(Build(incremental: false)));
    Edit(tree, subject);
    Add("stock", "body", Ran(Build(incremental: true)));
    foreach (var (step, change) in changes)
    {
        Reset(tree, subject);
        change();
        Add("stock", step, Ran(Build(incremental: false)));
    }

    foreach (var (version, sfah) in run % 2 == 1 ? programs : programs.Reverse())
    {
        var home = Path.Combine(work, "home");
        Host.Delete(home);
        Outcome Check() => Command(tree, [sfah, "check", subject.Solution, "--limit", "0"], home);
        try
        {
            Reset(tree, subject);
            Add(version, "cold", Ran(Check()));
            // Воркер не запоминает хеш файла, записанного только что.
            Thread.Sleep(1500);
            Edit(tree, subject);
            Thread.Sleep(1500);
            Add(version, "body", Ran(Check()));
            foreach (var (step, change) in changes)
            {
                Reset(tree, subject);
                change();
                Thread.Sleep(1500);
                Add(version, step, Ran(Check()));
            }
        }
        finally
        {
            Command(tree, [sfah, "stop"], home);
        }
    }
}

// Время стадий по всем проектам вместе. Проекты и фреймворки проверяются одновременно, поэтому сумма больше времени команды.
void Profile(Subject subject, string tree, (string Version, string Sfah)[] programs, List<string> rows)
{
    foreach (var (version, sfah) in programs)
    {
        var home = Path.Combine(work, "home");
        var trace = Path.Combine(work, "trace.tsv");
        Host.Delete(home);
        try
        {
            Reset(tree, subject);
            foreach (var step in new[] { "cold", "body" })
            {
                if (step == "body")
                    Edit(tree, subject);
                Thread.Sleep(1500);
                File.WriteAllText(trace, "");
                Ran(Command(tree, [sfah, "check", subject.Solution, "--limit", "0"], home, trace));
                var lines = File.ReadLines(trace).Select(line => line.Split('\t')).ToArray();
                foreach (var stage in lines.Where(line => line[0] == "stage").GroupBy(line => line[2])
                    .Select(group => (group.Key, Seconds: group.Sum(line => long.Parse(line[4], CultureInfo.InvariantCulture) - long.Parse(line[3], CultureInfo.InvariantCulture)) / 1000.0, Count: group.Count()))
                    .Where(stage => stage.Seconds >= 0.05).OrderByDescending(stage => stage.Seconds))
                    rows.Add(string.Create(CultureInfo.InvariantCulture, $"{version}\t{step}\t{stage.Key}\t{stage.Seconds:0.00}\t{stage.Count}"));
                foreach (var line in rows.Where(row => row.StartsWith($"{version}\t{step}\t", StringComparison.Ordinal)))
                    Console.WriteLine($"{subject.Name}\t{line}");
            }
        }
        finally
        {
            Command(tree, [sfah, "stop"], home);
        }
    }
}

// Код 0 и 1 — ответ о коде, остальное — сбой программы, и его время ничего не значит.
static Outcome Ran(Outcome outcome) => outcome.Exit is 0 or 1 ? outcome : throw new Refusal($"код {outcome.Exit}:\n{outcome.Text}");

static void Require(Outcome outcome)
{
    if (outcome.Exit != 0)
        throw new Refusal($"код {outcome.Exit}:\n{outcome.Text}");
}

Outcome Command(string tree, string[] command, string? home = null, string? trace = null)
{
    var environment = new Dictionary<string, string> { ["MSBUILDDISABLENODEREUSE"] = "1", ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0", ["DOTNET_NOLOGO"] = "1", ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" };
    foreach (var name in new[] { "PATH", "HOME", "DOTNET_ROOT", "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "SSL_CERT_FILE", "NUGET_PACKAGES" })
    {
        if (Environment.GetEnvironmentVariable(name) is { } value)
            environment[name] = value;
    }
    if (home is not null)
        environment["SFAH_HOME"] = home;
    if (trace is not null)
        environment["SFAH_TRACE"] = trace;
    var log = Path.Combine(work, "command.log");
    var watch = Stopwatch.StartNew();
    using var process = Cgroup.Start(command, tree, environment, log);
    if (!process.WaitForExit(TimeSpan.FromMinutes(30)))
        throw new Refusal($"{string.Join(' ', command)}: не завершилась за 30 минут");
    var seconds = watch.Elapsed.TotalSeconds;
    // Демон наследует файл вывода и держит его открытым, читать это не мешает.
    var text = File.ReadAllText(log);
    if (cgroup!.OomKills() > 0)
        throw new Refusal($"не хватило {CapMb} МБ: {string.Join(' ', command)}");
    var diagnostics = text.Split('\n').Where(line => Diagnostic().IsMatch(line))
        .Select(line => Project().Replace(line.Trim(), "").Replace(tree + "/", "", StringComparison.Ordinal))
        .Select(line => Node().Replace(line, ""))
        .ToHashSet(StringComparer.Ordinal);
    return new(seconds, process.ExitCode, diagnostics, text);
}

void Edit(string tree, Subject subject) => Replace(Path.Combine(tree, subject.Source), subject.Anchor, subject.Statement + "\n" + subject.Anchor);

static void Replace(string path, string from, string to)
{
    var bytes = File.ReadAllBytes(path);
    var text = Encoding.UTF8.GetString(bytes);
    var at = text.IndexOf(from, StringComparison.Ordinal);
    if (at < 0)
        throw new Refusal($"{path}: место правки не найдено: {from}");
    if (text.Contains("\r\n", StringComparison.Ordinal))
        to = to.Replace("\n", "\r\n", StringComparison.Ordinal);
    File.WriteAllBytes(path, Encoding.UTF8.GetBytes(string.Concat(text.AsSpan(0, at), to, text.AsSpan(at + from.Length))));
}

static string Git(params string[] revision) => Host.Output("git", ["-C", Host.Root, "rev-parse", .. revision]).Trim();

// Прежняя версия собирается из git в отдельной папке. Roslyn с патчами берётся готовый, если патчи те же.
string BuildBefore(string revision)
{
    var folder = Path.Combine(work, revision);
    var program = Path.Combine(folder, "artifacts/dist/bin/sfah");
    if (File.Exists(program))
        return program;
    Host.Delete(folder);
    Directory.CreateDirectory(folder);
    var archive = folder + ".tar";
    Host.Run("git", ["-C", Host.Root, "archive", "-o", archive, revision]);
    TarFile.ExtractToDirectory(archive, folder, overwriteFiles: true);
    File.Delete(archive);
    if (Git($"{revision}:roslyn") == Git("HEAD:roslyn"))
    {
        foreach (var ready in new[] { "artifacts/roslyn", "artifacts/stamps", ".roslyn" })
            Host.Copy(Host.At(ready), Path.Combine(folder, ready));
    }
    Host.Run("dotnet", ["run", "--file", "scripts/build.cs"], directory: folder);
    return program;
}

string Stages(Subject subject) => Host.At($"bench/results/analyzers/{subject.Name}.profile.tsv");

string Data(Subject subject) => Host.At($"bench/results/analyzers/{subject.Name}.tsv");

void Report(bool check)
{
    static double Median(IEnumerable<double> values) => values.Order().ToArray() is var sorted ? sorted[sorted.Length / 2] : 0;
    static string Cell(IEnumerable<double> values) => string.Create(CultureInfo.InvariantCulture, $"{Median(values):0.0} ({values.Min():0.0}–{values.Max():0.0})");
    var text = new StringBuilder("""
        # Analyzers in `sfah check`

        `sfah check` runs the analyzers of a project after the compiler check, so it reports what `dotnet build` reports. After an edit inside a method it repeats only what the edit can change: the edited files, and the whole project only for analyzers that sum up all method bodies. The tables compare stock `dotnet build`, Software Factory at Home when it repeated every analyzer, and now. Seconds are the whole command: the median, the smallest and the largest in parentheses. The first check starts with an empty cache and a new daemon, the packages already restored. The edit adds one statement to a method body in a project others depend on; stock then runs an incremental `dotnet build`.

        A change of a declaration still repeats every analyzer of the project. Six analyzers of .NET, ASP.NET Core and Meziantou that ask for the whole project are repeated for less, because their source was reviewed: `worker/src/Analysis/Reviewed.cs` names the exact builds, and any other build is repeated in full.

        The edit is the first one after a check of the whole solution. If that check ran short of memory, the daemon moved the compiled state of some projects to disk, and the first edit also reads it back (stage `restore`) and starts the generators of the project from nothing (`generate`).

        "Missing" counts lines `dotnet build --no-incremental` prints and the check does not: any number above zero is a wrong answer. "Extra" counts lines only the check prints. A check goes on to the dependents of a failed project and a build stops there, so extra lines are expected after a failure.

        This file is generated: `mise run bench:analyzers:report`.

        """.ReplaceLineEndings("\n"));
    var found = subjects.Where(subject => File.Exists(Data(subject))).ToArray();
    if (found.Length == 0)
        throw new Refusal("нет данных в bench/results/analyzers");
    foreach (var subject in found)
    {
        var session = Provenance.Load(Data(subject))["sessions"]!.AsArray()[^1]!;
        var rows = File.ReadLines(Data(subject)).Skip(1).Select(line => line.Split('\t')).ToArray();
        text.Append($"\n## {subject.Title}\n\n{subject.Url}, commit `{subject.Commit[..7]}`, `{subject.Solution}`, SDK {session["sdk"]}. Runs: {session["runs"]}. Before: `{session["before"]}`.\n\n");
        text.Append("| Seconds | `dotnet build` | Check before | Check now |\n|---|---|---|---|\n");
        foreach (var (step, title) in new[] { ("cold", "Full build or first check"), ("body", "After an edit in a method body") })
            text.Append($"| {title} | {string.Join(" | ", new[] { "stock", "before", "after" }.Select(v => Cell(rows.Where(r => r[0] == v && r[2] == step).Select(r => double.Parse(r[3], CultureInfo.InvariantCulture)))))} |\n");
        text.Append("\n| Compared with `dotnet build` | Lines in the build | Before: missing / extra | Now: lines, missing / extra | Exit codes: build, check |\n|---|---|---|---|---|\n");
        foreach (var (step, title) in new[] { ("cold", "Unchanged code"), ("planted", "A file with planted violations"), ("editorconfig", "Rules switched on in `.editorconfig`"), ("update", "Another version of an analyzer package") })
        {
            string[]? Row(string version) => rows.FirstOrDefault(r => r[0] == version && r[1] == "1" && r[2] == step);
            if (Row("stock") is not { } stock || Row("before") is not { } old || Row("after") is not { } now)
                continue;
            text.Append($"| {title} | {stock[5]} | {old[6]} / {old[7]} | {now[5]}, {now[6]} / {now[7]} | {stock[4]}, {now[4]} |\n");
        }
        // wait — очередь за ядрами, а не работа.
        var stages = File.ReadLines(Stages(subject)).Skip(1).Select(line => line.Split('\t')).Where(row => row[1] == "body" && row[2] != "wait").ToArray();
        string Largest(string version) => string.Join(", ", stages.Where(row => row[0] == version).Take(5).Select(row => $"{row[2]} {double.Parse(row[3], CultureInfo.InvariantCulture).ToString("0.0", CultureInfo.InvariantCulture)}"));
        text.Append($"\nLargest stages after the edit, in seconds added up over projects and frameworks that run at the same time. Before: {Largest("before")}. Now: {Largest("after")}.\n");
        var machine = session["machine"]!;
        text.Append(CultureInfo.InvariantCulture, $"\nMachine: {machine["cpu"]}, {machine["cores"]} cores, {machine["memory_gb"]} GB, cgroup limit {session["cap_mb"]} MB, {machine["system"]}, {((string)session["date"]!)[..10]}. Data and passport: `bench/results/analyzers`.\n\n");
        text.Append($"```shell\n{session["command"]}\n```\n");
    }
    var path = Host.At("docs/analyzers.md");
    if (!check)
        File.WriteAllText(path, text.ToString());
    else if (!File.Exists(path) || File.ReadAllText(path) != text.ToString())
        throw new Refusal("docs/analyzers.md не соответствует данным: mise run bench:analyzers:report");
}

/// <param name="Source">Файл правки тела.</param>
/// <param name="Anchor">Строка в нём, перед которой встаёт Statement.</param>
/// <param name="PackagesFile">Файл с версией анализатора или null, если её сменить нечем.</param>
internal sealed record Subject(string Name, string Title, string Url, string Commit, string Solution, string Source, string Anchor, string Statement,
    string PlantedFolder, string EditorConfig, string? PackagesFile, string? From, string? To);

internal sealed record Outcome(double Seconds, int Exit, HashSet<string> Diagnostics, string Text);

internal static partial class Program
{
    [GeneratedRegex(@"(^|: )(warning|error) [A-Za-z]+\d+:")]
    private static partial Regex Diagnostic();

    [GeneratedRegex(@" \[[^\]]*proj(::[^\]]*)?\]$")]
    private static partial Regex Project();

    [GeneratedRegex(@"^\d+>")]
    private static partial Regex Node();
}
