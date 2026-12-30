using System.Diagnostics;
using System.Text.Json;
using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <summary>Процесс, который выполняет цели. Окружение у него то же, что у того, кто попросил собрать.</summary>
internal sealed class HostProcess : IDisposable
{
    private readonly Process _process;
    private readonly string _directory;
    private readonly bool _isCompiled;
    private bool _isDisposed;

    public string FirstTrace { get; }
    public DateTime LastUsed { get; private set; } = DateTime.UtcNow;
    public bool IsAlive => !_isDisposed && !_process.HasExited;
    public int Id => _process.Id;

    /// <summary>
    /// Движок в машинном коде, если он есть у этого SDK и воркер сам такой же: тогда здесь запускаются оба. Имя файла и папки задаёт MSBuild: он сам запускает отсюда узлы для своих задач и узнаёт
    /// версию SDK по имени папки.
    /// </summary>
    public static string? Compiled(string sdk) => NativeCode.Known is not null
        && Path.Combine(NativeCode.Home, "engine", Path.GetFileName(Path.TrimEndingDirectorySeparator(sdk)), OperatingSystem.IsWindows() ? "MSBuild.exe" : "MSBuild") is var path && File.Exists(path) ? path : null;

    /// <summary>Чего не хватило движку в машинном коде. Процесс уже завершён, а начатая им сборка не закончена.</summary>
    public string? Missed { get; private set; }

    /// <summary>Чужие сборки, задачи которых при последней работе ушли в процесс со средой выполнения.</summary>
    public string[] Foreign { get; private set; } = [];

    /// <param name="compiled">Движок в машинном коде или null: тогда работает движок с IL.</param>
    public HostProcess(string? compiled, string dotnet, string sdk, string directory, IReadOnlyDictionary<string, string> environment, string cwd)
    {
        (_directory, _isCompiled, _environment) = (directory, compiled is not null, environment);
        var start = new ProcessStartInfo(compiled ?? dotnet)
        {
            WorkingDirectory = cwd, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        string[] arguments = compiled is null ? ["exec", Path.Combine(NativeCode.Home, "sfah-engine.dll"), "--sdk", sdk] : NativeCode.IsFaulty ? ["--sdk", sdk, "--fault"] : ["--sdk", sdk];
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment.Clear();
        foreach (var (name, value) in environment)
            start.Environment[name] = value;
        // Цель, которая собирает сборки с переводами, CscEnvironment не передаёт, а подмена csc без этой переменной не знает своего SDK.
        start.Environment["SFAH_SDK_DIR"] = sdk;
        FirstTrace = NewTrace();
        if (Tracer is { } tracer)
        {
            start.Environment[Preload] = environment.TryGetValue(Preload, out var other) && other.Length > 0 ? tracer + ":" + other : tracer;
            start.Environment["SFAH_TRACE_DIR"] = FirstTrace;
        }
        _process = Process.Start(start)!;
        _process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
                Console.Error.WriteLine($"движок {_process.Id}: {e.Data}");
        };
        _process.BeginErrorReadLine();
    }

    /// <summary>Библиотека слежки или null: на этой системе её нет, и всё, что сделано без неё, повторяется каждый раз.</summary>
    public static string? Tracer { get; } = Path.Combine(NativeCode.Home, OperatingSystem.IsMacOS() ? "libsfah_trace.dylib" : "libsfah_trace.so") is var path
        && !OperatingSystem.IsWindows() && File.Exists(path) ? path : null;

    /// <summary>Переменная, по которой загрузчик системы подключает библиотеку к каждой программе.</summary>
    private static string Preload => OperatingSystem.IsMacOS() ? "DYLD_INSERT_LIBRARIES" : "LD_PRELOAD";

    private readonly IReadOnlyDictionary<string, string> _environment;

    /// <summary>Видит ли процесс те же значения этих переменных. Окружение он получает один раз, при запуске.</summary>
    public bool Sees(IReadOnlyDictionary<string, string> environment, IEnumerable<string> names) =>
        names.ToArray() is var asked && Variables.Values(asked, _environment, "") == Variables.Values(asked, environment, "");

