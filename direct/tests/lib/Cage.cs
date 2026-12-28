// Предел процессов на один запуск: тест, который плодит копии себя, не должен занять всю машину.
using System.Diagnostics;

/// <summary>Своя вложенная группа pids. Программа входит в неё до exec, поэтому вне группы не выполняется ни одной её команды. Обычный RLIMIT_NPROC на root не действует.</summary>
internal sealed class Cage : IDisposable
{
    /// <summary>Потоки считаются вместе с процессами.</summary>
    public const int Limit = 400;

    private static readonly string s_parent = Parent();
    private static int s_count;

    /// <summary>Больше всего процессов и потоков сразу за один запуск.</summary>
    public static long Peak { get; set; }

    private readonly string _folder = Path.Combine(s_parent, $"sfah-{Environment.ProcessId}-{Interlocked.Increment(ref s_count)}");

    public Cage()
    {
        try
        {
            Directory.CreateDirectory(_folder);
            File.WriteAllText(Path.Combine(_folder, "pids.max"), $"{Limit}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new Refusal($"без предела процессов программы не запускаются, а группа pids недоступна: {error.Message}");
        }
    }

    private static string Parent()
    {
        var line = File.Exists("/proc/self/cgroup") ? File.ReadLines("/proc/self/cgroup").FirstOrDefault(l => l.Split(':')[1] == "pids") : null;
        return line is null
            ? throw new Refusal("без предела процессов программы не запускаются, а группы pids (cgroup v1) здесь нет")
            : "/sys/fs/cgroup/pids" + line.Split(':', 3)[2].TrimEnd('/');
    }

    /// <summary>Оболочка записывает в группу себя и заменяется программой. Не вышло записать — программа не запускается.</summary>
    public (string File, string[] Arguments) Wrap(string executable, IEnumerable<string> arguments) =>
        ("/bin/sh", ["-c", "echo $$ > \"$0\" && exec \"$@\"", Path.Combine(_folder, "cgroup.procs"), executable, .. arguments]);

    /// <summary>Упиралась ли программа в предел.</summary>
    public bool Hit => File.ReadAllText(Path.Combine(_folder, "pids.events")).Trim() != "max 0";

    /// <summary>Убивает всё, что осталось в группе, то есть только запущенное этой программой.</summary>
    public void Sweep()
    {
        for (var i = 0; i < 100 && File.ReadAllLines(Path.Combine(_folder, "cgroup.procs")) is { Length: > 0 } left; i++)
        {
            foreach (var id in left)
                try
                {
                    Process.GetProcessById(int.Parse(id)).Kill();
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Процесс уже кончился.
                }
            Thread.Sleep(20);
        }
    }

    public void Dispose()
    {
        Sweep();
        if (Path.Combine(_folder, "pids.peak") is var peak && File.Exists(peak))
            Peak = Math.Max(Peak, long.Parse(File.ReadAllText(peak)));
        Directory.Delete(_folder);
    }
}
