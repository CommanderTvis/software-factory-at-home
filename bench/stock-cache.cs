#!/usr/bin/env dotnet
// Файловый кэш готовых выходов, который есть в стоковом компиляторе и выключен по умолчанию: что он даёт второму worktree.
// Документ docs/stock-cache.md по этим данным строит stock-cache-report.cs, там же описано устройство замера.
//
//   mise run bench:cache                          # всё, около трёх часов
//   mise run bench:cache -- --repos eshop:1 --out /tmp/try.tsv
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
return Provenance.Run(() =>
{
    var options = args.ToList();
    string Option(string name, string fallback)
    {
        var at = options.IndexOf(name);
        if (at < 0)
            return fallback;
        if (at + 1 == options.Count)
            throw new Refusal($"у {name} нет значения");
        var value = options[at + 1];
        options.RemoveRange(at, 2);
        return value;
    }
    var repos = Option("--repos", "eshop:3,quartz:2");
    var output = Option("--out", Path.Combine(Provenance.Root, "bench/results/stock-cache.tsv"));
    if (options.Count > 0)
        throw new Refusal($"неизвестный параметр {options[0]}, есть --repos имя:прогонов,... и --out файл");
    Measure.All(repos, output);
});

/// <summary>Проект из repos.toml и его worktree. Те же папки, что у bench.</summary>
internal sealed class Repo
{
    private readonly Dictionary<string, string> _values;

    public Repo(string name, string work)
    {
        Name = name;
        _values = Read(Path.Combine(Provenance.Root, "bench/repos.toml"));
        if (!_values.ContainsKey($"{name}.url"))
            throw new Refusal($"в repos.toml нет {name}");
        Folder = Path.Combine(work, name);
    }

    public string Name { get; }
    public string Folder { get; }
    public string Solution => _values[$"{Name}.solution"];
    public string Commit => _values[$"{Name}.commit"];
    public string Source => $"{_values[$"{Name}.url"]}@{Commit}";
    public string Leaf(string key) => _values[$"{Name}.leaf.{key}"];
    public string Root(string key) => _values[$"{Name}.root.{key}"];
    public string Tree(int number) => Path.Combine(Folder, $"w{number}");

    public IEnumerable<(string Name, string Value)> Environment =>
        _values.TryGetValue($"{Name}.env", out var text) ? Regex.Matches(text, "(\\w+) = \"(.*?)\"").Select(m => (m.Groups[1].Value, m.Groups[2].Value)) : [];

    // Из TOML нужны только секции, строки и одна вложенная таблица. Она остаётся текстом.
    private static Dictionary<string, string> Read(string path)
    {
        var (section, result) = ("", new Dictionary<string, string>());
        foreach (Match match in Regex.Matches(File.ReadAllText(path), "^(?:\\[(?<section>[\\w.]+)\\]|(?<key>\\w+) = (?:\"\"\"\\n?(?<long>.*?)\"\"\"|\"(?<text>.*?)\"|(?<table>\\{.*?\\})))$",
            RegexOptions.Multiline | RegexOptions.Singleline))
        {
            if (match.Groups["section"].Success)
                section = match.Groups["section"].Value;
            else
                result[$"{section}.{match.Groups["key"].Value}"] = match.Groups["long"].Value + match.Groups["text"].Value + match.Groups["table"].Value;
        }
        return result;
    }

    public void Prepare()
    {
        var main = Path.Combine(Folder, "main");
        if (!Directory.Exists(Path.Combine(main, ".git")))
        {
            Directory.CreateDirectory(main);
            Tool.Run("git", ["-C", main, "init", "-q"]);
            Tool.Run("git", ["-C", main, "remote", "add", "origin", Source.Split('@')[0]]);
            Tool.Run("git", ["-C", main, "fetch", "-q", "--depth", "1", "origin", Commit]);
        }
        foreach (var number in (int[])[1, 2])
            if (!File.Exists(Path.Combine(Tree(number), ".git")))
            {
                Tool.Run("git", ["-C", main, "worktree", "prune"]);
                Tool.Run("git", ["-C", main, "worktree", "add", "-q", "--detach", Tree(number), Commit]);
            }
    }

    public void Clean(int number)
    {
        Tool.Run("git", ["-C", Tree(number), "reset", "-q", "--hard", Commit]);
        Tool.Run("git", ["-C", Tree(number), "clean", "-xdfq"]);
    }

