using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Sfah.Compat;

/// <summary>
/// Сравнивает варианты компилятора со стоковым на настоящих командных строках. Сначала каждая команда проекта,
/// затем случайные правки. Пути входов и выходов у всех вариантов одни и те же, поэтому результаты обязаны совпасть до байта.
/// </summary>
internal sealed class Differ(string work, string sdk, Options options)
{
    private readonly int _runs = options.Get("runs", 1600);
    private readonly int _jobs = options.Get("jobs", 3);
    private readonly int _seed = options.Get("seed", 1);
    private readonly string _only = options.Get("only", "");
    private readonly int _number = options.Get("number", -1);
    private readonly string[] _variants = options.Get("variants", "patched,traced").Split(',');

    /// <summary>Одиночный прогон можно повторять, пока идёт большое сравнение.</summary>
    private string Suffix => _number < 0 ? "" : "-one";

    private readonly Lock _guard = new();
    private readonly ConcurrentDictionary<CscCommand, bool> _unstable = new();

    private sealed record Job(int Number, CscCommand Command, bool Original);

    public int Run()
    {
        var commands = CscCommand.Load(work, sdk).Where(c => _only.Length == 0 || c.Project == _only).ToList();
        // Два сравнения сразу писали бы в одни и те же папки и портили бы друг другу результаты.
        Directory.CreateDirectory(Path.Combine(work, "run"));
        using var guard = new FileStream(Path.Combine(work, "run", $"diff-{sdk}{Suffix}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var results = Path.Combine(work, "results");
        Directory.CreateDirectory(results);
        // Один прогон по номеру повторяется всегда и в общую таблицу не попадает.
        var table = Path.Combine(results, _number < 0 ? $"diff-{sdk}-{_seed}.tsv" : $"one-{sdk}-{_seed}-{_number}-{DateTime.Now:HHmmss}.tsv");
        // Прерванный запуск продолжается: строки с готовыми номерами не повторяются.
        var known = File.Exists(table) ? File.ReadLines(table).Select(l => l.Split('\t')).Where(l => l.Length >= 7).ToList() : [];
        var done = known.Select(l => int.Parse(l[0])).ToHashSet();

        // Без правок от каждого проекта берётся не больше 40 команд вразбивку: у больших проектов сотни похожих маленьких сборок.
        var originals = commands.GroupBy(c => c.Project)
            .SelectMany(g => g.Where((_, i) => i * 40 / Math.Max(g.Count(), 40) != (i - 1) * 40 / Math.Max(g.Count(), 40) || i == 0 || g.Count() <= 40)).ToList();
        var jobs = new List<Job>();
        for (var i = 0; i < Math.Max(_runs, originals.Count); i++)
        {
            var command = i < originals.Count ? originals[i] : commands[new Random(Seed(i)).Next(commands.Count)];
            if (!done.Contains(i) && (_number < 0 || i == _number))
                jobs.Add(new Job(i, command, i < originals.Count));
        }
        foreach (var line in known.Where(l => l[3] == "unstable" && int.Parse(l[0]) < originals.Count))
            _unstable[originals[int.Parse(line[0])]] = true;
        Console.WriteLine($"{sdk}: команд {commands.Count} из {commands.Select(c => c.Project).Distinct().Count()} проектов, без правок {originals.Count}, прогонов {jobs.Count}, готово раньше {done.Count}");

        using var stock = new Compiler(work, sdk, "stock", server: true);
        using var fresh = new Compiler(work, sdk, "stock", server: false);
        var others = _variants.Select(v => new Compiler(work, sdk, v, server: true)).ToArray();
        var watch = Stopwatch.StartNew();
        var finished = 0;
        using (var writer = new StreamWriter(table, append: true))
        {
            var slots = new ConcurrentBag<int>(Enumerable.Range(0, _jobs));
            Parallel.ForEach(Partitioner.Create(jobs, EnumerablePartitionerOptions.NoBuffering), new ParallelOptions { MaxDegreeOfParallelism = _jobs }, job =>
            {
                slots.TryTake(out var slot);
                try
                {
                    var line = Execute(job, slot, stock, fresh, others);
                    lock (_guard)
                    {
                        writer.WriteLine(string.Join('\t', line));
                        writer.Flush();
                        known.Add(line);
                        if (line[3] != "same")
                            Console.WriteLine(string.Join(" | ", line));
                        if (++finished % 100 == 0)
                            Console.WriteLine($"{sdk}: {finished}/{jobs.Count}, {watch.Elapsed.TotalMinutes:0.0} мин");
                    }
                }
                finally
                {
                    slots.Add(slot);
                }
            });
        }
        foreach (var compiler in others.Append(stock))
        {
            if (!compiler.IsAlive)
                Console.WriteLine($"{sdk}: сервер {compiler.Variant} завершился раньше времени");
        }
        foreach (var compiler in others)
            compiler.Dispose();
        return Summarize(known);
    }

    private int Seed(int number) => unchecked((_seed * 1_000_003 + number) * 31 + sdk.Sum(c => c));

    private string[] Execute(Job job, int slot, Compiler stock, Compiler fresh, Compiler[] others)
    {
        var random = new Random(Seed(job.Number));
        random.Next();
        var directory = Path.Combine(work, "run", $"{sdk}{Suffix}-{slot}");
        Directory.CreateDirectory(directory);
        var output = Path.Combine(directory, "out");
        var command = job.Command;
        var args = command.WriteTo(output);
        var added = new List<string>();
        var description = "без правок";
        try
        {
            if (!job.Original)
            {
                var descriptions = new List<string>();
                var source = random.Next(6) != 0;
                if (!source || random.Next(5) == 0)
                {
                    (args, var changed) = Mutator.EditOptions(command, args, random);
                    descriptions.Add(changed);
                }
                if (source)
                    EditSources(command, args, slot, random, added, descriptions);
                description = string.Join("; ", descriptions);
            }

            // Без этого ключа в сборку попадают время и случайный MVID, и сравнивать байты нельзя.
            args = [.. args, "/deterministic+"];
            // Анализаторы занимают большую часть времени, а патчи их не касаются: они работают в каждом четвёртом прогоне.
            // Генераторы работают всегда.
            if (job.Number % 4 != 0 && command.Project != "analyzers")
                args = [.. args, "/skipanalyzers+"];

            var expected = stock.Run(command, args, output);
            var verdict = "same";
            var detail = "";
            foreach (var compiler in others)
            {
                var actual = compiler.Run(command, args, output);
                var differences = expected.Differences(actual);
                if (differences.Count == 0)
                    continue;
                // Проверка тел идёт параллельно, и предупреждения одного места csc выводит в случайном порядке.
                if (_number >= 0)
                    Keep(job, command, args, added, expected, actual, compiler, stock, output);
                if (differences is [Result.Order])
                {
                    if (verdict == "same")
                        verdict = "order";
                    detail += $"{compiler.Variant}: {Result.Order}; ";
                    continue;
                }
                // Если стоковый csc на этой команде уже не повторил сам себя, выяснять это снова незачем.
                if (_unstable.ContainsKey(command))
                {
                    if (verdict != "diff")
                        verdict = "unstable";
                    detail += $"{compiler.Variant}: {string.Join(", ", differences)}; ";
                    continue;
                }
                // Стоковый csc тоже бывает нестабилен: генератор выводит код в порядке хешей, анализаторы соревнуются между собой,
                // сервер держит загруженной другую версию генератора. Хеши строк меняются только с процессом, поэтому каждый
                // повтор идёт в новом процессе, без сервера.
                var stable = true;
                for (var i = 0; i < 20 && stable; i++)
                    stable = expected.Differences(fresh.Run(command, args, output)) is [] or [Result.Order];
                if (stable)
                {
                    verdict = "diff";
                }
                else
                {
                    // Сток не повторяет сам себя. Совпадением считается общий результат среди запусков в новых процессах.
                    // Если же и новые процессы стокового все разные, общего результата не будет.
                    var stocks = Enumerable.Range(0, 3).Select(_ => fresh.Run(command, args, output)).ToArray();
                    var varied = stocks[0].Differences(stocks[1]).Count > 0 && stocks[1].Differences(stocks[2]).Count > 0;
                    var direct = new Compiler(work, sdk, compiler.Variant, server: false);
                    if (!varied && Enumerable.Range(0, 3).Any(_ => direct.Run(command, args, output) is var again && stocks.Any(s => s.Differences(again) is [] or [Result.Order])))
                        continue;
                    if (varied && job.Original)
                        _unstable[command] = true;
                    if (verdict != "diff")
                        verdict = "unstable";
                }
                detail += $"{compiler.Variant}: {string.Join(", ", differences)}; ";
                Keep(job, command, args, added, expected, actual, compiler, stock, output);
            }
            return
            [
                job.Number.ToString(), command.Project, command.Name, verdict, expected.ExitCode.ToString(),
                expected.Files.Count.ToString(), Clean(description), Clean(detail), expected.Seconds.ToString("0.00"),
                expected.Output.Split('\n').Count(l => l.Length > 0).ToString(),
            ];
        }
        finally
        {
            foreach (var file in added)
                File.Delete(file);
        }

        static string Clean(string text) => text.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
    }

    /// <summary>Испорченный файл лежит рядом с исходным, чтобы на него действовали те же .editorconfig.</summary>
    private static void EditSources(CscCommand command, string[] args, int slot, Random random, List<string> added, List<string> descriptions)
    {
        var intermediate = Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar;
        var sources = Enumerable.Range(0, args.Length)
            .Where(i => args[i].Trim('"').EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !args[i].Contains(':') && File.Exists(command.FullPath(args[i])))
            .Where(i => !command.FullPath(args[i]).Contains(intermediate)).ToArray();
        for (var count = Math.Min(sources.Length, random.Next(4) == 0 ? 3 : 1); count > 0; count--)
        {
            var index = sources[random.Next(sources.Length)];
            var original = command.FullPath(args[index]);
            if (added.Contains(original))
                continue;
            var (text, description) = Mutator.Edit(File.ReadAllText(original), random);
            var copy = Path.Combine(Path.GetDirectoryName(original)!, $"{Path.GetFileNameWithoutExtension(original)}.sfah{slot}.cs");
            File.WriteAllText(copy, text);
            added.Add(copy);
            args[index] = $"\"{copy}\"";
            descriptions.Add($"{Path.GetFileName(original)}: {description}");
        }
    }

    /// <summary>Сохраняет расхождение целиком: аргументы, испорченные файлы и оба результата.</summary>
    private void Keep(Job job, CscCommand command, string[] args, List<string> added, Result expected, Result actual, Compiler compiler, Compiler stock, string output)
    {
        var target = Path.Combine(work, "diffs", $"{sdk}-{_seed}-{job.Number}");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "cwd"), command.Directory);
        File.WriteAllLines(Path.Combine(target, "args.rsp"), args);
        foreach (var file in added)
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        File.WriteAllText(Path.Combine(target, "stock.txt"), expected.Output, Encoding.UTF8);
        File.WriteAllText(Path.Combine(target, compiler.Variant + ".txt"), actual.Output, Encoding.UTF8);
        foreach (var one in new[] { stock, compiler })
        {
            one.Run(command, args, output);
            var copy = Path.Combine(target, one.Variant);
            if (Directory.Exists(copy))
                Directory.Delete(copy, recursive: true);
            Directory.Move(output, copy);
        }
    }

    private int Summarize(List<string[]> lines)
    {
        var different = lines.Count(l => l[3] == "diff");
        Console.WriteLine($"""
            {sdk}: прогонов {lines.Count}, варианты {string.Join(", ", _variants)}
              совпали: {lines.Count(l => l[3] == "same")}
              совпали, кроме порядка строк вывода: {lines.Count(l => l[3] == "order")}
              различаются: {different}
              нестабилен сам стоковый csc: {lines.Count(l => l[3] == "unstable")}
              из них без правок: {lines.Count(l => l[6] == "без правок")}, с правками: {lines.Count(l => l[6] != "без правок")}
              csc завершился успешно: {lines.Count(l => l[4] == "0")}, с ошибками: {lines.Count(l => l[4] != "0")}
            """);
        return different == 0 ? 0 : 1;
    }
}
