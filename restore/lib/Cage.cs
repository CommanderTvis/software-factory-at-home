// Измеряемый процесс и все, кого он запустил: сколько они заняли процессора и памяти.
using System.Globalization;
using System.Runtime.InteropServices;

/// <summary>
/// cgroup v1 с пределом памяти: в ней работает измеряемый процесс, зеркало — снаружи. Без root и cgroup v1 — дерево процессов:
/// этот процесс становится их сборщиком (subreaper), поэтому узлы MSBuild, пережившие свой dotnet, остаются в дереве.
/// </summary>
internal sealed class Cage : IDisposable
{
    public const int LimitGb = 14;
    private const string Name = "sfah-restore";
    private readonly Dictionary<string, string> home = [];

    /// <summary>Процессы, которые были до замеров (зеркало): их и их потомков дерево не считает.</summary>
    private readonly HashSet<int> outside = [];

    public bool HasGroup { get; }

    /// <summary>Как сосчитаны процессор и память: это пишется в паспорт.</summary>
    public string Accounting => HasGroup
        ? $"cgroup v1, memory limited to {LimitGb} GB, peak includes page cache"
        : OperatingSystem.IsMacOS()
            ? "macOS: CPU of the process tree from proc_pid_rusage, peak is the sum of physical footprint sampled every 25 ms, no memory limit"
            : "no cgroup v1 or root on this machine: CPU of the process tree from /proc, peak is the sum of resident memory sampled every 25 ms, no memory limit";

    public string MemoryLimit => HasGroup ? $"{LimitGb}" : "none";

    public Cage()
    {
        if (OperatingSystem.IsMacOS())
        {
            HasGroup = false;
            outside.UnionWith(Tree().Keys);
            return;
        }
        // Чужой узел MSBuild взял бы работу штатного restore на себя, мимо счёта.
        if (Directory.EnumerateDirectories("/proc").Select(d => Path.Combine(d, "cmdline")).Any(f => Read(f).Contains("/nodemode:", StringComparison.OrdinalIgnoreCase)))
            throw new Refusal("работают узлы MSBuild от другой сборки: dotnet build-server shutdown");
        HasGroup = File.Exists("/sys/fs/cgroup/memory/memory.limit_in_bytes") && Environment.UserName == "root";
        if (!HasGroup)
        {
            if (!OperatingSystem.IsLinux() || Prctl(SetChildSubreaper, 1, 0, 0, 0) != 0)
                throw new Refusal("для замера нужен Linux: cgroup v1 с root или prctl(PR_SET_CHILD_SUBREAPER), либо macOS");
            outside.UnionWith(Tree().Keys);
            return;
        }
        foreach (var controller in new[] { "memory", "cpuacct" })
        {
            home[controller] = $"/sys/fs/cgroup/{controller}{File.ReadLines("/proc/self/cgroup").First(l => l.Split(':')[1].Split(',').Contains(controller)).Split(':', 3)[2]}";
            Directory.CreateDirectory(Group(controller));
        }
        File.WriteAllText($"{Group("memory")}/memory.limit_in_bytes", $"{LimitGb}G");
    }

