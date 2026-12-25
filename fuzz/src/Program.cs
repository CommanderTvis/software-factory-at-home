using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Sfah.Fuzz;

const string Help = """
    sfah-fuzz: случайные правки в нескольких worktree, sfah check после каждой против полной проверки и стокового csc

      run                       искать расхождения (по умолчанию)
        --solution <файл>       решение или проект C#, по умолчанию fuzz/solution/Shop.slnx
        --root <папка>          что копировать в worktree, по умолчанию папка решения
        --sfah <файл>           проверяемый sfah, по умолчанию artifacts/dist/bin/sfah
        --sdk <версия,...>      закрепить SDK через global.json; несколько версий чередуются
        --seed <число>          первая последовательность, следующие получают seed + 1, + 2 и так далее
        --trees <число>         worktree одновременно, по умолчанию 3
        --steps <число>         шагов в каждом worktree за одну последовательность, по умолчанию 60
        --episodes <число>      сколько последовательностей, по умолчанию по одной на SDK
        --time <30s|20m|8h>     идти, пока не кончится время
        --max-cases <число>     остановиться после стольких находок
        --stock-rate <0..1>     доля шагов, которые сверяются со стоковым csc, по умолчанию 0.05
        --builds <0..1>         доля шагов с dotnet build в worktree, по умолчанию 0.02, в --short 0
        --shrink-time <время>   сколько сжимать одну находку, по умолчанию 5m
        --jobs <число>          проверок одновременно при сжатии, по умолчанию 3
        --memory <МБ>           бюджет каждого демона, по умолчанию 1024
        --out <папка>           куда писать случаи, по умолчанию artifacts/fuzz/cases
        --short                 режим для набора тестов: 6 шагов на каждый SDK, одна сверка со стоковым csc
        --quiet                 не печатать шаги
      replay <случай>           повторить записанный случай
      shrink <случай>           сжимать записанный случай дальше, результат рядом с окончанием -min
      selftest                  проверить сами правки, без sfah

    Код завершения: 0 — расхождений нет, 1 — есть, 2 — фаззер не смог работать.
    """;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var options = new Dictionary<string, string>(StringComparer.Ordinal);
var words = new List<string>();
for (var i = 0; i < args.Length; i++)
{
    if (!args[i].StartsWith("--", StringComparison.Ordinal))
        words.Add(args[i]);
    else if (args[i] is "--short" or "--quiet" or "--help")
        options[args[i]] = "";
    else if (args[i] is "--solution" or "--root" or "--sfah" or "--sdk" or "--seed" or "--trees" or "--steps" or "--episodes" or "--max-cases" or "--time" or "--stock-rate" or "--builds" or "--shrink-time" or "--jobs" or "--memory" or "--out" && i + 1 < args.Length)
        options[args[i]] = args[++i];
    else
        return Fail($"непонятный параметр {args[i]}");
}
if (options.ContainsKey("--help"))
{
    Console.WriteLine(Help);
    return 0;
}

var repository = Environment.GetEnvironmentVariable("SFAH_FUZZ_REPO") ?? Environment.CurrentDirectory;
string Option(string name, string fallback) => options.GetValueOrDefault(name, fallback);
int Number(string name, int fallback) => options.TryGetValue(name, out var value) ? int.Parse(value) : fallback;
var solution = Path.GetFullPath(Option("--solution", Path.Combine(repository, "fuzz/solution/Shop.slnx")));
var root = Path.GetFullPath(Option("--root", Path.GetDirectoryName(solution)!));
var program = Path.GetFullPath(Option("--sfah", Path.Combine(repository, "artifacts/dist/bin/sfah")));
var memory = Number("--memory", 1024);
var temporary = Directory.CreateTempSubdirectory("sfah-fuzz-").FullName;
// Временная папка macOS доступна и через символическую ссылку, а sfah печатает настоящий путь.
temporary = Directory.ResolveLinkTarget("/tmp", returnFinalTarget: true) is { } real && temporary.StartsWith("/tmp/", StringComparison.Ordinal) ? real.FullName + temporary[4..]
    : temporary.StartsWith("/var/", StringComparison.Ordinal) && Directory.Exists("/private/var") ? "/private" + temporary : temporary;

