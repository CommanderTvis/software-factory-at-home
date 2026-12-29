// Запуск команд в своей cgroup (v1 или v2 с root) либо по дереву процессов в /proc без root, с пределом памяти:
// время, процессор и пик памяти всего дерева процессов.
// Память — сумма PSS из smaps_rollup по всем процессам в один момент: страница, общая для N процессов (librustc_driver.so,
// отображённые rmeta), посчитана в каждом как 1/N, то есть в сумме один раз.
#:include Subjects.cs

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

internal sealed record Command(string Program, string[] Arguments, string Directory, IReadOnlyDictionary<string, string> Environment);

/// <param name="Memory">Пик суммы PSS, МБ.</param>
/// <param name="Output">stdout и stderr каждой команды.</param>
internal sealed record Result(double Seconds, double Cpu, double Memory, int[] Codes, string[] Output);

internal sealed class Box : IDisposable
{
    public const int LimitGb = 14;
    private const string Name = "sfah-rust";
    private const string TagVariable = "SFAH_BOX_ID";
    private static readonly string[] Controllers = ["memory", "cpuacct"];

    private enum Mode { CgroupV1, CgroupV2, Proc }

    private static Mode mode;
    private static string? activeTag;
    private readonly Dictionary<string, string> home = [];
    private readonly string? homeV2;
    private readonly string tag = $"{Environment.ProcessId}-{Guid.NewGuid():N}";

    public Box()
    {
        if (!OperatingSystem.IsLinux())
            throw new Refusal("для замера нужен Linux");
        if (Environment.UserName == "root" && File.Exists("/sys/fs/cgroup/memory/memory.limit_in_bytes"))
        {
            mode = Mode.CgroupV1;
            foreach (var controller in Controllers)
            {
                var line = File.ReadLines("/proc/self/cgroup").First(l => l.Split(':')[1].Split(',').Contains(controller));
                home[controller] = $"/sys/fs/cgroup/{controller}{line.Split(':', 3)[2]}";
                Directory.CreateDirectory(GroupV1(controller));
            }
            File.WriteAllText($"{GroupV1("memory")}/memory.limit_in_bytes", $"{LimitGb}G");
        }
        else if (Environment.UserName == "root" && File.Exists("/sys/fs/cgroup/cgroup.controllers"))
        {
            mode = Mode.CgroupV2;
            var line = File.ReadLines("/proc/self/cgroup").First(l => l.StartsWith("0::", StringComparison.Ordinal));
            homeV2 = $"/sys/fs/cgroup{line[3..]}";
            Directory.CreateDirectory(GroupV2);
            File.WriteAllText($"{GroupV2}/memory.max", $"{LimitGb}G");
        }
        else
        {
            mode = Mode.Proc;
            activeTag = tag;
        }
        Kill();
    }

    private static string GroupV1(string controller) => $"/sys/fs/cgroup/{controller}/{Name}";

    private static string GroupV2 => $"/sys/fs/cgroup/{Name}";

    private static int[] Pids(int[]? roots = null) => mode switch
    {
        Mode.CgroupV1 => [.. File.ReadAllLines($"{GroupV1("memory")}/cgroup.procs").Select(int.Parse)],
        Mode.CgroupV2 => [.. File.ReadAllLines($"{GroupV2}/cgroup.procs").Select(int.Parse)],
        Mode.Proc => ProcPids(roots ?? [], activeTag),
        _ => [],
    };

    private static double Cpu() => mode switch
    {
        Mode.CgroupV1 => double.Parse(File.ReadAllText($"{GroupV1("cpuacct")}/cpuacct.usage"), CultureInfo.InvariantCulture) / 1e9,
        Mode.CgroupV2 => double.Parse(File.ReadLines($"{GroupV2}/cpu.stat").First(l => l.StartsWith("usage_usec ", StringComparison.Ordinal)).Split(' ')[1], CultureInfo.InvariantCulture) / 1e6,
        Mode.Proc => ChildrenCpu(),
        _ => 0,
    };

    /// <summary>Процесс рождается в cgroup замера (или с меткой в окружении без root).</summary>
    private Process Start(Command command)
    {
        var start = new ProcessStartInfo(command.Program, command.Arguments) { WorkingDirectory = command.Directory, RedirectStandardOutput = true, RedirectStandardError = true };
        // Чистое окружение: CI=1 выключил бы инкрементальную сборку, а чужие CARGO_* и RUST* изменили бы замер.
        start.Environment.Clear();
        foreach (var (name, value) in command.Environment)
            start.Environment[name] = value;
        if (mode == Mode.Proc)
        {
            start.Environment[TagVariable] = tag;
            return Process.Start(start)!;
        }
        Move(toBox: true);
        try
        {
            return Process.Start(start)!;
        }
        finally
        {
            Move(toBox: false);
        }
    }

    private void Move(bool toBox)
    {
        if (mode == Mode.CgroupV1)
            foreach (var controller in Controllers)
                File.WriteAllText($"{(toBox ? GroupV1(controller) : home[controller])}/cgroup.procs", $"{Environment.ProcessId}");
        else if (mode == Mode.CgroupV2)
            File.WriteAllText($"{(toBox ? GroupV2 : homeV2!)}/cgroup.procs", $"{Environment.ProcessId}");
    }

