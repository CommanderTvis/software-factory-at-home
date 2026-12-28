// Песочница замера, в которой живут Gradle, его демоны и наш демон: время, процессор и память всего вместе.
// Под root на Linux с cgroup v1 используется своя cgroup с пределом памяти; иначе процессы узнаются по метке SFAH_BOX в окружении.
// Память — сумма PSS всех процессов в один момент: страница, общая для нескольких процессов, посчитана один раз.

using System.Diagnostics;
using System.Globalization;

internal sealed record Command(string Program, string[] Arguments, string Directory, (string Name, string Value)[] Environment);

/// <param name="Pss">Пик суммы PSS за время команд, МБ.</param>
internal sealed record Outcome(int[] Codes, double Seconds, double Cpu, double Pss, string[] Outputs);

internal sealed class Box : IDisposable
{
    public const int LimitGb = 14;
    private const string Name = "sfah-kotlin";
    private static readonly string[] Controllers = ["memory", "cpuacct"];
    private static readonly bool UseCgroup = File.Exists("/sys/fs/cgroup/memory/memory.limit_in_bytes") && Environment.UserName == "root";
    private static readonly string Tag = $"SFAH_BOX=gradle/restore-{Environment.ProcessId}";
    private readonly Dictionary<string, string> home = [];

    public static string MemoryLimit => UseCgroup ? $"{LimitGb}" : "vm";

    public Box()
    {
        if (UseCgroup)
        {
            foreach (var controller in Controllers)
            {
                var line = File.ReadLines("/proc/self/cgroup").First(l => l.Split(':')[1].Split(',').Contains(controller));
                home[controller] = $"/sys/fs/cgroup/{controller}{line.Split(':', 3)[2]}";
                Directory.CreateDirectory(Group(controller));
            }
            File.WriteAllText($"{Group("memory")}/memory.limit_in_bytes", $"{LimitGb}G");
        }
        Kill();
        // Gradle берёт любой подходящий демон Kotlin на машине. Чужой работал бы вне замера, и его память и процессор пропали бы.
        if (Directory.GetDirectories("/proc").Any(p => int.TryParse(Path.GetFileName(p), out var pid) && Has(pid, "KotlinCompileDaemon")))
            throw new Refusal("на машине уже работает демон компилятора Kotlin, замер взял бы его: остановите его");
    }

    private static string Group(string controller) => $"/sys/fs/cgroup/{controller}/{Name}";

    private static readonly Dictionary<(int Pid, long Start), bool> TaggedCache = [];

