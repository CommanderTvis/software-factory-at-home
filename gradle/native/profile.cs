#!/usr/bin/env dotnet
// Куда уходит время сборки в образе: чужой байт-код в интерпретаторе, JIT, код от JIT, код образа, другие процессы. И из каких jar он пришёл.
//
//   mise run gradle:native:profile                                       три проекта, по три раза
//   mise run gradle:native:profile -- --project java --out /tmp/try      проба, паспорт не пишется
//
// Сборки две: первая после запуска в новом worktree и правка одной строки после перезапуска демона. Процессор делит perf (отсчёты
// каждую миллисекунду на каждом ядре), по самому верхнему кадру. Чей байт-код выполнялся, perf не видит: это раз в 4 мс говорит сам
// образ (java/feature/Profile.java). Каждая сборка идёт ещё и без всякого профиля: столбец plain_s показывает, сколько он стоит.
// Время команды делится так: в каждом окне 10 мс оно распределено между частями по их процессору, пустое окно — ожидание.
// Нужны Linux с cgroup, root, perf и образ: mise run gradle:native:build -- image --symbols
#:include lib/Runner.cs
#:include ../../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:native:profile -- [--project имя]... [--rounds 3] [--out папка]", ["--project", "--rounds", "--out"]);
    var names = options.All("--project") is { Length: > 0 } asked ? asked : ["dgs", "service", "java"];
    var rounds = int.Parse(options["--rounds"] ?? "3", CultureInfo.InvariantCulture);
    var trial = options["--out"] is not null;
    var target = Directory.CreateDirectory(options["--out"] ?? Host.At("gradle/native/results")).FullName;
    string[] code = ["gradle/native/profile.cs", "gradle/native/lib", "gradle/native/pins.json", "gradle/native/projects.json", "gradle/native/patches", "gradle/native/java", "gradle/native/build", "gradle/engine/java", "gradle/engine/patches", "src"];
    if (!trial)
        Provenance.Require(code);
    var dgs = new Project
    {
        Name = "dgs", Title = "DGS framework (Kotlin and Java, Netflix)", Url = "https://github.com/Netflix/dgs-framework", Commit = "9a12e2467c0c85bd3ad9134c5b3b9e2674fe751b",
        Tasks = [":graphql-dgs:classes"], File = "graphql-dgs/src/main/java/com/netflix/graphql/dgs/DgsCodeRegistry.java",
        Line = "public @interface DgsCodeRegistry {", Body = "public @interface DgsCodeRegistry {\n    String probe{n}() default \"\";",
    };
    Runner.PrepareHome(Runner.UserHome);
    using var box = new Box();
    foreach (var name in names)
    {
        var project = name == dgs.Name ? dgs : Project.All().GetValueOrDefault(name) ?? throw new Refusal($"нет такого проекта: {name}");
        project.Prepare(1);
        Runner.Ready(project);
        List<string> rows = [Profiler.Header];
        // Нечётные сборки — без профиля.
        for (var round = 1; round <= rounds; round++)
        {
            var plain = new Profiler(box, project, cache: project != dgs).Pair(round, profile: false);
            var profiled = new Profiler(box, project, cache: project != dgs).Pair(round, profile: true);
            foreach (var (one, two) in profiled.Zip(plain))
                rows.AddRange(one.Rows.Select(r => $"{project.Name}\t{round}\t{one.Build}\t{r}").Append($"{project.Name}\t{round}\t{one.Build}\ttotal\tplain\t{Profiler.Text(two.Cpu)}\t{Profiler.Text(two.Seconds)}\t\t\t\t\t\t\t"));
        }
        var file = Path.Combine(target, $"profile.{project.Name}.tsv");
        File.WriteAllLines(file, rows);
        Console.WriteLine(string.Join('\n', rows.Where(r => r.Split('\t')[3] != "jar").Concat(rows.Where(r => r.Split('\t')[3] == "jar").Take(24))));
        if (!trial)
            Provenance.Write([file], $"mise run gradle:native:profile -- --project {project.Name} --rounds {rounds}", [(project.Name, project.Source)],
                [("gradle", Pins.GradleVersion), ("tasks", string.Join(' ', project.Tasks)), ("memory_limit_gb", $"{Box.LimitGb}")], code);
    }
    Box.Kill();
});

internal sealed record Measured(string Build, double Seconds, double Cpu, List<string> Rows);

