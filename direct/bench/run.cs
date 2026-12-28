#!/usr/bin/env dotnet
// Качество машинного кода: одни и те же программы, собранные опубликованным NativeAOT и проверяемым компилятором, см. direct/bench/README.md.
#:include lib/Profile.cs
#:include ../../scripts/lib/Options.cs

using System.Diagnostics;

const string Usage = """
    mise run direct:bench -- [параметры]                    замерить обе стороны, отношение больше единицы — проверяемый медленнее
      --filter часть имени   только эти замеры или группа
      --runs N               кругов вместо 15 и 9 для серверов
      --busy                 мерить и на занятой машине, записать такое нельзя
      --quick                примерно минута вместо нескольких
      --save [--label имя]   записать в direct/results/bench.tsv с паспортом
    mise run direct:bench -- profile <замер> [--top 2] [--seconds 3]    perf обеих сторон: горячие функции и команды
    mise run direct:bench -- disasm <Тип.Метод> [--program micro]       машинный код метода у обеих сторон
    mise run direct:bench -- build                          только собрать
    mise run direct:bench -- table [--label имя]            таблица Markdown по записанным данным
    Какой компилятор проверяется, во всех командах:
      --ilc папка            по умолчанию artifacts/direct/bin, с SFAH_DIRECT_JIT=1
      --set ИМЯ=значение     ещё переменная среды для ILC, можно несколько
      --arg параметр         ещё параметр ILC, можно несколько
      --same                 опубликованный против самого себя: проверка точности замера
      --plain                опубликованный без -O: насколько медленнее неоптимизированный код
    """;

return Host.Script(() =>
{
    var options = new Options(args, Usage, ["--filter", "--runs", "--label", "--top", "--seconds", "--program", "--ilc", "--set", "--arg"], ["--quick", "--busy", "--save", "--same", "--plain"]);
    var command = options.Rest.FirstOrDefault() ?? "measure";
    if (command == "table")
    {
        Table(options["--label"]);
        return;
    }
    Variant[] sides = [Variant.Stock, Candidate(options)];
    string Argument(string what) => options.Rest.Count == 2 ? options.Rest[1] : throw new Refusal($"назовите {what}\n\n{Usage}");
    switch (command)
    {
        case "measure":
            Measure(options, sides);
            break;
        case "profile":
            Profile.Show(Argument("замер"), sides, int.Parse(options["--top"] ?? "2"), int.Parse(options["--seconds"] ?? "3"));
            break;
        case "disasm":
            Profile.Disassemble(Argument("метод"), Program(options["--program"] ?? "micro"), sides);
            break;
        case "build":
            foreach (var subject in new[] { Subject.Load, Subject.Hello, Subject.Micro, Subject.Files, Subject.Json, Subject.Api })
            {
                foreach (var side in sides.Take(subject == Subject.Load ? 1 : 2))
                    Console.WriteLine(subject.Build(side));
            }
            break;
        default:
            throw new Refusal($"неизвестная команда {command}\n\n{Usage}");
    }
});

static Variant Candidate(Options options)
{
    var set = options.All("--set").Select(pair => pair.Split('=', 2) is [var name, var value] ? (name, value) : throw new Refusal($"--set {pair}: нужно ИМЯ=значение")).ToArray();
    var extra = options.All("--arg");
    if (options.Has("--same"))
        return Variant.Stock with { Name = "same" };
    if (options.Has("--plain"))
        return new Variant("plain", Direct.Stock, set, extra, Optimize: false);
    return new Variant("direct", Path.GetFullPath(options["--ilc"] ?? Direct.Tools), [("SFAH_DIRECT_JIT", "1"), .. set], extra);
}

static Subject Program(string name) =>
    new[] { Subject.Micro, Subject.Json, Subject.Files, Subject.Api, Subject.Hello }.FirstOrDefault(s => s.Name == name) ?? throw new Refusal($"нет программы {name}");

static string Data() => Host.At("direct/results/bench.tsv");

static string[] Code() => [.. Direct.Code.Append("direct/bench").Append("ilc/subjects").Where(folder => Directory.Exists(Host.At(folder)))];

