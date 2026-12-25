using Microsoft.CodeAnalysis;
using Sfah.Reuse;
using Sfah.Reuse.Meter;

// Измеритель переиспользования объектов корневой компиляции.
//   base <план> [--dir папка] [-- аргументы csc]       только проверка базы: ошибки, время, память
//   rows <план> <строки таблицы через запятую>          корень и проверки worktree, снимок кучи в --dump;
//                                                       с --today компиляции строятся, как в воркере без библиотеки;
//                                                       --file выбирает файл для правки
//   life <план> [--dump снимок]                         корень и worktree не держат друг друга в памяти
//   touch <сборка> <тип> <метод> <результат>            следующая версия зависимости для строки dependency
//   fuzz <план> [--seed N] [--count N] [--row строка]   случайные правки: проверка по корню сверяется с чистой
//   heap <снимок> [--rows файл] [--types N]             разбор снимка, N самых тяжёлых типов
var options = args.TakeWhile(a => a != "--").ToArray();
var extra = args.SkipWhile(a => a != "--").Skip(1).ToArray();
string? Option(string name) => Array.IndexOf(options, name) is >= 0 and var i ? options[i + 1] : null;

switch (options)
{
    case ["base", var plan, ..]:
    {
        var corpus = Corpus.Load(plan, Option("--dir") ?? Path.GetDirectoryName(plan)!, extra);
        var known = Checked.Run(corpus.Compile());
        var report = known.Report();
        Console.WriteLine($"{Path.GetFileName(plan)}: файлов {corpus.Files.Length}, строк {corpus.Files.Sum(f => f.Text.Lines.Count):N0}, проверка {known.Elapsed.TotalSeconds:F1} с");
        Console.WriteLine($"сырых диагностик {known.Parsed.Length + known.Declared.Length + known.Bodies.Length + known.Documentation.Length}, после фильтра {report.Length}, ошибок {report.Count(l => l.Contains(": error "))}");
        foreach (var line in report.OrderBy(l => !l.Contains(": error ")).Take(8))
            Console.WriteLine("  " + line);
        GC.Collect();
        Console.WriteLine($"куча {GC.GetTotalMemory(true) / 1e6:F0} МБ");
        GC.KeepAlive(known);
        return 0;
    }
    case ["rows", var plan, var list, ..]:
    {
        var corpus = Corpus.Load(plan, Option("--dir") ?? Path.GetDirectoryName(plan)!, extra, Option("--next"));
        var rows = list == "all" ? Rows.All : list.Split(',');
        if (options.Contains("--today"))
        {
            var known = Checked.Run(corpus.Compile());
            Console.WriteLine($"корень: {known.Elapsed.TotalSeconds:F1} с");
            Heap.Marks.Add(new HeapMark("base", known));
            foreach (var row in rows)
            {
                var second = Checked.Run(Rows.Today(row, corpus, known.Compilation));
                Print(row, second.Elapsed, second.Compilation.SyntaxTrees.Length, second.Report());
                Heap.Marks.Add(new HeapMark(row, second));
            }
        }
        else
        {
            var root = RootCheck.Run(corpus.Compile());
            Heap.Marks.Add(new HeapMark("base", root));
            foreach (var row in rows)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var second = Rows.Reuse(row, corpus, root, Option("--file"));
                Print(row, clock.Elapsed, second.Repeated, [.. second.Report().Select(d => d.ToString())]);
                if (second.Refusal is { } refusal)
                    Console.WriteLine($"  целиком: {refusal}");
                Heap.Marks.Add(new HeapMark(row, second));
            }
        }
        Heap.Dump(Option("--dump") ?? throw new ArgumentException("не задан --dump"));
        GC.KeepAlive(Heap.Marks);
        return 0;

        static void Print(string row, TimeSpan elapsed, int repeated, string[] report) => Console.WriteLine(
            $"{row}: {elapsed.TotalSeconds:F1} с, повторено файлов {repeated}, диагностик {report.Length}, ошибок {report.Count(l => l.Contains(": error "))}");
    }
    case ["fuzz", var plan, ..]:
    {
        var corpus = Corpus.Load(plan, Option("--dir") ?? Path.GetDirectoryName(plan)!, extra, Option("--next"));
        return Fuzz.Run(corpus, int.Parse(Option("--seed") ?? "1"), int.Parse(Option("--count") ?? "20"), Option("--row"));
    }
    case ["life", var plan, ..]:
        return Life.Run(Corpus.Load(plan, Option("--dir") ?? Path.GetDirectoryName(plan)!, extra, Option("--next")), Option("--dump"));
    case ["touch", var assembly, var type, var method, var result]:
        Touch.Rename(assembly, type, method, result);
        return 0;
    case ["heap", var dump, ..]:
        Heap.Analyze(dump, Option("--rows"), int.Parse(Option("--types") ?? "0"));
        return 0;
    default:
        Console.Error.WriteLine("команды: base, rows, fuzz, life, touch, heap");
        return 2;
}
