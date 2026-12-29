// Общее для проверок и замеров restore: проекты, зеркало, запуск штатного restore и движка, сверка файлов.
#:include ../../scripts/lib/Probe.cs

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

/// <summary>Открытый проект на закреплённом коммите: строка restore/subjects.tsv.</summary>
internal sealed record Subject(string Name, string Url, string Commit, string Solution, string Sdk)
{
    public static Subject[] All() => [.. File.ReadLines(Host.At("restore/subjects.tsv")).Skip(1).Select(line => line.Split('\t')).Select(f => new Subject(f[0], f[1], f[2], f[3], f[4]))];

    public static Subject[] Chosen(Options options)
    {
        var all = All();
        return options.All("--subject") is { Length: > 0 } names
            ? [.. names.SelectMany(n => n.Split(',')).Select(n => all.FirstOrDefault(s => s.Name == n) ?? throw new Refusal($"нет проекта {n}"))]
            : all;
    }

    public string Folder => Path.Combine(Lab.Root, "src", Name);

    /// <summary>Скачивает проект и закрепляет SDK: оба restore должны взять один и тот же.</summary>
    public void Prepare()
    {
        if (!Directory.Exists(Path.Combine(Folder, ".git")))
        {
            Directory.CreateDirectory(Folder);
            Git("init", "-q");
            Git("remote", "add", "origin", Url);
            Git("fetch", "-q", "--depth", "1", "origin", Commit);
            Git("checkout", "-q", "FETCH_HEAD");
        }
        if (Host.Output("git", "-C", Folder, "rev-parse", "HEAD").Trim() != Commit)
            throw new Refusal($"{Folder}: другой коммит");
        Pin(Folder);
    }

    public void Pin(string folder)
    {
        var at = Path.GetDirectoryName(Path.Combine(folder, Solution))!;
        while (at != folder && !File.Exists(Path.Combine(at, "global.json")))
            at = Path.GetDirectoryName(at)!;
        var file = Path.Combine(at, "global.json");
        var pinned = $$"""{ "version": "{{Sdk}}", "rollForward": "disable" }""";
        var text = File.Exists(file) ? File.ReadAllText(file) : "{}";
        var changed = Regex.IsMatch(text, "\"sdk\"\\s*:\\s*\\{") ? Regex.Replace(text, "(\"sdk\"\\s*:\\s*)\\{[^}]*\\}", m => m.Groups[1].Value + pinned)
            : text.Trim() == "{}" ? $$"""{ "sdk": {{pinned}} }""" : new Regex("\\{").Replace(text, $"{{ \"sdk\": {pinned},", 1);
        if (changed != text)
            File.WriteAllText(file, changed);
    }

    private void Git(params string[] arguments) => Host.Run("git", ["-C", Folder, .. arguments]);
}

