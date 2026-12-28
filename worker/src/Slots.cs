namespace Sfah.Worker;

/// <summary>Кто просит начать компиляцию.</summary>
/// <param name="Root">Worktree.</param>
/// <param name="IsCheck">Ответа ждёт агент, а не сборка.</param>
/// <param name="Path">Сколько работы на самом длинном пути от этого проекта до конца запроса.</param>
/// <param name="Files">Сколько у проекта файлов: по ним оценивается память.</param>
internal readonly record struct Turn(string Root, bool IsCheck, long Path, int Files);

/// <summary>
/// Очередь проектов на ядра. Число одновременных компиляций не задано: следующая начинается, пока у воркера есть свободные ядра
/// и память. Сами компиляции делят один пул потоков, поэтому лишняя не замедляет процессор, а только занимает память.
/// Место держит лишь идущая компиляция. Ждать с ним другой проект или MSBuild нельзя, поэтому очередь не блокирует сама себя.
/// </summary>
/// <param name="limit">Жёсткий предел числа компиляций (<c>SFAH_PARALLEL</c>) или 0. При пределе занятость ядер не важна.</param>
/// <param name="hasMemory">Хватит ли памяти ещё на один проект: сколько файлов у него и сколько у всех, кто уже идёт.</param>
internal sealed class Slots(int cores, int limit, Func<int, int, bool> hasMemory)
{
    /// <summary>За такой срок начатая компиляция успевает занять ядра, и раньше измерять её бесполезно.</summary>
    private const int SampleMilliseconds = 25;

    /// <param name="isStarted">Объявления проверены, остались тела. Память проект уже занял.</param>
    private sealed class Waiting(Turn turn, bool isStarted)
    {
        public Turn Turn => turn;
        public bool IsStarted => isStarted;
        public SemaphoreSlim Granted { get; } = new(0);
    }

    private readonly Lock _guard = new();
    private readonly LinkedList<Waiting> _waiting = new();
    private readonly Dictionary<string, int> _running = new(StringComparer.Ordinal);

    /// <summary>Когда worktree последний раз получил место, по счётчику выдач.</summary>
    private readonly Dictionary<string, long> _served = new(StringComparer.Ordinal);

    private int _cores = cores, _outside, _alive, _started, _files, _fresh;
    private long _grants;
    private double _busy;
    private string? _express;
    private Timer? _timer;
    private (long Ticks, TimeSpan Cpu) _sampled = (Environment.TickCount64, Environment.CpuUsage.TotalTime);

    /// <summary>Сколько ядер машины отдано этому воркеру. Остальное у воркеров других SDK.</summary>
    public int Cores
    {
        get => Volatile.Read(ref _cores);
        set
        {
            lock (_guard)
            {
                _cores = Math.Max(1, value);
                Grant();
            }
        }
    }

    /// <summary>Сколько файлов у всех, кто уже начат.</summary>
    public int Weight => Volatile.Read(ref _files);

    /// <summary>Занятые ядра вместе с процессами, которые запустил воркер, и длина очереди.</summary>
    public (double Busy, int Waiting) Load
    {
        get
        {
            lock (_guard)
            {
                Sample();
                return (_busy + _outside, _waiting.Count);
            }
        }
    }

