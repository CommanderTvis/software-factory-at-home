#!/usr/bin/env dotnet
// Замер гарантий: проверяет perf/guarantees.toml на этой машине и дописывает данные в perf/results/<идентификатор>/.
//
//   mise run perf                          всё, что в файле, на базовой машине, в пределах четырёх часов
//   mise run perf -- --only check-body@small,check-first@small   названные гарантии (имя или сценарий@размер)
//   mise run perf -- --quick               по три прогона на гарантию: проверить, что всё работает; гарантий не даёт
//   mise run perf -- --time 1h             остановиться через час; повтор той же командой продолжает с места остановки
//   mise run perf -- --other               другая машина для сравнения: данные есть, слова «гарантировано» нет
//   mise run perf -- --seed 7              порядок прогонов по числу 7 (печатается всегда)
//   mise run perf -- --pilot               пилотный замер для выбора границ: runs-pilot.tsv, вердикт его не читает
//
// Порядок: круги. В каждом круге каждая гарантия ещё раз, в случайном порядке; версии в паре чередуются.
// Так прерванный замер полезен: у каждой гарантии уже есть первые круги. Калибровка идёт до первого круга, между кругами и после.
// Каждая попытка записывается, даже недействительная, с причиной. Ничего не удаляется и не заменяется.
#:package Tomlyn@0.19.0
#:include ../scripts/lib/Host.cs
#:include lib/Stats.cs
#:include lib/Machine.cs
#:include lib/Guarantees.cs
#:include lib/Calibration.cs
#:include lib/Records.cs
#:include lib/Generated.cs
#:include lib/Scenarios.cs

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

