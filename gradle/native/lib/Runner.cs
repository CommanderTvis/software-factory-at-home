// Запуск Gradle в замере: способы (сток, AOT-кэш, образ), параметры и одна строка таблицы на команду.
#:include Work.cs
#:include Trace.cs
#:include Speed.cs
#:include Box.cs

using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>Чем собирать: какой JDK и какие добавки к параметрам каждого процесса.</summary>
/// <param name="Cache">Нужны AOT-кэши: их пишет отдельный учебный прогон на том же проекте, лучший случай для кэша.</param>
/// <param name="Home">Другая установка Gradle вместо стоковой.</param>
internal sealed record Setup(string Name, string Jdk, string[] Extra, bool Cache = false, Func<string>? Home = null)
{
    public static readonly Setup[] All =
    [
        new("stock", "25", []),
        new("c1", "25", ["-XX:TieredStopAtLevel=1"]),
        new("aot25", "25", [], Cache: true),
        new("aot25-c1", "25", ["-XX:TieredStopAtLevel=1"], Cache: true),
        new("aot27", "27", [], Cache: true),
        new("image", "25", [], Home: () => Path.Combine(Pins.Work, "image", $"gradle-{Pins.GradleVersion}")),
    ];

    public string Gradle => Path.Combine((Home ?? (() => Pins.Gradle))(), "bin", Name == "image" ? "gradle-native" : "gradle");
}

internal sealed class Runner(Box box, Project project, Setup setup)
{
    public Setup Setup => setup;

    public static string UserHome => Path.Combine(Pins.Work, "home");

    private string Caches => Path.Combine(Pins.Work, "aot", $"{project.Name}-{setup.Name}");