[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal static class Lab
{
    /// <summary>Сюда нужны десятки гигабайт: копии проектов, зеркало, папки пакетов.</summary>
    public static readonly string Root = Path.GetFullPath(Environment.GetEnvironmentVariable("SFAH_RESTORE_LAB") is { Length: > 0 } own ? own : Host.At("artifacts/restore"));

    /// <summary>От чего зависит любой результат restore.</summary>
    public static readonly string[] Code = ["src", "Cargo.lock", "restore/lib", "restore/mirror.cs", "restore/trace.cs", "restore/subjects.tsv"];

    public static readonly string[] Written = ["project.assets.json", "*.nuget.g.props", "*.nuget.g.targets", "project.nuget.cache", "*.nuget.dgspec.json", "packages.lock.json", "packages.*.lock.json"];

    public static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>Файлы, которые пишет restore, с хешами. Имена — от корня копии.</summary>
    public static Dictionary<string, string> Outputs(string folder) => Find(folder).AsParallel().WithDegreeOfParallelism(4)
        .ToDictionary(file => Path.GetRelativePath(folder, file), Hash);

    /// <summary>
    /// Файлы без того, в чём штатный restore расходится сам с собой: project.nuget.cache без пакетов, одноимённых с проектами решения,
    /// и project.assets.json без файлов подписи — пакет, который есть на двух серверах, берётся у того, кто ответил первым, и бывает подписан только на одном.
    /// </summary>
    public static Dictionary<string, string> Caches(string folder, IEnumerable<string> files)
    {
        var found = new Dictionary<string, string>();
        foreach (var file in files.Where(f => Path.GetFileName(f) == "project.nuget.cache"))
        {
            var cache = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, file)))!;
            var assets = Path.Combine(folder, Path.GetDirectoryName(file)!, "project.assets.json");
            if (!File.Exists(assets))
                continue;
            var projects = JsonNode.Parse(File.ReadAllText(assets))!["libraries"]!.AsObject().Where(l => (string?)l.Value!["type"] == "project").Select(l => "/" + l.Key.ToLowerInvariant() + "/").ToArray();
            var expected = cache["expectedPackageFiles"]!.AsArray();
            foreach (var path in expected.Where(e => projects.Any(p => ((string)e!).Contains(p, StringComparison.Ordinal))).ToArray())
                expected.Remove(path);
            found[file] = cache.ToJsonString();
        }
        Parallel.ForEach(files.Where(f => Path.GetFileName(f) == "project.assets.json"), new ParallelOptions { MaxDegreeOfParallelism = 4 }, file =>
        {
            var text = string.Join('\n', File.ReadLines(Path.Combine(folder, file)).Where(l => l.Trim() != "\".signature.p7s\","));
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
            lock (found)
                found[file] = hash;
        });
        return found;
    }

    /// <summary>Хеш содержимого каждого пакета, как его записал restore: подпись в него не входит.</summary>
    public static Dictionary<string, string> Contents(string folder) => Directory.EnumerateFiles(folder, ".nupkg.metadata", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, MaxRecursionDepth = 2 })
        .ToDictionary(file => Path.GetRelativePath(folder, Path.GetDirectoryName(file)!), file => (string)JsonNode.Parse(File.ReadAllText(file))!["contentHash"]!);

    public static void Forget(string folder)
    {
        foreach (var file in Find(folder).Where(file => !Path.GetFileName(file).EndsWith("lock.json", StringComparison.Ordinal)))
            File.Delete(file);
    }

    /// <summary>
    /// Граф, по которому работал штатный restore, собранный из его же *.nuget.dgspec.json. Нужен решениям с RestoreUseStaticGraphEvaluation:
    /// проект, на который ссылаются с разными RuntimeIdentifier, там описан тем вычислением, которое закончилось последним, и каждый запуск даёт свой граф.
    /// </summary>
    public static bool Graph(string folder, string solution, string target)
    {
        var at = Path.GetDirectoryName(Path.Combine(folder, solution))!;
        var isStatic = new[] { "Directory.Solution.props", "Directory.Solution.targets" }.Select(name => Path.Combine(at, name))
            .Any(file => File.Exists(file) && File.ReadAllText(file).Contains("RestoreUseStaticGraphEvaluation", StringComparison.Ordinal));
        if (!isStatic)
            return false;
        var (restore, projects) = (new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal), new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal));
        foreach (var file in Find(folder).Where(f => f.EndsWith(".nuget.dgspec.json", StringComparison.Ordinal)))
        {
            var graph = JsonNode.Parse(File.ReadAllText(file))!;
            foreach (var (name, _) in graph["restore"]!.AsObject())
                restore[name] = new JsonObject();
            foreach (var (name, project) in graph["projects"]!.AsObject().Where(p => !projects.ContainsKey(p.Key)))
                projects[name] = project!.DeepClone();
        }
        File.WriteAllText(target, new JsonObject { ["format"] = 1, ["restore"] = new JsonObject(restore), ["projects"] = new JsonObject(projects) }.ToJsonString());
        return true;
    }

    private static List<string> Find(string folder)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, MatchType = MatchType.Simple };
        return [.. Directory.EnumerateFiles(folder, "*", options).Where(file => Written.Any(p => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(p, Path.GetFileName(file))))];
    }

    /// <summary>Папка пакетов: файл, права, время и хеш. Время файлов, которых нет в архиве, у каждого запуска своё.</summary>
    public static Dictionary<string, string> Packages(string folder) => Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
        .AsParallel().WithDegreeOfParallelism(4).ToDictionary(file => Path.GetRelativePath(folder, file), file =>
        {
            var isOwn = file.EndsWith(".nupkg.metadata", StringComparison.Ordinal) || file.EndsWith(".nupkg.sha512", StringComparison.Ordinal) || file.EndsWith(".nupkg", StringComparison.Ordinal);
            var time = isOwn ? "" : File.GetLastWriteTimeUtc(file).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            return $"{File.GetUnixFileMode(file)} {time} {Hash(file)}";
        });
}

