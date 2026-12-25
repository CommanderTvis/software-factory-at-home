// Замеры для docs/scheduling.md: как их запускать, сказано в scheduling.cs.
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

/// <summary>Открытый проект на закреплённом коммите и места правок в нём.</summary>
internal sealed record Subject(string Name, string Url, string Commit, string Solution, int Trees)
{
    public string Tree(int number) => Path.Combine(Bench.Work, Name, $"w{number}");

    public string Home => Path.Combine(Bench.Work, Name, "home");
}

/// <param name="Before">Строка тела, перед которой вставляется правка. Она в файле одна.</param>
internal sealed record Place(string File, string Before);

internal static class Bench
{
    public static readonly string[] All = ["memory", "headline", "wakeups", "real", "trace"];
    public static readonly string Work = Environment.GetEnvironmentVariable("SCHEDULING_WORK")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache/sfah-scheduling");

    private const string Group = "/sys/fs/cgroup/memory/sfah-scheduling";
    private const long GroupMegabytes = 14_000;
    private static readonly string s_sfah = Path.Combine(Provenance.Root, "artifacts/dist/bin/sfah");

    private static readonly Subject s_orchard = new("orchard", "https://github.com/OrchardCMS/OrchardCore", "61ed01683a5fa7d5ac9f9bc60cdba3acda0aef84", "OrchardCore.slnx", 4);
    private static readonly Subject s_eshop = new("eshop", "https://github.com/dotnet/eShop", "f75cb1d7f56b6a65dbe0eb578a3e8317a542d6bd", "eShop.Web.slnf", 1);

    /// <summary>Правки тел в десяти проектах OrchardCore, от общих библиотек до листьев.</summary>
    private static readonly Place[] s_bodies =
    [
        new("src/OrchardCore/OrchardCore/BackgroundTasks/BackgroundTaskMonitor.cs", "        var scheduler = GetScheduler(tenant, name);"),
        new("src/OrchardCore/OrchardCore.Data.YesSql/DbConnectionAccessor.cs", "        return _store.Configuration.ConnectionFactory.CreateConnection();"),
        new("src/OrchardCore/OrchardCore.DisplayManagement/Arguments.cs", "        var argumentsArray = arguments as T[] ?? arguments.ToArray();"),
        new("src/OrchardCore/OrchardCore.Infrastructure/Cache/CacheContextManager.cs", "        var entries = new List<CacheContextEntry>();"),
        new("src/OrchardCore/OrchardCore.Localization.Core/Data/DataLocalizer.cs", "        var culture = CultureInfo.CurrentUICulture;"),
        new("src/OrchardCore.Modules/OrchardCore.Users/AuditTrail/Registration/UserRegistrationEventHandler.cs", "        var userName = user.UserName;"),
        new("src/OrchardCore.Modules/OrchardCore.Admin/AdminAreaControllerRouteMapper.cs", "        var controllerAttribute = descriptor.ControllerTypeInfo.GetCustomAttribute<AdminAttribute>();"),
        new("src/OrchardCore.Modules/OrchardCore.Setup/Controllers/SetupController.cs", "        var databaseProvider = _shellSettings[\"DatabaseProvider\"];"),
        new("src/OrchardCore.Modules/OrchardCore.OpenId/Configuration/OpenIdClientConfiguration.cs", "        var settings = await _clientService.GetSettingsAsync();"),
        new("src/OrchardCore.Modules/OrchardCore.Demo/Controllers/HomeController.cs", "        _session = session;"),
    ];

    private static readonly Place s_api = new("src/OrchardCore/OrchardCore.Abstractions/IdGenerator.cs", "    public static string GenerateId()");

    /// <summary>Настройки рантайма, которые сравниваются. shipped — то, с чем воркер собран.</summary>
    private static readonly Dictionary<string, (string, string)[]> s_configs = new()
    {
        ["shipped"] = [],
        ["server"] = [("DOTNET_gcServer", "1"), ("DOTNET_GCHeapCount", "0"), ("DOTNET_GCConserveMemory", "0")],
        ["workstation"] = [("DOTNET_gcServer", "0"), ("DOTNET_GCHeapCount", "0"), ("DOTNET_GCConserveMemory", "0")],
    };

