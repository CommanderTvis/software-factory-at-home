/// <summary>Серия случайных правок в двух worktree сразу, с оборванными сборками между ними.</summary>
internal static class Series
{
    private sealed class Tree(string root, int seed)
    {
        public string Root { get; } = root;
        public Random Random { get; } = new(seed);
        public Edits Edits { get; } = new(root, new Random(seed * 31));
        public List<string> History { get; } = [];
        public int Built { get; set; }
        public int Quick { get; set; }
        public int Targets { get; set; }
        public int Refused { get; set; }
        public int Compared { get; set; }
        public int Interrupted { get; set; }
        public double Seconds { get; set; }

        /// <summary>Удаляет результаты: то же, что новый worktree с этими правками.</summary>
        public void Clean()
        {
            foreach (var folder in Directory.GetDirectories(Root, "*", SearchOption.AllDirectories).Where(path => Path.GetFileName(path) is "bin" or "obj" or "plugins" && Directory.Exists(path)))
                if (Directory.Exists(folder))
                    Host.Delete(folder);
        }
    }

    /// <summary>
    /// Все серии и все нарочные ошибки на каждом SDK. Итог — таблицы с паспортом. Неудачная серия тоже попадает в таблицу, со своей
    /// разницей в столбце wrong, а команда в конце всё равно падает: таблица говорит правду, а прогон не считается пройденным.
    /// </summary>
    public static void All(string[] versions, int seeds, int steps)
    {
        var rows = new List<object[]>();
        var faults = new List<object[]>();
        var problems = new List<string>();
        // Две серии сразу: одна не занимает всех ядер, а больше не помещается в память.
        Parallel.ForEach(versions.SelectMany(_ => Enumerable.Range(1, seeds), (sdk, seed) => (sdk, seed)), new ParallelOptions { MaxDegreeOfParallelism = 2 }, one =>
        {
            var (found, problem) = Collect(one.sdk, one.seed, steps, 1, isHard: one.seed % 2 == 0);
            lock (rows)
            {
                rows.AddRange(found);
                if (problem is not null)
                    problems.Add($"{one.sdk}, seed {one.seed}:\n{problem}");
            }
        });
        foreach (var sdk in versions)
        {
            var (found, missed) = Planted(sdk);
            faults.AddRange(found);
            if (missed is not null)
                problems.Add($"{sdk}, planted faults:\n{missed}");
        }
        string[] files = [Host.At("engine/data/series.tsv"), Host.At("engine/data/faults.tsv")];
        Table.Write(files[0], ["sdk", "kind", "seed", "worktree", "builds", "without_targets", "with_targets", "refused", "compared", "interrupted", "wrong"], rows.OrderBy(row => (string)row[0], StringComparer.Ordinal).ThenBy(row => (int)row[2]).ThenBy(row => (string)row[3], StringComparer.Ordinal));
        Table.Write(files[1], ["sdk", "fault", "edit", "planted", "found"], faults);
        Provenance.Write(files, $"mise run engine:proof -- all --seeds {seeds} --steps {steps}", [], [("sdks", string.Join(", ", versions))], ["src", "worker", "roslyn", "engine/host", "engine/trace", "engine/proof"]);
        if (problems.Count > 0)
            throw new Refusal(string.Join("\n\n", problems));
    }

    public static List<object[]> Run(string sdk, int seed, int steps, int each, bool isHard)
    {
        var (rows, problem) = Collect(sdk, seed, steps, each, isHard);
        if (problem is not null)
            throw new Refusal(problem);
        return rows;
    }

