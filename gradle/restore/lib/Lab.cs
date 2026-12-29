// Лаборатория замеров восстановления Gradle: закреплённые проекты, домашние папки, зеркало и запуск Gradle.
// Всё лежит в artifacts/gradle/restore или в папке из SFAH_GRADLE_LAB. Процессы Gradle живут в cgroup с пределом памяти, зеркало — снаружи.
#:include Box.cs
#:include ../../../scripts/lib/Host.cs
#:include ../../../scripts/lib/Options.cs
#:include ../../../scripts/lib/Probe.cs

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Проект из subjects.json.</summary>
/// <param name="Kind">typical — обычный проект, huge — сотни модулей.</param>
/// <param name="Cache">Работает ли с configuration cache: у стока включаем его везде, где можно.</param>
/// <param name="Changes">Правка одной версии: файл, что заменить и на какие версии. Каждому замеру своя, ещё не скачанная.</param>
internal sealed record Subject(string Name, string Kind, string Title, string Url, string Commit, string Gradle, bool Cache, Change? Change)
{
    public static Subject[] All { get; } = JsonSerializer.Deserialize(File.ReadAllText(Host.At("gradle/restore/subjects.json")), LabJson.Default.SubjectArray)!;

    public string Source => Path.Combine(Lab.Root, "src", Name);

    /// <summary>Клон на закреплённом коммите.</summary>
    public void Fetch()
    {
        if (!Directory.Exists(Source))
        {
            Host.Run("git", ["init", "-q", Source]);
            Host.Run("git", ["-C", Source, "fetch", "-q", "--depth", "1", Url, Commit]);
            Host.Run("git", ["-C", Source, "checkout", "-q", "FETCH_HEAD"]);
        }
        var head = Host.Output("git", "-C", Source, "rev-parse", "HEAD").Trim();
        if (head != Commit)
            throw new Refusal($"{Source}: коммит {head}, а нужен {Commit}");
    }

    /// <summary>Новый worktree: те же файлы под другим путём, без результатов сборки.</summary>
    public string Worktree(string name)
    {
        var path = Path.Combine(Lab.Root, "worktrees", $"{Name}-{name}");
        if (Directory.Exists(path))
            Host.Run("git", ["-C", Source, "worktree", "remove", "--force", path]);
        Host.Run("git", ["-C", Source, "worktree", "prune"]);
        Host.Run("git", ["-C", Source, "worktree", "add", "-q", "--detach", path, Commit]);
        return path;
    }
}

internal sealed record Change(string File, string From, string[] To)
{
    /// <summary>Заменяет ровно одно место.</summary>
    public void Apply(string worktree, int number)
    {
        var path = Path.Combine(worktree, File);
        var text = System.IO.File.ReadAllText(path);
        var parts = text.Split(From);
        if (parts.Length != 2)
            throw new Refusal($"{File}: «{From}» встречается {parts.Length - 1} раз, а нужно один");
        System.IO.File.WriteAllText(path, parts[0] + To[number] + parts[1]);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, ReadCommentHandling = JsonCommentHandling.Skip)]
[JsonSerializable(typeof(Subject[]))]
internal sealed partial class LabJson : JsonSerializerContext;

internal static class Lab
{
    public static string Root { get; } = Environment.GetEnvironmentVariable("SFAH_GRADLE_LAB") ?? Host.At("artifacts/gradle/restore");

    /// <summary>JDK, под которым идут клиент и демон, и остальные, которые проекты просят для компиляции.</summary>
    public static string Jdk(string version) => Path.Combine(Root, "jdk", version);

    private static readonly string[] Jdks = ["8", "11", "17", "21", "25", "26", "27"];

    public static string Home(string name) => Path.Combine(Root, "homes", name);

