// Открытые репозитории исследования: закреплённый коммит, решение и SDK.
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed record Source(string Name, string Repository, string Commit, string Solution, string Sdk)
{
    public string Folder => Host.At($"artifacts/study/src/{Name}");
    public string Target => Path.Combine(Folder, Solution);

    public static Source[] All { get; } = Load("engine/study/repositories.txt");

    public static Source[] Load(string path) =>
        [.. File.ReadLines(Path.GetFullPath(path, Host.Root)).Select(line => line.Trim()).Where(line => line.Length > 0 && line[0] != '#').Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Select(p => new Source(p[0], p[1], p[2], p[3], p[4]))];

    public static Source[] Pick(IReadOnlyList<string> names, string? list = null)
    {
        var all = list is null ? All : Load(list);
        return names.Count == 0 ? all : [.. names.Select(name => all.FirstOrDefault(source => source.Name == name) ?? throw new Refusal($"нет репозитория {name}"))];
    }

    /// <summary>Исходники нужного коммита. Папка с результатами прошлых сборок остаётся.</summary>
    public void Fetch()
    {
        if (!Directory.Exists(Path.Combine(Folder, ".git")))
        {
            Directory.CreateDirectory(Folder);
            Host.Run("git", ["init", "-q", Folder]);
        }
        if (Shell.Capture("git", ["-C", Folder, "rev-parse", "HEAD"]).Output.Trim() != Commit)
        {
            Host.Run("git", ["-C", Folder, "fetch", "-q", "--depth", "1", $"https://github.com/{Repository}", Commit]);
            Host.Run("git", ["-C", Folder, "checkout", "-q", "--force", "FETCH_HEAD"]);
        }
        // Версию из истории git считает Nerdbank.GitVersioning, и без истории он отказывается.
        if (File.Exists(Path.Combine(Folder, "version.json")) && File.Exists(Path.Combine(Folder, ".git/shallow")))
            Host.Run("git", ["-C", Folder, "fetch", "-q", "--unshallow", $"https://github.com/{Repository}", Commit]);
        if (File.Exists(Path.Combine(Folder, ".gitmodules")))
            Host.Run("git", ["-C", Folder, "submodule", "update", "-q", "--init", "--depth", "1"]);
        Pin();
    }

    // global.json может лежать и рядом с решением, и действует ближайший.
    private void Pin()
    {
        for (var directory = Path.GetDirectoryName(Target)!; directory.Length >= Folder.Length; directory = Path.GetDirectoryName(directory)!)
        {
            var path = Path.Combine(directory, "global.json");
            if (!File.Exists(path) && directory != Folder)
                continue;
            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            var json = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path), documentOptions: options)!.AsObject() : [];
            json["sdk"] = new JsonObject { ["version"] = Sdk, ["rollForward"] = "disable" };
            File.WriteAllText(path, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return;
        }
    }
}