    /// <summary>Одна серия. Строки по каждому worktree; problem: первая разница или отказ, null — всё совпало.</summary>
    private static (List<object[]> Rows, string? Problem) Collect(string sdk, int seed, int steps, int each, bool isHard)
    {
        var name = $"{(isHard ? "hard" : "plain")}-{sdk}-{seed}";
        var trees = Prepare(name, sdk, seed, isHard, out var unstable);
        using var engine = new Engine(Host.At($"artifacts/proof/{name}/home"));
        var problems = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var started = new ManualResetEventSlim();
        Parallel.ForEach(trees, tree =>
        {
            for (var step = 0; step <= steps && problems.IsEmpty; step++)
            {
                // Второй worktree впервые собирается, когда первый уже собран, и уже отличается от него.
                if (step == 0 && tree != trees[0])
                {
                    started.Wait();
                    for (var left = tree.Random.Next(3); left > 0; left--)
                        tree.History.Add($"{step}: {tree.Edits.Next()}");
                }
                if (step > 0)
                {
                    // Иногда правок несколько: так выглядит переключение ветки.
                    for (var left = tree.Random.Next(4) == 0 ? 4 : 1; left > 0; left--)
                        tree.History.Add($"{step}: {tree.Edits.Next()}");
                }
                var isNew = step == 0 || tree.Random.Next(8) == 0;
                if (step > 0 && isNew)
                {
                    tree.Clean();
                    tree.History.Add($"{step}: a new worktree");
                }
                if (tree.Random.Next(5) == 0)
                {
                    tree.Interrupted++;
                    tree.History.Add($"{step}: {engine.Interrupt(Path.Combine(tree.Root, Zoo.Solution), tree.Random)}");
                    if (tree.Random.Next(2) == 0)
                        tree.History.Add($"{step}: {tree.Edits.Next()}");
                }
                if (Check(engine, tree, unstable, compare: step % each == 0, isNew) is { } problem)
                    problems.Add($"{tree.Root}\n{problem}\nправки:\n  {string.Join("\n  ", tree.History)}");
                if (tree == trees[0])
                    started.Set();
            }
        });
        File.WriteAllLines(Host.At($"artifacts/proof/{name}/history.txt"), trees.SelectMany(tree => tree.History.Prepend(tree.Root)));
        foreach (var tree in trees)
            Console.WriteLine($"{name}/{Path.GetFileName(tree.Root)}: сборок {tree.Built}, из них без целей {tree.Quick}, с целями {tree.Targets}, отказов {tree.Refused}; сравнений {tree.Compared}; {tree.Seconds / Math.Max(1, tree.Built):0.00} с на сборку");
        Console.WriteLine($"{name}: {engine.Kind()}");
        var problem = problems.IsEmpty ? null : string.Join("\n\n", problems);
        if (problem is not null)
            File.WriteAllText(Host.At($"artifacts/proof/{name}/problem.txt"), problem);
        var rows = trees.Select(tree => new object[] { sdk, isHard ? "hard" : "plain", seed, Path.GetFileName(tree.Root), tree.Built, tree.Quick, tree.Targets, tree.Refused, tree.Compared, tree.Interrupted, problem is null ? 0 : 1 }).ToList();
        if (problem is not null)
            return (rows, problem);
        // Удачная серия больше не нужна, а места занимает много. Неудачная остаётся для разбора.
        foreach (var folder in new[] { "home", "a", "b" })
            Host.Delete(Host.At($"artifacts/proof/{name}/{folder}"));
        return (rows, null);
    }

    private static Tree[] Prepare(string name, string sdk, int seed, bool isHard, out HashSet<string> unstable)
    {
        var work = Host.At($"artifacts/proof/{name}");
        Host.Delete(work);
        var main = Directory.CreateDirectory(Path.Combine(work, "a")).FullName;
        Zoo.Create(main, sdk, isHard);
        void Git(params string[] arguments) => Probe.Run("git", ["-C", main, "-c", "user.name=proof", "-c", "user.email=proof@localhost", "-c", "commit.gpgsign=false", .. arguments]).Require();
        // Хранилище лежит вне обоих worktree: на время сборки с нуля папка подменяется, и коммит соседа в подменённое хранилище пропал бы.
        Git("init", "-q", "--separate-git-dir", Path.Combine(work, "git"));
        Git("add", "-A");
        Git("commit", "-q", "-m", "zoo");
        var second = Path.Combine(work, "b");
        Git("worktree", "add", "-q", "--detach", second);
        // Файлы, которые и у самого MSBuild в двух сборках с нуля разные, сравнивать не с чем.
        var reference = new Reference(main, Zoo.Solution);
        var none = new HashSet<string>();
        var (first, again) = (reference.Build(none), reference.Build(none));
        if (!first.IsSuccess || !again.IsSuccess)
            throw new Refusal($"стоковая сборка не прошла:\n{first.Text}");
        unstable = [.. first.Files.Where(pair => again.Files.GetValueOrDefault(pair.Key) != pair.Value).Select(pair => Trees.MaskedName(pair.Key))];
        if (unstable.Count > 0)
            Console.WriteLine($"{name}: у стоковой сборки от раза к разу меняются: {string.Join(", ", unstable)}");
        return [new Tree(main, seed), new Tree(second, seed + 1000)];
    }