    /// <summary>Клонирует проекты, создаёт worktree и один раз проверяет каждое: планы MSBuild дальше берутся готовыми.</summary>
    public static void Prepare()
    {
        foreach (var subject in new[] { s_orchard, s_eshop })
        {
            var main = Path.Combine(Work, subject.Name, "main");
            if (!Directory.Exists(main))
            {
                Directory.CreateDirectory(main);
                Git(main, "init", "-q");
                Git(main, "remote", "add", "origin", subject.Url);
                Git(main, "fetch", "-q", "--depth", "1", "origin", subject.Commit);
            }
            foreach (var number in Enumerable.Range(1, subject.Trees).Where(n => !Directory.Exists(subject.Tree(n))))
                Git(main, "worktree", "add", "-q", "--detach", subject.Tree(number), subject.Commit);
            Session.Delete(subject.Home);
            using (var session = new Session(subject, subject.Home, s_sfah, new() { ["SFAH_MEMORY_MB"] = "6000" }))
            {
                foreach (var number in Enumerable.Range(1, subject.Trees))
                    Console.WriteLine($"{subject.Name} w{number}: {session.Check(number).Seconds:0.0} с");
            }
            foreach (var results in new[] { "results", "objects" })
                Directory.Delete(Path.Combine(subject.Home, "cache", results), recursive: true);
        }
    }

