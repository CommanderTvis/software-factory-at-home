#!/usr/bin/env dotnet
// Сквозные проверки движка Gradle без Linux-зависимостей (работают на macOS и Linux):
// 1. Общие настройки и выходы между worktree на gradle/engine/sample (traps), перезапуск демона с AOT-кэшем, --status/--stop/--version/--help.
// 2. Истёкшие снимки зависимостей (SNAPSHOT, cacheChangingModulesFor(0)) через настоящий локальный HTTP-сервер:
//    неизменённый снимок сохраняет запись настройки в своём и соседнем worktree, а изменённый сбрасывает её и подтягивает новую версию.
// 3. Главный worktree, настроенный при существующих выходах, после их удаления берёт общую запись без повторной настройки.
//
//   mise run gradle:test                   все проверки
//   mise run gradle:test -- --only name    одна: traps, snapshots, main-dirty, cli
#:include lib/Runner.cs
#:include ../../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:test -- [--only traps|snapshots|main-dirty|buildsrc|old-java|cli|dropin|discovery|springboot] [--jdk 25]", ["--only", "--jdk"]);
    var only = options["--only"];
    var engine = Pins.Engine;
    if (!File.Exists(Path.Combine(engine, "lib", "sfah", "patched.jar")))
        throw new Refusal($"нет собранного движка в {engine}: выполните mise run gradle:build");
    if (!File.Exists(Runner.Sfah))
        throw new Refusal($"нет {Runner.Sfah}: выполните cargo build --release");

    var jdk = Pins.Jdk(options["--jdk"] ?? Pins.DefaultJdk);
    var root = Path.Combine("/tmp", $"sfah-gradle-test-{Environment.ProcessId}");
    Host.Delete(root);
    Directory.CreateDirectory(root);
    try
    {
        var harness = new Harness(root, engine, jdk);
        (string Name, Action Run, bool Default)[] suite =
        [
            ("traps", harness.TestTrapsAndAot, true),
            ("cli", harness.TestCliFlags, true),
            ("snapshots", harness.TestExpiredSnapshots, true),
            ("main-dirty", harness.TestMainDirtyReuse, true),
            ("buildsrc", harness.TestNewBuildSrc, true),
            ("old-java", harness.TestOldJava, Pins.GradleVersion.StartsWith("8.", StringComparison.Ordinal)),
            ("dropin", harness.TestDropInAndVersions, true),
            ("discovery", harness.TestDiscovery, true),
            ("springboot", harness.TestSpringBootAssemble, false),
        ];
        var ran = 0;
        foreach (var (name, run, byDefault) in suite)
        {
            if (only is not null ? only != name : !byDefault)
                continue;
            Console.WriteLine($"=== test: {name} ===");
            run();
            Console.WriteLine($"PASS: {name}");
            ran++;
        }
        if (ran == 0)
            throw new Refusal($"неизвестная проверка: {only}");
        Console.WriteLine($"All {ran} Gradle engine tests passed.");
    }
    finally
    {
        // Останавливаем только демоны, запущенные в нашей временной папке SFAH_HOME.
        foreach (var dir in Directory.Exists(root) ? Directory.GetDirectories(root, "sfah-*") : [])
        {
            try
            {
                var p = Process.Start(new ProcessStartInfo(Runner.Sfah, ["gradle", "--stop"])
                {
                    WorkingDirectory = root,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    Environment = { ["SFAH_HOME"] = dir, ["SFAH_GRADLE_DIST"] = engine, ["JAVA_HOME"] = jdk, ["GRADLE_USER_HOME"] = Path.Combine(root, "gradle-home") }
                });
                p?.WaitForExit(15_000);
            }
            catch
            {
            }
        }
        for (var i = 0; i < 5; i++)
        {
            try { Host.Delete(root); break; }
            catch (IOException) { Thread.Sleep(300); }
        }
    }
});

internal sealed record RunResult(int Code, double Seconds, string Output);

internal sealed class Harness(string root, string engine, string jdk)
{
    private string GradleHome => Directory.CreateDirectory(Path.Combine(root, "gradle-home")).FullName;