return Host.Script(() =>
{
    if (args.Contains("--help") || args.Contains("-h"))
    {
        // Без этой проверки помощь запускала бы полный замер: см. описание наверху файла.
        Console.WriteLine("""
            mise run perf -- [ПАРАМЕТРЫ]

              --only ИМЯ,...     гарантии по имени (sfah-check.body.small) или по сценарию@размеру (check-body@small)
              --quick            по три прогона на гарантию: проверить, что всё работает; гарантий не даёт
              --pilot            пилотный замер для выбора границ: runs-pilot.tsv, вердикт его не читает
              --time 4           предел в часах, по умолчанию 4; повтор той же командой продолжает
              --rounds N         не больше N кругов на гарантию (пилот); доля в вердикте считается по плану гарантии
              --seed N           порядок прогонов по числу N, печатается в начале
              --other            другая машина для сравнения: данные есть, «гарантировано» не пишется
            """);
        return;
    }
    string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var at && at + 1 < args.Length ? args[at + 1] : null;
    var quick = args.Contains("--quick");
    var other = args.Contains("--other");
    var only = Option("--only")?.Split(',', StringSplitOptions.RemoveEmptyEntries);
    var limit = Option("--time") is { } hours ? TimeSpan.FromHours(double.Parse(hours.TrimEnd('h'), CultureInfo.InvariantCulture)) : TimeSpan.FromHours(4);
    var seed = Option("--seed") is { } text ? int.Parse(text, CultureInfo.InvariantCulture) : RandomNumberGenerator.GetInt32(1, int.MaxValue);
    var random = new Random(seed);

    var guarantees = Guarantees.Load(Host.At("perf/guarantees.toml"));
    var baseline = Baseline.Load(Host.At("perf/baseline.toml"));
    var work = Path.Combine(Environment.GetEnvironmentVariable("HOME") ?? "/root", ".cache", "sfah-perf");
    var lab = new Lab { Root = Path.Combine(work, "lab") };
    Directory.CreateDirectory(lab.Root);
    var machine = Fingerprint.Read(work);
    var id = machine.Identifier(MachineNonce.Get(work));
    var mismatches = baseline.Mismatches(machine);
    var isBaseline = mismatches.Count == 0;
    if (!isBaseline && !other)
        throw new Refusal($"машина не базовая, гарантий не будет. Причины: {string.Join("; ", mismatches)}. Для сравнения: --other");

    var selected = guarantees.Where(g => only is null || only.Contains(g.Name) || only.Contains(g.Scenario)).ToList();
    if (only is { } wanted && wanted.FirstOrDefault(w => !guarantees.Any(g => g.Name == w || g.Scenario == w)) is { } unknown)
        throw new Refusal($"нет гарантии {unknown}");
    if (selected.Count == 0)
        throw new Refusal("нет гарантий для замера");
    foreach (var g in selected)
        _ = ScenarioOf(g);

    var tool = new Tool("sfah", Host.At("artifacts/dist/bin/sfah"));
    if (!File.Exists(tool.Sfah))
        throw new Refusal("нет artifacts/dist/bin/sfah: mise run build");

    var dir = Host.At($"perf/results/{id}");
    Directory.CreateDirectory(dir);
    // Пилотный замер подбирает границы и не решает ничего: его данные лежат отдельно, вердикт читает только runs.tsv.
    var stem = args.Contains("--pilot") ? "pilot" : "runs";
    var runsFile = Path.Combine(dir, $"{stem}.tsv");
    var calibrationFile = Path.Combine(dir, $"calibration-{stem}.tsv");
    if (!File.Exists(runsFile))
        File.WriteAllText(runsFile, Run.Header + "\n");
    if (!File.Exists(calibrationFile))
        File.WriteAllText(calibrationFile, CalibrationLog.Header + "\n");
    // Круг считается сделанным, когда в нём есть действительный прогон; недействительные при возобновлении повторяются.
    var done = File.ReadAllLines(runsFile).Skip(1).Select(Run.Parse).Where(r => r.Valid).Select(r => (r.Guarantee, r.Round)).ToHashSet();
    var invalid = File.ReadAllLines(runsFile).Skip(1).Select(Run.Parse).Count(r => !r.Valid);
    var attempts = File.ReadAllLines(runsFile).Count() - 1;

    Console.WriteLine($"машина {id}: {(isBaseline ? "базовая" : "не базовая, только сравнение")}; порядок по числу {seed}; предел {limit.TotalHours:0.##} ч");
    var started = Stopwatch.StartNew();
    var sizes = Generated.Sizes.ToDictionary(s => s.Name, s => new Size(s.Name, s.Projects));
    var commits = new Dictionary<string, string>();
    foreach (var size in sizes.Values)
        commits[size.Name] = lab.Commit(size);

    var before = Calibrate(baseline, lab, work, calibrationFile, "before", 0, other);
    if (!before)
        throw new Refusal("калибровка до замера вне допуска: машина не тихая или не базовая, см. perf/results");

    var cap = Option("--rounds") is { } capText ? int.Parse(capText, CultureInfo.InvariantCulture) : int.MaxValue;
    var planned = selected.ToDictionary(g => g.Name, g => Math.Min(quick ? 3 : int.MaxValue, Math.Min(cap, g.Runs)));
    var failed = new HashSet<string>();
    var rounds = planned.Values.Max();
    var consecutive = 0;
    var passportCommand = $"mise run perf -- {string.Join(' ', args)}".TrimEnd();
    var details = new List<(string, string)> { ("machine", id), ("seed", seed.ToString(CultureInfo.InvariantCulture)), ("time limit", $"{limit.TotalHours:0.##} h"), ("baseline", isBaseline ? "yes" : "no"), ("quick", quick ? "yes" : "no"), ("guarantees", string.Join(", ", selected.Select(g => g.Name))) };
    var sources = sizes.Values.Select(size => (size.Name, $"{Generated.Version}, {size.Projects} projects, commit {commits[size.Name]}")).ToList();

    for (var round = 1; round <= rounds; round++)
    {
        if (started.Elapsed > limit)
            break;
        var items = selected
            .Where(g => planned[g.Name] >= round && !failed.Contains(g.Name) && !done.Contains((g.Name, round)))
            .OrderBy(_ => random.Next())
            .ToList();
        if (items.Count == 0)
            continue;
        if (!Calibrate(baseline, lab, work, calibrationFile, "between", round, other))
        {
            consecutive++;
            if (consecutive >= 3)
                throw new Refusal("три калибровки подряд вне допуска: замер остановлен, см. perf/results");
            continue;
        }
        consecutive = 0;
        foreach (var g in items)
        {
            // Недействительный прогон записывается и повторяется один раз; оба остаются в файле.
            for (var attempt = 0; attempt < 2 && started.Elapsed <= limit; attempt++)
            {
                var row = Attempt(g, round, lab, tool, sizes[ScenarioOf(g).Size], baseline, isBaseline);
                File.AppendAllText(runsFile, row.ToLine() + "\n");
                Console.WriteLine($"{g.Name} круг {round}: {(row.Valid ? $"{row.Seconds:0.00} с, ответ {(row.OutputOk ? "верный" : "НЕВЕРНЫЙ")}" : $"недействителен: {row.Reason}")}");
                if (row.Valid)
                    break;
            }
        }
        // Ранний провал: план уже не даст долю, даже если все оставшиеся прогоны уложатся в границу.
        foreach (var g in selected.Where(g => !failed.Contains(g.Name) && planned[g.Name] >= round))
        {
            var rows = File.ReadAllLines(runsFile).Skip(1).Select(Run.Parse).Where(r => r.Guarantee == g.Name && r.Round <= planned[g.Name] && r.Valid).ToList();
            var misses = rows.Count(r => !r.OutputOk || r.ExitCode != 0 || Verdict.Value(g, r) > g.Bound);
            if (!g.Target && Stats.FailedEarly(planned[g.Name], misses, g.Share))
            {
                failed.Add(g.Name);
                Console.WriteLine($"{g.Name}: план не даст долю {Stats.Percent(g.Share)} при {misses} промахах, дальше не мерим");
            }
        }
        attempts = File.ReadAllLines(runsFile).Count() - 1;
        invalid = File.ReadAllLines(runsFile).Skip(1).Select(Run.Parse).Count(r => !r.Valid);
        if (attempts >= 50 && invalid > attempts * baseline.MaxInvalidShare && isBaseline)
            throw new Refusal($"недействительных прогонов {invalid} из {attempts} — больше {baseline.MaxInvalidShare:P0}: замер не годен");
        Passport(runsFile, calibrationFile, passportCommand, sources, details);
    }

    Calibrate(baseline, lab, work, calibrationFile, "after", 0, other);
    Passport(runsFile, calibrationFile, passportCommand, sources, details);
    Console.WriteLine(started.Elapsed > limit
        ? $"остановлено по времени; повторите ту же команду, чтобы продолжить. Данные: {Path.GetRelativePath(Host.Root, dir)}"
        : $"готово. Данные: {Path.GetRelativePath(Host.Root, dir)}");
});

