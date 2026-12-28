#!/usr/bin/env dotnet
// Документ docs/guarantees.md по данным замера и вердикт для выпуска. Числа берутся только из данных с паспортом.
//
//   mise run perf:report                 построить docs/guarantees.md
//   mise run perf:report -- --check      сверить готовый документ с данными, код выхода 1 при расхождении
//   mise run perf:report -- --gate       код выхода 1, если гарантия не подтверждена тремя базовыми машинами для этого кода
#:package Tomlyn@0.19.0
#:include ../scripts/lib/Host.cs
#:include lib/Stats.cs
#:include lib/Machine.cs
#:include lib/Guarantees.cs
#:include lib/Calibration.cs
#:include lib/Records.cs
#:include lib/Compare.cs

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

return Host.Script(() =>
{
    var guarantees = Guarantees.Load(Host.At("perf/guarantees.toml"));
    var baseline = Baseline.Load(Host.At("perf/baseline.toml"));
    var machines = Machines();
    var calibration = Calibrations();
    var text = Document(guarantees, baseline, machines, calibration);
    var target = Host.At("docs/guarantees.md");

    if (args.Contains("--gate"))
    {
        var failures = Gate(guarantees, machines);
        if (failures.Count == 0)
        {
            Console.WriteLine("гарантии: все подтверждены для этого кода");
            return;
        }
        foreach (var failure in failures)
            Console.Error.WriteLine(failure);
        throw new Refusal($"гарантии не подтверждены: {failures.Count}. Выпуск не собран (или --unguaranteed, если это осознанно).");
    }
    if (args.Contains("--check"))
    {
        if (!File.Exists(target) || File.ReadAllText(target) != text)
            throw new Refusal("docs/guarantees.md не соответствует данным: mise run perf:report");
        Console.WriteLine("docs/guarantees.md соответствует данным");
        return;
    }
    File.WriteAllText(target, text);
    Console.WriteLine($"записано: {Path.GetRelativePath(Host.Root, target)}");
});

/// <summary>Все папки машин в perf/results. Без паспорта или с изменёнными данными — отказ, отчёт не строится.</summary>
static List<MachineData> Machines()
{
    var result = new List<MachineData>();
    var root = Host.At("perf/results");
    if (!Directory.Exists(root))
        return result;
    foreach (var folder in Directory.GetDirectories(root).OrderBy(Path.GetFileName, StringComparer.Ordinal))
    {
        var id = Path.GetFileName(folder);
        var runs = Path.Combine(folder, "runs.tsv");
        if (!File.Exists(runs))
            continue;
        var calibration = Path.Combine(folder, "calibration-runs.tsv");
        var passport = Provenance.Load(runs, calibration);
        var last = passport["sessions"]!.AsArray()[^1]!.AsObject();
        var rows = File.ReadAllLines(runs).Skip(1).Where(line => line.Length > 0).Select(Run.Parse).ToList();
        var outdated = Provenance.Outdated(passport);
        result.Add(new MachineData(id, last["baseline"]?.GetValue<string>() == "yes", rows, passport, last["date"]!.GetValue<string>(),
            string.Join(", ", outdated)));
    }
    return result;
}

/// <summary>Эталонные заходы калибровки всех базовых машин: работа → значения, в секундах.</summary>
static Dictionary<string, List<double>> Calibrations()
{
    var values = new Dictionary<string, List<double>>();
    foreach (var file in Directory.Exists(Host.At("perf/calibration")) ? Directory.GetFiles(Host.At("perf/calibration"), "*.tsv") : [])
    {
        Provenance.Load(file);
        foreach (var line in File.ReadLines(file).Skip(1).Where(line => line.Length > 0))
        {
            var f = line.Split('\t');
            if (!values.TryGetValue(f[2], out var list))
                values[f[2]] = list = [];
            list.Add(double.Parse(f[3], CultureInfo.InvariantCulture));
        }
    }
    return values;
}