// Сама среда SIGTERM не обрабатывает, и без этого остались бы демоны и временная папка.
void Interrupted(PosixSignalContext context)
{
    context.Cancel = true;
    Tool.Interrupt();
    Sfah.Fuzz.Sfah.StopAll();
    // MSBuild, запущенный демоном, переживает sfah stop и создал бы папку заново. Её случайное имя есть в его параметрах.
    if (!OperatingSystem.IsWindows())
        Tool.Run("pkill", "/", ["-KILL", "-f", temporary], cleanup: true);
    Tool.Delete(temporary);
    Environment.Exit(2);
}
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Interrupted);
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Interrupted);
using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Interrupted);

try
{
    var command = words.FirstOrDefault() ?? "run";
    if (command == "selftest")
        return SelfTest();
    if (!File.Exists(program))
        return Fail($"нет {program}, сначала mise run build");
    if (command == "run" && !Directory.Exists(root))
        return Fail($"нет папки {root}");
    return command switch
    {
        "run" => Search(),
        "replay" when words.Count == 2 => Replay(Path.GetFullPath(words[1])),
        "shrink" when words.Count == 2 => Shrink(Path.GetFullPath(words[1]).TrimEnd('/')),
        _ => Fail($"непонятная команда {string.Join(' ', words)}"),
    };
}
finally
{
    Tool.Delete(temporary);
}

int Fail(string problem)
{
    Console.Error.WriteLine($"sfah-fuzz: {problem}. Справка: --help");
    return 2;
}

static TimeSpan Time(string text) => text[^1] switch
{
    's' => TimeSpan.FromSeconds(double.Parse(text[..^1])),
    'm' => TimeSpan.FromMinutes(double.Parse(text[..^1])),
    'h' => TimeSpan.FromHours(double.Parse(text[..^1])),
    _ => TimeSpan.FromSeconds(double.Parse(text)),
};