/// <summary>Сценарий и размер гарантии: в файле записано «сценарий@размер».</summary>
static (string Scenario, string Size) ScenarioOf(Guarantee g)
{
    var parts = g.Scenario.Split('@');
    if (parts.Length != 2 || !Scenarios.Ids.Contains(parts[0]) || !Generated.Sizes.Any(s => s.Name == parts[1]))
        throw new Refusal($"{g.Name}: сценарий «{g.Scenario}» — нужен сценарий@размер, сценарии: {string.Join(", ", Scenarios.Ids)}; размеры: {string.Join(", ", Generated.Sizes.Select(s => s.Name))}");
    return (parts[0], parts[1]);
}

/// <summary>Одна попытка: состояние, тихая машина, замер, проверка ответа. Недействительная — с причиной, без времени.</summary>
static Run Attempt(Guarantee g, int round, Lab lab, Tool tool, Size size, Baseline baseline, bool isBaseline)
{
    var scenario = ScenarioOf(g).Scenario;
    Run Invalid(string reason, bool stateOk, double wait = 0) => new(g.Name, tool.Name, round, false, reason, stateOk, 0, false, 0, 0, 0, 0, 0, wait);
    if (Noise.FreeBytes(lab.Root) < baseline.MinFreeGiB * (1L << 30))
        return Invalid("мало места на диске", false);
    Prepared prepared;
    try
    {
        prepared = Scenarios.Prepare(scenario, lab, size, tool, round);
    }
    catch (InvalidRun error)
    {
        return Invalid(error.Message, false);
    }
    // После прогрева демон ещё пишет свои данные: ждём тишины, ожидание записываем в строку.
    var wait = isBaseline ? Noise.WaitForQuiet(baseline.MaxOther, 30) : 0;
    if (wait < 0)
    {
        prepared.Cleanup();
        return Invalid("чужие процессы не утихли за 30 с", true);
    }
    var pre = Noise.Quiet(baseline.MaxSteal, baseline.MinSteal, null);
    if (pre is not null)
    {
        prepared.Cleanup();
        return Invalid(pre, true, wait);
    }
    var window = new Noise();
    window.Begin();
    var homeBefore = Folder.Megabytes(prepared.Home);
    using var memory = new Memory(prepared.Scope);
    var outcomes = new List<Outcome>();
    var wall = Stopwatch.StartNew();
    if (prepared.Concurrent)
    {
        var tasks = prepared.Commands.Select(c => Start(c, prepared)).ToList();
        foreach (var (process, output, error) in tasks)
        {
            outcomes.Add(Finish(process, output, error));
        }
    }
    else
    {
        foreach (var command in prepared.Commands)
        {
            var (process, output, error) = Start(command, prepared);
            outcomes.Add(Finish(process, output, error));
        }
    }
    wall.Stop();
    var peak = memory.PeakMb;
    var (stolen, capacity) = window.Since();
    var steal = capacity > 0 ? stolen / capacity : 0;
    var post = Noise.Quiet(baseline.MaxSteal, baseline.MinSteal, null, window);
    var answer = prepared.Check(outcomes.ToArray());
    var exit = outcomes.FirstOrDefault(o => o.Exit != 0)?.Exit ?? 0;
    var disk = Folder.Megabytes(prepared.Home) - homeBefore;
    prepared.Cleanup();
    if (post is not null)
        return new Run(g.Name, tool.Name, round, false, post, true, exit, answer is null, wall.Elapsed.TotalSeconds, peak, 0, disk, steal, wait);
    return new Run(g.Name, tool.Name, round, true, answer ?? "", true, exit, answer is null, wall.Elapsed.TotalSeconds, peak, 0, disk, steal, wait);
}

