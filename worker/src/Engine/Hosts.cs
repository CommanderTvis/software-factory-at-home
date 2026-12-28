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
        (_dotnet, _sdk, _directory) = (dotnet, sdk, directory);
        // Записи процессов, которые не успели их убрать.
        var traces = Path.Combine(directory, "trace");
        if (Directory.Exists(traces))
            foreach (var old in new DirectoryInfo(traces).GetDirectories().Where(folder => DateTime.UtcNow - folder.LastWriteTimeUtc > TimeSpan.FromDays(1)))
                old.Delete(recursive: true);
        _cleaning = new Timer(_ => Clean(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>Даёт процесс с этим окружением на время работы. После отмены процесс завершён: иначе он продолжал бы писать.</summary>
    public T Use<T>(IReadOnlyDictionary<string, string> environment, string cwd, Func<HostProcess, T> work, CancellationToken cancellationToken)
    {
        _turn.Wait(cancellationToken);
        try
        {
            var key = EnvironmentKey.Of(environment);
            if (_current is { } known && (known.Key != key || !known.Process.IsAlive))
                Stop();
            var process = (_current ??= (key, new HostProcess(_dotnet, _sdk, _directory, environment, cwd))).Process;
            try
            {
                return work(process);
            }
            finally
            {
                if (!process.IsAlive || cancellationToken.IsCancellationRequested)
                    Stop();
            }
        }
        finally
        {
            _turn.Release();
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
        Stop();
        _turn.Release();
    }

    public void Dispose()
    {
        _cleaning.Dispose();
        Stop();
    }
}
