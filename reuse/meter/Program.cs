using Sfah.Reuse.Meter;

// Измеритель переиспользования объектов корневой компиляции.
//   base <план> [--dir папка] [-- аргументы csc]       только проверка базы: ошибки, время, память
//   rows <план> <строки таблицы через запятую>          база и изменённые компиляции, снимок кучи в --dump
//   touch <сборка> <тип> <метод> <результат>            следующая версия зависимости для строки dependency
//   fuzz <план> [--seed N] [--count N] [--row строка]   случайные правки: проверка по корню сверяется с чистой
//   heap <снимок> [--rows файл]                         разбор снимка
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
        var known = Checked.Run(corpus.Compile());
        Console.WriteLine($"база: {known.Elapsed.TotalSeconds:F1} с");
        Heap.Marks.Add(new HeapMark("base", known));
        foreach (var row in list == "all" ? Rows.All : list.Split(','))
        {
            // Сами проверки одинаковы в обоих режимах, различается только то, из чего собрана компиляция.
            var second = Checked.Run(Rows.Today(row, corpus, known.Compilation));
            var report = second.Report();
            Console.WriteLine($"{row}: {second.Elapsed.TotalSeconds:F1} с, диагностик {report.Length}, ошибок {report.Count(l => l.Contains(": error "))}");
            Heap.Marks.Add(new HeapMark(row, second));
        }
        Heap.Dump(Option("--dump") ?? throw new ArgumentException("не задан --dump"));
        GC.KeepAlive(Heap.Marks);
        return 0;
    }
    case ["fuzz", var plan, ..]:
    {
        var corpus = Corpus.Load(plan, Option("--dir") ?? Path.GetDirectoryName(plan)!, extra, Option("--next"));
        return Fuzz.Run(corpus, int.Parse(Option("--seed") ?? "1"), int.Parse(Option("--count") ?? "20"), Option("--row"));
    }
    case ["touch", var assembly, var type, var method, var result]:
        Touch.Rename(assembly, type, method, result);
        return 0;
    case ["heap", var dump, ..]:
        Heap.Analyze(dump, Option("--rows"));
        return 0;
    default:
        Console.Error.WriteLine("команды: base, rows, fuzz, touch, heap");
        return 2;
}
