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
#:include lib/Runner.cs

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

    // Названная гарантия тянет за собой прогоны своего измерения: память или байты без времени не измеряются.
    var named = guarantees.Where(g => !g.Missing && (only is null || only.Contains(g.Name) || only.Contains(g.Scenario))).ToList();
    var measures = named.Select(g => g.Measure).ToHashSet();
    var selected = guarantees.Where(g => !g.Missing && (only is null || named.Contains(g) || measures.Contains(g.Name))).ToList();
    if (only is { } wanted && wanted.FirstOrDefault(w => !guarantees.Any(g => g.Name == w || g.Scenario == w)) is { } unknown)
        throw new Refusal($"нет гарантии {unknown}");
    if (selected.Count == 0)
        throw new Refusal("нет гарантий для замера");
    foreach (var g in selected)
        _ = Runner.ScenarioOf(g);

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

    // До первого круга: до пяти заходов с паузой в полминуты. Каждый заход записан, ни один не выброшен;
    // если все пять вне допуска, замер не начинается. Ждём тихого окна у хоста, а не выбираем удобный результат.
    var before = false;
    for (var attempt = 1; attempt <= 5 && !before; attempt++)
    {
        before = Calibrate(baseline, lab, work, calibrationFile, "before", attempt, other);
        if (!before && attempt < 5)
            Thread.Sleep(TimeSpan.FromSeconds(30));
    }
    if (!before)
        throw new Refusal("калибровка до замера вне допуска пять раз подряд: машина не тихая или не базовая, см. perf/results");

    var cap = Option("--rounds") is { } capText ? int.Parse(capText, CultureInfo.InvariantCulture) : int.MaxValue;
    // Гарантии с одним измерением (время, память, байты одного запуска) читают одни и те же прогоны.
    // Прогон одного измерения — у гарантии, чьё имя совпадает с именем измерения; её сценарий и выполняется.
    var measured = selected.GroupBy(g => g.Measure).ToDictionary(group => group.Key, group => group.ToList());
    var representative = new Dictionary<string, Guarantee>();
    foreach (var (name, group) in measured)
        representative[name] = group.FirstOrDefault(g => g.Name == name)
            ?? throw new Refusal($"{group[0].Name}: измерение «{name}» — нужна гарантия с таким же именем, она задаёт сценарий");
    var planned = measured.ToDictionary(pair => pair.Key, pair => pair.Value.Max(g => Math.Min(quick ? 3 : int.MaxValue, Math.Min(cap, g.Runs))));
    var failed = new HashSet<string>();
    var rounds = planned.Values.Max();
    // Прогоны измерений всех гарантий, которые ещё не вошли в круг, порядок — случайный по числу seed.
    var passportCommand = $"mise run perf -- {string.Join(' ', args)}".TrimEnd();
    var details = new List<(string, string)> { ("machine", id), ("seed", seed.ToString(CultureInfo.InvariantCulture)), ("time limit", $"{limit.TotalHours:0.##} h"), ("baseline", isBaseline ? "yes" : "no"), ("quick", quick ? "yes" : "no"), ("guarantees", string.Join(", ", selected.Select(g => g.Name))) };
    var sources = sizes.Values.Select(size => (size.Name, $"{Generated.Version}, {size.Projects} projects, commit {commits[size.Name]}")).ToList();

    for (var round = 1; round <= rounds; round++)
    {
        if (started.Elapsed > limit)
            break;
        var items = measured.Keys
            .Where(m => planned[m] >= round && !failed.Contains(m) && !done.Contains((m, round)))
            .OrderBy(_ => random.Next())
            .ToList();
        if (items.Count == 0)
            continue;
        // Между кругами: до пяти заходов с паузой. Круг не пропускается: без него в данных была бы дыра.
        // Если все пять вне допуска, замер останавливается; повтор той же командой продолжит с этого круга.
        var ready = false;
        for (var attempt = 1; attempt <= 5 && !ready; attempt++)
        {
            ready = Calibrate(baseline, lab, work, calibrationFile, "between", round, other);
            if (!ready && attempt < 5)
                Thread.Sleep(TimeSpan.FromSeconds(30));
        }
        if (!ready)
            throw new Refusal($"калибровка перед кругом {round} вне допуска пять раз подряд: замер остановлен, повторите ту же команду");
        foreach (var measure in items)
        {
            var g = representative[measure];
            // Недействительный прогон записывается и повторяется один раз; оба остаются в файле.
            for (var attempt = 0; attempt < 2 && started.Elapsed <= limit; attempt++)
            {
                var row = Runner.Attempt(g, round, lab, tool, sizes[Runner.ScenarioOf(g).Size], baseline, isBaseline);
                File.AppendAllText(runsFile, row.ToLine() + "\n");
                Console.WriteLine($"{measure} круг {round}: {(row.Valid ? $"{row.Seconds:0.00} с, ответ {(row.OutputOk ? "верный" : "НЕВЕРНЫЙ")}" : $"недействителен: {row.Reason}")}");
                if (row.Valid)
                    break;
            }
        }
        // Ранний провал: план уже не даст долю, даже если все оставшиеся прогоны уложатся в границу. По гарантии-представителю.
        foreach (var measure in measured.Keys.Where(m => !failed.Contains(m) && planned[m] >= round))
        {
            var g = representative[measure];
            var rows = File.ReadAllLines(runsFile).Skip(1).Select(Run.Parse).Where(r => r.Guarantee == measure && r.Round <= planned[measure] && r.Valid).ToList();
            var misses = rows.Count(r => !r.OutputOk || r.ExitCode != 0 || Verdict.Value(g, r) > g.Bound);
            if (!g.Target && Stats.FailedEarly(planned[measure], misses, g.Share))
            {
                failed.Add(measure);
                Console.WriteLine($"{measure}: план не даст долю {Stats.Percent(g.Share)} при {misses} промахах, дальше не мерим");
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
