// Своя cgroup (v1 или v2 под root) либо метка окружения (без root), в которой живут Gradle, его демоны и рабочие процессы:
// время, процессор и память всего вместе. Память — сумма PSS всех процессов в один момент: общая страница посчитана один раз.

using System.Diagnostics;
using System.Globalization;

internal sealed record Command(string Program, string[] Arguments, string Directory, (string Name, string Value)[] Environment);

/// <param name="Pss">Пик суммы PSS за время команд, МБ.</param>
internal sealed record Outcome(int[] Codes, double Seconds, double Cpu, double Pss, string[] Outputs);

internal sealed class Box : IDisposable
{
    public const int LimitGb = 14;
    private const string Name = "sfah-kotlin";
    private const string TagName = "SFAH_BOX";
    private static readonly string[] Controllers = ["memory", "cpuacct"];
    private static readonly bool HasCgroupV1 = File.Exists("/sys/fs/cgroup/memory/memory.limit_in_bytes") && Environment.UserName == "root";
    private static readonly bool HasCgroupV2 = !HasCgroupV1 && File.Exists("/sys/fs/cgroup/cgroup.controllers") && Environment.UserName == "root";
    private static string? activeTag;
    private readonly Dictionary<string, string> home = [];
    private readonly string? homeV2;

    public Box()
    {
        if (HasCgroupV1)
        {
            foreach (var controller in Controllers)
            {
                var line = File.ReadLines("/proc/self/cgroup").First(l => l.Split(':')[1].Split(',').Contains(controller));
                home[controller] = $"/sys/fs/cgroup/{controller}{line.Split(':', 3)[2]}";
                Directory.CreateDirectory(Group(controller));
            }
            File.WriteAllText($"{Group("memory")}/memory.limit_in_bytes", $"{LimitGb}G");
        }
        else if (HasCgroupV2)
        {
            var line = File.ReadLines("/proc/self/cgroup").First(l => l.StartsWith("0::", StringComparison.Ordinal));
            homeV2 = $"/sys/fs/cgroup{line[3..]}";
            Directory.CreateDirectory(GroupV2);
            File.WriteAllText($"{GroupV2}/memory.max", $"{(long)LimitGb << 30}");
        }
        else
        {
            activeTag = $"{Environment.ProcessId}-{Guid.NewGuid():N}";
        }
        Kill();
        // Gradle берёт любой подходящий демон Kotlin на машине. Чужой работал бы вне коробки, и его память и процессор пропали бы из замера.
        if (Directory.GetDirectories("/proc").Any(p => int.TryParse(Path.GetFileName(p), out var pid) && Has(pid, "KotlinCompileDaemon")))
            throw new Refusal("на машине уже работает демон компилятора Kotlin, замер взял бы его: остановите его");
    }

    private static string Group(string controller) => $"/sys/fs/cgroup/{controller}/{Name}";
    private static string GroupV2 => $"/sys/fs/cgroup/{Name}";

    public static int[] Pids()
    {
        if (HasCgroupV1)
            return [.. File.ReadAllLines($"{Group("memory")}/cgroup.procs").Select(int.Parse)];
        if (HasCgroupV2)
            return [.. File.ReadAllLines($"{GroupV2}/cgroup.procs").Select(int.Parse)];
        if (activeTag is null)
            return [];
        var marker = $"{TagName}={activeTag}\0";
        var result = new List<int>();
        foreach (var entry in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(entry), out var pid) || pid == Environment.ProcessId)
                continue;
            try
            {
                if (File.ReadAllText($"{entry}/environ").Contains(marker, StringComparison.Ordinal))
                    result.Add(pid);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        return [.. result];
    }

    private static double Cpu()
    {
        if (HasCgroupV1)
            return double.Parse(File.ReadAllText($"{Group("cpuacct")}/cpuacct.usage"), CultureInfo.InvariantCulture) / 1e9;
        if (HasCgroupV2)
        {
            var line = File.ReadLines($"{GroupV2}/cpu.stat").First(l => l.StartsWith("usage_usec ", StringComparison.Ordinal));
            return double.Parse(line.Split(' ')[1], CultureInfo.InvariantCulture) / 1e6;
        }
        return 0;
    }

