#!/usr/bin/env dotnet
// Самопроверка замера: проверяет статистику моделированием и саму цепочку замера на подделке sfah с заданными отклонениями.
//
//   mise run perf:selftest                 всё: статистика, затем подделка с отклонениями (около десяти минут)
//   mise run perf:selftest -- --stats      только статистика, секунды
//
// Что должно быть найдено: задержка 50 мс в демоне, +10 % работы, утечка 20 МБ на запрос, каждый десятый промах кэша,
// быстрый и неверный ответ. Контроль — одна и та же подделка против себя: регрессии быть не должно.
// Результаты с паспортом: perf/selftest/results/selftest.tsv. Отчёт docs/guarantees.md их показывает.
#:package Tomlyn@0.19.0
#:include ../scripts/lib/Host.cs
#:include lib/Stats.cs
#:include lib/Machine.cs
#:include lib/Guarantees.cs
#:include lib/Calibration.cs
#:include lib/Records.cs
#:include lib/Generated.cs
#:include lib/Scenarios.cs
#:include lib/Compare.cs
#:include lib/Runner.cs

using System.Globalization;
using System.Security.Cryptography;

return Host.Script(() =>
{
    var failures = new List<string>();
    var report = new List<string>();
    var random = new Random(20260101);

    StatisticsChecks(random, report, failures);
    // Числа статистики — данные с паспортом, а не только вывод: отчёт docs/guarantees.md берёт их отсюда.
    var statFile = Host.At("perf/selftest/results/stats.txt");
    Directory.CreateDirectory(Path.GetDirectoryName(statFile)!);
    File.WriteAllLines(statFile, report);
    Provenance.Write([statFile], "mise run perf:selftest", [], [("seed", "20260101"), ("simulations", "20000 per line")]);
    if (!args.Contains("--stats"))
        PlantedChecks(report, failures);

    Console.WriteLine(string.Join("\n", report));
    if (failures.Count > 0)
        throw new Refusal("самопроверка не прошла:\n" + string.Join("\n", failures));
    Console.WriteLine("самопроверка прошла");
});

