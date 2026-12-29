#!/usr/bin/env dotnet
// Сверка движка Gradle со стоком на открытых проектах Android (AGP).
// Сценарии для каждого проекта: первая сборка, без правок, правка метода, правка ресурса, новый worktree, новый worktree с правкой.
// Рядом со сверкой записываются время и пик памяти (PSS+SwapPss помеченных процессов и их потомков).
//
//   dotnet run --file gradle/engine/faults-android/verify-android.cs -- --subject appintro
//   dotnet run --file gradle/engine/faults-android/verify-android.cs -- --subject appintro --stock-only
#:include ../lib/Runner.cs
#:include ../../../scripts/lib/Options.cs

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var stockOnly = args.Contains("--stock-only");
    var noPassport = args.Contains("--no-passport");
    var options = new Options([.. args.Where(a => a is not ("--stock-only" or "--no-passport"))],
        "dotnet run --file gradle/engine/faults-android/verify-android.cs -- [--subject имя]... [--out папка] [--stock-only] [--no-passport]",
        ["--subject", "--out"]);
    var target = Directory.CreateDirectory(options["--out"] ?? Host.At("gradle/engine/faults-android")).FullName;
    string[] code = ["gradle/engine/verify-android.json", "gradle/engine/faults-android/verify-android.cs", "gradle/engine/lib", "gradle/engine/pins.json", "gradle/engine/patches", "gradle/engine/java",
        "gradle/engine/plugins", "gradle/engine/workers", "gradle/engine/compat", "gradle/engine/init", "gradle/engine/build.cs", "src", "gradle/engine/gradle"];
    code = [.. code.Where(p => File.Exists(Host.At(p)) || Directory.Exists(Host.At(p)))];
    Runner.PrepareHome();
    var subjects = AndroidSubject.All().Where(s => options.All("--subject") is not { Length: > 0 } names || names.Contains(s.Name)).ToArray();
    var wrong = 0;
    foreach (var subject in subjects)
    {
        Pins.Use(subject.Gradle);
        if (!stockOnly && !Directory.Exists(Pins.Engine))
            Host.Run("dotnet", ["run", "--file", Host.At("gradle/engine/build.cs"), "--", "--version", Pins.GradleVersion]);
        if (stockOnly)
        {
            using var probe = new AndroidSeries(subject, Pins.Engine);
            probe.ProbeStock();
            continue;
        }
        var file = Path.Combine(target, $"verify.{subject.Name}.tsv");
        using var series = new AndroidSeries(subject, Pins.Engine);
        List<AndroidStep> rows = [];
        File.WriteAllText(file, AndroidStep.Header + "\n");
        void Add(AndroidStep row)
        {
            rows.Add(row);
            File.AppendAllText(file, row + "\n");
            Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {row}");
        }
        foreach (var row in series.Scenario())
            Add(row);
        wrong += rows.Count(r => r.Difference != "");
        if (!noPassport && options["--out"] is null)
            Provenance.Write([file],
                $"dotnet run --file gradle/engine/faults-android/verify-android.cs -- --subject {subject.Name}",
                [(subject.Name, subject.Source)],
                [("gradle", Pins.GradleVersion), ("jdk", (string)Pins.All["jdks"]![subject.Jdk ?? Pins.DefaultJdk]!), ("tasks", string.Join(' ', subject.Tasks)), ("configuration_cache", subject.ConfigurationCache ? "true" : "false"), ("box", Box.Kind)],
                code);
    }
    if (wrong > 0)
        throw new Refusal($"расхождений: {wrong}");
    Console.WriteLine("расхождений нет");
});

internal sealed record AndroidEdit(string File, string Find, string Replace);

internal sealed class AndroidSubject
{
    public required string Name { get; init; }
    public required string Url { get; init; }
    public required string Commit { get; init; }
    public string? Subdir { get; init; }
    public required string[] Tasks { get; init; }
    public required AndroidEdit EditMethod { get; init; }
    public required AndroidEdit EditResource { get; init; }
    public string? Jdk { get; init; }
    public string? Gradle { get; init; }
    public bool ConfigurationCache { get; init; } = true;
    public string? Note { get; init; }

    public string JavaHome => Pins.Jdk(Jdk ?? Pins.DefaultJdk);
    public string Source => $"{Url}@{Commit}";

    public static AndroidSubject[] All(string file = "gradle/engine/verify-android.json")
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return [.. JsonNode.Parse(File.ReadAllText(Host.At(file)))!.AsObject().Select(p =>
        {
            var node = p.Value!.DeepClone().AsObject();
            node["name"] = p.Key;
            return node.Deserialize<AndroidSubject>(options)!;
        })];
    }
}