internal sealed partial class Profiler(Box box, Project project, bool cache)
{
    public const string Header = "project\tround\tbuild\trow\tname\tcpu_s\twall_s\tinterpreted_s\tjit_s\tcompiled_s\trun_methods\trun_kb\tloaded_methods\tloaded_kb";
    private static string Sfah => Host.At("target/release/sfah");
    private static string Image => Setup.All.Single(s => s.Name == "image").Home!();
    private readonly string home = Path.Combine(Pins.Work, "profile", "home");
    private readonly string folder = Path.Combine(Pins.Work, "profile", "data");

    public static string Text(double value) => value.ToString("0.000", CultureInfo.InvariantCulture);

    /// <summary>Первая сборка на пустом месте, затем новый демон и правка.</summary>
    public List<Measured> Pair(int round, bool profile)
    {
        Box.Kill();
        project.Clean(1);
        Host.Delete(home);
        Host.Delete(Path.Combine(Runner.UserHome, "caches", "build-cache-1"));
        var first = Build("first", profile);
        Box.Kill();
        project.Edit(1, 9000 + round * 2 + (profile ? 1 : 0));
        return [first, Build("edit", profile)];
    }

    private Measured Build(string build, bool profile)
    {
        Host.Delete(folder);
        Directory.CreateDirectory(folder);
        List<(string, string)> environment = [("GRADLE_USER_HOME", Runner.UserHome), ("JAVA_HOME", Pins.Jdk("25")), ("SFAH_HOME", home), ("SFAH_GRADLE_DIST", Image)];
        if (profile)
            environment.Add(("SFAH_NATIVE_PROFILE", folder));
        var command = new Command(Sfah, ["gradle", "--offline", "--console=plain", "--no-scan", "--parallel", "--build-cache", cache ? "--configuration-cache" : "--no-configuration-cache",
            "-I", Host.At("kotlin/gradle/repositories.init.gradle"), "-I", Host.At("gradle/native/repositories.init.gradle"), .. project.Tasks], project.At(1), [.. environment]);
        var data = Path.Combine(folder, "perf.data");
        using var perf = profile ? Process.Start(new ProcessStartInfo(Perf, ["record", "-q", "-B", "-N", "-a", "-k", "CLOCK_MONOTONIC", "-e", "cpu-clock", "-c", "1000000", "-m", "4096", "-o", data]) { RedirectStandardError = true }) : null;
        if (profile)
            for (var i = 0; i < 100 && !File.Exists(data); i++)
                Thread.Sleep(50);
        Thread.Sleep(300);
        var processes = new Dictionary<int, string>();
        var done = false;
        var watcher = new Thread(() =>
        {
            for (; !Volatile.Read(ref done); Thread.Sleep(15))
                foreach (var pid in Box.Pids())
                    // Процесс сначала запущен, а потом становится другой программой.
                    if (Kind(pid) is { } kind && kind != "")
                        lock (processes)
                            processes[pid] = kind;
        });
        watcher.Start();
        var from = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        var result = box.Run(command);
        var to = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        done = true;
        watcher.Join();
        if (result.Codes[0] != 0)
            throw new Refusal($"{project.Name} {build}: код {result.Codes[0]}\n{string.Join('\n', result.Outputs[0].Split('\n').TakeLast(40))}");
        if (!profile)
            return new(build, result.Seconds, result.Cpu, []);
        Host.Run("kill", ["-INT", $"{perf!.Id}"]);
        perf.WaitForExit();
        File.WriteAllText(Path.Combine(folder, "stop"), "");
        for (var i = 0; !File.Exists(Path.Combine(folder, "done")); i++)
        {
            if (i > 600)
                throw new Refusal("демон не записал профиль: образ собран без Profile.java или демон не запускался");
            Thread.Sleep(100);
        }
        return new(build, result.Seconds, result.Cpu, Rows(data, processes, from, to));
    }

    private static string Perf { get; } = Directory.Exists("/usr/lib/linux-tools")
        && Directory.EnumerateFiles("/usr/lib/linux-tools", "perf", new EnumerationOptions { RecurseSubdirectories = true }).FirstOrDefault() is { } own ? own : "perf";