/// <summary>Папки одного запуска: пакеты, кэш ответов, память движка. Ничего общего с настоящими папками машины.</summary>
internal sealed class Box(string name, Mirror? mirror) : IDisposable
{
    public string Root { get; } = Path.Combine(Lab.Root, "box", name);
    public string Packages => Path.Combine(Root, "packages");
    public string Http => Path.Combine(Root, "http");
    public string Home => Path.Combine(Root, "home");

    public IEnumerable<(string, string?)> Environment(IEnumerable<(string, string?)>? more = null) =>
    [
        ("NUGET_PACKAGES", Packages), ("NUGET_HTTP_CACHE_PATH", Http), ("NUGET_SCRATCH", Path.Combine(Root, "scratch")), ("SFAH_HOME", Home),
        ("NUGET_PLUGINS_CACHE_PATH", Path.Combine(Root, "plugins")), ("DOTNET_CLI_TELEMETRY_OPTOUT", "1"), ("DOTNET_NOLOGO", "1"), ("MSBUILDDISABLENODEREUSE", "1"),
        ("DOTNET_CLI_USE_MSBUILD_SERVER", "0"), ("SFAH_DISABLED", "1"),
        // Их выставляет `dotnet run`, под которым идёт сам скрипт, и они увели бы сборку в его SDK.
        ("MSBuildSDKsPath", null), ("MSBuildExtensionsPath", null), ("MSBUILD_EXE_PATH", null), ("DOTNET_HOST_PATH", null), ("MSBuildLoadMicrosoftTargetsReadOnly", null), .. mirror?.Environment ?? [], .. more ?? [],
    ];

    public Answer Stock(string folder, string entry, IEnumerable<string>? arguments = null, IEnumerable<(string, string?)>? environment = null, int seconds = 900) =>
        HasRoom(Probe.Run("dotnet", ["restore", entry, .. arguments ?? []], folder, Environment(environment), seconds));

    public Answer Engine(string program, string folder, string entry, params string[] arguments) => Engine(program, folder, entry, [], arguments);

    public Answer Engine(string program, string folder, string entry, IEnumerable<(string, string?)> environment, params string[] arguments) =>
        HasRoom(Probe.Run(program, ["restore", entry, "--strict", "--verbose", .. arguments], folder, Environment(environment), 900));

    /// <summary>На полном диске любая сверка врёт, и таблица из неё хуже, чем никакой.</summary>
    private static Answer HasRoom(Answer answer) =>
        answer.Text.Contains("No space left on device", StringComparison.Ordinal) ? throw new Refusal("кончилось место на диске") : answer;

    /// <summary>Движок по готовому графу: файлы складываются в отдельную папку. Возвращает её часть, которая отвечает папке проекта.</summary>
    public string Replay(string program, string graph, string folder)
    {
        var into = Path.Combine(Root, "replay");
        Remove(into);
        // Порядок элементов MSBuild в *.nuget.dgspec.json не попадает; движок записал его рядом с сохранённым графом.
        var stored = new DirectoryInfo(Path.Combine(Home, "restore", "graphs")).EnumerateFiles().MaxBy(f => f.LastWriteTimeUtc)!;
        var order = Path.Combine(Root, "order.txt");
        string[] kinds = ["TargetFrameworkInformation\t", "Dependency\t", "DownloadDependency\t", "ProjectReference\t"];
        File.WriteAllLines(order, File.ReadLines(stored.FullName).Where(l => kinds.Any(k => l.StartsWith(k, StringComparison.Ordinal))).Select(l => l.Replace("\u0001", folder)));
        var answer = Probe.Run(program, ["restore-graph", graph, "--order", order, "--into", into, "--force"], folder, Environment(), 900);
        return answer.Code == 0 ? Path.Combine(into, folder.TrimStart('/')) : throw new Refusal($"restore-graph: {answer.Text}");
    }

    public void Clear(params string[] folders)
    {
        foreach (var folder in folders.Length == 0 ? [Root] : folders)
            Remove(folder);
    }

    /// <summary>Папку из ста тысяч файлов в один поток удалять долго.</summary>
    private static void Remove(string folder)
    {
        if (!Directory.Exists(folder))
            return;
        Parallel.ForEach(Directory.GetDirectories(folder), new ParallelOptions { MaxDegreeOfParallelism = 4 }, child => Directory.Delete(child, true));
        Directory.Delete(folder, true);
    }

