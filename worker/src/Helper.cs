using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;

namespace Sfah.Worker;

/// <summary>То, что уходит помощнику вместе с запросом: в запросе демона этих полей нет.</summary>
internal sealed record Assist
{
    public bool WantReference { get; init; }
    public bool IsReferenceLate { get; init; }
    public bool IsReadyOnly { get; init; }
    public string OutputRoot { get; init; } = "";
    public long Path { get; init; }

    /// <summary>Ждут ли ссылочную сборку раньше ответа и ждут ли весть о записанных файлах.</summary>
    public bool WantsReferenceEarly { get; init; }

    public bool WantsEmitted { get; init; }
}

/// <summary>Ответ помощника или весть, за которой ответ ещё последует.</summary>
internal sealed record Assisted
{
    public const string Reported = "reference", Written = "emitted";

    /// <summary><see cref="Reported"/>, <see cref="Written"/> или пусто, если это сам ответ.</summary>
    public string News { get; init; } = "";

    public string? Reference { get; init; }
    public bool IsPostponed { get; init; }
}

/// <summary>
/// Воркер со средой выполнения рядом с воркером в машинном коде. Он компилирует только проекты, которым нужен чужой IL, и запускается с первым из них.
/// Кэш на диске у них общий, поэтому готовый ответ помощника не требует.
/// </summary>
/// <param name="sockets">Папка сокета самого воркера: демон выбрал её так, чтобы путь уместился в адрес сокета. Пусто: папка временных файлов.</param>
internal sealed class Helper(string cacheDirectory, string dotnet, string sockets, string[] arguments) : IDisposable
{
    private static readonly TimeSpan s_idle = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan s_start = TimeSpan.FromSeconds(60);

    private readonly Lock _guard = new();
    private readonly ConcurrentDictionary<string, long> _reasons = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _lost = new();
    private Running? _running;
    private Timer? _cleaning;
    private long _number;

    private sealed record Running(Process Process, string Pipe)
    {
        public int Users;
        public long LastUsed = Environment.TickCount64;

        public bool IsAlive => !Process.HasExited;
    }

    /// <summary>Сколько компиляций ушло помощнику и из-за чего.</summary>
    public IReadOnlyDictionary<string, long> Reasons => _reasons;

