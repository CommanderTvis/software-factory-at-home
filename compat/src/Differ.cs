using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

/// <summary>
/// Сравнивает варианты компилятора со стоковым на настоящих командных строках. Сначала каждая команда проекта,
/// затем случайные правки. Пути входов и выходов у всех вариантов одни и те же, поэтому результаты обязаны совпасть до байта.
/// </summary>
internal sealed class Differ(string sdk, string[] variants)
{
    public const string Header = "sdk\tnumber\tproject\tcommand\tverdict\texit\tfiles\tcovers\tedit\tdetail\tok";
    public const string Unedited = "none";
    private const int Jobs = 3;

    private readonly ConcurrentDictionary<CscCommand, bool> _unstable = new();
    private readonly ConcurrentDictionary<string, bool> _suppressors = new();

    private sealed record Job(int Number, CscCommand Command, bool Original);

    /// <summary>Недостающие прогоны: готовые строки прерванного запуска не повторяются.</summary>
    public void Run(int runs, Row[] known, StreamWriter rows)
    {
        var (jobs, originals) = Plan(runs);
        foreach (var row in known.Where(r => r["verdict"] == "unstable" && r["edit"] == Unedited))
            _unstable[jobs[(int)row.Number("number")].Command] = true;
        var done = known.Select(r => (int)r.Number("number")).ToHashSet();
        Console.WriteLine($"{sdk}: прогонов {jobs.Count}, без правок {originals}, готово раньше {done.Count}");
        var finished = done.Count;
        Execute(jobs.Where(job => !done.Contains(job.Number)), row =>
        {
            rows.WriteLine(row);
            if (Interlocked.Increment(ref finished) % 100 == 0)
                Console.WriteLine($"{DateTime.Now:HH:mm} {sdk}: {finished}/{jobs.Count}");
            return true;
        });
    }

    /// <summary>
    /// Ищет намеренную ошибку до первого различия. Прогоны идут с конца, то есть с правок:
    /// ошибка, которую видно только на неверном коде, на прогонах без правок не нашлась бы.
    /// </summary>
    public void Find(int runs, StreamWriter rows)
    {
        var (count, found) = (0, "");
        Execute(Plan(runs).Jobs.AsEnumerable().Reverse(), row =>
        {
            if (found.Length > 0)
                return false;
            count++;
            if (row.Split('\t')[4] == "diff")
                found = row;
            return found.Length == 0;
        });
        var cells = found.Split('\t');
        rows.WriteLine(found.Length > 0 ? Row.Join(sdk, variants[0], count, cells[2], cells[3], cells[8], cells[9], 1) : Row.Join(sdk, variants[0], count, "", "", "", "", 0));
    }

    private (List<Job> Jobs, int Originals) Plan(int runs)
    {
        var commands = CscCommand.Load(sdk);
        // Без правок от каждого проекта берётся не больше 40 команд вразбивку: у больших проектов сотни похожих маленьких сборок.
        var originals = commands.GroupBy(c => c.Project).Select(g => g.ToArray())
            .SelectMany(g => Enumerable.Range(0, Math.Min(g.Length, 40)).Select(i => g[i * g.Length / Math.Min(g.Length, 40)])).ToList();
        return ([.. Enumerable.Range(0, Math.Max(runs, originals.Count))
            .Select(i => new Job(i, i < originals.Count ? originals[i] : commands[Seeded(i).Next(commands.Count)], i < originals.Count))], originals.Count);
    }

    private Random Seeded(int number) => new(unchecked((1_000_003 + number) * 31 + sdk.Sum(c => c)));

