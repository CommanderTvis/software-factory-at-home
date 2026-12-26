// Два агента работают сразу: каждый компилирует своё рабочее дерево проекта. Второе дерево отличается правкой одного метода.
// Оба начинают в один момент, когда ничего не запущено. Получив оба ответа, каждый правит тело ещё одного метода у себя,
// и оба компилируют снова. Память — сумма всех процессов стороны: компиляторов, демона и клиентов.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

/// <summary>Одна компиляция одного агента. Время в секундах монотонных часов.</summary>
internal sealed record AgentRequest(int Agent, int Step, double Start, double End);

/// <summary>Процесс стороны: компилятор, демон или клиент. Память и состав лежат в <see cref="Data"/>.</summary>
internal sealed class AgentProcess
{
    public required string Name { get; set; }
    public required string Program { get; set; }
    public required Scenario Data { get; set; }
    public bool IsCompiler => Name.StartsWith("compiler", StringComparison.Ordinal);
}

internal sealed class AgentRun
{
    public double Started { get; set; }
    public double Ended { get; set; }
    public double Steal { get; set; }
    public List<AgentRequest> Requests { get; set; } = [];
    public List<AgentProcess> Processes { get; set; } = [];
    public List<double[]> Pauses { get; set; } = [];

    /// <summary>Начала разбора проекта стоковым компилятором и состояния очереди демона: шаг, работает, ждёт.</summary>
    public List<double> Parses { get; set; } = [];
    public List<int[]> Queue { get; set; } = [];
    public double Cpu => Processes.Sum(p => p.Data.Cpu);

    /// <summary>Общие вехи обеих сторон. По ним состав из прогона со снимками переносится на прогон без помех.</summary>
    public static readonly string[] Landmarks = ["start", "first answer", "both answered", "first answer after edit"];

    /// <param name="agent">Чьи ответы брать: у отдельного процесса один агент, у общего (0) оба.</param>
    public Dictionary<string, double> Hits(int agent)
    {
        double End(int step) => Requests.Where(r => r.Step == step && (agent == 0 || r.Agent == agent)).Min(r => r.End);
        return new() { [Landmarks[1]] = End(1), [Landmarks[2]] = Requests.Where(r => r.Step == 2).Min(r => r.Start), [Landmarks[3]] = End(2) };
    }

    /// <summary>Работали ли оба запроса шага сразу. У стока видно по началу разбора второго проекта, у демона по его очереди.</summary>
    public string Mode(int step)
    {
        var requests = Requests.Where(r => r.Step == step).ToArray();
        var (start, end) = (requests.Min(r => r.Start), requests.Min(r => r.End));
        if (Parses.Count > 0)
            return Parses.Count(at => at >= start && at < end) >= 2 ? "parallel" : "one after another";
        var seen = Queue.Where(q => q[0] == step).ToArray();
        return seen.Any(q => q[2] > 0) ? "queued" : seen.Any(q => q[1] > 1) ? "parallel" : "not observed";
    }
}

/// <summary>Наблюдает за всеми процессами, у которых в окружении есть метка стороны.</summary>
internal sealed class SideWatcher
{
    public const string Mark = "PROFILE_SIDE";
    private const double Interval = 0.02;

    private readonly string _mark;
    private readonly Marks? _marks;
    private readonly bool _sfah;
    private readonly Thread _thread;
    private readonly HashSet<int> _foreign;
    private readonly Dictionary<int, double> _seen = [];
    private readonly Dictionary<int, AgentProcess> _known = [];
    private readonly (long Stolen, long Total) _machine = Proc.MachineTime();
    private Exception? _failure;
    private volatile bool _finished;

    public AgentRun Result { get; } = new();

