using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Sfah.Compat;

/// <summary>
/// Сравнивает варианты компилятора со стоковым на настоящих командных строках. Сначала каждая команда как есть,
/// затем случайные правки. Пути входов и выходов у всех вариантов одни и те же, поэтому результаты обязаны совпасть до байта.
/// </summary>
internal sealed class Differ(string work, string sdk, Options options)
{
    private readonly int _runs = options.Get("runs", 1500);
    private readonly int _jobs = options.Get("jobs", 3);
    private readonly int _seed = options.Get("seed", 1);
    private readonly string _only = options.Get("only", "");
    private readonly string[] _variants = options.Get("variants", "patched,traced").Split(',');
    private readonly Lock _guard = new();

    private sealed record Job(int Number, CscCommand Command, bool Original);

    public int Run()
    {
        var commands = CscCommand.Load(work, sdk).Where(c => _only.Length == 0 || c.Project == _only).ToList();
        var results = Path.Combine(work, "results");
        Directory.CreateDirectory(results);
        var table = Path.Combine(results, $"diff-{sdk}-{_seed}.tsv");
        // Прерванный запуск продолжается: строки с готовыми номерами не повторяются.
        var known = File.Exists(table) ? File.ReadLines(table).Select(l => l.Split('\t')).Where(l => l.Length >= 7).ToList() : [];
        var done = known.Select(l => int.Parse(l[0])).ToHashSet();

        var jobs = new List<Job>();
        for (var i = 0; i < Math.Max(_runs, commands.Count); i++)
        {
            var command = i < commands.Count ? commands[i] : commands[new Random(Seed(i)).Next(commands.Count)];
            if (!done.Contains(i))
                jobs.Add(new Job(i, command, i < commands.Count));
        }
        Console.WriteLine($"{sdk}: команд {commands.Count} из {commands.Select(c => c.Project).Distinct().Count()} проектов, прогонов {jobs.Count}, готово раньше {done.Count}");

        using var stock = new Compiler(work, sdk, "stock", server: true);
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
                    var line = Execute(job, slot, stock, others);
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

    private string[] Execute(Job job, int slot, Compiler stock, Compiler[] others)
    {
        var random = new Random(Seed(job.Number));
        random.Next();
        var directory = Path.Combine(work, "run", $"{sdk}-{slot}");
        Directory.CreateDirectory(directory);
        var output = Path.Combine(directory, "out");
        var command = job.Command;
        var args = command.WriteTo(output);
        var added = new List<string>();
        var description = "как есть";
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
                // Сторонние анализаторы занимают большую часть времени, а патчей не касаются: на правках они работают в каждом четвёртом прогоне.
                if (random.Next(4) != 0)
                    args = [.. args, "/skipanalyzers+"];
                description = string.Join("; ", descriptions);
            }

            var expected = stock.Run(command, args, output);
            var verdict = "same";
            var detail = "";
            foreach (var compiler in others)
            {
                var actual = compiler.Run(command, args, output);
                var differences = expected.Differences(actual);
                if (differences.Count == 0)
                    continue;
                // Стоковый компилятор тоже бывает нестабилен, например из-за генератора со временем внутри.
                var repeated = Enumerable.Range(0, 3).Select(_ => stock.Run(command, args, output)).ToArray();
                var unstable = repeated.Any(r => expected.Differences(r).Count > 0);
                verdict = unstable && verdict != "diff" ? "unstable" : "diff";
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
              различаются: {different}
              нестабилен сам стоковый csc: {lines.Count(l => l[3] == "unstable")}
              из них как есть: {lines.Count(l => l[6] == "как есть")}, с правками: {lines.Count(l => l[6] != "как есть")}
              csc завершился успешно: {lines.Count(l => l[4] == "0")}, с ошибками: {lines.Count(l => l[4] != "0")}
            """);
        return different == 0 ? 0 : 1;
    }
}
