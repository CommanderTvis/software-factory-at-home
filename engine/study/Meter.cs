// Время, процессор и память команд вместе со всеми процессами, которые от них остались: демоном, узлами MSBuild, сервером компилятора.
using System.Diagnostics;
using System.Globalization;

/// <param name="Peak">Наибольшая память всех процессов группы, МБ: страницы, которые делят несколько процессов, посчитаны один раз.</param>
internal sealed record Spent(double Seconds, double Cpu, double Peak, int Code, string Output);

/// <summary>
/// Группа процессов. С cgroup v1 и правами root это группа ядра: процесс, запущенный внутри, остаётся в ней и после отвязки от родителя.
/// Без них группа — процессы с меткой в окружении, которую наследуют и демон, и узлы MSBuild, и сервер компилятора. Процессор тогда
/// считается по /proc: всё, что дождались потомки команды, видно в счётчиках самой команды, а отвязанный процесс, который закончился
/// во время замера, учтён по последнему опросу раз в 250 мс.
/// </summary>
internal sealed class Meter : IDisposable
{
    private const string MarkName = "SFAH_METER";
    private static readonly double s_tick = 100;

    private readonly string? _group;
    private readonly string _mark = Guid.NewGuid().ToString("N");

    public Meter()
    {
        if (Directory.Exists("/sys/fs/cgroup/cpuacct"))
        {
            _group = $"/sys/fs/cgroup/cpuacct/sfah-engine-{Environment.ProcessId}-{Guid.NewGuid():N}";
            Directory.CreateDirectory(_group);
        }
        else if (!OperatingSystem.IsLinux())
            throw new Refusal("замер идёт на Linux");
    }

    /// <summary>Как считали: это попадает в данные рядом с числами.</summary>
    public string Method => _group is null ? "proc" : "cgroup";

    private double GroupCpu => long.Parse(File.ReadAllText(Path.Combine(_group!, "cpuacct.usage")), CultureInfo.InvariantCulture) / 1e9;

    public Spent Run(string directory, IEnumerable<(string, string)> environment, params string[] command)
    {
        var start = _group is null ? Counters() : [];
        var self = _group is null ? Children(Environment.ProcessId) : 0;
        var cpu = _group is null ? 0 : GroupCpu;
        // Отвязанные процессы, которые закончились во время замера: последнее, что о них известно.
        var last = new Dictionary<int, (int Parent, double Seconds)>(start);
        var gone = 0.0;
        double peak = 0;
        using var finished = new ManualResetEventSlim();
        var watcher = new Thread(() =>
        {
            do
            {
                peak = Math.Max(peak, Memory().Sum(process => process.Megabytes));
                if (_group is not null)
                    continue;
                var now = Counters();
                lock (last)
                {
                    foreach (var (id, (parent, seconds)) in last.Where(pair => !now.ContainsKey(pair.Key)).ToArray())
                    {
                        // Процесс, которого дождался родитель из группы, уже в счётчиках родителя, а саму команду дожидается этот процесс.
                        if (parent != Environment.ProcessId && !now.ContainsKey(parent) && !last.ContainsKey(parent))
                            gone += seconds - start.GetValueOrDefault(id).Seconds;
                        last.Remove(id);
                    }
                    foreach (var (id, value) in now)
                        last[id] = value;
                }
            }
            while (!finished.Wait(250));
        });
        watcher.Start();
        var clock = Stopwatch.StartNew();
        var (code, output, errors) = _group is null
            ? Shell.Capture(command[0], command[1..], directory, [.. environment, (MarkName, _mark)])
            : Shell.Capture("sh", ["-c", $"echo $$ > {_group}/cgroup.procs && exec \"$@\"", "sh", .. command], directory, environment);
        var seconds = clock.Elapsed.TotalSeconds;
        finished.Set();
        watcher.Join();
        if (_group is not null)
            return new Spent(seconds, GroupCpu - cpu, peak, code, output + errors);
        var end = Counters();
        var alive = end.Sum(pair => pair.Value.Seconds - start.GetValueOrDefault(pair.Key).Seconds);
        return new Spent(seconds, Children(Environment.ProcessId) - self + alive + gone, peak, code, output + errors);
    }

    /// <summary>Процессор, который этот процесс получил от дождавшихся потомков, с.</summary>
    private static double Children(int id)
    {
        var fields = Fields(id);
        return fields is null ? 0 : (double.Parse(fields[13], CultureInfo.InvariantCulture) + double.Parse(fields[14], CultureInfo.InvariantCulture)) / s_tick;
    }

    /// <summary>Поля /proc/id/stat после имени программы, с третьего.</summary>
    private static string[]? Fields(int id)
    {
        try
        {
            var text = File.ReadAllText($"/proc/{id}/stat");
            return text[(text.LastIndexOf(')') + 2)..].Split(' ');
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Процессы с меткой: родитель и процессор вместе с дождавшимися потомками, с.</summary>
    private Dictionary<int, (int Parent, double Seconds)> Counters()
    {
        var found = new Dictionary<int, (int, double)>();
        foreach (var id in Members())
        {
            if (Fields(id) is not { } fields)
                continue;
            double Field(int index) => double.Parse(fields[index - 3], CultureInfo.InvariantCulture);
            found[id] = ((int)Field(4), (Field(14) + Field(15) + Field(16) + Field(17)) / s_tick);
        }
        return found;
    }

    private IEnumerable<int> Members()
    {
        if (_group is not null)
        {
            foreach (var id in File.ReadAllLines(Path.Combine(_group, "cgroup.procs")))
                yield return int.Parse(id, CultureInfo.InvariantCulture);
            yield break;
        }
        var mark = $"{MarkName}={_mark}\0";
        foreach (var folder in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(folder), out var id))
                continue;
            string environ;
            try
            {
                environ = File.ReadAllText(Path.Combine(folder, "environ"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (environ.Contains(mark, StringComparison.Ordinal))
                yield return id;
        }
    }

    /// <summary>Что сейчас занимают живые процессы группы.</summary>
    public (string Command, double Megabytes, double Private)[] Memory()
    {
        var found = new List<(string, double, double)>();
        foreach (var id in Members())
        {
            try
            {
                var lines = File.ReadAllLines($"/proc/{id}/smaps_rollup");
                double Field(string name) => lines.Where(line => line.StartsWith(name + ":", StringComparison.Ordinal)).Sum(line => double.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture)) / 1024;
                found.Add((File.ReadAllText($"/proc/{id}/cmdline").Replace('\0', ' ').Trim(), Field("Pss"), Field("Pss_Anon")));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Процесс закончился между двумя чтениями.
            }
        }
        return [.. found];
    }

    public void Dispose()
    {
        while (Members().ToArray() is { Length: > 0 } left)
        {
            foreach (var id in left)
            {
                try
                {
                    using var process = Process.GetProcessById(id);
                    process.Kill();
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Уже закончился.
                }
            }
            Thread.Sleep(50);
        }
        if (_group is not null)
            Directory.Delete(_group);
    }
}