internal sealed record AndroidStep(
    string Subject, int Number, string Worktree, string Action, int Exit,
    int Executed, int Cached, int Current, string Configuration,
    int Files, int Unstable, int Lost, int Incremental,
    double EngineS, double EnginePeakMb, double EngineIdleMb, double SettleS,
    double StockS, double StockPeakMb, double StockIdleMb,
    string Difference)
{
    public const string Header =
        "subject\tstep\tworktree\taction\texit\texecuted\tfrom_cache\tup_to_date\tconfiguration\tfiles\tunstable\tlost_by_cache\tincremental\tengine_s\tengine_peak_pss_mb\tengine_idle_pss_mb\tsettle_s\tstock_s\tstock_peak_pss_mb\tstock_idle_pss_mb\tdifference";

    public override string ToString() => string.Join('\t', new object[] {
        Subject, Number, Worktree, Action, Exit, Executed, Cached, Current, Configuration,
        Files, Unstable, Lost, Incremental,
        EngineS, EnginePeakMb, EngineIdleMb, SettleS, StockS, StockPeakMb, StockIdleMb, Difference
    }.Select(c => c is double d ? d.ToString("0.00", CultureInfo.InvariantCulture) : $"{c}".Replace('\t', ' ').Replace('\n', ' ')));
}

internal sealed record RunResult(int Exit, double Seconds, double PeakPssMb, double IdlePssMb, Dictionary<string, string> Outcomes, Dictionary<string, string[]> Messages, string[] Failures, bool Reused, string Text);

internal sealed partial class AndroidSeries : IDisposable
{
    private readonly AndroidSubject subject;
    private readonly string engine;
    private readonly string folder;
    private readonly string copy;
    private readonly string home;
    private readonly string stockHome;
    private readonly string userHome;
    private readonly string androidSdk;
    private readonly string engineMark;
    private readonly string stockMark;
    private readonly Process space;
    private readonly HashSet<string> forgotten = [];
    private readonly Dictionary<string, string> accepted = [];
    private readonly PosixSignalRegistration[] signals;
    private int step;
    private string lastFailure = "";

    private static readonly string[] Places = ["main", "feature", "fix-2"];

