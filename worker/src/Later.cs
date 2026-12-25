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

    public void Add(Action work)
    {
        lock (_guard)
        {
            _pending.Enqueue((work, Environment.TickCount64));
            Start();
        }
    }

    /// <summary>Воркеру не хватает памяти: ждущая работа её держит, а сделать её можно и заново.</summary>
    public void Clear()
    {
        lock (_guard)
            _pending.Clear();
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