int Search()
{
    var brief = options.ContainsKey("--short");
    var sdks = options.TryGetValue("--sdk", out var list) ? list.Split(',') : new string?[] { null };
    var seed = Number("--seed", 1);
    var trees = Number("--trees", 3);
    var steps = Number("--steps", brief ? 6 : 60);
    var rate = double.Parse(Option("--stock-rate", brief ? "0.03" : "0.05"));
    var limit = options.TryGetValue("--time", out var time) ? Time(time) : (TimeSpan?)null;
    var episodes = Number("--episodes", limit is null ? sdks.Length : int.MaxValue);
    var enough = Number("--max-cases", int.MaxValue);
    var output = Path.GetFullPath(Option("--out", Path.Combine(repository, "artifacts/fuzz/cases")));
    var (original, binary) = State.Read(root);
    Action<string> log = options.ContainsKey("--quiet") ? _ => { } : Console.WriteLine;

    var totals = new Totals();
    var found = new List<(Difference Difference, string Folder)>();
    var watch = Stopwatch.StartNew();
    bool Expired() => limit is { } end && watch.Elapsed > end;
    var finished = 0;
    // Эталоны общие для всех последовательностей одного SDK: их ответ зависит только от содержимого.
    var oracles = new Dictionary<string, (FullCheck Full, StockBuild Stock)>();
    try
    {
        for (; finished < episodes && found.Count < enough && !Expired(); finished++, seed++)
        {
            var settings = new Settings(program, sdks[finished % sdks.Length], Path.GetRelativePath(root, solution).Replace('\\', '/'), memory);
            var start = settings.Pin(original);
            var name = settings.Sdk ?? "";
            if (!oracles.TryGetValue(name, out var oracle))
            {
                var folder = Path.Combine(temporary, "oracle" + oracles.Count);
                oracles[name] = oracle = (new FullCheck(settings, Path.Combine(folder, "full"), Math.Clamp(trees, 3, 4)), new StockBuild(settings, Path.Combine(folder, "stock")));
            }
            Console.WriteLine($"seed {seed}, SDK {settings.Sdk ?? "по умолчанию"}, worktree {trees}, шагов до {steps}");
            var finding = new Episode(settings, start, binary, temporary, seed, trees, rate, double.Parse(Option("--builds", brief ? "0" : "0.02")), totals, log).Run(steps, Expired, oracle.Full, oracle.Stock);
            totals.FullChecks = oracles.Values.Sum(o => o.Full.Runs);
            if (finding is not null)
                Report(finding, oracle.Full, oracle.Stock);
        }
    }
    finally
    {
        foreach (var (full, stock) in oracles.Values)
        {
            full.Dispose();
            stock.Dispose();
        }
    }

    Console.WriteLine($"\nпоследовательностей {finished}, шагов {totals.Steps}, из них зелёных {totals.Green}, полных проверок {totals.FullChecks}, сборок стоковым csc {totals.StockChecks}, {watch.Elapsed.TotalSeconds:0} с");
    Console.WriteLine($"правок в проектах, от которых зависят другие: {totals.RootEdits}; изменились диагностики прямых зависимых {totals.DirectChanged}, транзитивных {totals.TransitiveChanged}");
    if (!brief)
    {
        Console.WriteLine($"{"вид шага",-36}{"всего",7}{"зелёных",9}{"изменили ответ",16}");
        foreach (var (kind, (all, green, changed)) in totals.Kinds)
            Console.WriteLine($"{kind,-36}{all,7}{green,9}{changed,16}");
    }
    Console.WriteLine(found.Count == 0 ? "расхождений нет" : $"расхождений {found.Count}:");
    foreach (var (difference, folder) in found)
        Console.WriteLine($"  {difference.Signature}: {folder}");
    return found.Count == 0 ? 0 : 1;

    void Report(Finding finding, FullCheck full, StockBuild stock)
    {
        var difference = finding.Difference;
        Console.WriteLine($"расхождение: {difference.Signature}");
        foreach (var line in difference.Missing.Take(5))
            Console.WriteLine($"  нет:    {line}");
        foreach (var line in difference.Extra.Take(5))
            Console.WriteLine($"  лишнее: {line}");
        var scenario = new Scenario(finding.Start, [.. finding.Rounds]);
        var folder = Path.Combine(output, $"{finding.Settings.Sdk ?? "sdk"}-seed{finding.Seed}");
        var remark = "Последовательность не сжата.";
        // Одинаковые находки сжимаются один раз: в длинном режиме время нужнее новым.
        if (found.Any(f => f.Difference.IsSame(difference)))
        {
            remark += " Похожий случай уже сжат в этом же запуске.";
        }
        else
        {
            Console.WriteLine($"сжатие, начальных шагов {scenario.Steps.Count()}");
            var shrinker = new Shrinker(finding.Settings, binary, difference, Path.Combine(temporary, "shrink"), full, stock, Time(Option("--shrink-time", "5m")), Number("--jobs", 3), log);
            var before = scenario.Steps.Count();
            (scenario, var reproduced) = shrinker.Shrink(scenario);
            difference = shrinker.Result ?? difference;
            remark = !reproduced ? "Повторить не удалось за 3 попытки: похоже на гонку. Последовательность не сжата."
                : $"Шагов было {before}, стало {scenario.Steps.Count()}, запусков {shrinker.Trials}.{(shrinker.TimedOut ? " Время на сжатие кончилось, случай может быть не минимальным." : "")}";
        }
        if (!finding.Stable)
            remark += " Полная проверка сама отвечает по-разному.";
        Case.Write(folder, finding, scenario, difference, remark);
        Console.WriteLine($"{remark} Случай: {folder}");
        found.Add((difference, folder));
    }
}