    public string NewTrace()
    {
        var path = Path.Combine(_directory, "trace", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Сколько работа может стоять, пока все процессы её дерева вместе не заняли и секунды процессора. Потом процесс с целями и его узлы
    /// завершаются, а сборку заканчивает стоковый MSBuild: медленная сборка лучше вечной. Так однажды встала третья сборка nopCommerce подряд:
    /// все потоки процесса с целями и его узла /nodemode:2 ждали, и никто не работал. SFAH_ENGINE_STUCK_SECONDS задаёт другой срок.
    /// </summary>
    public static TimeSpan StuckOf(IReadOnlyDictionary<string, string>? environment = null) =>
        TimeSpan.FromSeconds(int.TryParse(
            (environment is not null && environment.TryGetValue("SFAH_ENGINE_STUCK_SECONDS", out var fromOrder) ? fromOrder : null)
            ?? Environment.GetEnvironmentVariable("SFAH_ENGINE_STUCK_SECONDS"), out var seconds) && seconds > 0 ? seconds : 300);

    /// <summary>Сколько миллисекунд процессора за срок <see cref="StuckOf"/> ещё считаются стоянием: ждущие потоки .NET тоже немного едят.</summary>
    private const long Still = 1000;

    /// <summary>Почему работу пришлось оборвать: она стояла. Процесс тогда уже завершён, и повторять в нём нечего.</summary>
    public string? Stalled { get; private set; }

    public HostAnswer Ask(HostOrder order, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var cancellation = stop.Token.Register(Kill);
        var limit = timeout ?? StuckOf(_environment);
        var (moved, budget, isLooking, state) = (DateTime.UtcNow, 0L, 0, 0);
        Dictionary<int, long>? seen = null;
        var every = TimeSpan.FromSeconds(Math.Clamp(limit.TotalSeconds / 4, 1, 15));
        using var watch = new Timer(_ =>
        {
            if (Interlocked.Exchange(ref isLooking, 1) == 1)
                return;
            try
            {
                if (Volatile.Read(ref state) != 0 || Processes.Tree(_process.Id) is not { } now)
                    return;
                if (seen is null)
                {
                    (seen, moved) = (now, DateTime.UtcNow);
                    return;
                }
                foreach (var (id, milliseconds) in now)
                    budget += seen.TryGetValue(id, out var before) ? Math.Max(0, milliseconds - before) : milliseconds;
                seen = now;
                if (budget >= Still)
                {
                    (budget, moved) = (0, DateTime.UtcNow);
                    return;
                }
                if (DateTime.UtcNow - moved < limit || Interlocked.CompareExchange(ref state, 2, 0) != 0)
                    return;
                var tree = Processes.DescribeTree(_process.Id);
                Stalled = $"the build did not move for {limit.TotalSeconds:0} s";
                Console.Error.WriteLine($"движок {_process.Id}: {Stalled}, процессы:\n{tree}");
                try
                {
                    stop.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Ответ успел прийти в ту же микросекунду.
                }
            }
            finally
            {
                Volatile.Write(ref isLooking, 0);
            }
        }, null, every, every);
        _process.StandardInput.WriteLine(JsonSerializer.Serialize(order, HostJson.Default.HostOrder));
        _process.StandardInput.Flush();
        try
        {
            while (_process.StandardOutput.ReadLineAsync(stop.Token).AsTask().GetAwaiter().GetResult() is { } line)
            {
                // Незаконченная строка, которую вывела задача, может стоять перед отметкой.
                if (!line.EndsWith("\u0001sfah-done " + order.Answer, StringComparison.Ordinal))
                    continue;
                if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
                    break;
                LastUsed = DateTime.UtcNow;
                using var file = File.OpenRead(order.Answer);
                var answer = JsonSerializer.Deserialize(file, HostJson.Default.HostAnswer)!;
                Foreign = answer.Foreign;
                if (answer.Missed is null)
                    return answer;
                Missed = answer.Missed;
                Kill();
                break;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Stalled is not null)
        {
            // Оборванный поток мог унаследовать отцеплённый потомок — не ждём, пока он закроет вывод.
        }
        finally
        {
            Interlocked.CompareExchange(ref state, 1, 0);
        }
        cancellationToken.ThrowIfCancellationRequested();
        // Вывод закрылся чуть раньше, чем система признала процесс завершённым.
        _process.WaitForExit(5000);
        // Зависание не говорит, что машинному коду чего-то не хватило: повтор в движке с IL мог бы встать так же.
        if (Stalled is { } stalled)
            return new HostAnswer { Error = stalled };
        // Если дело было в машинном коде, повтор в нём кончится так же.
        if (_isCompiled)
            Missed ??= "the engine ended";
        return new HostAnswer { Error = "the process that runs the targets ended" };
    }

    private readonly List<string> _traces = [];

    /// <summary>
    /// Записи одной сборки: этого процесса, запущенных им программ и тех прошлых помощников, которые ещё живы. Помощники — узлы MSBuild,
    /// где работают задачи, не готовые к потокам. Они остаются между сборками и пишут туда, куда их попросили при запуске.
    /// </summary>
    /// <param name="Hosts">Записи процессов, в которых выполняются сами задачи.</param>
    /// <param name="Nodes">Те из них, что записали помощники.</param>
    /// <param name="Old">Записи, в которых есть и прошлые сборки.</param>
    public (HashSet<string> Hosts, HashSet<string> Nodes, HashSet<string> Old, List<string> Files) Traces(string current)
    {
        var files = Directory.GetFiles(current).ToList();
        var past = new HashSet<string>(StringComparer.Ordinal);
        foreach (var old in _traces.ToArray())
        {
            var living = Directory.Exists(old) ? Directory.GetFiles(old).Where(file => ProcessOf(file) != _process.Id && Processes.IsAlive(ProcessOf(file))).ToList() : [];
            files.AddRange(living);
            past.UnionWith(living);
            if (living.Count > 0)
                continue;
            _traces.Remove(old);
            Delete(old);
        }
        _traces.Add(current);
        HashSet<string> nodes = [.. files.Where(file => ProcessOf(file) != _process.Id && IsNode(file))];
        return ([.. files.Where(file => ProcessOf(file) == _process.Id), .. nodes], nodes, past, files);
    }

    /// <summary>Процесс сам назвал себя узлом MSBuild в начале своих записей.</summary>
    private static bool IsNode(string trace)
    {
        using var file = new FileStream(trace, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var start = new byte[4300];
        var length = file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        var program = start.AsSpan(0, length).IndexOf((byte)0);
        return program >= 0 && start.AsSpan(program + 1, length - program - 1).StartsWith("tnode\0"u8);
    }

    private static int ProcessOf(string trace) => int.TryParse(Path.GetFileName(trace).AsSpan().Slice(0, Math.Max(0, Path.GetFileName(trace).IndexOf('-'))), out var id) ? id : 0;

    private static void Delete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Папку уберёт следующий запуск.
        }
    }

    private void Kill()
    {
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // Процесс успел закончиться сам.
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        Kill();
        _process.WaitForExit(5000);
        _process.Dispose();
        foreach (var trace in _traces.Append(FirstTrace))
            Delete(trace);
    }
}