    /// <summary>Правки те же, что в bench/lib/Repo.cs: тело метода в листе и в корне, новый публичный метод в корне.</summary>
    public void Edit(int number, string step, string token)
    {
        var place = step == "leaf-body" ? Leaf : (Func<string, string>)Root;
        var before = place("before");
        var text = Insert(Original(place("file")), before, $"{Regex.Match(before, "^ *").Value}_ = \"{token}\".Length;\n");
        if (step == "root-api")
            text = Insert(text, place("api_before"), "    /// <summary>Добавлено стендом.</summary>\n    /// <returns>Число.</returns>\n"
                + $"    public static int Bench{token}() => 1;\n\n");
        File.WriteAllText(Path.Combine(Tree(number), place("file")), text);
    }

    /// <summary>Строка перед местом правки в листе, для проверки ошибок и предупреждений.</summary>
    public void EditLeaf(int number, string line) =>
        File.WriteAllText(Path.Combine(Tree(number), Leaf("file")), Insert(Original(Leaf("file")), Leaf("before"), $"        {line}\n"));

    private string Original(string file) => Tool.Run("git", ["-C", Tree(1), "show", $"{Commit}:{file}"]);

    private static string Insert(string text, string before, string addition) =>
        text.Split(before).Length == 2 ? text.Replace(before, addition + before) : throw new Refusal($"место правки должно встречаться один раз: {before}");
}

internal static class Tool
{
    public static string Run(string program, string[] arguments, string? folder = null)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, WorkingDirectory = folder ?? "" })!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? text : throw new Refusal($"{program} {string.Join(' ', arguments)}: код {process.ExitCode}");
    }
}

/// <summary>Все процессы сборки живут в одной cgroup v1 с пределом памяти, как в bench/lib/Shell.cs.</summary>
internal sealed class Cgroup : IDisposable
{
    private const string Memory = "/sys/fs/cgroup/memory/sfah-cache", Cpu = "/sys/fs/cgroup/cpuacct/sfah-cache";
    public const int CapMb = 13312;

    public Cgroup()
    {
        Directory.CreateDirectory(Memory);
        Directory.CreateDirectory(Cpu);
        Kill();
        File.WriteAllText($"{Memory}/memory.limit_in_bytes", $"{(long)CapMb << 20}");
    }

    /// <summary>Процесс входит в группу до exec, поэтому в неё попадают и все его потомки.</summary>
    public static ProcessStartInfo Enter(IEnumerable<string> command) =>
        new("/bin/sh", ["-c", $"echo $$ > {Memory}/cgroup.procs && echo $$ > {Cpu}/cgroup.procs && exec \"$@\"", "sh", .. command]);

    public static HashSet<int> Processes() => [.. ((string[])[Memory, Cpu]).SelectMany(path => File.ReadAllLines($"{path}/cgroup.procs")).Select(int.Parse)];

    public void Kill()
    {
        for (var clock = Stopwatch.StartNew(); Processes() is { Count: > 0 } processes; Thread.Sleep(100))
        {
            if (clock.Elapsed.TotalSeconds > 60)
                throw new Refusal("процессы стенда не завершаются");
            foreach (var id in processes)
                try { Process.GetProcessById(id).Kill(); }
                catch (ArgumentException) { }
        }
    }

    public double CpuSeconds() => long.Parse(File.ReadAllText($"{Cpu}/cpuacct.usage")) / 1e9;

    /// <summary>Анонимная и отображённая память. Общая страница посчитана один раз.</summary>
    public double MemoryMb() => File.ReadLines($"{Memory}/memory.stat").Select(line => line.Split(' ')).Where(p => p[0] is "total_rss" or "total_mapped_file").Sum(p => double.Parse(p[1])) / (1 << 20);

    public string OomKills() => Regex.Match(File.ReadAllText($"{Memory}/memory.oom_control"), "oom_kill \\d+").Value;

    public void Dispose()
    {
        Kill();
        Directory.Delete(Memory);
        Directory.Delete(Cpu);
    }
}

internal sealed class Measure(Cgroup cgroup, Repo repo, string mode, string work, bool logged)
{
    public static readonly string[] Modes = ["default", "cache", "cache-pathmap"];
    public const string Columns = "time\trepo\tmode\tsession\tlogged\tstep\tstatus\twall_s\tcpu_s\tmem_peak_mb\tmem_after_mb\tcache_mb\thits\tmisses\tstored\trestored\tsteal_pct\tkey_differs\tmissed";
    public const string CheckColumns = "repo\tmode\tcheck\texit\tresult";
    private static readonly string[] Code = ["bench/stock-cache.cs", "bench/repos.toml", "scripts/lib/Provenance.cs"];
    private const int LimitSeconds = 900;

