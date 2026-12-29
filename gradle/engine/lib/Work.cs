// Закреплённые версии (pins.json), рабочая папка и измеряемые проекты (projects.json) для программ gradle/engine.
#:include ../../../scripts/lib/Host.cs

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class Pins
{
    public static JsonNode All { get; } = JsonNode.Parse(File.ReadAllText(Host.At("gradle/engine/pins.json")))!;

    /// <summary>Клоны, кэши и собранное. Другое место задаёт SFAH_GRADLE_WORK.</summary>
    public static string Work { get; } = Environment.GetEnvironmentVariable("SFAH_GRADLE_WORK") is { Length: > 0 } work
        ? Path.GetFullPath(work)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "sfah-gradle");

    /// <summary>Версия, для которой патч ведётся первым; остальные перечислены в patches/gradle/versions.json.</summary>
    public static string Primary => (string)All["gradle"]!["version"]!;

    private static readonly string? asked = Environment.GetEnvironmentVariable("SFAH_GRADLE_VERSION") is { Length: > 0 } version ? version : null;

    /// <summary>С какой версией работает программа. Другую поддержанную задаёт SFAH_GRADLE_VERSION.</summary>
    public static string GradleVersion { get; private set; } = asked ?? Primary;

    /// <summary>Дальше работать с версией, которую закрепил проект. SFAH_GRADLE_VERSION важнее.</summary>
    public static void Use(string? pinned) => GradleVersion = asked ?? pinned ?? Primary;

    /// <summary>Главная версия JDK для проектов, которые своей не называют: новейшая LTS, на которой этот Gradle сам запускается.</summary>
    public static string DefaultJdk => (string?)Versions[GradleVersion]?["jdk"] ?? "25";

    /// <summary>Что поставить перед командой в паспорте, чтобы повторить её с той же версией.</summary>
    public static string Command => (GradleVersion == Primary ? "" : $"SFAH_GRADLE_VERSION={GradleVersion} ") + (other is null ? "" : $"SFAH_GRADLE_ENGINE={Path.GetFileName(other)} ");

    /// <summary>Другая установка вместо собранной `mise run gradle:build`, например с образом GraalVM. Задаёт SFAH_GRADLE_ENGINE.</summary>
    private static readonly string? other = Environment.GetEnvironmentVariable("SFAH_GRADLE_ENGINE") is { Length: > 0 } home ? Path.GetFullPath(home) : null;

    /// <summary>Собранный движок этой версии: `mise run gradle:build`.</summary>
    public static string Engine => other ?? EngineFor(GradleVersion);

    public static string EngineFor(string version) => Path.Combine(Work, version == Primary ? "engine" : $"engine-{version}");

    /// <summary>Поддержанные версии: серия, чей патч подходит, и сумма стокового архива bin.</summary>
    public static JsonObject Versions { get; } = JsonNode.Parse(File.ReadAllText(Host.At("gradle/engine/patches/gradle/versions.json")))!.AsObject();

    /// <summary>Стоковый Gradle из закреплённого архива.</summary>
    public static string Gradle => Unpacked(GradleVersion, "bin", Work);

    /// <summary>Исходники той же версии.</summary>
    public static string GradleSources => Unpacked(GradleVersion, "src", Path.Combine(Work, "src"));

    /// <summary>Стоковый Gradle указанной версии.</summary>
    public static string GradleFor(string version) => Unpacked(version, "bin", Work);

    /// <summary>Исходники указанной версии.</summary>
    public static string GradleSourcesFor(string version) => Unpacked(version, "src", Path.Combine(Work, "src"));

    private static readonly Dictionary<string, string> jdks = [];

    /// <summary>Папка закреплённого JDK этой главной версии. Ставит mise, который сверяет сумму архива.</summary>
    public static string Jdk(string major)
    {
        if (jdks.TryGetValue(major, out var known))
            return known;
        var name = (string?)All["jdks"]![major] ?? throw new Refusal($"JDK {major} не закреплён в pins.json");
        var mise = Host.At("scripts/mise");
        try
        {
            if (Host.Output(mise, "where", $"java@{name}").Trim() is { Length: > 0 } existing && Directory.Exists(existing))
                return jdks[major] = existing;
        }
        catch (Refusal)
        {
        }
        Host.Run(mise, ["install", "-q", $"java@{name}"]);
        return jdks[major] = Host.Output(mise, "where", $"java@{name}").Trim();
    }

    /// <summary>Скачивает архив, сверяет сумму и распаковывает его, если его там ещё нет.</summary>
    private static string Unpacked(string version, string part, string into)
    {
        var target = Path.Combine(into, $"gradle-{version}");
        if (Directory.Exists(target))
            return target;
        var pinned = version == Primary ? All["gradle"]![part] : null;
        var url = (string?)pinned?["url"] ?? $"https://services.gradle.org/distributions/gradle-{version}-{part}.zip";
        var expected = (string?)pinned?["sha256"] ?? (string?)Versions[version]?[part];
        var dl = Directory.CreateDirectory(Path.Combine(Work, "dl")).FullName;
        var archive = Path.Combine(dl, Path.GetFileName(url));
        if (!File.Exists(archive))
        {
            Host.Run("curl", ["-fsSL", "--retry", "3", "-o", archive + ".part", url]);
            File.Move(archive + ".part", archive);
        }
        if (expected is null)
        {
            var sumFile = archive + ".sha256";
            if (!File.Exists(sumFile))
            {
                Host.Run("curl", ["-fsSL", "--retry", "3", "-o", sumFile + ".part", url + ".sha256"]);
                File.Move(sumFile + ".part", sumFile);
            }
            expected = File.ReadAllText(sumFile).Trim().ToLowerInvariant();
        }
        using (var stream = File.OpenRead(archive))
            if (Convert.ToHexStringLower(SHA256.HashData(stream)) is var sum && sum != expected)
                throw new Refusal($"{archive}: сумма {sum}, а ожидалась {expected}");
        Host.Run("unzip", ["-q", archive, "-d", Directory.CreateDirectory(into).FullName]);
        return target;
    }
}

