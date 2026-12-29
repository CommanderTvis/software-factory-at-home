namespace Sfah.Worker.Engine;

/// <summary>
/// Очередь к одному worktree. Собирает его кто-то один, а брать из него готовое могут многие сразу: когда рядом появляются десять новых
/// worktree, источник у всех один. Замок принадлежит потоку, а сборка от начала до конца идёт в одном.
/// </summary>
internal sealed class RootGate
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(100);

    private readonly ReaderWriterLockSlim _lock = new();

    public void Enter(CancellationToken cancellationToken)
    {
        while (!_lock.TryEnterWriteLock(Step))
            cancellationToken.ThrowIfCancellationRequested();
    }

    public void Exit() => _lock.ExitWriteLock();

    /// <summary>Работа с готовыми результатами, пока их никто не меняет. false: их всё это время меняли.</summary>
    public bool TryRead(TimeSpan patience, Action work)
    {
        if (!_lock.TryEnterReadLock(patience))
            return false;
        try
        {
            work();
            return true;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }
}
