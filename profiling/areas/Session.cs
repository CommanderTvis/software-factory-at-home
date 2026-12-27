// Один прогон: процессы компиляторов и последовательность сценариев в них.
using System.Diagnostics;
using System.Text.Json;

internal sealed class Session : IDisposable
{
    private const double Gap = 1.5;
    private const int Rest = 40;

    private static readonly string s_sfah = Path.Combine(Toolchain.Repo, "artifacts/dist/bin/sfah");
    private static Session? s_current;

    private readonly Series _series;
    private readonly string _folder, _project;
    private readonly Dictionary<string, double[]>? _plan;
    private readonly bool _rest;
    private readonly Dictionary<string, Scenario> _results = [];
    private readonly Stack<Action> _cleanup = [];
    private (string, string)[] _sfahEnvironment = [];

    /// <param name="plan">Моменты снимков по сценариям. null — прогон без помех.</param>
    /// <param name="rest">После каждого сценария дать процессу постоять и записать, сколько памяти он держит.</param>
    private Session(Series series, string folder, Dictionary<string, double[]>? plan = null, bool rest = false)
    {
        (_series, _folder, _plan, _rest) = (series, folder, plan, rest);
        _project = File.ReadAllText(Path.Combine(series.Base, "project")).Trim();
        Shell.Delete(folder);
        Directory.CreateDirectory(folder);
        s_current = this;
    }

    public void Dispose()
    {
        while (_cleanup.TryPop(out var action))
            action();
        s_current = null;
    }

    /// <summary>Останавливает процессы прогона, если сам замер прервали.</summary>
    public static void Abort() => s_current?.Dispose();

    public static Dictionary<string, Scenario> Load(string folder) => JsonSerializer.Deserialize<Dictionary<string, Scenario>>(File.ReadAllText(Path.Combine(folder, "session.json")), Json.Options)!;

    public static void Save(string folder, Dictionary<string, Scenario> results) => File.WriteAllText(Path.Combine(folder, "session.json"), JsonSerializer.Serialize(results, Json.Options));

    public static Dictionary<string, Scenario> Run(Series series, string group, string folder, Dictionary<string, double[]>? plan = null, bool rest = false)
    {
        using var session = new Session(series, folder, plan, rest);
        switch (group)
        {
            case "stock": session.Stock(own: false); break;
            case "own": session.Stock(own: true); break;
            case "noemit": session.NoEmit(own: false); break;
            case "own-noemit": session.NoEmit(own: true); break;
            case "check": session.Sfah(build: false); break;
            case "build": session.Sfah(build: true); break;
            default: throw new Refusal($"нет группы {group}");
        }
        Save(folder, session._results);
        return session._results;
    }

    public static void PrepareOffsets(Series series)
    {
        if (Marks.HasOffsets)
            return;
        using var session = new Session(series, series.Folder("stock", "offsets"));
        var pipe = $"areas-offsets-{Environment.ProcessId}";
        var pid = session.Server(pipe);
        session.Compile(session.Case("root"), pipe);
        Marks.FindOffsets(pid);
    }

    /// <summary>Аргументы стоковой компиляции корня или worktree. Выход у каждой свой.</summary>
    private string Case(string tree) => Case(_series, tree);

    public static string Case(Series series, string tree)
    {
        var folder = Path.Combine(series.Base, $"case-{tree}");
        if (!Directory.Exists(folder))
        {
            var original = Path.Combine(series.Base, "case");
            var (source, target, output) = (Path.Combine(series.Base, "root"), Path.Combine(series.Base, tree), Path.Combine(series.Base, $"out-{tree}"));
            Directory.CreateDirectory(folder);
            Directory.CreateDirectory(Path.Combine(output, "ref"));
            var text = File.ReadAllText(Path.Combine(original, "args.rsp")).Replace(File.ReadAllText(Path.Combine(original, "out")), output);
            File.WriteAllText(Path.Combine(folder, "args.rsp"), text.Replace(source + "/", target + "/"));
            File.WriteAllText(Path.Combine(folder, "cwd"), File.ReadAllText(Path.Combine(original, "cwd")).Replace(source, target));
        }
        return folder;
    }

    /// <summary>Крошечный проект, которым прогревается стоковый процесс: загружены сборки, но не метаданные фреймворка.</summary>
    private static string Tiny()
    {
        var folder = Path.Combine(Study.Work, "tiny");
        if (!Directory.Exists(folder))
        {
            Directory.CreateDirectory(Path.Combine(folder, "ref"));
            File.WriteAllText(Path.Combine(folder, "a.cs"), "class P { static void Main() { System.Console.WriteLine(1); } }");
            File.WriteAllLines(Path.Combine(folder, "args.rsp"), ["/nostdlib+", $"/r:{Toolchain.ReferencePack}/System.Runtime.dll", $"/r:{Toolchain.ReferencePack}/System.Console.dll",
                $"/out:{folder}/a.dll", "/debug:portable", $"/refout:{folder}/ref/a.dll", $"{folder}/a.cs"]);
            File.WriteAllText(Path.Combine(folder, "cwd"), folder);
        }
        return folder;
    }