    public AndroidSeries(AndroidSubject subject, string engine)
    {
        (this.subject, this.engine) = (subject, engine);
        androidSdk = Path.Combine(Pins.Work, "android-sdk");
        if (!Directory.Exists(androidSdk))
            throw new Refusal($"нет Android SDK в {androidSdk}");
        var all = Directory.CreateDirectory(Path.Combine(Pins.Work, "va")).FullName;
        folder = Path.Combine(all, subject.Name);
        copy = Path.Combine(all, subject.Name + ".s");
        home = Path.Combine(all, subject.Name + ".e");
        stockHome = Path.Combine(all, subject.Name + ".sh");
        userHome = Path.Combine(all, subject.Name + ".uh");
        engineMark = $"sfah-and-eng-{subject.Name}";
        stockMark = $"sfah-and-stk-{subject.Name}";
        EndAll();
        Host.Delete(folder);
        Host.Delete(copy);
        Host.Delete(home);
        Directory.CreateDirectory(folder);
        Clone();
        foreach (var place in Places)
            Directory.CreateDirectory(Path.Combine(copy, place));
        foreach (var user in new[] { userHome, stockHome })
        {
            Host.Delete(Path.Combine(user, "caches", "build-cache-1"));
            Directory.CreateDirectory(user);
            File.Delete(Path.Combine(user, "sfah-checks.txt"));
            File.Copy(Path.Combine(Runner.UserHome, "gradle.properties"), Path.Combine(user, "gradle.properties"), true);
        }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] hidden = [.. new[] { "/tmp", Path.Combine(profile, ".kotlin"), Path.Combine(profile, ".local", "share", "kotlin") }.Select(d => Directory.CreateDirectory(d).FullName)];
        var mounts = string.Join(" && ", [.. Places.Select(p => $"mount --bind '{Path.Combine(copy, p)}' '{Path.Combine(folder, p)}'"), .. hidden.Select(d => $"mount -t tmpfs none '{d}'")]);
        var start = new ProcessStartInfo("unshare", ["--map-root-user", "-m", "--propagation", "private", "sh", "-c", mounts + " && echo ready && exec cat"]) { RedirectStandardOutput = true, RedirectStandardInput = true };
        space = Process.Start(start)!;
        if (space.StandardOutput.ReadLine() != "ready")
            throw new Refusal("нет своего пространства имён для копии стока");
        signals = [.. new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP }.Select(signal => PosixSignalRegistration.Create(signal, _ =>
        {
            for (var i = 0; i < 3; i++, Thread.Sleep(300))
                EndAll();
            space.Kill();
            Environment.Exit(130);
        }))];
    }

    private string RootOf(string place) => Path.Combine(folder, place);
    private string At(string place) => subject.Subdir is { Length: > 0 } sub ? Path.Combine(folder, place, sub) : Path.Combine(folder, place);
    private string CopyAt(string place) => subject.Subdir is { Length: > 0 } sub ? Path.Combine(copy, place, sub) : Path.Combine(copy, place);
    private static string Uid => Host.Output("id", "-u").Trim();
    private static string Gid => Host.Output("id", "-g").Trim();

    private void Clone()
    {
        var main = RootOf("main");
        var clone = Path.Combine(Pins.Work, "clones", subject.Name);
        if (!Directory.Exists(clone))
        {
            Host.Delete(clone + ".new");
            Host.Run("git", ["init", "-q", clone + ".new"]);
            Host.Run("git", ["-C", clone + ".new", "remote", "add", "origin", subject.Url]);
            Host.Run("git", ["-C", clone + ".new", "fetch", "-q", "--depth", "1", "origin", subject.Commit]);
            Host.Run("git", ["-C", clone + ".new", "-c", "advice.detachedHead=false", "checkout", "-q", subject.Commit]);
            Directory.Move(clone + ".new", clone);
        }
        Download(clone);
        Host.Run("cp", ["-a", clone, main]);
        foreach (var place in Places.Skip(1))
            Host.Run("git", ["-C", main, "worktree", "add", "-q", "--detach", RootOf(place), "HEAD"]);
    }

    private void Download(string clone)
    {
        var ready = Path.Combine(Pins.Work, "clones", $"{subject.Name}.{subject.Commit[..8]}.android-ready");
        if (File.Exists(ready))
            return;
        var once = clone + ".once";
        Host.Delete(once);
        Host.Run("cp", ["-a", clone, once]);
        var dir = subject.Subdir is { Length: > 0 } sub ? Path.Combine(once, sub) : once;
        var dlMark = $"sfah-and-dl-{subject.Name}";
        Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} [{subject.Name}] downloading dependencies via stock Gradle {Pins.GradleVersion}...");
        var res = Build(Path.Combine(Pins.Gradle, "bin", "gradle"), ["--no-daemon", .. Arguments(subject.Tasks, true)], dir,
            [("GRADLE_USER_HOME", Runner.UserHome), ("JAVA_HOME", subject.JavaHome), ("ANDROID_HOME", androidSdk), ("ANDROID_SDK_ROOT", androidSdk)],
            dlMark);
        EndMark(dlMark);
        Host.Delete(once);
        if (res.Exit != 0)
        {
            var log = Directory.CreateDirectory(Path.Combine(Pins.Work, "verify-android", "stock-fail")).FullName;
            File.WriteAllText(Path.Combine(log, $"{subject.Name}.txt"), res.Text);
            throw new Refusal($"{subject.Name}: стоковая загрузка/сборка завершилась с кодом {res.Exit} (журнал: {log}/{subject.Name}.txt)\n{string.Join('\n', res.Text.Split('\n').TakeLast(40))}");
        }
        Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} [{subject.Name}] download OK in {res.Seconds:0.0}s peak={res.PeakPssMb:0.0}MB");
        File.WriteAllText(ready, $"{res.Seconds:0.00}s peak={res.PeakPssMb:0.0}MB\n");
    }

    public void ProbeStock()
    {
        Console.WriteLine($"{subject.Name}: stock download/build OK");
    }

    private string[] Arguments(string[] tasks, bool stock) =>
        ["--console=plain", "--parallel", "--no-scan", .. stock ? ["--no-build-cache", "-Dorg.gradle.vfs.watch=false"] : (string[])["--build-cache"],
            .. subject.ConfigurationCache ? ["--configuration-cache"] : (string[])[],
            "-I", Host.At("gradle/engine/gradle/repositories.init.gradle"), "-I", Host.At("gradle/engine/faults-android/checks-ip.init.gradle"), .. tasks];

    private RunResult Engine(string place, string[] tasks) =>
        Build(Runner.Sfah, ["gradle", .. Arguments(tasks, false)], At(place),
            [("GRADLE_USER_HOME", userHome), ("GRADLE_RO_DEP_CACHE", Path.Combine(Runner.UserHome, "caches")), ("JAVA_HOME", subject.JavaHome),
             ("ANDROID_HOME", androidSdk), ("ANDROID_SDK_ROOT", androidSdk), ("SFAH_HOME", home), ("SFAH_GRADLE_DIST", engine)],
            engineMark);

    private RunResult Stock(string place, string[] tasks, bool cache = false, Action? prepare = null, bool fresh = true)
    {
        if (fresh)
        {
            Fresh(place);
            if (place != "main")
                Fresh("main", onlyGit: true);
        }
        prepare?.Invoke();
        return Build("nsenter", ["-t", $"{space.Id}", "-U", "-m", "--preserve-credentials", "--", "unshare", $"--map-user={Uid}", $"--map-group={Gid}", "sh", "-c", "cd \"$0\" && exec \"$@\"", At(place), Path.Combine(Pins.Gradle, "bin", "gradle"), .. Arguments(tasks, true).Select(a => cache && a == "--no-build-cache" ? "--build-cache" : a)],
            folder,
            [("GRADLE_USER_HOME", stockHome), ("GRADLE_RO_DEP_CACHE", Path.Combine(Runner.UserHome, "caches")), ("JAVA_HOME", subject.JavaHome),
             ("ANDROID_HOME", androidSdk), ("ANDROID_SDK_ROOT", androidSdk)],
            stockMark);
    }

    private void Fresh(string place, bool onlyGit = false)
    {
        var target = Path.Combine(copy, place);
        foreach (var entry in new DirectoryInfo(target).GetFileSystemInfos())
            if (!onlyGit || entry.Name == ".git")
                Host.Run("rm", ["-rf", entry.FullName]);
        Host.Run("cp", ["-a", Path.Combine(RootOf(place), ".git"), target]);
        if (onlyGit)
            return;
        foreach (var name in Host.Output("git", "-C", RootOf(place), "ls-files", "-z", "-co", "--exclude-standard", "--deduplicate").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var (from, into) = (new FileInfo(Path.Combine(RootOf(place), name)), Path.Combine(target, name));
            if (from.LinkTarget is { } link)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(into)!);
                File.CreateSymbolicLink(into, link);
            }
            else if (from.Exists)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(into)!);
                from.CopyTo(into);
            }
        }
    }

    private RunResult Edited(string place, string[] tasks)
    {
        string[] Names(params string[] arguments) => Host.Output("git", ["-C", RootOf(place), .. arguments]).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var target = Path.Combine(copy, place);
        var (changed, added) = (Names("diff", "--name-only", "-z", "HEAD"), Names("ls-files", "-z", "-o", "--exclude-standard"));
        Stock(place, tasks, prepare: () =>
        {
            foreach (var name in added)
                File.Delete(Path.Combine(target, name));
            foreach (var name in changed)
                Host.Run("sh", ["-c", "mkdir -p \"$(dirname \"$2\")\" && git -C \"$0\" show \"HEAD:$1\" > \"$2\"", RootOf(place), name, Path.Combine(target, name)]);
        });
        foreach (var name in changed.Concat(added))
        {
            var (from, into) = (Path.Combine(RootOf(place), name), Path.Combine(target, name));
            if (File.Exists(from))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(into)!);
                File.Copy(from, into, true);
            }
            else
                File.Delete(into);
        }
        return Stock(place, tasks, prepare: null, fresh: false);
    }

    private static string TokenOf(string mark) => $"SFAH_MEASURE_BOX={mark}";

    private static int[] MarkedPids(string mark)
    {
        var token = TokenOf(mark);
        var parents = new Dictionary<int, int>();
        var marked = new HashSet<int>();
        var self = Environment.ProcessId;
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid) || pid == self)
                continue;
            try
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                parents[pid] = int.Parse(fields[1], CultureInfo.InvariantCulture);
                if (File.ReadAllText($"/proc/{pid}/environ").Split('\0').Contains(token))
                    marked.Add(pid);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException)
            {
            }
        }
        for (var grown = true; grown;)
        {
            grown = false;
            foreach (var (pid, parent) in parents)
                if (!marked.Contains(pid) && marked.Contains(parent))
                    grown = marked.Add(pid);
        }
        return [.. marked];
    }

    private static double PssMb(string mark) => MarkedPids(mark).Sum(pid =>
    {
        try
        {
            var total = 0.0;
            foreach (var line in File.ReadLines($"/proc/{pid}/smaps_rollup"))
                if (line.StartsWith("Pss:", StringComparison.Ordinal) || line.StartsWith("SwapPss:", StringComparison.Ordinal))
                    total += double.Parse(line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024.0;
            return total;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0.0;
        }
    });

    private static RunResult Build(string program, string[] arguments, string directory, (string Name, string Value)[] environment, string mark)
    {
        var start = new ProcessStartInfo("sh", ["-c", "exec \"$0\" \"$@\" 2>&1", program, .. arguments])
        {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardInput = true,
        };
        start.Environment.Clear();
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var (name, value) in new[] { ("PATH", "/usr/bin:/bin"), ("HOME", userProfile), ("LANG", "C.UTF-8"), ("SFAH_MEASURE_BOX", mark) }.Concat(environment))
            start.Environment[name] = value;

        var done = false;
        var peak = 0.0;
        var sampler = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                var started = Stopwatch.GetTimestamp();
                peak = Math.Max(peak, PssMb(mark));
                Thread.Sleep(Stopwatch.GetElapsedTime(started) * 19 + TimeSpan.FromMilliseconds(30));
            }
        });
        var clock = Stopwatch.StartNew();
        sampler.Start();
        try
        {
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var text = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromMinutes(25)))
            {
                process.Kill(true);
                throw new Refusal($"{directory}: сборка не кончилась за 25 минут");
            }
            var seconds = clock.Elapsed.TotalSeconds;
            var idle = PssMb(mark);
            peak = Math.Max(peak, idle);
            return Parse(process.ExitCode, seconds, peak, idle, text.Result);
        }
        finally
        {
            done = true;
            sampler.Join();
        }
    }

    [GeneratedRegex(@"\n\s*(\d+|only.*) warnings?(?=\n|$)")]
    private static partial Regex WarningCount { get; }

    [GeneratedRegex(@"^> Task (:\S+)(?: (UP-TO-DATE|FROM-CACHE|NO-SOURCE|SKIPPED|FAILED))?$")]
    private static partial Regex TaskLine { get; }

    [GeneratedRegex(@"(?<=\.)((user|stock)-home|uh|sh)\b|\d{4}-\d\d-\d\dT\d\d-\d\d-\d\d|\bbnd\d+\.bnd|\b\d+(\.\d+)?( ?ms| ?s| secs?| seconds?| mins?)\b|Gradle Test Executor \d+|@[0-9a-f]{5,8}\b|\b[0-9a-f]{8}-[0-9a-f-]{27}\b|(?<=\bat (worker\.)?org\.gradle\.[^(\n]*\(\w+\.java:)\d+")]
    private static partial Regex Noise { get; }

    private static RunResult Parse(int exit, double seconds, double peak, double idle, string text)
    {
        var (outcomes, messages, failures) = (new Dictionary<string, string>(), new Dictionary<string, List<string>>(), new List<string>());
        string? task = null;
        StringBuilder? failure = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("Picked up ", StringComparison.Ordinal))
                continue;
            if (TaskLine.Match(line) is { Success: true } match)
            {
                task = match.Groups[1].Value;
                if (match.Groups[2].Success || !outcomes.ContainsKey(task))
                    outcomes[task] = match.Groups[2].Value;
            }
            else if (line.StartsWith("> ", StringComparison.Ordinal) && failure is null || line.StartsWith("FAILURE: ", StringComparison.Ordinal) || line.StartsWith("BUILD ", StringComparison.Ordinal)
                || line.StartsWith("Configuration cache ", StringComparison.Ordinal) || line.StartsWith("[Incubating]", StringComparison.Ordinal) || line.Contains(" actionable task", StringComparison.Ordinal) || line.Contains("the configuration cache.", StringComparison.Ordinal))
                task = null;
            else if (line == "* What went wrong:")
                (task, failure) = (null, new StringBuilder());
            else if (line == "* Try:")
            {
                if (failure is not null)
                    failures.Add(Noise.Replace(WarningCount.Replace(failure.ToString(), "").Trim(), "#"));
                failure = null;
            }
            else if (failure is not null)
                failure.Append(line).Append('\n');
            else if (task is not null && line != "")
                (messages.TryGetValue(task, out var list) ? list : messages[task] = []).Add(Noise.Replace(line, "#"));
        }
        return new(exit, seconds, peak, idle, outcomes, messages.ToDictionary(m => m.Key, m => m.Value.ToArray()), [.. failures.Order(StringComparer.Ordinal)],
            text.Contains("\nReusing configuration cache.", StringComparison.Ordinal) || text.StartsWith("Reusing", StringComparison.Ordinal), text);
    }

    private IEnumerable<string> SharedChecks()
    {
        var list = Path.Combine(userHome, "sfah-checks.txt");
        if (!Directory.Exists(home) || !File.Exists(list))
            yield break;
        var checks = File.ReadLines(list).ToHashSet();
        foreach (var index in Directory.EnumerateFiles(home, "index", SearchOption.AllDirectories).Where(f => f.Contains("/outputs/", StringComparison.Ordinal)))
        {
            string task;
            try
            {
                using var reader = new BinaryReader(File.OpenRead(index));
                string Text() => Encoding.UTF8.GetString(reader.ReadBytes(BinaryPrimitives.ReverseEndianness(reader.ReadUInt16())));
                reader.ReadInt32();
                (_, _) = (Text(), Text());
                task = Text();
            }
            catch (IOException)
            {
                continue;
            }
            if (checks.Contains(task))
                yield return $"{task} is a check, and its result is shared between worktrees";
        }
    }

    [GeneratedRegex(@"/classes/[^/]+/[^/]+/([^$]+?)(\$.*)?\.class$")]
    private static partial Regex ClassName { get; }

    private static string Sum(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private string? Origin(string place, string name)
    {
        if (ClassName.Match(name) is not { Success: true } match)
            return null;
        var found = Host.Output("git", "-C", At(place), "ls-files", "-z", "-co", "--exclude-standard", "--deduplicate", "--", $"*/{match.Groups[1].Value}.java").Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return found.Length == 1 && File.Exists(Path.Combine(At(place), found[0])) ? Sum(File.ReadAllBytes(Path.Combine(At(place), found[0]))) : null;
    }

    private void Remember(string place, IEnumerable<string> names)
    {
        foreach (var name in names)
            if (Origin(place, name) is { } origin)
                accepted[Sum(File.ReadAllBytes(Path.Combine(At(place), name)))] = origin;
    }

    private Dictionary<string, string> Known(string place, Dictionary<string, string> other)
    {
        HashSet<string> good = [];
        Dictionary<string, string> left = [];
        foreach (var (name, what) in other.Where(d => !d.Key.EndsWith(".jar", StringComparison.Ordinal)))
            if (what == "different" && name.EndsWith(".class", StringComparison.Ordinal) && Sum(File.ReadAllBytes(Path.Combine(At(place), name))) is var sum && accepted.TryGetValue(sum, out var origin) && Origin(place, name) == origin)
                good.Add(sum);
            else
                left[name] = what;
        foreach (var (name, what) in other.Where(d => d.Key.EndsWith(".jar", StringComparison.Ordinal)))
            if (what != "different" || good.Count == 0 || !IsSameBut(Path.Combine(At(place), name), Path.Combine(CopyAt(place), name), good))
                left[name] = what;
        return left;
    }

    private static bool IsSameBut(string ours, string stock, HashSet<string> good)
    {
        using var one = System.IO.Compression.ZipFile.OpenRead(ours);
        using var two = System.IO.Compression.ZipFile.OpenRead(stock);
        static byte[] Read(System.IO.Compression.ZipArchiveEntry entry)
        {
            using var stream = entry.Open();
            using var into = new MemoryStream();
            stream.CopyTo(into);
            return into.ToArray();
        }
        return one.Entries.Count == two.Entries.Count && one.Entries.Zip(two.Entries).All(p => p.First.FullName == p.Second.FullName && p.First.LastWriteTime == p.Second.LastWriteTime
            && p.First.ExternalAttributes == p.Second.ExternalAttributes && (Sum(Read(p.First)) is var sum && sum == Sum(Read(p.Second)) || good.Contains(sum)));
    }

    private double Settle(int seconds)
    {
        var clock = Stopwatch.StartNew();
        Thread.Sleep(1500);
        for (var i = 0; i < seconds * 2 && !Runner.IsSettled(home); i++)
            Thread.Sleep(500);
        return clock.Elapsed.TotalSeconds;
    }

    private void Apply(string place, AndroidEdit edit, int number)
    {
        var path = Path.Combine(At(place), edit.File);
        var old = File.ReadAllText(path);
        var parts = old.Split(edit.Find);
        if (parts.Length != 2)
            throw new Refusal($"{subject.Name}: в {edit.File} должно быть ровно одно вхождение «{edit.Find}», найдено {parts.Length - 1}");
        File.WriteAllText(path, old.Replace(edit.Find, edit.Replace.Replace("{n}", $"{number}")));
    }

    private void Reset(string place)
    {
        Host.Run("git", ["-C", RootOf(place), "checkout", "-q", "--", "."]);
        Host.Run("git", ["-C", RootOf(place), "clean", "-xffdq"]);
    }

    public IEnumerable<AndroidStep> Scenario()
    {
        foreach (var place in Places)
            Reset(place);

        // 1. Первая сборка
        var first = Check("feature", "first", settle: true);
        yield return first;
        if (first.Exit != 0)
            throw new Refusal($"{subject.Name}: первая сборка не удалась\n{lastFailure}");

        // 2. Ничего не менялось
        yield return Check("feature", "nothing-changed");

        // 3. Правка метода
        Apply("feature", subject.EditMethod, 101);
        yield return Check("feature", "edit-method");

        // 4. Правка ресурса (поверх правки метода меняется только XML-ресурс)
        Apply("feature", subject.EditResource, 102);
        yield return Check("feature", "edit-resource");

        // 5. Новый worktree (чистый HEAD, тот же что был в шаге 1 и уложился на полку)
        yield return Check("fix-2", "new-worktree");

        // 6. Новый worktree с новой правкой метода
        Apply("main", subject.EditMethod, 202);
        yield return Check("main", "new-worktree-edit");
    }

    private AndroidStep Check(string place, string action, bool settle = false)
    {
        var tasks = subject.Tasks;
        step++;
        Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} [{subject.Name}] step {step} ({action} in {place}): running engine...");
        var ours = Engine(place, tasks);
        var settleS = settle && ours.Exit == 0 ? Settle(120) : 0.0;
        Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} [{subject.Name}] step {step} ({action}): engine exit={ours.Exit} in {ours.Seconds:0.0}s peak={ours.PeakPssMb:0.0}MB settle={settleS:0.0}s; running stock...");
        var stock = Stock(place, tasks);
        Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} [{subject.Name}] step {step} ({action}): stock exit={stock.Exit} in {stock.Seconds:0.0}s peak={stock.PeakPssMb:0.0}MB");
        lastFailure = string.Join('\n', ours.Failures);
        List<string> differences = [];
        List<string> unstableList = [];
        var (files, unstable, lost, incremental) = (0, 0, 0, 0);
        RunResult? second = null;
        Dictionary<string, string> other = [];
        if (ours.Exit != stock.Exit)
            differences.Add($"exit code {ours.Exit}, stock {stock.Exit}");
        if (string.Join('|', ours.Failures) is var failures && failures != string.Join('|', stock.Failures))
            differences.Add($"failure [{failures}], stock [{string.Join('|', stock.Failures)}]");
        differences.AddRange(Tasks(ours, stock));
        differences.AddRange(SharedChecks().Distinct());
        if (stock.Exit == 0 && ours.Exit == 0)
        {
            var (one, two) = (Files(At(place)), Files(CopyAt(place)));
            files = two.Count;
            other = Compare(one, two);
            if (other.Any(d => d.Value == "missing" && !forgotten.Contains(d.Key)))
            {
                Stock(place, tasks, cache: true);
                Stock(place, tasks, cache: true);
                forgotten.UnionWith(two.Keys.Except(Files(CopyAt(place)).Keys));
            }
            lost = other.Count(d => d.Value == "missing" && forgotten.Contains(d.Key));
            other = other.Where(d => d.Value != "missing" || !forgotten.Contains(d.Key)).ToDictionary();
            // Сверяет две независимые чистые стоковые сборки друг с другом (со свежим демоном), прежде чем назвать файл расхождением.
            for (var again = 0; other.Count > 0 && again < 1; again++)
            {
                EndMark(stockMark);
                EndFolder(stockHome);
                Stock(place, tasks);
                var third = Files(CopyAt(place));
                var loose = Compare(third, two).Keys.ToHashSet();
                foreach (var k in other.Keys.Where(loose.Contains))
                    unstableList.Add(k);
                unstable += other.Keys.Count(loose.Contains);
                other = other.Where(d => !loose.Contains(d.Key)).ToDictionary();
            }
            var before = other.Count;
            other = Known(place, other);
            if (other.Any(d => d.Value == "different" && (Origin(place, d.Key) is not null || d.Key.EndsWith(".jar", StringComparison.Ordinal))) || Messages(ours, stock).Any())
            {
                second = Edited(place, tasks);
                var third = Files(CopyAt(place));
                Remember(place, other.Keys.Where(n => third.TryGetValue(n, out var hash) && one.TryGetValue(n, out var mine) && hash == mine));
                other = Known(place, other);
            }
            incremental = before - other.Count;
            differences.AddRange(other.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => $"{d.Key}: {d.Value}"));
        }
        differences.AddRange(Messages(ours, stock, second));
        if (differences.Count > 0 || unstableList.Count > 0)
        {
            var log = Directory.CreateDirectory(Path.Combine(Pins.Work, "verify-android", "differences", $"{subject.Name}-{step}-{action}")).FullName;
            File.WriteAllText(Path.Combine(log, "engine.txt"), ours.Text);
            File.WriteAllText(Path.Combine(log, "stock.txt"), stock.Text);
            File.WriteAllLines(Path.Combine(log, "differences.txt"), differences);
            if (unstableList.Count > 0)
                File.WriteAllLines(Path.Combine(log, "stock-unstable.txt"), unstableList.Distinct().Order(StringComparer.Ordinal));
            foreach (var name in other.Keys.Take(10))
                foreach (var (from, side) in new[] { (At(place), "engine"), (CopyAt(place), "stock") })
                    if (File.Exists(Path.Combine(from, name)))
                        File.Copy(Path.Combine(from, name), Path.Combine(log, $"{side}.{Path.GetFileName(name)}"), true);
        }
        // Держим стоковый демон между шагами, если память укладывается в бюджет машины (16 ГБ RAM), иначе гасим.
        if (stock.IdlePssMb > 6500 || ours.IdlePssMb + stock.IdlePssMb > 11500)
        {
            EndMark(stockMark);
            EndFolder(stockHome);
        }
        int Count(params string[] outcomes) => ours.Outcomes.Values.Count(outcomes.Contains);
        return new(subject.Name, step, place, action, ours.Exit, Count("", "FAILED"), Count("FROM-CACHE"), Count("UP-TO-DATE"),
            ours.Reused ? "reused" : "calculated", files, unstable, lost, incremental,
            ours.Seconds, ours.PeakPssMb, ours.IdlePssMb, settleS,
            stock.Seconds, stock.PeakPssMb, stock.IdlePssMb,
            string.Join("; ", differences.Take(3).Select(d => d.Length > 300 ? d[..300] : d)) + (differences.Count > 3 ? $"; {differences.Count - 3} more" : ""));
    }

    private static IEnumerable<string> Tasks(RunResult ours, RunResult stock)
    {
        static string Kind(string outcome) => outcome is "NO-SOURCE" or "SKIPPED" or "FAILED" ? outcome : "done";
        static string First(string task) => task.Split(':')[1];
        foreach (var (task, outcome) in ours.Outcomes)
            if (!stock.Outcomes.TryGetValue(task, out var other))
            {
                if (stock.Exit == 0)
                    yield return $"{task} is not in stock";
            }
            else if (Kind(other) != Kind(outcome) && (stock.Exit == 0 || Kind(other) == "FAILED" || Kind(outcome) == "FAILED"))
                yield return $"{task} {outcome}, stock {other}";
        if (stock.Exit != 0)
        {
            foreach (var (task, _) in stock.Outcomes.Where(o => o.Value == "FAILED" && !ours.Outcomes.ContainsKey(o.Key)))
                yield return $"{task} did not fail";
            yield break;
        }
        var present = ours.Outcomes.Keys.Select(First).ToHashSet();
        foreach (var task in stock.Outcomes.Keys.Where(t => !ours.Outcomes.ContainsKey(t)))
            if (!ours.Reused || present.Contains(First(task)))
                yield return $"{task} is missing";
    }

    private static IEnumerable<string> Messages(RunResult ours, RunResult stock, RunResult? second = null)
    {
        foreach (var (task, lines) in ours.Messages)
        {
            if (stock.Exit != 0 && !stock.Outcomes.ContainsKey(task))
                continue;
            var known = stock.Messages.GetValueOrDefault(task, []).Concat(second?.Messages.GetValueOrDefault(task, []) ?? []).ToHashSet();
            if (lines.FirstOrDefault(l => !known.Contains(l) && !(stock.Exit != 0 && l.StartsWith("w: ", StringComparison.Ordinal)) && !Regex.IsMatch(l, @"^(\d+|#) (warnings?|errors?)$")) is { } extra)
                yield return $"{task} says [{extra}]";
        }
        foreach (var (task, lines) in stock.Messages)
            if (ours.Outcomes.GetValueOrDefault(task) == "" && Regex.IsMatch(task, "[tT]est$") && !task.Contains(":compile", StringComparison.Ordinal))
            {
                var known = ours.Messages.GetValueOrDefault(task, []).ToHashSet();
                if (lines.FirstOrDefault(l => !known.Contains(l)) is { } lost)
                    yield return $"{task} does not say [{lost}]";
            }
    }

    private static Dictionary<string, string> Compare(Dictionary<string, string> one, Dictionary<string, string> two)
    {
        Dictionary<string, string> other = [];
        foreach (var (name, hash) in one)
            if (!two.TryGetValue(name, out var known))
                other[name] = "not in stock";
            else if (known != hash)
                other[name] = "different";
        foreach (var name in two.Keys.Where(n => !one.ContainsKey(n)))
            other[name] = "missing";
        return other;
    }

    private Dictionary<string, string> Files(string root)
    {
        Dictionary<string, string> files = [];
        Dictionary<string, DateTime> times = [];
        void Walk(DirectoryInfo dir)
        {
            foreach (var entry in dir.GetFileSystemInfos())
            {
                var name = Path.GetRelativePath(root, entry.FullName);
                if (entry is DirectoryInfo { LinkTarget: null } inner)
                {
                    if (inner.Name is ".git" or ".gradle" or ".kotlin" || name.EndsWith("build/tmp", StringComparison.Ordinal) || name.EndsWith("build/kotlin", StringComparison.Ordinal) || name.EndsWith("build/kotlin-build", StringComparison.Ordinal) || name.EndsWith("build/kspCaches", StringComparison.Ordinal) || name.EndsWith("build/intermediates/incremental", StringComparison.Ordinal) || name.EndsWith("build/reports/configuration-cache", StringComparison.Ordinal) || name.EndsWith("build/reports/problems", StringComparison.Ordinal))
                        continue;
                    Walk(inner);
                }
                else if (Noise.Replace(name, "#") is var plain && (!files.ContainsKey(plain) || times[plain] < entry.LastWriteTimeUtc))
                {
                    times[plain] = entry.LastWriteTimeUtc;
                    files[plain] = entry.LinkTarget is { } link ? "link " + link : Hash(name, (FileInfo)entry);
                }
            }
        }
        Walk(new DirectoryInfo(root));
        return files;
    }

    [GeneratedRegex(@"(time|timestamp|hostname|duration|started|finished|id)=""[^""]*""|\d+(\.\d+)?s\b|\d{4}-\d\d-\d\dT[\d:.+Z-]+|\b\d{1,2} \w{3} \d{4}.*|Gradle Test Executor \d+")]
    private static partial Regex Clock { get; }

    [GeneratedRegex(@"[\w-]+\.(?:(?:(?:user|stock)-home|uh|sh)\b(?:/caches/[^/]+/transforms/[0-9a-f]{32})?|(?:engine-home|e)/gradle/[0-9a-f]+)")]
    private static partial Regex Home { get; }

    [GeneratedRegex(@"[^""\s]*home/daemon/[^/]+/")]
    private static partial Regex BlameDaemon { get; }

    private string Hash(string name, FileInfo file)
    {
        var mode = OperatingSystem.IsWindows() ? "" : $"{(file.UnixFileMode & UnixFileMode.UserExecute) != 0} ";
        if (name.Contains("/test-results/", StringComparison.Ordinal) && name.Contains("/binary/", StringComparison.Ordinal) || name.EndsWith(".exec", StringComparison.Ordinal))
            return "present";
        if (name.Contains("/test-results/", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal))
            return mode + string.Join('\n', Clock.Replace(File.ReadAllText(file.FullName), "#").Replace("<![CDATA[", "<![CDATA[\n").Replace("]]>", "\n]]>").Split('\n').Where(l => !l.StartsWith("Picked up ", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        if (name.Contains("build/reports/", StringComparison.Ordinal))
            return "present";
        if (name.Contains("/intermediates/", StringComparison.Ordinal) && Path.GetExtension(name) is ".txt" or ".json" or ".xml")
        {
            var text = Home.Replace(File.ReadAllText(file.FullName), "home");
            if (name.Contains("/merged_res_blame_folder/", StringComparison.Ordinal))
            {
                text = BlameDaemon.Replace(text, "");
                foreach (var place in Places)
                    text = text.Replace(At(place) + "/", "worktree/", StringComparison.Ordinal);
            }
            return mode + (name.EndsWith("/merger.xml", StringComparison.Ordinal) || name.Contains("/merged_res_blame_folder/", StringComparison.Ordinal)
                ? string.Join('\n', text.Replace("<", "\n<", StringComparison.Ordinal).Split('\n').Order(StringComparer.Ordinal)) : text);
        }
        using var stream = file.OpenRead();
        return mode + Convert.ToHexString(SHA256.HashData(stream));
    }

    public void Dispose()
    {
        foreach (var signal in signals)
            signal.Dispose();
        EndAll();
        space.Kill();
        space.WaitForExit();
        space.Dispose();
        foreach (var name in new[] { copy, home, stockHome, userHome })
            Host.Delete(name);
    }

    private void EndAll()
    {
        EndMark(engineMark);
        EndMark(stockMark);
        foreach (var name in new[] { folder, home, stockHome, userHome })
            EndFolder(name);
    }

    private static void EndMark(string mark)
    {
        for (var i = 0; MarkedPids(mark) is { Length: > 0 } pids && i < 60; i++)
        {
            foreach (var pid in pids)
                try { Process.GetProcessById(pid).Kill(); } catch { }
            Thread.Sleep(50);
        }
    }

    private static void EndFolder(string folder)
    {
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
            if (int.TryParse(Path.GetFileName(dir), out var pid) && pid != Environment.ProcessId)
            {
                var found = false;
                try
                {
                    var command = File.ReadAllText($"{dir}/cmdline");
                    found = Path.GetFileName(command.Split('\0')[0]) is "java" or "gradle-native" && (command.Contains(folder + "/", StringComparison.Ordinal) || File.ReadAllText($"{dir}/environ").Contains(folder + "\0", StringComparison.Ordinal));
                }
                catch (IOException) { }
                if (found)
                    try
                    {
                        using var process = Process.GetProcessById(pid);
                        process.Kill();
                        process.WaitForExit(2000);
                    }
                    catch { }
            }
    }
}