    public SideWatcher(string mark, Marks? marks, bool sfah)
    {
        _sfah = sfah;
        (_mark, _marks) = ($"{Mark}={mark}", marks);
        _foreign = [.. Proc.All()];
        Result.Started = Clock.Now;
        _thread = new Thread(Watch) { IsBackground = true, Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public (int Pid, AgentProcess Process)[] Processes
    {
        get { lock (_known) return [.. _known.Select(p => (p.Key, p.Value))]; }
    }

    private void Watch()
    {
        var parses = _marks?.Read().GetValueOrDefault("parse") ?? 0;
        try
        {
            while (!_finished)
            {
                var at = Clock.Now;
                foreach (var pid in Proc.All())
                {
                    if (!_foreign.Contains(pid) && (!_known.ContainsKey(pid) || at - _seen[pid] < 0.5))
                        Recognize(pid, at);
                }
                long total = 0;
                foreach (var (pid, process) in _known)
                {
                    var memory = Proc.Memory(pid);
                    total += memory?.Sum() ?? 0;
                    process.Data.Rows.Add(memory is null ? [at, 0, 0, 0] : [at, memory[0], memory[1], memory[2]]);
                    if (memory is not null)
                    {
                        try { process.Data.Cpu = Proc.CpuSeconds(pid); }
                        catch (IOException) { }
                    }
                }
                if (total > 13_000L << 20)
                {
                    foreach (var pid in _known.Keys)
                        Linux.Signal(pid, Linux.Kill);
                    throw new Refusal("процессы превысили предел памяти замера");
                }
                for (var now = _marks?.Read().GetValueOrDefault("parse") ?? 0; parses < now; parses++)
                    Result.Parses.Add(at);
                if (Interval - (Clock.Now - at) is > 0 and var left)
                    _ = Linux.usleep((uint)(left * 1e6));
            }
        }
        catch (Exception e)
        {
            _failure = e;
        }
    }

    // Сразу после запуска у процесса ещё окружение и команда родителя, поэтому чужим он считается не сразу.
    private void Recognize(int pid, double at)
    {
        _seen.TryAdd(pid, at);
        string environment;
        try { environment = File.ReadAllText($"/proc/{pid}/environ"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        var command = Proc.Command(pid);
        if (!environment.Contains(_mark + "\0", StringComparison.Ordinal) || command.Length < 2)
        {
            if (at - _seen[pid] > 0.5)
                _foreign.Add(pid);
            return;
        }
        var agent = environment.Split('\0').FirstOrDefault(v => v.StartsWith("PROFILE_AGENT=", StringComparison.Ordinal))?.Split('=')[1];
        var shared = !environment.Contains("PROFILE_SEPARATE=1\0", StringComparison.Ordinal);
        var program = Path.GetFileName(command[0]);
        if (_sfah && command.Any(a => a.Contains("VBCSCompiler") || a.EndsWith("/csc.dll", StringComparison.Ordinal)))
            throw new Refusal("вместо демона сработал стоковый компилятор");
        var name = command.Any(a => a.Contains("VBCSCompiler") || a == "noemit" || a.Contains("sfah-worker-roslyn")) ? shared ? "compiler" : $"compiler {agent}"
            : command.Contains("daemon") ? "daemon" : $"client {agent}";
        // Между fork и exec процесс выглядит как родитель, поэтому первые полсекунды имя уточняется.
        if (_known.TryGetValue(pid, out var known))
        {
            (known.Name, known.Program) = (name, program);
            return;
        }
        lock (_known)
            _known[pid] = new AgentProcess { Name = name, Program = program, Data = new Scenario { Rows = [], Hits = [], Started = Result.Started } };
    }

    public AgentRun Stop()
    {
        Result.Ended = Clock.Now;
        _finished = true;
        _thread.Join();
        if (_failure is not null)
            throw new Refusal($"опрос прерван: {_failure}");
        var (stolen, total) = Proc.MachineTime();
        Result.Steal = 100.0 * (stolen - _machine.Stolen) / Math.Max(total - _machine.Total, 1);
        Result.Processes = [.. _known.Values];
        // Оба csc сразу запускают по серверу. Остаётся один, второй тут же завершается и компилятором не был.
        foreach (var same in Result.Processes.Where(p => p.IsCompiler).GroupBy(p => p.Name).ToArray())
        {
            foreach (var extra in same.OrderByDescending(p => p.Data.Rows.Max(row => row[1])).Skip(1))
                extra.Name = "extra server";
        }
        foreach (var process in Result.Processes)
        {
            (process.Data.Ended, process.Data.Hits, process.Data.Pauses, process.Data.Order) = (Result.Ended, Result.Hits(process.Name.StartsWith("compiler ", StringComparison.Ordinal) ? process.Name[^1] - '0' : 0), Result.Pauses, AgentRun.Landmarks);
            process.Data.Rows.RemoveAll(row => row[0] > Result.Ended);
        }
        return Result;
    }

    /// <summary>Прекращает опрос, даже если прогон сорвался.</summary>
    public void Close()
    {
        _finished = true;
        _thread.Join();
    }

    /// <summary>Номер завершённого процесса система могла отдать чужому.</summary>
    public bool IsOurs(int pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/environ").Contains(_mark + "\0", StringComparison.Ordinal); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Прогон со снимками: в каждый момент останавливаются все процессы стороны, дамп снимается с каждого компилятора.</summary>
    public void TakeShots(double[] moments, string folder, int batch)
    {
        var unread = new List<Shot>();
        void Analyze()
        {
            Parallel.ForEach(unread, new ParallelOptions { MaxDegreeOfParallelism = batch }, Snapshot.Analyze);
            unread.Clear();
        }
        double Active(double at) => at - Result.Started - Result.Pauses.Sum(p => p[1] - p[0]);
        Directory.CreateDirectory(folder);
        for (var i = 0; i < moments.Length; i++)
        {
            while (moments[i] - Active(Clock.Now) is > 0 and var left && !_finished)
                _ = Linux.usleep((uint)(Math.Min(left, 0.05) * 1e6));
            var waiting = Processes.Where(p => p.Process.IsCompiler).ToList();
            for (var attempt = 0; attempt < 20 && waiting.Count > 0 && !_finished; attempt++)
            {
                var start = Clock.Now;
                var all = Processes;
                foreach (var (pid, _) in all)
                    Linux.Signal(pid, Linux.Stop);
                try
                {
                    foreach (var (pid, process) in waiting.ToArray())
                    {
                        if (Proc.Memory(pid) is null)
                        {
                            waiting.RemoveAll(w => w.Pid == pid);
                            continue;
                        }
                        if (Snapshot.Take(pid, Path.Combine(folder, $"{i:00}-{pid}"), resume: false) is not { } shot)
                            continue;
                        (shot.At, shot.Attempt) = (start, attempt);
                        process.Data.Shots.Add(shot);
                        unread.Add(shot);
                        waiting.RemoveAll(w => w.Pid == pid);
                    }
                    if (unread.Count >= batch)
                        Analyze();
                }
                finally
                {
                    foreach (var (pid, _) in all)
                        Linux.Signal(pid, Linux.Continue);
                }
                Result.Pauses.Add([start, Clock.Now]);
                if (waiting.Count > 0)
                    _ = Linux.usleep(30_000);
            }
        }
        Analyze();
    }
}

internal static class Agents
{
    public static readonly string[] Names = ["stock-shared-errors", "stock-separate-errors", "sfah-errors", "stock-shared-build", "stock-separate-build", "sfah-build"];

    private static readonly string s_sfah = Path.Combine(Toolchain.Repo, "artifacts/dist/bin/sfah");

    private static string Folder(Series series, string name, string run) => Path.Combine(series.Base, "runs", "agents", name, run);

    private static AgentRun Load(string folder) => JsonSerializer.Deserialize<AgentRun>(File.ReadAllText(Path.Combine(folder, "agents.json")), Json.Options)!;

    /// <param name="first">С какого круга продолжить ряд, начатый на том же коде.</param>
    public static void Measure(Series series, int first)
    {
        for (var run = first; run < series.Runs; run++)
        {
            foreach (var name in Names)
                Once(series, name, $"run{run}", null);
        }
    }

    public static void TakeShots(Series series, Func<Scenario, int, double[]> moments)
    {
        foreach (var name in Names)
        {
            var plain = Median(series, name).Processes.First(p => p.IsCompiler).Data;
            Once(series, name, "shots", moments(plain, series.Shots));
        }
    }

    private static AgentRun Median(Series series, string name) =>
        Enumerable.Range(0, series.Runs).Select(i => Load(Folder(series, name, $"run{i}"))).OrderBy(r => r.Ended - r.Started).ElementAt(series.Runs / 2);

    private static void Once(Series series, string name, string run, double[]? moments)
    {
        Console.WriteLine($"{series.Subject}-agents {name} {run}");
        var folder = Folder(series, name, run);
        Shell.Delete(folder);
        Directory.CreateDirectory(folder);
        string[] trees = ["root", "worktree"];
        var build = name.EndsWith("-build", StringComparison.Ordinal);
        var separate = name.Contains("-separate-");
        var side = $"{Environment.ProcessId}-{Clock.Now:F0}";
        var home = Path.Combine(series.Base, "home");
        // Каждый агент находит процессы своей стороны сам, как в обычной работе: сервер запускает csc, демон запускает sfah.
        (string, string)[] Variables(int agent) =>
        [
            (SideWatcher.Mark, side), ("PROFILE_AGENT", $"{agent}"), .. separate ? [("PROFILE_SEPARATE", "1")] : Array.Empty<(string, string)>(),
            .. Session.SfahEnvironment(series), .. build ? [("SFAH_SDK_DIR", Toolchain.SdkFolder)] : Array.Empty<(string, string)>(),
        ];
        Subject.Apply(series);
        var cases = trees.Select(tree => Session.Case(series, tree)).ToArray();
        var project = File.ReadAllText(Path.Combine(series.Base, "project")).Trim();
        if (name.StartsWith("sfah", StringComparison.Ordinal))
            Session.CleanResults(series);

        NoEmitHost[]? hosts = null;
        var sfah = name.StartsWith("sfah", StringComparison.Ordinal);
        var marks = sfah ? null : Marks.OnFiles();
        var watcher = new SideWatcher(side, marks, sfah);
        Thread? shots = null;
        Exception? failure = null;
        try
        {
            if (moments is not null)
            {
                shots = new Thread(() =>
                {
                    try { watcher.TakeShots(moments, folder, series.Parallel); }
                    catch (Exception e) { failure = e; }
                });
                shots.Start();
            }
            void Work(int agent)
            {
                var (tree, folder) = (Path.Combine(series.Base, trees[agent - 1]), cases[agent - 1]);
                if (hosts is not null)
                    hosts[separate ? agent - 1 : 0].Compile(folder);
                else if (name == "sfah-errors")
                    Shell.Output(s_sfah, ["check", "-v", "-c", "Release", project], tree, Variables(agent));
                else if (build && name.StartsWith("sfah", StringComparison.Ordinal))
                    Shell.Output(s_sfah, ["csc", "/noconfig", $"@{folder}/args.rsp"], File.ReadAllText(Path.Combine(folder, "cwd")), Variables(agent));
                else
                    Shell.Output("dotnet", ["exec", Path.Combine(Toolchain.Stock, "csc.dll"), $"/shared:areas-{side}{(separate ? $"-{agent}" : "")}", "/keepalive:600", "/noconfig", $"@{folder}/args.rsp"],
                        File.ReadAllText(Path.Combine(folder, "cwd")), Variables(agent));
            }
            void Step(int step, Action? before = null)
            {
                var start = Clock.Now;
                before?.Invoke();
                Task<double>[] both = [.. new[] { 1, 2 }.Select(agent => Task.Factory.StartNew(() => { Work(agent); return Clock.Now; }, TaskCreationOptions.LongRunning))];
                while (!Task.WaitAll(both, 200))
                {
                    if (name.StartsWith("sfah", StringComparison.Ordinal) && moments is null)
                        Observe(watcher.Result, step, home);
                }
                for (var i = 0; i < both.Length; i++)
                    watcher.Result.Requests.Add(new AgentRequest(i + 1, step, start, both[i].Result));
            }
            // У стока нет команды «только ошибки», её роль играет процесс с теми же сборками. Его запуск входит в первый запрос.
            Step(1, name.EndsWith("-errors", StringComparison.Ordinal) && !name.StartsWith("sfah", StringComparison.Ordinal)
                ? () => hosts = [.. Enumerable.Range(1, separate ? 2 : 1).Select(agent => new NoEmitHost(Variables(agent)))] : null);
            for (var agent = 0; agent < 2; agent++)
                Subject.Apply(series, Study.AgentEdits[(series.Subject, agent + 1)], trees[agent]);
            Step(2);
            var result = watcher.Stop();
            shots?.Join();
            if (failure is not null)
                throw new Refusal($"снимки прерваны: {failure}");
            File.WriteAllText(Path.Combine(folder, "agents.json"), JsonSerializer.Serialize(result, Json.Options));
            Console.WriteLine($"  {Numbers.Two(result.Ended - result.Started)} с, " + string.Join(", ", result.Requests.Select(r => $"агент {r.Agent} шаг {r.Step}: {Numbers.Two(r.Start - result.Started)}–{Numbers.Two(r.End - result.Started)}"))
                + $", {result.Mode(1)}, {result.Mode(2)}, процессы {string.Join(", ", result.Processes.Select(p => p.Name))}");
        }
        finally
        {
            Shell.Capture(s_sfah, ["stop"], env: [("SFAH_HOME", home)]);
            watcher.Close();
            foreach (var (pid, _) in watcher.Processes.Where(p => watcher.IsOurs(p.Pid)))
            {
                Linux.Signal(pid, Linux.Kill);
                Linux.Signal(pid, Linux.Continue);
            }
            marks?.Close();
            Subject.RestoreFirst(series);
        }
        Thread.Sleep(1500);
    }

    private static void Observe(AgentRun run, int step, string home)
    {
        var (code, output, _) = Shell.Capture(s_sfah, ["status", "--json"], env: [("SFAH_HOME", home)]);
        if (code != 0 || JsonDocument.Parse(output).RootElement is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("daemon", out var daemon) || daemon.ValueKind != JsonValueKind.Object)
            return;
        run.Queue.Add([step, daemon.GetProperty("running").GetInt32(), daemon.GetProperty("queued").GetInt32() + daemon.GetProperty("queuedChecks").GetInt32()]);
    }

    // ---- Таблицы ----

    public static string[] Write(Series series)
    {
        Directory.CreateDirectory(Study.Results);
        string At(string suffix) => Path.Combine(Study.Results, $"{series.Subject}-agents{suffix}");
        List<object[]> moments = [], requests = [], processes = [], runs = [], summary = [];
        foreach (var name in Names)
        {
            AgentRun[] all = [.. Enumerable.Range(0, series.Runs).Select(i => Load(Folder(series, name, $"run{i}")))];
            var plain = Median(series, name);
            Compose(name, plain, Load(Folder(series, name, "shots")), moments, processes);
            foreach (var request in plain.Requests)
                requests.Add([name, request.Agent, request.Step, Ms(request.Start - plain.Started), Ms(request.End - plain.Started), plain.Mode(request.Step)]);
            for (var i = 0; i < all.Length; i++)
            {
                foreach (var request in all[i].Requests)
                    runs.Add([name, i + 1, request.Agent, request.Step, Ms(request.Start - all[i].Started), Ms(request.End - all[i].Started), Peak(all[i]) / Study.Mb, all[i].Cpu, all[i].Steal, all[i].Mode(request.Step)]);
            }
            double[] seconds = [.. all.Select(r => r.Ended - r.Started)];
            summary.Add([name, Numbers.Median(seconds), seconds.Min(), seconds.Max(), all.Length, Numbers.Median(all.Select(Peak)) / Study.Mb, Numbers.Median(all.Select(r => r.Cpu)),
                Numbers.Median(all.Select(r => r.Requests.Where(q => q.Step == 1).Max(q => q.End) - r.Started)), Numbers.Median(all.Select(r => r.Requests.Where(q => q.Step == 2).Max(q => q.End - q.Start)))]);
        }
        Table.Write(At(".tsv"), ["scenario", "ms", "phase", "area", "mb", "shared_mb"], moments);
        Table.Write(At(".summary.tsv"), ["scenario", "seconds", "min", "max", "runs", "peak_mb", "cpu_s", "first_answers_s", "after_edit_s"], summary);
        Table.Write(At(".requests.tsv"), ["scenario", "agent", "step", "start_ms", "end_ms", "ran"], requests);
        Table.Write(At(".processes.tsv"), ["scenario", "process", "ms", "area", "mb"], processes);
        Table.Write(At(".runs.tsv"), ["scenario", "run", "agent", "step", "start_ms", "end_ms", "peak_mb", "cpu_s", "steal_pct", "ran"], runs);
        Console.Write(File.ReadAllText(At(".summary.tsv")) + File.ReadAllText(At(".requests.tsv")));
        return [.. new[] { ".tsv", ".summary.tsv", ".requests.tsv", ".processes.tsv", ".runs.tsv" }.Select(At)];
    }

    private static long Ms(double seconds) => (long)Math.Round(seconds * 1000);

    // Файлы среды .NET у клиента, сервера и воркера одни и те же.
    private static string Files(AgentProcess process) => process.Program == "sfah" ? "sfah" : "dotnet";

    /// <summary>Страницы одних файлов у нескольких процессов в памяти одни, поэтому файлы считаются один раз по самому большому процессу.</summary>
    private static double Total(AgentRun run, Func<AgentProcess, double[]> row) =>
        run.Processes.Sum(p => row(p)[1] + row(p)[3]) + run.Processes.GroupBy(Files).Sum(g => g.Max(p => row(p)[2]));

    // Все процессы опрашиваются в одни и те же моменты, но появляются в разное время.
    private static double[] RowAt(AgentProcess process, double at)
    {
        var rows = process.Data.Rows;
        var index = rows.BinarySearch([at], Comparer<double[]>.Create((a, b) => a[0].CompareTo(b[0])));
        return index >= 0 ? rows[index] : [at, 0, 0, 0];
    }

    private static double[] Times(AgentRun run) => [.. run.Processes.SelectMany(p => p.Data.Rows.Select(row => row[0])).Distinct().Order()];

    private static double Peak(AgentRun run) => Times(run).Max(at => Total(run, p => RowAt(p, at)));

    private static void Compose(string name, AgentRun plain, AgentRun shots, List<object[]> moments, List<object[]> processes)
    {
        var tracks = plain.Processes.Where(p => p.IsCompiler).ToDictionary(p => p, p => new Track(shots.Processes.Single(s => s.Name == p.Name).Data, p.Data));
        var times = Times(plain);
        var peak = times.MaxBy(at => Total(plain, p => RowAt(p, at)));
        var step = Math.Max(1, (int)Math.Ceiling(times.Length / 395.0));
        var second = plain.Requests.Where(r => r.Step == 2).Min(r => r.Start);
        foreach (var at in times.Where((time, i) => i % step == 0 || time == peak || i == times.Length - 1))
        {
            var ms = Ms(at - plain.Started);
            var sum = new double[Study.Areas.Length];
            var held = new double[Study.Areas.Length];
            foreach (var process in plain.Processes)
            {
                var row = RowAt(process, at);
                var measured = row[1] + row[2] + row[3];
                if (measured == 0)
                    continue;
                // У клиента и демона кучи компилятора нет: вся их память — среда выполнения.
                double[] areas = [measured, .. new double[Study.Areas.Length - 1]];
                if (tracks.TryGetValue(process, out var track))
                {
                    var state = track.At(at - plain.Started);
                    areas = Join.Fit(Join.Split(row[1], row[2], row[3], state), measured);
                    for (var i = 0; i < Study.Heap.Length; i++)
                        held[i + 1] += Math.Min(areas[i + 1], state.Held[i]);
                }
                for (var i = 0; i < areas.Length; i++)
                {
                    sum[i] += areas[i];
                    if (areas[i] > 0)
                        processes.Add([name, process.Name, ms, Study.Areas[i], areas[i] / Study.Mb]);
                }
            }
            // Повторы файловых страниц вычитаются из суммы, а в таблице процессов остаются у каждого.
            sum[0] -= plain.Processes.Sum(p => RowAt(p, at)[2]) - plain.Processes.GroupBy(Files).Sum(g => g.Max(p => RowAt(p, at)[2]));
            for (var i = 0; i < sum.Length; i++)
                moments.Add([name, ms, at < second ? "first compilation" : "after an edit", Study.Areas[i], sum[i] / Study.Mb, held[i] / Study.Mb]);
        }
    }
}