    private static double ProcessCpu(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            // Поля 11 и 12 после имени процесса: utime и stime в тиках ядра (100 Гц на Linux x64).
            return (double.Parse(fields[11], CultureInfo.InvariantCulture) + double.Parse(fields[12], CultureInfo.InvariantCulture)) / 100.0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or IndexOutOfRangeException)
        {
            return 0;
        }
    }

    /// <summary>Процесс рождается в коробке замера: с cgroup туда на время запуска переходит сама программа, без неё — наследуется метка окружения.</summary>
    public Process Start(Command command, bool input = false)
    {
        var start = new ProcessStartInfo(command.Program, command.Arguments)
        {
            WorkingDirectory = command.Directory, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input,
        };
        // Чистое окружение: прокси и JAVA_TOOL_OPTIONS этой машины замеру не нужны, он идёт без сети.
        start.Environment.Clear();
        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var (name, value) in new[] { ("PATH", "/usr/bin:/bin"), ("HOME", userHome), ("LANG", "C.UTF-8") }.Concat(command.Environment))
            start.Environment[name] = value;
        if (activeTag is not null)
            start.Environment[TagName] = activeTag;
        if (HasCgroupV1)
        {
            Move(Group);
            try { return Process.Start(start)!; }
            finally { Move(controller => home[controller]); }
        }
        if (HasCgroupV2)
        {
            File.WriteAllText($"{GroupV2}/cgroup.procs", $"{Environment.ProcessId}");
            try { return Process.Start(start)!; }
            finally { File.WriteAllText($"{homeV2}/cgroup.procs", $"{Environment.ProcessId}"); }
        }
        return Process.Start(start)!;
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

    /// <summary>Время, процессор и пик памяти коробки, пока идёт работа.</summary>
    public Outcome Measure(Func<(int[] Codes, string[] Outputs)> work)
    {
        var done = false;
        var peak = 0.0;
        var beforeCpu = new Dictionary<int, double>();
        var maxCpu = new Dictionary<int, double>();
        if (!HasCgroupV1 && !HasCgroupV2)
            foreach (var pid in Pids())
                beforeCpu[pid] = maxCpu[pid] = ProcessCpu(pid);
        void SampleCpu()
        {
            if (HasCgroupV1 || HasCgroupV2)
                return;
            foreach (var pid in Pids())
            {
                var used = ProcessCpu(pid);
                if (!maxCpu.TryGetValue(pid, out var known) || used > known)
                    maxCpu[pid] = used;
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
        var cpu = Cpu();
        var clock = Stopwatch.StartNew();
        sampler.Start();
        try
        {
            var (codes, outputs) = work();
            var seconds = clock.Elapsed.TotalSeconds;
            done = true;
            sampler.Join();
            SampleCpu();
            cpu = HasCgroupV1 || HasCgroupV2
                ? Cpu() - cpu
                : maxCpu.Sum(p => Math.Max(0, p.Value - beforeCpu.GetValueOrDefault(p.Key)));
            return new(codes, seconds, cpu, Math.Max(peak, Pss()), outputs);
        }
        finally
        {
            done = true;
            if (sampler.IsAlive)
                sampler.Join();
        }
    }

    /// <summary>Сумма PSS всех процессов коробки сейчас, МБ.</summary>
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

    /// <summary>Сколько процессов коробки запущено с этим словом в командной строке.</summary>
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

    /// <summary>Завершает всё, что осталось в коробке замера. Чужих процессов там нет.</summary>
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
        if (HasCgroupV1)
            foreach (var controller in Controllers)
                Directory.Delete(Group(controller));
        else if (HasCgroupV2)
            Directory.Delete(GroupV2);
        else
            activeTag = null;
    }
}
