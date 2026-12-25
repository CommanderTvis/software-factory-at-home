#!/usr/bin/env dotnet
// Список кандидатов и жеребьёвка задач по правилам из RULES.md.
//
//   dotnet run --file agents/draw.cs                 зеркала, candidates.tsv и порядок в каждом репозитории
//   dotnet run --file agents/draw.cs -- show N       сообщения первых N коммитов каждого репозитория, по ним пишутся tasks/text
//   dotnet run --file agents/draw.cs -- tasks        tasks.json по порядку жеребьёвки, заменам из tasks/replaced.tsv и текстам, с проверкой текстов
//   dotnet run --file agents/draw.cs -- buildable    собрать исходное состояние каждой задачи
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Common.cs

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

var tasksFolder = Path.Combine(Study.Folder, "tasks");
return Provenance.Run(() =>
{
    switch (args.FirstOrDefault())
    {
        case null: Candidates(); break;
        case "show": Show(int.Parse(args[1])); break;
        case "tasks": Tasks(); break;
        case "buildable": Buildable(args.Skip(1).ToArray()); break;
        default: throw new Refusal("нужно: без параметров, show N, tasks или buildable");
    }
});

void Candidates()
{
    Directory.CreateDirectory(Study.Mirrors);
    Parallel.ForEach(Study.Repos, repo =>
    {
        if (Directory.Exists(Study.Mirror(repo)))
            return;
        Shell.Git("/", "clone", "-q", "--bare", "--shallow-since=2026-06-01", repo.Url, Study.Mirror(repo));
        Shell.Git(Study.Mirror(repo), "config", "uploadpack.allowAnySHA1InWant", "true");
    });
    var rows = new List<object?[]>();
    foreach (var repo in Study.Repos)
    {
        var mirror = Study.Mirror(repo);
        var found = new List<(string Commit, string Date, int Files, int Product, int Length, string Title)>();
        foreach (var commit in Shell.Git(mirror, "log", "--first-parent", "--no-merges", "--since=" + Study.Since, "--until=" + Study.Until, "--format=%H").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var head = Shell.Git(mirror, "log", "-1", "--format=%an%n%cs%n%s", commit).Split('\n');
            if (head[0].Contains("[bot]") || Regex.IsMatch(head[2], "^(Bump|Revert|Update dependenc)", RegexOptions.IgnoreCase))
                continue;
            var files = Shell.Git(mirror, "diff-tree", "--no-commit-id", "--name-only", "-r", commit).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var product = files.Count(f => repo.Product.Contains(Path.GetExtension(f)) && !Outside().IsMatch(f));
            var length = Message.Clean(Shell.Git(mirror, "log", "-1", "--format=%B", commit)).Length;
            if (files.Length is >= 1 and <= 15 && product > 0 && length >= 60)
                found.Add((commit, head[1], files.Length, product, length, head[2]));
        }
        // Порядок задаёт хеш от зерна и коммита: он один на любой машине и в любой версии .NET.
        var order = 0;
        foreach (var c in found.OrderBy(c => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Study.Seed + c.Commit)))))
            rows.Add([repo.Name, ++order, c.Commit, c.Date, c.Files, c.Product, c.Length, c.Title]);
        Console.WriteLine($"{repo.Name}: {order} кандидатов");
    }
    Table.Write(Path.Combine(tasksFolder, "candidates.tsv"), ["repo", "order", "commit", "date", "files", "product_files", "message_length", "title"], rows);
}

void Show(int count)
{
    foreach (var row in Table.Read(Path.Combine(tasksFolder, "candidates.tsv")).Where(r => int.Parse(r["order"]) <= count))
        Console.WriteLine($"######## {row["repo"]} {row["order"]} {row["commit"][..10]}\n{Shell.Git(Study.Mirror(Study.RepoOf(row["repo"])), "log", "-1", "--format=%B", row["commit"])}");
}

