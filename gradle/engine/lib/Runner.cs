// Запуск сборок в замере: сток с лучшими настройками или движок, одна строка таблицы на команду или группу команд.
#:include Work.cs
#:include Trace.cs
#:include Box.cs

using System.Globalization;

/// <summary>Чем собирать. Сток идёт с общим кэшем сборки, configuration cache, параллельно и с тёплым демоном.</summary>
internal enum Setup { Stock, Engine }

internal sealed class Runner(Box box, Project project, Setup setup)
{
    public static string UserHome => Path.Combine(Pins.Work, "home");

    /// <summary>Домашняя папка движка: его демоны, записи configuration cache и результаты соседей.</summary>
    public static string EngineHome => Path.Combine(Pins.Work, "engine-home");

    public static string Sfah => Host.At("target/release/sfah");

    /// <summary>Домашняя папка Gradle: только закреплённые JDK, сам он ничего не скачивает.</summary>
    public static void PrepareHome()
    {
        Directory.CreateDirectory(UserHome);
        File.WriteAllText(Path.Combine(UserHome, "gradle.properties"),
            $"org.gradle.java.installations.auto-download=false\norg.gradle.java.installations.auto-detect=false\norg.gradle.java.installations.paths={string.Join(',', Pins.All["jdks"]!.AsObject().Select(j => Pins.Jdk(j.Key)))}\n");
    }

    private static string[] Cache(Project project) => project.ConfigurationCache ? ["--configuration-cache"] : [];

    public Command Command(int worktree, string[]? tasks = null, string[]? flags = null)
    {
        List<string> arguments = [.. project.Online ? [] : (string[])["--offline"], "--console=plain", "--no-scan", "--parallel", "--build-cache", .. Cache(project), "-I", Host.At("gradle/engine/gradle/repositories.init.gradle"), .. flags ?? [], .. tasks ?? project.Tasks];
        List<(string, string)> environment = [("GRADLE_USER_HOME", UserHome), ("JAVA_HOME", Pins.Jdk(project.Jdk)), .. Android(project), ("SFAH_HOME", EngineHome), ("SFAH_GRADLE_DIST", Pins.Engine)];
        if (project.Online)
            environment.Add(("MAVEN_CENTRAL_MIRROR_URL", "https://maven-central.storage-download.googleapis.com/maven2/"));
        return setup == Setup.Stock ? new(Path.Combine(Pins.Gradle, "bin", "gradle"), [.. arguments], project.At(worktree), [.. environment])
            : new(Sfah, ["gradle", .. arguments], project.At(worktree), [.. environment]);
    }

    /// <summary>SDK, который поставили в папку замеров. Лицензию принимает хозяин машины, не скрипт.</summary>
    private static (string, string)[] Android(Project project) => project.Kind == "android" ? [("ANDROID_HOME", Path.Combine(Pins.Work, "android-sdk"))] : [];

    /// <summary>Скачивает всё нужное: дальше замер идёт без сети. Прокси этой машины Gradle берёт из окружения.</summary>
    public static void Download(Project project, string[] tasks)
    {
        List<(string, string)> env = [("GRADLE_USER_HOME", UserHome), ("JAVA_HOME", Pins.Jdk(project.Jdk))];
        if (project.Online)
            env.Add(("MAVEN_CENTRAL_MIRROR_URL", "https://maven-central.storage-download.googleapis.com/maven2/"));
        Host.Run(Path.Combine(Pins.Gradle, "bin", "gradle"), ["--console=plain", "--no-scan", "--no-daemon", "--build-cache", .. Cache(project), "--parallel", "-I", Host.At("gradle/engine/gradle/repositories.init.gradle"), .. tasks],
            [.. env], project.At(1));
        project.Clean(1);
    }

    /// <summary>Команды одновременно, по одной на worktree. Время до конца последней.</summary>
    /// <returns>null: не хватило памяти.</returns>
    public Row Run(string name, int round, int[] worktrees, string[]? flags = null, string[]? tasks = null)
    {
        var result = box.Run([.. worktrees.Select(w => Command(w, tasks, flags))]);
        for (var i = 0; i < worktrees.Length; i++)
            if (result.Codes[i] != 0)
                throw new Refusal($"{project.Name} {setup} {name}: код {result.Codes[i]}\n{string.Join('\n', result.Outputs[i].Split('\n').Where(l => !l.StartsWith("w: ", StringComparison.Ordinal)).TakeLast(60))}");
        return new(project.Name, round, setup, name, worktrees.Length, result.Seconds, result.Cpu, result.Pss, Box.Pss(), Box.Count("GradleDaemon"));
    }