/// <summary>Моделирование: доверие границ, ложные тревоги регрессии и тренда, мощность и ранний провал.</summary>
static void StatisticsChecks(Random random, List<string> report, List<string> failures)
{
    report.Add("статистика (моделирование, 20 000 повторов на строку):");
    foreach (var n in new[] { 59, 20, 10 })
        report.Add($"  план {n} прогонов: доля 95 % без промахов даёт нижнюю границу {Stats.Percent(Stats.LowerShare(n, 0))}; {Stats.MaxMisses(n, 0.95)} промахов допускается при доле 95 %");
    report.Add($"  прогонов нужно для доли 95 % без промахов: {Stats.RunsNeeded(0.95)}; для 90 %: {Stats.RunsNeeded(0.90)}; для 74 %: {Stats.RunsNeeded(0.74)}");

    // Доверие: при истинной доле ниже 95 % план из 59 прогонов не должен пройти чаще чем в 5 % случаев.
    foreach (var truth in new[] { 0.90, 0.94, 0.95, 0.97 })
    {
        var passes = 0;
        for (var i = 0; i < 20000; i++)
        {
            var misses = 0;
            for (var k = 0; k < 59; k++)
                misses += random.NextDouble() < truth ? 0 : 1;
            if (Stats.LowerShare(59, misses) >= 0.95)
                passes++;
        }
        var rate = passes / 20000.0;
        report.Add($"  истинная доля {Stats.Percent(truth)}: план 59 прогонов проходит в {Stats.Percent(rate)} случаев");
        if (truth < 0.95 && rate > 0.055)
            failures.Add($"ложный проход при доле {truth}: {rate:P1}, должно быть не больше 5 %");
    }

    // Ложная тревога регрессии: одинаковые версии, 59 пар, разброс от 3 до 10 %.
    foreach (var sd in new[] { 0.03, 0.05, 0.10 })
    {
        var alarms = 0;
        for (var i = 0; i < 2000; i++)
        {
            var logs = Enumerable.Range(0, 59).Select(_ => Normal(random) * sd).ToList();
            if (Compare.Regress(logs).Regressed)
                alarms++;
        }
        var rate = alarms / 2000.0;
        report.Add($"  одинаковые версии, разброс {Stats.Percent(sd)}, 59 пар: ложная регрессия в {Stats.Percent(rate)} случаев");
        if (rate > 0.06)
            failures.Add($"ложная регрессия при разбросе {sd}: {rate:P1}");
    }

    // Мощность: замедление на заметный размер (80 %) должно быть найдено примерно в восьми случаях из десяти.
    const double spread = 0.03;
    foreach (var slow in new[] { 0.02, 0.05, 0.10 })
    {
        var found = 0;
        var detectable = 0.0;
        for (var i = 0; i < 2000; i++)
        {
            var logs = Enumerable.Range(0, 59).Select(_ => Math.Log(1 + slow) + Normal(random) * spread).ToList();
            var result = Compare.Regress(logs);
            detectable = result.Detectable;
            if (result.Regressed)
                found++;
        }
        report.Add($"  замедление {Stats.Percent(slow)}, разброс {Stats.Percent(spread)}, 59 пар: найдено в {Stats.Percent(found / 2000.0)} случаев; заметно от {Stats.Percent(detectable)}");
    }

    // Утечка: рост пика памяти на 2 МБ за круг при шуме 1 МБ. Без роста — ложной тревоги быть не должно.
    var falseLeak = 0;
    var leaks = 0;
    for (var i = 0; i < 2000; i++)
    {
        var flat = Enumerable.Range(1, 30).Select(r => ((double)r, 100 + Normal(random))).ToList();
        if (Compare.Trend(flat).LowerSlope > 0)
            falseLeak++;
        var grow = Enumerable.Range(1, 30).Select(r => ((double)r, 100 + 2 * r + Normal(random))).ToList();
        if (Compare.Trend(grow).LowerSlope > 0)
            leaks++;
    }
    report.Add($"  память без роста: ложная утечка в {Stats.Percent(falseLeak / 2000.0)}; рост 2 МБ за круг при шуме 1 МБ, 30 кругов: найден в {Stats.Percent(leaks / 2000.0)}");
    if (falseLeak / 2000.0 > 0.06)
        failures.Add($"ложная утечка {falseLeak / 2000.0:P1}");

    // Ранний провал: один промах в плане из 59 прогонов уже не даёт долю 95 %, а без промахов ещё можно.
    report.Add($"  ранний провал: без промахов {Stats.FailedEarly(59, 0, 0.95)}, с одним промахом {Stats.FailedEarly(59, 1, 0.95)}");
    if (Stats.FailedEarly(59, 0, 0.95) || !Stats.FailedEarly(59, 1, 0.95))
        failures.Add("ранний провал работает не так, как записано");
}

/// <summary>Стандартное нормальное число по Бокс–Мюллеру: Random.NextGaussian в .NET нет.</summary>
static double Normal(Random random)
{
    var u1 = 1.0 - random.NextDouble();
    var u2 = random.NextDouble();
    return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
}

