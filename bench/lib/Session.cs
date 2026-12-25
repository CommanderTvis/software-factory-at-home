// Прогон стенда: параметры, шаги, проверка ответов и запись результатов.
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

internal sealed record Options(string Compiler, string Sfah, string[] Repos, string[] Variants, int[] Counts, int Sessions, int? Rounds, int Cap, double Limit,
    string Work, string Out, string Command)
{
    public static readonly Dictionary<string, string[]> Known = new()
    {
        ["stock"] = ["shared", "no-analyzers", "per-worktree", "no-server", "project"],
        ["sfah"] = ["check", "build", "project"],
    };

    private const string Help = """
        Замерить сборку открытых проектов в N worktree (Linux, root).

          --compiler stock|sfah   по умолчанию stock
          --sfah ПУТЬ             программа sfah
          --repos ИМЕНА           по умолчанию eshop,quartz,orchard
          --variants ИМЕНА        по умолчанию все варианты компилятора
          --n ЧИСЛА               сколько worktree собирать одновременно, по умолчанию 1,2,4,8,16,30
          --sessions ЧИСЛО        сколько раз повторить всё с чистых worktree, по умолчанию 1
          --rounds ЧИСЛО          кругов правок в прогоне, по умолчанию 3 при N до 2, 2 при N до 4, дальше 1
          --cap МБ                предел памяти стенда, по умолчанию 13312
          --limit СЕКУНДЫ         предел шага, дольше считается бесполезно медленным, по умолчанию 900
          --work ПАПКА            по умолчанию BENCH_WORK или ~/.cache/sfah-bench
          --out ФАЙЛ              по умолчанию bench/results/stock.tsv или sfah-<версия>.tsv, строки дописываются
        """;

    public static Options? Parse(string[] arguments)
    {
        if (arguments.Contains("--help") || arguments.Contains("-h"))
        {
            Console.WriteLine(Help);
            return null;
        }
        var given = new Dictionary<string, string>();
        for (var i = 0; i < arguments.Length; i += 2)
        {
            if (!Regex.IsMatch(Help, $@"^\s*{Regex.Escape(arguments[i])} ", RegexOptions.Multiline) || i + 1 == arguments.Length)
                throw new Refusal($"не понят параметр {arguments[i]}, список: --help");
            given[arguments[i][2..]] = arguments[i + 1];
        }
        string Value(string name, string fallback) => given.GetValueOrDefault(name, fallback);
        int Number(string name, int fallback) => given.TryGetValue(name, out var text) ? int.Parse(text, CultureInfo.InvariantCulture) : fallback;

        var compiler = Value("compiler", "stock");
        if (!Known.TryGetValue(compiler, out var known))
            throw new Refusal($"нет компилятора {compiler}, есть {string.Join(", ", Known.Keys)}");
        var variants = given.TryGetValue("variants", out var chosen) ? chosen.Split(',') : known;
        if (variants.Except(known).Order(StringComparer.Ordinal).ToArray() is { Length: > 0 } unknown)
            throw new Refusal($"нет вариантов {string.Join(", ", unknown)}, есть {string.Join(", ", known)}");
        var sfah = Path.GetFullPath(Value("sfah", Path.Combine(Provenance.Root, "artifacts/dist/bin/sfah")));
        if (compiler == "sfah" && !File.Exists(sfah))
            throw new Refusal($"нет {sfah}, соберите: mise run build");
        var work = Path.GetFullPath(Value("work", Environment.GetEnvironmentVariable("BENCH_WORK") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache/sfah-bench")));
        Directory.CreateDirectory(work);
        var name = compiler == "stock" ? "stock.tsv" : $"sfah-{Journal.SfahVersion()}.tsv";
        return new Options(compiler, sfah, Value("repos", "eshop,quartz,orchard").Split(','), variants, [.. Value("n", "1,2,4,8,16,30").Split(',').Select(int.Parse)],
            Number("sessions", 1), given.ContainsKey("rounds") ? Number("rounds", 0) : null, Number("cap", 13312), double.Parse(Value("limit", "900"), CultureInfo.InvariantCulture),
            work, Path.GetFullPath(Value("out", Path.Combine(Provenance.Root, "bench/results", name))), "mise run bench -- " + string.Join(' ', arguments));
    }
}

/// <summary>
/// Файл результатов, память воркера и паспорт. Строки попадают в файлы целыми прогонами и сразу с новым паспортом,
/// поэтому прерванный замер теряет только текущий прогон, а не происхождение всего файла.
/// </summary>
internal sealed class Journal
{
    /// <summary>Всё, от чего зависят числа: сам sfah, стенд, места правок и версии инструментов.</summary>
    private static readonly string[] Code = [.. Provenance.Code, "Cargo.lock", "bench/bench.cs", "bench/lib/Session.cs", "bench/lib/Repo.cs", "bench/lib/Shell.cs", "bench/lib/Toml.cs", "bench/repos.toml", "mise.toml", "mise.lock"];
    private const string Columns = "time repo compiler variant n session round step status wall_s cpu_s mem_peak_mb total_peak_mb mem_after_mb disk_mb steal_pct walls_s projects cached cache_mb";
    private const string WorkerColumns = "time repo variant n session round step working_set_mb managed_mb";

    private readonly Options options;
    private readonly string[] files;
    private readonly StringBuilder rows = new(), worker = new();
    private readonly string? before;
    private readonly bool tracked;
    private readonly Dictionary<string, string> sources = [];
    private int runs;

    public Journal(Options options)
    {
        this.options = options;
        var workerFile = Path.ChangeExtension(options.Out, ".worker.tsv");
        files = options.Compiler == "sfah" ? [options.Out, workerFile] : [options.Out];
        tracked = options.Out.StartsWith(Path.Combine(Provenance.Root, "bench/results") + "/", StringComparison.Ordinal);
        if (Shell.Output("git", ["-C", Provenance.Root, "status", "--porcelain", "--", .. Code]) is { Length: > 0 } changed)
        {
            // Пробу в стороне от результатов можно сделать на любом коде, но данными для отчётов она не станет.
            if (tracked)
                throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");
            Console.Error.WriteLine("код не закоммичен: у пробы не будет паспорта");
        }
        if (File.Exists(options.Out))
        {
            var lines = File.ReadAllLines(options.Out);
            if (!lines.Contains(Columns.Replace(' ', '\t')))
                throw new Refusal($"в {options.Out} другие столбцы, укажите новый файл: --out");
            if (!lines[0].StartsWith($"# {Machine()},", StringComparison.Ordinal))
                throw new Refusal($"{options.Out} записан на другой машине, укажите новый файл: --out");
            if (options.Compiler == "sfah" && !lines[1].EndsWith($"версия sfah {SfahVersion()}", StringComparison.Ordinal))
                throw new Refusal($"{options.Out} записан другой версией sfah, укажите новый файл: --out");
            if (tracked)
                Provenance.Load(files);
            before = File.Exists(Provenance.PathOf(options.Out)) ? File.ReadAllText(Provenance.PathOf(options.Out)) : null;
        }
        else
        {
            rows.Append(Header());
            worker.Append(WorkerColumns.Replace(' ', '\t')).Append('\n');
        }
    }

    /// <summary>Начало первой строки файла результатов. По нему отличаются числа разных машин.</summary>
    public static string Machine() => $"{File.ReadLines("/proc/cpuinfo").First(line => line.StartsWith("model name", StringComparison.Ordinal)).Split(':', 2)[1].Trim()}, ядер {Environment.ProcessorCount}";

    /// <summary>Последний коммит, который менял сам sfah: коммиты стенда и документов числам не мешают.</summary>
    public static string SfahVersion()
    {
        string[] git = ["-C", Provenance.Root], code = ["--", .. Provenance.Code, "Cargo.lock"];
        return Shell.Output("git", [.. git, "log", "-1", "--format=%h", .. code]) + (Shell.Output("git", [.. git, "status", "--porcelain", .. code]) == "" ? "" : "-dirty");
    }

    public void Comment(string text) => rows.Append($"# {text}\n");

    public void Row(string line)
    {
        rows.Append(line).Append('\n');
    }

    public void Worker(string line) => worker.Append(line).Append('\n');

    /// <summary>Дописывает законченный прогон и обновляет паспорт: один запуск стенда — один заход.</summary>
    public void Commit(Repo repo)
    {
        runs++;
        sources[repo.Name] = $"{repo.Url}@{repo.Commit}";
        File.AppendAllText(options.Out, rows.ToString());
        rows.Clear();
        if (options.Compiler == "sfah")
        {
            File.AppendAllText(files[1], worker.ToString());
            worker.Clear();
        }
        if (Shell.Output("git", ["-C", Provenance.Root, "status", "--porcelain", "--", .. Code]) != "" && !tracked)
            return;
        var passport = Provenance.PathOf(options.Out);
        if (before is null)
            File.Delete(passport);
        else
            File.WriteAllText(passport, before);
        var details = new List<(string, string)>
        {
            ("sdk", Sdks()), ("sfah", SfahVersion()), ("runs", $"{runs}"), ("cap_mb", $"{options.Cap}"), ("limit_s", options.Limit.ToString(CultureInfo.InvariantCulture)),
        };
        if (options.Compiler == "sfah")
            details.Add(("sfah_sha256", Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(options.Sfah)))));
        Provenance.Write(files, options.Command, sources.Select(s => (s.Key, s.Value)), details, Code, append: true);
    }

    private static string Sdks() => string.Join(", ", Shell.Output("dotnet", "--list-sdks").Split('\n').Select(line => line.Split(' ')[0]));

    private string Header()
    {
        var ram = long.Parse(File.ReadLines("/proc/meminfo").First().Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024;
        return $"# {Machine()}, ОЗУ {ram} МБ, предел cgroup {options.Cap} МБ, Linux {Shell.Output("uname", "-r")}, SDK {Sdks()}\n"
            + $"# предел шага {options.Limit.ToString(CultureInfo.InvariantCulture)} с, версия sfah {SfahVersion()}\n{Columns.Replace(' ', '\t')}\n";
    }
}

/// <summary>Один прогон: чистые worktree, свежие серверы, затем шаги по порядку. Серверы живут до конца прогона.</summary>
internal sealed class Session
{
    private static readonly string[] Steps = ["noop", "leaf-body", "root-body", "root-api", "undo"];
    // Идут после всех кругов, поэтому числа прежних шагов остаются сравнимыми с прогонами, где этих ещё не было.
    private static readonly string[] LateSteps = ["leaf-file", "root-file", "leaf-red"];
    // После этих шагов в каждом worktree есть вход, которого компилятор не видел: ответ целиком из кэша был бы неверным.
    private static readonly string[] Unseen = ["leaf-body", "root-body", "root-api", "leaf-file", "root-file", "leaf-red"];

    private readonly Options options;
    private readonly Cgroup cgroup;
    private readonly Repo repo;
    private readonly string variant, logs;
    private readonly int n, number, rounds;
    private readonly Journal? journal;
    private readonly Dictionary<string, string> env;
    private readonly Dictionary<string, int> expected = [];
    private double sources;

    public Session(Options options, Cgroup cgroup, Repo repo, string variant, int n, int number, Journal? journal)
    {
        (this.options, this.cgroup, this.repo, this.variant, this.n, this.number, this.journal) = (options, cgroup, repo, variant, n, number, journal);
        // При большом N замеров и так много: в каждом круге их N.
        rounds = options.Rounds ?? (n <= 2 ? 3 : n <= 4 ? 2 : 1);
        logs = Path.Combine(options.Work, "logs");
        Directory.CreateDirectory(logs);
        // Демон получает настройки по умолчанию, даже если у запускающего заданы свои.
        env = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().Where(e => !((string)e.Key).StartsWith("SFAH_", StringComparison.Ordinal))
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
        (env["NuGetAudit"], env["DOTNET_CLI_TELEMETRY_OPTOUT"], env["DOTNET_NOLOGO"]) = ("false", "1", "1");
        foreach (var (name, value) in repo.Env)
            env[name] = value;
        if (options.Compiler == "sfah")
        {
            env["SFAH_HOME"] = Path.Combine(options.Work, "sfah-home");
            // Сюда sfah link кладёт импорт MSBuild. Настройки пользователя не меняются.
            env["XDG_DATA_HOME"] = Path.Combine(options.Work, "sfah-data");
        }
    }

    /// <summary>Сколько места заняла первая сборка одного worktree, МБ.</summary>
    public double Disk { get; private set; }

    private IEnumerable<int> Trees => Enumerable.Range(1, n);

    private string[] Command(int tree, string target)
    {
        if (options.Compiler == "sfah" && variant != "build")
            return [options.Sfah, "check", target];
        string[] command = ["dotnet", "build", target, "-tl:off", "-v:q", "-clp:ErrorsOnly"];
        return options.Compiler == "sfah" ? command : variant switch
        {
            "no-analyzers" => [.. command, "-p:SharedCompilationId=sfah-bench", "-p:RunAnalyzers=false"],
            "per-worktree" => [.. command, $"-p:SharedCompilationId=sfah-bench-{tree}"],
            "no-server" => [.. command, "-p:UseSharedCompilation=false"],
            _ => [.. command, "-p:SharedCompilationId=sfah-bench"],
        };
    }

    private string Target(string step) => variant != "project" ? repo.Solution
        : (step.StartsWith("root", StringComparison.Ordinal) || step == "undo" ? repo.Root : repo.Leaf).Project;

    /// <summary>Демон запускается явно и до сборок, чтобы подмена csc никогда не поднимала его сама.</summary>
    private void StartDaemon()
    {
        var home = env["SFAH_HOME"];
        foreach (var folder in new[] { home, env["XDG_DATA_HOME"] })
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
            Directory.CreateDirectory(folder);
        }
        Cgroup.Start(["setsid", options.Sfah, "daemon"], home, new Dictionary<string, string>(env) { ["SFAH_DAEMON"] = "1" }, "/dev/null");
        var clock = Stopwatch.StartNew();
        while (!Directory.Exists(Path.Combine(home, "run")) || Directory.GetFileSystemEntries(Path.Combine(home, "run"), "*.sock").Length == 0)
        {
            if (clock.Elapsed.TotalSeconds > 10)
                throw new Refusal("демон sfah не запустился");
            Thread.Sleep(50);
        }
        if (variant == "build")
            Answer([options.Sfah, "link"]);
        var daemon = Status();
        journal?.Comment($"демон: бюджет {(long)daemon["memoryBudget"]! / Cgroup.Mb} МБ, мест {daemon["slots"]}");
    }

    private string Answer(string[] command)
    {
        using var process = Cgroup.Start(command, repo.Tree(1), env);
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? text : throw new Refusal($"{string.Join(' ', command.Skip(1))}: код {process.ExitCode}");
    }

    /// <summary>Что демон говорит о себе. Запрос идёт между шагами и в замер не входит.</summary>
    private JsonNode Status() => JsonNode.Parse(Answer([options.Sfah, "status", "--json"]))!["daemon"]!;

    private Dictionary<string, (int Projects, int Cached)> Counted() =>
        Status()["worktrees"]!.AsArray().ToDictionary(t => (string)t!["root"]!, t => ((int)t!["projects"]!, (int)t["cachedProjects"]!));

    private string LogPath(int tree) => Path.Combine(logs, $"{repo.Name}-w{tree}.log");

    private string[] DaemonLog() => Path.Combine(env["SFAH_HOME"], "logs/daemon.log") is var path && File.Exists(path) ? File.ReadAllLines(path) : [];

    /// <summary>Быстрый, но не состоявшийся ответ хуже медленного. Возвращает статус шага, число проектов и взятых из кэша.</summary>
    private (string Status, string Projects, string Cached) Judge(string step, int?[] codes, (Dictionary<string, (int, int)> Trees, int Lines)? before)
    {
        var red = step == "leaf-red";
        var good = red ? codes.All(code => code == 1) && Trees.All(tree => File.ReadAllText(LogPath(tree)).Contains("error CS0029", StringComparison.Ordinal)) : codes.All(code => code == 0);
        if (options.Compiler != "sfah")
            return (good ? "ok" : "failed", "-", "-");
        var counts = new List<(int Total, int Cached)>();
        if (variant == "build")
        {
            var now = Counted();
            foreach (var root in Trees.Select(repo.Tree))
            {
                var (projects, cached) = now.GetValueOrDefault(root);
                var (oldProjects, oldCached) = before!.Value.Trees.GetValueOrDefault(root);
                counts.Add((projects - oldProjects, cached - oldCached));
            }
            // Без ответа демона подмена запускает стоковый csc, и сборка проходит, но меряется уже не sfah.
            good = good && DaemonLog().Skip(before!.Value.Lines).Where(line => line.Contains("] compile ", StringComparison.Ordinal)).All(line => line.Contains(": код ", StringComparison.Ordinal));
            if (step is "first" or "first-warm")
                good = good && counts.Select(c => c.Total).Distinct().Count() == 1;
            // Пропустить csc вправе только сам MSBuild, и только когда ничего не изменилось.
            good = good && (step == "noop" || counts.All(c => c.Total > 0));
        }
        else
        {
            var found = Trees.Select(tree => Regex.Match(File.ReadAllText(LogPath(tree)), @"; projects (\d+), from cache (\d+),")).ToArray();
            if (!found.All(match => match.Success))
                return ("failed", "-", "-");
            counts.AddRange(found.Select(match => (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value))));
            // Число проектов от правок не зависит, меньшее значит, что часть решения выпала.
            expected.TryAdd(Target(step), counts[0].Total);
            good = good && counts.All(c => c.Total == expected[Target(step)] && c.Total > 0);
        }
        if (Unseen.Contains(step))
            good = good && counts.All(c => c.Cached < c.Total);
        return (good ? "ok" : "failed", $"{counts.Sum(c => c.Total)}", $"{counts.Sum(c => c.Cached)}");
    }

    /// <summary>Запускает сборку во всех worktree сразу. Возвращает время каждой и коды выхода, null значит, что вышло время.</summary>
    private (double[] Walls, int?[] Codes) RunAll(string target)
    {
        var clock = Stopwatch.StartNew();
        var (walls, codes) = (new double[n], new int?[n]);
        var running = Trees.ToDictionary(tree => tree, tree => Cgroup.Start(Command(tree, target), repo.Tree(tree), env, LogPath(tree)));
        while (running.Count > 0)
        {
            foreach (var (tree, process) in running.ToArray())
            {
                if (!process.HasExited)
                    continue;
                (walls[tree - 1], codes[tree - 1]) = (clock.Elapsed.TotalSeconds, process.ExitCode);
                process.Dispose();
                running.Remove(tree);
            }
            if (running.Count > 0 && clock.Elapsed.TotalSeconds > options.Limit)
            {
                cgroup.Kill();
                foreach (var (tree, process) in running)
                {
                    process.WaitForExit();
                    walls[tree - 1] = clock.Elapsed.TotalSeconds;
                }
                break;
            }
            Thread.Sleep(10);
        }
        return (walls, codes);
    }

    private string Measure(int round, string step)
    {
        if (Shell.AlienServers(cgroup) is { Length: > 0 } aliens)
            throw new Refusal("вне стенда работают серверы сборки, остановите их:\n" + string.Join('\n', aliens));
        (Dictionary<string, (int, int)>, int)? before = options.Compiler == "sfah" && variant == "build" ? (Counted(), DaemonLog().Length) : null;
        cgroup.ResetTotal();
        var (oom, cpu, steal) = (cgroup.OomKills(), cgroup.CpuSeconds(), Shell.Steal());
        double[] walls;
        int?[] codes;
        double peak;
        using (var sampler = new Sampler(cgroup))
        {
            (walls, codes) = RunAll(Target(step));
            sampler.Dispose();
            peak = sampler.Peak;
        }
        cpu = cgroup.CpuSeconds() - cpu;
        var steal2 = Shell.Steal();
        var (total, after) = (cgroup.TotalPeakMb(), cgroup.MemoryMb());
        var (status, projects, cached) = codes.Contains(null) ? ("timeout", "-", "-") : cgroup.OomKills() > oom ? ("oom", "-", "-") : Judge(step, codes, before);
        Disk = step == "first" ? Shell.AllocatedMb(repo.Tree(1)) - sources : 0;
        Record(round, step, status, walls, cpu, peak, total, after, Disk, 100.0 * (steal2.Stolen - steal.Stolen) / Math.Max(1, steal2.All - steal.All), projects, cached);
        if (status == "failed")
        {
            var tree = Array.FindIndex(codes, code => code != 0) is var index && index < 0 ? 1 : index + 1;
            var text = File.ReadAllText(LogPath(tree));
            Console.Error.WriteLine($"коды {string.Join(", ", codes)}, вывод w{tree}:\n{text[Math.Max(0, text.Length - 2000)..]}");
        }
        else if (options.Compiler == "sfah" && status == "ok" && journal is not null)
        {
            var stats = Status()["workers"]!.AsArray().Select(w => w!["stats"]!).ToArray();
            string Total(string name) => $"{stats.Sum(s => (long)s[name]!) / Cgroup.Mb}";
            journal.Worker(string.Join('\t', Now(), repo.Name, variant, n, number, round, step, Total("workingSetBytes"), Total("managedBytes")));
        }
        return status;
    }

    private static string Now() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private void Record(int round, string step, string status, double[] walls, double cpu = 0, double peak = 0, double total = 0, double after = 0, double disk = 0,
        double stolen = 0, string projects = "-", string cached = "-")
    {
        static string F(double value, int digits) => Results.Fixed(value, digits);
        var line = string.Join('\t', Now(), repo.Name, options.Compiler, variant, n, number, round, step, status, F(walls.DefaultIfEmpty(0).Max(), 2), F(cpu, 2), F(peak, 0), F(total, 0), F(after, 0),
            disk != 0 ? F(disk, 0) : "-", F(stolen, 1), string.Join(';', walls.Select(wall => F(wall, 2))), projects, cached,
            options.Compiler == "sfah" && walls.Length > 0 ? F(Shell.AllocatedMb(env["SFAH_HOME"]), 0) : "-");
        Console.WriteLine(line);
        journal?.Row(line);
    }

    public string Run()
    {
        cgroup.Kill();
        foreach (var tree in Trees)
            repo.Clean(tree);
        sources = Shell.AllocatedMb(repo.Tree(1));
        var editor = new Editor(repo);
        void Edit(string step, int round)
        {
            foreach (var tree in Trees)
                editor.Apply(step, repo.Tree(tree), $"S{number}R{round}W{tree}");
        }
        if (options.Compiler == "sfah")
            StartDaemon();
        try
        {
            if (Measure(0, "first") is not "ok" and var first)
                return first;
            if (rounds == 0)
                return "ok";
            foreach (var tree in Trees)
                repo.Clean(tree);
            if (Measure(0, "first-warm") is not "ok" and var warm)
                return warm;
            foreach (var round in Enumerable.Range(1, rounds))
            {
                foreach (var step in Steps)
                {
                    Edit(step, round);
                    if (Measure(round, step) is not "ok" and var status)
                        return status;
                }
                // Откат корня ещё не дошёл до листа. Без этой сборки он попал бы в чужой замер.
                if (variant == "project")
                    RunAll(repo.Leaf.Project);
            }
            foreach (var round in Enumerable.Range(1, rounds))
            {
                foreach (var step in LateSteps)
                {
                    Edit(step, round);
                    if (Measure(round, step) is not "ok" and var status)
                        return status;
                    // Новый файл корня ещё не дошёл до листа, как и откат выше.
                    if (variant == "project" && step == "root-file")
                        RunAll(repo.Leaf.Project);
                }
                // Исправление ошибки не должно попасть в замер следующего круга.
                Edit("leaf-body", round);
                RunAll(variant == "project" ? repo.Leaf.Project : repo.Solution);
            }
            return "ok";
        }
        finally
        {
            cgroup.Kill();
            // Место нужно следующему прогону, а он всё равно начнёт с чистых worktree.
            foreach (var tree in Trees)
                repo.Clean(tree);
        }
    }

    /// <summary>Полный диск портит замер раньше, чем шаг упадёт, поэтому проверка идёт до прогона.</summary>
    public bool FitsDisk(double perTreeMb)
    {
        if (perTreeMb * n < new DriveInfo(options.Work).AvailableFreeSpace / (double)Cgroup.Mb * 0.95)
            return true;
        Record(0, "first", "disk", [], disk: perTreeMb);
        return false;
    }
}
