// Запуск Gradle в замере: способы настройки, время задач и фаз компилятора.
#:include Subjects.cs
#:include Box.cs

using System.Globalization;
using System.Text.Json.Nodes;

/// <param name="Flags">Чем этот способ отличается от остальных. Остальные настройки — самого проекта.</param>
internal sealed record Setup(string Name, string[] Flags)
{
    private static readonly string[] Shared = ["--build-cache", "--configuration-cache", "--parallel"];

    public static readonly Setup[] All =
    [
        new("plain", ["--no-build-cache", "--no-configuration-cache"]),
        new("shared", Shared),
        new("inprocess", [.. Shared, "-Pkotlin.compiler.execution.strategy=in-process"]),
        new("isolated", [.. Shared, "-Dorg.gradle.unsafe.isolated-projects=true"]),
        // Прототип: Gradle нужен только для плана, дальше компилирует воркер.
        new(Prototype, []),
    ];

    public const string Prototype = "worker";
}

/// <param name="Before">До первой задачи: запуск Gradle и конфигурация, с.</param>
/// <param name="Analysis">Фронтенд, сумма по модулям, с.</param>
/// <param name="Backend">Перевод в IR и генерация кода, сумма по модулям, с.</param>
/// <param name="Executed">Сколько задач Kotlin выполнено, а не взято готовыми.</param>
internal sealed record Split(double Before, double Analysis, double Backend, int Executed, int Cached);

internal static class Gradle
{
    public static string Home => Path.Combine(Subject.Work, "gradle");

    /// <summary>Свой домашний каталог Gradle: только закреплённые JDK, ничего не скачивается само.</summary>
    public static void Prepare(IEnumerable<Subject> subjects)
    {
        Directory.CreateDirectory(Home);
        var jdks = subjects.Select(s => s.Jdk).Append(Subject.GradleJdk).Distinct().Select(Subject.Java);
        File.WriteAllText(Path.Combine(Home, "gradle.properties"),
            $"org.gradle.java.installations.auto-download=false\norg.gradle.java.installations.auto-detect=false\norg.gradle.java.installations.paths={string.Join(',', jdks)}\n");
    }

    public static string Report(Subject subject, int worktree) => $"{subject.At(worktree)}.report";

    private static string Timeline(Subject subject, int worktree) => $"{subject.At(worktree)}.timeline.tsv";

    public static string[] Scripts => ["-I", Host.At("kotlin/gradle/repositories.init.gradle"), "-I", Host.At("kotlin/gradle/timeline.init.gradle")];

    public static Command Build(Subject subject, int worktree, Setup setup, bool offline = true) => new(
        Path.Combine(subject.At(worktree), "gradlew"),
        [.. offline ? ["--offline"] : new[] { "--max-workers=2" }, "--console=plain", "--no-scan", .. Scripts, .. setup.Flags, .. subject.Tasks,
            "-Pkotlin.build.report.output=json", $"-Pkotlin.build.report.json.directory={Report(subject, worktree)}"],
        subject.At(worktree),
        [("GRADLE_USER_HOME", Home), ("JAVA_HOME", Subject.Java(Subject.GradleJdk))]);

    /// <summary>Убирает следы прошлого запуска, чтобы <see cref="Read"/> прочёл только новый.</summary>
    public static void Forget(Subject subject, int worktree)
    {
        File.Delete(Timeline(subject, worktree));
        Host.Delete(Report(subject, worktree));
    }

    public static void ForgetBuildCache() => Host.Delete(Path.Combine(Home, "caches", "build-cache-1"));

    public static Split Read(Subject subject, int worktree, DateTimeOffset started)
    {
        var tasks = File.Exists(Timeline(subject, worktree)) ? File.ReadAllLines(Timeline(subject, worktree)).Select(l => l.Split('\t')).ToArray() : [];
        var first = tasks.Select(t => long.Parse(t[1], CultureInfo.InvariantCulture)).DefaultIfEmpty(started.ToUnixTimeMilliseconds()).Min();
        var kotlin = tasks.Where(t => t[0].Split(':')[^1] is var name && name.StartsWith("compile", StringComparison.Ordinal) && name.EndsWith("Kotlin", StringComparison.Ordinal)).ToArray();
        double analysis = 0, backend = 0;
        foreach (var file in Host.Files(Report(subject, worktree)))
            foreach (var pair in JsonNode.Parse(File.ReadAllText(file))!["aggregatedMetrics"]!["buildTimes"]!["buildTimesNs"]!.AsArray())
            {
                var seconds = (double)pair![1]! / 1e9;
                switch ((string?)pair[0]!["name"])
                {
                    case "CODE_ANALYSIS": analysis += seconds; break;
                    case "TRANSLATION_TO_IR" or "CODE_GENERATION": backend += seconds; break;
                }
            }
        return new((first - started.ToUnixTimeMilliseconds()) / 1000.0, analysis, backend, kotlin.Count(t => t[3] is "executed" or "failed"), kotlin.Count(t => t[3] == "cached"));
    }
}
