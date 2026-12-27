// Одна сторона замера: команда и все процессы, которые она запустила. С root процессы собираются в одну группу cgroup v1 cpuacct:
// группа даёт и список процессов, и точное время процессора, даже для тех, кто жил доли секунды. Без root (или с PROFILE_SIDE_MODE=marks)
// процессы находятся по метке SFAH_PROFILE_SIDE в окружении: её наследуют все потомки, а время каждого берётся из /proc при опросе.
// Пределов у группы нет.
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

    /// <summary>Имя переменной, по которой без cgroup находят процессы замера. Её надо передавать командам вместе с остальным окружением.</summary>
    public const string MarkName = "SFAH_PROFILE_SIDE";

    /// <summary>Метка этого запуска программы: у двух замеров одновременно она разная.</summary>
    public static readonly string Mark = $"{Environment.ProcessId}-{Clock.Now:F0}";

    /// <summary>cgroup нужен root и доступная папка cpuacct. Иначе, или по PROFILE_SIDE_MODE=marks, процессы ищутся по метке.</summary>
    public static readonly bool UseCgroup = Linux.geteuid() == 0 && Directory.Exists("/sys/fs/cgroup/cpuacct")
        && Environment.GetEnvironmentVariable("PROFILE_SIDE_MODE") != "marks";

    private static Side? s_current;

    private readonly string _group;
    private readonly Thread _thread;
    private readonly List<Sample> _samples = [];
    private readonly Dictionary<int, (string Name, double Until)> _names = [];
    // Без cgroup: последнее известное время процессора каждого процесса. Процесс, который уже вышел, остаётся в сумме.
    private readonly Dictionary<int, double> _cpu = [];
    private Exception? _failure;
    private volatile bool _finished;

    public Side()
    {
        _group = $"/sys/fs/cgroup/cpuacct/profile-{Environment.ProcessId}-{Clock.Now:F0}";
        if (UseCgroup)
            Directory.CreateDirectory(_group);
        s_current = this;
        _thread = new Thread(Watch) { IsBackground = true, Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public static void Abort() => s_current?.Dispose();

    /// <summary>Программа, запущенная через эту команду, и все её потомки попадают в группу, или, без cgroup, наследуют метку.</summary>
    public string[] Inside(params string[] command) => UseCgroup
        ? ["-c", $"echo $$ > {_group}/cgroup.procs && exec \"$@\"", "sh", .. command]
        : ["-c", "exec \"$@\"", "sh", .. command];

    /// <summary>Процессор, в секундах: точный из cpuacct, а без cgroup сумма последних известных значений по процессам.</summary>
    public double Cpu
    {
        get
        {
            if (UseCgroup)
                return long.Parse(File.ReadAllText(Path.Combine(_group, "cpuacct.usage")), CultureInfo.InvariantCulture) / 1e9;
            lock (_cpu)
                return _cpu.Values.Sum();
        }
    }

    private int[] Pids => UseCgroup
        ? [.. File.ReadAllLines(Path.Combine(_group, "cgroup.procs")).Select(int.Parse)]
        : [.. Proc.All().Where(Marked)];

    /// <summary>Есть ли у процесса метка этого запуска в окружении. Чужие процессы, которые нельзя прочитать, метку не имеют.</summary>
    private static bool Marked(int pid)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/environ").Contains($"{MarkName}={Mark}\0", StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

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
                    {
                        seen.Add((name, memory[0] + memory[2], memory[1]));
                        if (!UseCgroup && Proc.CpuSecondsOrNull(pid) is { } cpu)
                        {
                            lock (_cpu)
                                _cpu[pid] = cpu;
                        }
                    }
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
        if (UseCgroup)
            Directory.Delete(_group);
    }
}