    /// <summary>Ждёт конца фоновой работы движка: у каждой записи настройки есть решение, копии убраны.</summary>
    public Row Settle(int round)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = box.Measure(() =>
        {
            while (setup == Setup.Engine && clock.Elapsed < TimeSpan.FromMinutes(10) && !IsSettled())
                Thread.Sleep(200);
            return ([0], [""]);
        });
        return new(project.Name, round, setup, "settle", 1, result.Seconds, result.Cpu, result.Pss, Box.Pss(), Box.Count("GradleDaemon"));
    }

    public static bool IsSettled(string? home = null)
    {
        var shelves = Path.Combine(home ?? EngineHome, "gradle");
        foreach (var shelf in Directory.Exists(shelves) ? Directory.GetDirectories(shelves) : [])
        {
            string[] Inside(string name) => Directory.Exists(Path.Combine(shelf, name)) ? Directory.GetDirectories(Path.Combine(shelf, name)) : [];
            if (Inside("twins").Length > 0
                || File.Exists(Path.Combine(shelf, "outputs", ".packing"))
                || File.Exists(Path.Combine(shelf, "daemon", ".training")))
                return false;
            // configurations/<репозиторий>/<ключ>/<запись>
            foreach (var entry in Inside("configurations").SelectMany(Directory.GetDirectories).SelectMany(Directory.GetDirectories))
                if (!Path.GetFileName(entry).StartsWith('.') && !new[] { "proven", "refused", "checked" }.Any(n => File.Exists(Path.Combine(entry, n))))
                    return false;
        }
        return true;
    }

    /// <summary>Тот же шаг с журналом операций: куда ушло время.</summary>
    public void Split(string name, int round, int step, string file, string[]? tasks = null)
    {
        var trace = Path.Combine(Pins.Work, "trace");
        foreach (var old in Directory.EnumerateFiles(Pins.Work, "trace-*"))
            File.Delete(old);
        var row = Run(name, round, [1], [$"-Dorg.gradle.internal.operations.trace={trace}"], tasks);
        // Первый шаг настраивает сборку заново: свойство журнала входит в ключ настройки.
        if (step > 0 || name != "edit")
            File.AppendAllLines(file, global::Split.Of(trace + "-log.txt", row.Seconds).Where(p => p.Seconds >= 0.0005)
                .Select(p => string.Join('\t', project.Name, setup.ToString().ToLowerInvariant(), name, round, step, p.Part, p.Class, p.Seconds.ToString("0.000", CultureInfo.InvariantCulture))));
    }

    /// <summary>Пустой кэш: ни кэша сборки, ни преобразованных jar, ни полок движка. Скачанные файлы остаются.</summary>
    public static void ForgetWork()
    {
        var caches = Path.Combine(UserHome, "caches");
        foreach (var folder in Directory.GetDirectories(caches).Where(d => !Path.GetFileName(d).StartsWith("modules-", StringComparison.Ordinal)))
            Host.Delete(folder);
        Host.Delete(Path.Combine(EngineHome, "gradle"));
    }
}

/// <param name="Pss">Пик памяти всех процессов вместе, МБ.</param>
/// <param name="Idle">Память после команды, МБ.</param>
internal sealed record Row(string Project, int Round, Setup Setup, string Case, int Worktrees, double Seconds, double Cpu, double Pss, double Idle, int Daemons)
{
    public const string Header = "project\tround\tsetup\tcase\tworktrees\tseconds\tcpu_s\tpeak_pss_mb\tidle_pss_mb\tdaemons";

    public override string ToString() => string.Join('\t', new object[] { Project, Round, Setup.ToString().ToLowerInvariant(), Case, Worktrees, Seconds, Cpu, Pss, Idle, Daemons }
        .Select(c => c is double number ? number.ToString(Math.Abs(number) < 10 ? "0.000" : "0.0", CultureInfo.InvariantCulture) : $"{c}"));
}
