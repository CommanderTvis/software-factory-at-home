using System.Diagnostics;

namespace Sfah.Fuzz;

/// <summary>Поиск расхождений: последовательности правок, пока не кончится время или их число.</summary>
internal sealed class Search(IReadOnlyDictionary<string, string> options, string repository, string program, string temporary, TextWriter output)
{
    public const string TimedOut = " Shrinking ran out of time, the case may not be minimal.";

    private readonly string solution = Solution(options, repository);
    private readonly string root = Root(options, repository);

    public static string Root(IReadOnlyDictionary<string, string> options, string repository) =>
        Path.GetFullPath(options.TryGetValue("--root", out var root) ? root : Path.GetDirectoryName(Solution(options, repository))!);

    private static string Solution(IReadOnlyDictionary<string, string> options, string repository) =>
        Path.GetFullPath(options.TryGetValue("--solution", out var solution) ? solution : Path.Combine(repository, "fuzz/solution/Shop.slnx"));

    /// <summary>Поддерживаемые SDK, по возрастанию версии.</summary>
    public static string[] Supported(string repository) =>
        [.. File.ReadLines(Path.Combine(repository, "roslyn/versions.txt")).Where(line => line.Length > 0 && line[0] != '#').Select(line => line.Split(' ')[0])];

    public static TimeSpan Time(string text) => text[^1] switch
    {
        's' => TimeSpan.FromSeconds(double.Parse(text[..^1])),
        'm' => TimeSpan.FromMinutes(double.Parse(text[..^1])),
        'h' => TimeSpan.FromHours(double.Parse(text[..^1])),
        _ => TimeSpan.FromSeconds(double.Parse(text)),
    };

    private string Option(string name, string fallback) => options.TryGetValue(name, out var value) ? value : fallback;

    private int Number(string name, int fallback) => options.TryGetValue(name, out var value) ? int.Parse(value) : fallback;

    public int Run()
    {
        if (!Directory.Exists(root))
        {
            Console.Error.WriteLine($"sfah-fuzz: нет папки {root}");
            return 2;
        }
        // Со своим решением SDK выбирает тот, кто запускает.
        var ours = !options.ContainsKey("--sdk") && !options.ContainsKey("--solution");
        string?[] sdks = options.TryGetValue("--sdk", out var list) ? list.Split(',') : ours ? Supported(repository) : new string?[] { null };
        if (!ours || !options.ContainsKey("--short"))
            return Run(sdks, Number("--seed", 1));

        // Короткий режим почти всё время ждёт MSBuild, поэтому SDK проверяются одновременно.
        var logs = sdks.Select(_ => new StringWriter()).ToArray();
        var codes = new int[sdks.Length];
        Arena.OnThreads(sdks.Length, i =>
            codes[i] = new Search(options, repository, program, Path.Combine(temporary, "sdk" + i), TextWriter.Synchronized(logs[i])).Run([sdks[i]], Number("--seed", i + 1)));
        foreach (var log in logs)
            output.Write(log);
        return codes.Max();
    }

