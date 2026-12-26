using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Рабочая папка вне репозитория: исходники Roslyn с тестами, чужие проекты, недописанные таблицы.</summary>
internal static class Work
{
    public static readonly string Root = Environment.GetEnvironmentVariable("SFAH_COMPAT_DIR") is { Length: > 0 } given
        ? Path.GetFullPath(given) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "sfah-compat");

    public static string At(params string[] path) => Path.Combine([Root, .. path]);

    /// <summary>Хеш файлов и папок репозитория: по нему видно, что готовое получено на том же коде.</summary>
    public static string Key(IEnumerable<string> code) =>
        Host.Hash(Host.Root, code.Select(Host.At).SelectMany(path => File.Exists(path) ? [path] : Host.Sources(path)))[..12];

    /// <summary>Один коммит репозитория с GitHub без истории.</summary>
    public static void Clone(string tree, string repository, string commit, string? only = null)
    {
        Host.Delete(tree);
        Host.Run("git", ["init", "-q", tree]);
        void Git(params string[] arguments) => Host.Run("git", ["-C", tree, .. arguments]);
        Git("remote", "add", "origin", $"https://github.com/{repository}");
        if (only is not null)
            Git("sparse-checkout", "set", "--cone", only);
        Git(["fetch", "-q", "--depth", "1", .. only is null ? Array.Empty<string>() : ["--filter=blob:none"], "origin", commit]);
        Git("checkout", "-q", "FETCH_HEAD");
    }

    /// <summary>Закрепляет версию SDK в папке с чужим кодом, остальное в global.json остаётся.</summary>
    public static void PinSdk(string tree, string sdk)
    {
        var file = Path.Combine(tree, "global.json");
        var json = File.Exists(file)
            ? JsonNode.Parse(File.ReadAllText(file), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject() : [];
        json["sdk"] = new JsonObject { ["version"] = sdk, ["allowPrerelease"] = true, ["rollForward"] = "disable" };
        if (json["tools"]?["dotnet"] is not null)
            json["tools"]!["dotnet"] = sdk;
        File.WriteAllText(file, json.ToJsonString());
    }
}

/// <summary>
/// Часть проверки. Её строки копятся в рабочей папке отдельно для каждого SDK и каждого состояния кода, от которого они зависят,
/// поэтому прерванный запуск продолжается, а после правки патча всё меряется заново.
/// Столбец ok есть у всех частей, кроме замеров: 0 — найдено различие.
/// </summary>
internal sealed class Part(string name, string header, params string[] code)
{
    private readonly string[] _code = ["roslyn", "scripts/lib/Build.cs", "compat/src/Variants.cs", .. code];

    /// <summary>Число сравнений, если часть от него зависит: пробный прогон не должен сойти за полный.</summary>
    public int Runs { get; init; }

    public string FileOf(string sdk) => Work.At("rows", $"{name}-{sdk}-{Runs}-{Work.Key(_code)}.tsv");

    public Row[] Known(string sdk) => Row.Parse([header, .. File.Exists(FileOf(sdk)) ? File.ReadLines(FileOf(sdk)) : []]);

    public bool IsDone(string sdk) => File.Exists(FileOf(sdk) + ".done");

    /// <summary>Доделывает часть, если она не готова, и отказывает, если в ней есть различия.</summary>
    public void Run(string sdk, Action<StreamWriter> measure)
    {
        Console.WriteLine($"== {sdk} {name}{(IsDone(sdk) ? ": уже готово" : "")}");
        if (!IsDone(sdk))
        {
            var file = FileOf(sdk);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using (var writer = new StreamWriter(file, append: true) { AutoFlush = true })
                measure(writer);
            if (file != FileOf(sdk))
                throw new Refusal($"{name}: код изменился во время замера");
            File.WriteAllText(file + ".done", "");
        }
        if (Known(sdk).Count(row => row.Has("ok") && row["ok"] == "0") is > 0 and var wrong)
            throw new Refusal($"{sdk} {name}: различий {wrong}, строки с ok=0 в {FileOf(sdk)}");
    }

    /// <summary>Переносит готовые строки в compat/results и пишет паспорт.</summary>
    public void Save(IEnumerable<string> sdks, IEnumerable<(string, string)> sources, params (string, string)[] details)
    {
        var data = Host.At($"compat/results/{name}.tsv");
        var text = string.Join('\n', [header, .. sdks.SelectMany(sdk => File.ReadLines(FileOf(sdk))), ""]);
        if (File.Exists(data) && File.ReadAllText(data) == text && File.Exists(Provenance.PathOf(data)) && Provenance.Outdated(Provenance.Load(data)).Length == 0)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(data)!);
        File.WriteAllText(data, text);
        Console.WriteLine(Provenance.Write([data], "mise run compat", sources, details, _code));
    }
}