    private readonly string _cache = Path.Combine(work, "roslyn-cache"), _logs = Path.Combine(work, "roslyn-logs");
    private readonly Dictionary<string, long> _read = [];

    public static void All(string list, string output)
    {
        if (Tool.Run("git", ["-C", Provenance.Root, "status", "--porcelain", "--", .. Code]) is { Length: > 0 } changed)
            throw new Refusal($"сначала закоммитьте код замера:\n{changed}");
        var work = Environment.GetEnvironmentVariable("BENCH_WORK") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache/sfah-bench");
        Directory.CreateDirectory(work);
        var checks = output.Replace(".tsv", "-check.tsv");
        File.WriteAllText(output, Columns + "\n");
        File.WriteAllText(checks, CheckColumns + "\n");
        var (sources, details) = (new List<(string, string)>(), new List<(string, string)>());
        using var cgroup = new Cgroup();
        foreach (var item in list.Split(','))
        {
            var repo = new Repo(item.Split(':')[0], work);
            var sessions = int.Parse(item.Split(':')[1]);
            repo.Prepare();
            sources.Add((repo.Name, repo.Source));
            details.Add(($"sdk_{repo.Name}", Tool.Run("dotnet", ["--version"], repo.Tree(1)).Trim()));
            details.Add(($"sessions_{repo.Name}", $"{sessions} + 1 with the server log"));
            // Прогон без записи: пакеты скачаны, SDK лежит в страничном кэше.
            new Measure(cgroup, repo, "default", work, logged: false).Session(0, null);
            for (var session = 1; session <= sessions + 1; session++)
                foreach (var mode in Modes)
                    new Measure(cgroup, repo, mode, work, logged: session > sessions).Session(session, output);
            foreach (var mode in Modes)
                new Measure(cgroup, repo, mode, work, logged: true).Verify(checks);
        }
        details.Add(("memory_cap_mb", $"{Cgroup.CapMb}"));
        Console.WriteLine(Provenance.Write([output, checks], $"mise run bench:cache -- --repos {list}", sources, details, Code));
    }

    /// <summary>Чистые worktree, пустой кэш, новые серверы. Первый worktree собирает раньше второго, правки у них одинаковые.</summary>
    private void Session(int session, string? output)
    {
        Reset();
        try
        {
            void Step(string step, int tree) => Record(session, step, tree, output);
            Step("first-w1", 1);
            Step("fresh-none", 2);
            if (output is null)
                return;
            Step("noop", 2);
            foreach (var edit in (string[])["leaf-body", "root-body", "root-api", "undo"])
            {
                foreach (var tree in (int[])[1, 2])
                {
                    // Откат возвращает файл к состоянию после root-body: такой вход компилятор уже видел.
                    repo.Edit(tree, edit == "undo" ? "root-body" : edit, $"S{session}");
                    Step($"{(tree == 1 ? "new" : "repeat")}-{edit}", tree);
                }
            }
            foreach (var edit in (string[])["leaf-body", "root-body", "root-api"])
            {
                repo.Clean(2);
                repo.Edit(2, edit, $"S{session}Fresh");
                Step($"fresh-{edit}", 2);
            }
        }
        finally
        {
            cgroup.Kill();
            repo.Clean(1);
            repo.Clean(2);
        }
    }

