using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfah.Worker;

/// <summary>Одна компиляция: проект в одном target framework. Пути внутри worktree записаны через метку корня.</summary>
internal sealed record PlannedProject
{
    public required string Project { get; init; }
    public required string Framework { get; init; }
    public required string[] Args { get; init; }

    /// <summary>Пути, по которым на результат проекта ссылаются другие проекты.</summary>
    public required string[] Outputs { get; init; }

    /// <summary>Файлы из obj, которые создал MSBuild. В новом worktree их ещё нет, поэтому содержимое хранится в плане.</summary>
    public required Dictionary<string, string> Generated { get; init; }

    /// <summary>
    /// Хеши файлов проекта, если часть кода создали не стандартные цели SDK, а генератор вроде protobuf:
    /// его результат зависит от содержимого файлов, которых нет в аргументах csc.
    /// </summary>
    public required Dictionary<string, string> CodegenInputs { get; init; }

    /// <summary>
    /// Сборки из obj, которые создал MSBuild и на которые ссылается проект: путь и копия в общем кэше.
    /// В новом worktree самих файлов ещё нет.
    /// </summary>
    public required Dictionary<string, string> GeneratedAssemblies { get; init; }

    /// <summary>Хеши файлов, которые читают проектные файлы, хотя сами проектными не считаются.</summary>
    public required Dictionary<string, string> ReadInputs { get; init; }

    [JsonIgnore]
    public IEnumerable<KeyValuePair<string, string>> ContentInputs => CodegenInputs.Concat(ReadInputs);
}

internal sealed record ProjectPlan
{
    public required PlannedProject[] Projects { get; init; }

    /// <summary>Ошибки MSBuild в проектах, которых поэтому нет в плане.</summary>
    public string Errors { get; init; } = "";

    /// <summary>Проекты, которые MSBuild не смог подготовить, и зависящие от них.</summary>
    public SkippedProject[] Skipped { get; init; } = [];

    /// <summary>Ошибки MSBuild, не отнесённые к конкретному проекту.</summary>
    public string UnattributedErrors { get; init; } = "";

    /// <summary>Откуда план взялся, для подробного вывода.</summary>
    public string Origin { get; init; } = "from cache";
}

/// <summary>План на диске. Проекты лежат отдельно по хешу содержимого: соседние планы отличаются одним или двумя.</summary>
internal sealed record StoredPlan(StoredProject[] Projects, string Files, string Errors);

/// <summary>Хеш проекта и хеш записи о том, как он выбирает файлы.</summary>
internal readonly record struct StoredProject(string Plan, string Inputs);

/// <summary>План со всем, что нужно, чтобы обновить его после изменения файлов.</summary>
internal sealed record PlanState(PlannedProject[] Projects, ProjectInputs[] Inputs, PlanFiles Files, string Errors)
{
    /// <summary>Проекты, которые MSBuild не смог подготовить, и зависящие от них.</summary>
    public SkippedProject[] Skipped { get; init; } = [];

    /// <summary>Ошибки MSBuild, не отнесённые к конкретному проекту.</summary>
    public string UnattributedErrors { get; init; } = "";
}

[JsonSerializable(typeof(StoredPlan))]
[JsonSerializable(typeof(PlannedProject))]
internal sealed partial class PlanJson : JsonSerializerContext;

/// <summary>
/// Аргументы csc для всех проектов решения. Их сообщает сам MSBuild. Ответ хранится, пока не изменились
/// проектные файлы или набор файлов, и подходит любому worktree с тем же содержимым. Когда они изменились,
/// из ближайшего известного плана обновляются только затронутые проекты, смотрите <see cref="PlanUpdate"/>.
/// </summary>
internal sealed partial class ProjectPlans(string directory, string dotnet, string sdkVersion, FileHashes hashes, Slots slots)
{
    private const string Format = "9";
    public const string RootMark = "{sfah-root}";

    // Сколько последних планов решения сравнивать с worktree в поисках самого похожего.
    private const int Candidates = 16;

    private static readonly HashSet<string> SkippedDirectories =
        new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", "artifacts", "TestResults" };

    // Для тестов: каждый обновлённый план сверяется с полным, который MSBuild делает заново, а расхождение становится ошибкой.
    private static readonly bool Verifies = Environment.GetEnvironmentVariable("SFAH_VERIFY_INCREMENTAL") == "1";

    private const string Untouched = "updated without MSBuild";

    private readonly Lock _guard = new();
    // Семафоры, а не блокировки: отменённый запрос не должен дожидаться чужого MSBuild.
    private readonly SemaphoreSlim _msbuild = new(1);
    private readonly Dictionary<string, SemaphoreSlim> _captures = [];
    private readonly PlanStore _store = new(Path.Combine(directory, "plans"));