    /// <exception cref="OperationCanceledException">Запрос отменён, пока ждал. Место не занято.</exception>
    public void Enter(Turn turn, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var waiting = new Waiting(turn, isStarted: false);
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
                Leave(turn);
            throw;
        }
    }

    /// <summary>
    /// Пропускает вперёд проекты, которые ещё не начаты: тела этого никто не ждёт, а его объявления открыли дорогу зависимым.
    /// После возврата, в том числе с исключением, место снова занято, и его нужно освободить как обычно.
    /// </summary>
    public void Defer(Turn turn, CancellationToken cancellationToken)
    {
        // При жёстком пределе начатый проект занимает своё место до конца: иначе живых компиляций было бы больше предела.
        if (limit > 0)
            return;
        var waiting = new Waiting(turn, isStarted: true);
        lock (_guard)
        {
            Stop(turn);
            _started++;
            _waiting.AddLast(waiting);
            Grant();
        }
        try
        {
            waiting.Granted.Wait(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            lock (_guard)
            {
                if (_waiting.Contains(waiting))
                    Start(waiting);
            }
            throw;
        }
    }

    public void Leave(Turn turn)
    {
        lock (_guard)
        {
            Stop(turn);
            _files -= turn.Files;
            Grant();
        }
    }

    private void Stop(Turn turn)
    {
        _alive--;
        if (--_running[turn.Root] > 0)
            return;
        _running.Remove(turn.Root);
        if (_express == turn.Root)
            _express = null;
    }

    private void Start(Waiting next)
    {
        _waiting.Remove(next);
        _alive++;
        _fresh++;
        if (next.IsStarted)
            _started--;
        else
            _files += next.Turn.Files;
        _running[next.Turn.Root] = _running.GetValueOrDefault(next.Turn.Root) + 1;
        _served[next.Turn.Root] = ++_grants;
        next.Granted.Release();
    }

    /// <summary>
    /// Ядра для процесса вне воркера: узлов MSBuild. Если рядом идёт другая работа, процесс получает половину, иначе всё.
    /// Он не ждёт места и поэтому никого не блокирует.
    /// </summary>
    public int Lend()
    {
        lock (_guard)
        {
            var share = limit > 0 ? limit : _alive + _waiting.Count == 0 ? _cores : Math.Max(1, _cores / 2);
            _outside += share;
            return share;
        }
    }

    public void Return(int share)
    {
        lock (_guard)
        {
            _outside -= share;
            Grant();
        }
    }

    /// <summary>
    /// Следующим идёт worktree, у которого занято меньше мест, а среди равных тот, кто не получал их дольше. Сборке засчитывается
    /// одно лишнее: ответа проверки ждёт агент. Внутри worktree первым идёт начало самого длинного пути, а тела — последними.
    /// Когда памяти мало, наоборот, новые проекты ждут, пока начатые закончат тела и отдадут её.
    /// </summary>
    private void Grant()
    {
        while (_waiting.Count > 0)
        {
            // Последнего не держит ничто: иначе при слишком малом бюджете работа встала бы насовсем.
            var next = _waiting.Where(w => w.IsStarted || _alive + _started == 0 || hasMemory(w.Turn.Files, _files))
                .MinBy(w => (_running.GetValueOrDefault(w.Turn.Root) + (w.Turn.IsCheck ? 0 : 1), _served.GetValueOrDefault(w.Turn.Root),
                    w.IsStarted, w.IsStarted ? -w.Turn.Files : -w.Turn.Path));
            if (next is null || !HasCores(next.Turn))
                break;
            Start(next);
        }
        if (_waiting.Count == 0)
        {
            // Счётчики нужны, только пока кто-то ждёт. Воркер живёт долго, а worktree приходят и уходят.
            _served.Clear();
            _timer?.Dispose();
            _timer = null;
        }
        else if (limit == 0)
        {
            _timer ??= new Timer(_ => Tick(), null, SampleMilliseconds, SampleMilliseconds);
        }
    }

    private bool HasCores(Turn turn)
    {
        if (limit > 0)
            return _alive < limit;
        if (_alive == 0 || _busy + _fresh + _outside <= _cores - 1)
            return true;
        // Ядра заняты соседями. Одно место сверх бюджета достаётся worktree, у которого не идёт ничего: короткая правка
        // не ждёт, пока сосед закончит проект, а делит с ним ядра.
        if (_express is not null || _running.ContainsKey(turn.Root))
            return false;
        _express = turn.Root;
        return true;
    }

    private void Tick()
    {
        lock (_guard)
        {
            Sample();
            Grant();
        }
    }

    private void Sample()
    {
        var (ticks, cpu) = (Environment.TickCount64, Environment.CpuUsage.TotalTime);
        if (ticks - _sampled.Ticks < SampleMilliseconds / 2)
            return;
        _busy = (cpu - _sampled.Cpu).TotalMilliseconds / (ticks - _sampled.Ticks);
        _sampled = (ticks, cpu);
        _fresh = 0;
    }
}
