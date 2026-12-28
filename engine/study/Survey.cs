// Обзор: какие цели и задачи выполняют настоящие проекты и чьи они. Одна сборка каждого репозитория с нуля с журналом binlog.
using System.Diagnostics;

internal static class Survey
{
    private static readonly string s_data = Host.At("engine/data");

    /// <summary>Собирает репозитории по одному. Сборка с ошибками тоже годится: журнал показывает, что успело выполниться.</summary>
    public static void Collect(IReadOnlyList<Source> sources, bool isAgain)
    {
        foreach (var source in sources)
        {
            var log = LogOf(source);
            if (File.Exists(log) && !isAgain)
                continue;
            source.Fetch();
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            var clock = Stopwatch.StartNew();
            // Предупреждения не мешают: их набор зависит от выпуска SDK, а он не тот, что у авторов.
            var (code, output, _) = Shell.Capture("dotnet", ["build", source.Target, "-m:4", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:TreatWarningsAsErrors=false", "-v", "q", $"-bl:{log};ProjectImports=None"],
                Path.GetDirectoryName(source.Target), [("DOTNET_CLI_USE_MSBUILD_SERVER", "0"), ("CI", ""), ("EnableWindowsTargeting", "true")]);
            File.WriteAllText(Path.ChangeExtension(log, ".txt"), output);
            // Результаты всех репозиториев на диск не поместились бы, а нужен только журнал.
            Shell.Output("git", ["-C", source.Folder, "clean", "-xfdq", "-e", "global.json"]);
            Console.WriteLine($"{source.Name}: код {code}, {clock.Elapsed.TotalSeconds:F0} с");
        }
    }

    /// <summary>Папка dotnet: в ней лежат sdk, packs и shared.</summary>
    public static string Dotnet => Shell.Output("dotnet", ["--list-sdks"], Host.Root).Split('\n')[0].Split('[', ']')[1][..^"/sdk".Length];

    private static string LogOf(Source source) => Host.At($"artifacts/study/logs/{source.Name}.binlog");

    public static void Tabulate(IReadOnlyList<Source> sources, string command)
    {
        var dotnet = Dotnet;
        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget/packages");
        var repositories = new List<object[]>();
        var projects = new List<object[]>();
        var targets = new Dictionary<(string, Origin, string), (HashSet<string> Repositories, HashSet<string> Projects, double Time)>();
        var tasks = new Dictionary<(string, Origin, string), (HashSet<string> Repositories, HashSet<string> Projects, double Time)>();
        foreach (var source in sources)
        {
            var log = Log.Read(LogOf(source), dotnet + "/", packages + "/");
            string Short(string file) => file.StartsWith(source.Folder, StringComparison.Ordinal) ? "" : file.StartsWith(packages, StringComparison.Ordinal) ? file[(packages.Length + 1)..].Split('/')[0] : "";
            var code = log.Projects.Where(IsCode).ToArray();
            foreach (var project in code)
            {
                var own = log.Targets.Where(t => t.Project == project && !t.Skipped && t.Origin != Origin.Sdk).ToArray();
                var foreign = log.Tasks.Where(t => t.Project == project && t.TargetOrigin != Origin.Sdk).ToArray();
                projects.Add([source.Name, Path.GetRelativePath(source.Folder, project), Count(own, Origin.Package), Count(own, Origin.Repository), foreign.Count(t => t.Origin == Origin.Sdk && t.Name != "Exec"),
                    foreign.Count(t => t.Name == "Exec"), foreign.Count(t => t.Origin != Origin.Sdk), string.Join(' ', foreign.Where(t => t.Origin != Origin.Sdk).Select(t => t.Name).Distinct().Order(StringComparer.Ordinal))]);
            }
            foreach (var target in log.Targets.Where(t => !t.Skipped && IsCode(t.Project)))
                Add(targets, (target.Name, target.Origin, Short(target.File)), source.Name, target.Project, target.Own);
            foreach (var task in log.Tasks.Where(t => IsCode(t.Project)))
                Add(tasks, (task.Name, task.Origin, Short(task.Assembly)), source.Name, task.Project, task.Milliseconds);
            repositories.Add([source.Name, source.Repository, source.Commit, source.Sdk, log.Succeeded ? "yes" : "no", code.Length, log.Projects.Count(p => p.EndsWith(".csproj", StringComparison.Ordinal)), Math.Round(log.Wall / 1000, 1)]);
            Console.WriteLine($"{source.Name}: проектов {code.Length}, удалось {log.Succeeded}");
        }
        Directory.CreateDirectory(s_data);
        string[] files = [.. new[] { "repositories", "projects", "targets", "tasks" }.Select(name => Path.Combine(s_data, $"{name}.tsv"))];
        Table.Write(files[0], ["name", "repository", "commit", "sdk", "succeeded", "projects", "csproj", "seconds"], repositories);
        Table.Write(files[1], ["name", "project", "package_targets", "repository_targets", "sdk_tasks", "execs", "foreign_tasks", "names"], projects);
        Table.Write(files[2], ["target", "origin", "package", "repositories", "projects", "seconds"], Rows(targets));
        Table.Write(files[3], ["task", "origin", "package", "repositories", "projects", "seconds"], Rows(tasks));
        Provenance.Write(files, command, sources.Select(s => (s.Name, $"{s.Repository}@{s.Commit}")), [("sdks", string.Join(' ', sources.Select(s => s.Sdk).Distinct().Order()))], ["engine/study"]);
    }

    private static bool IsCode(string project) => Path.GetExtension(project) is ".csproj" or ".fsproj" or ".vbproj";

    private static int Count(TargetRun[] runs, Origin origin) => runs.Where(t => t.Origin == origin).Select(t => t.Name).Distinct().Count();

    private static void Add<T>(Dictionary<T, (HashSet<string> Repositories, HashSet<string> Projects, double Time)> all, T key, string repository, string project, double time) where T : notnull
    {
        var known = all.TryGetValue(key, out var found) ? found : ([], [], 0);
        known.Item1.Add(repository);
        known.Item2.Add(project);
        all[key] = (known.Item1, known.Item2, known.Item3 + time);
    }

    private static IEnumerable<object[]> Rows(Dictionary<(string Name, Origin Origin, string Package), (HashSet<string> Repositories, HashSet<string> Projects, double Time)> all) =>
        all.OrderByDescending(p => p.Value.Projects.Count).ThenBy(p => p.Key.Name, StringComparer.Ordinal).ThenBy(p => p.Key.Origin).ThenBy(p => p.Key.Package, StringComparer.Ordinal)
            .Select(p => (object[])[p.Key.Name, p.Key.Origin.ToString().ToLowerInvariant(), p.Key.Package, p.Value.Repositories.Count, p.Value.Projects.Count, p.Value.Time / 1000]);
}
