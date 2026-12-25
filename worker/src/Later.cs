namespace Sfah.Worker;

/// <summary>
/// Работа, которую ответ не ждёт: ссылочная сборка, нужная только будущим проверкам, и записи на диск. Идёт на одном потоке и только
/// пока воркер ничего не проверяет. Потерять её при остановке не страшно: следующая проверка посчитает всё сама.
/// </summary>
/// <param name="run">Выполняет работу на потоке с большим стеком.</param>
internal sealed class Later(Action<Action> run)
{
    /// <summary>Столько работа уступает проверкам. Она держит память проекта, поэтому ждать без конца не может.</summary>
    private const int PatienceMilliseconds = 10_000;

    private readonly Lock _guard = new();
    private readonly Queue<(Action Work, long Added)> _pending = new();
    private readonly Dictionary<string, Lazy<bool>> _named = new(StringComparer.Ordinal);
    private int _active;
    private bool _isRunning;
    private Timer? _timer;

    /// <summary>Идёт проверка. Начатая работа закончится, а новая подождёт.</summary>
    public Pause Begin()
    {
        lock (_guard)
            _active++;
        return new Pause(this);
    }

    public readonly struct Pause(Later owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._guard)
            {
                owner._active--;
                owner.Start();
            }
        }
    }

    /// <param name="name">Под этим именем работу может потребовать <see cref="Finish"/>.</param>
    public void Add(Action work, string? name = null)
    {
        lock (_guard)
        {
            if (name is not null)
            {
                var action = work;
                var once = new Lazy<bool>(() =>
                {
                    run(action);
                    return true;
                });
                _named[name] = once;
                work = () => Complete(name, once);
            }
            _pending.Enqueue((work, Environment.TickCount64));
            Start();
        }
    }

    /// <summary>Работа понадобилась раньше, чем до неё дошла очередь: доделывает её сейчас. false, если такой нет.</summary>
    public bool Finish(string name)
    {
        Lazy<bool>? once;
        lock (_guard)
        {
            if (!_named.TryGetValue(name, out once))
                return false;
        }
        try
        {
            Complete(name, once);
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return false;
        }
    }

    private void Complete(string name, Lazy<bool> once)
    {
        try
        {
            _ = once.Value;
        }
        finally
        {
            lock (_guard)
            {
                if (_named.TryGetValue(name, out var current) && current == once)
                    _named.Remove(name);
            }
        }
    }

    /// <summary>Воркеру не хватает памяти: ждущая работа её держит, а сделать её можно и заново.</summary>
    public void Clear()
    {
        lock (_guard)
        {
            _pending.Clear();
            _named.Clear();
        }
    }

    private void Start()
    {
        if (_isRunning || _pending.Count == 0)
            return;
        var waited = Environment.TickCount64 - _pending.Peek().Added;
        if (_active > 0 && waited < PatienceMilliseconds)
        {
            _timer ??= new Timer(_ =>
            {
                lock (_guard)
                {
                    _timer?.Dispose();
                    _timer = null;
                    Start();
                }
            }, null, PatienceMilliseconds - waited, Timeout.Infinite);
            return;
        }
        _isRunning = true;
        var work = _pending.Dequeue().Work;
        new Thread(() =>
        {
            try
            {
                run(work);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"работа после ответа не удалась: {e}");
            }
            lock (_guard)
            {
                _isRunning = false;
                Start();
            }
        }) { IsBackground = true, Name = "later" }.Start();
    }
}
