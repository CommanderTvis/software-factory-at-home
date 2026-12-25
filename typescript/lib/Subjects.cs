// Проекты замера TypeScript: два worktree закреплённого коммита с пакетами, без скриптов установки. Список в typescript/subjects.json.
#:include ../../scripts/lib/Host.cs

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Правка: строка <c>insert</c> после строки <c>after</c>, вместо <c>{n}</c> число, своё у каждого запуска.</summary>
internal sealed record Edit(string File, string After, string Insert)
{
    public string Apply(string text, int number)
    {
        var lines = text.Split('\n').ToList();
        var at = lines.FindIndex(line => line.TrimEnd('\r') == After);
        if (at < 0 || lines.FindLastIndex(line => line.TrimEnd('\r') == After) != at)
            throw new Refusal($"{File}: строка для правки не найдена или их несколько: {After}");
        lines.Insert(at + 1, Insert.Replace("{n}", $"{number}"));
        return string.Join('\n', lines);
    }
}

internal sealed record Download(string Url, string Sha256, string To);

/// <param name="Type">Новый необязательный член интерфейса, на который ссылаются многие файлы: ошибок не добавляет.</param>
/// <param name="Breaking">Обязательный член там же, в том же файле: ломает другие файлы.</param>
internal sealed record Subject(string Url, string Tag, string Commit, string Size, string Directory, string Config, Edit Body, Edit Type, Edit Breaking, Download? Download = null)
{
    [JsonIgnore]
    public string Name { get; private set; } = "";

    /// <summary>Папка, из которой запускают проверку, в первом или втором worktree.</summary>
    public string At(int worktree) => Path.GetFullPath(Path.Combine(Work, "projects", $"{Name}-{worktree}", Directory));

    /// <summary>Клоны, пакеты и инструменты. Другое место задаёт SFAH_TYPESCRIPT_WORK.</summary>
    public static string Work { get; } = Environment.GetEnvironmentVariable("SFAH_TYPESCRIPT_WORK") is { Length: > 0 } work
        ? Path.GetFullPath(work)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "sfah-typescript");

    public static string Tools => Path.Combine(Work, "tools", "node_modules");

    public static Dictionary<string, Subject> All()
    {
        var all = JsonSerializer.Deserialize<Dictionary<string, Subject>>(File.ReadAllText(Host.At("typescript/subjects.json")), JsonSerializerOptions.Web)!;
        foreach (var (name, subject) in all)
            subject.Name = name;
        return all;
    }

    public static void InstallTools()
    {
        var target = Path.GetDirectoryName(Tools)!;
        System.IO.Directory.CreateDirectory(target);
        foreach (var file in new[] { "package.json", "package-lock.json" })
            File.Copy(Host.At($"typescript/tools/{file}"), Path.Combine(target, file), overwrite: true);
        Host.Run("npm", ["ci", "--ignore-scripts", "--no-audit", "--no-fund"], directory: target);
    }

    public void Prepare()
    {
        var clone = Path.Combine(Work, "projects", $"{Name}-1");
        var second = Path.Combine(Work, "projects", $"{Name}-2");
        if (!System.IO.Directory.Exists(clone))
            Host.Run("git", ["clone", "-q", "-c", "advice.detachedHead=false", "--depth", "1", "--branch", Tag, Url, clone]);
        if (!System.IO.Directory.Exists(second))
            Host.Run("git", ["-C", clone, "worktree", "add", "-q", "--detach", second]);
        foreach (var worktree in new[] { clone, second })
        {
            var head = Host.Output("git", "-C", worktree, "rev-parse", "HEAD").Trim();
            if (head != Commit)
                throw new Refusal($"{worktree}: коммит {head}, а закреплён {Commit}");
            Host.Run("git", ["-C", worktree, "checkout", "-q", "--", "."]);
            Host.Run("node", [Path.Combine(Tools, "pnpm", "bin", "pnpm.mjs"), "install", "--frozen-lockfile", "--ignore-scripts", "--silent", "--store-dir", Path.Combine(Work, "store")],
                [("pnpm_config_pm_on_fail", "ignore")], worktree);
            if (Download is { } download)
                Fetch(download, Path.Combine(worktree, download.To));
        }
    }

    private static void Fetch(Download download, string target)
    {
        if (!File.Exists(target))
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            Host.Run("curl", ["-fsSL", "--retry", "3", "-o", target, download.Url]);
        }
        if (Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(target))) != download.Sha256)
            throw new Refusal($"{target}: сумма не та");
    }
}
