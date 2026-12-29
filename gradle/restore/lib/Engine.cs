// Наш загрузчик в лаборатории: сборка sfah и подмены, включение в домашней папке Gradle, счётчики.
// Раскладка как в готовой программе: bin/sfah и libexec/workers/maven/hook.jar.
#:include Lab.cs
#:include ../../../scripts/lib/MavenHook.cs

using System.Text.Json.Nodes;

internal static class Engine
{
    public const string Name = "sfah";
    private static string Dist { get; } = Path.Combine(Lab.Root, "dist");
    public static string Program => Path.Combine(Dist, "bin", "sfah");

    /// <summary>Папка состояния sfah рядом с домашней папкой Gradle: у каждого замера своя.</summary>
    public static string State(string home) => home + "-sfah";

    /// <param name="withFaults">С нарочными ошибками, которые включает SFAH_FAULT: только для сверки.</param>
    public static void Build(bool withFaults = false)
    {
        // Сборка с ошибками лежит отдельно: замер не должен взять её случайно.
        var target = Path.Combine(Lab.Root, withFaults ? "target-faults" : "target");
        Host.Run("cargo", ["build", "--release", "--quiet", "--target-dir", target, .. withFaults ? new[] { "--features", "faults" } : []]);
        Directory.CreateDirectory(Path.GetDirectoryName(Program)!);
        // Работающую программу перезаписать нельзя, а заменить можно.
        File.Copy(Path.Combine(target, "release", "sfah"), Program + ".new", overwrite: true);
        File.Move(Program + ".new", Program, overwrite: true);
        // Тот же jar, что и в готовой программе.
        MavenHook.Assemble(Path.Combine(Dist, "bin", "workers", "maven"));
    }

    /// <summary>Установка патченного Gradle из `mise run gradle:build`. Загрузчик в ней включает SFAH_MAVEN=on, без `sfah maven on`.</summary>
    public static string Patched(string version)
    {
        var work = Environment.GetEnvironmentVariable("SFAH_GRADLE_WORK") is { Length: > 0 } other ? other : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "sfah-gradle");
        var primary = (string)JsonNode.Parse(File.ReadAllText(Host.At("gradle/engine/pins.json")))!["gradle"]!["version"]!;
        var folder = Path.Combine(work, version == primary ? "engine" : $"engine-{version}");
        return File.Exists(Path.Combine(folder, "init.d", "sfah.gradle")) ? folder : throw new Refusal($"{folder}: нет движка с загрузчиком, соберите: mise run gradle:build -- --version {version}");
    }

    private static string Ask(string home, string action, string? state = null) =>
        Probe.Run(Program, ["maven", action], environment: [("GRADLE_USER_HOME", home), ("SFAH_HOME", state ?? State(home))]).Require();

    /// <param name="state">Папка состояния, если она общая у нескольких домашних папок.</param>
    public static void On(string home, string? state = null) => Ask(home, "on", state);

    /// <summary>Процессы sfah с этой папкой состояния.</summary>
    public static int[] Pids(string state) => [.. Directory.GetDirectories("/proc").Select(d => int.TryParse(Path.GetFileName(d), out var pid) ? pid : 0).Where(pid => pid > 0 && Owns(pid, state))];

    public static int Daemons(string state) => Pids(state).Count(pid => Read($"/proc/{pid}/cmdline").Split('\0').Contains("daemon"));

    private static string Read(string file)
    {
        try
        {
            return File.ReadAllText(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return ""; // Процесс уже завершился.
        }
    }

    private static bool Owns(int pid, string state) =>
        Read($"/proc/{pid}/cmdline").StartsWith(Program, StringComparison.Ordinal) && Read($"/proc/{pid}/environ").Split('\0').Contains($"SFAH_HOME={state}");

    public static int KillAll(string state)
    {
        var pids = Pids(state);
        foreach (var pid in pids)
            Probe.Run("kill", ["-9", $"{pid}"]);
        return pids.Length;
    }

    public static void Stop(string state)
    {
        if (Directory.Exists(state))
            Probe.Run(Program, ["stop"], environment: [("SFAH_HOME", state)]).Require();
    }

    /// <summary>Счётчики демона с его запуска.</summary>
    public static JsonNode Status(string home) => JsonNode.Parse(Ask(home, "status").Split('\n', 2)[1])!;

    /// <summary>Останавливает демон этой папки и забывает скачанное.</summary>
    public static void Forget(string home)
    {
        Stop(State(home));
        Host.Delete(State(home));
    }
}
