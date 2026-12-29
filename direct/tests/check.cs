#!/usr/bin/env dotnet
// Сверяет программы, собранные прямым компилятором, с теми же программами из опубликованного NativeAOT: вывод, ошибки со стеками, код выхода.
//   mise run direct:check                          быстрая проверка
//   mise run direct:check -- --all                 все программы и тесты runtime
//   mise run direct:check -- --filter regex        программы, в имени которых есть этот текст (или имя теста), через запятую можно несколько
//   mise run direct:check -- --gcstress            то же при непрерывной сборке мусора с уплотнением
//   mise run direct:check -- bisect программа [номер теста]   найти метод, который ломает программу
//   mise run direct:check -- planted               проверка самой проверки: испорченный IL должен быть замечен
//   mise run direct:check -- proven                проверка доказанной проверки: испорченные пересылки не доходят до программы
//   mise run direct:trace                          вместо сравнения собрать каждую программу с записями SFAH_DIRECT_TRACE и проверить их; отбор тот же
//   mise run direct:check -- limits                проверка предела процессов, под которым идёт каждый запуск
//   mise run direct:check -- learn                 какие тесты сам эталон проходит через раз
//   mise run direct:check -- skipped               какие проекты runtime не вошли и почему
// --ilc папка        компилятор, без него собирается artifacts/direct/dev
// --mode direct      наш генератор кода (по умолчанию); ryujit — тот же ILC без него
// --link direct      исполняемый файл пишет сам компилятор
// --set ИМЯ=знач     ещё одна переменная компилятору
// --prove            спросить доказанную проверку распределения регистров о каждом методе; отвергнутый метод — ошибка
// --jobs N, --keep (оставить программы), --save (записать direct/results/check.tsv)
#:include lib/Bisect.cs
#:include lib/Planted.cs
#:include lib/Proven.cs
#:include lib/Limits.cs
#:include trace/Traced.cs
#:include trace/Format.cs
#:include ../../scripts/lib/Options.cs

using System.Collections.Concurrent;
using System.Diagnostics;