    private void Compile(string folder, string pipe) =>
        Shell.Output("dotnet", ["exec", Path.Combine(Toolchain.Stock, "csc.dll"), $"/shared:{pipe}", "/keepalive:600", "/noconfig", $"@{folder}/args.rsp"], File.ReadAllText(Path.Combine(folder, "cwd")));

    /// <summary>Выполняет работу под наблюдением. В прогоне со снимками останавливает процесс в моменты из плана.</summary>
    private Scenario Measure(string name, Func<int?> find, Marks marks, Action work, Dictionary<string, string>? first = null)
    {
        Thread.Sleep(TimeSpan.FromSeconds(Gap));
        Shot? idle = null;
        if (_plan is not null && find() is { } pid)
            idle = Still(pid, $"{name}-idle");
        // Мусор самого замера собирается заранее, а не посреди опроса.
        GC.Collect();
        var watcher = new Watcher(find, marks, first);
        var dumper = _plan is not null ? new Dumper(watcher, _plan[name], Path.Combine(_folder, name), _series.Parallel) : null;
        try
        {
            work();
        }
        finally
        {
            watcher.Stop();
            dumper?.Join();
            marks.Close();
        }
        var result = watcher.Result;
        result.Idle = idle;
        _results[name] = result;
        Console.WriteLine($"  {name}: {Numbers.Two(result.Ended - result.Started)} с, пик {result.Rows.Max(r => r[1] + r[2] + r[3]) / Study.Mb:F0} МБ, фазы {string.Join(" ", Study.Phases.Where(result.Hits.ContainsKey))}");
        return result;
    }

    /// <summary>Снимок процесса без работы.</summary>
    private Shot Still(int pid, string name) => Snapshot.Take(pid, Path.Combine(_folder, name), Snapshot.Analyze) ?? throw new Refusal($"{name}: снимок простаивающего процесса не читается");

    /// <summary>Что процесс держит после простоя. Стоковый сервер собирает мусор через 30 секунд без запросов.</summary>
    private void Idle(Scenario scenario, params int[] processes)
    {
        if (!_rest)
            return;
        Thread.Sleep(TimeSpan.FromSeconds(Rest));
        scenario.Retained = processes.Sum(pid => Proc.Memory(pid)!.Sum()) / Study.Mb;
    }

    private int Server(string pipe)
    {
        var info = Shell.Info("dotnet", ["exec", Path.Combine(Toolchain.Stock, "VBCSCompiler.dll"), $"-pipename:{pipe}"]);
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        var process = Process.Start(info)!;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _cleanup.Push(() => Kill(process));
        Thread.Sleep(1500);
        Compile(Tiny(), pipe);
        // Клиент, который не дождался сервера, компилирует сам, и замер теряет смысл.
        return process.HasExited ? throw new Refusal("сервер компиляции завершился") : process.Id;
    }

    private static void Kill(Process process)
    {
        process.Kill();
        process.WaitForExit();
    }

    private void Stock(bool own)
    {
        var pipe = $"areas-{Environment.ProcessId}-{Clock.Now:F0}";
        var pid = Server(pipe);
        var root = Measure(own ? "stock-root~" : "stock-root", () => pid, Marks.OnFiles(), () => Compile(Case("root"), pipe));
        Idle(root, pid);
        if (!own)
        {
            Idle(Measure("stock-worktree", () => pid, Marks.OnFiles(pid), () => Compile(Case("worktree"), pipe)), pid);
            return;
        }
        // Второй сервер запускает сам csc, как в обычной сборке. Первый жив и держит свою память.
        var second = pipe + "-own";
        int? Find() => Proc.Find("VBCSCompiler", second);
        var first = _plan is not null ? Still(pid, "first") : null;
        var held = Proc.Memory(pid);
        _cleanup.Push(() => { if (Find() is { } found) Linux.Signal(found, Linux.Kill); });
        var worktree = Measure("stock-worktree-own", Find, Marks.OnFiles(), () => Compile(Case("worktree"), second));
        (worktree.First, worktree.Held, worktree.HeldAfter) = (first, held, Proc.Memory(pid));
        Idle(worktree, Find()!.Value, pid);
    }

    private void NoEmit(bool own)
    {
        var host = new NoEmitHost([]);
        _cleanup.Push(host.Kill);
        host.Compile(Tiny());
        Idle(Measure(own ? "stock-root-noemit~" : "stock-root-noemit", () => host.Pid, Marks.OnFiles(), () => host.Compile(Case("root"))), host.Pid);
        if (!own)
        {
            Idle(Measure("stock-worktree-noemit", () => host.Pid, Marks.OnFiles(host.Pid), () => host.Compile(Case("worktree"))), host.Pid);
            return;
        }
        // Второй процесс начинает с нуля, его запуск входит в замер. Первый жив и держит свою память.
        NoEmitHost? second = null;
        _cleanup.Push(() => second?.Kill());
        var first = _plan is not null ? Still(host.Pid, "first") : null;
        var held = Proc.Memory(host.Pid);
        var worktree = Measure("stock-worktree-own-noemit", () => second?.Pid, Marks.OnFiles(), () =>
        {
            second = new NoEmitHost([]);
            second.Compile(Case("worktree"));
        });
        (worktree.First, worktree.Held, worktree.HeldAfter) = (first, held, Proc.Memory(host.Pid));
        Idle(worktree, second!.Pid, host.Pid);
    }