    private RunResult RunGradle(string dir, string sfahHome, string[] arguments, (string Name, string Value)[]? extraEnv = null, bool stock = false)
    {
        var program = stock ? Path.Combine(Pins.Gradle, "bin", "gradle") : Runner.Sfah;
        string[] fullArgs = stock ? arguments : ["gradle", .. arguments];
        var start = new ProcessStartInfo(program, fullArgs)
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        start.Environment["GRADLE_USER_HOME"] = GradleHome;
        start.Environment["JAVA_HOME"] = jdk;
        start.Environment["SFAH_HOME"] = sfahHome;
        start.Environment["SFAH_GRADLE_DIST"] = engine;
        // Ограничиваем кучу демона, чтобы на общей машине не выйти за лимит памяти.
        start.Environment["GRADLE_OPTS"] = "-Xmx1g";
        foreach (var (name, value) in extraEnv ?? [])
            start.Environment[name] = value;

        var sw = Stopwatch.StartNew();
        using var proc = Process.Start(start)!;
        proc.StandardInput.Close();
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(TimeSpan.FromMinutes(5)))
        {
            proc.Kill(true);
            throw new Refusal($"timeout: {program} {string.Join(' ', fullArgs)}");
        }
        return new(proc.ExitCode, sw.Elapsed.TotalSeconds, stdout.Result + stderr.Result);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new Refusal("ASSERT FAILED: " + message);
    }

    private static void WaitSettled(string sfahHome, int maxSeconds = 120)
    {
        Thread.Sleep(1500);
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < maxSeconds && !Runner.IsSettled(sfahHome))
            Thread.Sleep(300);
        Require(Runner.IsSettled(sfahHome), $"engine did not settle within {maxSeconds}s in {sfahHome}");
    }

    private static readonly (string, string)[] IsolatedGit = [("GIT_CONFIG_GLOBAL", "/dev/null"), ("GIT_CONFIG_SYSTEM", "/dev/null")];

    private string CopySample(string name)
    {
        var folder = Path.Combine(root, name);
        var main = Path.Combine(folder, "main");
        Directory.CreateDirectory(main);
        foreach (var file in Host.Output("git", "-C", Host.Root, "ls-files", "-z", "-co", "--exclude-standard", "--", "gradle/engine/sample")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var into = Path.Combine(main, Path.GetRelativePath("gradle/engine/sample", file));
            Directory.CreateDirectory(Path.GetDirectoryName(into)!);
            File.Copy(Host.At(file), into);
        }
        Host.Run("git", ["init", "-q", "-b", "main", main], IsolatedGit);
        Host.Run("git", ["-C", main, "add", "-A"], IsolatedGit);
        Host.Run("git", ["-C", main, "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "commit", "-q", "-m", "base"], IsolatedGit);
        Host.Run("git", ["-C", main, "worktree", "add", "-q", "--detach", Path.Combine(folder, "feature"), "HEAD"], IsolatedGit);
        Host.Run("git", ["-C", main, "worktree", "add", "-q", "--detach", Path.Combine(folder, "fix-2"), "HEAD"], IsolatedGit);
        return folder;
    }

    /// <summary>Проверка общей настройки, выходов соседей и прямого перезапуска демона с AOT-кэшем.</summary>
    public void TestTrapsAndAot()
    {
        var folder = CopySample("traps");
        var sfahHome = Path.Combine(root, "sfah-traps");
        var main = Path.Combine(folder, "main");
        var feature = Path.Combine(folder, "feature");
        var fix2 = Path.Combine(folder, "fix-2");
        string[] common = ["--console=plain", "--no-scan", "--parallel", "--build-cache", "--configuration-cache", "-I", Host.At("gradle/engine/gradle/repositories.init.gradle"), "classes", "jar", "traps", "test"];

        var r1 = RunGradle(feature, sfahHome, common);
        Require(r1.Code == 0, $"first build failed ({r1.Code}):\n{r1.Output}");
        Console.WriteLine($"  feature first: {r1.Seconds:F2}s");

        WaitSettled(sfahHome);

        // Проверяем, что рецепт прямого запуска создан, а AOT-кэш есть там, где Java его умеет (с 25).
        var daemonDirs = Directory.GetDirectories(Path.Combine(sfahHome, "gradle")).Select(d => Path.Combine(d, "daemon")).Where(Directory.Exists).ToArray();
        var launchFiles = daemonDirs.Select(d => Path.Combine(d, "launch.bin")).Where(File.Exists).ToArray();
        var aotFiles = daemonDirs.SelectMany(d => Directory.GetFiles(d, "aot-*.aot")).ToArray();
        Require(launchFiles.Length > 0, "launch.bin was not created after first build");
        Console.WriteLine($"  launch.bin: {launchFiles.Length}, aot-*.aot: {aotFiles.Length}");
        // Образ скомпилирован заранее, кэш AOT нужен только JVM.
        var native = File.Exists(Path.Combine(Pins.Engine, "bin", "gradle-native"));
        Require(aotFiles.Length > 0 == (!native && Path.GetFileName(jdk).Contains("-25.", StringComparison.Ordinal)), "AOT cache (aot-*.aot) was not trained on Java 25");

        // Соседний worktree должен взять конфигурацию и кешируемые выходы.
        var r2 = RunGradle(fix2, sfahHome, common);
        Require(r2.Code == 0, $"fix-2 build failed ({r2.Code}):\n{r2.Output}");
        Require(r2.Output.Contains("Reusing configuration cache.", StringComparison.Ordinal), $"fix-2 did not reuse configuration cache:\n{r2.Output}");
        Console.WriteLine($"  fix-2 warm hit: {r2.Seconds:F2}s (reused CC)");

        // Содержимое place/name.txt должно отражать имя собственного worktree, а не соседа!
        Require(File.ReadAllText(Path.Combine(feature, "app/build/place/name.txt")).Trim() == "feature", "feature place/name.txt wrong");
        Require(File.ReadAllText(Path.Combine(fix2, "app/build/place/name.txt")).Trim() == "fix-2", "fix-2 place/name.txt wrong (stale neighbour output!)");
        Require(File.ReadAllText(Path.Combine(fix2, "app/build/itself/path.txt")).Trim().Contains(fix2, StringComparison.Ordinal), "fix-2 itself/path.txt wrong");

        // Останавливаем демон и проверяем прямой перезапуск с AOT-кэшем!
        var stop = RunGradle(feature, sfahHome, ["--stop"]);
        Require(stop.Code == 0, $"--stop failed ({stop.Code}):\n{stop.Output}");

        var r3 = RunGradle(fix2, sfahHome, common);
        Require(r3.Code == 0, $"fix-2 restarted hit failed ({r3.Code}):\n{r3.Output}");
        Require(r3.Output.Contains("Reusing configuration cache.", StringComparison.Ordinal), $"fix-2 restarted did not reuse CC:\n{r3.Output}");
        Console.WriteLine($"  fix-2 restarted (direct{(aotFiles.Length > 0 ? " + AOTCache" : "")}) hit: {r3.Seconds:F2}s");

        // Удаляем build/ в fix-2 и снова проверяем быстрое восстановление.
        Host.Delete(Path.Combine(fix2, "app/build"));
        Host.Delete(Path.Combine(fix2, "lib/build"));
        var r4 = RunGradle(fix2, sfahHome, common);
        Require(r4.Code == 0, $"fix-2 deleted hit failed ({r4.Code}):\n{r4.Output}");
        Require(r4.Output.Contains("Reusing configuration cache.", StringComparison.Ordinal), $"fix-2 deleted did not reuse CC:\n{r4.Output}");
        Require(r4.Output.Contains("FROM-CACHE", StringComparison.Ordinal), $"fix-2 deleted did not use FROM-CACHE:\n{r4.Output}");
        Console.WriteLine($"  fix-2 outputs-deleted warm hit: {r4.Seconds:F2}s");

        // Проверим также, что главный worktree main переиспользует настройки, доказанные на feature.
        var rMain = RunGradle(main, sfahHome, common);
        Require(rMain.Code == 0, $"main build failed ({rMain.Code}):\n{rMain.Output}");
        Require(rMain.Output.Contains("Reusing configuration cache.", StringComparison.Ordinal), $"main did not reuse CC proven from feature:\n{rMain.Output}");
        Console.WriteLine($"  main after feature: {rMain.Seconds:F2}s (reused CC: True)");

        RunGradle(feature, sfahHome, ["--stop"]);
    }

    /// <summary>Проверка служебных флагов клиента: --version, --help, --status, --stop.</summary>
    public void TestCliFlags()
    {
        var folder = Path.Combine(root, "traps", "main");
        if (!Directory.Exists(folder))
            folder = Path.Combine(CopySample("cli-proj"), "main");
        var sfahHome = Path.Combine(root, "sfah-cli");

        var ver = RunGradle(folder, sfahHome, ["--version"]);
        Require(ver.Code == 0 && ver.Output.Contains($"Gradle {Pins.GradleVersion}", StringComparison.Ordinal), $"--version failed:\n{ver.Output}");

        var help = RunGradle(folder, sfahHome, ["--help"]);
        Require(help.Code == 0 && help.Output.Contains("sfah gradle", StringComparison.Ordinal), $"--help failed:\n{help.Output}");

        // Стартуем демон простой задачей, потом проверяем --status и --stop.
        var build = RunGradle(folder, sfahHome, ["--console=plain", "help"]);
        Require(build.Code == 0, $"help task failed:\n{build.Output}");

        var status = RunGradle(folder, sfahHome, ["--status"]);
        Require(status.Code == 0 && status.Output.Contains("IDLE", StringComparison.Ordinal), $"--status failed:\n{status.Output}");

        var stop = RunGradle(folder, sfahHome, ["--stop"]);
        Require(stop.Code == 0, $"--stop failed:\n{stop.Output}");
        Console.WriteLine("  --version, --help, --status, --stop ok");
    }

    /// <summary>Проверка переиспользования configuration cache при истёкшем сроке SNAPSHOT через локальный HTTP-сервер.</summary>
    public void TestExpiredSnapshots()
    {
        using var repo = new SnapshotServer();
        repo.Publish("v1");

        var folder = Path.Combine(root, "snapshots");
        var wt1 = Path.Combine(folder, "wt1");
        var wt2 = Path.Combine(folder, "wt2");
        Directory.CreateDirectory(wt1);

        File.WriteAllText(Path.Combine(wt1, "settings.gradle"), "rootProject.name = 'snaptest'\n");
        File.WriteAllText(Path.Combine(wt1, "build.gradle"), $$"""
            plugins { id 'java' }
            repositories {
                maven {
                    url = uri('{{repo.BaseUrl}}')
                    allowInsecureProtocol = true
                }
            }
            configurations.all {
                resolutionStrategy.cacheChangingModulesFor 0, 'seconds'
                resolutionStrategy.cacheDynamicVersionsFor 0, 'seconds'
            }
            dependencies {
                implementation 'test.sfah:snaplib:1.0-SNAPSHOT'
            }
            // Читаем зависимость на этапе настройки, чтобы снимок попал в fingerprint configuration cache.
            def resolvedFiles = configurations.compileClasspath.files
            def banner = resolvedFiles.collect { jar ->
                def zf = new java.util.zip.ZipFile(jar)
                try { zf.getInputStream(zf.getEntry('version.txt')).text.trim() } finally { zf.close() }
            }.join(',')
            tasks.register('showSnap') {
                def value = banner
                doLast { println "SNAP_VALUE=${value}" }
            }
            """);
        Host.Run("git", ["init", "-q", "-b", "main", wt1], IsolatedGit);
        Host.Run("git", ["-C", wt1, "add", "-A"], IsolatedGit);
        Host.Run("git", ["-C", wt1, "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "commit", "-q", "-m", "base"], IsolatedGit);
        Host.Run("git", ["-C", wt1, "worktree", "add", "-q", "--detach", wt2, "HEAD"], IsolatedGit);

        var sfahHome = Path.Combine(root, "sfah-snap");
        string[] cmd = ["--console=plain", "--configuration-cache", "showSnap"];

        // 1. Первая сборка: скачивает v1 и сохраняет запись настройки вместе с ответами HTTP.
        var r1 = RunGradle(wt1, sfahHome, cmd);
        Require(r1.Code == 0 && r1.Output.Contains("SNAP_VALUE=v1", StringComparison.Ordinal), $"snap build 1 failed:\n{r1.Output}");
        Console.WriteLine($"  snap build 1 (v1): {r1.Seconds:F2}s, HTTP hits={repo.Hits}");

        WaitSettled(sfahHome);

        // 2. Повторная сборка в wt1 (срок 0 секунд уже истёк, но сервер отдаёт ту же v1): запись должна переиспользоваться!
        var hitsBefore = repo.Hits;
        var r2 = RunGradle(wt1, sfahHome, cmd);
        Require(r2.Code == 0 && r2.Output.Contains("SNAP_VALUE=v1", StringComparison.Ordinal), $"snap build 2 failed:\n{r2.Output}");
        Require(r2.Output.Contains("Reusing configuration cache.", StringComparison.Ordinal), $"snap build 2 did NOT reuse CC when snapshot unchanged!\n{r2.Output}");
        Require(repo.Hits > hitsBefore, "snap build 2 did not query HTTP server to confirm expired snapshot!");
        Console.WriteLine($"  snap build 2 (wt1 unchanged, expired): {r2.Seconds:F2}s, reused CC, HTTP checks={repo.Hits - hitsBefore}");

        // 3. Соседний worktree wt2 с тем же неизменным снимком: тоже должен взять общую запись!
        var hitsBeforeWt2 = repo.Hits;
        var r3 = RunGradle(wt2, sfahHome, cmd);
        Require(r3.Code == 0 && r3.Output.Contains("SNAP_VALUE=v1", StringComparison.Ordinal), $"snap build 3 (wt2) failed:\n{r3.Output}");
        Require(r3.Output.Contains("Reusing configuration cache.", StringComparison.Ordinal), $"snap build 3 (wt2) did NOT reuse shared CC!\n{r3.Output}");
        Console.WriteLine($"  snap build 3 (wt2 unchanged, expired): {r3.Seconds:F2}s, reused CC, HTTP checks={repo.Hits - hitsBeforeWt2}");

        // 4. Меняем снимок на сервере на v2: запись обязана протухнуть, и сборка должна увидеть v2!
        repo.Publish("v2");
        var r4 = RunGradle(wt1, sfahHome, cmd);
        Require(r4.Code == 0 && r4.Output.Contains("SNAP_VALUE=v2", StringComparison.Ordinal), $"snap build 4 (v2) returned wrong value or failed!\n{r4.Output}");
        Require(!r4.Output.Contains("Reusing configuration cache.", StringComparison.Ordinal), $"snap build 4 falsely reused CC after snapshot changed!\n{r4.Output}");
        Console.WriteLine($"  snap build 4 (wt1 changed -> v2): {r4.Seconds:F2}s, invalidated CC, got v2");

        // 5. И в wt2 старая v1 тоже не должна вернуться!
        var r5 = RunGradle(wt2, sfahHome, cmd);
        Require(r5.Code == 0 && r5.Output.Contains("SNAP_VALUE=v2", StringComparison.Ordinal), $"snap build 5 (wt2 v2) returned stale value or failed!\n{r5.Output}");
        Console.WriteLine($"  snap build 5 (wt2 changed -> v2): {r5.Seconds:F2}s, got v2");

        RunGradle(wt1, sfahHome, ["--stop"]);
    }

    /// <summary>Главный worktree настроен при уже существующих build/; после удаления build/ он берёт общую запись.</summary>
    public void TestMainDirtyReuse()
    {
        var folder = CopySample("main-dirty");
        var sfahHome = Path.Combine(root, "sfah-main-dirty");
        var main = Path.Combine(folder, "main");
        string[] common = ["--console=plain", "--no-scan", "--parallel", "--build-cache", "--configuration-cache", "-I", Host.At("gradle/engine/gradle/repositories.init.gradle"), "classes", "jar"];

        // Создаём файл в build/ до первой настройки.
        Directory.CreateDirectory(Path.Combine(main, "app/build/extra"));
        File.WriteAllText(Path.Combine(main, "app/build/extra/preexisting.txt"), "old\n");

        var r1 = RunGradle(main, sfahHome, common);
        Require(r1.Code == 0, $"main-dirty build 1 failed:\n{r1.Output}");
        WaitSettled(sfahHome);

        // Удаляем выходы целиком — следующая сборка должна переиспользовать конфигурацию.
        Host.Delete(Path.Combine(main, "app/build"));
        Host.Delete(Path.Combine(main, "lib/build"));
        var r2 = RunGradle(main, sfahHome, common);
        Require(r2.Code == 0, $"main-dirty build 2 failed:\n{r2.Output}");
        Require(r2.Output.Contains("Reusing configuration cache.", StringComparison.Ordinal), $"main-dirty missed CC after deleting outputs:\n{r2.Output}");
        Console.WriteLine($"  main-dirty build 2 after delete: {r2.Seconds:F2}s (reused CC)");

        RunGradle(main, sfahHome, ["--stop"]);
    }

    /// <summary>Общая настройка не годится worktree, где появился buildSrc: Gradle до 8.12 сам этого не замечает, а другому worktree запись приходит готовой.</summary>
    public void TestNewBuildSrc()
    {
        var folder = Path.Combine(root, "buildsrc");
        var main = Directory.CreateDirectory(Path.Combine(folder, "main")).FullName;
        File.WriteAllText(Path.Combine(main, "settings.gradle"), "rootProject.name = 'extra'\n");
        File.WriteAllText(Path.Combine(main, "build.gradle"), """
            def found
            try { Class.forName('Extra', false, getClass().classLoader); found = 'with Extra' } catch (ClassNotFoundException e) { found = 'without Extra' }
            tasks.register('say') { def text = found; doLast { println text } }

            """);
        File.WriteAllText(Path.Combine(main, ".gitignore"), "build/\n.gradle/\n");
        Host.Run("git", ["init", "-q", main], IsolatedGit);
        Host.Run("git", ["-C", main, "add", "-A"], IsolatedGit);
        Host.Run("git", ["-C", main, "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "commit", "-q", "-m", "start"], IsolatedGit);
        foreach (var name in new[] { "one", "two", "three" })
            Host.Run("git", ["-C", main, "worktree", "add", "-q", "--detach", Path.Combine(folder, name)], IsolatedGit);
        var sfahHome = Path.Combine(root, "sfah-buildsrc");
        var extra = Directory.CreateDirectory(Path.Combine(folder, "three/buildSrc/src/main/java")).FullName;
        File.WriteAllText(Path.Combine(extra, "Extra.java"), "public class Extra {}\n");
        RunResult Say(string name, string expected)
        {
            var run = RunGradle(Path.Combine(folder, name), sfahHome, ["--console=plain", "--configuration-cache", "say"]);
            Require(run.Code == 0 && run.Output.Split('\n').Contains(expected), $"buildsrc, {name}: expected '{expected}':\n{run.Output}");
            return run;
        }
        Say("one", "without Extra");
        WaitSettled(sfahHome);
        Require(Say("two", "without Extra").Output.Contains("Reusing configuration cache.", StringComparison.Ordinal), "buildsrc: the configuration is not shared");
        Say("three", "with Extra");
        Say("two", "without Extra");
        Console.WriteLine("  a new buildSrc in another worktree is noticed");
        RunGradle(main, sfahHome, ["--stop"]);
    }

    /// <summary>Gradle 8 работает и на Java 8, а классы движка собраны для 17: на старой Java, у клиента или у демона, это обычный Gradle.</summary>
    public void TestOldJava()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "old-java")).FullName;
        File.WriteAllText(Path.Combine(folder, "settings.gradle"), "rootProject.name = 'old'\n");
        File.WriteAllText(Path.Combine(folder, "build.gradle"), "tasks.register('say') { doLast { println 'daemon on Java ' + System.getProperty('java.specification.version') } }\n");
        Host.Run("git", ["init", "-q", folder], IsolatedGit);
        var sfahHome = Path.Combine(root, "sfah-old-java");
        var old = Pins.Jdk("11");
        foreach (var (client, daemon, expected) in new[] { (old, old, "11"), (old, jdk, null), (jdk, old, "11") })
        {
            var run = RunGradle(folder, sfahHome, ["--console=plain", "--configuration-cache", $"-Dorg.gradle.java.home={daemon}", "say"], [("JAVA_HOME", client)]);
            Require(run.Code == 0 && run.Output.Contains("daemon on Java " + expected, StringComparison.Ordinal), $"old-java, client {client}, daemon {daemon}:\n{run.Output}");
        }
        Console.WriteLine("  client, daemon or both on Java 11: ok");
        RunGradle(folder, sfahHome, ["--stop"], [("JAVA_HOME", old)]);
        RunGradle(folder, sfahHome, ["--stop"]);
    }

    /// <summary>
    /// Выбор тестов по образцу. Движок не отдаёт процессу классы, в которых выбранного теста нет, поэтому каждый образец после каждой правки
    /// сверяется со стоком: код выхода, вывод и отчёты. Среди классов есть такие, где имя теста приходит от предка, интерфейса или вложенного
    /// класса, и такой, который не загружается: сток из-за него отказывает, какой бы тест ни выбрали.
    /// </summary>
    public void TestDiscovery()
    {
        var folder = Path.Combine(root, "discovery", "main");
        void Write(string file, string text)
        {
            var path = Path.Combine(folder, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        void Test(string name, string body, string head = "") => Write($"src/test/java/t/{name}.java", $"package t;\nimport org.junit.jupiter.api.*;\n{head}class {name} {body}\n");
        Write("settings.gradle", "rootProject.name = 'discovery'\n");
        Write("build.gradle", """
            plugins { id 'java' }
            repositories { mavenCentral() }
            dependencies {
                compileOnly 'org.slf4j:slf4j-api:2.0.17'
                testCompileOnly 'org.slf4j:slf4j-api:2.0.17'
                testImplementation 'org.junit.jupiter:junit-jupiter:5.13.4'
                testRuntimeOnly 'org.junit.platform:junit-platform-launcher'
                if (file('vintage').exists()) {
                    testImplementation 'junit:junit:4.13.2'
                    testRuntimeOnly 'org.junit.vintage:junit-vintage-engine:5.13.4'
                }
            }
            test { useJUnitPlatform(); testLogging { events 'passed', 'failed' } }
            """);
        Write(".gitignore", "build/\n.gradle/\n");
        Write("src/main/java/t/Service.java", "package t;\npublic class Service { public int one() { return 1; } }\n");
        for (var i = 0; i < 60; i++)
            Test($"Plain{i}Test", $"{{ @Test void plain{i}() {{ Assertions.assertEquals(1, new Service().one()); }} void helper(Service s) {{}} }}");
        Write("src/test/java/t/Base.java", "package t;\nimport org.junit.jupiter.api.*;\nabstract class Base { @Test void inherited() {} }\n");
        Test("ChildTest", "extends Base { @Test void own() {} }");
        Write("src/test/java/t/Contract.java", "package t;\nimport org.junit.jupiter.api.*;\ninterface Contract { @Test default void promised() {} }\n");
        Test("PromiseTest", "implements Contract { @Test void other() {} }");
        Test("OuterTest", "{ @Test void outer() {} @Nested class Deep { @Test void buried() {} @Nested class Deeper extends Base { } } }");
        Test("ManyTest", "{ @ParameterizedTest @ValueSource(ints = {1, 2}) void many(int n) {} @TestFactory java.util.List<DynamicTest> made() { return java.util.List.of(DynamicTest.dynamicTest(\"x\", () -> {})); } }",
            "import org.junit.jupiter.params.*;\nimport org.junit.jupiter.params.provider.*;\n");
        Host.Run("git", ["init", "-q", folder], IsolatedGit);

        var sfahHome = Path.Combine(root, "sfah-discovery");
        var journal = () => Directory.EnumerateFiles(sfahHome, "discovery.tsv", SearchOption.AllDirectories).SelectMany(File.ReadLines).Select(l => l.Split('\t')).Select(p => (Skipped: int.Parse(p[0], CultureInfo.InvariantCulture), Sent: int.Parse(p[1], CultureInfo.InvariantCulture))).ToList();
        string Results()
        {
            var reports = Path.Combine(folder, "build/test-results/test");
            return !Directory.Exists(reports) ? "" : string.Join('\n', Directory.EnumerateFiles(reports, "*.xml").Order(StringComparer.Ordinal)
                .Select(f => Path.GetFileName(f) + System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(f), "(timestamp|time|hostname)=\"[^\"]*\"|\\s+(at .*|\\.\\.\\. \\d+ more)", "")));
        }
        // Заголовок задачи отдельной строкой сток печатает, только если она идёт дольше двух секунд, и тогда итог задачи стоит уже после её вывода.
        static string Plain(string output) => $"test failed: {output.Contains("> Task :test FAILED", StringComparison.Ordinal)}\n" + string.Join('\n', output.Split('\n').Where(l => l.Length > 0 && l is not ("> Task :test" or "> Task :test FAILED") && !l.StartsWith("BUILD ", StringComparison.Ordinal) && !l.StartsWith("Picked up", StringComparison.Ordinal)
            && !l.Contains("Daemon", StringComparison.Ordinal) && !l.Contains("actionable task", StringComparison.Ordinal) && !l.StartsWith("Note: ", StringComparison.Ordinal) && !l.StartsWith("[Incubating] Problems", StringComparison.Ordinal) && !l.StartsWith("OpenJDK", StringComparison.Ordinal)).Select(l => l.Replace(" UP-TO-DATE", "", StringComparison.Ordinal)));
        string[] patterns = ["*Plain7Test", "*inherited", "*promised", "*buried", "*Deeper*", "*many", "*made", "*added", "*suite", "Plain1*", "t.OuterTest", "*nowhere"];
        void Compare(string state, string[] which)
        {
            foreach (var pattern in which)
            {
                string[] arguments = ["--console=plain", "--no-scan", "-Dorg.gradle.welcome=never", "-I", Host.At("gradle/engine/gradle/repositories.init.gradle"), "test", "--rerun", "--tests", pattern];
                (int, string, string) Run(bool stock)
                {
                    Host.Delete(Path.Combine(folder, "build/test-results"));
                    var run = RunGradle(folder, sfahHome, arguments, stock: stock);
                    return (run.Code, Plain(run.Output), Results());
                }
                var (ours, theirs) = (Run(false), Run(true));
                Require(ours == theirs, $"{state}, {pattern}: exit {ours.Item1} and {theirs.Item1}, the first different line: {$"{ours}".Split('\n').Except($"{theirs}".Split('\n')).FirstOrDefault()}\n{ours.Item2}\n{ours.Item3}\n--- stock\n{theirs.Item2}\n{theirs.Item3}");
            }
        }
        Compare("new project", patterns);
        Require(journal().Any(j => j.Skipped >= 60), "no class was skipped");
        Console.WriteLine($"  new project: {patterns.Length} patterns equal, at most {journal().Max(j => j.Skipped)} classes skipped");

        // Имя появляется у предка, в основном коде меняется тело, один класс получает новый тест.
        Write("src/test/java/t/Base.java", "package t;\nimport org.junit.jupiter.api.*;\nabstract class Base { @Test void inherited() {} @Test void added() {} }\n");
        Write("src/main/java/t/Service.java", "package t;\npublic class Service { public int one() { return 2 - 1; } }\n");
        Test("Plain3Test", "{ @Test void plain3() {} @Test void added() {} }");
        Compare("after edits", ["*added", "*Plain7Test", "*inherited"]);
        Require(journal()[^1].Skipped >= 50, "the edits made the engine forget everything");
        Console.WriteLine("  after edits: equal");

        // Класс, чья подпись называет отсутствующий при запуске тип: сток отказывает при любом образце, и так каждый раз.
        Test("BrokenTest", "{ @Test void broken() {} void uses(org.slf4j.Logger logger) {} }");
        Compare("a class that does not load", ["*Plain7Test", "*Plain7Test", "*nowhere"]);
        File.Delete(Path.Combine(folder, "src/test/java/t/BrokenTest.java"));
        // Тип, упомянутый всеми, сам перестаёт загружаться.
        Write("src/main/java/t/Service.java", "package t;\npublic class Service implements org.slf4j.Marker { public int one() { return 1; } " + string.Concat(new[] { "String getName() { return null; }", "void add(org.slf4j.Marker m) { }", "boolean remove(org.slf4j.Marker m) { return false; }", "boolean hasChildren() { return false; }", "boolean hasReferences() { return false; }", "java.util.Iterator<org.slf4j.Marker> iterator() { return null; }", "boolean contains(org.slf4j.Marker m) { return false; }", "boolean contains(String m) { return false; }" }.Select(m => "public " + m + " ")) + "}\n");
        Compare("a type that does not load", ["*Plain7Test", "*own"]);
        Write("src/main/java/t/Service.java", "package t;\npublic class Service { public int one() { return 1; } }\n");
        Console.WriteLine("  classes that do not load: equal");

        // Рядом работает движок JUnit 4: его классы не пропускаются, остальные — да.
        Write("vintage", "");
        Write("src/test/java/t/OldTest.java", "package t;\npublic class OldTest { @org.junit.Test public void old() {} }\n");
        Write("src/test/java/t/SuiteTest.java", "package t;\npublic class SuiteTest { public static junit.framework.Test suite() { return new junit.framework.JUnit4TestAdapter(OldTest.class); } }\n");
        Compare("with JUnit 4", ["*Plain7Test", "*old", "*suite", "*OldTest", "*Plain7Test"]);
        Require(journal()[^1].Skipped >= 50, "nothing is skipped next to JUnit 4");
        Console.WriteLine("  next to JUnit 4: equal");
    }

    /// <summary>
    /// Команды пользователя без единой нашей переменной: sfah лежит как после установки, `gradle` и `java` в PATH ведут на него, обёртка в проекте
    /// настоящая. Движок складывается из Gradle, который скачала она сама, а чужая версия работает стоковой.
    /// </summary>
    public void TestDropInAndVersions()
    {
        var folder = Path.Combine(root, "dropin");
        var (proj, other, bin, dist, real) = (Path.Combine(folder, "proj"), Path.Combine(folder, "other"), Path.Combine(folder, "bin"), Path.Combine(folder, "dist"), Path.Combine(folder, "real"));
        foreach (var made in new[] { proj, other, bin, Path.Combine(dist, "bin"), Path.Combine(real, "bin"), Path.Combine(real, "lib") })
            Directory.CreateDirectory(made);
        Host.Run("dotnet", ["run", "--file", Host.At("scripts/build.cs"), "--", "gradle"], [("SFAH_GRADLE_VERSIONS", Pins.GradleVersion)]);
        Host.Copy(Host.At($"artifacts/gradle/{Pins.GradleVersion}"), Path.Combine(dist, "libexec/sfah/gradle", Pins.GradleVersion));
        var sfah = Path.Combine(dist, "bin", "sfah");
        File.Copy(Runner.Sfah, sfah);
        File.CreateSymbolicLink(Path.Combine(bin, "gradle"), sfah);
        File.CreateSymbolicLink(Path.Combine(bin, "java"), sfah);

        File.WriteAllText(Path.Combine(proj, "settings.gradle"), "rootProject.name = 'dropin'\n");
        File.WriteAllText(Path.Combine(proj, "build.gradle"), "tasks.register('ping') { def home = gradle.gradleHomeDir.path; doLast { println \"DROPIN_OK $home\" } }\n");
        var archive = Directory.EnumerateFiles(Path.Combine(Pins.Work, "dl"), $"gradle-{Pins.GradleVersion}-bin.zip").Single();
        // Настоящие gradlew и gradle-wrapper.jar. Адрес с file: избавляет проверку от загрузки, остальное обёртка делает как обычно.
        var made0 = RunGradle(proj, Path.Combine(root, "unused"), ["--no-daemon", "--console=plain", "wrapper"], stock: true);
        Require(made0.Code == 0, $"wrapper task failed:\n{made0.Output}");
        var properties = Path.Combine(proj, "gradle/wrapper/gradle-wrapper.properties");
        var untouched = File.ReadAllText(properties);
        void Url(string file) => File.WriteAllLines(properties, untouched.Split('\n').Select(l => l.StartsWith("distributionUrl=", StringComparison.Ordinal) ? $"distributionUrl=file\\:{file}" : l));
        Url(archive);

        // Программы системы без её Gradle: на машинах GitHub он лежит в /usr/bin, и по правилам PATH выбирался бы он.
        var system = Directory.CreateDirectory(Path.Combine(folder, "system")).FullName;
        foreach (var program in new[] { "/usr/bin", "/bin" }.SelectMany(Directory.EnumerateFileSystemEntries).DistinctBy(Path.GetFileName).Where(f => Path.GetFileName(f) != "gradle"))
            File.CreateSymbolicLink(Path.Combine(system, Path.GetFileName(program)), program);
        var sfahHome = Path.Combine(root, "sfah-dropin");
        var userHome = Path.Combine(folder, "user-home");
        RunResult RunIn(string cwd, string program, string[] arguments, params (string, string)[] extra)
        {
            var start = new ProcessStartInfo(program, arguments) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
            foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("SFAH_", StringComparison.Ordinal) || k is "JAVA_HOME" or "JAVA_OPTS" or "GRADLE_OPTS").ToArray())
                start.Environment.Remove(name);
            start.Environment["PATH"] = $"{bin}:{Path.Combine(jdk, "bin")}:{system}";
            start.Environment["GRADLE_USER_HOME"] = userHome;
            start.Environment["SFAH_HOME"] = sfahHome;
            foreach (var (name, value) in extra)
                start.Environment[name] = value;
            var sw = Stopwatch.StartNew();
            using var proc = Process.Start(start)!;
            proc.StandardInput.Close();
            var o = proc.StandardOutput.ReadToEndAsync();
            var e = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(180_000))
            {
                proc.Kill(true);
                throw new Refusal($"timeout: {program} {string.Join(' ', arguments)}");
            }
            return new(proc.ExitCode, sw.Elapsed.TotalSeconds, o.Result + e.Result);
        }
        var gradlew = Path.Combine(proj, "gradlew");
        var ours = $"DROPIN_OK {Path.Combine(sfahHome, "gradle-dists", Pins.GradleVersion)}-";
        try
        {
            var first = RunIn(proj, gradlew, ["--console=plain", "ping"]);
            Require(first.Code == 0 && first.Output.Contains(ours, StringComparison.Ordinal), $"first gradlew:\n{first.Output}");
            Require(first.Output.Contains("Downloading file:", StringComparison.Ordinal), $"the wrapper did not download:\n{first.Output}");
            var second = RunIn(proj, gradlew, ["--console=plain", "ping"]);
            Require(second.Code == 0 && second.Output.Contains(ours, StringComparison.Ordinal), $"second gradlew:\n{second.Output}");
            Console.WriteLine($"  ./gradlew: first {first.Seconds:F2}s, then {second.Seconds:F2}s");

            // Ошибка с советом, как позвать Gradle: имя программы в ней то же, что у стока.
            // Строки «Picked up» пишет сама JVM обёртки, которой у нас нет.
            static string Untimed(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"(?<=BUILD FAILED) in \S+|^Picked up \S*JAVA\S*OPTIONS: .*\n", "", System.Text.RegularExpressions.RegexOptions.Multiline);
            var (failed, stock) = (RunIn(proj, gradlew, ["--console=plain", "nosuch"]), RunIn(proj, gradlew, ["--console=plain", "nosuch"], ("SFAH_GRADLE", "off")));
            Require(failed.Code == stock.Code && failed.Code != 0 && Untimed(failed.Output) == Untimed(stock.Output).Replace("Starting a Gradle Daemon (subsequent builds will be faster)\n", ""),
                $"messages differ:\n{string.Join('\n', Untimed(failed.Output).Split('\n').Except(Untimed(stock.Output).Split('\n')).Select(l => $"+{l}|"))}\n{failed.Output}\n--- stock\n{stock.Output}");

            // Обёртка выбирается по своему jar, а не по папке, из которой её позвали.
            Directory.CreateDirectory(Path.Combine(other, "gradle/wrapper"));
            File.WriteAllText(Path.Combine(other, "gradle/wrapper/gradle-wrapper.properties"), "distributionUrl=https\\://services.gradle.org/distributions/gradle-8.0.1-bin.zip\n");
            var away = RunIn(other, gradlew, ["-p", proj, "--console=plain", "ping"]);
            Require(away.Code == 0 && away.Output.Contains(ours, StringComparison.Ordinal), $"gradlew from another folder:\n{away.Output}");

            // Без другого gradle в PATH берётся версия проекта, с ним — та, что запустил бы сток.
            var alone = RunIn(proj, Path.Combine(bin, "gradle"), ["--console=plain", "ping"]);
            Require(alone.Code == 0 && alone.Output.Contains(ours, StringComparison.Ordinal), $"gradle without another one:\n{alone.Output}");
            File.WriteAllText(Path.Combine(real, "lib", "gradle-launcher-1.2.3.jar"), "");
            File.WriteAllText(Path.Combine(real, "bin", "gradle"), "#!/bin/sh\necho REAL_GRADLE \"$@\"\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(real, "bin", "gradle"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var path = ("PATH", $"{bin}:{Path.Combine(real, "bin")}:{Path.Combine(jdk, "bin")}:{system}");
            var chosen = RunIn(proj, Path.Combine(bin, "gradle"), ["ping", "a b"], path);
            Require(chosen.Code == 0 && chosen.Output.Contains("REAL_GRADLE ping a b", StringComparison.Ordinal) && chosen.Output.Contains("Gradle 1.2.3", StringComparison.Ordinal), $"another gradle in PATH:\n{chosen.Output}");

            // Версию, которой у движка нет, скачивает и запускает сама обёртка. Архива здесь нет, поэтому видна её ошибка.
            Url(Path.Combine(folder, "gradle-8.0.1-bin.zip"));
            var foreign = RunIn(proj, gradlew, ["ping"]);
            Require(foreign.Code != 0 && foreign.Output.Contains("org.gradle.wrapper", StringComparison.Ordinal), $"unsupported version:\n{foreign.Output}");
            Url(archive);

            // Остальные программы на Java подмены не замечают.
            var (through, direct) = (RunIn(proj, Path.Combine(bin, "java"), ["-version"]), RunIn(proj, Path.Combine(jdk, "bin", "java"), ["-version"]));
            Require(through.Code == 0 && through.Output == direct.Output, $"java -version:\n{through.Output}");
        }
        finally
        {
            Url(archive);
            RunIn(proj, gradlew, ["--stop"]);
            RunIn(proj, gradlew, ["--stop"], ("SFAH_GRADLE", "off"));
        }
    }

    /// <summary>Полное попадание Spring Boot assemble (3 717 задач) с ограничением кучи 3 ГБ и 4 потоков.</summary>
    public void TestSpringBootAssemble()
    {
        var project = Project.All().Single(p => p.Name == "spring-boot");
        project.Prepare(2);
        var sfahHome = Path.Combine(Pins.Work, "sb-engine-home");
        var userHome = Path.Combine(Pins.Work, "sb-user-home");
        Directory.CreateDirectory(userHome);
        File.WriteAllText(Path.Combine(userHome, "gradle.properties"),
            $"org.gradle.java.installations.auto-download=false\norg.gradle.java.installations.auto-detect=false\norg.gradle.java.installations.paths={jdk}\n");
        string[] common = ["--console=plain", "--no-scan", "--parallel", "--max-workers=4", "--build-cache", "--configuration-cache", "-I", Host.At("gradle/engine/gradle/repositories.init.gradle"), .. project.HitTasks];
        (string, string)[] env = [("GRADLE_USER_HOME", userHome), ("GRADLE_OPTS", "-Xmx3g"), ("MAVEN_CENTRAL_MIRROR_URL", "https://maven-central.storage-download.googleapis.com/maven2/")];

        RunResult RunSb(int wt, string[] arguments, int timeoutMin = 20)
        {
            var start = new ProcessStartInfo(Runner.Sfah, ["gradle", .. arguments])
            {
                WorkingDirectory = project.At(wt),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            start.Environment["JAVA_HOME"] = jdk;
            start.Environment["SFAH_HOME"] = sfahHome;
            start.Environment["SFAH_GRADLE_DIST"] = engine;
            foreach (var (k, v) in env)
                start.Environment[k] = v;
            var sw = Stopwatch.StartNew();
            using var proc = Process.Start(start)!;
            proc.StandardInput.Close();
            var o = proc.StandardOutput.ReadToEndAsync();
            var e = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(TimeSpan.FromMinutes(timeoutMin)))
            {
                proc.Kill(true);
                throw new Refusal($"Spring Boot timeout after {timeoutMin}m");
            }
            return new(proc.ExitCode, sw.Elapsed.TotalSeconds, o.Result + e.Result);
        }

        try
        {
            project.Clean(1);
            project.Clean(2);
            Host.Delete(Path.Combine(sfahHome, "gradle"));

            var rFirst = RunSb(1, common, timeoutMin: 30);
            Require(rFirst.Code == 0, $"Spring Boot first failed ({rFirst.Code}):\n{string.Join('\n', rFirst.Output.Split('\n').TakeLast(60))}");
            Console.WriteLine($"  spring-boot first: {rFirst.Seconds:F2}s");

            var settleSw = Stopwatch.StartNew();
            WaitSettled(sfahHome, maxSeconds: 600);
            Console.WriteLine($"  spring-boot settle: {settleSw.Elapsed.TotalSeconds:F2}s");

            // Проверяем статус доказательства конфигурации.
            var confDir = Directory.GetDirectories(Path.Combine(sfahHome, "gradle"))
                .Select(d => Path.Combine(d, "configurations")).Where(Directory.Exists).ToArray();
            var proven = confDir.SelectMany(d => Directory.EnumerateFiles(d, "proven", SearchOption.AllDirectories)).Count();
            var refused = confDir.SelectMany(d => Directory.EnumerateFiles(d, "refused", SearchOption.AllDirectories)).ToArray();
            Console.WriteLine($"  proven entries: {proven}, refused entries: {refused.Length}");
            foreach (var rf in refused.Take(3))
                Console.WriteLine($"    refused reason: {File.ReadAllText(rf).Trim()}");

            foreach (var state in new[] { "warm", "restarted" })
            {
                void Restart()
                {
                    if (state == "restarted")
                        RunSb(1, ["--stop"], timeoutMin: 2);
                }

                Restart();
                var rSame = RunSb(1, common);
                Require(rSame.Code == 0, $"hit-same-{state} failed:\n{string.Join('\n', rSame.Output.Split('\n').TakeLast(40))}");
                Console.WriteLine($"  hit-same-{state}: {rSame.Seconds:F2}s (reused CC: {rSame.Output.Contains("Reusing configuration cache.", StringComparison.Ordinal)})");

                project.DeleteOutputs(1);
                Restart();
                var rDel = RunSb(1, common);
                Require(rDel.Code == 0, $"hit-deleted-{state} failed:\n{string.Join('\n', rDel.Output.Split('\n').TakeLast(40))}");
                Console.WriteLine($"  hit-deleted-{state}: {rDel.Seconds:F2}s (reused CC: {rDel.Output.Contains("Reusing configuration cache.", StringComparison.Ordinal)})");

                project.Clean(2);
                Restart();
                var rWt = RunSb(2, common);
                Require(rWt.Code == 0, $"hit-worktree-{state} failed:\n{string.Join('\n', rWt.Output.Split('\n').TakeLast(40))}");
                Console.WriteLine($"  hit-worktree-{state}: {rWt.Seconds:F2}s (reused CC: {rWt.Output.Contains("Reusing configuration cache.", StringComparison.Ordinal)})");
            }
        }
        finally
        {
            try { RunSb(1, ["--stop"], timeoutMin: 2); } catch { }
        }
    }
}

/// <summary>Локальный Maven-репозиторий по HTTP, отдающий один 1.0-SNAPSHOT с меняющимся содержимым, ETag и контрольными суммами.</summary>
internal sealed class SnapshotServer : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource cts = new();
    private readonly Thread loop;
    private readonly object gate = new();
    private readonly Dictionary<string, (byte[] Bytes, string Etag, DateTimeOffset Modified)> files = [];
    private int revision;
    private int hits;

    public string BaseUrl { get; }
    public int Hits => Volatile.Read(ref hits);

    public SnapshotServer()
    {
        // Находим свободный порт.
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        BaseUrl = $"http://127.0.0.1:{port}/repo/";
        listener.Prefixes.Add(BaseUrl);
        listener.Start();
        loop = new Thread(Serve) { IsBackground = true };
        loop.Start();
    }

    public void Publish(string versionText)
    {
        lock (gate)
        {
            revision++;
            var ts = $"20261227.12000{revision}";
            var buildNum = revision;
            var jarBytes = MakeJar(versionText);
            var pomBytes = Encoding.UTF8.GetBytes("""
                <?xml version="1.0" encoding="UTF-8"?>
                <project xmlns="http://maven.apache.org/POM/4.0.0">
                  <modelVersion>4.0.0</modelVersion>
                  <groupId>test.sfah</groupId>
                  <artifactId>snaplib</artifactId>
                  <version>1.0-SNAPSHOT</version>
                </project>
                """);
            var metaBytes = Encoding.UTF8.GetBytes($$"""
                <?xml version="1.0" encoding="UTF-8"?>
                <metadata>
                  <groupId>test.sfah</groupId>
                  <artifactId>snaplib</artifactId>
                  <version>1.0-SNAPSHOT</version>
                  <versioning>
                    <snapshot>
                      <timestamp>{{ts}}</timestamp>
                      <buildNumber>{{buildNum}}</buildNumber>
                    </snapshot>
                    <lastUpdated>2026122712000{{revision}}</lastUpdated>
                    <snapshotVersions>
                      <snapshotVersion>
                        <extension>jar</extension>
                        <value>1.0-{{ts}}-{{buildNum}}</value>
                        <updated>2026122712000{{revision}}</updated>
                      </snapshotVersion>
                      <snapshotVersion>
                        <extension>pom</extension>
                        <value>1.0-{{ts}}-{{buildNum}}</value>
                        <updated>2026122712000{{revision}}</updated>
                      </snapshotVersion>
                    </snapshotVersions>
                  </versioning>
                </metadata>
                """);
            var mod = DateTimeOffset.UtcNow.AddSeconds(revision * 10);
            files.Clear();
            void Put(string rel, byte[] data)
            {
                var sha1 = Convert.ToHexStringLower(SHA1.HashData(data));
                var etag = $"\"{sha1}\"";
                files[rel] = (data, etag, mod);
                var shaBytes = Encoding.ASCII.GetBytes(sha1);
                files[rel + ".sha1"] = (shaBytes, $"\"{Convert.ToHexStringLower(SHA1.HashData(shaBytes))}\"", mod);
            }
            const string prefix = "test/sfah/snaplib/1.0-SNAPSHOT/";
            Put(prefix + "maven-metadata.xml", metaBytes);
            Put(prefix + $"snaplib-1.0-{ts}-{buildNum}.pom", pomBytes);
            Put(prefix + $"snaplib-1.0-{ts}-{buildNum}.jar", jarBytes);
        }
    }

    private static byte[] MakeJar(string content)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("version.txt");
            entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            sw.Write(content);
        }
        return ms.ToArray();
    }

    private void Serve()
    {
        while (!cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = listener.GetContext();
            }
            catch
            {
                break;
            }
            try
            {
                Interlocked.Increment(ref hits);
                var path = ctx.Request.Url!.AbsolutePath;
                const string rootPath = "/repo/";
                var rel = path.StartsWith(rootPath, StringComparison.Ordinal) ? path[rootPath.Length..] : "";
                (byte[] Bytes, string Etag, DateTimeOffset Modified) found;
                bool ok;
                lock (gate)
                    ok = files.TryGetValue(rel, out found);
                if (!ok)
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    continue;
                }
                ctx.Response.StatusCode = 200;
                ctx.Response.Headers["ETag"] = found.Etag;
                ctx.Response.Headers["Last-Modified"] = found.Modified.ToString("R", CultureInfo.InvariantCulture);
                ctx.Response.ContentLength64 = found.Bytes.Length;
                if (!string.Equals(ctx.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
                    ctx.Response.OutputStream.Write(found.Bytes, 0, found.Bytes.Length);
                ctx.Response.Close();
            }
            catch
            {
                try { ctx.Response.Abort(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        cts.Cancel();
        try { listener.Stop(); listener.Close(); } catch { }
        loop.Join(2000);
        cts.Dispose();
    }
}