/// <summary>Вердикт по каждой гарантии: по строке на машину, с данными из её файлов.</summary>
static List<(Guarantee G, Verdict V, MachineData M)> Verdicts(List<Guarantee> guarantees, List<MachineData> machines) =>
    [.. guarantees.SelectMany(g => machines.Where(m => File.Exists(Path.Combine(Host.At("perf/results"), m.Id, "runs.tsv"))).Select(m => (g, Verdict.Of(g, m.Id, m.Runs, m.Baseline), m)))];

/// <summary>Гарантия подтверждена, если три базовые машины проходят её отдельно и данные этого кода. Цели не гарантии.</summary>
static List<string> Gate(List<Guarantee> guarantees, List<MachineData> machines)
{
    var failures = new List<string>();
    if (guarantees.All(g => g.Target))
        failures.Add("нет ни одной гарантии со статусом guaranteed: выпуск без обещаний не проверяется");
    foreach (var g in guarantees.Where(g => !g.Target))
    {
        var rows = Verdicts([g], machines);
        var passing = rows.Where(r => r.V.Passes && r.M.Outdated.Length == 0).Select(r => r.M.Id).Distinct().Count();
        var stale = rows.Where(r => r.M.Outdated.Length > 0).Select(r => $"{r.M.Id} ({r.M.Outdated})");
        if (passing < 3)
            failures.Add($"{g.Name}: проходят {passing} базовых машин из трёх; {string.Join("; ", rows.Select(r => $"{r.M.Id}: {r.V.Why}"))}" +
                (stale.Any() ? $"; код изменён после замера: {string.Join(", ", stale)}" : ""));
    }
    return failures;
}