    /// <summary>Собирает движком и сравнивает с нуля собранным. null: совпало.</summary>
    private static string? Check(Engine engine, Tree tree, IReadOnlySet<string> unstable, bool compare, bool isNew = false)
    {
        var target = Path.Combine(tree.Root, Zoo.Solution);
        // Сборка с нуля подменяет папку worktree. Новый worktree берёт результаты соседа, и тот в это время должен быть на месте.
        var answer = Alone(isNew, () => engine.Build(target));
        tree.History.Add($"   -> {answer.Text.TrimEnd().Split('\n')[^1]}");
        tree.Built++;
        tree.Seconds += answer.Seconds;
        if (answer.Text.Contains("the engine did not build this", StringComparison.Ordinal))
        {
            tree.Refused++;
            return $"движок отказался:\n{answer.Text}";
        }
        if (answer.Text.Contains("ran the targets", StringComparison.Ordinal))
            tree.Targets++;
        else
            tree.Quick++;
        if (!compare)
            return null;
        var (isSuccess, text, files) = Alone(true, () => new Reference(tree.Root, Zoo.Solution).Build(unstable));
        tree.Compared++;
        if (isSuccess != (answer.Code == 0))
            return $"движок {(answer.Code == 0 ? "собрал" : "не собрал")}, а стоковая сборка с нуля {(isSuccess ? "прошла" : "нет")}\n{answer.Text}\n{text}";
        if (!isSuccess)
            return null;
        var differences = Trees.Differences(files, Trees.Read(tree.Root, unstable));
        if (differences.Count > 0)
            return $"результат отличается от сборки с нуля:\n  {string.Join("\n  ", differences.Take(40))}";
        if (tree.Random.Next(6) != 0)
            return null;
        // Стоковая сборка после движка принимает его состояние и ничего в нём не портит.
        tree.History.Add("   -> dotnet build");
        var stock = Reference.Stock(target);
        if (stock.Code != 0)
            return $"стоковая сборка после движка не прошла:\n{stock.Text}";
        differences = Trees.Differences(files, Trees.Read(tree.Root, unstable));
        return differences.Count > 0 ? $"стоковая сборка после движка изменила результат:\n  {string.Join("\n  ", differences.Take(40))}" : null;
    }

    private static T Alone<T>(bool isAlone, Func<T> work)
    {
        if (!isAlone)
            return work();
        lock (s_swap)
            return work();
    }

    private static readonly Lock s_swap = new();

    /// <summary>
    /// Нарочные ошибки движка. С каждой та же правка и то же сравнение обязаны дать разницу, а без ошибки — ни одной.
    /// missed: случаи, где сравнение ошиблось, null — ни одного.
    /// </summary>
    private static (List<object[]> Rows, string? Missed) Planted(string sdk)
    {
        var name = $"faults-{sdk}";
        var root = Prepare(name, sdk, 1, isHard: false, out var unstable)[0].Root;
        var cases = new (string Fault, string Edit, Action<string> Make)[]
        {
            ("import", "version in an imported file", root => File.WriteAllText(Path.Combine(root, "build/Version.props"), $"<Project><PropertyGroup><Version>1.2.{DateTime.Now.Ticks % 60000}</Version></PropertyGroup></Project>\n")),
            ("condition", "no edit", _ => { }),
            ("copy", "method body", root => { var path = Path.Combine(root, "Core/Entity.cs"); File.WriteAllText(path, File.ReadAllText(path).Replace("return \"", $"return \"{DateTime.Now.Ticks} ")); }),
            ("target", "template that a target of the project turns into source", root => File.WriteAllText(Path.Combine(root, "Core/Templates/Greeting.txt"), $"hello {DateTime.Now.Ticks}\n")),
            ("reference", "new public member", root => { var path = Path.Combine(root, "Core/Entity.cs"); File.WriteAllText(path, File.ReadAllText(path).Replace("    public int Id", $"    public int P{DateTime.Now.Ticks} => 1;\n    public int Id")); }),
            ("late", "constant in a library without a reference assembly", root => { var path = Path.Combine(root, "Old/Base.cs"); File.WriteAllText(path, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), @"Size = \d+", $"Size = {DateTime.Now.Ticks % 60000}")); }),
        };
        var missed = new List<string>();
        var rows = new List<object[]>();
        foreach (var (fault, edit, make) in cases)
        {
            foreach (var planted in new[] { null, fault })
            {
                using var engine = new Engine(Host.At($"artifacts/proof/{name}/home-{planted ?? "none"}"), planted);
                var tree = new Tree(root, 1);
                var first = engine.Build(Path.Combine(root, Zoo.Solution), "--fresh");
                make(root);
                var problem = Check(engine, tree, unstable, compare: true);
                var isFound = problem is not null;
                Console.WriteLine($"{(isFound == planted is not null ? "верно" : "НЕВЕРНО")}: {edit}, ошибка {planted ?? "не внесена"}: {(isFound ? "разница есть" : "разницы нет")}; {tree.History[0].Trim()}");
                rows.Add([sdk, fault, edit, planted is null ? "no" : "yes", isFound ? "yes" : "no"]);
                if (isFound != planted is not null)
                    missed.Add($"{edit}, ошибка {planted ?? "не внесена"}\n{problem}\n{first.Text}");
            }
        }
        if (missed.Count > 0)
            return (rows, string.Join("\n\n", missed));
        return (rows, null);
    }

    public static List<object[]> Faults(string sdk)
    {
        var (rows, missed) = Planted(sdk);
        if (missed is not null)
            throw new Refusal(missed);
        return rows;
    }
}
