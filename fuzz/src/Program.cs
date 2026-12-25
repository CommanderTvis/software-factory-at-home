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
        --sdk <версия,...>      закрепить SDK через global.json; несколько версий чередуются, по умолчанию все из roslyn/versions.txt
        --seed <число>          первая последовательность, следующие получают seed + 1, + 2 и так далее
        --trees <число>         worktree одновременно, по умолчанию 3
        --steps <число>         шагов в каждом worktree за одну последовательность, по умолчанию 60
        --episodes <число>      сколько последовательностей, по умолчанию по одной на SDK
        --time <30s|20m|8h>     идти, пока не кончится время
        --max-cases <число>     остановиться после стольких находок
        --stock-rate <0..1>     доля шагов, которые сверяются со стоковым csc, по умолчанию 0.05
        --builds <0..1>         доля шагов с dotnet build в worktree, по умолчанию 0.02, 0 — ни одного
        --restarts <0..1>       доля раундов, перед которыми демон останавливается, по умолчанию 0.1
        --self-check            воркер сам сверяет каждую проверку правки с полной: без MSBuild на каждый шаг, шагов во много раз больше
        --full-rate <0..1>      с --self-check: доля раундов, которые сверяются ещё и с sfah check --no-cache, по умолчанию 0.05
        --min-incremental <0..1>  меньшая доля проверок правки делает прогон недействительным, по умолчанию 0.1
        --shrink-time <время>   сколько сжимать одну находку, по умолчанию 5m
        --jobs <число>          проверок одновременно при сжатии, по умолчанию 3
        --memory <МБ>           бюджет каждого демона, по умолчанию 1024
        --out <папка>           куда писать случаи, по умолчанию artifacts/fuzz/cases
        --short                 режим для набора тестов: 6 шагов на каждый SDK, все SDK одновременно, одна сборка и одна сверка со стоковым csc
        --quiet                 не печатать шаги
      public                    то же на небольшом публичном решении с пакетами NuGet, параметры те же
        --as-is                 не убирать из него netstandard2.0, где сборку в obj кладёт цель MSBuild: каждая правка идёт дольше
      prove <ошибка...>         вносить в копию воркера известные ошибки и проверять, что фаззер их находит, по умолчанию все из fuzz/bugs
        --sfah <файл>           исправный sfah, по умолчанию artifacts/dist/bin/sfah
        --source <папка>        откуда брать исходники воркера, по умолчанию этот репозиторий
        --time <время>          сколько искать одну ошибку с одним seed, по умолчанию 5m
        --tries <число>         сколько seed пробовать, по умолчанию 3
        --jobs <число>          сколько ошибок проверять одновременно, по умолчанию 2
        --shrink-time <время>   сколько сжимать находку, по умолчанию 3m
      builds                    сборки после sfah link в соседних worktree против стокового csc, побайтно
        --trees, --steps, --episodes, --time, --seed, --sdk, --max-cases, --out как выше, worktree по умолчанию 4
      replay <папка...>         повторить записанные случаи: сам случай или папка, где они лежат
      shrink <случай>           сжимать записанный случай дальше, результат рядом с окончанием -min
      repro <папка...>          записать repro.cs случаев заново по их case.json
      selftest                  проверить сами правки, без sfah

    Код завершения: 0 — расхождений нет, 1 — есть, 2 — фаззер не смог работать или почти ничего не проверил путём правки.
    """;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var options = new Dictionary<string, string>(StringComparer.Ordinal);
var words = new List<string>();
for (var i = 0; i < args.Length; i++)
{
    if (!args[i].StartsWith("--", StringComparison.Ordinal))
        words.Add(args[i]);
    else if (args[i] is "--short" or "--quiet" or "--self-check" or "--as-is" or "--help")
        options[args[i]] = "";
    else if (args[i] is "--solution" or "--root" or "--sfah" or "--sdk" or "--seed" or "--trees" or "--steps" or "--episodes" or "--max-cases" or "--time" or "--stock-rate" or "--builds" or "--restarts" or "--shrink-time" or "--jobs" or "--full-rate" or "--min-incremental" or "--memory" or "--out" or "--source" or "--tries" && i + 1 < args.Length)
        options[args[i]] = args[++i];
    else
        return Fail($"непонятный параметр {args[i]}");
}
if (options.ContainsKey("--help"))
{
    Console.WriteLine(Help);
    return 0;
}

// Программа лежит в artifacts/fuzz/bin, поэтому репозиторий находится из любой папки.
var repository = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(repository, "roslyn/versions.txt")))
{
    if (Path.GetDirectoryName(repository) is not { } parent)
        return Fail("фаззер лежит вне репозитория sfah");
    repository = parent;
}
string Option(string name, string fallback) => options.GetValueOrDefault(name, fallback);
int Number(string name, int fallback) => options.TryGetValue(name, out var value) ? int.Parse(value) : fallback;
var program = Path.GetFullPath(Option("--sfah", Path.Combine(repository, OperatingSystem.IsWindows() ? "artifacts/dist/bin/sfah.exe" : "artifacts/dist/bin/sfah")));
var memory = Number("--memory", 1024);
var temporary = Directory.CreateTempSubdirectory("sfah-fuzz-").FullName;
// Временная папка macOS доступна и через символическую ссылку, а sfah печатает настоящий путь.
temporary = OperatingSystem.IsWindows() ? temporary
    : Directory.ResolveLinkTarget("/tmp", returnFinalTarget: true) is { } real && temporary.StartsWith("/tmp/", StringComparison.Ordinal) ? real.FullName + temporary[4..]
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

// Проверки ждут внешние программы. Без запаса потоков их вывод дочитывался бы с опозданием.
ThreadPool.SetMinThreads(64, 64);
try
{
    var command = words.FirstOrDefault() ?? "run";
    if (command == "selftest")
        return SelfTest();
    if (command == "repro" && words.Count >= 2)
    {
        foreach (var folder in Case.Find(words.Skip(1)))
            Case.Rewrite(folder);
        return 0;
    }
    if (!File.Exists(program))
        return Fail($"нет {program}, сначала mise run build");
    return command switch
    {
        "run" when words.Count <= 1 => new Search(options, repository, program, temporary, Console.Out).Run(),
        "public" when words.Count == 1 => new Search(PublicSolution.Prepare(options, repository), repository, program, temporary, Console.Out).Run(),
        "builds" when words.Count == 1 => new Builds(options, repository, program, temporary, Console.Out).Run(),
        "prove" => new Prove(options, repository, program, temporary).Run([.. words.Skip(1)]),
        "replay" when words.Count >= 2 => ReplayAll(Case.Find(words.Skip(1))),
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

int Shrink(string folder)
{
    var (scenario, binary, sdk, target, difference) = Case.Read(folder);
    var settings = new Settings(program, sdk, target, memory, difference.Against == Difference.Worker);
    using var full = new FullCheck(settings, Path.Combine(temporary, "full"), 3);
    using var stock = new StockBuild(settings, Path.Combine(temporary, "stock"));
    var shrinker = new Shrinker(settings, binary, difference, Path.Combine(temporary, "shrink"), full, stock, Search.Time(Option("--shrink-time", "5m")), Number("--jobs", 3), Console.WriteLine);
    var before = scenario.Steps.Count();
    (scenario, var reproduced) = shrinker.Shrink(scenario);
    if (!reproduced)
    {
        Console.WriteLine("расхождение не повторилось");
        return 0;
    }
    var finding = new Finding(0, settings, scenario.Start, binary, [.. scenario.Rounds], difference, Stable: true);
    Case.Write(folder + "-min", finding, scenario, shrinker.Result ?? difference, $"Shrunk from {Path.GetFileName(folder)}: steps before {before}, after {scenario.Steps.Count()}.{(shrinker.TimedOut ? Search.TimedOut : "")}");
    Console.WriteLine($"случай: {folder}-min");
    return 1;
}

int ReplayAll(string[] folders)
{
    if (folders.Length == 0)
        return Fail("здесь нет случаев");
    var results = new int[folders.Length];
    var next = -1;
    Arena.OnThreads(Math.Min(folders.Length, Number("--jobs", 3)), _ =>
    {
        while (Interlocked.Increment(ref next) is var i && i < folders.Length)
            results[i] = Replay(folders[i], Path.Combine(temporary, "replay" + i));
    });
    Console.WriteLine($"случаев {folders.Length}, расхождение есть в {results.Count(r => r != 0)}");
    return results.Max();
}

int Replay(string folder, string temporary)
{
    if (Builds.IsCase(folder))
        return new Builds(options, repository, program, temporary, Console.Out).Replay(folder);
    var text = new System.Text.StringBuilder();
    var (scenario, binary, sdk, target, wanted) = Case.Read(folder);
    var settings = new Settings(program, sdk, target, memory, wanted.Against == Difference.Worker);
    using var full = new FullCheck(settings, Path.Combine(temporary, "full"), 1);
    // Воркер сверяет себя сам, и второй эталон не нужен.
    var expected = settings.SelfCheck ? null! : full.Check(scenario.Final, binary);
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
        difference = Difference.Between(ours, expected ?? ours with { Problem = null }, settings.Against);
    }
    text.AppendLine($"{Path.GetFileName(folder.TrimEnd('/'))}: {(difference is null ? "расхождения нет" : $"расхождение: {difference.Signature}")}");
    foreach (var line in difference?.Missing ?? [])
        text.AppendLine($"  нет:    {line}");
    foreach (var line in difference?.Extra ?? [])
        text.AppendLine($"  лишнее: {line}");
    Console.Write(text);
    return difference is null ? 0 : 1;
}

// Каждый вид правки применяется, меняет код и при том же seed даёт то же самое. Синтаксис ломает только малая часть.
int SelfTest()
{
    var (start, _) = State.Read(Search.Root(options, repository));
    var failures = 0;
    foreach (var edit in Edits.All)
    {
        var (applied, broken) = (0, 0);
        var russian = new SortedSet<string>(English.Untranslated(English.Kind(edit.Name), []), StringComparer.Ordinal);
        for (var seed = 0; seed < 150; seed++)
        {
            State? Make()
            {
                var context = new EditContext(new Random(seed), start, [start.With(start.Sources.First(), "class Other { }\n")], []);
                if (!edit.Apply(context) || context.Note.Length == 0)
                    return null;
                russian.UnionWith(English.Untranslated(English.Note(context.Note), [.. start.Files.Values, .. context.State.Files.Values]));
                return context.State;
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
        if (russian.Count > 0)
        {
            Console.WriteLine($"{edit.Name}: нет перевода для README случая: {string.Join(", ", russian)}");
            failures++;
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
