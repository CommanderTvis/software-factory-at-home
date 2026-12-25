// Запуск команд в своей cgroup v1 с пределом памяти: время, процессор, пик памяти всего дерева процессов, что осталось после.
// RSS берётся из VmHWM ядра и суммы по дереву каждые 5 мс, PSS из smaps_rollup: общая страница двух процессов посчитана один раз.
#:include Checkers.cs

using System.Diagnostics;
using System.Globalization;

/// <param name="Rss">Пик RSS дерева, МБ. У нескольких команд сразу это сумма их пиков.</param>
/// <param name="Pss">Пик суммы PSS всех процессов в один момент, МБ. 0, если не просили.</param>
/// <param name="Left">Сколько процессов осталось после команды.</param>
internal sealed record Result(string Status, double Seconds, double Cpu, double Rss, double Pss, int Left, string[] Outputs);

/// <summary>Память процесса, МБ: вся, своя (куча и стеки) и отображённые файлы, где общие страницы поделены.</summary>
internal readonly record struct Memory(double Rss, double Pss, double Anonymous, double Files)
{
    public static Memory operator +(Memory a, Memory b) => new(a.Rss + b.Rss, a.Pss + b.Pss, a.Anonymous + b.Anonymous, a.Files + b.Files);
}

internal sealed class Box : IDisposable
{
    public const int LimitGb = 14;
    private const string Name = "sfah-typescript";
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
    }

    private static string Group(string controller) => $"/sys/fs/cgroup/{controller}/{Name}";

    public static int[] Pids() => [.. File.ReadAllLines($"{Group("memory")}/cgroup.procs").Select(int.Parse)];

    public static double Cpu() => double.Parse(File.ReadAllText($"{Group("cpuacct")}/cpuacct.usage"), CultureInfo.InvariantCulture) / 1e9;

    /// <summary>Процесс рождается в cgroup замера: на время запуска туда переходит сама программа.</summary>
    public Process Start(Command command, bool input = false)
    {
        var start = new ProcessStartInfo(command.Program, command.Arguments)
        {
            WorkingDirectory = command.Directory, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input,
        };
        // Чистое окружение: под агентом bun меняет вид вывода, а чужие NODE_OPTIONS и TSRS_* изменили бы замер.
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
    public Result Run(Command[] commands, bool pss, int limitSeconds = 900)
    {
        if (Pids().Length > 0)
            throw new Refusal("в cgroup замера остались процессы от прошлой команды");
        var cpu = Cpu();
        var clock = Stopwatch.StartNew();
        var processes = commands.Select(c => Start(c)).ToArray();
        var outputs = processes.Select(p => p.StandardOutput.ReadToEndAsync()).ToArray();
        var errors = processes.Select(p => p.StandardError.ReadToEndAsync()).ToArray();
        var done = false;
        var peaks = new Dictionary<int, double>();
        double sum = 0, shared = 0;
        var rss = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                var now = 0.0;
                foreach (var pid in Pids())
                    if (pid != Environment.ProcessId && Status(pid) is var (current, peak))
                    {
                        // У завершающегося процесса строк о памяти уже нет, прежний пик не затирается.
                        peaks[pid] = Math.Max(peaks.GetValueOrDefault(pid), peak);
                        now += current;
                    }
                sum = Math.Max(sum, now);
                Thread.Sleep(5);
            }
        });
        var proportional = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                var started = Stopwatch.GetTimestamp();
                shared = Math.Max(shared, Pids().Where(pid => pid != Environment.ProcessId).Sum(pid => Now(pid).Pss));
                // Чтение smaps_rollup большого процесса дорогое, поэтому оно занимает не больше десятой доли одного ядра.
                Thread.Sleep(Stopwatch.GetElapsedTime(started) * 9 + TimeSpan.FromMilliseconds(5));
            }
        });
        rss.Start();
        if (pss)
            proportional.Start();
        var inTime = processes.All(p => p.WaitForExit(Math.Max(1, limitSeconds * 1000 - (int)clock.ElapsedMilliseconds)));
        var seconds = clock.Elapsed.TotalSeconds;
        done = true;
        rss.Join();
        if (pss)
            proportional.Join();
        cpu = Cpu() - cpu;
        Thread.Sleep(200);
        var left = Pids().Length;
        Kill();
        Task.WaitAll([.. outputs, .. errors]);
        var status = !inTime ? "timeout"
            : processes.Any(p => p.ExitCode == 137) ? "oom"
            : errors.Any(e => e.Result.Contains("heap out of memory")) ? "heap"
            : processes.All(p => p.ExitCode is 0 or 1 or 2) ? "ok" : $"exit{processes.First(p => p.ExitCode is not (0 or 1 or 2)).ExitCode}";
        // У одного процесса пик точный, из ядра. У дерева из нескольких — сумма в один момент.
        var total = commands.Length > 1 ? peaks.Values.Sum() : Math.Max(sum, peaks.Values.DefaultIfEmpty().Max());
        return new(status, seconds, cpu, total, shared, left, [.. outputs.Select(o => o.Result)]);
    }

    private static (double Current, double Peak)? Status(int pid)
    {
        try
        {
            double current = 0, peak = 0;
            foreach (var line in File.ReadLines($"/proc/{pid}/status"))
                if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
                    peak = Kb(line);
                else if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                    current = Kb(line);
            return (current, peak);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Память всех процессов в cgroup сейчас.</summary>
    public static Memory Now() => Pids().Select(Now).Aggregate(default(Memory), (a, b) => a + b);

    private static Memory Now(int pid)
    {
        try
        {
            double rss = 0, pss = 0, anonymous = 0;
            foreach (var line in File.ReadLines($"/proc/{pid}/smaps_rollup"))
                switch (line.Split(':')[0])
                {
                    case "Rss": rss = Kb(line); break;
                    case "Pss": pss = Kb(line); break;
                    case "Pss_Anon": anonymous = Kb(line); break;
                }
            return new(rss, pss, anonymous, pss - anonymous);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    private static double Kb(string line) => double.Parse(line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024;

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
