// Проекты замера Kotlin: worktree закреплённого коммита и правки в них. Список в kotlin/subjects.json.
#:include ../../scripts/lib/Host.cs

using System.Text.Json;
using System.Text.Json.Serialization;

/// <param name="Jdk">JDK, которым компилирует сам проект. Ставит mise.</param>
/// <param name="Tasks">Задачи Gradle: всё компилируемое, кроме тестов.</param>
/// <param name="Line">Строка, которую правки <c>body</c>, <c>api</c>, <c>error</c> и <c>break</c> заменяют. После break не компилируются другие файлы. {n} — число, своё у каждого запуска.</param>
internal sealed record Subject(string Title, string Url, string Commit, string Jdk, string[] Tasks, string File, string Line, string Body, string Api, string Error, string Break)
{
    /// <summary>JDK, на котором работает сам Gradle.</summary>
    public const string GradleJdk = "temurin-25.0.5.1+2.0.LTS";

    /// <summary>Параметры Gradle из <see cref="Tasks"/> без самих задач: с ними же прототип спрашивает у Gradle план.</summary>
    [JsonIgnore]
    public string[] Flags => [.. Tasks.SkipWhile(t => !t.StartsWith('-'))];

    [JsonIgnore]
    public string Name { get; private set; } = "";

    /// <summary>Клоны, кэши Gradle и собранное. Другое место задаёт SFAH_KOTLIN_WORK.</summary>
    public static string Work { get; } = Environment.GetEnvironmentVariable("SFAH_KOTLIN_WORK") is { Length: > 0 } work
        ? Path.GetFullPath(work)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "sfah-kotlin");

    public static Dictionary<string, Subject> All()
    {
        var all = JsonSerializer.Deserialize<Dictionary<string, Subject>>(System.IO.File.ReadAllText(Host.At("kotlin/subjects.json")), JsonSerializerOptions.Web)!;
        foreach (var (name, subject) in all)
            subject.Name = name;
        return all;
    }

    private static readonly Dictionary<string, string> jdks = [];

    /// <summary>Папка закреплённого JDK. Нет его — ставит mise, который сверяет сумму архива.</summary>
    public static string Java(string version)
    {
        if (jdks.TryGetValue(version, out var known))
            return known;
        var mise = Host.At("scripts/mise");
        Host.Run(mise, ["install", "-q", $"java@{version}"]);
        return jdks[version] = Host.Output(mise, "where", $"java@{version}").Trim();
    }

    public string At(int worktree) => Path.Combine(Work, "projects", $"{Name}-{worktree}");

    /// <summary>Клон закреплённого коммита и его worktree, всё в исходном виде.</summary>
    public void Prepare(int worktrees)
    {
        var clone = At(1);
        if (!Directory.Exists(clone))
        {
            Host.Run("git", ["init", "-q", clone]);
            Host.Run("git", ["-C", clone, "remote", "add", "origin", Url]);
            Host.Run("git", ["-C", clone, "fetch", "-q", "--depth", "1", "origin", Commit]);
            Host.Run("git", ["-C", clone, "-c", "advice.detachedHead=false", "checkout", "-q", Commit]);
        }
        for (var i = 1; i <= worktrees; i++)
        {
            if (!Directory.Exists(At(i)))
                Host.Run("git", ["-C", clone, "worktree", "add", "-q", "--detach", At(i), Commit]);
            Clean(i);
            if (Host.Output("git", "-C", At(i), "rev-parse", "HEAD").Trim() is var head && head != Commit)
                throw new Refusal($"{At(i)}: коммит {head}, а закреплён {Commit}");
        }
    }

    /// <summary>Как сразу после git worktree add: ни правок, ни результатов сборки.</summary>
    public void Clean(int worktree)
    {
        Host.Run("git", ["-C", At(worktree), "checkout", "-q", "--", "."]);
        Host.Run("git", ["-C", At(worktree), "clean", "-xffdq"]);
    }

    /// <param name="kind">body, api, error, break или пусто: исходный файл.</param>
    public void Edit(int worktree, string kind, int number)
    {
        var path = Path.Combine(At(worktree), File);
        var original = Host.Output("git", "-C", At(worktree), "show", $"HEAD:{File}");
        if (original.Split(Line + "\n").Length != 2)
            throw new Refusal($"{File}: строка для правки должна быть ровно одна: {Line}");
        var replacement = kind switch { "body" => Body, "api" => Api, "error" => Error, "break" => Break, "" => Line, _ => throw new Refusal($"нет правки {kind}") };
        System.IO.File.WriteAllText(path, original.Replace(Line + "\n", replacement.Replace("{n}", $"{number}") + "\n"));
    }
}
