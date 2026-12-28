// Закреплённые версии (pins.json), рабочая папка и измеряемые проекты (projects.json) для программ gradle/native.
#:include ../../../scripts/lib/Host.cs

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class Pins
{
    public static JsonNode All { get; } = JsonNode.Parse(File.ReadAllText(Host.At("gradle/native/pins.json")))!;

    /// <summary>Клоны, кэши, JDK и собранное. Другое место задаёт SFAH_NATIVE_GRADLE_WORK.</summary>
    public static string Work { get; } = Environment.GetEnvironmentVariable("SFAH_NATIVE_GRADLE_WORK") is { Length: > 0 } work
        ? Path.GetFullPath(work)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "sfah-native-gradle");

    public static string GradleVersion => (string)All["gradle"]!["version"]!;

    /// <summary>Стоковый Gradle из закреплённого архива.</summary>
    public static string Gradle => Unpacked("gradle", "bin", $"gradle-{GradleVersion}");

    /// <summary>Исходники той же версии.</summary>
    public static string GradleSources => Path.Combine(Unpacked("gradle", "src", "src"), $"gradle-{GradleVersion}");

    /// <summary>JDK, которым собирается GraalVM из форка.</summary>
    public static string LabsJdk => Path.Combine(Unpacked("labsjdk", null, "jdk"), (string)All["labsjdk"]!["name"]!);

    private static readonly Dictionary<string, string> jdks = [];

    /// <summary>Папка закреплённого JDK этой главной версии. Ставит mise, который сверяет сумму архива.</summary>
    public static string Jdk(string major)
    {
        if (jdks.TryGetValue(major, out var known))
            return known;
        var name = (string?)All["jdks"]![major] ?? throw new Refusal($"JDK {major} не закреплён в pins.json");
        Host.Run(Host.At("scripts/mise"), ["install", "-q", $"java@{name}"]);
        return jdks[major] = Host.Output(Host.At("scripts/mise"), "where", $"java@{name}").Trim();
    }

    /// <summary>Скачивает архив, сверяет сумму и распаковывает его в рабочую папку, если там его ещё нет.</summary>
    private static string Unpacked(string name, string? part, string folder)
    {
        var target = Path.Combine(Work, folder);
        // Папка с архивом может называться так же, как корень внутри него.
        var inside = folder.StartsWith("gradle-", StringComparison.Ordinal) ? Work : target;
        if (Directory.Exists(target))
            return target;
        var pin = part is null ? All[name]! : All[name]![part]!;
        var url = (string)pin["url"]!;
        var archive = Path.Combine(Directory.CreateDirectory(Path.Combine(Work, "dl")).FullName, Uri.UnescapeDataString(Path.GetFileName(new Uri(url).AbsolutePath)));
        if (!File.Exists(archive))
        {
            Host.Run("curl", ["-fsSL", "--retry", "3", "-o", archive + ".part", url]);
            File.Move(archive + ".part", archive);
        }
        using (var stream = File.OpenRead(archive))
            if (Convert.ToHexStringLower(SHA256.HashData(stream)) is var sum && sum != (string)pin["sha256"]!)
                throw new Refusal($"{archive}: сумма {sum}, а закреплена {pin["sha256"]}");
        Directory.CreateDirectory(inside);
        if (archive.EndsWith(".zip", StringComparison.Ordinal))
            Host.Run("unzip", ["-q", archive, "-d", inside]);
        else
            Host.Run("tar", ["xzf", archive, "-C", inside]);
        return target;
    }
}

/// <summary>Измеряемый проект: worktree закреплённого коммита или пример из репозитория, и правка одной строки.</summary>
internal sealed class Project
{
    public required string Name { get; init; }
    public required string Title { get; init; }
    public string? Url { get; init; }
    public string? Commit { get; init; }
    public string? Sample { get; init; }
    public required string[] Tasks { get; init; }
    public string? File { get; init; }
    public string? Line { get; init; }
    public string? Body { get; init; }