    private int Run(string?[] sdks, int seed)
    {
        var brief = options.ContainsKey("--short");
        var trees = Number("--trees", 3);
        var steps = Number("--steps", brief ? 6 : 60);
        var rate = double.Parse(Option("--stock-rate", brief ? "0.03" : "0.05"));
        var limit = options.TryGetValue("--time", out var time) ? Time(time) : (TimeSpan?)null;
        var episodes = Number("--episodes", limit is null ? sdks.Length : int.MaxValue);
        var enough = Number("--max-cases", int.MaxValue);
        var cases = Path.GetFullPath(Option("--out", Path.Combine(repository, "artifacts/fuzz/cases")));
        var (original, binary) = State.Read(root);
        Action<string> log = options.ContainsKey("--quiet") ? _ => { } : output.WriteLine;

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
                var settings = new Settings(program, sdks[finished % sdks.Length], Path.GetRelativePath(root, solution).Replace('\\', '/'), Number("--memory", 1024), options.ContainsKey("--self-check"));
                var start = settings.Pin(original);
                var name = settings.Sdk ?? "";
                if (!oracles.TryGetValue(name, out var oracle))
                {
                    var folder = Path.Combine(temporary, "oracle" + oracles.Count);
                    oracles[name] = oracle = (new FullCheck(settings, Path.Combine(folder, "full"), Math.Clamp(trees, 3, 4)), new StockBuild(settings, Path.Combine(folder, "stock")));
                }
                output.WriteLine($"seed {seed}, SDK {settings.Sdk ?? "по умолчанию"}, worktree {trees}, шагов до {steps}");
                var finding = new Episode(settings, start, binary, temporary, seed, trees, rate, double.Parse(Option("--builds", "0.02")), double.Parse(Option("--restarts", "0.1")), double.Parse(Option("--full-rate", "0.05")), totals, log).Run(steps, Expired, oracle.Full, oracle.Stock);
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

        output.WriteLine($"\nпоследовательностей {finished}, шагов {totals.Steps}, из них сверено с полной проверкой {totals.Compared}, зелёных {totals.Green}, полных проверок {totals.FullChecks}, сборок стоковым csc {totals.StockChecks}, dotnet build в worktree {totals.Builds}, {watch.Elapsed.TotalSeconds:0} с");
        output.WriteLine($"правок {totals.Edits}, проверено как правка {totals.IncrementalEdits}; ответов проектов: правкой {totals.Incremental}, целиком {totals.Whole}, из кэша {totals.Cached}; доля правок {totals.IncrementalShare:0.00}");
        foreach (var (reason, count) in totals.Refusals)
            output.WriteLine($"не проверено ни с кэшем, ни без него, {count}: {reason}");
        output.WriteLine($"правок в проектах, от которых зависят другие: {totals.RootEdits}; изменились диагностики прямых зависимых {totals.DirectChanged}, транзитивных {totals.TransitiveChanged}");
        if (!brief)
        {
            output.WriteLine($"{"вид шага",-36}{"всего",7}{"зелёных",9}{"изменили ответ",16}");
            foreach (var (kind, (all, green, changed)) in totals.Kinds)
                output.WriteLine($"{kind,-36}{all,7}{green,9}{changed,16}");
        }
        output.WriteLine(found.Count == 0 ? "расхождений нет" : $"расхождений {found.Count}:");
        foreach (var (difference, folder) in found)
            output.WriteLine($"  {difference.Signature}: {folder}");
        if (found.Count > 0)
            return 1;
        // Без проверок правок прогон ничего не доказывает: зелёный итог означал бы, что сломан сам путь правки.
        var least = double.Parse(Option("--min-incremental", "0.1"));
        if (totals.IncrementalShare >= least)
            return 0;
        output.WriteLine($"прогон недействителен: путём правки прошло {totals.IncrementalShare:0.00} проверок, а нужно не меньше {least:0.00}");
        return 2;

        void Report(Finding finding, FullCheck full, StockBuild stock)
        {
            var difference = finding.Difference;
            output.WriteLine($"расхождение на правке {totals.Edits}: {difference.Signature}");
            foreach (var line in difference.Missing.Take(5))
                output.WriteLine($"  нет:    {line}");
            foreach (var line in difference.Extra.Take(5))
                output.WriteLine($"  лишнее: {line}");
            var scenario = new Scenario(finding.Start, [.. finding.Rounds]);
            var folder = Path.Combine(cases, $"{finding.Settings.Sdk ?? "sdk"}-seed{finding.Seed}");
            // Первый текст для консоли, второй для README случая.
            var (remark, english) = ("Последовательность не сжата.", "The sequence is not shrunk.");
            // Одинаковые находки сжимаются один раз: в длинном режиме время нужнее новым.
            if (found.Any(f => f.Difference.IsSame(difference)))
            {
                remark += " Похожий случай уже сжат в этом же запуске.";
                english += " A similar case was already shrunk in the same run.";
            }
            else
            {
                output.WriteLine($"сжатие, начальных шагов {scenario.Steps.Count()}");
                var shrinker = new Shrinker(finding.Settings, binary, difference, Path.Combine(temporary, "shrink"), full, stock, Time(Option("--shrink-time", "5m")), Number("--jobs", 3), log);
                var before = scenario.Steps.Count();
                (scenario, var reproduced) = shrinker.Shrink(scenario);
                difference = shrinker.Result ?? difference;
                (remark, english) = !reproduced
                    ? ("Повторить не удалось за 3 попытки: похоже на гонку. Последовательность не сжата.", "Could not be reproduced in 3 attempts: probably a race. The sequence is not shrunk.")
                    : ($"Шагов было {before}, стало {scenario.Steps.Count()}, запусков {shrinker.Trials}.{(shrinker.TimedOut ? " Время на сжатие кончилось, случай может быть не минимальным." : "")}",
                        $"Steps before shrinking: {before}, after: {scenario.Steps.Count()}, runs: {shrinker.Trials}.{(shrinker.TimedOut ? TimedOut : "")}");
            }
            if (!finding.Stable)
            {
                remark += " Полная проверка сама отвечает по-разному.";
                english += " The full check itself gives different answers.";
            }
            Case.Write(folder, finding, scenario, difference, english);
            output.WriteLine($"{remark} Случай: {folder}");
            found.Add((difference, folder));
        }
    }
}