    private void Reset()
    {
        cgroup.Kill();
        repo.Clean(1);
        repo.Clean(2);
        foreach (var folder in (string[])[_cache, _logs])
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
            Directory.CreateDirectory(folder);
        }
        _read.Clear();
    }

    private (int Exit, string Output, double Seconds) Build(int tree, string target, string buildMode, params string[] extra)
    {
        var command = new List<string> { "dotnet", "build", target, "-tl:off", "-v:q", "-nologo", "-p:SharedCompilationId=sfah-cache" };
        command.AddRange(extra);
        // Те же настройки, что в eng/targets/CachingCompiler.props самого Roslyn.
        if (buildMode is "cache-pathmap" or "pathmap")
            command.AddRange([$"-p:PathMap={repo.Tree(tree)}/=/_/", "-p:EnableSourceLink=false"]);
        var start = Cgroup.Enter(command);
        start.WorkingDirectory = repo.Tree(tree);
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        foreach (var (name, value) in repo.Environment.Append(("NuGetAudit", "false")).Append(("DOTNET_CLI_TELEMETRY_OPTOUT", "1")))
            start.Environment[name] = value;
        // Стенд сам работает под dotnet, и его переменные не должны доставаться сборке.
        foreach (var name in (string[])["MSBUILD_EXE_PATH", "MSBuildSDKsPath", "MSBuildExtensionsPath", "DOTNET_HOST_PATH", "DOTNET_CLI_USE_MSBUILD_SERVER"])
            start.Environment.Remove(name);
        if (buildMode is "cache" or "cache-pathmap")
            start.Environment["ROSLYN_CACHE_PATH"] = _cache;
        if (logged)
            start.Environment["RoslynCommandLineLogFile"] = _logs;
        var clock = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var text = new StringBuilder();
        void Append(object _, DataReceivedEventArgs e) { lock (text) text.AppendLine(e.Data); }
        process.OutputDataReceived += Append;
        process.ErrorDataReceived += Append;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        // Серверы наследуют вывод, поэтому ждать его конца нельзя: WaitForExit без предела не вернулся бы.
        if (!process.WaitForExit(LimitSeconds * 1000))
        {
            cgroup.Kill();
            throw new Refusal($"{repo.Name} {buildMode}: сборка дольше {LimitSeconds} с");
        }
        var seconds = clock.Elapsed.TotalSeconds;
        Thread.Sleep(200);
        lock (text)
            return (process.ExitCode, text.ToString(), seconds);
    }

    private void Record(int session, string step, int tree, string? output)
    {
        CheckAliens();
        var (cpu, oom, stolen, peak, done) = (cgroup.CpuSeconds(), cgroup.OomKills(), Steal(), 0.0, false);
        var sampler = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                peak = Math.Max(peak, cgroup.MemoryMb());
                Thread.Sleep(100);
            }
        });
        sampler.Start();
        (int Exit, string Output, double Seconds) build;
        try
        {
            build = Build(tree, repo.Solution, mode, "-clp:ErrorsOnly");
        }
        finally
        {
            Volatile.Write(ref done, true);
            sampler.Join();
        }
        cpu = cgroup.CpuSeconds() - cpu;
        var steal = Steal();
        var stealPercent = 100 * (steal.Stolen - stolen.Stolen) / Math.Max(1, steal.All - stolen.All);
        if (build.Exit != 0 || cgroup.OomKills() != oom)
            throw new Refusal($"{repo.Name} {mode} {step}: сборка упала\n{build.Output}");
        var cacheMb = double.Parse(Tool.Run("du", ["-sk", _cache]).Split('\t')[0]) / 1024;
        var log = logged && mode != "default" ? ReadLog(tree) : ["-", "-", "-", "-", "-", "-"];
        var row = string.Join('\t', $"{DateTime.UtcNow:yyyy-MM-dd'T'HH:mm:ss'Z'}", repo.Name, mode, session, logged ? 1 : 0, step, "ok", $"{build.Seconds:F2}", $"{cpu:F2}", $"{peak:F0}",
            $"{cgroup.MemoryMb():F0}", $"{cacheMb:F1}", log[0], log[1], log[2], log[3], $"{stealPercent:F1}", log[4], log[5]);
        Console.WriteLine(row);
        if (output is not null)
            File.AppendAllText(output, row + "\n");
    }

    private static (double Stolen, double All) Steal()
    {
        var fields = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(double.Parse).ToArray();
        return (fields[7], fields.Sum());
    }

    /// <summary>Чужой сервер сборки забрал бы работу на себя, и она выпала бы из замера.</summary>
    private static void CheckAliens()
    {
        var own = Cgroup.Processes();
        foreach (var folder in Directory.EnumerateDirectories("/proc").Where(f => int.TryParse(Path.GetFileName(f), out var id) && !own.Contains(id)))
        {
            string line;
            try { line = File.ReadAllText($"{folder}/cmdline").Replace('\0', ' '); }
            catch (IOException) { continue; }
            if (line.Contains("VBCSCompiler") || line.Contains("/nodemode:") || line.Contains("sfah-worker-roslyn"))
                throw new Refusal($"вне стенда работает сервер сборки, остановите его: {Path.GetFileName(folder)} {line}");
        }
    }

    /// <summary>Новое в журнале сервера: попадания, промахи, записи, сколько попаданий дали тот же файл, чем отличались ключи.</summary>
    private string[] ReadLog(int tree)
    {
        var text = new StringBuilder();
        foreach (var file in Directory.GetFiles(_logs))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            stream.Position = _read.GetValueOrDefault(file);
            text.Append(new StreamReader(stream).ReadToEnd());
            _read[file] = stream.Length;
        }
        var log = text.ToString();
        var hits = Regex.Matches(log, "Cache hit satisfied: (\\S+) \\[(\\w+)\\]");
        // Вернул ли кэш файл на место: содержимое в obj то же, что в записи кэша.
        var built = Outputs(tree).ToLookup(Path.GetFileName);
        var restored = hits.Count(hit => built[hit.Groups[1].Value].Any(file => Same(file, Path.Combine(_cache, hit.Groups[1].Value, hit.Groups[2].Value, "assembly"))));
        var reasons = Regex.Matches(log, "^\\+ +\"(\\w+)\": ", RegexOptions.Multiline).CountBy(m => m.Groups[1].Value).OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal);
        var missed = Regex.Matches(log, "Cache miss: (\\S+)");
        return [$"{hits.Count}", $"{missed.Count}", $"{Regex.Count(log, "Cache stored: ")}", $"{restored}", string.Join(';', reasons.Select(p => $"{p.Key}:{p.Value}")) is { Length: > 0 } list ? list : "-",
            string.Join(';', missed.Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal)) is { Length: > 0 } names ? names : "-"];
    }

    private IEnumerable<string> Outputs(int tree) =>
        Directory.EnumerateFiles(repo.Tree(tree), "*", SearchOption.AllDirectories).Where(f => f.Contains("/obj/") && Path.GetExtension(f) is ".dll" or ".pdb");

    private static bool Same(string left, string right) => File.ReadAllBytes(left).AsSpan().SequenceEqual(File.ReadAllBytes(right));

    /// <summary>То же ли видит человек: файлы, ошибки, предупреждения, строгость из .editorconfig.</summary>
    private void Verify(string output)
    {
        void Write(string check, int exit, string result)
        {
            var row = string.Join('\t', repo.Name, mode, check, exit, result);
            Console.WriteLine(row);
            File.AppendAllText(output, row + "\n");
        }
        string[] loose = ["-p:TreatWarningsAsErrors=false"];
        (int, string) Leaf(int tree)
        {
            var build = Build(tree, repo.Leaf("project"), mode, loose);
            // Путь worktree убран: у двух worktree он разный. Чужие предупреждения проекта не считаются.
            var messages = build.Output.Replace(repo.Tree(tree) + "/", "").Split('\n').Select(line => Regex.Match(line, "^\\s*(\\S+\\(\\d+,\\d+\\)): (error|warning) (CS\\d+): (.*?)( \\[.*)?$"))
                .Where(m => m.Success && m.Groups[1].Value.Contains(Path.GetFileName(repo.Leaf("file")))).Select(m => $"{m.Groups[2]} {m.Groups[3]} {m.Groups[1]}").Distinct().Order(StringComparer.Ordinal);
            return (build.Exit, string.Join("; ", messages) is { Length: > 0 } text ? text : "nothing");
        }
        try
        {
            if (mode == "cache-pathmap")
            {
                // Файлы из кэша против честной компиляции с тем же PathMap, но без кэша.
                Reset();
                Build(1, repo.Solution, mode);
                Build(2, repo.Solution, mode);
                var restored = Outputs(2).ToDictionary(f => f, File.ReadAllBytes);
                repo.Clean(2);
                var exit = Build(2, repo.Solution, "pathmap").Exit;
                var other = restored.Where(p => !File.Exists(p.Key) || !File.ReadAllBytes(p.Key).AsSpan().SequenceEqual(p.Value)).Select(p => p.Key).ToList();
                Write("files", exit, $"{restored.Count - other.Count} of {restored.Count}; {string.Join(' ', other.Select(Path.GetFileName).Distinct().Order(StringComparer.Ordinal))}");
            }
            foreach (var (check, line) in (ReadOnlySpan<(string, string)>)[("error", "int bench = \"text\";"), ("warning", "int bench = 0;")])
            {
                Reset();
                foreach (var tree in (int[])[1, 2])
                {
                    repo.EditLeaf(tree, line);
                    var (exit, text) = Leaf(tree);
                    Write($"{check}-w{tree}", exit, text);
                }
            }
            // Первый worktree уже собран с предупреждением. Теперь настройки делают его ошибкой.
            File.AppendAllText(Path.Combine(repo.Tree(1), Path.GetDirectoryName(repo.Leaf("project"))!, ".editorconfig"), "\n[*.cs]\ndotnet_diagnostic.CS0219.severity = error\n");
            var (code, strict) = Leaf(1);
            Write("editorconfig", code, strict);
        }
        finally
        {
            cgroup.Kill();
            repo.Clean(1);
            repo.Clean(2);
        }
    }
}