    /// <summary>Запущен ли уже помощник со средой выполнения.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_guard)
                return _running is { IsAlive: true };
        }
    }

    /// <summary>Проекты, на которых помощник падал с прошлого вопроса.</summary>
    public string[] TakeLost()
    {
        var lost = new List<string>();
        while (_lost.TryDequeue(out var project))
            lost.Add(project);
        return [.. lost];
    }

    public int Cores { get; set; } = Environment.ProcessorCount;

    /// <summary>То же, что <see cref="CompilerHost.Compile"/>, но в процессе помощника.</summary>
    public Response Compile(Request request, string reason, Action<string>? publish, Action? emitted, CancellationToken cancellationToken)
    {
        _reasons.AddOrUpdate(reason, 1, (_, count) => count + 1);
        var asked = request with
        {
            Op = "assist", Id = (ulong)Interlocked.Increment(ref _number), Assist = new Assist
            {
                WantReference = request.WantReference, IsReferenceLate = request.IsReferenceLate, IsReadyOnly = request.IsReadyOnly, OutputRoot = request.OutputRoot, Path = request.Path,
                WantsReferenceEarly = publish is not null, WantsEmitted = emitted is not null,
            },
        };
        // Помощник мог упасть и на соседнем проекте. Свой он уронит дважды, и тогда его компилирует стоковый csc.
        for (var attempt = 0; ; attempt++)
        {
            var helper = Take();
            try
            {
                return Ask(helper, asked, publish, emitted, cancellationToken);
            }
            catch (Exception e) when (e is IOException or TimeoutException && !cancellationToken.IsCancellationRequested)
            {
                Forget(helper);
                if (attempt == 1)
                    throw new InvalidOperationException($"helper did not respond: {e.Message}", e);
            }
            finally
            {
                Interlocked.Decrement(ref helper.Users);
                Volatile.Write(ref helper.LastUsed, Environment.TickCount64);
            }
        }
    }

    private static Response Ask(Running helper, Request request, Action<string>? publish, Action? emitted, CancellationToken cancellationToken)
    {
        using var connection = Connect(helper);
        Frame.Write(connection, request);
        using var cancellation = cancellationToken.Register(() =>
        {
            try
            {
                using var other = Connect(helper);
                Frame.Write(other, new Request { Op = "cancel", Id = request.Id });
                Frame.ReadResponse(other);
            }
            catch (Exception e) when (e is IOException or TimeoutException)
            {
                // Помощник закончился сам.
            }
        });
        while (Frame.ReadResponse(connection) is { } response)
        {
            switch (response.Assisted?.News)
            {
                case Assisted.Reported:
                    publish?.Invoke(response.Assisted.Reference!);
                    break;
                case Assisted.Written:
                    emitted?.Invoke();
                    break;
                default:
                    cancellationToken.ThrowIfCancellationRequested();
                    return response with { Reference = response.Assisted?.Reference, IsPostponed = response.Assisted?.IsPostponed == true, Assisted = null };
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw new IOException("connection closed");
    }

    private static NamedPipeClientStream Connect(Running helper)
    {
        var connection = new NamedPipeClientStream(".", helper.Pipe, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                connection.Connect(100);
                return connection;
            }
            catch (TimeoutException) when (helper.IsAlive && watch.Elapsed < s_start)
            {
                // Ещё запускается.
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }
    }

    private Running Take()
    {
        lock (_guard)
        {
            if (_running is not { IsAlive: true })
            {
                Bury(_running);
                _running = Start();
            }
            Interlocked.Increment(ref _running.Users);
            _cleaning ??= new Timer(_ => Stop(onlyIdle: true), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            return _running;
        }
    }

    private Running Start()
    {
        // Имя канала на Unix — путь к сокету, и длиннее 107 байт он быть не может. Имя короче, чем у сокета воркера, поэтому умещается там же, где он.
        var name = "h" + Guid.NewGuid().ToString("N")[..12];
        var pipe = OperatingSystem.IsWindows() ? "sfah-helper-" + name : Path.Combine(sockets.Length > 0 ? sockets : Path.GetTempPath(), name + ".sock");
        var start = new ProcessStartInfo(dotnet) { RedirectStandardInput = true };
        foreach (var argument in (string[])["exec", Path.Combine(NativeCode.Home, "sfah-worker-roslyn.dll"), .. arguments])
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add("--pipe");
        start.ArgumentList.Add(pipe);
        start.ArgumentList.Add("--cores");
        start.ArgumentList.Add(Cores.ToString(CultureInfo.InvariantCulture));
        var process = Process.Start(start)!;
        Console.Error.WriteLine($"помощник со средой выполнения, pid {process.Id}: {string.Join(", ", _reasons.Keys)}");
        return new Running(process, pipe);
    }

    /// <summary>Демон поделил ядра заново.</summary>
    public void SetCores(int cores)
    {
        lock (_guard)
        {
            Cores = cores;
            if (_running is not { IsAlive: true } running)
                return;
            try
            {
                running.Process.StandardInput.BaseStream.WriteByte((byte)Math.Clamp(cores, 0, 255));
                running.Process.StandardInput.BaseStream.Flush();
            }
            catch (IOException)
            {
                // Помощник закончился сам.
            }
        }
    }

    /// <summary>Просьба, которую исполняет и помощник: показатели или уборка. null, если его нет или он ещё не отвечает.</summary>
    public Stats? Ask(string op)
    {
        Running? helper;
        lock (_guard)
            helper = _running;
        if (helper is not { IsAlive: true } || !OperatingSystem.IsWindows() && !File.Exists(helper.Pipe))
            return null;
        try
        {
            using var connection = Connect(helper);
            Frame.Write(connection, new Request { Op = op });
            return Frame.ReadResponse(connection)?.Stats;
        }
        catch (Exception e) when (e is IOException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>Завершает помощника, если его никто не ждёт.</summary>
    /// <param name="onlyIdle">Только если он давно без дела.</param>
    public void Stop(bool onlyIdle = false)
    {
        lock (_guard)
        {
            if (_running is not { } running || Volatile.Read(ref running.Users) > 0
                || onlyIdle && Environment.TickCount64 - Volatile.Read(ref running.LastUsed) < s_idle.TotalMilliseconds)
                return;
            _running = null;
            End(running);
        }
    }

    private void Forget(Running helper)
    {
        lock (_guard)
        {
            if (_running == helper)
                _running = null;
            End(helper);
            Bury(helper);
        }
    }

    /// <summary>
    /// Отметки упавшего воркера демон переносит в <c>crashed</c>, а о помощнике он не знает. Чьи отметки остались, те проекты и шли в момент падения.
    /// </summary>
    private void Bury(Running? helper)
    {
        if (helper is null)
            return;
        var running = Path.Combine(cacheDirectory, "running", helper.Process.Id.ToString(CultureInfo.InvariantCulture));
        if (!Directory.Exists(running))
            return;
        var crashed = Directory.CreateDirectory(Path.Combine(cacheDirectory, "crashed")).FullName;
        foreach (var mark in Directory.GetFiles(running))
        {
            // Имя: проект, точка, номер компиляции.
            var project = Path.GetFileNameWithoutExtension(mark);
            File.Move(mark, Path.Combine(crashed, project), overwrite: true);
            _lost.Enqueue(project);
        }
        Directory.Delete(running, recursive: true);
    }

    private static void End(Running helper)
    {
        try
        {
            helper.Process.Kill(entireProcessTree: true);
            helper.Process.WaitForExit();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // Процесс успел закончиться сам.
        }
        File.Delete(helper.Pipe);
    }

    public void Dispose()
    {
        _cleaning?.Dispose();
        lock (_guard)
        {
            if (_running is { } running)
                End(running);
            _running = null;
        }
    }
}