int Shrink(string folder)
{
    var (scenario, binary, sdk, target, difference) = Case.Read(folder);
    var settings = new Settings(program, sdk, target, memory);
    using var full = new FullCheck(settings, Path.Combine(temporary, "full"), 3);
    using var stock = new StockBuild(settings, Path.Combine(temporary, "stock"));
    var shrinker = new Shrinker(settings, binary, difference, Path.Combine(temporary, "shrink"), full, stock, Time(Option("--shrink-time", "5m")), Number("--jobs", 3), Console.WriteLine);
    var before = scenario.Steps.Count();
    (scenario, var reproduced) = shrinker.Shrink(scenario);
    if (!reproduced)
    {
        Console.WriteLine("расхождение не повторилось");
        return 0;
    }
    var finding = new Finding(0, settings, scenario.Start, binary, [.. scenario.Rounds], difference, Stable: true);
    Case.Write(folder + "-min", finding, scenario, shrinker.Result ?? difference, $"Сжато из {Path.GetFileName(folder)}: шагов было {before}, стало {scenario.Steps.Count()}.{(shrinker.TimedOut ? " Время на сжатие кончилось, случай может быть не минимальным." : "")}");
    Console.WriteLine($"случай: {folder}-min");
    return 1;
}

int Replay(string folder)
{
    var (scenario, binary, sdk, target, wanted) = Case.Read(folder);
    var settings = new Settings(program, sdk, target, memory);
    using var full = new FullCheck(settings, Path.Combine(temporary, "full"), 1);
    var expected = full.Check(scenario.Final, binary);
    Difference? difference;
    if (wanted.Against == Difference.Stock)
    {
        using var stock = new StockBuild(settings, Path.Combine(temporary, "stock"));
        difference = StockBuild.Compare(expected, stock.Check(scenario.Final, binary), scenario.Final);
    }
    else
    {
        using var arena = new Arena(settings, Path.Combine(temporary, "arena"), scenario.Start, binary, scenario.Steps.Select(s => s.Tree));
        Outcome ours = null!;
        foreach (var round in scenario.Rounds)
            ours = arena.Run(round)[^1];
        difference = Difference.Between(ours, expected, Difference.FullCheck);
    }
    Console.WriteLine(difference is null ? "расхождения нет" : $"расхождение: {difference.Signature}");
    foreach (var line in difference?.Missing ?? [])
        Console.WriteLine($"  нет:    {line}");
    foreach (var line in difference?.Extra ?? [])
        Console.WriteLine($"  лишнее: {line}");
    return difference is null ? 0 : 1;
}

// Каждый вид правки применяется, меняет код и при том же seed даёт то же самое. Синтаксис ломает только малая часть.
int SelfTest()
{
    var (start, _) = State.Read(root);
    var failures = 0;
    foreach (var edit in Edits.All)
    {
        var (applied, broken) = (0, 0);
        for (var seed = 0; seed < 150; seed++)
        {
            State? Make()
            {
                var context = new EditContext(new Random(seed), start, [start.With(start.Sources.First(), "class Other { }\n")], []);
                return edit.Apply(context) && context.Note.Length > 0 ? context.State : null;
            }
            var (first, second) = (Make(), Make());
            if (first?.Hash != second?.Hash)
            {
                Console.WriteLine($"{edit.Name}: seed {seed} даёт разные правки");
                failures++;
            }
            if (first is null || first.Hash == start.Hash)
                continue;
            applied++;
            if (first.Sources.Any(path => EditContext.Parse(first.Files[path]).GetDiagnostics().Any(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)))
                broken++;
        }
        var allowed = edit.Name == "синтаксис сломан" ? 150 : 30;
        var ok = applied >= 40 && broken <= allowed;
        failures += ok ? 0 : 1;
        Console.WriteLine($"{(ok ? "ok" : "ПЛОХО"),-6}{edit.Name,-36} применилась {applied,3} из 150, сломала синтаксис {broken}");
    }

    State End(int seed)
    {
        var player = new Player(0, new Random(seed), start, builds: 0.02);
        var branches = new SortedDictionary<string, State>(StringComparer.Ordinal) { ["main"] = start };
        for (var i = 0; i < 60; i++)
        {
            player.Learn(new Outcome(i % 3 == 0 ? 0 : 1, []));
            player.Next([start], branches);
        }
        return player.State;
    }
    if (End(5).Hash != End(5).Hash || End(5).Hash == End(6).Hash)
    {
        Console.WriteLine("ПЛОХО последовательность не определяется seed");
        failures++;
    }
    Console.WriteLine(failures == 0 ? "правки в порядке" : $"проблем {failures}");
    return failures == 0 ? 0 : 1;
}
