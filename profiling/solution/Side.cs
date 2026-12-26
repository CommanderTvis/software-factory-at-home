// Одна сторона замера: команда и все процессы, которые она запустила, в одной группе cgroup. Группа даёт и список процессов,
// и точное время процессора, даже для тех, кто жил доли секунды. Пределов у группы нет.
using System.Globalization;

/// <summary>Память одного вида процессов в момент опроса: сколько их и сколько у них своей памяти, в байтах.</summary>
internal sealed record Kind(string Name, int Count, long Bytes);

/// <summary>Опрос. Файлы среды .NET у всех процессов одни, поэтому они посчитаны один раз по самому большому процессу.</summary>
internal sealed record Sample(double At, Kind[] Kinds, long Files)
{
    public long Total => Files + Kinds.Sum(k => k.Bytes);
}

/// <summary>Один ответ: какой агент, какой шаг, когда начал и кончил.</summary>
internal sealed record Answer(string Step, int Agent, double Start, double End);

/// <summary>Шаг: одна команда или две сразу. В <paramref name="Alive"/> то, что осталось работать через полторы секунды после ответа.</summary>
internal sealed record Stage(string Step, double Start, double End, double Cpu, double Steal, Sample[] Samples, Sample Alive);

internal sealed class Side : IDisposable
{
    private const double Interval = 0.05;
    private const long Cap = 14_000L << 20;

    private static Side? s_current;

    private readonly string _group;
    private readonly Thread _thread;
    private readonly List<Sample> _samples = [];
    private readonly Dictionary<int, (string Name, double Until)> _names = [];
    private Exception? _failure;
    private volatile bool _finished;

    public Side()
    {
        _group = $"/sys/fs/cgroup/cpuacct/profile-{Environment.ProcessId}-{Clock.Now:F0}";
        Directory.CreateDirectory(_group);
        s_current = this;
        _thread = new Thread(Watch) { IsBackground = true, Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public static void Abort() => s_current?.Dispose();

    /// <summary>Программа, запущенная через эту команду, и все её потомки попадают в группу.</summary>
    public string[] Inside(params string[] command) => ["-c", $"echo $$ > {_group}/cgroup.procs && exec \"$@\"", "sh", .. command];

    public double Cpu => long.Parse(File.ReadAllText(Path.Combine(_group, "cpuacct.usage")), CultureInfo.InvariantCulture) / 1e9;

    private int[] Pids => [.. File.ReadAllLines(Path.Combine(_group, "cgroup.procs")).Select(int.Parse)];

    public Sample[] Between(double start, double end)
    {
        if (_failure is not null)
            throw new Refusal($"опрос прерван: {_failure}");
        lock (_samples)
            return [.. _samples.Where(s => s.At >= start && s.At <= end)];
    }

    private void Watch()
    {
        try
        {
            while (!_finished)
            {
                var at = Clock.Now;
                var seen = new List<(string Name, long Own, long Files)>();
                foreach (var pid in Pids)
                {
                    if (Proc.Memory(pid) is { } memory && Name(pid, at) is { } name)
                        seen.Add((name, memory[0] + memory[2], memory[1]));
                }
                var files = seen.GroupBy(p => p.Name.StartsWith("sfah ", StringComparison.Ordinal)).Sum(g => g.Max(p => p.Files));
                var sample = new Sample(at, [.. seen.GroupBy(p => p.Name).Select(g => new Kind(g.Key, g.Count(), g.Sum(p => p.Own)))], files);
                lock (_samples)
                    _samples.Add(sample);
                if (sample.Total > Cap)
                {
                    foreach (var pid in Pids)
                        Linux.Signal(pid, Linux.Kill);
                    throw new Refusal("процессы превысили предел памяти замера");
                }
                if (Interval - (Clock.Now - at) is > 0 and var left)
                    _ = Linux.usleep((uint)(left * 1e6));
            }
        }
        catch (Exception e)
        {
            _failure = e;
        }
    }

    // Между fork и exec процесс выглядит как родитель, поэтому первые две секунды имя уточняется.
    private string? Name(int pid, double at)
    {
        if (_names.TryGetValue(pid, out var known) && at > known.Until)
            return known.Name;
        var command = Proc.Command(pid);
        if (command.Length < 2)
            return null;
        bool Has(string part) => command.Any(a => a.Contains(part, StringComparison.Ordinal));
        var name = Has("VBCSCompiler") ? "compiler server" : Has("/csc.dll") || Has("/csc") && !Has("sfah") ? "csc" : Has("sfah-worker-roslyn") ? "worker"
            : command[0].EndsWith("/sfah-csc", StringComparison.Ordinal) ? command[1] == "daemon" ? "sfah daemon" : "sfah client"
            : command[0].EndsWith("/sfah", StringComparison.Ordinal) ? command[1] == "daemon" ? "sfah daemon" : "sfah client"
            : Has("memprofile.dll") ? "errors-only compiler" : Has("nodemode:") ? "MSBuild node" : command.Contains("msbuild") || Has("/MSBuild.dll") ? "MSBuild"
            : command.Contains("build") ? "dotnet build" : "other tools";
        _names[pid] = (name, known.Until > 0 ? known.Until : at + 2);
        return name;
    }

    public void Dispose()
    {
        _finished = true;
        _thread.Join();
        s_current = null;
        while (Pids is { Length: > 0 } left)
        {
            foreach (var pid in left)
                Linux.Signal(pid, Linux.Kill);
            Thread.Sleep(50);
        }
        Directory.Delete(_group);
    }
}