static (Process Process, Task<string> Output, Task<string> Error) Start(Command command, Prepared prepared)
{
    var start = Scenarios.Start(command.Program, command.Arguments, prepared.Home, prepared.Scope, command.Directory);
    var process = Process.Start(start)!;
    return (process, process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
}

static Outcome Finish(Process process, Task<string> output, Task<string> error)
{
    var watch = Stopwatch.StartNew();
    process.WaitForExit();
    var text = output.Result + error.Result;
    return new Outcome(process.ExitCode, text, watch.Elapsed.TotalSeconds);
}

/// <summary>Калибровка: записывает каждую работу, возвращает «в допуске» только если все работы внутри (или машина не базовая и сравнение).</summary>
static bool Calibrate(Baseline baseline, Lab lab, string work, string file, string point, int round, bool other)
{
    var workloads = Calibration.Measure(baseline, Path.Combine(work, "calibration"));
    var lines = workloads.Select(w => CalibrationLog.Line(point, round, w));
    File.AppendAllLines(file, lines);
    foreach (var workload in workloads)
        Console.WriteLine($"калибровка {point} {workload.Name}: {workload.Seconds:0.000} с, эталон {workload.Reference:0.000} — {(workload.Inside ? "в допуске" : "ВНЕ допуска")}");
    return other || workloads.All(w => w.Inside);
}

/// <summary>Паспорт пишется после каждого круга: прерванный замер остаётся с действительным паспортом.</summary>
static void Passport(string runsFile, string calibrationFile, string command, List<(string Name, string Value)> sources, List<(string, string)> details)
{
    var passport = Path.ChangeExtension(runsFile, ".run.json");
    Provenance.Write([runsFile, calibrationFile], command, sources, details, append: File.Exists(passport));
}