static void Measure(Options options, Variant[] sides)
{
    if (options.Has("--save") && options.Has("--busy"))
        throw new Refusal("--save с --busy: числа с занятой машины не записываются");
    if (options.Has("--save"))
        Provenance.Require(Code());
    if (!options.Has("--busy"))
        Machine.RequireIdle();
    var load = Machine.LoadAverage();
    var scale = options.Has("--quick") ? Scale.Quick : Scale.Full;
    if (options["--runs"] is { } runs)
        scale = scale with { Rounds = int.Parse(runs), ServerRounds = int.Parse(runs) };
    var watch = Stopwatch.StartNew();
    var measurement = new Measurement(sides, scale, options["--filter"] ?? "");
    measurement.Run();
    var rows = measurement.Rows;
    Console.WriteLine($"{"замер",-26} {"",-12} {"stock",12} {sides[1].Name,12} {"отношение",10}  границы");
    foreach (var row in rows)
        Console.WriteLine($"{row.Name,-26} {row.Unit,-12} {Show(row.Middle(0)),12} {Show(row.Middle(1)),12} {row.Ratio,10:0.000}  {row.Interval.Low:0.000}..{row.Interval.High:0.000}{(row.Noise ? " шум" : "")}{(row.Note.Length > 0 ? $"  {row.Note}" : "")}");
    var timed = rows.Where(r => r.RunTime).ToArray();
    Console.WriteLine();
    foreach (var group in timed.GroupBy(r => r.Group))
        Console.WriteLine($"{group.Key,-26} среднее геометрическое {Row.GeometricMean(group.Select(r => r.Ratio)):0.000}, худшее {group.MaxBy(r => r.Ratio)!.Name} {group.Max(r => r.Ratio):0.000}");
    var mean = Row.GeometricMean(timed.Select(r => r.Ratio));
    var slow = rows.Where(r => r.Limited && r.Ratio > 2).OrderByDescending(r => r.Ratio).ToArray();
    if (timed.Length == 0)
        Console.WriteLine("время работы: сравнивать нечего");
    else
        Console.WriteLine($"\nвремя работы, {timed.Length} замеров: среднее геометрическое {mean:0.000} (граница 1.2), больше двух раз: {slow.Length}{(measurement.Failures.Count > 0 ? $", БЕЗ не прошедших: {measurement.Failures.Count}" : "")}{string.Concat(slow.Select(r => $"\n  {r.Name} {r.Unit} {r.Ratio:0.00}"))}");
    Console.WriteLine($"замер занял {watch.Elapsed.TotalSeconds:0} с");
    var conditions = $"{load} в начале, {Machine.LoadAverage()} в конце, занято ядер {measurement.Cores:0.00}";
    Console.WriteLine($"средняя загрузка {conditions}");
    var disturbed = measurement.Cores > 1.6;
    if (disturbed)
        Console.WriteLine("во время замера машина была занята чужой работой: числам верить нельзя");
    if (options.Has("--save") && disturbed)
        throw new Refusal("не записано: повторите замер на свободной машине");
    if (options.Has("--save"))
        Save(options, sides[1], scale, rows, measurement.Failures.Count, conditions);
    if (measurement.Failures.Count > 0)
        throw new Refusal($"не прошло: {measurement.Failures.Count}\n{string.Join('\n', measurement.Failures)}");
}

static string Show(double value) => value.ToString(value >= 100 ? "0" : "0.00");

static void Save(Options options, Variant candidate, Scale scale, List<Row> rows, int failures, string conditions)
{
    var label = options["--label"] ?? candidate.Name;
    var file = Data();
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    // Заменяются только измеренные строки: полный замер можно собрать по частям через --filter, а другие метки остаются.
    static string Key(string line) => string.Join('\t', line.Split('\t').Take(4));
    var written = rows.Select(row => row.Text(label)).ToArray();
    var replaced = written.Select(Key).ToHashSet();
    var kept = File.Exists(file) ? File.ReadLines(file).Skip(1).Where(line => !replaced.Contains(Key(line))).ToArray() : [];
    File.WriteAllLines(file, [Row.Header, .. kept, .. written]);
    Provenance.Write([file], $"mise run direct:bench -- {string.Join(' ', Environment.GetCommandLineArgs().Skip(1))}", [],
    [
        ("label", label), ("sdk", Direct.Sdk), ("compiler", $"{candidate.Name} {candidate.Key}"), ("rounds", $"{scale.Rounds}"), ("failures", $"{failures}"), ("load", conditions),
    ], Code(), append: true);
    Console.WriteLine($"записано в {Path.GetRelativePath(Host.Root, file)}, метка {label}");
}

static void Table(string? wanted)
{
    Provenance.Load(Data());
    var rows = File.ReadLines(Data()).Skip(1).Select(line => line.Split('\t')).ToArray();
    foreach (var label in rows.GroupBy(r => r[0]).Where(g => wanted is null || g.Key == wanted))
    {
        Console.WriteLine($"## {label.Key}\n\n| Benchmark | Unit | Stock | Candidate | Ratio |\n|---|---|---:|---:|---:|");
        foreach (var row in label)
            Console.WriteLine($"| {row[2]} | {row[3]} | {row[4]} | {row[5]} | {row[6]}{(row[9].Length > 0 ? " (noise)" : "")} |");
        var timed = label.Where(r => Row.IsRunTime(r[1], r[3])).Select(r => double.Parse(r[6])).ToArray();
        Console.WriteLine($"\nGeometric mean of run time over {timed.Length} benchmarks: {Row.GeometricMean(timed):0.000}, worst {timed.Max():0.00}.\n");
    }
}
