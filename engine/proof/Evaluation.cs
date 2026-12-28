using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

/// <summary>
/// Вычисление проектов в процессе движка против <c>dotnet msbuild -getProperty -getItem</c>, а списки пакетов без сборки — против запроса,
/// который составил сам NuGet (<c>obj/*.nuget.dgspec.json</c>).
/// </summary>
internal static class Evaluation
{
    /// <summary>Метаданные, которые MSBuild выводит из пути: движок их не отдаёт.</summary>
    private static readonly HashSet<string> Derived = new(StringComparer.OrdinalIgnoreCase)
    {
        "FullPath", "RootDir", "Filename", "Extension", "RelativeDir", "Directory", "RecursiveDir", "Identity", "ModifiedTime", "CreatedTime", "AccessedTime",
        "DefiningProjectFullPath", "DefiningProjectDirectory", "DefiningProjectName", "DefiningProjectExtension",
    };

    private static readonly (string, string)[] Environment = [("MSBUILDDISABLENODEREUSE", "1"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0"), ("EnableWindowsTargeting", "true"), ("NuGetAudit", "false")];

    /// <summary>То, что спрашивает ProjectEvaluator.GetPackages.</summary>
    private static readonly string[] Targets = ["CollectPackageReferences", "CollectCentralPackageVersions", "CollectPackageDownloads", "CollectFrameworkReferences", "_GetRestoreSettings"];

    public static void Run(string[] names)
    {
        var bad = new ConcurrentBag<string>();
        var rows = new List<object[]>();
        var sources = Source.Pick(names);
        foreach (var source in sources)
        {
            source.Fetch();
            // Без восстановления в проектах нет файлов из пакетов, а сравнивать нужно полные.
            Shell.Capture("dotnet", ["restore", source.Target, "-v", "q", "-nologo"], Path.GetDirectoryName(source.Target), Environment);
            string[] projects = [.. Shell.Output("dotnet", ["sln", source.Target, "list"], Path.GetDirectoryName(source.Target)).Split('\n').Select(line => line.Trim().Replace('\\', '/'))
                .Where(line => line.EndsWith(".csproj", StringComparison.Ordinal)).Select(line => Path.GetFullPath(line, Path.GetDirectoryName(source.Target)!)).Order(StringComparer.Ordinal)];
            if (projects.Length == 0)
                throw new Refusal($"{source.Name}: в решении нет проектов");
            var (properties, items, known, clock) = (0, 0, bad.Count, Stopwatch.StartNew());
            var ours = Ask(source, projects, [], [], [], []);
            var seconds = clock.Elapsed.TotalSeconds;
            Parallel.ForEach(ours, new ParallelOptions { MaxDegreeOfParallelism = 4 }, one =>
            {
                var (countProperties, countItems) = Compare(one!.AsObject(), bad);
                Interlocked.Add(ref properties, countProperties);
                Interlocked.Add(ref items, countItems);
            });
            var packages = Packages(Ask(source, projects, new() { ["ExcludeRestorePackageImports"] = "true" }, ["TargetFramework", "TargetFrameworks", "_OutputSources", "MSBuildProjectExtensionsPath"], ["PackageReference", "PackageVersion"], Targets), bad);
            rows.Add([source.Name, projects.Length, ours.Count, properties, items, packages, bad.Count - known, seconds]);
            Console.WriteLine($"{source.Name}: проектов {projects.Length}, вычислений {ours.Count} за {seconds:F1} с, свойств {properties}, элементов {items}, ссылок на пакеты {packages}, расхождений {bad.Count - known}");
            // Все репозитории с пакетами в obj на диск не поместились бы.
            Shell.Output("git", ["-C", source.Folder, "clean", "-xfdq", "-e", "global.json"]);
        }
        if (names.Length == 0)
        {
            string[] files = [Host.At("engine/data/evaluation.tsv")];
            Table.Write(files[0], ["repository", "projects", "evaluations", "properties", "items", "packages", "differences", "seconds"], rows);
            Provenance.Write(files, "mise run engine:proof -- evaluation", [.. sources.Select(source => (source.Name, $"{source.Repository}@{source.Commit}"))], [], ["src", "worker", "engine/host", "engine/trace", "engine/proof", "engine/study"]);
        }
        if (!bad.IsEmpty)
            throw new Refusal(string.Join('\n', bad.Take(60)));
    }

    private static JsonArray Ask(Source source, string[] projects, Dictionary<string, string> properties, string[] names, string[] items, string[] targets)
    {
        var dist = System.Environment.GetEnvironmentVariable("SFAH_DIST") is { Length: > 0 } other ? other : Host.At("artifacts/dist");
        var sdk = Shell.Output("dotnet", ["--list-sdks"], Host.Root).Split('\n').Select(line => line.Split(' ', '[', ']')).Where(parts => parts[0] == source.Sdk).Select(parts => Path.Combine(parts[2], parts[0])).Single();
        var path = Host.At("artifacts/proof/evaluation.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var info = Shell.Info("dotnet", [Path.Combine(dist, "libexec/sfah/workers", $"roslyn-{source.Sdk}", "sfah-engine.dll"), "--sdk", sdk], source.Folder, [("MSBUILDDISABLENODEREUSE", ""), ("EnableWindowsTargeting", "true"), ("NuGetAudit", "false")]);
        info.RedirectStandardInput = info.RedirectStandardOutput = true;
        using var host = Process.Start(info)!;
        host.StandardInput.WriteLine(JsonSerializer.Serialize(new { Op = "evaluate", Answer = path, Projects = projects, Properties = properties, PropertyNames = names, ItemTypes = items, Targets = targets }));
        host.StandardInput.Close();
        host.StandardOutput.ReadToEnd();
        host.WaitForExit();
        var answer = JsonNode.Parse(File.ReadAllText(path))!;
        return (string?)answer["Error"] is { } error ? throw new Refusal($"{source.Name}: {error}") : answer["Evaluations"]!.AsArray();
    }

    private static (int Properties, int Items) Compare(JsonObject ours, ConcurrentBag<string> bad)
    {
        var project = (string)ours["Project"]!;
        var (properties, items) = (ours["Properties"]!.AsObject(), ours["Items"]!.AsObject());
        var output = Shell.Output("dotnet", ["msbuild", project, "-nologo", .. ours["Globals"]!.AsObject().Select(pair => $"-p:{pair.Key}={pair.Value}"),
            $"-getProperty:{string.Join(',', properties.Select(pair => pair.Key))}", $"-getItem:{string.Join(',', items.Select(pair => pair.Key))}"], Path.GetDirectoryName(project), Environment);
        var stock = JsonNode.Parse(output)!;
        // Без целей SDK 10 отвечает из другого представления проекта: там прежние черты в путях и другое число узлов. Со сборкой ответ тот же, что у движка.
        var isOld = ((string)properties["NETCoreSdkVersion"]!).StartsWith("10.", StringComparison.Ordinal);
        string Slashes(string text) => isOld ? text.Replace('\\', '/') : text;
        foreach (var (name, value) in properties)
            if (!(isOld && name == "MSBuildNodeCount") && (string?)stock["Properties"]![name] != (string?)value)
                bad.Add($"{project}: {name} = «{value}», у MSBuild «{stock["Properties"]![name]}»");
        var count = 0;
        static string Text(string include, IEnumerable<KeyValuePair<string, JsonNode?>> metadata) =>
            $"{include} {string.Join(';', metadata.Where(pair => !Derived.Contains(pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"))}";
        foreach (var (type, list) in items)
        {
            string[] mine = [.. list!.AsArray().Select(item => Slashes(Text((string)item!["Include"]!, item["Metadata"]!.AsObject())))];
            string[] theirs = [.. stock["Items"]![type]!.AsArray().Select(item => Slashes(Text((string)item!["Identity"]!, item.AsObject())))];
            count += mine.Length;
            if (!mine.SequenceEqual(theirs))
                bad.Add($"{project}: {type}: {mine.Length} и {theirs.Length}; {mine.Except(theirs).FirstOrDefault()} | {theirs.Except(mine).FirstOrDefault()}");
        }
        return (properties.Count, count);
    }