static string Document(List<Guarantee> guarantees, Baseline baseline, List<MachineData> machines, Dictionary<string, List<double>> calibration)
{
    var verdicts = Verdicts(guarantees, machines);
    var text = new StringBuilder();
    void Line(string line = "") => text.Append(line).Append('\n');
    Line("# Performance guarantees");
    Line();
    Line("Generated by `mise run perf:report` from the data in `perf/results`, with the passports next to it. Do not edit by hand: `mise run perf:report -- --check` compares this file with the data.");
    Line();
    Line("## What is promised");
    Line();
    Line("A guarantee has a command as an agent types it, a state before it, a bound (time, memory or bytes) and a share of runs. Its meaning in words:");
    Line();
    Line("> On the baseline computer at least 95 of 100 runs finish within the bound, with 95 % confidence.");
    Line();
    Line("A promise is kept only when three different baseline computers pass it separately, and the data is from the code of this release. Targets are measured and shown, but nothing is promised for them.");
    Line();
    // Строка на гарантию: что измерено на базовых машинах и выполняется ли обещание. Цели выводятся так же, без права «гарантировано».
    string Measured(Guarantee g, out bool meets, out int valid, out int misses, out double lower, out double slowest)
    {
        var rows = verdicts.Where(v => v.G.Name == g.Name && v.M.Baseline).ToList();
        valid = rows.Sum(r => r.V.Valid);
        misses = rows.Sum(r => r.V.Misses);
        lower = rows.Select(r => r.V.Lower).DefaultIfEmpty(double.NaN).Min();
        slowest = rows.Where(r => r.V.Valid > 0).Select(r => r.V.Worst).DefaultIfEmpty(double.NaN).Max();
        meets = rows.Count > 0 && rows.All(r => r.V.Valid >= g.Runs && r.V.Lower >= g.Share);
        return rows.Count == 0 ? "not measured yet" : $"{rows.Count} baseline machine(s)";
    }
    void Table(IEnumerable<Guarantee> entries)
    {
        Line("| name | command | state before | promise | valid runs | misses | share within bound (95 % lower bound) | slowest run | promise met | status |");
        Line("|---|---|---|---|---|---|---|---|---|---|");
        foreach (var g in entries)
        {
            var machines = Measured(g, out var meets, out var valid, out var misses, out var lower, out var slowest);
            var passing = verdicts.Count(v => v.G.Name == g.Name && v.M.Baseline && v.V.Valid >= g.Runs && v.V.Lower >= g.Share);
            var status = g.Target ? "target" : passing >= 3 ? "guaranteed" : "not confirmed";
            var slow = double.IsNaN(slowest) ? "–" : $"{slowest:0.###} {g.Unit}";
            var lowerText = double.IsNaN(lower) ? "–" : Stats.Percent(lower);
            Line($"| {g.Name} | `{g.Command}` | {g.State} | {g.Promise} | {valid} | {misses} | {lowerText} | {slow} | {(machines == "not measured yet" ? "not measured" : meets ? "yes" : "no")} | {status} |");
        }
    }
    Line("## Guarantees");
    Line();
    var promised = guarantees.Where(g => !g.Target).ToList();
    if (promised.Count == 0)
        Line("No guarantee is promised yet. A promise needs the same result on three baseline computers, separately, with data from the code of the release. The rows below are measured and shown; the status says what is promised.");
    else
        Table(promised);
    Line();
    Line("## Targets");
    Line();
    Line("A target is measured and shown, never promised. Its bound is a wish from the brief, or a bound set from the pilot, and it is not a promise. `promise met` says whether the measured runs reach the promised share within the bound.");
    Line();
    Table(guarantees.Where(g => g.Target && !g.Missing));
    Line();
    var missing = guarantees.Where(g => g.Missing).ToList();
    var measuredTargets = guarantees.Where(g => g.Target && !g.Missing).ToList();
    bool Reached(Guarantee g)
    {
        var rows = verdicts.Where(v => v.G.Name == g.Name && v.M.Baseline).ToList();
        return rows.Count > 0 && rows.All(r => r.V.Valid >= g.Runs && r.V.Lower >= g.Share);
    }
    var notReached = measuredTargets.Count(g => !Reached(g));
    Line($"Targets not reached: {notReached} of {measuredTargets.Count} measured targets; not measured yet: {missing.Count}.");
    Line();
    Line("## Not measured yet");
    Line();
    foreach (var g in missing)
        Line($"- {g.Name}: {g.Command}. {g.Note}");
    Line();
    Line("## Baseline computer");
    Line();
    Line($"CPU: {string.Join("; ", baseline.Cpu)}. {baseline.Cores} cores, memory {baseline.MemoryMin:0}–{baseline.MemoryMax:0} GiB, no swap, Linux kernel {baseline.KernelPrefix}*, ext4, virtual machine. The rules are in `perf/baseline.toml`.");
    Line();
    Line("Calibration, each workload in seconds: the reference is the median of the calibration sets, the spread shows how steady the machine is.");
    Line();
    Line("| workload | reference | lowest | highest | tolerance |");
    Line("|---|---|---|---|---|");
    foreach (var (name, (reference, tolerance)) in baseline.Calibration)
    {
        if (!calibration.TryGetValue(name, out var values) || values.Count == 0)
            continue;
        var sorted = values.OrderBy(v => v).ToList();
        Line($"| {name} | {reference:0.000} | {sorted[0]:0.000} | {sorted[^1]:0.000} | ±{tolerance:P0} |");
    }
    Line();
    Line("## Harness self-test");
    Line();
    Line("`mise run perf:selftest` checks the statistics by simulation, and the measuring path on a fake `sfah` (`perf/selftest/fake`) with slowdowns planted into it. Its data is in `perf/selftest/results`, with passports.");
    Line();
    foreach (var line in SelfTest())
        Line(line);
    Line("## Growth with size");
    Line();
    Line("Median and slowest valid run of each check, by solution size (small 10 projects, medium 100, large 300), on the baseline computers measured here. Measured, not calculated.");
    Line();
    Line("| check | small | medium | large |");
    Line("|---|---|---|---|");
    foreach (var check in new[] { "first", "body", "api", "new-file", "nothing", "new-worktree", "error", "four-worktrees" })
    {
        var cells = new List<string>();
        foreach (var size in new[] { "small", "medium", "large" })
        {
            var name = $"sfah-check.{check}.{size}";
            var seconds = machines.Where(m => m.Baseline).SelectMany(m => m.Runs).Where(r => r.Guarantee == name && r.Valid).Select(r => r.Seconds).OrderBy(s => s).ToList();
            cells.Add(seconds.Count == 0 ? "not measured" : $"{seconds[seconds.Count / 2]:0.###} s, slowest {seconds[^1]:0.###} s");
        }
        Line($"| {check} | {string.Join(" | ", cells)} |");
    }
    Line();
    Line("## Data");
    Line();
    Line("| machine | baseline | valid runs | invalid runs | measured | code changed since |");
    Line("|---|---|---|---|---|---|");
    foreach (var m in machines)
        Line($"| {m.Id} | {(m.Baseline ? "yes" : "no")} | {m.Valid} | {m.Invalid} | {m.Date} | {(m.Outdated.Length == 0 ? "no" : m.Outdated)} |");
    Line();
    Line("Invalid runs are not in the shares. Each one is kept in `runs.tsv` with its reason, and a run is repeated once. Data of an earlier run that was superseded by a fixed verdict rule is kept beside the current data, in `superseded-*` folders, and is not used.");
    Line();
    Line("## Method");
    Line();
    Line("Shares are exact binomial bounds (Clopper–Pearson, one-sided 95 %). With 59 runs and no miss the share is at least 95 %; with 10 runs, at least 74 %. Nothing is assumed about how the times are spread.");
    Line();
    Line("Each round runs every guarantee once, in a random order printed with its seed. A run is only counted when the machine is quiet: no other process is busy, no swap, and the hypervisor steal is under 1 % (at least 50 ms). Before a measured run the harness waits for the daemon's background work to end, and records that wait.");
    Line();
    Line("The state is prepared and checked by the harness: a warm daemon must run with the measurement's label in its environment, a cold start needs an empty home folder. The time is taken from the start of the command to its end on a monotonic clock. The answer must be right: exit code, the message and the number of projects, or, for an error, the code CS0029. A wrong answer counts as a miss, however fast it is.");
    Line();
    Line("A plan stops early only when it can no longer reach the share (`Stats.FailedEarly`). It never stops early because it has already passed.");
    Line();
    Line("Calibration runs before the first round, before every round and after the last. A calibration outside its tolerance is retried after 30 s, up to five times; every attempt is recorded in calibration-runs.tsv, and a round never runs without a passing calibration. It never corrects a result."); 
    Line();
    Line("Calculated, not measured: the number of runs per share, the bounds of shares, the detectable slowdown. Measured: all times, memory and bytes in the data.");
    return text.ToString();
}