    /// <summary>Домашняя папка Gradle: только закреплённые JDK, сам он ничего не скачивает.</summary>
    public static void PrepareHome(string home)
    {
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "gradle.properties"),
            $"org.gradle.java.installations.auto-download=false\norg.gradle.java.installations.auto-detect=false\norg.gradle.java.installations.paths={string.Join(',', new[] { "11", "17", "21", "25", "26", "27" }.Select(Pins.Jdk))}\n");
    }

    /// <summary>Параметры JVM демона из gradle.properties проекта, а без них — те, что Gradle берёт сам.</summary>
    private string DaemonArguments()
    {
        var file = Path.Combine(project.At(1), "gradle.properties");
        var own = File.Exists(file) ? File.ReadLines(file).FirstOrDefault(l => l.StartsWith("org.gradle.jvmargs=", StringComparison.Ordinal))?.Split('=', 2)[1] : null;
        return own ?? "-Xms256m -Xmx512m -XX:MaxMetaspaceSize=384m";
    }

    private string[] Additions(string process, bool training) =>
        !setup.Cache ? setup.Extra : [.. setup.Extra, $"-XX:{(training ? "AOTCacheOutput" : "AOTCache")}={Path.Combine(Caches, process)}.aot"];

    public Command Command(int worktree, string[] tasks, string[] flags, string? home = null, bool training = false, bool trace = true)
    {
        List<string> arguments = ["--offline", "--console=plain", "--no-scan", "--parallel", "--no-build-cache", "--configuration-cache"];
        if (project.Url is not null)
            arguments.AddRange(["-I", Host.At("kotlin/gradle/repositories.init.gradle"), "-I", Host.At("gradle/native/repositories.init.gradle")]);
        if (setup.Extra.Length > 0 || setup.Cache)
        {
            arguments.Add($"-Dorg.gradle.jvmargs={string.Join(' ', [DaemonArguments(), .. Additions("daemon", training)])}");
            arguments.Add($"-Pkotlin.daemon.jvmargs={string.Join(' ', ["-Xmx2g", "-XX:MaxMetaspaceSize=1g", .. Additions("kotlin", training)])}");
        }
        if (trace)
            arguments.Add($"-Dorg.gradle.internal.operations.trace={project.At(worktree)}.trace");
        List<(string, string)> environment = [("GRADLE_USER_HOME", home ?? UserHome), ("JAVA_HOME", Pins.Jdk(setup.Jdk))];
        // При обучении клиент каждой команды пишет кэш заново: остаётся последний, от настоящей сборки.
        if (Additions("client", training) is { Length: > 0 } client)
            environment.Add(("JAVA_OPTS", string.Join(' ', client)));
        return new(setup.Gradle, [.. arguments, .. flags, .. tasks], project.At(worktree), [.. environment]);
    }

    /// <summary>То же, что Download, но один раз на проект: дальше он собирается без сети.</summary>
    public static void Ready(Project project)
    {
        var ready = Path.Combine(Pins.Work, "projects", $"{project.Name}.ready");
        if (File.Exists(ready))
            return;
        Download(project);
        File.WriteAllText(ready, "");
    }

    /// <summary>Скачивает всё нужное и компилирует скрипты сборки в кэш домашней папки: дальше замер идёт без сети. Прокси этой машины Gradle берёт из окружения. Отчёты на gradle.com запрещены.</summary>
    public static void Download(Project project, params string[] tasks)
    {
        var arguments = new List<string> { "--console=plain", "--max-workers=2", "--no-daemon", "--no-scan", "--no-build-cache", "--no-configuration-cache" };
        if (project.Url is not null)
            arguments.AddRange(["-I", Host.At("kotlin/gradle/repositories.init.gradle"), "-I", Host.At("gradle/native/repositories.init.gradle")]);
        for (var attempt = 1; ; attempt++)
            try
            {
                Host.Run(Path.Combine(Pins.Gradle, "bin", "gradle"), [.. arguments, .. tasks.Length > 0 ? tasks : project.Tasks],
                    [("GRADLE_USER_HOME", UserHome), ("JAVA_HOME", Pins.Jdk("25"))], project.At(1));
                break;
            }
            catch (Refusal) when (attempt < 5)
            {
                // Maven Central отвечает 429 на частые запросы; скачанное остаётся, следующая попытка продолжает.
                Thread.Sleep(TimeSpan.FromSeconds(30));
            }
        project.Clean(1);
    }

    /// <summary>Команды одновременно, по одной на worktree, и строка таблицы.</summary>
    public Row Run(string name, int round, int[] worktrees, string[]? tasks = null, string[]? flags = null, string? home = null)
    {
        foreach (var worktree in worktrees)
            File.Delete($"{project.At(worktree)}.trace-log.txt");
        var speed = Speed.Wait();
        var before = Daemons();
        var commands = worktrees.Select(w => Command(w, tasks ?? project.Tasks, flags ?? [], home)).ToArray();
        var started = Now();
        // Процесс демона ищем, пока команда идёт: одноразовый демон к её концу уже вышел.
        double? daemon = null;
        var done = false;
        var watcher = new Thread(() =>
        {
            while (!Volatile.Read(ref done) && daemon is null)
            {
                foreach (var pid in Daemons().Except(before))
                    try
                    {
                        daemon = Trace.StartOf(pid);
                    }
                    catch (IOException)
                    {
                    }
                Thread.Sleep(20);
            }
        });
        watcher.Start();
        Outcome result;
        try
        {
            result = box.Run(commands);
        }
        finally
        {
            done = true;
            watcher.Join();
        }
        var ended = started + result.Seconds * 1000;
        for (var i = 0; i < worktrees.Length; i++)
            if (result.Codes[i] != 0)
                throw new Refusal($"{project.Name} {setup.Name} {name}: код {result.Codes[i]}\n{string.Join('\n', result.Outputs[i].Split('\n').Where(l => !l.StartsWith("w: ")).TakeLast(40))}");
        return new(project.Name, round, setup.Name, name, result.Seconds, result.Cpu, result.Pss, Trace.Read($"{project.At(worktrees[0])}.trace-log.txt", started, daemon, ended), speed);
    }

    private static double Now() => (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).TotalMilliseconds;

    private static int[] Daemons() => [.. Box.Pids().Where(pid =>
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/cmdline").Contains("GradleDaemon", StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    })];

    /// <summary>Учебный прогон для AOT-кэшей: те же команды, что в замере, затем обычный выход каждого процесса, при котором JVM пишет кэш.</summary>
    public void Train()
    {
        if (!setup.Cache || File.Exists(Path.Combine(Caches, "daemon.aot")))
            return;
        Host.Delete(Caches);
        Directory.CreateDirectory(Caches);
        Box.Kill();
        project.Clean(1);
        foreach (var (tasks, number) in new[] { (new[] { "help" }, 0), (project.Tasks, 0), (project.Tasks, 1), (project.Tasks, 2) })
        {
            if (number > 0 && project.File is not null)
                project.Edit(1, number);
            var result = box.Run(Command(1, tasks, [], training: true, trace: false));
            if (result.Codes[0] != 0)
                throw new Refusal($"{project.Name} {setup.Name}: учебный прогон, код {result.Codes[0]}\n{string.Join('\n', result.Outputs[0].Split('\n').TakeLast(40))}");
        }
        foreach (var pid in Box.Pids())
            Host.Run("kill", ["-TERM", $"{pid}"]);
        for (var i = 0; Box.Pids().Length > 0; i++)
        {
            if (i > 300)
                throw new Refusal("процессы не вышли за 5 минут после учебного прогона");
            Thread.Sleep(1000);
        }
        foreach (var file in new[] { "client", "daemon" })
            if (!File.Exists(Path.Combine(Caches, file + ".aot")))
                throw new Refusal($"{project.Name} {setup.Name}: JVM не записала кэш {file}");
        project.Clean(1);
    }

    /// <summary>Размер AOT-кэшей, МБ.</summary>
    public double CacheSize => setup.Cache ? Host.Files(Caches).Sum(f => new FileInfo(f).Length) / 1048576.0 : 0;
}

internal sealed record Row(string Project, int Round, string Setup, string Case, double Seconds, double Cpu, double Pss, Parts? Parts, double Speed = 1)
{
    public const string Header = "project\tround\tsetup\tcase\tseconds\tcpu_s\tpeak_pss_mb\tclient_s\tdaemon_s\tsettings_s\tconfiguration_s\tgraph_s\ttasks_s\tfinish_s\tslowdown";

    public override string ToString() => string.Join('\t', new object[] { Project, Round, Setup, Case, Seconds, Cpu, Pss }.Concat(Parts?.Cells ?? [0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0]).Append(Speed)
        .Select(c => c is double number ? number.ToString(Math.Abs(number) < 10 ? "0.000" : "0.0", CultureInfo.InvariantCulture) : $"{c}"));
}