return Host.Script(() =>
{
    var options = new Options(args, "mise run direct:check -- [bisect|planted|proven|limits|learn|skipped|trace] [--all] [--filter текст] [--fuzz 100-300] [--ilc папка] [--mode direct|mixed|ryujit] [--link clang|direct] [--gcstress] [--jobs N] [--prove] [--keep] [--save]",
        ["--ilc", "--filter", "--jobs", "--mode", "--link", "--set", "--fuzz"], ["--gcstress", "--save", "--all", "--keep", "--prove"]);
    var command = options.Rest.FirstOrDefault();
    if (command is not (null or "bisect" or "planted" or "proven" or "learn" or "limits" or "skipped" or "trace"))
        throw new Refusal($"неизвестная команда {command}");
    var suite = Suite.Load();
    if (command == "skipped")
    {
        foreach (var (project, reason) in suite.Skipped)
            Console.WriteLine($"{project}\t{reason}");
        return;
    }
    var jobs = options["--jobs"] is { } given ? int.Parse(given) : Environment.ProcessorCount;
    var stress = options.Has("--gcstress") ? new Stress() : null;

    // Из тестов runtime в быструю проверку входят те, что задевают больше всего разного кода за одну сборку.
    string[] quick = ["bringup-01", "directed-02", "methodical-02", "opt-01", "async-01", "loader-01"];
    var named = options.Rest.Skip(1).FirstOrDefault();
    var filter = command == "bisect" ? null : command == "limits" ? ["exceptions/OutOfMemoryException/"] : options["--filter"]?.Split(',');
    // Точное имя программы значит только её, а не ещё и тесты runtime с таким словом в пути.
    var exact = Programs.Names.Concat(suite.Programs.Select(p => p.Name)).ToHashSet();
    bool Wanted(string name, bool isQuick, IEnumerable<string> tests) =>
        command == "bisect" ? name == named : filter is not null ? filter.Any(f => exact.Contains(f) ? name == f : name.Contains(f) || tests.Any(t => t.Contains(f))) : options.Has("--all") || command == "learn" || isQuick;
    // --fuzz 100-300: только случайные программы с этими номерами, чтобы искать дальше обычного набора.
    var seeds = options["--fuzz"]?.Split('-') is [var low, var high] ? Enumerable.Range(int.Parse(low), int.Parse(high) - int.Parse(low) + 1) : null;
    if (seeds is not null)
        filter = [];
    if (command == "proven")
    {
        Proven.Check(new Compiler("ours", Built(options), [("SFAH_DIRECT_JIT", "1")], false));
        return;
    }
    var units = Programs.Load((name, isQuick) => Wanted(name, isQuick, [])).Select(o => new Unit(o.Name, o.Program, o.Recipe, o))
        .Concat((seeds ?? Enumerable.Range(1, Fuzz.Count).Where(i => Wanted($"fuzz-{i:00}", i == 1, []))).Select(Fuzz.Load).Select(o => new Unit(o.Name, o.Program, o.Recipe, o)))
        .Concat(suite.Programs.Where(p => Wanted(p.Name, quick.Contains(p.Name), p.Tests)).Select(Suited)).ToArray();
    if (units.Length == 0)
        throw new Refusal("нет такой программы");

    if (command == "limits")
    {
        Limits.Check(units);
        return;
    }
    if (command == "learn")
    {
        Learn(units, jobs, stress);
        return;
    }

    var folder = Built(options);
    var mode = options["--mode"] ?? "direct";
    var link = options["--link"] ?? "clang";
    if (mode is not ("direct" or "mixed" or "ryujit") || link is not ("clang" or "direct"))
        throw new Refusal("--mode бывает direct, mixed и ryujit, --link — clang и direct");
    var compiler = new Compiler("ours", folder, [.. mode == "ryujit" ? Array.Empty<(string, string?)>() : [("SFAH_DIRECT_JIT", "1"), .. mode == "mixed" ? [("SFAH_DIRECT_ONLY", "80000000-ffffffff")] : Array.Empty<(string, string?)>()], .. options.Has("--prove") ? [("SFAH_DIRECT_PROVE", "1")] : Array.Empty<(string, string?)>(), .. options.All("--set").Select(s => s.Split('=', 2)).Select(s => (s[0], (string?)s[1]))], link == "direct");

    if (command == "bisect")
    {
        Bisect.Find(units.Single(), options.Rest.ElementAtOrDefault(2) is { } number ? int.Parse(number) : null, compiler);
        return;
    }
    if (command == "planted")
    {
        Planted.Check(units, compiler);
        return;
    }
    if (command == "trace")
    {
        Traced.Check(units, compiler, options.Has("--keep"));
        return;
    }

    var watch = Stopwatch.StartNew();
    var checker = new Checker(compiler, stress, options.Has("--keep"));
    var reports = new ConcurrentBag<Report>();
    // Эталон строится до замера времени и не вперемешку с проверяемыми: иначе время компиляции не с чем сравнить.
    var missing = 0;
    var unbuilt = new ConcurrentBag<Unit>();
    Parallel.ForEach(units, new ParallelOptions { MaxDegreeOfParallelism = jobs }, unit =>
    {
        var before = Stopwatch.StartNew();
        try
        {
            Checker.Reference(unit);
        }
        catch (Refusal refusal) when (refusal.Message.Contains(Compiler.StockFails))
        {
            unbuilt.Add(unit);
            Console.WriteLine(refusal.Message);
        }
        if (before.Elapsed.TotalSeconds > 1)
            Interlocked.Increment(ref missing);
    });
    if (missing > 0)
        Console.WriteLine($"эталон построен для {missing} программ за {watch.Elapsed.TotalSeconds:0} с");
    units = [.. units.Except(unbuilt)];
    watch.Restart();
    Parallel.ForEach(Partitioner.Create(units, EnumerablePartitionerOptions.NoBuffering), new ParallelOptions { MaxDegreeOfParallelism = jobs }, unit =>
    {
        var report = checker.Check(unit);
        reports.Add(report);
        lock (reports)
        {
            var state = report.Outcome switch { Outcome.Refused => "отказ: " + report.Text, Outcome.Failed => "НЕ СОБРАНА", _ => report.Good ? "совпало" : "РАСХОДИТСЯ" };
            Console.WriteLine($"{report.Name,-28} {state}: тестов {report.Tests}, совпало {report.Same}{Some(", стек короче или длиннее из-за встраивания", report.Frames)}{Some(", сам эталон не повторяется", report.Varies)}{Some(", РАЗНЫЕ", report.Different)}{Some(", НЕУСТОЙЧИВЫЕ", report.Unstable)}{Some(", исключены", report.Excluded)}; ilc {report.IlcSeconds:0.0} с против {report.StockSeconds:0.0}");
            if (report.Outcome == Outcome.Failed)
                Console.WriteLine("    " + report.Text.Trim().Replace("\n", "\n    "));
            foreach (var failure in report.Failures.Take(20))
                Console.WriteLine(failure);
            if (report.Failures.Count > 20)
                Console.WriteLine($"    и ещё {report.Failures.Count - 20}");
        }
    });

    var ordered = reports.OrderBy(r => r.Name, StringComparer.Ordinal).ToArray();
    Console.WriteLine();
    Console.WriteLine($"программ {ordered.Length}: совпали {ordered.Count(r => r.Good)}, расходятся {ordered.Count(r => r.Outcome == Outcome.Built && !r.Good)}, не собраны {ordered.Count(r => r.Outcome == Outcome.Failed)}, отказов {ordered.Count(r => r.Outcome == Outcome.Refused)}; {watch.Elapsed.TotalSeconds:0} с");
    Console.WriteLine($"тестов {ordered.Sum(r => r.Tests)}: совпало {ordered.Sum(r => r.Same + r.Frames)}, из них с другим набором кадров в стеке {ordered.Sum(r => r.Frames)}; эталон не повторяет сам себя, сверен только код завершения {ordered.Sum(r => r.Varies)}; разные {ordered.Sum(r => r.Different)}, неустойчивые {ordered.Sum(r => r.Unstable)}, исключены {ordered.Sum(r => r.Excluded)}; сам эталон не проходит {ordered.Sum(r => r.StockFails)}");
    if (!unbuilt.IsEmpty)
        Console.WriteLine($"ПРОПУЩЕНЫ, их не собирает сам эталон: программ {unbuilt.Count}, тестов {unbuilt.Sum(u => u.Count)}: {string.Join(", ", unbuilt.Select(u => u.Name).Order(StringComparer.Ordinal))}");
    if (ordered.Sum(r => r.Ours + r.Fallback) is > 0 and var methods)
    {
        Console.WriteLine($"методов {methods}: нашим генератором {ordered.Sum(r => r.Ours)} ({100.0 * ordered.Sum(r => r.Ours) / methods:0.0}%), RyuJIT {ordered.Sum(r => r.Fallback)}");
        foreach (var reason in ordered.SelectMany(r => r.Reasons.Select(one => (r.Name, one.Key, one.Value))).GroupBy(r => r.Key).OrderByDescending(g => g.Sum(r => r.Value)).Take(15))
            Console.WriteLine($"  {reason.Sum(r => r.Value),8} {reason.Key} ({reason.MaxBy(r => r.Value).Name})");
    }
    if (stress is not null)
        Console.WriteLine($"сборок мусора: поколение 0 — {stress.Gen0}, 1 — {stress.Gen1}, 2 — {stress.Gen2}; процессов {stress.Processes}, последняя полная уплотняла кучу в {stress.Compacting}; без счёта сборок {stress.Unknown}");
    if (options.Has("--save"))
    {
        var name = $"check{(stress is null ? "" : "-gcstress")}{(mode == "direct" ? "" : "-" + mode)}";
        var data = Host.At($"direct/results/{name}.tsv");
        Directory.CreateDirectory(Path.GetDirectoryName(data)!);
        File.WriteAllLines(data, ["program\ttests\tsame\tframes\tvaries\tdifferent\tunstable\texcluded\tstock_fails\toutcome\tours\tfallback", .. ordered.Select(r => string.Join('\t', r.Name, r.Tests, r.Same, r.Frames, r.Varies, r.Different, r.Unstable, r.Excluded, r.StockFails, r.Outcome.ToString().ToLowerInvariant(), r.Ours, r.Fallback)), .. unbuilt.OrderBy(u => u.Name, StringComparer.Ordinal).Select(u => string.Join('\t', u.Name, u.Count, 0, 0, 0, 0, 0, 0, 0, "stock_failed", 0, 0))]);
        Provenance.Write([data], $"mise run direct:check -- {string.Join(' ', args.Where(a => a != "--save"))} --save".Replace("--  ", "-- "), [("dotnet", $"https://github.com/dotnet/dotnet@{Store.Commit}")], [("sdk", Direct.Sdk), ("ilc", Direct.Version), ("mode", mode), ("link", link)], [.. Direct.Code, "direct/tests"]);
    }
    var disproved = options.Has("--prove") ? ordered.Sum(Proven.Refused) : 0;
    foreach (var line in ordered.SelectMany(Proven.Lines).Distinct())
        Console.WriteLine(line);
    if (ordered.Length == 0)
        throw new Refusal("не сравнено ни одной программы");
    if (ordered.Any(r => r.Outcome == Outcome.Failed || (r.Outcome == Outcome.Built && !r.Good)))
        throw new Refusal("есть отличия от опубликованного NativeAOT");
    if (disproved > 0)
        throw new Refusal($"доказанная проверка отвергла методов: {disproved}. Программы верны, их собрал RyuJIT, но RegAlloc или Emitter ошибся");
});

