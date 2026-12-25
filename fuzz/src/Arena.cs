namespace Sfah.Fuzz;

/// <summary>Проверяемая сторона: настоящие git worktree одного репозитория и один sfah с общим кэшем на всех.</summary>
internal sealed class Arena : IDisposable
{
    private readonly string directory;
    private readonly Sfah sfah;
    private readonly string[] roots;

    public Arena(Settings settings, string directory, State start, IReadOnlyDictionary<string, byte[]> binary, IEnumerable<int> trees)
    {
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
        sfah = new Sfah(settings, Path.Combine(directory, "home"), parallel: 2);
    }

    /// <summary>Выполняет шаги одновременно, каждый в своём worktree, и возвращает ответы sfah в том же порядке.</summary>
    public Outcome[] Run(IReadOnlyList<Step> round)
    {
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
        Tool.Delete(directory);
    }
}
