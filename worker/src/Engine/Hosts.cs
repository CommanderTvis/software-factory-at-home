using System.Collections.Concurrent;
using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <summary>
/// Процессы, которые выполняют цели. Сборки идут по одной: каждая сама занимает все ядра, а второй такой процесс занял бы ещё
/// сотни мегабайт. Другое окружение требует другого процесса, прежний тогда завершается.
/// </summary>
internal sealed class Hosts : IDisposable
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(10);

    private readonly string _dotnet, _sdk, _directory;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Timer _cleaning;
    private (string Key, HostProcess Process)? _current;

    public Hosts(string dotnet, string sdk, string directory)
    {
        (_dotnet, _sdk, _directory, _compiled) = (dotnet, sdk, directory, HostProcess.Compiled(sdk));
        Variables = new Variables(directory);
        Shared = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(sdk, "..", ".."))) + Path.DirectorySeparatorChar;
        // Записи процессов, которые не успели их убрать.
        var traces = Path.Combine(directory, "trace");
        if (Directory.Exists(traces))
            foreach (var old in new DirectoryInfo(traces).GetDirectories().Where(folder => DateTime.UtcNow - folder.LastWriteTimeUtc > TimeSpan.FromDays(1)))
                old.Delete(recursive: true);
        _cleaning = new Timer(_ => Clean(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    private readonly string? _compiled;

    /// <summary>Папка с dotnet, всеми SDK и их пакетами.</summary>
    public string Shared { get; }

    /// <summary>Сеансовые переменные, которые называют проекты.</summary>
    public Variables Variables { get; }

    /// <summary>Имена, которые встретились этому воркеру. С ними процесс сразу запускается заново, а не после напрасной работы.</summary>
    private readonly ConcurrentDictionary<string, byte> _named = new(StringComparer.Ordinal);

    /// <summary>
    /// Годится ли ответ процесса сборке с этим окружением. Процесс мог запустить другой сеанс, а то, что проект называет его переменную,
    /// видно только после работы. Негодный процесс завершается, и работу нужно повторить.
    /// </summary>
    public bool Accepts(HostProcess process, IReadOnlyDictionary<string, string> environment, IReadOnlySet<string> names)
    {
        foreach (var name in names)
            _named[name] = 0;
        if (process.Sees(environment, names))
            return true;
        process.Dispose();
        return false;
    }

    /// <summary>Папки проектов, с которыми движок в машинном коде не справился, и почему. До конца жизни воркера их собирает движок с IL.</summary>
    private readonly ConcurrentDictionary<string, string> _missed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _reasons = new(StringComparer.Ordinal);

    public bool IsNative => _compiled is not null;

    /// <summary>Сколько раз понадобилась среда выполнения и зачем: всей сборке или чужим задачам в ней.</summary>
    public IReadOnlyDictionary<string, long> Reasons => new Dictionary<string, long>(_reasons);

    private void Count(string reason) => _reasons.AddOrUpdate(reason, 1, static (_, count) => count + 1);

    /// <summary>
    /// Даёт процесс с этим окружением на время работы. После отмены процесс завершён: иначе он продолжал бы писать. Если движку в машинном коде
    /// чего-то не хватило, работа повторяется целиком с другим процессом.
    /// </summary>
    public T Use<T>(IReadOnlyDictionary<string, string> environment, string cwd, Func<HostProcess, T> work, CancellationToken cancellationToken)
    {
        _turn.Wait(cancellationToken);
        try
        {
            if (_compiled is not null && !_missed.ContainsKey(cwd))
            {
                var (answer, missed) = Try(_compiled);
                if (missed is null)
                    return answer;
                _missed[cwd] = missed;
            }
            if (_missed.TryGetValue(cwd, out var reason))
                Count($"whole builds: {reason}");
            return Try(null).Answer;
        }
        finally
        {
            _turn.Release();
        }

        (T Answer, string? Missed) Try(string? compiled)
        {
            var key = $"{compiled} {EnvironmentKey.Of(environment)}";
            if (_current is { } known && (known.Key != key || !known.Process.IsAlive || !known.Process.Sees(environment, _named.Keys)))
                Stop();
            var process = (_current ??= (key, new HostProcess(compiled, _dotnet, _sdk, _directory, environment, cwd))).Process;
            try
            {
                var answer = work(process);
                foreach (var assembly in process.Foreign)
                    Count($"tasks of {assembly}");
                return (answer, process.Missed);
            }
            finally
            {
                if (!process.IsAlive || cancellationToken.IsCancellationRequested)
                    Stop();
            }
        }
    }

    public string NewAnswer() => Path.Combine(Directory.CreateDirectory(Path.Combine(_directory, "answers")).FullName, Guid.NewGuid().ToString("N") + ".json");

    private void Stop()
    {
        _current?.Process.Dispose();
        _current = null;
    }

    private void Clean()
    {
        if (!_turn.Wait(0))
            return;
        try
        {
            if (_current is { } known && DateTime.UtcNow - known.Process.LastUsed > Idle)
                Stop();
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Память нужна другим: ждущий без дела процесс завершается.</summary>
    public void Release()
    {
        if (!_turn.Wait(0))
            return;
        try
        {
            Stop();
        }
        finally
        {
            _turn.Release();
        }
    }

    public void Dispose()
    {
        _cleaning.Dispose();
        Stop();
    }
}