    public static int[] Pids()
    {
        if (UseCgroup)
            return [.. File.ReadAllLines($"{Group("memory")}/cgroup.procs").Select(int.Parse)];
        List<int> found = [];
        foreach (var dir in Directory.GetDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid) || pid <= 0 || pid == Environment.ProcessId)
                continue;
            if (SelfCpu(pid) is not { } info)
                continue;
            var key = (pid, info.Start);
            bool isOurs;
            lock (TaggedCache)
            {
                if (!TaggedCache.TryGetValue(key, out isOurs))
                    TaggedCache[key] = isOurs = Tagged(pid);
            }
            if (isOurs)
                found.Add(pid);
        }
        return [.. found];
    }

    private static bool Tagged(int pid)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/environ").Split('\0').Contains(Tag);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static double Cpu() => double.Parse(File.ReadAllText($"{Group("cpuacct")}/cpuacct.usage"), CultureInfo.InvariantCulture) / 1e9;

    /// <summary>Процессное время одного процесса (без детей) и время его запуска из /proc/pid/stat.</summary>
    private static (long Start, double Cpu)? SelfCpu(int pid)
    {
        try
        {
            var text = File.ReadAllText($"/proc/{pid}/stat");
            var end = text.LastIndexOf(')');
            if (end < 0 || end + 2 >= text.Length)
                return null;
            var fields = text[(end + 2)..].Split(' ');
            // После имени: 0=state, 11=utime, 12=stime, 19=starttime.
            var ticks = long.Parse(fields[11], CultureInfo.InvariantCulture) + long.Parse(fields[12], CultureInfo.InvariantCulture);
            var start = long.Parse(fields[19], CultureInfo.InvariantCulture);
            return (start, ticks / 100.0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Процесс рождается в песочнице замера.</summary>
    public Process Start(Command command, bool input = false)
    {
        var start = new ProcessStartInfo(command.Program, command.Arguments)
        {
            WorkingDirectory = command.Directory, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input,
        };
        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // Чистое окружение: прокси и JAVA_TOOL_OPTIONS этой машины замеру не нужны, он идёт через зеркало.
        start.Environment.Clear();
        foreach (var (name, value) in new[] { ("PATH", "/usr/bin:/bin"), ("HOME", string.IsNullOrEmpty(userHome) ? "/root" : userHome), ("LANG", "C.UTF-8"), ("SFAH_BOX", Tag["SFAH_BOX=".Length..]) }.Concat(command.Environment))
            start.Environment[name] = value;
        if (!UseCgroup)
            return Process.Start(start)!;
        Move(Group);
        try
        {
            return Process.Start(start)!;
        }
        finally
        {
            Move(controller => home[controller]);
        }
    }

    private static void Move(Func<string, string> group)
    {
        foreach (var controller in Controllers)
            File.WriteAllText($"{group(controller)}/cgroup.procs", $"{Environment.ProcessId}");
    }

    /// <summary>Запускает команды одновременно и ждёт все. Время — до конца последней.</summary>
    public Outcome Run(params Command[] commands) => Measure(() =>
    {
        var processes = commands.Select(c => Start(c)).ToArray();
        var outputs = processes.Select(p => p.StandardOutput.ReadToEndAsync()).ToArray();
        var errors = processes.Select(p => p.StandardError.ReadToEndAsync()).ToArray();
        foreach (var process in processes)
            if (!process.WaitForExit(TimeSpan.FromMinutes(15)))
                throw new Refusal("команда не завершилась за 15 минут");
        return ([.. processes.Select(p => p.ExitCode)], [.. outputs.Zip(errors, (o, e) => o.Result + e.Result)]);
    });

    /// <summary>Время, процессор и пик памяти песочницы, пока идёт работа.</summary>
    public Outcome Measure(Func<(int[] Codes, string[] Outputs)> work)
    {
        var done = false;
        var peak = 0.0;
        var before = new Dictionary<(int Pid, long Start), double>();
        var seen = new Dictionary<(int Pid, long Start), double>();
        void SampleCpu()
        {
            if (UseCgroup)
                return;
            foreach (var pid in Pids())
                if (SelfCpu(pid) is { } info)
                    lock (seen)
                    {
                        var key = (pid, info.Start);
                        seen[key] = Math.Max(seen.GetValueOrDefault(key), info.Cpu);
                    }
        }
        if (!UseCgroup)
        {
            foreach (var pid in Pids())
                if (SelfCpu(pid) is { } info)
                {
                    before[(pid, info.Start)] = info.Cpu;
                    seen[(pid, info.Start)] = info.Cpu;
                }
        }
        var sampler = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                var started = Stopwatch.GetTimestamp();
                peak = Math.Max(peak, Pss());
                SampleCpu();
                // Чтение smaps_rollup большого процесса дорогое, поэтому оно занимает не больше двадцатой доли одного ядра.
                Thread.Sleep(Stopwatch.GetElapsedTime(started) * 19 + TimeSpan.FromMilliseconds(20));
            }
        });
        var cpu = UseCgroup ? Cpu() : 0.0;
        var clock = Stopwatch.StartNew();
        sampler.Start();
        try
        {
            var (codes, outputs) = work();
            var seconds = clock.Elapsed.TotalSeconds;
            if (UseCgroup)
                cpu = Cpu() - cpu;
            else
            {
                SampleCpu();
                lock (seen)
                    cpu = seen.Sum(p => p.Value - before.GetValueOrDefault(p.Key));
            }
            return new(codes, seconds, cpu, Math.Max(peak, Pss()), outputs);
        }
        finally
        {
            done = true;
            sampler.Join();
        }
    }

    /// <summary>Сумма PSS всех процессов песочницы сейчас, МБ.</summary>
    public static double Pss() => Pids().Where(pid => pid != Environment.ProcessId).Sum(pid =>
    {
        try
        {
            var line = File.ReadLines($"/proc/{pid}/smaps_rollup").FirstOrDefault(l => l.StartsWith("Pss:", StringComparison.Ordinal));
            return line is null ? 0 : double.Parse(line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    });

    /// <summary>Сколько процессов песочницы запущено с этим словом в командной строке.</summary>
    public static int Count(string word) => Pids().Count(pid => Has(pid, word));

    private static bool Has(int pid, string word)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/cmdline").Contains(word, StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Завершает всё, что осталось в песочнице замера. Чужих процессов там нет.</summary>
    public static void Kill()
    {
        for (var i = 0; Pids() is { Length: > 0 } pids; i++)
        {
            if (i > 200)
                throw new Refusal("процессы замера не завершаются");
            foreach (var pid in pids)
                try
                {
                    Process.GetProcessById(pid).Kill();
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException)
                {
                }
            Thread.Sleep(50);
        }
    }

    public void Dispose()
    {
        Kill();
        if (UseCgroup)
            foreach (var controller in Controllers)
                Directory.Delete(Group(controller));
    }
}