/// <summary>Самопроверка из данных с паспортом: статистика как текст и подделка с отклонениями как таблица.</summary>
static List<string> SelfTest()
{
    var lines = new List<string>();
    var stats = Host.At("perf/selftest/results/stats.txt");
    var planted = Host.At("perf/selftest/results/selftest.tsv");
    if (!File.Exists(stats) || !File.Exists(planted))
    {
        lines.Add("Not measured yet: `mise run perf:selftest`.");
        return lines;
    }
    Provenance.Load(stats);
    Provenance.Load(planted);
    lines.Add("Statistics (simulation, 20 000 repetitions per line):");
    lines.Add("");
    lines.Add("```text");
    lines.AddRange(File.ReadAllLines(stats));
    lines.Add("```");
    lines.Add("");
    lines.Add("Planted slowdowns against a clean fake, 60 rounds, the versions taking turns in each round:");
    lines.Add("");
    lines.Add("| case | expected | result | detail |");
    lines.Add("|---|---|---|---|");
    lines.AddRange(File.ReadAllLines(planted).Skip(1).Select(line => "| " + string.Join(" | ", line.Split('\t')) + " |"));
    lines.Add("");
    return lines;
}

/// <summary>Данные одной машины: прогоны, паспорт и признак базовой машины.</summary>
internal sealed record MachineData(string Id, bool Baseline, List<Run> Runs, JsonObject Passport, string Date, string Outdated)
{
    public int Valid => Runs.Count(r => r.Valid);
    public int Invalid => Runs.Count(r => !r.Valid);
}