    /// <summary>Домашняя папка Gradle. Прокси зеркала и его удостоверяющий центр заданы здесь, поэтому сборки проектов не меняются.</summary>
    public static string PrepareHome(string name)
    {
        var home = Home(name);
        Directory.CreateDirectory(home);
        string[] settings =
        [
            "org.gradle.java.installations.auto-download=false",
            "org.gradle.java.installations.auto-detect=false",
            $"org.gradle.java.installations.paths={string.Join(',', Jdks.Select(Jdk))}",
            "systemProp.https.proxyHost=127.0.0.1",
            $"systemProp.https.proxyPort={Mirror.Port}",
            $"systemProp.javax.net.ssl.trustStore={Path.Combine(Root, "trust.p12")}",
            "systemProp.javax.net.ssl.trustStorePassword=changeit",
        ];
        Directory.CreateDirectory(Path.Combine(home, "testkit"));
        File.WriteAllLines(Path.Combine(home, "gradle.properties"), settings);
        File.WriteAllLines(Path.Combine(home, "testkit", "gradle.properties"), settings);
        return home;
    }

    /// <summary>
    /// Тесты плагинов запускают Gradle внутри себя, со своей домашней папкой: ей нужны те же настройки зеркала.
    /// Папка задана переменной окружения: свойство задачи вошло бы в ключ кэша, и тесты шли бы там, где у проекта готов ответ.
    /// </summary>
    public static (string Name, string Value) TestKit(string home) => ("JAVA_TOOL_OPTIONS", $"-Dorg.gradle.testkit.dir={Path.Combine(home, "testkit")}");

    /// <summary>То же и дорога через зеркало для программ, которые сборка запускает сама: javadoc читает чужие описания по сети.</summary>
    public static (string Name, string Value) Children(string home) => TestKit(home) is var kit
        ? (kit.Name, $"{kit.Value} -Dhttps.proxyHost=127.0.0.1 -Dhttps.proxyPort={Mirror.Port} -Djavax.net.ssl.trustStore={Path.Combine(Root, "trust.p12")} -Djavax.net.ssl.trustStorePassword=changeit") : default;

    /// <summary>Команда Gradle этого проекта с нашей задачей: разрешить и скачать всё, что проект может разрешить.</summary>
    public static Command Gradle(Subject subject, string worktree, string home, string[] extra, string task = "sfahResolve") => new(
        Path.Combine(Root, "gradle", $"gradle-{subject.Gradle}", "bin", "gradle"),
        ["--console=plain", "--no-scan", "-I", Host.At("gradle/restore/gradle/resolve.init.gradle"), subject.Cache ? "--configuration-cache" : "--no-configuration-cache", "--continue", "--warning-mode=summary", .. extra, task],
        worktree, [("GRADLE_USER_HOME", home), ("JAVA_HOME", Jdk("25")), ("SFAH_HOME", home + "-sfah"), TestKit(home)]);

    /// <summary>Код загрузчика: сверка доказывает что-то только о том, с которым шла.</summary>
    public static readonly string[] Loader = ["gradle/restore/hook", "src/maven"];

    /// <summary>Все заходы сверки шли с нынешним загрузчиком.</summary>
    public static bool IsOfThisLoader(System.Text.Json.Nodes.JsonObject passport) => passport["sessions"]!.AsArray().All(session =>
        Loader.All(name => (string?)session!["code"]?[name] == Host.Output("git", ["-C", Host.Root, "rev-parse", $"HEAD:{name}"]).Trim()));

    /// <summary>Останавливает демоны Gradle и Kotlin из этой лаборатории. Чужих не трогает.</summary>
    public static void KillDaemons()
    {
        foreach (var folder in Directory.GetDirectories("/proc").Where(d => int.TryParse(Path.GetFileName(d), out _)))
            try
            {
                var command = File.ReadAllText(Path.Combine(folder, "cmdline"));
                if (command.StartsWith(Root + "/", StringComparison.Ordinal) && (command.Contains("GradleDaemon", StringComparison.Ordinal) || command.Contains("KotlinCompileDaemon", StringComparison.Ordinal)))
                {
                    Probe.Run("kill", ["-9", Path.GetFileName(folder)]);
                    // Пока процесс жив, он дописывает в свои папки, и удалить их нельзя.
                    for (var i = 0; i < 500 && Directory.Exists(folder); i++)
                        Thread.Sleep(20);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Процесс уже завершился.
            }
    }

    public static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
    }
}