/// <summary>Подделка с отклонением против чистой подделки, через настоящую цепочку замера: круги по 30, порядок в круге чередуется.</summary>
static void PlantedChecks(List<string> report, List<string> failures)
{
    var baseline = Baseline.Load(Host.At("perf/baseline.toml"));
    var fake = Host.At("artifacts/perf-fake/fake-sfah");
    if (!File.Exists(fake))
        Host.Run("dotnet", ["build", Host.At("perf/selftest/fake/fake.csproj"), "-o", Host.At("artifacts/perf-fake"), "-nodeReuse:false", "-p:UseSharedCompilation=false"]);
    var root = Path.Combine(Environment.GetEnvironmentVariable("HOME") ?? "/root", ".cache", "sfah-perf", "selftest");
    const int rounds = 60;
    var time = new Guarantee("selftest.body", "sfah check", "check-body@small", "warm daemon, one body edited", "time", 1, "s", 0.95, rounds, "guaranteed", "", "selftest.body");
    var correct = new Guarantee("selftest.error", "sfah check", "check-error@small", "warm daemon, one type error", "time", 1, "s", 0.95, rounds, "guaranteed", "", "selftest.error");
    var lines = new List<string> { "case\texpect\tresult\tdetail" };
    report.Add($"самопроверка на подделке ({rounds} кругов, версии в каждом круге чередуются; гарантии тестовые, со статусом guaranteed):");

    Tool Plant(string plant) => new("fake-" + plant, fake, new Dictionary<string, string> { ["FAKE_PLANT"] = plant });
    string Home(string plant) => Path.Combine(root, plant);

    var clean = Plant("clean");
    // Контроль: одна и та же подделка против себя — отдельный дом демона, иначе два плеча делили бы один демон.
    var (controlA, controlB) = Pair(clean, Home("clean-a"), Plant("clean"), Home("clean-b"), time, rounds, baseline);
    var control = Compare.Regress(Compare.PairedLogs(controlA, controlB, r => r.Seconds));
    report.Add($"  контроль: одна версия против себя — {Describe(control)}");
    lines.Add($"control\tno regression\t{(control.Regressed ? "regression" : "none")}\t{Describe(control)}");
    // Ещё девять пар одной версии против себя: ложные регрессии должны встречаться редко, около одной из двадцати пар.
    var falseAlarms = 0;
    for (var k = 1; k <= 9; k++)
    {
        var (ca, cb) = Pair(clean, Home($"control-{k}-a"), Plant("clean"), Home($"control-{k}-b"), time, rounds, baseline);
        var repeat = Compare.Regress(Compare.PairedLogs(ca, cb, r => r.Seconds));
        if (repeat.Regressed)
            falseAlarms++;
        lines.Add($"control-{k}\tno regression\t{(repeat.Regressed ? "regression" : "none")}\t{Describe(repeat)}");
    }
    report.Add($"  контроль, ещё девять пар одной версии против себя: ложных регрессий {falseAlarms} из 9");
    if (falseAlarms > 3)
        failures.Add($"контроль: {falseAlarms} ложных регрессий из 9 пар одной версии");
    if (control.Regressed)
        failures.Add("контроль: одна версия против себя показала регрессию");

    foreach (var (plant, detail) in new[] { ("delay50", "50 ms per request in the daemon"), ("work10", "10 % more work in the daemon") })
    {
        var (a, b) = Pair(clean, Home("clean-c"), Plant(plant), Home(plant), time, rounds, baseline);
        var result = Compare.Regress(Compare.PairedLogs(a, b, r => r.Seconds));
        report.Add($"  {plant} ({detail}): {Describe(result)}");
        lines.Add($"{plant}\tregression\t{(result.Regressed ? "regression" : "none")}\t{Describe(result)}");
        if (!result.Regressed && result.Detectable <= 0.10)
            failures.Add($"{plant} не найдено, хотя заметно от {result.Detectable:P1}");
    }

    var (_, leakRows) = Pair(clean, Home("clean-d"), Plant("leak"), Home("leak"), time, rounds, baseline);
    var trend = Compare.Trend(leakRows.Where(r => r.Valid).Select(r => ((double)r.Round, r.PeakMb)).ToList());
    var leaking = trend.LowerSlope > 0;
    report.Add($"  leak (20 MB per request kept): рост пика {trend.Slope:0.0} МБ за круг, нижняя граница {trend.LowerSlope:0.0}: {(leaking ? "утечка найдена" : "не найдена")}");
    lines.Add($"leak\tleak\t{(leaking ? "leak" : "none")}\tslope {trend.Slope:0.0} MB per round, lower {trend.LowerSlope:0.0}");
    if (!leaking)
        failures.Add("утечка 20 МБ на запрос не найдена");

    var (missClean, missRows) = Pair(clean, Home("clean-e"), Plant("miss10"), Home("miss10"), time, rounds, baseline);
    var bound = missClean.Where(r => r.Valid).Select(r => r.Seconds).Max() * 1.5;
    var missVerdict = Verdict.Of(time with { Bound = bound }, "selftest", missRows, baseline: true);
    report.Add($"  miss10 (every tenth request misses the cache, +1 s): граница {bound:0.00} с, {missVerdict.Why}");
    lines.Add($"miss10\tguarantee fails\t{(missVerdict.Passes ? "passes" : "fails")}\t{missVerdict.Why}");
    if (missVerdict.Passes)
        failures.Add("каждый десятый промах кэша прошёл гарантию");

    var (_, wrongRows) = Pair(clean, Home("clean-f"), Plant("wrong"), Home("wrong"), correct, rounds, baseline);
    var wrongVerdict = Verdict.Of(correct with { Bound = 1000 }, "selftest", wrongRows, baseline: true);
    report.Add($"  wrong (fast and wrong answer for a type error): {wrongVerdict.Why}, неверных ответов {wrongVerdict.Misses}");
    lines.Add($"wrong\tguarantee fails\t{(wrongVerdict.Passes ? "passes" : "fails")}\t{wrongVerdict.Why}");
    if (wrongVerdict.Passes || wrongVerdict.Misses == 0)
        failures.Add("быстрый и неверный ответ прошёл гарантию");

    var data = Host.At("perf/selftest/results");
    Directory.CreateDirectory(data);
    var file = Path.Combine(data, "selftest.tsv");
    File.WriteAllLines(file, lines);
    var fakeHash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Host.At("perf/selftest/fake/Program.cs"))));
    Provenance.Write([file], "mise run perf:selftest", [("fake-sfah", $"perf/selftest/fake/Program.cs sha256 {fakeHash}")], [("rounds", rounds.ToString(CultureInfo.InvariantCulture))]);
}