    /// <summary>Число сверенных ссылок на пакеты.</summary>
    private static int Packages(JsonArray evaluations, ConcurrentBag<string> bad)
    {
        var count = 0;
        foreach (var group in evaluations.GroupBy(one => (string)one!["Project"]!))
        {
            var file = Path.Combine(Path.GetDirectoryName(group.Key)!, (string)group.First()!["Properties"]!["MSBuildProjectExtensionsPath"]!, Path.GetFileName(group.Key) + ".nuget.dgspec.json");
            if (!File.Exists(file))
                continue; // Решение этот проект не восстанавливает: сверять не с чем.
            var known = JsonNode.Parse(File.ReadAllText(file))!["projects"]![group.Key]!;
            var inner = group.Where(one => ((string)one!["Properties"]!["TargetFramework"]!).Length > 0).ToArray();
            var sources = (((string?)group.First()!["Properties"]!["_OutputSources"]) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal);
            // NuGet пишет источник столько раз, сколько он назван в настройках.
            using var text = JsonDocument.Parse(known["restore"]!["sources"]!.ToJsonString());
            var expected = text.RootElement.EnumerateObject().Select(pair => pair.Name).Order(StringComparer.Ordinal);
            if (!sources.SequenceEqual(expected))
                bad.Add($"{group.Key}: источники {string.Join(' ', sources)}, у NuGet {string.Join(' ', expected)}");
            // Имя framework у NuGet бывает нормализованным, поэтому сверка идёт по порядку.
            var frameworks = known["frameworks"]!.AsObject().ToArray();
            if (frameworks.Length != inner.Length)
            {
                bad.Add($"{group.Key}: target framework {inner.Length}, у NuGet {frameworks.Length}");
                continue;
            }
            foreach (var one in inner)
            {
                var framework = (string)one!["Properties"]!["TargetFramework"]!;
                var theirs = frameworks.FirstOrDefault(pair => pair.Key == framework || (string?)pair.Value!["targetAlias"] == framework).Value;
                var central = one["Items"]!["PackageVersion"]!.AsArray().GroupBy(item => (string)item!["Include"]!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => (string?)g.Last()!["Metadata"]!["Version"], StringComparer.OrdinalIgnoreCase);
                var mine = one["Items"]!["PackageReference"]!.AsArray().Select(item => (Id: (string)item!["Include"]!, Version: Range(new[] { (string?)item["Metadata"]!["VersionOverride"], (string?)item["Metadata"]!["Version"], central.GetValueOrDefault((string)item["Include"]!) }.FirstOrDefault(version => !string.IsNullOrEmpty(version)) ?? "")))
                    .Select(pair => $"{pair.Id} {pair.Version}").Order(StringComparer.OrdinalIgnoreCase).ToArray();
                var nuget = (theirs?["dependencies"]?.AsObject() ?? []).Select(pair => $"{pair.Key} {pair.Value!["version"]}").Order(StringComparer.OrdinalIgnoreCase).ToArray();
                count += mine.Length;
                if (theirs is null || !mine.SequenceEqual(nuget, StringComparer.OrdinalIgnoreCase))
                    bad.Add($"{group.Key} {framework}: пакеты {string.Join(", ", mine.Except(nuget))} | у NuGet {string.Join(", ", nuget.Except(mine))}");
            }
        }
        return count;
    }

    /// <summary>Запись версии, как её приводит NuGet: «1.0» — это «[1.0, )», «[1.0]» — это «[1.0, 1.0]».</summary>
    private static string Written(string version) => version switch
    {
        "" => "(, )",
        ['[', .. var exact, ']'] when !exact.Contains(',') => $"[{exact}, {exact}]",
        ['[' or '(', ..] => version,
        _ => $"[{version}, )",
    };

    private static string Range(string? own) => Regex.Replace(Written(own ?? ""), @"(?<![\w.+-])\d+(\.\d+)*", number =>
    {
        // NuGet убирает ведущие нули, дополняет до трёх чисел и отбрасывает нулевое четвёртое.
        var parts = number.Value.Split('.').Select(int.Parse).ToList();
        while (parts.Count < 3)
            parts.Add(0);
        return string.Join('.', parts.Count == 4 && parts[3] == 0 ? parts[..3] : parts);
    });
}