/// <summary>Зеркало из mirror.cs, запущенное этой программой.</summary>
internal sealed class Mirror : IDisposable
{
    public const int Port = 8400;
    private readonly HttpClient client = new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new($"http://localhost:{Port + 1}") };
    private readonly System.Diagnostics.Process process;

    /// <summary>Чего в зеркале нет, за тем оно идёт в интернет и записывает.</summary>
    public bool IsOnline { get; }

    /// <param name="lab">Папка выдуманных репозиториев для узлов *.lab.</param>
    public Mirror(bool isOffline, string? lab = null)
    {
        IsOnline = !isOffline;
        var tool = Path.Combine(Lab.Root, "tools", "mirror");
        Host.Run("dotnet", ["build", Host.At("gradle/restore/mirror.cs"), "-v:q", "-nologo", "-o", tool]);
        string[] arguments = ["--cache", Path.Combine(Lab.Root, "mirror"), "--port", $"{Port}", .. isOffline ? new[] { "--offline" } : [], .. lab is null ? [] : new[] { "--lab", lab }];
        process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(tool, "mirror"), arguments) { RedirectStandardOutput = true })!;
        if (process.StandardOutput.ReadLine() is null)
            throw new Refusal($"зеркало не запустилось: занят порт {Port}?");
        Trust();
    }

    /// <summary>Хранилище доверия для Java: обычные центры и центр зеркала.</summary>
    private static void Trust()
    {
        var store = Path.Combine(Lab.Root, "trust.p12");
        var authority = Path.Combine(Lab.Root, "mirror", $"authority-{Port}.pem");
        if (File.Exists(store) && File.GetLastWriteTimeUtc(store) >= File.GetLastWriteTimeUtc(authority))
            return;
        File.Delete(store);
        var tool = Path.Combine(Lab.Jdk("25"), "bin", "keytool");
        Probe.Run(tool, ["-importkeystore", "-srckeystore", Path.Combine(Lab.Jdk("25"), "lib", "security", "cacerts"), "-srcstorepass", "changeit", "-destkeystore", store, "-deststorepass", "changeit", "-deststoretype", "PKCS12"]).Require();
        Probe.Run(tool, ["-importcert", "-noprompt", "-alias", "sfah-mirror", "-file", authority, "-keystore", store, "-storepass", "changeit"]).Require();
    }

    public void Set(int mbit, int latency) => client.GetStringAsync($"/set?mbit={mbit}&latency={latency}").GetAwaiter().GetResult();

    private string[][] Read() => [.. client.GetStringAsync("/stats").GetAwaiter().GetResult().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t'))];

    /// <summary>Адреса файлов, тела которых ушли клиенту с прошлого вопроса.</summary>
    public string[] Loaded() => [.. Read().Where(l => l[2] != "0" && l[5] == "200").Select(l => l[0] + l[1])];

    /// <summary>Адреса всех запросов с прошлого вопроса, и безответных тоже.</summary>
    public HashSet<string> Asked() => [.. Read().Select(l => l[0] + l[1])];

    /// <summary>Запросы, о которых рассказал последний Stats.</summary>
    public string[][] Last { get; private set; } = [];

    /// <summary>Запросы с прошлого вопроса: число, байты и адреса, на которые зеркало не смогло ответить само: не ответило или ходило в интернет.</summary>
    public (int Requests, long Bytes, string[] Gaps) Stats()
    {
        var lines = Last = Read();
        return (lines.Length, lines.Sum(l => long.Parse(l[2], CultureInfo.InvariantCulture)), [.. lines.Where(l => l[5] == "502" || l[6] == "new").Select(l => l[0] + l[1]).Distinct()]);
    }

    public void Dispose()
    {
        client.GetStringAsync("/stop").GetAwaiter().GetResult();
        process.WaitForExit(5000);
        process.Dispose();
        client.Dispose();
    }
}
