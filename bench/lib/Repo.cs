// Измеряемый проект: worktree на закреплённом коммите и правки в них.
using System.Text;
using System.Text.RegularExpressions;

/// <summary>Место правок: проект, файл и строки, перед которыми вставляется код.</summary>
internal sealed record Place(string Project, string File, string Before, string? ApiBefore);

internal sealed class Repo
{
    private readonly string main;

    public Repo(string name, string work)
    {
        var tables = Toml.Read(ConfigPath);
        if (!tables.TryGetValue(name, out var config))
            throw new Refusal($"нет проекта {name} в repos.toml");
        Place At(string place) => tables[$"{name}.{place}"] is var t ? new Place(t["project"], t["file"], t["before"], t.GetValueOrDefault("api_before")) : throw new Refusal(place);
        (Name, Solution, Url, Commit, Leaf, Root) = (name, config["solution"], config["url"], config["commit"], At("leaf"), At("root"));
        Env = tables.GetValueOrDefault($"{name}.env") ?? [];
        main = Path.Combine(work, name, "main");
    }

    public static string ConfigPath { get; } = Path.Combine(Provenance.Root, "bench/repos.toml");
    public string Name { get; }
    public string Solution { get; }
    public string Url { get; }
    public string Commit { get; }
    public Place Leaf { get; }
    public Place Root { get; }
    public Dictionary<string, string> Env { get; }

    public void Prepare(int count)
    {
        if (!Directory.Exists(Path.Combine(main, ".git")))
        {
            Directory.CreateDirectory(main);
            Shell.Git(main, "init", "-q");
            Shell.Git(main, "remote", "add", "origin", Url);
        }
        try
        {
            Shell.Git(main, "cat-file", "-e", Commit);
        }
        catch (Refusal)
        {
            Shell.Git(main, "fetch", "-q", "--depth", "1", "origin", Commit);
        }
        for (var number = 1; number <= count; number++)
        {
            if (!File.Exists(Path.Combine(Tree(number), ".git")))
            {
                Shell.Git(main, "worktree", "prune");
                Shell.Git(main, "worktree", "add", "-q", "--detach", Tree(number), Commit);
            }
        }
    }

    public string Tree(int number) => Path.Combine(Path.GetDirectoryName(main)!, $"w{number}");

    /// <summary>Возвращает worktree к виду сразу после git worktree add.</summary>
    public void Clean(int number)
    {
        Shell.Git(Tree(number), "reset", "-q", "--hard", Commit);
        Shell.Git(Tree(number), "clean", "-xdfq");
    }
}

/// <summary>Правки разные у каждого worktree и каждого круга: одинаковых входов у агентов не бывает.</summary>
internal sealed class Editor
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private readonly Repo repo;
    private readonly string leaf, root;

    public Editor(Repo repo)
    {
        this.repo = repo;
        Shell.Git(repo.Tree(1), "checkout", "-q", "--", ".");
        // Концы строк и BOM сохраняются: иначе правка затронула бы весь файл.
        string Original(Place place) => Utf8.GetString(File.ReadAllBytes(Path.Combine(repo.Tree(1), place.File)));
        (leaf, root) = (Original(repo.Leaf), Original(repo.Root));
    }

    public void Apply(string step, string tree, string token)
    {
        switch (step)
        {
            case "leaf-body":
                Write(tree, repo.Leaf, Body(leaf, repo.Leaf, token));
                break;
            // Откат возвращает файл к состоянию после root-body: это содержимое компилятор уже видел.
            case "root-body" or "undo":
                Write(tree, repo.Root, Body(root, repo.Root, token));
                break;
            case "root-api":
                var method = "    /// <summary>Добавлено стендом.</summary>\n    /// <returns>Число.</returns>\n" + $"    public static int Bench{token}() => 1;\n\n";
                Write(tree, repo.Root, Insert(Body(root, repo.Root, token), repo.Root.ApiBefore!, method));
                break;
            case "leaf-file" or "root-file":
                var near = Path.GetDirectoryName(Path.Combine(tree, (step == "leaf-file" ? repo.Leaf : repo.Root).File))!;
                File.WriteAllText(Path.Combine(near, $"Bench{token}.cs"), "namespace SfahBench;\n\n/// <summary>Добавлено стендом.</summary>\n"
                    + $"public static class Bench{token}\n{{\n    /// <summary>Добавлено стендом.</summary>\n    /// <returns>Число.</returns>\n    public static int Value() => 1;\n}}\n", Utf8);
                break;
            case "leaf-red":
                Write(tree, repo.Leaf, Insert(Body(leaf, repo.Leaf, token), repo.Leaf.Before, $"{Indent(repo.Leaf)}int wrong{token} = \"{token}\";\n"));
                break;
        }
    }

    private static void Write(string tree, Place place, string text) => File.WriteAllBytes(Path.Combine(tree, place.File), Utf8.GetBytes(text));

    private static string Indent(Place place) => Regex.Match(place.Before, @"\A\n*( *)").Groups[1].Value;

    private static string Body(string text, Place place, string token) => Insert(text, place.Before, $"{Indent(place)}_ = \"{token}\".Length;\n");

    private static string Insert(string text, string before, string addition)
    {
        before = before.TrimStart('\n');
        var parts = text.Split(before);
        return parts.Length == 2 ? parts[0] + addition + before + parts[1] : throw new Refusal($"место правки должно встречаться один раз: {before.Trim()}");
    }
}