    private void Stop() => Shell.Capture(s_sfah, ["stop"], env: _sfahEnvironment);

    /// <summary>Окружение sfah: своя папка и никаких чужих настроек.</summary>
    public static (string, string)[] SfahEnvironment(Series series) =>
        [.. Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(name => name.StartsWith("SFAH_", StringComparison.Ordinal)).Select(name => (name, "")), ("SFAH_HOME", Path.Combine(series.Base, "home"))];

    /// <summary>
    /// Останавливает демон и убирает готовые результаты самого проекта. Планы MSBuild остаются: в сравнение входит работа компилятора,
    /// а не MSBuild. Зависимые проекты проверены заранее: стоковая компиляция их тоже не собирает.
    /// </summary>
    public static void CleanResults(Series series)
    {
        var environment = SfahEnvironment(series);
        void Stop() => Shell.Capture(s_sfah, ["stop"], env: environment);
        Stop();
        var home = Path.Combine(series.Base, "home");
        var (results, dependencies) = (Path.Combine(home, "cache/results"), Path.Combine(home, "dependencies"));
        if (!Directory.Exists(dependencies))
        {
            Shell.Delete(results);
            Shell.Output(s_sfah, ["check", "-v", "-c", "Release", File.ReadAllText(Path.Combine(series.Base, "project")).Trim()], Path.Combine(series.Base, "root"), environment);
            Stop();
            Directory.CreateDirectory(results);
            // Сам проект проверяется последним, поэтому его запись самая новая.
            new DirectoryInfo(results).GetFiles("*.json", SearchOption.AllDirectories).MaxBy(file => file.LastWriteTimeUtc)?.Delete();
            Shell.Copy(results, dependencies);
        }
        Shell.Delete(results);
        Shell.Copy(dependencies, results);
        // Сохранённые корни и переносимые записи тоже готовая работа: с ними «первая проверка» и «первая сборка» не компилируют,
        // а поднимают то, что оставил прошлый прогон.
        Shell.Delete(Path.Combine(home, "cache/roots"));
        Shell.Delete(Path.Combine(home, "cache/movable"));
    }

    /// <summary>Запускает демон с пустым кэшем результатов и возвращает способ найти его воркер.</summary>
    private Func<int?> Daemon()
    {
        CleanResults(_series);
        _sfahEnvironment = SfahEnvironment(_series);
        var info = Shell.Info(s_sfah, ["daemon"], env: [.. _sfahEnvironment, ("SFAH_DAEMON", "1"), ("DOTNET_PerfMapEnabled", "1"), ("DOTNET_PerfMapJitDumpPath", "/tmp")]);
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        var process = Process.Start(info)!;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        int? Worker() => process.HasExited ? null : Directory.EnumerateDirectories($"/proc/{process.Id}/task")
            .SelectMany(task => File.ReadAllText(Path.Combine(task, "children")).Split(' ', StringSplitOptions.RemoveEmptyEntries)).Select(int.Parse)
            .Where(child => Proc.Command(child).Any(a => a.Contains("sfah-worker-roslyn"))).Select(child => (int?)child).FirstOrDefault();
        _cleanup.Push(() =>
        {
            var pid = Worker();
            Stop();
            process.WaitForExit(TimeSpan.FromSeconds(20));
            while (pid is not null && Directory.Exists($"/proc/{pid}"))
                Thread.Sleep(50);
            File.Delete($"/tmp/perf-{pid}.map");
        });
        Thread.Sleep(500);
        return Worker;
    }

    private void Check(string tree) => Shell.Output(s_sfah, ["check", "-v", "-c", "Release", _project], Path.Combine(_series.Base, tree), _sfahEnvironment);

    private void Shim(string folder) =>
        Shell.Output(s_sfah, ["csc", "/noconfig", $"@{folder}/args.rsp"], File.ReadAllText(Path.Combine(folder, "cwd")), [.. _sfahEnvironment, ("SFAH_SDK_DIR", Toolchain.SdkFolder)]);

    private void Sfah(bool build)
    {
        var worker = Daemon();
        var prefix = build ? "sfah-build-" : "sfah-";
        void Work(string tree)
        {
            if (build)
                Shim(Case(tree));
            else
                Check(tree);
        }
        Idle(Measure(prefix + "root", worker, new Marks(), () => Work("root"), Marks.Root), worker()!.Value);
        // Методы, которые уже выполнялись, в perf map второй раз не появятся.
        var marks = Marks.OnCode(worker()!.Value, build ? Marks.Root : Marks.WorktreeAgain, latest: !build);
        var worktree = Measure(prefix + "worktree", worker, marks, () => Work("worktree"), build ? null : Marks.Worktree);
        worktree.Status = Shell.Output(s_sfah, ["status", "--json"], env: _sfahEnvironment);
        Idle(worktree, worker()!.Value);
    }
}