    /// <summary>Выполняет прогоны на одних и тех же серверах, пока <paramref name="report"/> не вернёт false.</summary>
    private void Execute(IEnumerable<Job> jobs, Func<string, bool> report)
    {
        // Два сравнения сразу писали бы в одни и те же папки и портили бы друг другу результаты.
        Directory.CreateDirectory(Work.At("run"));
        using var guard = new FileStream(Work.At("run", "diff.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var stock = new Compiler(sdk, "stock", server: true);
        var others = variants.Select(v => new Compiler(sdk, v, server: true)).ToArray();
        try
        {
            var slots = new ConcurrentBag<int>(Enumerable.Range(0, Jobs));
            Parallel.ForEach(Partitioner.Create(jobs, EnumerablePartitionerOptions.NoBuffering), new ParallelOptions { MaxDegreeOfParallelism = Jobs }, (job, state) =>
            {
                slots.TryTake(out var slot);
                var row = Execute(job, slot, stock, others);
                slots.Add(slot);
                lock (slots)
                {
                    if (!report(row))
                        state.Stop();
                }
            });
            // Без сервера csc молча собирает сам. Это тоже сравнение, но упавший сервер — уже различие.
            if (others.Append(stock).FirstOrDefault(c => !c.IsAlive) is { } dead)
                throw new Refusal($"{sdk}: сервер {dead.Variant} завершился раньше времени");
        }
        finally
        {
            foreach (var compiler in others)
                compiler.Dispose();
        }
    }

    private string Execute(Job job, int slot, Compiler stock, Compiler[] others)
    {
        var random = Seeded(job.Number);
        random.Next();
        var output = Path.Combine(Directory.CreateDirectory(Work.At("run", $"{sdk}-{slot}")).FullName, "out");
        var command = job.Command;
        var args = command.WriteTo(output);
        var added = new List<string>();
        var edits = new List<string>();
        try
        {
            if (!job.Original)
            {
                var source = random.Next(6) != 0;
                if (!source || random.Next(5) == 0)
                {
                    (args, var changed) = Mutator.EditOptions(command, args, random);
                    edits.Add(changed);
                }
                if (source)
                    EditSources(command, args, slot, random, added, edits);
            }

            // Без этого ключа в сборку попадают время и случайный MVID, и сравнивать байты нельзя.
            args = [.. args, "/deterministic+"];
            // Анализаторы занимают большую часть времени, а код проверяют те же самые: они работают в каждом четвёртом прогоне.
            // Без них остаются генераторы и подавители предупреждений, этот режим меняет 0004.
            var skipped = job.Number % 4 != 0 && command.Project != "analyzers";
            if (skipped)
                args = [.. args, "/skipanalyzers+"];

            var expected = stock.Run(command, args, output);
            var covers = new List<string>();
            if (skipped && command.Args.Any(HasSuppressor))
                covers.Add("only suppressors");
            // Программа для .NET Core тоже пишется с манифестом, хотя и называется .dll.
            var program = args.LastOrDefault(a => CscCommand.Option(a, "target") is not null)?.EndsWith("exe") == true;
            if (program && expected.ExitCode == 0 && !args.Any(a => new[] { "win32manifest", "win32res" }.Any(o => CscCommand.Option(a, o) is not null) || a.EndsWith("nowin32manifest")))
                covers.Add("default manifest");

            var (verdict, detail) = ("same", new List<string>());
            foreach (var compiler in others)
            {
                var actual = compiler.Run(command, args, output);
                var differences = expected.Differences(actual);
                var one = Judge(job, args, expected, differences, compiler.Variant, output);
                if (one == "same")
                    continue;
                detail.Add($"{compiler.Variant}: {string.Join(", ", differences)}");
                if (one is "diff" or "unstable")
                    Keep(job, args, added, expected, actual, compiler, stock, output);
                if (Array.IndexOf(Verdicts, one) > Array.IndexOf(Verdicts, verdict))
                    verdict = one;
            }
            return Row.Join(sdk, job.Number, command.Project, command.Name, verdict, expected.ExitCode, expected.Files.Count, string.Join(", ", covers),
                job.Original ? Unedited : string.Join("; ", edits), string.Join("; ", detail), verdict == "diff" ? 0 : 1);
        }
        finally
        {
            foreach (var file in added)
                File.Delete(file);
        }
    }

    /// <summary>От лучшего к худшему.</summary>
    private static readonly string[] Verdicts = ["same", "order", "unstable", "diff"];

    private string Judge(Job job, string[] args, Result expected, List<string> differences, string variant, string output)
    {
        // Проверка тел идёт параллельно, и предупреждения одного места csc выводит в случайном порядке.
        if (differences is [] or [Result.Order])
            return differences.Count == 0 ? "same" : "order";
        // Если стоковый csc на этой команде уже не повторил сам себя, выяснять это снова незачем.
        if (_unstable.ContainsKey(job.Command))
            return "unstable";
        // Стоковый csc тоже бывает нестабилен: генератор выводит код в порядке хешей, анализаторы соревнуются между собой,
        // сервер держит загруженной другую версию генератора. Хеши строк меняются только с процессом, поэтому каждый
        // повтор идёт в новом процессе, без сервера.
        using var fresh = new Compiler(sdk, "stock", server: false);
        Result Again(Compiler compiler) => compiler.Run(job.Command, args, output);
        if (Enumerable.Range(0, 20).All(_ => expected.IsLike(Again(fresh))))
            return "diff";
        // Сток не повторяет сам себя. Совпадением считается общий результат среди запусков в новых процессах.
        // Если же и новые процессы стокового все разные, общего результата не будет.
        var stocks = Enumerable.Range(0, 3).Select(_ => Again(fresh)).ToArray();
        var varied = stocks[0].Differences(stocks[1]).Count > 0 && stocks[1].Differences(stocks[2]).Count > 0;
        using var direct = new Compiler(sdk, variant, server: false);
        if (!varied && Enumerable.Range(0, 3).Any(_ => Again(direct) is var again && stocks.Any(again.IsLike)))
            return "same";
        if (varied && job.Original)
            _unstable[job.Command] = true;
        return "unstable";
    }

    /// <summary>Есть ли в сборке анализаторов подавитель предупреждений: он остаётся и с /skipanalyzers.</summary>
    private bool HasSuppressor(string arg) => (CscCommand.Option(arg, "analyzer") ?? CscCommand.Option(arg, "a")) is { } path && _suppressors.GetOrAdd(path, _ =>
    {
        if (!File.Exists(path))
            return false;
        using var image = new PEReader(File.OpenRead(path));
        if (!image.HasMetadata)
            return false;
        var reader = image.GetMetadataReader();
        return reader.TypeReferences.Any(t => reader.GetString(reader.GetTypeReference(t).Name) == "DiagnosticSuppressor");
    });

    /// <summary>Испорченный файл лежит рядом с исходным, чтобы на него действовали те же .editorconfig.</summary>
    private static void EditSources(CscCommand command, string[] args, int slot, Random random, List<string> added, List<string> edits)
    {
        var sources = Enumerable.Range(0, args.Length)
            .Where(i => args[i].Trim('"').EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !args[i].Contains(':') && File.Exists(command.FullPath(args[i])))
            .Where(i => !command.FullPath(args[i]).Contains("/obj/")).ToArray();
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
            edits.Add($"{Path.GetFileName(original)}: {description}");
        }
    }

    /// <summary>Сохраняет расхождение целиком: аргументы, испорченные файлы и оба результата.</summary>
    private void Keep(Job job, string[] args, List<string> added, Result expected, Result actual, Compiler compiler, Compiler stock, string output)
    {
        var target = Directory.CreateDirectory(Work.At("diffs", $"{sdk}-{job.Number}-{compiler.Variant}")).FullName;
        File.WriteAllText(Path.Combine(target, "cwd"), job.Command.Directory);
        File.WriteAllText(Path.Combine(target, "output"), output);
        File.WriteAllLines(Path.Combine(target, "args.rsp"), args);
        foreach (var file in added)
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        foreach (var (one, result) in new[] { (stock, expected), (compiler, actual) })
        {
            File.WriteAllText(Path.Combine(target, one.Variant + ".txt"), result.Output);
            one.Run(job.Command, args, output);
            Host.Delete(Path.Combine(target, one.Variant));
            Directory.Move(output, Path.Combine(target, one.Variant));
        }
    }
}
