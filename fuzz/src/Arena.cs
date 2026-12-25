namespace Sfah.Fuzz;

/// <summary>Проверяемая сторона: настоящие git worktree одного репозитория и один sfah с общим кэшем на всех.</summary>
internal sealed class Arena : IDisposable
{
    private readonly string directory;
    private readonly Sfah sfah;
    private readonly string[] roots;
    private readonly string? plans;
    private readonly string target;

    /// <param name="plans">
    /// Папка с планами проектов от прошлых запусков. Sfah находит план по содержимому проектных файлов и списку файлов,
    /// и готовый план избавляет от запуска MSBuild. Всё остальное в кэше начинается с пустого места.
    /// </param>
    public Arena(Settings settings, string directory, State start, IReadOnlyDictionary<string, byte[]> binary, IEnumerable<int> trees, string? plans = null)
    {
        this.plans = plans;
        target = settings.Target;
        this.directory = directory;
        Tool.Delete(directory);
        var origin = Path.Combine(directory, "origin");
        State.Write(origin, start, binary);
        Tool.Git(origin, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(origin, ".git/info/exclude"), "bin/\nobj/\n");
        Tool.Git(origin, "add", "-A", "-f", ".");
        Tool.Git(origin, "commit", "-q", "--allow-empty", "-m", "начало");
        var used = trees.ToHashSet();
        roots = [.. Enumerable.Range(0, used.Max() + 1).Select(tree => Path.Combine(directory, "tree" + tree))];
        foreach (var tree in used)
            Tool.Git(origin, "worktree", "add", "-q", "--detach", roots[tree]);
        if (plans is not null)
            CopyPlans(plans, Home);
        sfah = new Sfah(settings, Home, parallel: null, shortLived: plans is not null, settings.SelfCheck);
    }

    private string Home => Path.Combine(directory, "home");

    private static void CopyPlans(string from, string to)
    {
        foreach (var name in new[] { "cache/plans", "cache/sdk" })
        {
            if (!Directory.Exists(Path.Combine(from, name)))
                continue;
            Directory.CreateDirectory(Path.Combine(to, name));
            foreach (var file in Directory.GetFiles(Path.Combine(from, name)))
            {
                var target = Path.Combine(to, name, Path.GetFileName(file));
                if (File.Exists(target))
                    continue;
                // Рядом тем же заняты другие запуски: файл появляется сразу целиком.
                var partial = $"{target}.{Guid.NewGuid():N}";
                File.Copy(file, partial);
                File.Move(partial, target, overwrite: true);
            }
        }
    }

    /// <summary>Выполняет шаги одновременно, каждый в своём worktree, и возвращает ответы sfah в том же порядке.</summary>
    public Outcome[] Run(IReadOnlyList<Step> round)
    {
        if (round.Select(step => step.RestartMs).FirstOrDefault(pause => pause is not null) is { } pause)
        {
            // Воркер пишет корни на диск после ответа, и остановка застаёт его где угодно, в том числе посередине записи.
            Thread.Sleep(pause);
            sfah.Stop();
        }
        var answers = new Outcome[round.Count];
        OnThreads(round.Count, i => answers[i] = Run(round[i]));
        return answers;
    }

    private Outcome Run(Step step)
    {
        var root = roots[step.Tree];
        if (step.RaceMs > 0)
        {
            // Агент правит файл, пока идёт прошлая проверка. Её ответ ни о чём не говорит, но испортить кэш она не должна.
            var started = Task.Factory.StartNew(() => sfah.Check(root, full: false), TaskCreationOptions.LongRunning);
            Thread.Sleep(step.RaceMs);
            State.Write(root, step.Writes);
            started.Wait();
        }
        else
        {
            State.Write(root, step.Writes);
        }
        if (step.Commit)
        {
            Tool.Git(root, "add", "-A");
            Tool.Git(root, "commit", "-q", "--allow-empty", "-m", step.Kind);
        }
        // Сборка идёт стоковым csc. Код с ошибками тоже собирается: агент узнаёт об ошибках и так.
        if (step.Build)
            Tool.Run("dotnet", root, StockBuild.Arguments(target), sfah.Environment, seconds: 300);
        return sfah.Check(root, full: false);
    }

    /// <summary>Потоки пула здесь не годятся: каждый ждёт внешний процесс, и пул добавлял бы их по одному.</summary>
    public static void OnThreads(int count, Action<int> work)
    {
        var tasks = Enumerable.Range(0, count).Select(i => Task.Factory.StartNew(() => work(i), TaskCreationOptions.LongRunning)).ToArray();
        Task.WaitAll(tasks);
    }

    public void Dispose()
    {
        sfah.Dispose();
        if (plans is not null)
            CopyPlans(Home, plans);
        Tool.Delete(directory);
    }
}