    /// <summary>Запускает команды одновременно и ждёт все. Процессы, запущенные раньше (сервер sccache), тоже посчитаны.</summary>
    public Result Run(params Command[] commands)
    {
        var cpu = Cpu();
        var liveBefore = mode == Mode.Proc ? LiveCpu(ProcPids([], activeTag)) : 0;
        var clock = Stopwatch.StartNew();
        var processes = commands.Select(Start).ToArray();
        var roots = processes.Select(p => p.Id).ToArray();
        var output = processes.Select(p => p.StandardOutput.ReadToEndAsync()).ToArray();
        var errors = processes.Select(p => p.StandardError.ReadToEndAsync()).ToArray();
        var done = false;
        var peak = 0.0;
        var sampler = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                var started = Stopwatch.GetTimestamp();
                var current = Pids(roots).Where(pid => pid != Environment.ProcessId).Sum(Pss);
                peak = Math.Max(peak, current);
                if (mode == Mode.Proc && current > LimitGb * 1024.0)
                    KillPids(Pids(roots).Where(pid => pid != Environment.ProcessId));
                // Чтение smaps_rollup дорогое, поэтому оно занимает не больше десятой доли одного ядра.
                Thread.Sleep(Stopwatch.GetElapsedTime(started) * 9 + TimeSpan.FromMilliseconds(5));
            }
        });
        sampler.Start();
        foreach (var process in processes)
            process.WaitForExit();
        var seconds = clock.Elapsed.TotalSeconds;
        done = true;
        sampler.Join();
        var liveAfter = mode == Mode.Proc ? LiveCpu(ProcPids([], activeTag)) : 0;
        cpu = (Cpu() - cpu) + Math.Max(0, liveAfter - liveBefore);
        return new(seconds, cpu, peak, [.. processes.Select(p => p.ExitCode)], [.. output.Zip(errors, (o, e) => o.Result + e.Result)]);
    }

    private static double Pss(int pid)
    {
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid}/smaps_rollup"))
                if (line.StartsWith("Pss:", StringComparison.Ordinal))
                    return double.Parse(line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Процесс уже завершился.
        }
        return 0;
    }

    /// <summary>Без root: объединение потомков запущенных процессов и фоновых служб с меткой SFAH_BOX_ID.</summary>
    private static int[] ProcPids(int[] roots, string? boxTag)
    {
        var children = new Dictionary<int, List<int>>();
        var found = new HashSet<int>(roots);
        var needle = boxTag is null ? null : Encoding.UTF8.GetBytes($"{TagVariable}={boxTag}\0");
        foreach (var entry in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(entry), out var pid) || pid == Environment.ProcessId)
                continue;
            try
            {
                var stat = File.ReadAllText($"{entry}/stat");
                var close = stat.LastIndexOf(')');
                if (close < 0)
                    continue;
                var fields = stat[(close + 2)..].Split(' ');
                if (fields.Length > 1 && int.TryParse(fields[1], out var ppid))
                {
                    if (!children.TryGetValue(ppid, out var list))
                        children[ppid] = list = [];
                    list.Add(pid);
                }
                if (needle is not null && File.ReadAllBytes($"{entry}/environ").AsSpan().IndexOf(needle) >= 0)
                    found.Add(pid);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        var queue = new Queue<int>(found);
        while (queue.Count > 0)
            if (children.TryGetValue(queue.Dequeue(), out var list))
                foreach (var child in list)
                    if (found.Add(child))
                        queue.Enqueue(child);
        return [.. found];
    }

    private static double LiveCpu(int[] pids)
    {
        var ticks = Sysconf(2);
        if (ticks <= 0)
            ticks = 100;
        var sum = 0.0;
        foreach (var pid in pids)
        {
            try
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var close = stat.LastIndexOf(')');
                if (close < 0)
                    continue;
                var fields = stat[(close + 2)..].Split(' ');
                if (fields.Length > 12)
                    sum += (double.Parse(fields[11], CultureInfo.InvariantCulture) + double.Parse(fields[12], CultureInfo.InvariantCulture)) / ticks;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        return sum;
    }

    private static double ChildrenCpu()
    {
        if (GetRusage(-1, out var usage) != 0)
            return 0;
        return usage.UtimeSec + usage.UtimeUsec / 1e6 + usage.StimeSec + usage.StimeUsec / 1e6;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rusage
    {
        public long UtimeSec, UtimeUsec, StimeSec, StimeUsec;
        private long f1, f2, f3, f4, f5, f6, f7, f8, f9, f10, f11, f12, f13, f14;
    }

    [DllImport("libc", EntryPoint = "getrusage", SetLastError = true)]
    private static extern int GetRusage(int who, out Rusage usage);

    [DllImport("libc", EntryPoint = "sysconf", SetLastError = true)]
    private static extern long Sysconf(int name);

    private static void KillPids(IEnumerable<int> pids)
    {
        foreach (var pid in pids)
            try
            {
                Process.GetProcessById(pid).Kill();
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
            }
    }

    /// <summary>Завершает всё, что осталось в группе замера. Чужих процессов там нет.</summary>
    public static void Kill()
    {
        for (var i = 0; Pids() is { Length: > 0 } pids; i++)
        {
            if (i > 200)
                throw new Refusal("процессы замера не завершаются");
            KillPids(pids);
            Thread.Sleep(50);
        }
    }

    public void Dispose()
    {
        Kill();
        if (mode == Mode.CgroupV1)
            foreach (var controller in Controllers)
                Directory.Delete(GroupV1(controller));
        else if (mode == Mode.CgroupV2)
            Directory.Delete(GroupV2);
        else
            activeTag = null;
    }
}
