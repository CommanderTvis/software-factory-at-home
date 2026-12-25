namespace Sfah.Worker;

/// <summary>
/// Места для одновременных компиляций. Демон делит между worktree запросы, а здесь делятся проекты внутри них:
/// иначе проверка одного файла ждала бы всех проектов, которые соседний worktree поставил в очередь раньше.
/// </summary>
internal sealed class Slots(int count)
{
    private sealed class Waiting(string root)
    {
        public string Root => root;
        public SemaphoreSlim Granted { get; } = new(0);
    }

    private readonly Lock _guard = new();
    private readonly LinkedList<Waiting> _waiting = new();
    private readonly Dictionary<string, int> _running = new(StringComparer.Ordinal);

    /// <summary>Когда worktree последний раз получил место, по счётчику выдач.</summary>
    private readonly Dictionary<string, long> _served = new(StringComparer.Ordinal);

    private int _free = count;
    private long _grants;

    /// <exception cref="OperationCanceledException">Запрос отменён, пока ждал. Место не занято.</exception>
    public void Enter(string root, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var waiting = new Waiting(root);
        lock (_guard)
        {
            _waiting.AddLast(waiting);
            Grant();
        }
        try
        {
            waiting.Granted.Wait(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            bool granted;
            lock (_guard)
                granted = !_waiting.Remove(waiting);
            // Место могли выдать в тот же момент, когда запрос отменили.
            if (granted)
                Leave(root);
            throw;
        }
    }

    public void Leave(string root)
    {
        lock (_guard)
        {
            _free++;
            if (--_running[root] == 0)
                _running.Remove(root);
            Grant();
        }
    }

    /// <summary>Следующим идёт worktree, у которого занято меньше мест, а среди равных тот, кто не получал их дольше.</summary>
    private void Grant()
    {
        while (_free > 0 && _waiting.Count > 0)
        {
            var next = _waiting.MinBy(w => (_running.GetValueOrDefault(w.Root), _served.GetValueOrDefault(w.Root)))!;
            _waiting.Remove(next);
            _free--;
            _running[next.Root] = _running.GetValueOrDefault(next.Root) + 1;
            _served[next.Root] = ++_grants;
            next.Granted.Release();
            // Счётчики нужны, только пока кто-то ждёт. Воркер живёт долго, а worktree приходят и уходят.
            if (_waiting.Count == 0)
                _served.Clear();
        }
    }
}