void Tasks()
{
    var replacedPath = Path.Combine(tasksFolder, "replaced.tsv");
    var replaced = File.Exists(replacedPath) ? Table.Read(replacedPath).Select(r => r["commit"]).ToHashSet() : [];
    var drawn = Table.Read(Path.Combine(tasksFolder, "candidates.tsv")).GroupBy(r => r["repo"]).ToDictionary(g => g.Key, g => g.OrderBy(r => int.Parse(r["order"])).ToList());
    var chosen = new List<(string Role, string Repo)> { ("pilot", Study.Repos[0].Name), ("pilot", Study.Repos[1].Name) };
    chosen.AddRange(Enumerable.Range(0, 20).Select(i => ("counted", Study.Repos[i % 3].Name)));
    chosen.AddRange(Enumerable.Range(0, 8).Select(i => ("control", Study.Repos[3 + i % 2].Name)));
    // Замена берёт следующий ещё не вытянутый коммит репозитория, остальные задачи остаются на своих местах.
    var queues = drawn.ToDictionary(p => p.Key, p =>
    {
        var places = chosen.Count(c => c.Repo == p.Key);
        var spare = new Queue<Dictionary<string, string>>(p.Value.Skip(places).Where(r => !replaced.Contains(r["commit"])));
        return new Queue<Dictionary<string, string>>(p.Value.Take(places).Select(r => replaced.Contains(r["commit"]) ? spare.Dequeue() : r));
    });
    var numbers = new Dictionary<string, int>();
    var array = new JsonArray();
    var missing = new List<string>();
    foreach (var (role, name) in chosen)
    {
        var row = queues[name].Dequeue();
        var number = numbers[role] = numbers.GetValueOrDefault(role) + 1;
        var id = $"{role switch { "pilot" => "pilot", "counted" => "cs", _ => "ts" }}{number:00}";
        var mirror = Study.Mirror(Study.RepoOf(name));
        var text = Path.Combine(tasksFolder, "text", id + ".txt");
        if (!File.Exists(text))
            missing.Add($"{id} {name} {row["commit"][..10]} {row["title"]}");
        else if (Message.Stranger(File.ReadAllText(text), Shell.Git(mirror, "log", "-1", "--format=%B", row["commit"])) is { } stranger)
            throw new Refusal($"{id}: этих слов в сообщении коммита нет: {stranger}");
        array.Add(new JsonObject
        {
            ["id"] = id, ["role"] = role, ["repo"] = name, ["commit"] = row["commit"],
            ["parent"] = Shell.Git(mirror, "rev-parse", row["commit"] + "^").Trim(),
            ["link"] = $"https://github.com/{name}/commit/{row["commit"]}",
        });
    }
    File.WriteAllText(Path.Combine(tasksFolder, "tasks.json"), new JsonObject
    {
        ["seed"] = Study.Seed, ["window"] = $"{Study.Since} .. {Study.Until}", ["tasks"] = array,
    }.ToJsonString(Study.Json) + "\n");
    Console.WriteLine(missing.Count == 0 ? $"задач: {array.Count}, все тексты взяты из сообщений" : "нет текстов:\n" + string.Join('\n', missing));
}

void Buildable(string[] only)
{
    var results = Path.Combine(tasksFolder, "buildable.tsv");
    var rows = File.Exists(results) ? Table.Read(results) : [];
    var gate = new Lock();
    Parallel.ForEach(Study.Tasks().Where(t => (only.Length == 0 || only.Contains(t.Id)) && rows.All(r => r["commit"] != t.Commit)), new ParallelOptions { MaxDegreeOfParallelism = 2 }, task =>
    {
        var repo = Study.RepoOf(task.Repo);
        var folder = Path.Combine(Study.Work, "buildable", task.Id);
        Study.Clone(repo, task.Parent, folder);
        var (code, text, seconds) = (0, "", DateTime.UtcNow);
        foreach (var command in repo.Build)
            if (code == 0)
                (code, text) = Shell.Try(folder, command[0], command[1..], new Dictionary<string, string> { ["MSBUILDDISABLENODEREUSE"] = "1", ["NuGetAudit"] = "false", [repo.Language == "C#" ? "UNUSED" : "CI"] = "1" }, errors: true);
        var error = code == 0 ? "" : text.Split('\n').FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase))?.Trim().Replace(folder, "") ?? $"exit {code}";
        lock (gate)
        {
            rows.Add(new() { ["id"] = task.Id, ["repo"] = task.Repo, ["commit"] = task.Commit, ["builds"] = code == 0 ? "yes" : "no", ["seconds"] = $"{(DateTime.UtcNow - seconds).TotalSeconds:0}", ["error"] = error[..Math.Min(error.Length, 300)] });
            Table.Write(results, ["id", "repo", "commit", "builds", "seconds", "error"], rows.Select(r => r.Values.ToArray<object?>()));
            Console.WriteLine($"{task.Id} {task.Repo} {(code == 0 ? "собирается" : "НЕ собирается: " + error)}");
        }
        Directory.Delete(folder, true);
    });
}

partial class Program
{
    // Слова в имени папки, проекта или файла, по которым файл не продукт. www у trpc — сайт документации.
    [GeneratedRegex(@"(^|[/._-])(tests?|spec|benchmarks?|examples?|samples?|docs?|documentation|build|tools?|www)([/._-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Outside();
}

internal static partial class Message
{
    /// <summary>Сообщение без номеров, подписей и разделителей.</summary>
    public static string Clean(string message) => string.Join('\n', message.Split('\n').Where(l => !Trailer().IsMatch(l)).Select(l => Number().Replace(l, ""))).Trim();

    /// <summary>Первое слово текста, которое нельзя получить из сообщения одними удалениями, или null.</summary>
    public static string? Stranger(string text, string message)
    {
        var words = message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var at = 0;
        foreach (var word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            while (at < words.Length && words[at].TrimEnd(',', ';', ':', '.') != word.TrimEnd(',', ';', ':', '.'))
                at++;
            if (at++ >= words.Length)
                return word;
        }
        return null;
    }

    [GeneratedRegex(@"^\s*((co-authored-by|signed-off-by|authored-by|merged-by|original-merge|backported-by):.*|-+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Trailer();
    [GeneratedRegex(@"\s*\(#\d+\)\s*$")]
    private static partial Regex Number();
}