/// <summary>Два плеча по кругам: в каждом круге порядок чередуется, прогоны одного круга идут рядом. Каждое плечо — свой дом демона.</summary>
static (List<Run> A, List<Run> B) Pair(Tool toolA, string homeA, Tool toolB, string homeB, Guarantee g, int rounds, Baseline baseline)
{
    var labA = new Lab { Root = homeA };
    var labB = new Lab { Root = homeB };
    Directory.CreateDirectory(labA.Root);
    Directory.CreateDirectory(labB.Root);
    var rowsA = new List<Run>();
    var rowsB = new List<Run>();
    for (var round = 1; round <= rounds; round++)
    {
        if (round % 2 == 1)
        {
            rowsA.Add(Runner.Attempt(g, round, labA, toolA, new Size("small", 10), baseline, isBaseline: false));
            rowsB.Add(Runner.Attempt(g, round, labB, toolB, new Size("small", 10), baseline, isBaseline: false));
        }
        else
        {
            rowsB.Add(Runner.Attempt(g, round, labB, toolB, new Size("small", 10), baseline, isBaseline: false));
            rowsA.Add(Runner.Attempt(g, round, labA, toolA, new Size("small", 10), baseline, isBaseline: false));
        }
    }
    // Свои демоны остановить: иначе они остаются в памяти и шумят следующим замерам.
    var size = new Size("small", 10);
    Scenarios.Stop(toolA, Scenarios.WarmHome(labA, size), "perf-selftest-stop");
    Scenarios.Stop(toolB, Scenarios.WarmHome(labB, size), "perf-selftest-stop");
    return (rowsA, rowsB);
}

static string Describe(Compare.Regression regression) =>
    string.Format(CultureInfo.InvariantCulture, "slowdown {0:P2}, lower {1:P2}, detectable {2:P2}", regression.Slowdown, regression.LowerSlowdown, regression.Detectable);