/// <summary>Проект в нескольких worktree одного закреплённого коммита и правка одной строки в нём.</summary>
internal sealed class Project
{
    public required string Name { get; init; }
    public required string Title { get; init; }
    public required string Kind { get; init; }
    public required string Url { get; init; }
    public required string Commit { get; init; }
    public required string Jdk { get; init; }
    public string[] Tasks { get; init; } = [];
    public string File { get; init; } = "";
    public string Line { get; init; } = "";
    public string Body { get; init; } = "";

    /// <summary>false у проекта, который сам его выключил: его плагины с ним не работают.</summary>
    public bool ConfigurationCache { get; init; } = true;

    /// <summary>Задачи полной сборки. Есть только у проектов, на которых меряется она, а не шаг агента.</summary>
    public string[] CleanTasks { get; init; } = [];

    /// <summary>Задачи полного попадания: сборка, которая на машине уже была. Есть только у проектов, на которых меряется оно.</summary>
    public string[] HitTasks { get; init; } = [];

    /// <summary>true: сборки идут с сетью. Так у проекта, чьи снимки зависимостей стареют сразу и спрашиваются у репозитория каждой сборкой.</summary>
    public bool Online { get; init; }

    public string Source => $"{Url}@{Commit}";

    /// <param name="file">Список проектов: свой у замеров gradle/engine/kotlin.</param>
    public static Project[] All(string file = "gradle/engine/projects.json")
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return [.. JsonNode.Parse(System.IO.File.ReadAllText(Host.At(file)))!.AsObject().Select(p =>
        {
            var node = p.Value!.DeepClone().AsObject();
            node["name"] = p.Key;
            return node.Deserialize<Project>(options)!;
        })];
    }

    public string At(int worktree) => Path.Combine(Pins.Work, "projects", $"{Name}-{worktree}");

    public void Prepare(int worktrees)
    {
        var first = At(1);
        if (!Directory.Exists(first))
        {
            Host.Run("git", ["init", "-q", first]);
            Host.Run("git", ["-C", first, "remote", "add", "origin", Url]);
            Host.Run("git", ["-C", first, "fetch", "-q", "--depth", "1", "origin", Commit]);
            Host.Run("git", ["-C", first, "-c", "advice.detachedHead=false", "checkout", "-q", Commit]);
        }
        if (Host.Output("git", "-C", first, "rev-parse", "HEAD").Trim() is var head && head != Commit)
            throw new Refusal($"{first}: коммит {head}, а закреплён {Commit}");
        for (var i = 2; i <= worktrees; i++)
            if (!Directory.Exists(At(i)))
                Host.Run("git", ["-C", first, "worktree", "add", "-q", "--detach", At(i), "HEAD"]);
    }

    /// <summary>Как сразу после git worktree add: ни правок, ни результатов сборки.</summary>
    public void Clean(int worktree)
    {
        Host.Run("git", ["-C", At(worktree), "checkout", "-q", "--", "."]);
        Host.Run("git", ["-C", At(worktree), "clean", "-xffdq"]);
    }

    /// <summary>Удаляет папки build, как clean, но оставляет .gradle: там история сборок.</summary>
    public void DeleteOutputs(int worktree)
    {
        var ignored = Host.Output("git", "-C", At(worktree), "ls-files", "--others", "--ignored", "--exclude-standard", "--directory").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var folder in ignored.Where(path => path.EndsWith("/build/", StringComparison.Ordinal) || path == "build/"))
            Host.Delete(Path.Combine(At(worktree), folder));
    }

    /// <summary>Одна изменённая строка, своя у каждого номера.</summary>
    public void Edit(int worktree, int number)
    {
        var original = Host.Output("git", "-C", At(worktree), "show", $"HEAD:{File}");
        if (original.Split(Line + "\n").Length != 2)
            throw new Refusal($"{File}: строка для правки должна быть ровно одна: {Line}");
        System.IO.File.WriteAllText(Path.Combine(At(worktree), File), original.Replace(Line + "\n", Body.Replace("{n}", $"{number}") + "\n"));
    }
}
