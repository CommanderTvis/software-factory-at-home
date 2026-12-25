// Запуск программ, cgroup стенда и показания ядра.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

internal static class Shell
{
    /// <summary>Вывод программы. Отказ, если код не 0.</summary>
    public static string Output(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
        var text = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return process.ExitCode == 0 ? text : throw new Refusal($"{program} {string.Join(' ', arguments)}: код {process.ExitCode}");
    }

    public static void Git(string folder, params string[] arguments) => Output("git", ["-C", folder, .. arguments]);

    public static double AllocatedMb(string folder) => int.Parse(Output("du", "-sk", folder).Split('\t', ' ')[0], CultureInfo.InvariantCulture) / 1024.0;

    /// <summary>Время, которое забрал гипервизор, и всё время процессоров.</summary>
    public static (long Stolen, long All) Steal()
    {
        var fields = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(long.Parse).ToArray();
        return (fields[7], fields.Take(8).Sum());
    }

    /// <summary>Серверы сборки вне стенда забрали бы работу на себя, и она выпала бы из замера.</summary>
    public static string[] AlienServers(Cgroup cgroup)
    {
        var own = cgroup.Pids();
        var found = new List<string>();
        foreach (var folder in Directory.GetDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(folder), out var pid) || own.Contains(pid))
                continue;
            try
            {
                var line = File.ReadAllText(Path.Combine(folder, "cmdline")).Replace('\0', ' ');
                if (line.Contains("VBCSCompiler", StringComparison.Ordinal) || line.Contains("/nodemode:", StringComparison.Ordinal) || line.Contains("sfah-worker-roslyn", StringComparison.Ordinal))
                    found.Add($"{pid} {line[..Math.Min(100, line.Length)]}");
            }
            catch (IOException)
            {
                // Процесс успел завершиться.
            }
        }
        return [.. found];
    }
}

/// <summary>Одна cgroup на весь запуск: страничный кэш, прочитанный прогревом, остаётся на её счету.</summary>
internal sealed class Cgroup
{
    public const long Mb = 1 << 20;
    private const string Memory = "/sys/fs/cgroup/memory/sfah-bench", Cpu = "/sys/fs/cgroup/cpuacct/sfah-bench";

    public Cgroup(int capMb)
    {
        Directory.CreateDirectory(Memory);
        Directory.CreateDirectory(Cpu);
        Kill();
        File.WriteAllText($"{Memory}/memory.limit_in_bytes", $"{capMb * Mb}");
    }

    /// <summary>Запускает программу внутри группы: оболочка входит в неё до exec, поэтому все потомки тоже там.</summary>
    /// <param name="log">Файл для обоих выводов. Без него стандартный вывод отдаётся вызвавшему.</param>
    public static Process Start(IEnumerable<string> command, string folder, IReadOnlyDictionary<string, string> environment, string? log = null)
    {
        var enter = $"echo $$ > {Memory}/cgroup.procs && echo $$ > {Cpu}/cgroup.procs && log=$1 && shift && ";
        var start = new ProcessStartInfo("/bin/sh", ["-c", enter + (log is null ? "exec \"$@\" 2>/dev/null </dev/null" : "exec \"$@\" >\"$log\" 2>&1 </dev/null"), "sh", log ?? "", .. command])
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = log is null,
        };
        start.Environment.Clear();
        foreach (var (name, value) in environment)
            start.Environment[name] = value;
        return Process.Start(start)!;
    }

    public HashSet<int> Pids() => [.. new[] { Memory, Cpu }.SelectMany(path => File.ReadAllLines($"{path}/cgroup.procs")).Select(int.Parse)];

    public void Kill()
    {
        var clock = Stopwatch.StartNew();
        while (Pids() is { Count: > 0 } pids)
        {
            foreach (var pid in pids)
                _ = Signal(pid, 9);
            if (clock.Elapsed.TotalSeconds > 60)
                throw new Refusal($"процессы стенда не завершаются: {string.Join(", ", pids.Order())}");
            Thread.Sleep(100);
        }
    }

    public double CpuSeconds() => long.Parse(File.ReadAllText($"{Cpu}/cpuacct.usage"), CultureInfo.InvariantCulture) / 1e9;

    /// <summary>Память процессов: анонимная и отображённые файлы. Общая страница посчитана один раз.</summary>
    public double MemoryMb()
    {
        var stat = File.ReadAllLines($"{Memory}/memory.stat").Select(line => line.Split(' ')).ToDictionary(f => f[0], f => long.Parse(f[1], CultureInfo.InvariantCulture));
        return (stat["total_rss"] + stat["total_mapped_file"]) / (double)Mb;
    }

    public int OomKills() => int.Parse(Regex.Match(File.ReadAllText($"{Memory}/memory.oom_control"), @"oom_kill (\d+)").Groups[1].Value, CultureInfo.InvariantCulture);

    public void ResetTotal() => File.WriteAllText($"{Memory}/memory.max_usage_in_bytes", "0");

    /// <summary>Верхняя граница: вместе со страничным кэшем, который ядро отдаёт по первому требованию.</summary>
    public double TotalPeakMb() => long.Parse(File.ReadAllText($"{Memory}/memory.max_usage_in_bytes"), CultureInfo.InvariantCulture) / (double)Mb;

    public void Close()
    {
        Kill();
        Directory.Delete(Memory);
        Directory.Delete(Cpu);
    }

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int Signal(int pid, int signal);
}

/// <summary>Пик памяти группы, замер каждые 0,1 с.</summary>
internal sealed class Sampler : IDisposable
{
    private readonly ManualResetEventSlim stop = new();
    private readonly Thread thread;

    public Sampler(Cgroup cgroup)
    {
        thread = new Thread(() =>
        {
            do
                Peak = Math.Max(Peak, cgroup.MemoryMb());
            while (!stop.Wait(100));
        });
        thread.Start();
    }

    public double Peak { get; private set; }

    public void Dispose()
    {
        stop.Set();
        thread.Join();
    }
}
