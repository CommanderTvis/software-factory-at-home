// Память своих процессов во время проверки: наибольшая за каждый шаг и предел, после которого они останавливаются. Подключается через #:include.
using System.Diagnostics;
using System.Globalization;

/// <summary>Следит за этим процессом и всеми, кого он запустил, прямо или через других. Чужие процессы не трогает и не считает.</summary>
internal sealed class Watch : IDisposable
{
    private readonly Timer _timer;
    private readonly long _limit;
    private long _peak;

    public Watch(long limit)
    {
        _limit = limit;
        _timer = new Timer(_ => Look(), null, 0, Timeout.Infinite);
    }

    /// <summary>Превышен предел, свои процессы остановлены.</summary>
    public bool Stopped { get; private set; }

    /// <summary>Наибольшая память с прошлого вопроса, байты.</summary>
    public long TakePeak() => Interlocked.Exchange(ref _peak, 0);

    private void Look()
    {
        try
        {
            var all = Processes();
            var ours = new HashSet<int> { Environment.ProcessId };
            // Родитель в списке может стоять после потомка, поэтому обход идёт, пока находится новое.
            while (all.Where(process => ours.Contains(process.Parent) && !ours.Contains(process.Id)).ToList() is { Count: > 0 } more)
                ours.UnionWith(more.Select(process => process.Id));
            var sum = all.Where(process => ours.Contains(process.Id)).Sum(process => process.Bytes);
            if (sum > Interlocked.Read(ref _peak))
                Interlocked.Exchange(ref _peak, sum);
            if (sum > _limit)
            {
                Stopped = true;
                foreach (var id in ours.Where(id => id != Environment.ProcessId))
                    Kill(id);
            }
        }
        catch (Exception error) when (error is Refusal or FormatException)
        {
            // Один пропущенный замер не повод остановить проверку.
        }
        try
        {
            _timer.Change(500, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            // Проверка закончилась, пока шёл замер.
        }
    }

    private static void Kill(int id)
    {
        try
        {
            Process.GetProcessById(id).Kill();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Уже завершился.
        }
    }

    // Каждое поле отдельным -o: на Mac всё после знака = считается заголовком.
    private static List<(int Id, int Parent, long Bytes)> Processes() =>
        [.. Probe.Run("ps", ["-ax", "-o", "pid=", "-o", "ppid=", "-o", "rss="]).Require().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(part => part.Length == 3)
            .Select(part => (int.Parse(part[0], CultureInfo.InvariantCulture), int.Parse(part[1], CultureInfo.InvariantCulture), long.Parse(part[2], CultureInfo.InvariantCulture) * 1024))];

    /// <summary>Сколько памяти система отдаст без вытеснения чужой, байты.</summary>
    public static long Free()
    {
        if (!OperatingSystem.IsMacOS())
            return long.Parse(File.ReadLines("/proc/meminfo").First(line => line.StartsWith("MemAvailable", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) * 1024;
        var text = Probe.Run("vm_stat", []).Require().Split('\n');
        var page = long.Parse(System.Text.RegularExpressions.Regex.Match(text[0], @"page size of (\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
        // Неактивные страницы, в том числе кеш файлов, система отдаёт сама.
        return page * text.Where(line => line.StartsWith("Pages free", StringComparison.Ordinal) || line.StartsWith("Pages inactive", StringComparison.Ordinal) || line.StartsWith("Pages speculative", StringComparison.Ordinal))
            .Sum(line => long.Parse(line.Split(':')[1].Trim(' ', '.'), CultureInfo.InvariantCulture));
    }

    public void Dispose() => _timer.Dispose();
}