    private static string? Kind(int pid)
    {
        try
        {
            var line = File.ReadAllText($"/proc/{pid}/cmdline").Replace('\0', ' ');
            return line.Contains("GradleDaemon", StringComparison.Ordinal) ? "daemon"
                : line.Contains("KotlinCompileDaemon", StringComparison.Ordinal) || line.Contains("/programs/", StringComparison.Ordinal) ? "Kotlin compiler"
                : line.Contains("GradleWorkerMain", StringComparison.Ordinal) ? "Gradle worker"
                : line.Contains("gradle-native", StringComparison.Ordinal) || line.StartsWith(Sfah, StringComparison.Ordinal) ? "client"
                : line == "" ? "" : "other process";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // comm pid/tid время: отсчёт адрес символ (файл)
    [GeneratedRegex(@"^\s*(?<comm>.*?)\s+(?<pid>-?\d+)/(?<tid>\d+)\s+(?<time>[\d.]+):\s+(?<ip>[0-9a-f]+)\s+(?<sym>.*)\s\((?<dso>.*)\)$")]
    private static partial Regex Sample { get; }

    [GeneratedRegex(@"^T (?<time>\d+) (?<cpu>\d+)$")]
    private static partial Regex Tick { get; }

    [GeneratedRegex(@"CodeMap\] method=(?<class>[^ (]+)\.(?<method>[^. (]+)\(")]
    private static partial Regex Compiled { get; }

    public const string Interpreted = "interpreted code", Jit = "JIT compiler", Hot = "code from the JIT", Ahead = "ahead-of-time code";

    // Имя функции в образе — класс без пакета, метод и номер: InterpreterToVM_dispatchInvocation_f3a1.
    [GeneratedRegex(@"^(Heap)?Interpreter(?!Resolved|Support)|InterpreterAccessStub|^MethodHandleInterpreterUtils_|^RistrettoProfileSupport_|^RistrettoMethod_|^crema_enter")]
    private static partial Regex Interpreting { get; }

    [GeneratedRegex(@"^(\w*Crema|Interpreter(Resolved|Support)|RistrettoInterpreterSupport|ClassfileParser|ParserKlass|ParserMethod|ImageSymbolSet|RuntimeClassLoading|\w*ClassRegistry|DynamicHub|CodeInfoDecoder|FrameInfoDecoder|JavaStackWalker)")]
    private static partial Regex Loading { get; }

    private static string Part(string comm, string symbol, string file)
    {
        // Linux оставляет от имени потока последние 15 букв.
        if (comm.Contains("etto Compiler", StringComparison.Ordinal))
            return Jit;
        if (comm.StartsWith("sfah-profile", StringComparison.Ordinal))
            return "the profiler";
        if (comm.StartsWith("ations Thread", StringComparison.Ordinal))
            return $"{Ahead}: garbage collector";
        if (file.StartsWith("[kernel", StringComparison.Ordinal) || file is "[vdso]" or "[guest.kernel.kallsyms]")
            return $"{Ahead}: Linux kernel";
        if (file.EndsWith("/gradle-native", StringComparison.Ordinal))
            return Interpreting.IsMatch(symbol) ? Interpreted : Loading.IsMatch(symbol) ? $"{Ahead}: loading classes and walking stacks" : $"{Ahead}: Gradle, JDK and libraries";
        // Память без файла perf называет /tmp/perf-номер.map.
        return file.StartsWith('/') && !PerfMap.IsMatch(file) ? $"{Ahead}: native libraries" : Hot;
    }

    [GeneratedRegex(@"/perf-\d+\.map$")]
    private static partial Regex PerfMap { get; }

    private List<string> Rows(string data, Dictionary<int, string> processes, double from, double to)
    {
        const double Window = 0.01;
        var cpu = new Dictionary<string, double>(StringComparer.Ordinal);
        var windows = Enumerable.Range(0, (int)Math.Ceiling((to - from) / Window)).Select(_ => new Dictionary<string, int>(StringComparer.Ordinal)).ToArray();
        var symbols = new Dictionary<string, int>(StringComparer.Ordinal);
        var start = new ProcessStartInfo(Perf, ["script", "-i", data, "--ns", "-F", "comm,pid,tid,time,ip,sym,dso"]) { RedirectStandardOutput = true, RedirectStandardError = true };
        using (var script = Process.Start(start)!)
        {
            script.ErrorDataReceived += (_, _) => { };
            script.BeginErrorReadLine();
            while (script.StandardOutput.ReadLine() is { } line)
            {
                if (Sample.Match(line) is not { Success: true } match || !processes.TryGetValue(int.Parse(match.Groups["pid"].Value, CultureInfo.InvariantCulture), out var process))
                    continue;
                var time = double.Parse(match.Groups["time"].Value, CultureInfo.InvariantCulture);
                if (time < from || time >= to)
                    continue;
                var part = process == "daemon" ? Part(match.Groups["comm"].Value, match.Groups["sym"].Value, match.Groups["dso"].Value) : process;
                cpu[part] = cpu.GetValueOrDefault(part) + 0.001;
                var window = windows[(int)((time - from) / Window)];
                window[part] = window.GetValueOrDefault(part) + 1;
            }
        }
        var wall = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var window in windows)
            foreach (var (part, share) in window.Count == 0 ? [("waiting", 1.0)] : window.Select(w => (w.Key, w.Value / (double)window.Values.Sum())))
                wall[part] = wall.GetValueOrDefault(part) + Window * share;
        List<string> rows = [.. cpu.Keys.Append("waiting").OrderBy(p => p, StringComparer.Ordinal).Select(p => $"part\t{p}\t{Text(cpu.GetValueOrDefault(p))}\t{Text(wall.GetValueOrDefault(p))}\t\t\t\t\t\t\t")];
        rows.Add($"total\tprofiled\t{Text(cpu.Values.Sum())}\t{Text(to - from)}\t\t\t\t\t\t\t");
        rows.AddRange(Jars(cpu));
        return rows;
    }

    private sealed class Jar
    {
        public double Interpreted, Jit, Hot;
        public long RunMethods, RunBytes, Methods, Bytes;
    }

    /// <summary>Доли jar внутри трёх частей. Доли даёт образ, сами секунды — perf.</summary>
    private IEnumerable<string> Jars(Dictionary<string, double> cpu)
    {
        var jars = new Dictionary<string, Jar>(StringComparer.Ordinal);
        Jar Of(string source) => jars.TryGetValue(Name(source), out var jar) ? jar : jars[Name(source)] = new();
        static IEnumerable<string[]> Table(string file) => File.ReadLines(file).Skip(1).Select(l => l.Split('\t'));
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in Table(Path.Combine(folder, "classes.tsv")))
        {
            sources[row[1]] = row[0];
            var jar = Of(row[0]);
            jar.Methods += long.Parse(row[2], CultureInfo.InvariantCulture);
            jar.Bytes += long.Parse(row[3], CultureInfo.InvariantCulture);
            jar.RunMethods += long.Parse(row[4], CultureInfo.InvariantCulture);
            jar.RunBytes += long.Parse(row[5], CultureInfo.InvariantCulture);
        }
        double Seconds(string[] row) => long.Parse(row[5], CultureInfo.InvariantCulture) / 1e9;
        foreach (var row in Table(Path.Combine(folder, "samples.tsv")))
            if (row[0] == "I")
                Of(row[1]).Interpreted += Seconds(row);
            else if (row[0] == "C")
                Of(row[1]).Hot += Seconds(row);
        // Поток компилятора один: всё, что он потратил с прошлой строки CodeMap, ушло на этот метод.
        double last = 0, now = 0;
        foreach (var line in File.ReadLines(Path.Combine(folder, "code.log")))
            if (Tick.Match(line) is { Success: true } tick)
                now = double.Parse(tick.Groups["cpu"].Value, CultureInfo.InvariantCulture) / 1e9;
            else if (Compiled.Match(line) is { Success: true } method && now > last)
            {
                Of(sources.GetValueOrDefault(method.Groups["class"].Value, "unknown")).Jit += now - last;
                last = now;
            }
        // Отсчёты образа и perf меряют одно и то же, но образ не видит, что внутри: секунды берутся у perf.
        void Scale(string part, Func<Jar, double> get, Action<Jar, double> set)
        {
            var total = jars.Values.Sum(get);
            foreach (var jar in jars.Values.Where(_ => total > 0))
                set(jar, get(jar) / total * cpu.GetValueOrDefault(part));
        }
        Scale(Interpreted, j => j.Interpreted, (j, v) => j.Interpreted = v);
        Scale(Jit, j => j.Jit, (j, v) => j.Jit = v);
        Scale(Hot, j => j.Hot, (j, v) => j.Hot = v);
        return jars.OrderByDescending(j => j.Value.Interpreted + j.Value.Jit + j.Value.Hot).Select(j => string.Join('\t', "jar", j.Key, Text(j.Value.Interpreted + j.Value.Jit + j.Value.Hot), "",
            Text(j.Value.Interpreted), Text(j.Value.Jit), Text(j.Value.Hot), $"{j.Value.RunMethods}", Text(j.Value.RunBytes / 1e3), $"{j.Value.Methods}", Text(j.Value.Bytes / 1e3)));
    }

    /// <summary>Имя jar. Скрипты сборки лежат в папках без имени.</summary>
    private static string Name(string source) => source switch
    {
        "hidden" => "lambdas and other hidden classes",
        "generated" => "classes generated by Gradle",
        "unknown" or "" => "unknown",
        _ when source.EndsWith("/gradle-native", StringComparison.Ordinal) => "proxies and other classes the JDK writes",
        _ when source.EndsWith(".jar", StringComparison.Ordinal) => Path.GetFileName(source),
        _ => "build scripts",
    };
}
