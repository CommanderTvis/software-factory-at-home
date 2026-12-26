// Своя cgroup v1 с пределом памяти, в которой живут Gradle, его демоны и наш демон: время, процессор и память всего вместе.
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
    private readonly Dictionary<string, string> home = [];

    public Box()
    {
        if (!File.Exists("/sys/fs/cgroup/memory/memory.limit_in_bytes") || Environment.UserName != "root")
            throw new Refusal("для замера нужны Linux с cgroup v1 (memory и cpuacct) и root");
        foreach (var controller in Controllers)
        {
            var line = File.ReadLines("/proc/self/cgroup").First(l => l.Split(':')[1].Split(',').Contains(controller));
            home[controller] = $"/sys/fs/cgroup/{controller}{line.Split(':', 3)[2]}";
            Directory.CreateDirectory(Group(controller));
        }
        File.WriteAllText($"{Group("memory")}/memory.limit_in_bytes", $"{LimitGb}G");
        Kill();
        // Gradle берёт любой подходящий демон Kotlin на машине. Чужой работал бы вне cgroup, и его память и процессор пропали бы из замера.
        if (Directory.GetDirectories("/proc").Any(p => int.TryParse(Path.GetFileName(p), out var pid) && Has(pid, "KotlinCompileDaemon")))
            throw new Refusal("на машине уже работает демон компилятора Kotlin, замер взял бы его: остановите его");
    }

    private static string Group(string controller) => $"/sys/fs/cgroup/{controller}/{Name}";

    public static int[] Pids() => [.. File.ReadAllLines($"{Group("memory")}/cgroup.procs").Select(int.Parse)];

    private static double Cpu() => double.Parse(File.ReadAllText($"{Group("cpuacct")}/cpuacct.usage"), CultureInfo.InvariantCulture) / 1e9;

    /// <summary>Процесс рождается в cgroup замера: на время запуска туда переходит сама программа.</summary>
    public Process Start(Command command, bool input = false)
    {
        var start = new ProcessStartInfo(command.Program, command.Arguments)
        {
            WorkingDirectory = command.Directory, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input,
        };
        // Чистое окружение: прокси и JAVA_TOOL_OPTIONS этой машины замеру не нужны, он идёт без сети.
        start.Environment.Clear();
        foreach (var (name, value) in new[] { ("PATH", "/usr/bin:/bin"), ("HOME", "/root"), ("LANG", "C.UTF-8") }.Concat(command.Environment))
            start.Environment[name] = value;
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

    /// <summary>Время, процессор и пик памяти cgroup, пока идёт работа.</summary>
    public Outcome Measure(Func<(int[] Codes, string[] Outputs)> work)
    {
        var done = false;
        var peak = 0.0;
        var sampler = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                var started = Stopwatch.GetTimestamp();
                peak = Math.Max(peak, Pss());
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
            cpu = Cpu() - cpu;
            return new(codes, seconds, cpu, Math.Max(peak, Pss()), outputs);
        }
        finally
        {
            done = true;
            sampler.Join();
        }
    }

    /// <summary>Сумма PSS всех процессов cgroup сейчас, МБ.</summary>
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

    /// <summary>Сколько процессов cgroup запущено с этим словом в командной строке.</summary>
    public static int Count(string word) => Pids().Count(pid => Has(pid, word));

    private static bool Has(int pid, string word)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/cmdline").Contains(word, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Завершает всё, что осталось в cgroup замера. Чужих процессов там нет.</summary>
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
        foreach (var controller in Controllers)
            Directory.Delete(Group(controller));
    }
}