    public static void Measure(string[] what, Dictionary<string, string> options, string data, string command)
    {
        if (!Directory.Exists(s_orchard.Home))
            throw new Refusal("сначала: dotnet run --file profiling/scheduling.cs -- prepare");
        if (what.FirstOrDefault(name => !All.Contains(name)) is { } unknown)
            throw new Refusal($"нет замера {unknown}, есть {string.Join(", ", All)}");
        if (options.TryGetValue("--config", out var own))
        {
            var (name, settings) = own.Split(':', 2) is [var left, var right] ? (left, right) : throw new Refusal("нужно --config имя:ПЕРЕМЕННАЯ=значение,...");
            s_configs[name] = [.. settings.Split(',').Select(pair => pair.Split('=', 2)).Select(pair => (pair[0], pair[1]))];
            options.TryAdd("--configs", name);
        }
        Directory.CreateDirectory(data);
        // Всё, что запустит замер, живёт под общим пределом: при ошибке пострадает замер, а не вся машина.
        Directory.CreateDirectory(Group);
        File.WriteAllText($"{Group}/memory.limit_in_bytes", (GroupMegabytes << 20).ToString(CultureInfo.InvariantCulture));
        File.WriteAllText($"{Group}/cgroup.procs", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

        string[] List(string name, string otherwise) => options.GetValueOrDefault(name, otherwise).Split(',');
        int Runs(int otherwise) => int.Parse(options.GetValueOrDefault("--runs") ?? otherwise.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        foreach (var name in what)
        {
            var file = Path.Combine(data, name is "trace" ? "orchard.trace.tsv.gz" : name + ".tsv");
            var files = new List<string> { file };
            switch (name)
            {
                case "memory":
                    foreach (var cores in List("--cores", "4,12"))
                    foreach (var budget in List("--budgets", "2500,4000,6000"))
                    foreach (var run in Enumerable.Range(1, Runs(1)))
                    foreach (var config in List("--configs", "server,workstation"))
                        Memory(file, config, int.Parse(cores, CultureInfo.InvariantCulture), budget, run);
                    break;
                case "headline":
                    foreach (var run in Enumerable.Range(1, Runs(3)))
                        Headline(file, run);
                    break;
                case "wakeups":
                    foreach (var config in List("--configs", "server,workstation"))
                        Wakeups(file, config);
                    break;
                case "real":
                    foreach (var subject in new[] { s_eshop, s_orchard })
                    foreach (var cores in new[] { 1, 2, 4 })
                    foreach (var run in Enumerable.Range(1, Runs(3)))
                        Real(file, subject, cores, run);
                    break;
                case "trace":
                    Trace(s_orchard, file);
                    files.Add(Path.Combine(data, "eshop.trace.tsv.gz"));
                    Trace(s_eshop, files[1]);
                    break;
            }
            Console.WriteLine(Provenance.Write(files, "dotnet run --file profiling/scheduling.cs -- " + command,
                [.. new[] { s_orchard, s_eshop }.Select(s => (s.Name, $"{s.Url}@{s.Commit}"))],
                [("sdk", "11.0.100"), ("memory_cap_mb", GroupMegabytes.ToString(CultureInfo.InvariantCulture))], append: true));
        }
    }

    /// <summary>
    /// Память одного воркера по порядку: холодная проверка, простой, десять правок тела, простой, ещё три worktree, простой, десять правок
    /// во всех четырёх сразу, простой. Простой сокращён: сборка мусора приходит через 5 секунд, а не через 30, делает она то же самое.
    /// </summary>
    private static void Memory(string file, string config, int cores, string budget, int run)
    {
        Dictionary<string, string> environment = new()
        {
            ["SFAH_MEMORY_MB"] = budget, ["SFAH_LIMITS"] = $"relief-quiet=5000,idle-tick=1000,cores={cores}",
            ["DOTNET_PROCESSOR_COUNT"] = cores.ToString(CultureInfo.InvariantCulture),
        };
        using var session = Start(s_orchard, config, environment);
        void Record(int trees, string stage, Footprint peak, double seconds)
        {
            var now = session.Worker();
            Append(file, "config cores budget_mb run trees stage seconds peak_mb footprint_mb resident_mb managed_mb",
                config, cores, budget, run, trees, stage, seconds.ToString("0.00"), peak.Private, now.Private, now.Resident, session.ManagedMegabytes());
        }
        void Idle(int trees, string stage)
        {
            session.WaitForRelief();
            Record(trees, stage, default, 0);
        }

        var cold = session.Check(1);
        Record(1, "cold", cold.Peak, cold.Seconds);
        Idle(1, "cold-idle");
        var edits = Edits([1], run);
        Record(1, "edits", edits.Peak, edits.Seconds);
        Idle(1, "edits-idle");
        var joined = session.CheckAll([2, 3, 4]);
        Record(4, "join", joined.Peak, joined.Seconds);
        Idle(4, "join-idle");
        edits = Edits([1, 2, 3, 4], run + 100);
        Record(4, "edits", edits.Peak, edits.Seconds);
        Idle(4, "edits-idle");

        // Десять раундов: в каждом worktree правится одно и то же место, но по-своему. Время — медиана раунда.
        Measured Edits(int[] trees, int token)
        {
            var rounds = new List<Measured>();
            foreach (var (index, place) in s_bodies.Index())
            {
                foreach (var tree in trees)
                    Insert(s_orchard.Tree(tree), place, $"        _ = \"edit{token}-{tree}-{index}\".Length;\n");
                rounds.Add(session.CheckAll(trees));
            }
            return new(Median([.. rounds.Select(r => r.Seconds)]), new(rounds.Max(r => r.Peak.Private), rounds.Max(r => r.Peak.Resident)));
        }
    }

    private static void Headline(string file, int run)
    {
        using var session = Start(s_orchard, "shipped", new() { ["SFAH_MEMORY_MB"] = "6000" });
        void Step(string stage)
        {
            var (seconds, peak) = session.Check(1);
            Append(file, "stage run seconds peak_mb", stage, run, seconds.ToString("0.00"), peak.Private);
        }
        Step("cold");
        Insert(s_orchard.Tree(1), s_bodies[^1], $"        _ = \"run{run}\".Length;\n");
        Step("body-leaf");
        Insert(s_orchard.Tree(1), s_bodies[0], $"        _ = \"run{run}\".Length;\n");
        Step("body-base");
        Insert(s_orchard.Tree(1), s_api, $"    public static int Measured{run}() => 1;\n\n");
        Step("api-base");
    }

    /// <summary>Простой без сокращённых сроков: память до сборки мусора и после неё и минута пробуждений.</summary>
    private static void Wakeups(string file, string config)
    {
        const int Window = 60;
        using var session = Start(s_orchard, config, new() { ["SFAH_MEMORY_MB"] = "4000" });
        session.Check(1);
        var before = session.Worker();
        var watch = Stopwatch.StartNew();
        session.WaitForRelief();
        var relieved = watch.Elapsed.TotalSeconds;
        var after = session.Worker();
        var (daemon, worker) = session.Wakeups();
        Thread.Sleep(TimeSpan.FromSeconds(Window));
        var (daemonLater, workerLater) = session.Wakeups();
        Append(file, "config footprint_before_mb footprint_after_mb relieved_s daemon_per_s worker_per_s", config, before.Private, after.Private,
            relieved.ToString("0.0"), ((daemonLater - daemon) / (double)Window).ToString("0.00"), ((workerLater - worker) / (double)Window).ToString("0.00"));
    }

    private static void Real(string file, Subject subject, int cores, int run)
    {
        using var session = Start(subject, "shipped", new() { ["SFAH_MEMORY_MB"] = "6000" }, cores);
        Append(file, "solution cores run seconds", subject.Name, cores, run, session.Check(1).Seconds.ToString("0.00"));
    }

    private static void Trace(Subject subject, string file)
    {
        var trace = Path.Combine(Work, "trace.tsv");
        File.Delete(trace);
        using (var session = Start(subject, "shipped", new() { ["SFAH_MEMORY_MB"] = "6000", ["SFAH_PARALLEL"] = "1", ["SFAH_TRACE"] = trace }))
            session.Check(1);
        // Пути worktree и кэша в записи у каждой машины свои, а расчёту они не нужны.
        using var output = new GZipStream(File.Create(file), CompressionLevel.SmallestSize);
        using var writer = new StreamWriter(output) { NewLine = "\n" };
        foreach (var line in File.ReadLines(trace))
            writer.WriteLine(line.Replace(subject.Tree(1), "/src", StringComparison.Ordinal).Replace(Path.Combine(Work, "session"), "/home", StringComparison.Ordinal));
    }

    /// <summary>Новый демон, пустой кэш результатов, готовые планы и нетронутые worktree.</summary>
    private static Session Start(Subject subject, string config, Dictionary<string, string> environment, int? cores = null)
    {
        foreach (var number in Enumerable.Range(1, subject.Trees))
            Git(subject.Tree(number), "checkout", "-q", "--", ".");
        foreach (var (name, value) in s_configs.TryGetValue(config, out var settings) ? settings : throw new Refusal($"нет настроек {config}"))
            environment[name] = value;
        var home = Path.Combine(Work, "session");
        Session.Delete(home);
        Copy(subject.Home, home);
        return new(subject, home, s_sfah, environment, cores);
    }

    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(from, "cache"), "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static void Insert(string tree, Place place, string addition)
    {
        var path = Path.Combine(tree, place.File);
        var text = File.ReadAllText(path);
        if (text.Split(place.Before).Length != 2)
            throw new Refusal($"{place.File}: место правки должно встречаться один раз");
        File.WriteAllText(path, text.Replace(place.Before, addition + place.Before, StringComparison.Ordinal));
    }

    private static void Append(string file, string header, params object[] values)
    {
        if (!File.Exists(file))
            File.WriteAllText(file, header.Replace(' ', '\t') + "\n");
        var line = string.Join('\t', values);
        File.AppendAllText(file, line + "\n");
        Console.WriteLine(line);
    }

    public static double Median(double[] values)
    {
        Array.Sort(values);
        return (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
    }

    private static void Git(string directory, params string[] arguments) => Session.Execute("git", ["-C", directory, .. arguments], []);
}

/// <summary>Память воркера в мегабайтах: собственные страницы, как считает `sfah machine`, и всё, что он держит в памяти.</summary>
internal readonly record struct Footprint(long Private, long Resident);

internal sealed record Measured(double Seconds, Footprint Peak);

/// <summary>Свой SFAH_HOME: демон, воркер и кэш одного прогона.</summary>
internal sealed class Session(Subject subject, string home, string sfah, Dictionary<string, string> environment, int? cores = null) : IDisposable
{
    private int _relieved;

    public void Dispose() => Execute(sfah, ["stop"], Environment);

    private Dictionary<string, string> Environment => new(environment) { ["SFAH_HOME"] = home, ["LibraryRestore"] = "false", ["NuGetAudit"] = "false" };

    /// <summary>Останавливает демона, который мог остаться от прерванного замера, и удаляет папку.</summary>
    public static void Delete(string home)
    {
        if (!Directory.Exists(home))
            return;
        Execute(Path.Combine(Provenance.Root, "artifacts/dist/bin/sfah"), ["stop"], new() { ["SFAH_HOME"] = home });
        Directory.Delete(home, recursive: true);
    }

    public Measured Check(int tree) => CheckAll([tree]);

    /// <summary>Проверяет worktree одновременно. Ошибка в любом из них обрывает замер.</summary>
    public Measured CheckAll(int[] trees)
    {
        var peak = new Footprint();
        using var stop = new CancellationTokenSource();
        var sampler = Task.Factory.StartNew(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var now = Worker();
                peak = new(Math.Max(peak.Private, now.Private), Math.Max(peak.Resident, now.Resident));
                Thread.Sleep(50);
            }
        }, TaskCreationOptions.LongRunning);
        var watch = Stopwatch.StartNew();
        _relieved = Reliefs();
        Task.WaitAll(trees.Select(tree => Task.Factory.StartNew(() =>
        {
            string[] check = [sfah, "check", subject.Solution];
            string[] command = cores is { } count ? ["taskset", "-c", $"0-{count - 1}", .. check] : check;
            Execute(command[0], command[1..], Environment, subject.Tree(tree));
        }, TaskCreationOptions.LongRunning)));
        var seconds = watch.Elapsed.TotalSeconds;
        stop.Cancel();
        sampler.Wait();
        return new(seconds, peak);
    }

    /// <summary>Ждёт, пока демон попросит свободный воркер отдать память.</summary>
    public void WaitForRelief()
    {
        var watch = Stopwatch.StartNew();
        while (Reliefs() <= _relieved)
        {
            if (watch.Elapsed > TimeSpan.FromMinutes(2))
                throw new Refusal("свободный воркер не отдал память за две минуты");
            Thread.Sleep(100);
        }
        _relieved = Reliefs();
        Thread.Sleep(1000);
    }

    private int Reliefs()
    {
        var log = Path.Combine(home, "logs/daemon.log");
        return File.Exists(log) ? File.ReadLines(log).Count(line => line.Contains("мусор собран", StringComparison.Ordinal)) : 0;
    }

    public Footprint Worker()
    {
        try
        {
            if (Find("sfah-worker-roslyn") is not { } pid)
                return default;
            var fields = File.ReadLines($"/proc/{pid}/status").Select(line => line.Split(':', 2)).ToDictionary(p => p[0], p => p[1]);
            long Megabytes(string name) => long.Parse(fields[name].Trim().Split(' ')[0], CultureInfo.InvariantCulture) >> 10;
            return new(Megabytes("RssAnon") + Megabytes("VmSwap"), Megabytes("VmRSS"));
        }
        catch (Exception e) when (e is IOException or KeyNotFoundException)
        {
            // Процесс завершился, пока его читали.
            return default;
        }
    }

    public long ManagedMegabytes()
    {
        var status = JsonDocument.Parse(Execute(sfah, ["status", "--json"], Environment)).RootElement;
        return status.GetProperty("daemon").GetProperty("workers")[0].GetProperty("stats").GetProperty("managedBytes").GetInt64() >> 20;
    }

    /// <summary>Сколько раз просыпались демон и воркер.</summary>
    public (long Daemon, long Worker) Wakeups()
    {
        var status = JsonDocument.Parse(Execute(sfah, ["status", "--json"], Environment)).RootElement.GetProperty("daemon");
        long Of(int pid) => Directory.GetDirectories($"/proc/{pid}/task").Sum(task => File.ReadLines($"{task}/status")
            .Where(line => line.StartsWith("voluntary_ctxt_switches:", StringComparison.Ordinal)).Sum(line => long.Parse(line.Split(':')[1], CultureInfo.InvariantCulture)));
        return (Of(status.GetProperty("pid").GetInt32()), Of(status.GetProperty("workers")[0].GetProperty("pid").GetInt32()));
    }

    /// <summary>Процесс этого прогона: в его командной строке есть SFAH_HOME.</summary>
    private int? Find(string name)
    {
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), CultureInfo.InvariantCulture, out var pid))
                continue;
            try
            {
                var line = File.ReadAllText($"{directory}/cmdline");
                if (line.Contains(name, StringComparison.Ordinal) && line.Contains(home + "/", StringComparison.Ordinal))
                    return pid;
            }
            catch (IOException)
            {
            }
        }
        return null;
    }

    public static string Execute(string program, string[] arguments, Dictionary<string, string> environment, string? directory = null)
    {
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = directory ?? "" };
        foreach (var (name, value) in environment)
            start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output
            : throw new Refusal($"{program} {string.Join(' ', arguments)}: код {process.ExitCode}\n{output[..Math.Min(output.Length, 2000)]}{errors.Result}");
    }
}