    public void Dispose() => Clear();
}

/// <summary>Работающее зеркало restore/mirror.cs.</summary>
internal sealed class Mirror : IDisposable
{
    private readonly Process process;
    private readonly HttpClient client = new(new HttpClientHandler { UseProxy = false });
    private readonly int port;
    private readonly string cache = Path.Combine(Lab.Root, "mirror");

    public Mirror()
    {
        // Две проверки сразу могут делить одно зеркало на диске, но не порт.
        port = int.Parse(System.Environment.GetEnvironmentVariable("SFAH_RESTORE_PORT") ?? "8400", CultureInfo.InvariantCulture);
        // Собрать отдельно: dotnet run держал бы ещё и процесс запуска, и остановить его детей было бы труднее.
        var output = Host.At($"artifacts/restore-tools/mirror-{port}");
        Host.Run("dotnet", ["build", Host.At("restore/mirror.cs"), "-v:q", "-nologo", "-o", output, "-p:UseSharedCompilation=false"]);
        process = Process.Start(new ProcessStartInfo("dotnet", [Path.Combine(output, "mirror.dll"), "--cache", cache, "--port", port.ToString(CultureInfo.InvariantCulture)]) { RedirectStandardOutput = true })!;
        if (process.StandardOutput.ReadLine() is null)
            throw new Refusal("зеркало не запустилось");
    }

    public IEnumerable<(string, string?)> Environment
    {
        get
        {
            var address = $"http://127.0.0.1:{port}";
            return
            [
                ("HTTPS_PROXY", address), ("https_proxy", address), ("HTTP_PROXY", address), ("http_proxy", address), ("ALL_PROXY", null), ("all_proxy", null), ("NO_PROXY", null), ("no_proxy", null),
                ("SSL_CERT_FILE", Path.Combine(cache, $"authority-{port}.pem")), ("SSL_CERT_DIR", "/nonexistent"),
            ];
        }
    }

    /// <summary>Скорость канала и задержка до ответа. Нули — без ограничений.</summary>
    public void Set(double mbit, double latency) => Get(string.Create(CultureInfo.InvariantCulture, $"set?mbit={mbit}&latency={latency}"));

    /// <summary>Запросы с прошлого вызова: узел, путь, байты тела, начало и конец в миллисекундах эпохи.</summary>
    public (string Host, string Path, long Bytes, long From, long To)[] Requests() =>
        [.. Get("stats").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t')).Select(f => (f[0], f[1], Number(f[2]), Number(f[3]), Number(f[4])))];

    private static long Number(string text) => long.Parse(text, CultureInfo.InvariantCulture);

    private string Get(string path) => client.GetStringAsync($"http://127.0.0.1:{port + 1}/{path}").Result;

    public void Dispose()
    {
        try
        {
            Get("stop");
            process.WaitForExit(5000);
        }
        catch (AggregateException)
        {
            process.Kill();
        }
        process.Dispose();
    }
}

/// <summary>Чем два набора файлов различаются.</summary>
internal sealed record Difference(int Same, string[] Different, string[] OnlyFirst, string[] OnlySecond)
{
    public bool IsEqual => Different.Length + OnlyFirst.Length + OnlySecond.Length == 0;

    public static Difference Of(Dictionary<string, string> first, Dictionary<string, string> second)
    {
        var common = first.Keys.Where(second.ContainsKey).ToArray();
        return new(common.Count(k => first[k] == second[k]), Sorted(common.Where(k => first[k] != second[k])),
            Sorted(first.Keys.Where(k => !second.ContainsKey(k))), Sorted(second.Keys.Where(k => !first.ContainsKey(k))));
    }

    /// <summary>То же без файлов, у которых совпали приведённые тексты.</summary>
    public Difference Without(Dictionary<string, string> first, Dictionary<string, string> second, out int count)
    {
        var equal = Different.Where(k => first.TryGetValue(k, out var a) && second.TryGetValue(k, out var b) && a == b).ToArray();
        count = equal.Length;
        return this with { Different = [.. Different.Except(equal)] };
    }

    private static string[] Sorted(IEnumerable<string> names) => [.. names.Order(StringComparer.Ordinal)];
}
