using System.Diagnostics;
using System.Text.Json;
using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <summary>Процесс, который выполняет цели. Окружение у него то же, что у того, кто попросил собрать.</summary>
internal sealed class HostProcess : IDisposable
{
    private readonly Process _process;
    private readonly string _directory;
    private bool _isDisposed;

    public string FirstTrace { get; }
    public DateTime LastUsed { get; private set; } = DateTime.UtcNow;
    public bool IsAlive => !_isDisposed && !_process.HasExited;
    public int Id => _process.Id;

    public HostProcess(string dotnet, string sdk, string directory, IReadOnlyDictionary<string, string> environment, string cwd)
    {
        _directory = directory;
        var home = Path.GetDirectoryName(typeof(HostProcess).Assembly.Location)!;
        var start = new ProcessStartInfo(dotnet)
        {
            WorkingDirectory = cwd, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "exec", Path.Combine(home, "sfah-engine.dll"), "--sdk", sdk })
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
    public static string? Tracer { get; } = Path.Combine(Path.GetDirectoryName(typeof(HostProcess).Assembly.Location)!, OperatingSystem.IsMacOS() ? "libsfah_trace.dylib" : "libsfah_trace.so") is var path
        && !OperatingSystem.IsWindows() && File.Exists(path) ? path : null;

    /// <summary>Переменная, по которой загрузчик системы подключает библиотеку к каждой программе.</summary>
    private static string Preload => OperatingSystem.IsMacOS() ? "DYLD_INSERT_LIBRARIES" : "LD_PRELOAD";

    public string NewTrace()
    {
        var path = Path.Combine(_directory, "trace", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public HostAnswer Ask(HostOrder order, CancellationToken cancellationToken)
    {
        using var cancellation = cancellationToken.Register(Kill);
        _process.StandardInput.WriteLine(JsonSerializer.Serialize(order, HostJson.Default.HostOrder));
        _process.StandardInput.Flush();
        while (_process.StandardOutput.ReadLine() is { } line)
        {
            // Незаконченная строка, которую вывела задача, может стоять перед отметкой.
            if (!line.EndsWith("\u0001sfah-done " + order.Answer, StringComparison.Ordinal))
                continue;
            LastUsed = DateTime.UtcNow;
            using var file = File.OpenRead(order.Answer);
            return JsonSerializer.Deserialize(file, HostJson.Default.HostAnswer)!;
        }
        cancellationToken.ThrowIfCancellationRequested();
        // Вывод закрылся чуть раньше, чем система признала процесс завершённым.
        _process.WaitForExit();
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
        _process.WaitForExit();
        _process.Dispose();
        foreach (var trace in _traces.Append(FirstTrace))
            Delete(trace);
    }
}