// Проверяемый компилятор: названный или свежая сборка для разработки.
static string Built(Options options)
{
    if (options["--ilc"] is { } path)
        return Path.GetFullPath(path);
    Direct.Build(dev: true);
    return Direct.Dev;
}

static string Some(string name, int count) => count == 0 ? "" : $"{name} {count}";

static Unit Suited(TestProgram program) => program.Tests.Length > 0 ? new Unit(program.Name, program, Recipe.Template, null)
    : new Unit(program.Name, program, Recipe.Template, new Own(program.Name, program, Recipe.Template, [new Case("", [], "", [])], null, true));

// Гоняет сам эталон несколько раз под нагрузкой. Что он не повторяет, проверкой быть не может: такие строки идут в excluded.tsv с причиной.
static void Learn(Unit[] units, int jobs, Stress? stress)
{
    var lines = new ConcurrentBag<string>();
    Parallel.ForEach(Partitioner.Create(units, EnumerablePartitionerOptions.NoBuffering), new ParallelOptions { MaxDegreeOfParallelism = jobs }, unit =>
    {
        (string Folder, Result?[] Results) first;
        try
        {
            first = Checker.Reference(unit);
        }
        catch (Refusal refusal)
        {
            Console.WriteLine(refusal.Message);
            return;
        }
        var skip = Checker.Skip(unit, stress is not null);
        var stockWork = Checker.Work(unit.Name + ".stock");
        for (var round = 0; round < (stress is null ? 3 : 2); round++)
        {
            var again = Checker.Execute(unit, first.Folder, stockWork, skip, stress);
            var folders = Checker.Folders(first.Folder, stockWork);
            for (var i = 0; i < unit.Count; i++)
            {
                if (skip.Contains(i))
                    continue;
                if (first.Results[i] is not { } one || again[i] is not { } two)
                    lines.Add($"{unit.Test(i)}\tнет итога");
                else if (Compare.Of(one, folders, two, folders) != Verdict.Same)
                    lines.Add($"{unit.Test(i)}\t{Compare.Diff(one, folders, two, folders, 2).ReplaceLineEndings(" | ")}");
                else if (two.Seconds > 10 && unit.Own is null)
                    lines.Add($"{unit.Test(i)}\tдолгий, {two.Seconds:0} с");
            }
        }
        Console.WriteLine(unit.Name);
    });
    foreach (var line in lines.DistinctBy(l => l.Split('\t')[0]).Order(StringComparer.Ordinal))
        Console.WriteLine(line);
}
