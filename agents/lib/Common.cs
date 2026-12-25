// Общее для программ исследования: пути, запуск процессов, таблицы, список задач.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <param name="Agents">Файл с указаниями для агентов в самом репозитории.</param>
/// <param name="Product">Расширения файлов продукта.</param>
/// <param name="Build">Команды, которыми проверяется, что исходное состояние собирается.</param>
internal sealed record Repo(string Name, string Url, string Language, string[] Product, string[][] Build)
{
    public string Folder => Name[(Name.IndexOf('/') + 1)..];
}

internal sealed record StudyTask(string Id, string Role, string Repo, string Commit, string Parent, string Text);

internal static class Study
{
    public const string Seed = "software-factory-at-home-2026-12-25";
    public const string Since = "2026-09-25T00:00:00Z";
    public const string Until = "2026-12-25T23:59:59Z";
    public const string Model = "claude-opus-5-6";
    public const string Effort = "medium";

    public static readonly Repo[] Repos =
    [
        new("quartznet/quartznet", "https://github.com/quartznet/quartznet", "C#", [".cs"], [["dotnet", "build", "Quartz.slnx"]]),
        new("jellyfin/jellyfin", "https://github.com/jellyfin/jellyfin", "C#", [".cs"], [["dotnet", "build"]]),
        new("spectreconsole/spectre.console", "https://github.com/spectreconsole/spectre.console", "C#", [".cs"], [["dotnet", "build", "src/Spectre.Console.slnx"]]),
        new("honojs/hono", "https://github.com/honojs/hono", "TypeScript", [".ts", ".tsx"], [["pnpm", "install", "--frozen-lockfile"], ["pnpm", "run", "build"]]),
        new("trpc/trpc", "https://github.com/trpc/trpc", "TypeScript", [".ts", ".tsx"], [["pnpm", "install", "--frozen-lockfile"], ["pnpm", "run", "build"]]),
    ];

    public static string Folder { get; } = Path.GetFullPath("..", Path.GetDirectoryName(Here())!);
    /// <summary>Рабочая папка вне репозитория: зеркала, клоны, сырые журналы. В git не попадает.</summary>
    public static string Work { get; } = Environment.GetEnvironmentVariable("AGENT_STUDY_WORK") ?? "/srv/ws";
    public static string Mirrors => Path.Combine(Work, "mirrors");
    public static string Raw => Path.Combine(Work, "raw");
    public static string Dist => Path.GetFullPath("../artifacts", Folder);

    /// <summary>Папка сеанса на диске. Имя ничего не говорит агенту: ни номера задачи, ни группы.</summary>
    public static string Place(string session) => Path.Combine(Work, "s", Code(session));
    public static string Code(string session) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Seed + session)))[..6];

    private static string Here([CallerFilePath] string path = "") => path;

    public static Repo RepoOf(string name) => Repos.Single(r => r.Name == name);
    public static string Mirror(Repo repo) => Path.Combine(Mirrors, repo.Folder + ".git");

    public static StudyTask[] Tasks() => [.. JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "tasks/tasks.json")))!["tasks"]!.AsArray().Select(t =>
        new StudyTask((string)t!["id"]!, (string)t["role"]!, (string)t["repo"]!, (string)t["commit"]!, (string)t["parent"]!,
            File.ReadAllText(Path.Combine(Folder, "tasks/text", (string)t["id"]! + ".txt"))))];

    /// <summary>Чистый клон состояния до коммита: история до родителя, без remote.</summary>
    public static void Clone(Repo repo, string commit, string target)
    {
        if (Directory.Exists(target))
            Directory.Delete(target, true);
        Directory.CreateDirectory(target);
        Shell.Git(target, "init", "-q", "-b", "main");
        Shell.Git(target, "fetch", "-q", "--depth", "50", "file://" + Mirror(repo), commit);
        Shell.Git(target, "checkout", "-q", "-B", "main", "FETCH_HEAD");
        File.Delete(Path.Combine(target, ".git/FETCH_HEAD"));
    }

    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}

internal static class Shell
{
    public static (int Code, string Text) Try(string folder, string program, IEnumerable<string> arguments, IDictionary<string, string>? env = null, bool errors = false)
    {
        var start = new ProcessStartInfo(program, arguments) { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (name, value) in env ?? new Dictionary<string, string>())
            start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, errors ? text + stderr.Result : text);
    }

    public static string Git(string folder, params string[] arguments)
    {
        var (code, text) = Try(folder, "git", arguments, errors: false);
        return code == 0 ? text : throw new InvalidOperationException($"git {string.Join(' ', arguments)}: код {code}");
    }
}

/// <summary>Таблица с табуляцией: первая строка с именами столбцов.</summary>
internal static class Table
{
    public static void Write(string path, string[] columns, IEnumerable<object?[]> rows)
    {
        var text = new StringBuilder().AppendJoin('\t', columns).Append('\n');
        foreach (var row in rows)
            text.AppendJoin('\t', row.Select(Cell)).Append('\n');
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text.ToString());
    }

    public static List<Dictionary<string, string>> Read(string path)
    {
        var lines = File.ReadAllLines(path);
        var columns = lines[0].Split('\t');
        return [.. lines.Skip(1).Select(line => line.Split('\t')).Select(cells => columns.Zip(cells).ToDictionary(p => p.First, p => p.Second))];
    }

    private static string Cell(object? value) => value switch
    {
        null => "",
        double number => number.ToString("0.###", CultureInfo.InvariantCulture),
        bool flag => flag ? "yes" : "no",
        IFormattable other => other.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()!.Replace('\t', ' ').Replace("\r", "").Replace('\n', ' '),
    };
}