    private static string Read(string file)
    {
        try
        {
            return File.ReadAllText(file);
        }
        catch (IOException)
        {
            return "";
        }
        catch (UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static string Group(string controller) => $"/sys/fs/cgroup/{controller}/{Name}";

    private static double Cpu => double.Parse(File.ReadAllText($"{Group("cpuacct")}/cpuacct.usage"), CultureInfo.InvariantCulture) / 1e9;

    private void Move(Func<string, string> group)
    {
        foreach (var controller in home.Keys)
            File.WriteAllText($"{group(controller)}/cgroup.procs", $"{Environment.ProcessId}");
    }

    public (Answer Answer, double Cpu, long PeakMb) Measure(Func<Answer> run)
    {
        if (!HasGroup)
            return MeasureTree(run);
        // Кэш файлов прошлых запусков считался бы памятью этого.
        File.WriteAllText($"{Group("memory")}/memory.force_empty", "0");
        File.WriteAllText($"{Group("memory")}/memory.max_usage_in_bytes", "0");
        var before = Cpu;
        Move(Group);
        try
        {
            var answer = run();
            return (answer, Cpu - before, long.Parse(File.ReadAllText($"{Group("memory")}/memory.max_usage_in_bytes"), CultureInfo.InvariantCulture) >> 20);
        }
        finally
        {
            Move(controller => home[controller]);
        }
    }

    /// <summary>
    /// Процессор: собранное с завершённых детей (RUSAGE_CHILDREN) и время живых потомков вместе с их собранными детьми.
    /// Память: наибольшая сумма резидентной памяти потомков; короткий всплеск между опросами не виден.
    /// </summary>
    private (Answer, double, long) MeasureTree(Func<Answer> run)
    {
        var before = TreeCpu();
        long peak = 0;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var resident = Measured().Sum(p => p.Value.Resident);
                peak = Math.Max(peak, resident);
                Thread.Sleep(25);
            }
        });
        var answer = run();
        stop.Cancel();
        sampler.Wait();
        return (answer, TreeCpu() - before, peak >> 20);
    }

    private double TreeCpu()
    {
        if (OperatingSystem.IsMacOS())
        {
            var own = MacRusage(Environment.ProcessId);
            var ticks = own.ChildTicks + Measured().Values.Aggregate(0UL, (sum, entry) => sum + (ulong)entry.Ticks);
            return ticks * MacTickSeconds;
        }
        var usage = new long[18];
        if (Getrusage(RusageChildren, usage) != 0)
            throw new Refusal("getrusage не ответил");
        var reaped = usage[0] + usage[1] / 1e6 + usage[2] + usage[3] / 1e6;
        return reaped + Measured().Sum(p => p.Value.Ticks) / (double)Sysconf(ClockTicks);
    }

    private sealed record Entry(int Parent, long Ticks, long Resident);

    /// <summary>Потомки этого процесса, кроме тех, что были до замеров, и их детей.</summary>
    private Dictionary<int, Entry> Measured()
    {
        var all = Tree();
        return all.Where(p => !IsOutside(p.Key, all)).ToDictionary();
    }

    private bool IsOutside(int pid, Dictionary<int, Entry> all)
    {
        for (var at = pid; at != Environment.ProcessId && all.TryGetValue(at, out var entry); at = entry.Parent)
        {
            if (outside.Contains(at))
                return true;
        }
        return false;
    }

    /// <summary>Все потомки этого процесса: родитель, время в тиках (своё и собранных детей), резидентная память в байтах.</summary>
    private static Dictionary<int, Entry> Tree() => OperatingSystem.IsMacOS() ? TreeMac() : TreeLinux();

    private static Dictionary<int, Entry> TreeMac()
    {
        var all = new Dictionary<int, Entry>();
        var queue = new Queue<int>([Environment.ProcessId]);
        var children = new int[1024];
        while (queue.TryDequeue(out var parent))
        {
            var bytes = ProcListChildPids(parent, children, children.Length * sizeof(int));
            var count = Math.Min(bytes / sizeof(int), children.Length);
            for (var i = 0; i < count; i++)
            {
                var pid = children[i];
                if (pid <= 0 || pid == Environment.ProcessId || all.ContainsKey(pid))
                    continue;
                var info = MacRusage(pid);
                all[pid] = new(parent, (long)(info.SelfTicks + info.ChildTicks), (long)info.Footprint);
                queue.Enqueue(pid);
            }
        }
        return all;
    }

    private static Dictionary<int, Entry> TreeLinux()
    {
        var page = Environment.SystemPageSize;
        var all = new Dictionary<int, Entry>();
        foreach (var folder in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(folder), out var pid) || pid == Environment.ProcessId)
                continue;
            var stat = Read(Path.Combine(folder, "stat"));
            // Имя процесса в скобках может содержать пробелы: поля считаются после последней скобки.
            var end = stat.LastIndexOf(')');
            if (end < 0)
                continue;
            var fields = stat[(end + 2)..].Split(' ');
            long Field(int number) => long.Parse(fields[number - 3], CultureInfo.InvariantCulture);
            // Поля proc(5): 4 — родитель, 14–17 — utime, stime, cutime, cstime, 24 — rss в страницах.
            all[pid] = new((int)Field(4), Field(14) + Field(15) + Field(16) + Field(17), Field(24) * page);
        }
        bool IsMine(int pid)
        {
            for (var (at, depth) = (pid, 0); depth < 64 && all.TryGetValue(at, out var entry); at = entry.Parent, depth++)
            {
                if (entry.Parent == Environment.ProcessId)
                    return true;
            }
            return false;
        }
        return all.Where(p => IsMine(p.Key)).ToDictionary();
    }

    public void Dispose()
    {
        // Узлы MSBuild, которые штатный restore оставил себе на следующий раз.
        var left = HasGroup ? File.ReadAllLines($"{Group("memory")}/cgroup.procs") : [.. Measured().Keys.Select(p => p.ToString(CultureInfo.InvariantCulture))];
        foreach (var line in left)
            Probe.Run("kill", [line], "/", seconds: 10);
    }

    private static (ulong SelfTicks, ulong ChildTicks, ulong Footprint) MacRusage(int pid)
    {
        var buffer = new ulong[64];
        if (ProcPidRusage(pid, 4, buffer) != 0)
            return (0, 0, 0);
        // rusage_info_v4: 16 байт uuid (2 ulong), затем поля user(0), system(1), phys_footprint(7), child_user(10), child_system(11).
        return (buffer[2] + buffer[3], buffer[12] + buffer[13], buffer[9]);
    }

    private static readonly double MacTickSeconds = OperatingSystem.IsMacOS() ? ReadMacTickSeconds() : 0;

    private static double ReadMacTickSeconds()
    {
        var timebase = new uint[2];
        MachTimebaseInfo(timebase);
        return Math.Max(timebase[0], 1u) / (double)Math.Max(timebase[1], 1u) / 1e9;
    }

    private const int SetChildSubreaper = 36, RusageChildren = -1, ClockTicks = 2;

    [DllImport("libc", EntryPoint = "prctl")]
    private static extern int Prctl(int option, ulong a, ulong b, ulong c, ulong d);

    /// <summary>struct rusage на 64-битном Linux: utime и stime (секунды, микросекунды), потом ещё 14 полей.</summary>
    [DllImport("libc", EntryPoint = "getrusage")]
    private static extern int Getrusage(int who, [Out] long[] usage);

    [DllImport("libc", EntryPoint = "sysconf")]
    private static extern long Sysconf(int name);

    [DllImport("libSystem.B.dylib", EntryPoint = "proc_listchildpids")]
    private static extern int ProcListChildPids(int ppid, [Out] int[] buffer, int buffersize);

    [DllImport("libSystem.B.dylib", EntryPoint = "proc_pid_rusage")]
    private static extern int ProcPidRusage(int pid, int flavor, [Out] ulong[] buffer);

    [DllImport("libSystem.B.dylib", EntryPoint = "mach_timebase_info")]
    private static extern int MachTimebaseInfo([Out] uint[] info);
}
