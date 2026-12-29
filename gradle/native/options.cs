#!/usr/bin/env dotnet
// Проверка параметров запуска образа Gradle: -Xmx/-Xms/-Xmn/-Xss, -D и порядок переменных окружения,
// -XX (поддерживаемые и игнорируемые), откат на JVM для отладки/агентов/другой версии JDK, и GC-монитор.
//
//   mise run gradle:native:options
#:include lib/Runner.cs
#:include build/Steps.cs
#:include ../../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:native:options", [], []);
    _ = options;
    var gradle = Path.Combine(Build.Image, "bin", "gradle-native");
    if (!File.Exists(gradle))
        throw new Refusal($"образ ещё не собран: {gradle}");

    var dir = Path.Combine(Pins.Work, "options-check");
    Host.Delete(dir);
    Directory.CreateDirectory(dir);
    var home = Path.Combine(dir, "home");
    Runner.PrepareHome(home);
    var projectDir = Path.Combine(dir, "project");
    Directory.CreateDirectory(projectDir);
    File.WriteAllText(Path.Combine(projectDir, "settings.gradle"), "rootProject.name = 'options-check'\n");
    File.WriteAllText(Path.Combine(projectDir, "build.gradle"), """
        import java.lang.management.ManagementFactory
        import org.gradle.launcher.daemon.server.health.gc.GarbageCollectorMonitoringStrategy

        tasks.register("probe") {
            doLast {
                def rt = Runtime.getRuntime()
                def cmd = ProcessHandle.current().info().command().orElse("?")
                def strategy = GarbageCollectorMonitoringStrategy.determineGcStrategy()
                def gcs = ManagementFactory.getGarbageCollectorMXBeans().collect { it.name }.join(",")
                println "PROBE_MAX_MB=" + (rt.maxMemory() / (1024 * 1024))
                println "PROBE_PROCS=" + rt.availableProcessors()
                println "PROBE_CMD=" + cmd
                println "PROBE_JAVA_VER=" + System.getProperty("java.version")
                println "PROBE_PROP_A=" + System.getProperty("sfah.a", "")
                println "PROBE_PROP_B=" + System.getProperty("sfah.b", "")
                println "PROBE_GC_STRATEGY=" + strategy.getGarbageCollectorName()
                println "PROBE_GC_POOL=" + strategy.getHeapPoolName()
                println "PROBE_GCS=" + gcs
            }
        }
        """);

    using var box = new Box();
    var jdk25 = Pins.Jdk("25");
    var jdk21 = Pins.Jdk("21");
    var passed = 0;

    Dictionary<string, string> RunProbe(string name, string[] extraArgs, (string, string)[] extraEnv, bool expectZero = true)
    {
        Box.Kill();
        List<string> cmdArgs = ["--offline", "--console=plain", "--no-configuration-cache", .. extraArgs, "probe"];
        List<(string, string)> env = [("GRADLE_USER_HOME", home), ("JAVA_HOME", jdk25), .. extraEnv];
        var result = box.Run(new Command(gradle, [.. cmdArgs], projectDir, [.. env]));
        if (expectZero && result.Codes[0] != 0)
            throw new Refusal($"{name}: код {result.Codes[0]}\n{result.Outputs[0]}");
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in result.Outputs[0].Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("PROBE_", StringComparison.Ordinal) && trimmed.IndexOf('=') is > 0 and var eq)
                map[trimmed[..eq]] = trimmed[(eq + 1)..];
        }
        map["_OUTPUT"] = result.Outputs[0];
        map["_CODE"] = result.Codes[0].ToString(CultureInfo.InvariantCulture);
        return map;
    }

    void Check(string name, bool ok, string detail)
    {
        if (!ok)
            throw new Refusal($"FAIL {name}: {detail}");
        passed++;
        Console.WriteLine($"OK   {name}: {detail}");
    }

    // 1. -Xmx и GC-монитор в нативном демоне.
    var r1 = RunProbe("daemon-xmx-384m", ["-Dorg.gradle.jvmargs=-Xmx384m -Xss2m -XX:+UseG1GC -XX:MaxMetaspaceSize=512m"], []);
    var maxMb1 = long.Parse(r1["PROBE_MAX_MB"], CultureInfo.InvariantCulture);
    Check("daemon-xmx-384m", maxMb1 is >= 320 and <= 400, $"maxMB={maxMb1}, cmd={r1["PROBE_CMD"]}");
    Check("daemon-is-native", r1["PROBE_CMD"].EndsWith("/bin/gradle-native", StringComparison.Ordinal), $"cmd={r1["PROBE_CMD"]}");
    Check("gc-monitor-substrate", r1["PROBE_GC_STRATEGY"] == "complete scavenger" && r1["PROBE_GC_POOL"] == "old generation space",
        $"strategy={r1["PROBE_GC_STRATEGY"]}, pool={r1["PROBE_GC_POOL"]}");

    // 2. Явные -Xms, -Xmn, -Xmx и поддерживаемые -XX (ActiveProcessorCount=2).
    var r2 = RunProbe("daemon-xms-xmn-xx", ["-Dorg.gradle.jvmargs=-Xms128m -Xmn96m -Xmx640m -XX:ActiveProcessorCount=2 -XX:+ExitOnOutOfMemoryError"], []);
    var maxMb2 = long.Parse(r2["PROBE_MAX_MB"], CultureInfo.InvariantCulture);
    var procs2 = int.Parse(r2["PROBE_PROCS"], CultureInfo.InvariantCulture);
    Check("daemon-xmx-640m", maxMb2 is >= 580 and <= 660, $"maxMB={maxMb2}");
    Check("daemon-active-procs-2", procs2 == 2, $"procs={procs2}");

    // 3. --no-daemon с -Dorg.gradle.jvmargs=-Xmx320m, GRADLE_OPTS (-Xmx320m -XX:+PrintGC) и приоритет -D (JAVA_TOOL_OPTIONS < JAVA_OPTS < GRADLE_OPTS < CLI < _JAVA_OPTIONS).
    var r3 = RunProbe("nodaemon-env-precedence", ["--no-daemon", "-Dorg.gradle.jvmargs=-Xmx320m", "-Dsfah.a=cli"],
        [
            ("JAVA_TOOL_OPTIONS", "-Dsfah.a=tool -Dsfah.b=tool"),
            ("JAVA_OPTS", "-Dsfah.b=java_opts"),
            ("GRADLE_OPTS", "-Xmx320m -XX:+PrintGCSummary -Dsfah.b=gradle_opts"),
            ("_JAVA_OPTIONS", "-Dsfah.b=override"),
        ]);
    var maxMb3 = long.Parse(r3["PROBE_MAX_MB"], CultureInfo.InvariantCulture);
    Check("nodaemon-xmx-320m", maxMb3 is >= 270 and <= 340, $"maxMB={maxMb3}");
    Check("nodaemon-prop-precedence", r3["PROBE_PROP_A"] == "cli" && r3["PROBE_PROP_B"] == "override",
        $"a={r3["PROBE_PROP_A"]}, b={r3["PROBE_PROP_B"]}");
    Check("client-gradle-opts-vm-flag", r3["_OUTPUT"].Contains("GC summary", StringComparison.Ordinal),
        "GRADLE_OPTS -XX:+PrintGCSummary reached native client");

    // 4. Откат на JVM-демон при -agentlib:jdwp (отладка демона).
    var r4 = RunProbe("daemon-debug-fallback", ["-Dorg.gradle.jvmargs=-Xmx512m -agentlib:jdwp=transport=dt_socket,server=y,suspend=n,address=127.0.0.1:0"], []);
    Check("daemon-debug-fallback", r4["PROBE_CMD"].EndsWith("/bin/java", StringComparison.Ordinal), $"cmd={r4["PROBE_CMD"]}");

    // 5. Откат клиента на JVM при JAVA_OPTS с -agentlib:jdwp.
    var r5 = RunProbe("client-debug-fallback", ["--no-daemon"],
        [("JAVA_OPTS", "-agentlib:jdwp=transport=dt_socket,server=y,suspend=n,address=127.0.0.1:0")]);
    Check("client-debug-fallback", r5["PROBE_CMD"].EndsWith("/bin/java", StringComparison.Ordinal), $"cmd={r5["PROBE_CMD"]}");

    // 6. Откат на другой JDK (JAVA_HOME = JDK 21).
    var r6 = RunProbe("other-jdk-fallback", ["--no-daemon"], [("JAVA_HOME", jdk21)]);
    Check("other-jdk-fallback", r6["PROBE_CMD"].EndsWith("/bin/java", StringComparison.Ordinal) && r6["PROBE_JAVA_VER"].StartsWith("21.", StringComparison.Ordinal),
        $"cmd={r6["PROBE_CMD"]}, java={r6["PROBE_JAVA_VER"]}");

    // 7. Ошибочный флаг командной строки Gradle (-Xmx512m прямо в argv) отклоняется как в стоке.
    var r7 = RunProbe("invalid-cli-xmx", ["-Xmx512m"], [], expectZero: false);
    Check("invalid-cli-xmx", r7["_CODE"] != "0", $"exit={r7["_CODE"]}");

    Box.Kill();
    Host.Delete(dir);
    Console.WriteLine($"Все проверки параметров запуска пройдены: {passed}");
});