    public (ProjectPlan? Plan, string Error) Get(string target, string root, string configuration, bool refresh, CancellationToken cancellationToken)
    {
        var files = Snapshot(root);
        var family = Hash([Format, sdkVersion, Path.GetRelativePath(root, target), configuration, .. Above(root)])[..16];
        var key = $"{family}-{Hash(files.Paths.Select(path => files.Hashes.TryGetValue(path, out var hash) ? path + "\t" + hash : path))[..40]}";
        // Готовый план не ждёт соседа, который пересчитывает такой же с --no-cache.
        if (!refresh && TryLoad(key, root) is { } ready)
            return (ready, "");
        SemaphoreSlim capture;
        lock (_guard)
        {
            if (!_captures.TryGetValue(key, out capture!))
                _captures[key] = capture = new SemaphoreSlim(1);
        }

        // Тридцать новых worktree спрашивают об одном и том же решении: MSBuild запускается один раз.
        capture.Wait(cancellationToken);
        try
        {
            if (!refresh && TryLoad(key, root) is { } known)
                return (known, "");
            PlanState? state = null;
            var origin = "MSBuild, whole solution";
            if (!refresh && Nearest(family, files) is { } nearest)
            {
                var update = new PlanUpdate(this, target, root, configuration, cancellationToken);
                state = update.Apply(nearest, files);
                if (state is not null)
                    origin = update.Asked.Count == 0 ? Untouched : "updated, MSBuild: " + string.Join(", ", update.Asked.Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal));
                if (state is not null && Verifies && Verify(state, target, root, configuration, files, cancellationToken) is { } difference)
                    return (null, difference);
            }
            if (state is null)
            {
                (state, var error) = Capture(target, root, configuration, files, null, cancellationToken);
                if (state is null)
                    return (null, error);
            }
            var plan = new ProjectPlan
            {
                Projects = state.Projects,
                Errors = state.Errors,
                Skipped = state.Skipped,
                UnattributedErrors = state.UnattributedErrors,
                Origin = origin,
            };
            // План с ошибками MSBuild не сохраняется: после сборки недостающих файлов обычный sfah check должен сработать без --no-cache.
            // Файлы, которые поменялись, пока работал MSBuild, могли попасть в план, а его ключ посчитан раньше.
            if (state.Errors.Length == 0 && state.Skipped.Length == 0 && state.Files == files && (origin == Untouched || files.IsSame(Snapshot(root))))
                _store.Save(state, state.Projects.Any(p => p.ContentInputs.Any()) ? [VariantKey(key, plan, root), key] : [key]);
            return (plan, "");
        }
        finally
        {
            capture.Release();
        }
    }

    /// <summary>Копия созданного MSBuild файла в общем кэше: хеш содержимого и имя.</summary>
    public string StoredPath(string copy) => Path.Combine(directory, "generated", copy);

    private string StoreAssembly(string path)
    {
        var content = File.ReadAllBytes(path);
        var copy = Path.Combine(Convert.ToHexStringLower(SHA256.HashData(content))[..32], Path.GetFileName(path));
        // По PDB исключение анализатора называет файл и строку, как у csc. Сборка появляется последней: по ней судят, что копия готова.
        if (Path.ChangeExtension(path, ".pdb") is var symbols && File.Exists(symbols))
            Put(Path.ChangeExtension(StoredPath(copy), ".pdb"), File.ReadAllBytes(symbols));
        Put(StoredPath(copy), content);
        return copy;

        static void Put(string target, byte[] content)
        {
            if (File.Exists(target))
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var partial = $"{target}.{Guid.NewGuid():N}";
            File.WriteAllBytes(partial, content);
            File.Move(partial, target, overwrite: true);
        }
    }

    private static string Hash(IEnumerable<string> lines)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var line in lines)
            hash.AppendData(Encoding.UTF8.GetBytes(line + "\n"));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>План того же решения, от которого состояние worktree отличается меньше всего.</summary>
    private PlanState? Nearest(string family, PlanFiles files)
    {
        var best = _store.Recent(family, Candidates).Select(plan => (plan, distance: Distance(plan.Files))).Where(c => c.distance >= 0).ToArray();
        return best.Length == 0 ? null : _store.LoadState(best.MinBy(c => c.distance).plan);

        int Distance(string name)
        {
            if (_store.LoadFiles(name) is not { } known)
                return -1;
            var (added, removed, changed) = known.Difference(files);
            // Проектный файл обходится дороже исходника: за ним всегда идёт MSBuild.
            return added.Count + removed.Count + 100 * changed.Count;
        }
    }

    /// <summary>Чем обновлённый план отличается от сделанного заново, или null.</summary>
    private string? Verify(PlanState updated, string target, string root, string configuration, PlanFiles files, CancellationToken cancellationToken)
    {
        var (fresh, error) = Capture(target, root, configuration, files, null, cancellationToken);
        // При ошибке MSBuild наборы проектов без неё могут отличаться, важно, что оба плана красные.
        if (fresh is not null && fresh.Errors.Length > 0 && updated.Errors.Length > 0)
            return null;
        var lines = new List<string>();
        if (fresh is null || fresh.Errors != updated.Errors)
            lines.Add($"errors: \"{updated.Errors}\", MSBuild had \"{fresh?.Errors ?? error}\"");
        var ours = updated.Projects.Zip(updated.Inputs).ToDictionary(p => (p.First.Project, p.First.Framework));
        foreach (var (project, inputs) in fresh is null ? [] : fresh.Projects.Zip(fresh.Inputs))
        {
            var name = $"{project.Project} {project.Framework}";
            if (!ours.Remove((project.Project, project.Framework), out var known))
            {
                lines.Add($"{name}: missing from updated plan");
                continue;
            }
            // Порядок файлов MSBuild не обещает, и там, где его нельзя привести к алфавитному, он у каждого запуска свой.
            var ordered = inputs.Uncertain is null && known.Second.Uncertain is null;
            Compare("arguments", known.First.Args, project.Args, ordered);
            Compare("outputs", known.First.Outputs, project.Outputs, true);
            Compare("MSBuild files", Pairs(known.First.Generated), Pairs(project.Generated), false);
            Compare("codegen inputs", Pairs(known.First.ContentInputs), Pairs(project.ContentInputs), false);
            foreach (var (what, expected) in Fields(inputs))
                Compare("file selection rules, " + what, Fields(known.Second)[what], expected, true);

            static Dictionary<string, string[]> Fields(ProjectInputs inputs) => JsonSerializer.SerializeToNode(inputs, InputsJson.Default.ProjectInputs)!.AsObject()
                .ToDictionary(field => field.Key, field => field.Value is System.Text.Json.Nodes.JsonArray list ? [.. list.Select(item => item!.ToJsonString())] : new[] { field.Value?.ToJsonString() ?? "" });
            static IEnumerable<string> Pairs(IEnumerable<KeyValuePair<string, string>> values) => values.Select(pair => $"{pair.Key}: {pair.Value}");

            void Compare(string what, IEnumerable<string> updated, IEnumerable<string> expected, bool ordered)
            {
                string[] left = [.. updated], right = [.. expected];
                if (ordered ? left.SequenceEqual(right) : left.Order(StringComparer.Ordinal).SequenceEqual(right.Order(StringComparer.Ordinal)))
                    return;
                lines.Add($"{name}: {what}");
                lines.AddRange(left.Except(right).Take(5).Select(value => "  only in updated: " + value));
                lines.AddRange(right.Except(left).Take(5).Select(value => "  only in MSBuild: " + value));
            }
        }
        lines.AddRange(ours.Keys.Select(key => $"{key.Project} {key.Framework}: not present in MSBuild"));
        return lines.Count == 0 ? null : "plan check differed from MSBuild:\n" + string.Join('\n', lines) + "\n";
    }

    public static string Expand(string value, string root) => value.Replace(RootMark, root, StringComparison.Ordinal);

    private ProjectPlan? TryLoad(string key, string root)
    {
        if (_store.LoadPlan(key) is not { } plan)
            return null;
        if (IsFresh(plan))
            return plan;
        // У соседнего worktree или до отката входы кодогенерации были такими же: план для них уже есть.
        return _store.LoadPlan(VariantKey(key, plan, root)) is { } other && IsFresh(other) ? other : null;

        bool IsFresh(ProjectPlan plan) => plan.Projects.All(project =>
            HasSameInputs(project, root) && project.GeneratedAssemblies.Values.All(copy => File.Exists(StoredPath(copy))));
    }

    public bool HasSameInputs(PlannedProject project, string root) => project.ContentInputs.All(input =>
        Expand(input.Key, root) is var file && File.Exists(file) && hashes.Get(file).Hash == input.Value);

    /// <summary>Набор входов кодогенерации у одного ключа один, а содержимое бывает разным: каждому своя запись.</summary>
    private string VariantKey(string key, ProjectPlan plan, string root)
    {
        var inputs = plan.Projects.SelectMany(p => p.ContentInputs).Select(input => input.Key).Distinct().Order(StringComparer.Ordinal)
            .Select(input => Expand(input, root) is var file && File.Exists(file) ? hashes.Get(file).Hash : "");
        return $"{key}.{Hash(inputs)[..16]}";
    }

    /// <summary>
    /// Файлы над worktree, которые MSBuild находит по имени: у worktree внутри основного репозитория это файлы самого репозитория.
    /// Полные пути к ним стоят в аргументах, поэтому план годится только там, где над корнем лежит то же самое.
    /// </summary>
    public IEnumerable<string> Above(string root)
    {
        var isShadowed = IsShadowed(root);
        for (var directory = Path.GetDirectoryName(root); directory is not null; directory = Path.GetDirectoryName(directory))
        {
            foreach (var name in PlanFiles.ConfigNames.Where(name => !isShadowed || name != ".editorconfig"))
            {
                if (File.Exists(Path.Combine(directory, name)))
                    yield return Path.Combine(directory, name);
            }
            // Такой файл MSBuild берёт один, ближайший.
            foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "Directory.Build.rsp" })
            {
                if (File.Exists(Path.Combine(directory, name)) && !File.Exists(Path.Combine(root, name)))
                    yield return Path.Combine(directory, name) + "\t" + hashes.Get(Path.Combine(directory, name)).Hash;
            }
        }
    }

    /// <summary>Корневой <c>.editorconfig</c> с <c>root = true</c> отменяет все, что лежат выше.</summary>
    private static bool IsShadowed(string root) =>
        Path.Combine(root, ".editorconfig") is var path && File.Exists(path) && AnalyzerConfig.Parse(File.ReadAllText(path), path).IsRoot;

    /// <summary>
    /// Аргументы без отменённых настроек. Они ни на что не влияют, а план, запись сборки или ключ с путём к ним не подошли бы самому репозиторию:
    /// там это его собственный файл. Настройка остаётся, если под ней, но вне worktree, лежит вход компиляции: над ним её никто не отменил.
    /// </summary>
    /// <param name="cwd">Папка, от которой считаются относительные пути в аргументах.</param>
    public static List<string> WithoutShadowed(IEnumerable<string> args, string root, string cwd)
    {
        const string Option = "/analyzerconfig:";
        var result = args.ToList();
        string? FolderOf(string arg) => arg.StartsWith(Option, StringComparison.OrdinalIgnoreCase) && arg[Option.Length..].Trim('"') is var path
            && Path.GetFileName(path) == ".editorconfig" && Path.IsPathRooted(path) && Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(path)!) + Path.DirectorySeparatorChar is var folder
            && root.StartsWith(folder, StringComparison.Ordinal) ? folder : null;
        if (root.Length == 0 || result.TrueForAll(arg => FolderOf(arg) is null) || !IsShadowed(root))
            return result;
        var parsed = CSharpCommandLineParser.Default.Parse(result, cwd, sdkDirectory: null);
        string[] outside = [.. parsed.SourceFiles.Select(file => file.Path).Concat(parsed.AdditionalFiles.Select(file => file.Path))
            .Append(Path.Combine(parsed.OutputDirectory, "x")).Append(Path.Combine(parsed.GeneratedFilesOutputDirectory ?? parsed.OutputDirectory, "x"))
            .Select(path => Path.GetFullPath(path, cwd)).Where(path => !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))];
        result.RemoveAll(arg => FolderOf(arg) is { } folder && !outside.Any(path => path.StartsWith(folder, StringComparison.Ordinal)));
        return result;
    }

    private PlanFiles Snapshot(string root)
    {
        var contents = new Dictionary<string, string>(StringComparer.Ordinal);
        var paths = new List<string>();
        foreach (var file in Files(root))
        {
            var path = RootMark + file[root.Length..].Replace(Path.DirectorySeparatorChar, '/').Replace('\t', '\u0001').Replace('\n', '\u0001');
            paths.Add(path);
            if (IsProjectFile(file))
                contents[path] = hashes.Get(file).Hash;
        }
        return new PlanFiles(paths, contents);
    }

    public static bool IsProjectFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".props" or ".targets" or ".proj" or ".projitems" or ".sln" or ".slnx" or ".slnf" or ".rsp" or ".user"
        || Path.GetFileName(path).ToLowerInvariant() is "global.json" or "nuget.config" or "packages.lock.json";

    private static IEnumerable<string> Files(string start)
    {
        var pending = new Stack<(string Path, string[] Projects)>([(start, [])]);
        while (pending.TryPop(out var current))
        {
            var entries = new DirectoryInfo(current.Path).GetFileSystemInfos();
            string[] own = [.. entries.Where(entry => entry is FileInfo && entry.Extension.EndsWith("proj", StringComparison.OrdinalIgnoreCase)).Select(entry => entry.FullName)];
            string[] projects = own.Length == 0 ? current.Projects : [.. current.Projects, .. own];
            foreach (var entry in entries)
            {
                // В основном репозитории .git — папка, в worktree — файл. Содержимое проекта от этого не меняется.
                if (entry is FileInfo)
                {
                    if (entry.Name != ".git")
                        yield return entry.FullName;
                }
                else if (!entry.Name.StartsWith('.') && entry.LinkTarget is null && !IsOutput(entry.Name))
                    pending.Push((entry.FullName, projects));
            }

            // Внутри проекта такая папка может быть обычной папкой с исходниками: SDK исключает только bin и obj рядом с проектом,
            // а node_modules — только SDK для веба.
            bool IsOutput(string name) => SkippedDirectories.Contains(name)
                && (projects.Length == 0 || own.Length > 0 && name.ToLowerInvariant() is "bin" or "obj"
                    || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) && projects.All(IsWeb));
        }
    }

    private static bool IsWeb(string project) => WebSdk().IsMatch(File.ReadAllText(project));

    [GeneratedRegex("Sdk\\s*=\\s*\"Microsoft\\.NET\\.Sdk\\.(Web|Razor|BlazorWebAssembly)[\"/]")]
    private static partial Regex WebSdk();

    /// <param name="files">Файлы worktree перед запуском MSBuild: по ним проверяется модель каждого проекта.</param>
    /// <param name="whole">Решение, если <paramref name="target"/> — его часть. Тогда по ссылкам на другие проекты MSBuild не идёт.</param>
    public (PlanState? State, string Error) Capture(
        string target, string root, string configuration, PlanFiles files, string? whole, CancellationToken cancellationToken)
    {
        // Память процессов MSBuild в бюджет воркера не входит, поэтому разные решения ждут друг друга.
        _msbuild.Wait(cancellationToken);
        var nodes = slots.Lend();
        try
        {
            return CaptureNow(target, root, configuration, files, whole, nodes, cancellationToken);
        }
        finally
        {
            slots.Return(nodes);
            _msbuild.Release();
        }
    }

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private (PlanState? State, string Error) CaptureNow(
        string target, string root, string configuration, PlanFiles files, string? whole, int nodes, CancellationToken cancellationToken)
    {
        var output = Directory.CreateTempSubdirectory("sfah-capture-").FullName;
        var workingDirectory = Path.GetDirectoryName(whole ?? target)!;
        var targets = Path.Combine(NativeCode.Home, "sfah-capture.targets");
        string Portable(string value) => value.Replace(root, RootMark, StringComparison.Ordinal);

        (int ExitCode, string Log, string Errors) RunMsbuild(string msbuildTarget, string captureDir)
        {
            Directory.CreateDirectory(captureDir);
            var start = CompilerHost.Tool(dotnet, workingDirectory);
            foreach (var argument in new[]
                     {
                         "msbuild", msbuildTarget, "-restore", "-target:SfahCapture", "-maxCpuCount:" + nodes, "-nodeReuse:false", "-nologo", "-verbosity:quiet",
                         "-property:Configuration=" + configuration,
                         "-property:SfahCaptureDir=" + captureDir,
                         "-property:SfahDisabled=true",
                         "-property:CustomAfterMicrosoftCommonTargets=" + targets,
                         "-property:CustomAfterMicrosoftCommonCrossTargetingTargets=" + Path.ChangeExtension(targets, null) + "-cross.targets",
                         "-property:DesignTimeBuild=true", "-property:BuildProjectReferences=false",
                         "-property:SkipCompilerExecution=true", "-property:ProvideCommandLineArgs=true",
                     })
                start.ArgumentList.Add(argument);
            if (whole is not null)
                start.ArgumentList.Add("-property:SfahCaptureOnly=true");
            return CompilerHost.Execute(start, cancellationToken);
        }

        try
        {
            var failedReasons = new Dictionary<string, List<string>>(PathComparer);
            var frameworkFailures = new Dictionary<(string Project, string Framework), List<string>>();
            var unattributed = new List<string>();
            var allProblemLines = new List<string>();
            var seenProblems = new HashSet<string>(StringComparer.Ordinal);

            void RecordErrors(string logText, string errorText)
            {
                foreach (var line in ExtractErrorLines(logText, errorText))
                {
                    if (seenProblems.Add(line))
                        allProblemLines.Add(line);
                    var (project, framework, clean) = AttributeErrorLine(line, workingDirectory);
                    if (project is not null)
                    {
                        if (!failedReasons.TryGetValue(project, out var list))
                            failedReasons[project] = list = [];
                        if (!list.Contains(clean, StringComparer.Ordinal))
                            list.Add(clean);
                        if (framework is not null)
                        {
                            var key = (project, framework);
                            if (!frameworkFailures.TryGetValue(key, out var fwList))
                                frameworkFailures[key] = fwList = [];
                            if (!fwList.Contains(clean, StringComparer.Ordinal))
                                fwList.Add(clean);
                        }
                    }
                    else if (!unattributed.Contains(clean, StringComparer.Ordinal))
                    {
                        unattributed.Add(clean);
                    }
                }
            }

            var activeDir = Path.Combine(output, "pass-0");
            var (exitCode, log, errors) = RunMsbuild(target, activeDir);
            var hadErrors = exitCode != 0;
            if (hadErrors)
                RecordErrors(log, errors);
            var captures = Directory.GetFiles(activeDir, "*.txt");

            var dependentOf = new Dictionary<string, string>(PathComparer);
            var solutionProjects = whole is null && IsSolutionFile(target) ? SolutionProjects(target) : [];

            // Если restore или оценка упали на части проектов решения, SfahCapture не запускается ни для одного.
            // Исключаем упавшие проекты и тех, кто на них ссылается, и пробуем подготовить остальные через .slnf.
            if (captures.Length == 0 && hadErrors && solutionProjects.Length > 1)
            {
                var excluded = new HashSet<string>(failedReasons.Keys.Where(p => solutionProjects.Contains(p, PathComparer)), PathComparer);
                var slnPath = SolutionPathOf(target);
                var slnDir = Path.GetDirectoryName(slnPath)!;
                for (var attempt = 1; attempt <= 8 && excluded.Count > 0; attempt++)
                {
                    dependentOf = StaticDependents(solutionProjects, excluded);
                    var remaining = solutionProjects.Where(p => !excluded.Contains(p) && !dependentOf.ContainsKey(p)).ToArray();
                    if (remaining.Length == 0 || remaining.Length == solutionProjects.Length)
                        break;
                    var retryRoot = Path.Combine(output, $"pass-{attempt}");
                    Directory.CreateDirectory(retryRoot);
                    var partSlnf = WriteSolutionFilter(retryRoot, slnPath, slnDir, remaining);
                    var retryDir = Path.Combine(retryRoot, "captures");
                    var (retryExit, retryLog, retryErrors) = RunMsbuild(partSlnf, retryDir);
                    if (retryExit != 0)
                        RecordErrors(retryLog, retryErrors);
                    var retryCaptures = Directory.GetFiles(retryDir, "*.txt");
                    if (retryCaptures.Length > 0)
                    {
                        activeDir = retryDir;
                        captures = retryCaptures;
                        break;
                    }
                    var addedAny = false;
                    foreach (var failed in failedReasons.Keys)
                    {
                        if (remaining.Contains(failed, PathComparer) && excluded.Add(failed))
                            addedAny = true;
                    }
                    if (!addedAny)
                        break;
                }
            }

            if (captures.Length == 0)
            {
                var skipped = BuildSkippedWithoutPrepared(target, solutionProjects, failedReasons, dependentOf, Portable);
                var problemText = allProblemLines.Count > 0
                    ? string.Concat(allProblemLines.Select(line => Portable(line) + "\n"))
                    : Portable($"MSBuild could not prepare projects (exit code {exitCode})\n{log}{errors}".TrimEnd() + "\n");
                var unattributedText = unattributed.Count > 0
                    ? string.Concat(unattributed.Select(line => Portable(line) + "\n"))
                    : skipped.Length == 0 ? problemText : "";
                var emptyFiles = new PlanFiles([], files.Hashes);
                return (new PlanState([], [], emptyFiles, problemText) { Skipped = skipped, UnattributedErrors = unattributedText }, "");
            }

            var outer = Directory.GetFiles(activeDir, "*.outer").Select(ReadInputs).OfType<ProjectInputs>()
                .GroupBy(inputs => inputs.Imports.FirstOrDefault(path => path.EndsWith("proj", StringComparison.OrdinalIgnoreCase)) ?? "").ToDictionary(g => g.Key, g => g.First());
            var exports = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            var declaredRefs = new ConcurrentDictionary<string, string[]>(PathComparer);
            var projects = captures.AsParallel().Select(file =>
                {
                    var captureLines = File.ReadAllLines(file);
                    var parsed = ParseCapture(captureLines, root, files, outer, exports);
                    if (parsed is not null && hadErrors)
                    {
                        var projPath = Expand(parsed.Value.Project.Project, root);
                        var projDir = Path.GetDirectoryName(projPath)!;
                        var declared = captureLines
                            .Where(line => line.StartsWith("declared-reference\t", StringComparison.Ordinal))
                            .Select(line => Path.GetFullPath(line["declared-reference\t".Length..], projDir))
                            .Distinct(PathComparer)
                            .ToArray();
                        if (declared.Length > 0)
                            declaredRefs[projPath] = declared;
                    }
                    return parsed;
                })
                .OfType<(PlannedProject Project, ProjectInputs Inputs)>().AsSequential()
                // Проект, на который ссылаются с разными глобальными свойствами, MSBuild может обойти несколько раз.
                .DistinctBy(pair => (pair.Project.Project, pair.Project.Framework))
                .OrderBy(pair => pair.Project.Project, StringComparer.Ordinal).ThenBy(pair => pair.Project.Framework, StringComparer.Ordinal).ToArray();

            if (!hadErrors)
                return (new PlanState([.. projects.Select(p => p.Project)], [.. projects.Select(p => p.Inputs)], files, ""), "");

            var preparedPaths = projects.Select(p => Expand(p.Project.Project, root)).ToHashSet(PathComparer);
            var skippedMap = new Dictionary<string, string>(PathComparer);
            foreach (var (project, reasons) in failedReasons)
            {
                if (!preparedPaths.Contains(project))
                {
                    skippedMap[project] = string.Join('\n', reasons.Take(5));
                }
                else
                {
                    // Проект с несколькими target framework: часть подготовлена, часть упала в MSBuild.
                    var perFramework = frameworkFailures.Where(pair => PathComparer.Equals(pair.Key.Project, project)).ToArray();
                    if (perFramework.Length > 0)
                    {
                        foreach (var ((_, fw), fwReasons) in perFramework)
                            skippedMap[$"{project} ({fw})"] = string.Join('\n', fwReasons.Take(5));
                    }
                    else
                    {
                        skippedMap[project] = string.Join('\n', reasons.Take(5));
                    }
                }
            }
            foreach (var (proj, dep) in dependentOf)
            {
                if (!preparedPaths.Contains(proj) && !skippedMap.ContainsKey(proj))
                    skippedMap[proj] = $"depends on {Portable(dep)} (not prepared by MSBuild)";
            }
            foreach (var proj in solutionProjects)
            {
                if (!preparedPaths.Contains(proj) && !skippedMap.ContainsKey(proj))
                    skippedMap[proj] = "MSBuild could not prepare this project";
            }

            // Проекты, которые SfahCapture записал с BuildProjectReferences=false, но их ProjectReference не подготовлен,
            // проверять нельзя: сборки зависимости нет или она устарела. При ошибке оценки зависимости MSBuild может
            // убрать её из _MSBuildProjectReferenceExistent, поэтому проверяются и объявленные ProjectReference.
            var unpreparedSet = new HashSet<string>(skippedMap.Keys.Where(k => !preparedPaths.Contains(k)), PathComparer);
            var pruned = new HashSet<string>(PathComparer);
            bool changed;
            do
            {
                changed = false;
                foreach (var (project, inputs) in projects)
                {
                    var projPath = Expand(project.Project, root);
                    if (pruned.Contains(projPath))
                        continue;
                    var declared = declaredRefs.TryGetValue(projPath, out var refs) ? refs : [];
                    var badRef = inputs.ProjectReferences
                        .Select(r => Expand(r, root))
                        .Concat(declared)
                        .Concat(StaticProjectReferences(projPath))
                        .FirstOrDefault(r => unpreparedSet.Contains(r) || pruned.Contains(r));
                    if (badRef is not null)
                    {
                        pruned.Add(projPath);
                        skippedMap[projPath] = $"depends on {Portable(badRef)} (not prepared by MSBuild)";
                        changed = true;
                    }
                }
            } while (changed);
            if (pruned.Count > 0)
                projects = [.. projects.Where(p => !pruned.Contains(Expand(p.Project.Project, root)))];

            var skippedProjects = skippedMap
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new SkippedProject(Portable(pair.Key), Portable(pair.Value)))
                .ToArray();
            var problems = allProblemLines.Count > 0
                ? string.Concat(allProblemLines.Select(line => Portable(line) + "\n"))
                : $"MSBuild exited with code {exitCode}\n";
            var unattributedErrors = unattributed.Count > 0
                ? string.Concat(unattributed.Select(line => Portable(line) + "\n"))
                : skippedProjects.Length == 0 ? problems : "";

            return (new PlanState([.. projects.Select(p => p.Project)], [.. projects.Select(p => p.Inputs)], files, problems)
            {
                Skipped = skippedProjects,
                UnattributedErrors = unattributedErrors,
            }, "");
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    private static SkippedProject[] BuildSkippedWithoutPrepared(
        string target,
        string[] solutionProjects,
        Dictionary<string, List<string>> failedReasons,
        Dictionary<string, string> dependentOf,
        Func<string, string> portable)
    {
        var map = new Dictionary<string, string>(PathComparer);
        foreach (var (proj, reasons) in failedReasons)
            map[proj] = string.Join('\n', reasons.Take(5));
        foreach (var (proj, dep) in dependentOf)
        {
            if (!map.ContainsKey(proj))
                map[proj] = $"depends on {portable(dep)} (not prepared by MSBuild)";
        }
        if (map.Count > 0)
        {
            foreach (var proj in solutionProjects)
            {
                if (!map.ContainsKey(proj))
                    map[proj] = "MSBuild could not prepare this project";
            }
        }
        else if (target.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            map[target] = "MSBuild could not prepare this project";
        }
        return [.. map.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new SkippedProject(portable(pair.Key), portable(pair.Value)))];
    }

    internal static bool IsSolutionFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".sln" or ".slnx" or ".slnf";

    internal static string SolutionPathOf(string target)
    {
        if (!target.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase))
            return target;
        try
        {
            var solution = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(target))?["solution"]?["path"]?.GetValue<string>();
            if (solution is not null)
                return Path.GetFullPath(solution.Replace('\\', Path.DirectorySeparatorChar), Path.GetDirectoryName(target)!);
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
        }
        return target;
    }

    internal static string[] SolutionProjects(string target)
    {
        if (!IsSolutionFile(target) || !File.Exists(target))
            return [];
        var baseDir = Path.GetDirectoryName(SolutionPathOf(target))!;
        var result = new List<string>();
        var seen = new HashSet<string>(PathComparer);
        if (target.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var projects = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(target))?["solution"]?["projects"]?.AsArray();
                if (projects is not null)
                {
                    foreach (var item in projects)
                    {
                        var rel = item?.GetValue<string>();
                        if (rel is null || !rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var full = Path.GetFullPath(rel.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar), baseDir);
                        if (File.Exists(full) && seen.Add(full))
                            result.Add(full);
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
            }
            return [.. result];
        }
        try
        {
            foreach (var part in File.ReadAllText(target).Split('"'))
            {
                if (!part.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    continue;
                var normalized = part.Replace(@"\\", "/").Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                var full = Path.GetFullPath(normalized, baseDir);
                if (File.Exists(full) && seen.Add(full))
                    result.Add(full);
            }
        }
        catch (IOException)
        {
        }
        return [.. result];
    }

    private static string WriteSolutionFilter(string directory, string solutionPath, string solutionDir, string[] projects)
    {
        var filter = new System.Text.Json.Nodes.JsonObject
        {
            ["solution"] = new System.Text.Json.Nodes.JsonObject
            {
                ["path"] = Path.GetRelativePath(directory, solutionPath),
                ["projects"] = new System.Text.Json.Nodes.JsonArray(
                    [.. projects.OrderBy(p => p, StringComparer.Ordinal)
                        .Select(p => (System.Text.Json.Nodes.JsonNode)Path.GetRelativePath(solutionDir, p).Replace('/', '\\'))]),
            },
        };
        var path = Path.Combine(directory, "part.slnf");
        File.WriteAllText(path, filter.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return path;
    }

    /// <summary>Проекты из решения, прямо или транзитивно ссылающиеся на упавшие проекты (по тексту <c>.csproj</c>).</summary>
    private static Dictionary<string, string> StaticDependents(string[] allProjects, HashSet<string> failed)
    {
        var users = new Dictionary<string, List<string>>(PathComparer);
        foreach (var project in allProjects)
        {
            foreach (var reference in StaticProjectReferences(project))
            {
                if (!users.TryGetValue(reference, out var list))
                    users[reference] = list = [];
                list.Add(project);
            }
        }
        var dependentOf = new Dictionary<string, string>(PathComparer);
        var queue = new Queue<(string Project, string RootFailed)>();
        foreach (var f in failed)
            queue.Enqueue((f, f));
        while (queue.TryDequeue(out var current))
        {
            if (!users.TryGetValue(current.Project, out var list))
                continue;
            foreach (var user in list)
            {
                if (failed.Contains(user) || !dependentOf.TryAdd(user, current.RootFailed))
                    continue;
                queue.Enqueue((user, current.RootFailed));
            }
        }
        return dependentOf;
    }

    private static IEnumerable<string> StaticProjectReferences(string projectPath)
    {
        string text;
        try
        {
            text = File.ReadAllText(projectPath);
        }
        catch (IOException)
        {
            yield break;
        }
        var directory = Path.GetDirectoryName(projectPath)!;
        foreach (Match match in ProjectReferenceTag().Matches(text))
        {
            var raw = match.Groups[1].Value.Trim();
            if (raw.Length == 0 || raw.Contains("$(") || raw.Contains("@("))
                continue;
            var full = Path.GetFullPath(raw.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar), directory);
            if (File.Exists(full))
                yield return full;
        }
    }

    [GeneratedRegex(@"<ProjectReference\b[^>]*\bInclude\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectReferenceTag();

    private static string[] ExtractErrorLines(string log, string errors)
    {
        var lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var combined = string.Concat(log, "\n", errors);
        foreach (var raw in combined.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (MsBuildErrorLine().IsMatch(line) && seen.Add(line))
                lines.Add(line);
        }
        if (lines.Count > 0)
            return [.. lines];
        foreach (var raw in combined.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.Contains("0 Error(s)", StringComparison.OrdinalIgnoreCase))
                continue;
            if (line.Contains("error", StringComparison.OrdinalIgnoreCase) && seen.Add(line))
                lines.Add(line);
        }
        return [.. lines];
    }

    [GeneratedRegex(@"(^|:\s+)error(\s+[A-Za-z0-9_]+)?\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex MsBuildErrorLine();

    /// <summary>Находит проект <c>.csproj</c>, к которому относится строка ошибки MSBuild, и очищает дублирующий суффикс <c>[...]</c>.</summary>
    private static (string? Project, string? Framework, string Clean) AttributeErrorLine(string line, string workingDirectory)
    {
        var clean = line;
        if (line.EndsWith(']') && line.LastIndexOf(" [", StringComparison.Ordinal) is > 0 and var open)
        {
            var bracket = line[(open + 2)..^1];
            var head = line[..open].TrimEnd();
            var parts = bracket.Split("::", 2);
            var bracketPath = parts[0].Trim();
            string? framework = null;
            if (parts.Length == 2)
            {
                foreach (var prop in parts[1].Split(';'))
                {
                    if (prop.StartsWith("TargetFramework=", StringComparison.OrdinalIgnoreCase))
                        framework = prop["TargetFramework=".Length..].Trim();
                }
            }
            if (bracketPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                return (Path.GetFullPath(bracketPath, workingDirectory), framework, head);
            if (IsSolutionFile(bracketPath))
                clean = head;
        }
        var match = MsBuildErrorLine().Match(clean);
        if (match.Success && match.Index > 0)
        {
            var origin = clean[..match.Index].Trim();
            if (origin.EndsWith(')') && origin.LastIndexOf('(') is > 0 and var paren)
                origin = origin[..paren].Trim();
            if (origin.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                return (Path.GetFullPath(origin, workingDirectory), null, clean);
        }
        return (null, null, clean);
    }

    private (PlannedProject Project, ProjectInputs Inputs)? ParseCapture(
        string[] lines, string root, PlanFiles files, Dictionary<string, ProjectInputs> outer, ConcurrentDictionary<string, string> exports)
    {
        var values = lines.Select(line => line.Split('\t')).Where(parts => parts.Length >= 2)
            .ToLookup(parts => parts[0], parts => parts[1..]);
        var args = values["arg"].Select(parts => string.Join('\t', parts)).ToList();
        if (args.Count == 0)
            return null;
        var project = values["project"].First()[0];
        var directory = Path.GetDirectoryName(project)!;
        args = WithoutShadowed(args, root, directory);
        // Ссылку на проект, который ещё не собран, MSBuild из аргументов убирает. Она возвращается: воркер подставит свою сборку.
        var known = args.Where(IsReference).Select(arg => ReferencePath(arg)).ToHashSet(StringComparer.Ordinal);
        var expected = new List<string>();
        foreach (var reference in values["reference"])
        {
            // Компилятор получает ссылочную сборку, если проект её создаёт.
            var path = Path.GetFullPath(reference.ElementAtOrDefault(1) is { Length: > 0 } assembly ? assembly : reference[0], directory);
            if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                expected.Add(path);
            if (known.Contains(path) || !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                continue;
            var aliases = reference.ElementAtOrDefault(2) is { Length: > 0 } names && names != "global" ? names + "=" : "";
            args.Add($"/reference:{aliases}{path}");
        }

        string Portable(string value) => value.Replace(root, RootMark, StringComparison.Ordinal);
        var intermediate = values["intermediate"].First()[0];
        var generated = new Dictionary<string, string>();
        var custom = false;
        foreach (var path in args.Select(arg => InputPath(arg, directory)).OfType<string>().Distinct())
        {
            if (!path.StartsWith(intermediate, StringComparison.Ordinal) || !File.Exists(path))
                continue;
            generated[Portable(path)] = IsAssemblyInfo(path) ? PortableAssemblyInfo(File.ReadAllText(path), root)
                : IsEntryPoint(path) ? RandomNamespace().Replace(Portable(File.ReadAllText(path)), "_" + Hash([Portable(project)])[..8])
                : Portable(File.ReadAllText(path));
            custom |= path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !IsStandardGenerated(Path.GetFileName(path));
        }

        // Сборку могла положить в obj цель проекта. Вместо сборок других проектов воркер подставит свои.
        var assemblies = new Dictionary<string, string>();
        foreach (var path in args.Where(arg => IsReference(arg) || IsAnalyzer(arg)).Select(arg => Path.GetFullPath(ReferencePath(arg), directory)).Distinct())
        {
            if (!path.StartsWith(intermediate, StringComparison.Ordinal) || expected.Contains(path) || !File.Exists(path))
                continue;
            assemblies[Portable(path)] = StoreAssembly(path);
            custom = true;
        }
        // .resources лежат в obj, и в другом worktree их нет, пока там не работал MSBuild. Они хранятся так же, как эти сборки.
        foreach (var path in args.Where(IsResource).Select(arg => Path.GetFullPath(ResourcePath(arg), directory)).Distinct())
        {
            if (path.StartsWith(intermediate, StringComparison.Ordinal) && File.Exists(path))
                assemblies[Portable(path)] = StoreAssembly(path);
        }

        var plan = new PlannedProject
        {
            Project = Portable(project),
            Framework = values["framework"].FirstOrDefault()?[0] ?? "",
            Args = [.. args.Select(Portable)],
            Outputs = [.. values["output"].Select(parts => Portable(Path.GetFullPath(parts[0], directory))).Distinct()],
            Generated = generated,
            GeneratedAssemblies = assemblies,
            CodegenInputs = custom
                ? Files(directory).Where(file => Path.GetExtension(file).ToLowerInvariant() is not (".cs" or ".md"))
                    .ToDictionary(Portable, file => hashes.Get(file).Hash)
                : [],
            ReadInputs = [],
        };

        string Slashed(string path) => Portable(path).Replace('\\', '/');
        string[] Sorted(IEnumerable<string> paths) => [.. paths.Select(Slashed).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        var own = ReadInputs(values["inputs"].First()[0]) ?? new ProjectInputs { Uncertain = "missing project inputs record" };
        var both = outer.TryGetValue(project, out var wider) ? new[] { own, wider } : [own];
        bool IsLocal(string path) => path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !path.StartsWith(intermediate, StringComparison.Ordinal);
        var imports = both.SelectMany(i => i.Imports).Where(path => !path.StartsWith(intermediate, StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var watched = both.SelectMany(i => i.Watched).Where(IsLocal).ToHashSet(StringComparer.Ordinal);
        foreach (var path in both.SelectMany(i => i.Reads).Where(IsLocal))
            (File.Exists(path) ? imports : watched).Add(path);
        foreach (var path in imports.Where(path => IsLocal(path) && !IsProjectFile(path) && File.Exists(path)))
            plan.ReadInputs[Portable(path)] = hashes.Get(path).Hash;
        // Из них MSBuild делает ресурсы, и после правки его надо спросить заново.
        foreach (var path in values["resource"].Select(parts => parts[0]).Where(path => IsLocal(path) && File.Exists(path)))
            plan.ReadInputs[Portable(path)] = hashes.Get(path).Hash;

        var assets = values["assets"].FirstOrDefault()?[0];
        var inputs = own with
        {
            Imports = Sorted(imports),
            Items = [.. own.Items.Select(o => o with { Include = [.. o.Include.Select(Slashed)], Exclude = [.. o.Exclude.Select(Slashed)], Remove = [.. o.Remove.Select(Slashed)] })],
            TargetGlobs = Sorted(own.TargetGlobs),
            Watched = Sorted(watched),
            NamesAbove = Sorted(both.SelectMany(i => i.NamesAbove)),
            Reads = [],
            ProjectReferences = Sorted(values["project-reference"].Select(parts => Path.GetFullPath(parts[0], directory))),
            References = [.. expected.Select(Portable).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            Intermediate = Slashed(intermediate),
            Uncertain = both.Select(i => i.Uncertain).FirstOrDefault(reason => reason is not null)
                ?? (custom ? "some code is generated by MSBuild" : null)
                ?? (generated.Any(file => file.Key.EndsWith("config", StringComparison.Ordinal) && file.Value.Contains(".cs]", StringComparison.OrdinalIgnoreCase)) ? "analyzer config lists source files" : null),
            Export = Hash([.. plan.Outputs, .. plan.Args.Where(IsReference),
                assets is null ? "" : exports.GetOrAdd(assets, path => Portable(RestoredProject(path)))]),
        };

        // Модель годится, только если из тех же файлов выбирает ровно те исходники, которые назвал MSBuild.
        if (new SourceModel(plan, inputs).Sources(plan.Args, files, inputs.Intermediate) is { } sources && sources.ToHashSet().SetEquals(plan.Args) && sources.Length == plan.Args.Length)
            plan = plan with { Args = sources };
        else
            inputs = inputs with { Uncertain = inputs.Uncertain ?? "MSBuild selected different sources than the model" };
        return (plan, inputs);
    }

    private static ProjectInputs? ReadInputs(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), InputsJson.Default.ProjectInputs) : null;

    /// <summary>Описание проекта для NuGet: пакеты, ссылки и target framework. По нему восстанавливаются зависимые проекты.</summary>
    private static string RestoredProject(string assets)
    {
        if (!File.Exists(assets))
            return "";
        var reader = new Utf8JsonReader(File.ReadAllBytes(assets));
        while (reader.Read())
        {
            if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName)
                continue;
            var isProject = reader.ValueTextEquals("project"u8);
            reader.Read();
            if (!isProject)
            {
                reader.Skip();
                continue;
            }
            var project = System.Text.Json.Nodes.JsonNode.Parse(ref reader)!;
            // Настройки предупреждений самого restore зависимым проектам не передаются.
            if (project["restore"] is System.Text.Json.Nodes.JsonObject restore)
                foreach (var name in new[] { "warningProperties", "restoreAuditProperties" })
                    restore.Remove(name);
            return project.ToJsonString();
        }
        return "";
    }

    private static bool IsStandardGenerated(string name) =>
        name.EndsWith(".AssemblyInfo.cs", StringComparison.Ordinal) || name.EndsWith(".AssemblyAttributes.cs", StringComparison.Ordinal)
        || name.EndsWith(".GlobalUsings.g.cs", StringComparison.Ordinal) || name.EndsWith("ApplicationPartsAssemblyInfo.cs", StringComparison.Ordinal)
        || name.EndsWith(".RazorAssemblyInfo.cs", StringComparison.Ordinal)
        // Создаёт платформа тестов по списку пакетов.
        || name is "SelfRegisteredExtensions.cs" or "XunitAutoGeneratedEntryPoint.cs" or "MicrosoftTestingPlatformEntryPoint.cs"
        // Содержимое всегда одно и то же, его пишет SDK Razor.
        || name is "EmbeddedAttribute.cs" or "ValidatableTypeAttribute.cs";

    /// <summary>Файл с атрибутами сборки, который пишет SDK.</summary>
    private static bool IsAssemblyInfo(string path) => path.EndsWith(".AssemblyInfo.cs", StringComparison.Ordinal);

    /// <summary>
    /// Атрибуты сборки, одинаковые во всех worktree. SDK дописывает в версию хеш коммита, а некоторые проекты кладут
    /// в атрибуты полные пути. На проверку типов эти строки не влияют, но попадают в ссылочную сборку.
    /// </summary>
    private static string PortableAssemblyInfo(string content, string root)
    {
        // Длинную строку MSBuild разбивает на части, и корень может оказаться разрезан.
        content = SplitLiteral().Replace(content, "")
            .Replace(root, RootMark, StringComparison.Ordinal).Replace(root.Replace("\\", "\\\\"), RootMark, StringComparison.Ordinal);
        var unit = CSharpSyntaxTree.ParseText(content).GetCompilationUnitRoot();
        var revisions = unit.AttributeLists.Where(list => list.Attributes.Any(a => a.Name.ToString().Contains("AssemblyInformationalVersion", StringComparison.Ordinal)));
        return unit.RemoveNodes(revisions, SyntaxRemoveOptions.KeepNoTrivia)!.ToFullString();
    }

    /// <summary>
    /// Точка входа xunit. Пространство имён в ней при каждой записи случайное, и без замены тестовый проект проверялся бы заново
    /// после каждого полного плана. У каждого проекта имя своё: тестовые проекты могут видеть внутренние типы друг друга.
    /// </summary>
    private static bool IsEntryPoint(string path) => Path.GetFileName(path) == "XunitAutoGeneratedEntryPoint.cs";

    [GeneratedRegex(@"(?<=\bXunit\.AutoGenerated\.)_\w+")]
    private static partial Regex RandomNamespace();

    /// <summary>Файл в плане отличается от того, что записал MSBuild. Проверка берёт копию из кэша, а файл в obj не трогает.</summary>
    public static bool IsRewritten(string path) => IsAssemblyInfo(path) || IsEntryPoint(path);

    [GeneratedRegex(@""" \+\r?\n\s*""")]
    private static partial Regex SplitLiteral();

    public static bool IsReference(string arg) =>
        arg.StartsWith("/reference:", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("/link:", StringComparison.OrdinalIgnoreCase);

    public static bool IsAnalyzer(string arg) => arg.StartsWith("/analyzer:", StringComparison.OrdinalIgnoreCase);

    public static bool IsResource(string arg) => arg.StartsWith("/resource:", StringComparison.OrdinalIgnoreCase);

    /// <summary>Файл из «/resource:путь,имя».</summary>
    public static string ResourcePath(string arg) => arg[(arg.IndexOf(':') + 1)..].Split(',')[0].Trim('"');

    /// <summary>Путь из <c>/reference:путь</c> или <c>/reference:псевдоним=путь</c>.</summary>
    public static string ReferencePath(string arg)
    {
        var value = arg[(arg.IndexOf(':') + 1)..];
        var equals = value.IndexOf('=');
        if (equals > 0 && value.AsSpan(0, equals).IndexOfAny('/', '\\') < 0)
            value = value[(equals + 1)..];
        return value.Trim('"');
    }

    private static string? InputPath(string arg, string directory)
    {
        if (!arg.StartsWith('/') || Path.IsPathRooted(arg) && File.Exists(arg))
            return Path.GetFullPath(arg.Trim('"'), directory);
        return arg.StartsWith("/analyzerconfig:", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("/additionalfile:", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFullPath(arg[(arg.IndexOf(':') + 1)..].Trim('"'), directory)
            : null;
    }
}