    /// <summary>Сборка вместе с упаковкой. Исключённые задачи — те же, что у обычной сборки проекта: им нужна сеть.</summary>
    public string[] Assemble => Tasks.SkipWhile(t => t != "-x").Prepend("assemble").ToArray();

    public string Source => Url is null ? Sample! : $"{Url}@{Commit}";

    public static Dictionary<string, Project> All()
    {
        var own = JsonNode.Parse(System.IO.File.ReadAllText(Host.At("gradle/native/projects.json")))!.AsObject();
        var kotlin = JsonNode.Parse(System.IO.File.ReadAllText(Host.At("kotlin/subjects.json")))!.AsObject();
        return own.ToDictionary(p => p.Key, p =>
        {
            // Проекты Kotlin закреплены в kotlin/subjects.json, второго списка нет.
            var node = (string?)p.Value!["subject"] is { } subject ? kotlin[subject]! : p.Value;
            return new Project
            {
                Name = p.Key, Title = (string)node["title"]!, Url = (string?)node["url"], Commit = (string?)node["commit"], Sample = (string?)node["sample"],
                Tasks = node["tasks"]!.Deserialize<string[]>()!, File = (string?)node["file"], Line = (string?)node["line"], Body = (string?)node["body"],
            };
        });
    }

    public string At(int worktree) => Path.Combine(Pins.Work, "projects", $"{Name}-{worktree}");

    public void Prepare(int worktrees)
    {
        var first = At(1);
        if (!Directory.Exists(first))
        {
            Host.Run("git", ["init", "-q", first]);
            if (Url is not null)
            {
                Host.Run("git", ["-C", first, "remote", "add", "origin", Url]);
                Host.Run("git", ["-C", first, "fetch", "-q", "--depth", "1", "origin", Commit!]);
                Host.Run("git", ["-C", first, "-c", "advice.detachedHead=false", "checkout", "-q", Commit!]);
            }
            else
            {
                Host.Copy(Host.At(Sample!), first);
                Host.Run("git", ["-C", first, "add", "."]);
                Host.Run("git", ["-C", first, "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "commit", "-q", "-m", "sample"]);
            }
        }
        for (var i = 1; i <= worktrees; i++)
        {
            if (!Directory.Exists(At(i)))
                Host.Run("git", ["-C", first, "worktree", "add", "-q", "--detach", At(i), "HEAD"]);
            Host.Run("git", ["-C", At(i), "-c", "advice.detachedHead=false", "checkout", "-q", "-f", "--detach", Host.Output("git", "-C", first, "rev-parse", "HEAD").Trim()]);
            Clean(i);
        }
        if (Commit is not null && Host.Output("git", "-C", first, "rev-parse", "HEAD").Trim() is var head && head != Commit)
            throw new Refusal($"{first}: коммит {head}, а закреплён {Commit}");
    }

    /// <summary>Как сразу после git worktree add: ни правок, ни результатов сборки.</summary>
    public void Clean(int worktree)
    {
        Host.Run("git", ["-C", At(worktree), "checkout", "-q", "--", "."]);
        Host.Run("git", ["-C", At(worktree), "clean", "-xffdq"]);
    }

    /// <summary>Удаляет результаты сборки, но не её состояние в .gradle.</summary>
    public void DeleteOutputs(int worktree) => Host.Run("git", ["-C", At(worktree), "clean", "-xffdq", "-e", ".gradle"]);

    /// <summary>Другая ветка с тем же содержимым: свой коммит, те же файлы.</summary>
    public void OtherBranch(int worktree) => Host.Run("git", ["-C", At(worktree), "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "commit", "-q", "--allow-empty", "-m", "same content"]);

    /// <summary>Одна изменённая строка, своя у каждого номера.</summary>
    public void Edit(int worktree, int number)
    {
        var original = Host.Output("git", "-C", At(worktree), "show", $"HEAD:{File}");
        if (original.Split(Line + "\n").Length != 2)
            throw new Refusal($"{File}: строка для правки должна быть ровно одна: {Line}");
        System.IO.File.WriteAllText(Path.Combine(At(worktree), File!), original.Replace(Line + "\n", Body!.Replace("{n}", $"{number}") + "\n"));
    }
}
