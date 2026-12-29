using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Sfah.Engine;

namespace Sfah.Worker;

/// <summary>Что компилятор получил и записал во время сборки. Аргументы раскрыты из файла ответов.</summary>
internal sealed record Emitted(string[] Args, string Cwd, string[] Outputs, string[] Hashes, string Output);

/// <summary>
/// Разбирает журнал обычной сборки: находит происхождение каждого файла в папках сборки и решает, можно ли повторить это без MSBuild.
/// Списка известных пакетов здесь нет. Задача, про которую неизвестно, от чего зависит её результат, — причина отказа.
/// </summary>
internal sealed class Recorder(
    string root, string commit, string dotnetRoot, LoggedBuild log, IReadOnlyList<Recorder.Captured> captured, IReadOnlyDictionary<string, Emitted> emitted,
    FileHashes hashes, Func<byte[], string> store)
{
    /// <param name="Folders">Папки, куда проект пишет: obj с конфигурацией и bin.</param>
    /// <param name="Intermediate">Папка obj, где лежат и файлы restore.</param>
    internal sealed record Captured(string Project, string Framework, PlannedProject? Plan, ProjectInputs? Inputs, string[] Folders, string Intermediate, string[] Outputs, Dictionary<string, string> Values);

    /// <summary>Задачи SDK, которым важны только имена файлов, а не содержимое.</summary>
    private static readonly HashSet<string> NameOnly = new(StringComparer.Ordinal)
    {
        "Hash", "AssignTargetPath", "AssignCulture", "AssignLinkMetadata", "AssignProjectConfiguration", "FindUnderPath", "FindInList", "FindAppConfigFile", "RemoveDuplicates",
        "MSBuild", "CallTarget", "Message", "Warning", "Error", "MakeDir", "RemoveDir", "Delete", "Touch", "ConvertToAbsolutePath", "CreateItem", "CreateProperty",
        "CheckForDuplicateItems", "CheckForDuplicateFrameworkReferences", "CheckForDuplicateNuGetItemsTask", "GetPackageDirectory", "GetFrameworkPath", "GetReferenceNearestTargetFrameworkTask",
        "SetRidAgnosticValueForProjects", "ResolvePackageFileConflicts", "GetUntrackedFiles", "Microsoft.Build.Tasks.Git.GetUntrackedFiles", "GenerateMSBuildEditorConfig",
        "GetRestoreProjectStyleTask", "GetRestoreSettingsTask", "ReadLinesFromFile", "WriteLinesToFile", "CollectInputs", "MapSourceRoots", "Microsoft.CodeAnalysis.BuildTasks.MapSourceRoots",
        "ResolveCodeAnalysisRuleSet", "EncodeRazorInputItem", "CreateCSharpManifestResourceName", "CheckForImplicitPackageReferenceOverrides", "JoinItems",
    };

    /// <summary>Задачи SDK, которые читают собранные сборки, но от правки кода их результат не меняется, пока у сборки то же имя и те же ссылки.</summary>
    private static readonly HashSet<string> IdentityOnly = new(StringComparer.Ordinal)
    {
        "ResolveAssemblyReference", "CreateAppHost", "GenerateDepsFile", "GenerateRuntimeConfigurationFiles", "CheckForUnsupportedWinMDReferences", "ValidateExecutableReferences",
        "ResolvePackageAssets", "GenerateToolsSettingsFile", "FindPackagesNotReferenced", "CheckIfPackageReferenceShouldBeFrameworkReference",
    };

    // Эти значения у каждого терминала свои, а на сборку влияют только через файлы, которые и так записаны.
    private static readonly HashSet<string> Personal = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "USER", "USERNAME", "USERPROFILE", "TMPDIR", "TMP", "TEMP", "PWD", "OLDPWD", "SHLVL", "TERM", "HOSTNAME", "COMPUTERNAME", "SHELL", "_", "MSBUILDLOGTASKINPUTS",
        "CustomAfterMicrosoftCommonTargets", "CustomAfterMicrosoftCommonCrossTargetingTargets", "NUMBER_OF_PROCESSORS", "OS", "PROGRAMFILES", "PROGRAMDATA", "APPDATA", "LOCALAPPDATA",
    };

    private readonly string _inside = root + Path.DirectorySeparatorChar;
    private readonly string _packages = Path.DirectorySeparatorChar + ".nuget" + Path.DirectorySeparatorChar + "packages" + Path.DirectorySeparatorChar;
    private string[] _zones = [];
    private readonly Dictionary<string, Reading> _watched = new(StringComparer.Ordinal);

    /// <summary>Файлы, которые нужно удалить и собрать снова: их источник назвала бы только сборка, которая их копирует.</summary>
    public List<string> Unknown { get; } = [];

    /// <summary>
    /// Копии, которые назвала предыдущая сборка тех же исходников. Устаревшую часть копий MSBuild делает заново, а про остальные молчит.
    /// </summary>
    public IReadOnlyList<CopiedFile> Earlier { get; init; } = [];

    /// <summary>Файлы worktree прямо перед сборкой или null, если их никто не смотрел.</summary>
    public PlanFiles? Before { get; init; }

    public IReadOnlyList<CopiedFile> Copied { get; private set; } = [];

    public BuildRecord Record(PlanFiles files, IReadOnlyDictionary<string, string> environment, IEnumerable<string> tree)
    {
        if (!log.Succeeded)
            throw new RefusedException("the build failed");
        _zones = [.. captured.SelectMany(project => project.Folders).Select(folder => Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar).Distinct(StringComparer.Ordinal)];
        if (_zones.FirstOrDefault(zone => _inside.StartsWith(zone, StringComparison.Ordinal)) is { } wide)
            throw new RefusedException($"the build writes its output next to the sources, into {wide}");

        // Компиляции: файлы на диске обязаны быть теми, что записал компилятор.
        var compiled = captured.Where(project => project.Plan is not null).ToArray();
        var made = new Dictionary<string, int>(StringComparer.Ordinal);
        var results = new Emitted[compiled.Length];
        // Проекты, сборку которых после компилятора переписал шаг сборки. Что он сделал, знает только MSBuild.
        var finished = new Dictionary<int, string>();
        for (var index = 0; index < compiled.Length; index++)
        {
            var assembly = compiled[index].Plan!.Args.Where(arg => arg.StartsWith("/out:", StringComparison.OrdinalIgnoreCase))
                .Select(arg => Path.GetFullPath(ProjectPlans.Expand(arg[5..].Trim('"'), root), Path.GetDirectoryName(compiled[index].Project)!)).FirstOrDefault() ?? "";
            if (!emitted.TryGetValue(assembly, out var result))
                throw new RefusedException($"{Name(compiled[index].Project)} was not compiled by sfah: it brings its own compiler, or the daemon was busy");
            results[index] = result;
            foreach (var (output, hash) in result.Outputs.Zip(result.Hashes))
            {
                made[output] = index;
                if (File.Exists(output) && hashes.Get(output).Hash == hash)
                    continue;
                if (!File.Exists(output) || FinisherOf(compiled[index].Project, assembly) is not { } finisher)
                    throw new RefusedException($"a step after the compiler changed {Shown(output)}");
                finished[index] = finisher;
            }
            if (finished.ContainsKey(index))
                results[index] = result with { Hashes = [.. result.Outputs.Select(output => hashes.Get(output).Hash)] };
        }
        var closed = finished.Keys.Select(index => compiled[index].Project).ToHashSet(StringComparer.Ordinal);

        var trace = StageTrace.Start("recorder");
        var copies = Copies(made);
        trace?.Mark("copies");
        Copied = copies;
        var origin = copies.ToDictionary(copy => copy.Target, copy => copy.Source, StringComparer.Ordinal);
        // Копия копии собранной сборки — тоже собранная сборка.
        int MakerOf(string path)
        {
            for (var depth = 0; depth < 20; depth++)
            {
                if (made.TryGetValue(path, out var maker))
                    return maker;
                if (!origin.TryGetValue(path, out path!))
                    return -1;
            }
            return -1;
        }
        bool IsCompiled(string path) => MakerOf(path) >= 0;
        var follows = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        void Follow(IEnumerable<string> outputs, IEnumerable<string> inputs)
        {
            var makers = inputs.Select(MakerOf).Where(maker => maker >= 0).ToHashSet();
            foreach (var output in makers.Count == 0 ? [] : outputs)
            {
                if (follows.TryGetValue(output, out var known))
                    known.UnionWith(makers);
                else
                    follows[output] = [.. makers];
            }
        }

        string? foreign = null;
        var satellites = new Dictionary<string, Satellite>(StringComparer.Ordinal);
        var writers = new Dictionary<string, List<LoggedTask>>(StringComparer.Ordinal);
        var declared = new Dictionary<string, LoggedSkip>(StringComparer.Ordinal);
        foreach (var skip in log.Skips)
        {
            foreach (var output in skip.Outputs.SelectMany(item => Paths(item, skip.Project)))
                declared.TryAdd(output, skip);
            Follow(skip.Outputs.SelectMany(item => Paths(item, skip.Project)), skip.Inputs.SelectMany(item => Paths(item, skip.Project)));
            foreach (var input in skip.Inputs.SelectMany(item => Paths(item, skip.Project)))
            {
                if (IsCompiled(input) && skip.Target != "_CreateAppHost" && !IsSdk(skip.TargetFile) && !closed.Contains(skip.Project))
                    throw new RefusedException($"target {skip.Target} processes the compiled {Path.GetFileName(input)}");
                // Входы CoreCompile читает только компилятор, а Copy повторяется.
                if (skip.Target != "CoreCompile" && !skip.Target.StartsWith("_Copy", StringComparison.Ordinal))
                    Watch(input, skip.Target);
            }
        }

        foreach (var task in log.Tasks)
        {
            var name = task.Name[(task.Name.LastIndexOf('.') + 1)..];
            if (name is "Csc" or "Copy" or "CopyRefAssembly" or "CollectInputs")
            {
                if (name == "Csc" && Values(task, "OutputAssembly").SelectMany(item => Paths(item, task.Project)).FirstOrDefault() is { } output && !made.ContainsKey(output))
                {
                    // Сборка-спутник с переводами: её пишет тот же компилятор из одних ресурсов.
                    foreach (var resource in Values(task, "Resources").Concat(Values(task, "Sources")).SelectMany(item => Paths(item, task.Project)))
                        Watch(resource, task.Target);
                    var above = Path.GetDirectoryName(Path.GetDirectoryName(output));
                    if (made.FirstOrDefault(pair => Path.GetDirectoryName(pair.Key) == above) is not { Key: not null } main || !emitted.TryGetValue(output, out var satellite))
                        throw new RefusedException($"target {task.Target} compiles {Shown(output)} in a way of its own");
                    satellites[output] = new Satellite(main.Value, satellite.Cwd, satellite.Args, satellite.Outputs, satellite.Hashes);
                }
                continue;
            }
            var isOwn = IsOwn(task.Assembly) && name != "Exec";
            var paths = task.Inputs.Concat(task.Outputs)
                // Список всех файлов сборки пишет одна задача, а записала она только File.
                .Where(pair => name != "WriteLinesToFile" || pair.Key == "File")
                .SelectMany(pair => pair.Value.SelectMany(item => Paths(item, task.Project))).ToHashSet(StringComparer.Ordinal);
            if (!isOwn || !NameOnly.Contains(name) || name is "WriteLinesToFile" or "Touch" or "GenerateMSBuildEditorConfig")
            {
                foreach (var path in paths)
                    Mention(path, task);
            }
            if (isOwn && NameOnly.Contains(name))
                continue;
            var returns = task.Outputs.Any(pair => pair.Value.Length > 0 && pair.Key != "ExitCode");
            var wrote = paths.Any(path => IsZone(path) && !made.ContainsKey(path) && !origin.ContainsKey(path) && WrittenBy(path, task));
            // Стоковая сборка повторяет её каждый раз, а запись её молча пропустила бы, и упавшая проверка выглядела бы прошедшей.
            if (HostCommand.RunsTests(task.Name) || name == "Exec" && !returns && !wrote && !HostCommand.ChecksNothing(task.Command))
                throw new RefusedException($"target {task.Target} runs a check: {Shorten(task.Command.Length > 0 ? task.Command : task.Name)}");
            if (!isOwn && (returns || wrote))
            {
                if (name == "Exec" || !task.Assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    throw new RefusedException($"target {task.Target} runs a command and uses its result: {Shorten(task.Command.Length > 0 ? task.Command : task.Name)}");
                if (foreign is null && (TaskReach.MayReadGit(task.Assembly, task.Name) || task.Inputs.Values.Any(items => items.Any(item => commit.Length > 0 && item.Contains(commit, StringComparison.OrdinalIgnoreCase)))))
                    foreign = $"task {task.Name} of target {task.Target}";
                // Папка с исходниками вместо списка файлов: задача могла прочитать любой из них.
                if (!closed.Contains(task.Project) && paths.FirstOrDefault(path => !IsZone(path) && path.StartsWith(_inside, StringComparison.Ordinal) && Directory.Exists(path) && wrote) is { } folder
                    && !task.Inputs.Any(pair => pair.Key.Contains("ProjectDir", StringComparison.OrdinalIgnoreCase)))
                    throw new RefusedException($"task {task.Name} may read any file in {Shown(folder)}");
            }
            if ((returns || wrote) && !closed.Contains(task.Project) && !(isOwn && (IdentityOnly.Contains(name) || name == "GenerateResource" && HasOnlyTexts(task))) && paths.FirstOrDefault(IsCompiled) is { } assembly && (!isOwn || wrote))
                throw new RefusedException($"task {task.Name} of target {task.Target} processes the compiled {Path.GetFileName(assembly)}");
            if (returns || wrote)
            {
                // Среди кандидатов лежат все файлы None и Content: задача ищет там сборки по имени, а остальных не открывает.
                var named = isOwn && name == "ResolveAssemblyReference" ? Values(task, "CandidateAssemblyFiles").SelectMany(item => Paths(item, task.Project)).ToHashSet(StringComparer.Ordinal) : [];
                // Сюда попадает весь Content, а открывает задача только файлы, которые признала статическими: их она возвращает.
                if (isOwn && name == "DefineStaticWebAssets")
                {
                    var accepted = task.Outputs.Values.SelectMany(items => items).SelectMany(item => Paths(item, task.Project)).ToHashSet(StringComparer.Ordinal);
                    paths.ExceptWith(Values(task, "CandidateAssets").SelectMany(item => Paths(item, task.Project)).Where(path => !accepted.Contains(path)).ToArray());
                }
                foreach (var path in paths.Where(path => !named.Contains(path) || Path.GetExtension(path).ToLowerInvariant() is ".dll" or ".exe" or ".winmd"))
                    Watch(path, name);
            }
            // Задача, которая сама проверяет время файлов, могла ничего не записать, но выходы свои называет.
            if (returns || wrote)
                Follow(task.Outputs.Values.SelectMany(items => items).SelectMany(item => Paths(item, task.Project)).Concat(paths.Where(path => WrittenBy(path, task))).Where(IsZone).ToHashSet(StringComparer.Ordinal), paths);
        }

        trace?.Mark("tasks");

        void Mention(string path, LoggedTask task)
        {
            if (!writers.TryGetValue(path, out var list))
                writers[path] = list = [];
            list.Add(task);
        }

        var read = results.SelectMany(result => FilesIn(result.Args, result.Cwd)).ToHashSet(StringComparer.Ordinal);
        // Сюда компилятор пишет файлы генераторов сам, при каждой компиляции. Если их читает кто-то ещё, порядок знает только MSBuild.
        var generated = results.SelectMany(result => result.Args.Where(IsGeneratedFolder).Select(arg => Path.TrimEndingDirectorySeparator(Path.GetFullPath(arg[(arg.IndexOf(':') + 1)..].Trim('"'), result.Cwd)) + Path.DirectorySeparatorChar)).ToArray();
        bool IsGenerated(string path) => generated.Any(folder => path.StartsWith(folder, StringComparison.Ordinal)) && !read.Contains(path);
        CheckTree(tree.Where(path => !IsGenerated(path)), origin);
        var listed = Listed();
        var hashed = Hashed();
        var sides = new List<SideFile>();
        string? local = null;
        foreach (var file in _zones.Where(Directory.Exists).SelectMany(zone => Directory.EnumerateFiles(zone, "*", SearchOption.AllDirectories)).ToHashSet(StringComparer.Ordinal))
        {
            if (made.ContainsKey(file) || origin.ContainsKey(file) || satellites.ContainsKey(file) || IsGenerated(file))
                continue;
            if (Path.GetFileName(file).EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase) && file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                // Спутник, который эта сборка не пересобирала. Чем его собирать, назовёт следующая.
                Unknown.Add(file);
                continue;
            }
            var written = File.GetLastWriteTimeUtc(file).Ticks >= log.Start - TimeSpan.TicksPerMillisecond * 20;
            var mentions = writers.GetValueOrDefault(file) ?? [];
            if (!mentions.Any(task => IsOwn(task.Assembly) && !task.Name.EndsWith("Exec", StringComparison.Ordinal)) && !declared.ContainsKey(file) && mentions.Count == 0)
            {
                // Файл прошлой сборки, который ни одна цель не назвала. Без него обходятся все, кроме компилятора.
                if (!listed.Contains(file) && !written && !read.Contains(file))
                    continue;
                if (written && log.Tasks.FirstOrDefault(task => !IsOwn(task.Assembly) && !task.Name.EndsWith("CollectInputs", StringComparison.Ordinal) || task.Name == "Exec") is { } suspect)
                    throw new RefusedException($"nobody told MSBuild who wrote {Shown(file)}; target {suspect.Target} runs code of its own");
                // Копию, которую эта сборка не делала, потому что та уже лежала на месте, опознает следующая.
                if (!written && !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    Unknown.Add(file);
                    continue;
                }
            }
            sides.Add(Describe(file, hashed, ref local) with { Mode = OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(file) });
        }
        foreach (var folder in captured.Select(project => project.Intermediate).Distinct(StringComparer.Ordinal).Where(Directory.Exists))
        {
            foreach (var file in Directory.EnumerateFiles(folder).Where(IsRestored))
                sides.Add(Describe(file, hashed, ref local) with { Mode = OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(file) });
        }

        trace?.Mark("sides");
        var order = Order(compiled, results, made, origin);
        var position = order.Select((index, place) => (index, place)).ToDictionary(pair => pair.index, pair => pair.place);
        var byProject = copies.ToLookup(copy => Owner(copy.Source));
        int Owner(string source)
        {
            for (var path = source; ; path = origin[path])
            {
                if (made.TryGetValue(path, out var index))
                    return position[index];
                if (!origin.ContainsKey(path))
                    return -1;
            }
        }

        int HolderOf(SideFile side)
        {
            var path = ProjectPlans.Expand(side.Path, root);
            return Enumerable.Range(0, compiled.Length).SelectMany(index => compiled[index].Folders.Select(folder => (index, folder))).Where(pair => path.StartsWith(pair.folder, StringComparison.Ordinal))
                .OrderByDescending(pair => pair.folder.Length).Select(pair => position[pair.index]).FirstOrDefault(-1);
        }

        // По этим правилам SourceLink решает, какие исходники вложить в PDB.
        if (compiled.Any(EmbedsUntracked))
        {
            foreach (var path in files.Paths.Where(path => PlanFiles.NameOf(path) == ".gitignore"))
                Watch(ProjectPlans.Expand(path, root), "SourceLink");
        }

        // Файл, который уже лежал до сборки, MSBuild видел среди исходников.
        string[] placed = Before is null ? [] : [.. files.Paths.Where(path => !Before.Contains(path) && !files.Hashes.ContainsKey(path) && !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && ProjectPlans.Expand(path, root) is var full
            && origin.ContainsKey(full) && !read.Contains(full))];
        return new BuildRecord
        {
            Root = root, Commit = commit, Placed = placed, Around = finished.Count == 0 ? "" : Around(ProjectPlans.Without(files, placed), results.Select(result => (result.Args, result.Cwd)), root, hashes),
            Projects = [.. order.Select((index, place) => new RecordedProject
            {
                Project = Portable(compiled[index].Project), Framework = compiled[index].Framework, Cwd = Portable(results[index].Cwd),
                Args = [.. results[index].Args.Select(Portable)], Outputs = [.. results[index].Outputs.Select(Portable)], Hashes = results[index].Hashes,
                Copies = [.. byProject[place].Select(Portable)], Identity = IdentityOf(results[index].Outputs[0]),
                EmbedsUntracked = EmbedsUntracked(compiled[index]), FinishedBy = finished.GetValueOrDefault(index),
            })],
            Satellites = [.. satellites.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new Satellite(
                position[pair.Value.Follows], Portable(pair.Value.Cwd), [.. pair.Value.Args.Select(Portable)], [.. pair.Value.Outputs.Select(Portable)], pair.Value.Hashes))],
            Plans = [.. order.Select(index => compiled[index].Plan!)], Inputs = [.. order.Select(index => compiled[index].Inputs!)],
            Files = store(files.Write()),
            Sides = [.. sides.Select(side => follows.TryGetValue(ProjectPlans.Expand(side.Path, root), out var makers) ? side with { Owner = HolderOf(side), Sources = [.. makers.Select(maker => position[maker]).Order()] } : side)], Copies = [.. byProject[-1].Select(Portable)],
            Watched = _watched.ToDictionary(pair => Portable(pair.Key), pair => pair.Value),
            Variables = log.Variables.Where(name => !Personal.Contains(name) && !name.StartsWith("SFAH", StringComparison.OrdinalIgnoreCase)).ToDictionary(name => name, name => HashOf(environment.GetValueOrDefault(name))),
            Foreign = foreign, Local = local, Committed = sides.FirstOrDefault(side => side.Kind == SideKind.Binary && HoldsCommit(side)) is { } holder ? holder.Path : null,
            Tests = [.. captured.Where(IsTest).Select(project => new TestProject(Portable(project.Project), project.Framework, project.Values.ToDictionary(pair => pair.Key, pair => Portable(pair.Value))))],
        };
    }

    private static readonly HashSet<string> FileOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "reference", "r", "link", "l", "analyzer", "a", "additionalfile", "analyzerconfig", "embed", "resource", "res", "linkresource", "linkres", "keyfile", "win32icon", "win32manifest",
        "win32res", "sourcelink", "ruleset", "addmodule",
    };

    /// <summary>Файлы, которые называют аргументы компилятора. После запятой у ресурса идёт его имя.</summary>
    public static IEnumerable<string> FilesIn(string[] args, string cwd)
    {
        foreach (var arg in args)
        {
            var value = arg;
            // Ключ без значения, как /noconfig.
            if (arg.Length > 1 && arg[0] == '/' && arg.AsSpan(1).IndexOfAny('/', ':') < 0)
                continue;
            if (arg.StartsWith('/') && arg.IndexOf(':') is > 0 and var colon)
            {
                if (!FileOptions.Contains(arg[1..colon]))
                    continue;
                value = arg[(colon + 1)..];
                // Перед ссылкой может стоять псевдоним.
                if (value.IndexOf('=') is > 0 and var equals && !value.AsSpan(0, equals).ContainsAny("/\\\""))
                    value = value[(equals + 1)..];
            }
            value = value.Trim('"');
            foreach (var name in new[] { value, value.Split(',')[0] })
            {
                if (Resolve(name, Path.Combine(cwd, "project")) is { } path)
                    yield return path;
            }
        }
    }

    public static bool IsTest(Captured project) =>
        new[] { "IsTestProject", "IsTestingPlatformApplication" }.Any(name => project.Values.GetValueOrDefault(name, "").Equals("true", StringComparison.OrdinalIgnoreCase));

    public static string HashOf(string? value) => value is null ? "" : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..16];

    /// <summary>Файлы, которые пишет restore рядом с папкой конфигурации.</summary>
    public static bool IsRestored(string path) => Path.GetFileName(path) is "project.assets.json" or "project.nuget.cache"
        || path.EndsWith(".nuget.g.props", StringComparison.Ordinal) || path.EndsWith(".nuget.g.targets", StringComparison.Ordinal) || path.EndsWith(".nuget.dgspec.json", StringComparison.Ordinal);

    private List<CopiedFile> Copies(Dictionary<string, int> made)
    {
        var pairs = new Dictionary<string, (string Source, int Order)>(StringComparer.Ordinal);
        var order = 0;
        void Take(string source, string target)
        {
            if (source != target)
                pairs[target] = (source, order++);
        }
        foreach (var copy in Earlier.Where(copy => File.Exists(copy.Source) && File.Exists(copy.Target) && hashes.Get(copy.Source).Hash == hashes.Get(copy.Target).Hash))
            Take(copy.Source, copy.Target);
        foreach (var skip in log.Skips.Where(skip => skip.Target.Contains("Copy", StringComparison.Ordinal) && skip.Inputs.Length == skip.Outputs.Length))
        {
            var (inputs, outputs) = (skip.Inputs.SelectMany(item => Paths(item, skip.Project)).ToArray(), skip.Outputs.SelectMany(item => Paths(item, skip.Project)).ToArray());
            if (inputs.Length == outputs.Length && inputs.Zip(outputs).All(pair => File.Exists(pair.First) && File.Exists(pair.Second) && hashes.Get(pair.First).Hash == hashes.Get(pair.Second).Hash))
            {
                foreach (var (source, target) in inputs.Zip(outputs))
                    Take(source, target);
            }
        }
        foreach (var task in log.Tasks.Where(task => task.Name is "Copy" or "CopyRefAssembly").OrderBy(task => task.Start))
        {
            if (task.Name == "CopyRefAssembly")
            {
                if (Values(task, "SourcePath").SelectMany(item => Paths(item, task.Project)).FirstOrDefault() is { } reference
                    && Values(task, "DestinationPath").SelectMany(item => Paths(item, task.Project)).FirstOrDefault() is { } visible)
                    Take(reference, visible);
                continue;
            }
            if (Values(task, "SourceFolders").Length > 0)
                throw new RefusedException($"target {task.Target} copies whole folders");
            var sources = Values(task, "SourceFiles").Select(item => Resolve(item, task.Project)).ToArray();
            var folder = Values(task, "DestinationFolder").FirstOrDefault(item => item.Length > 0);
            var targets = folder is null ? [.. Values(task, "DestinationFiles").Select(item => Resolve(item, task.Project))]
                : sources.Select(source => source is null ? null : Path.Combine(Resolve(folder, task.Project) ?? "", Path.GetFileName(source))).ToArray();
            if (sources.Length != targets.Length)
                throw new RefusedException($"target {task.Target} copies files the log does not name");
            foreach (var (source, target) in sources.Zip(targets))
            {
                if (source is not null && target is not null)
                    Take(source, target);
            }
        }

        // Хеши запоминаются, поэтому проверка ниже файлов уже не читает.
        Parallel.ForEach(pairs.Select(pair => pair.Key).Concat(pairs.Select(pair => pair.Value.Source)).Distinct(StringComparer.Ordinal).Where(File.Exists), path => hashes.Get(path));
        var result = new List<CopiedFile>();
        foreach (var (target, (source, _)) in pairs.OrderBy(pair => pair.Value.Order))
        {
            // Копию могла убрать более поздняя цель, а источника могло и не быть.
            if (!File.Exists(target) || !File.Exists(source))
                continue;
            if (hashes.Get(target).Hash != hashes.Get(source).Hash)
                throw new RefusedException(made.ContainsKey(target) ? $"a target copies over the compiled {Shown(target)}" : $"a step after the copy changed {Shown(target)}");
            result.Add(new CopiedFile(source, target));
        }
        return result;
    }

    /// <summary>Файлы, которые MSBuild считает записанными им: их удалил бы <c>dotnet clean</c>.</summary>
    private HashSet<string> Listed()
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in captured)
        {
            foreach (var list in project.Folders.Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(folder, "*.FileListAbsolute.txt")))
                result.UnionWith(File.ReadLines(list));
        }
        return result;
    }

    /// <summary>Результаты задачи Hash: по ним узнаются файлы, где записан хеш списка.</summary>
    private Dictionary<string, (string[] Items, bool IgnoresCase)> Hashed()
    {
        var result = new Dictionary<string, (string[], bool)>(StringComparer.Ordinal);
        foreach (var task in log.Tasks.Where(task => task.Name == "Hash"))
        {
            if (Values(task, "HashResult").Concat(task.Outputs.Values.SelectMany(items => items)).FirstOrDefault(item => item.Length is 40 or 64) is not { } value)
                continue;
            var items = Values(task, "ItemsToHash");
            foreach (var ignoresCase in new[] { true, false })
            {
                if (SideText.HashOf(items, ignoresCase, value.Length) == value)
                    result[value] = (items, ignoresCase);
            }
        }
        return result;
    }

    private SideFile Describe(string path, Dictionary<string, (string[] Items, bool IgnoresCase)> hashed, ref string? local)
    {
        var name = Portable(path);
        if (path.EndsWith(".nuget.dgspec.json", StringComparison.Ordinal) || Path.GetFileName(path) == "project.nuget.cache")
            return new SideFile(name, SideKind.Disposable, "");
        var content = File.ReadAllBytes(path);
        var text = SideText.ToPortable(content, root, commit);
        if (text is not null)
        {
            var line = text.TrimEnd();
            if (hashed.TryGetValue(line, out var source))
            {
                var items = JsonSerializer.SerializeToUtf8Bytes(source.Items.Select(item => SideText.ToPortable(item, root, commit)).ToArray(), RecordJson.Default.StringArray);
                return new SideFile(name, SideKind.Hash, store(items), text[line.Length..], source.IgnoresCase);
            }
            return new SideFile(name, SideKind.Text, store(System.Text.Encoding.UTF8.GetBytes(text)));
        }
        if (content.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(root)) < 0)
            return new SideFile(name, SideKind.Binary, store(content));
        // Кэш задачи: его читает только она сама и без него просто начинает сначала.
        if (path.EndsWith(".cache", StringComparison.OrdinalIgnoreCase))
            return new SideFile(name, SideKind.Disposable, "");
        local ??= $"{Shown(path)} holds the path of the worktree in a binary format";
        return new SideFile(name, SideKind.Binary, store(content));
    }

    /// <summary>Сборка не должна ничего менять среди исходников, кроме того, что туда скопировано.</summary>
    private void CheckTree(IEnumerable<string> tree, Dictionary<string, string> origin)
    {
        foreach (var path in tree)
        {
            if (!IsZone(path) && !origin.ContainsKey(path) && !IsRestored(path) && Path.GetFileName(path) != "packages.lock.json"
                && !captured.Any(project => path.StartsWith(project.Intermediate, StringComparison.Ordinal)) && File.GetLastWriteTimeUtc(path).Ticks >= log.Start)
                throw new RefusedException($"{Shown(path)} was written while the build ran");
        }
    }

    /// <summary>
    /// Состоят ли .resx из одних строк. Значения других типов разбирает код, который может лежать и в собранной сборке, а ссылка на файл
    /// называет вход, которого в журнале нет.
    /// </summary>
    private static bool HasOnlyTexts(LoggedTask task) => Values(task, "Sources").All(item =>
        Resolve(item, task.Project) is { } path && File.Exists(path) && Path.GetExtension(path).Equals(".resx", StringComparison.OrdinalIgnoreCase)
        && System.Xml.Linq.XDocument.Load(path).Root!.Elements().Where(element => element.Name.LocalName is "data" or "metadata")
            .All(element => element.Attribute("type") is null && element.Attribute("mimetype") is null));

    private static bool EmbedsUntracked(Captured project) => project.Values.GetValueOrDefault("EmbedUntrackedSources", "").Equals("true", StringComparison.OrdinalIgnoreCase);

    private void Watch(string path, string by)
    {
        if (_watched.ContainsKey(path) || IsZone(path) || IsRestored(path) || IsSdk(path) || path.Contains(_packages, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)
            || captured.Any(project => path.StartsWith(project.Intermediate, StringComparison.Ordinal)))
            return;
        _watched[path] = new Reading(hashes.Get(path).Hash, by);
    }

    private int[] Order(Captured[] projects, Emitted[] results, Dictionary<string, int> made, Dictionary<string, string> origin)
    {
        var done = new HashSet<int>();
        var order = new List<int>();
        void Visit(int index)
        {
            if (!done.Add(index))
                return;
            foreach (var arg in results[index].Args.Where(arg => ProjectPlans.IsReference(arg) || ProjectPlans.IsAnalyzer(arg)))
            {
                var path = Path.GetFullPath(ProjectPlans.ReferencePath(arg), results[index].Cwd);
                while (!made.ContainsKey(path) && origin.TryGetValue(path, out var source))
                    path = source;
                if (made.TryGetValue(path, out var dependency))
                    Visit(dependency);
            }
            order.Add(index);
        }
        for (var index = 0; index < projects.Length; index++)
            Visit(index);
        return [.. order];
    }

    /// <summary>Имя сборки, затем имена сборок, на которые она ссылается.</summary>
    public static string IdentityOf(string path)
    {
        using var image = new PEReader(File.OpenRead(path));
        var metadata = image.GetMetadataReader();
        if (!metadata.IsAssembly)
            return "";
        return metadata.GetAssemblyDefinition().GetAssemblyName().FullName + "\n"
            + string.Join('\n', metadata.AssemblyReferences.Select(handle => metadata.GetAssemblyReference(handle).GetAssemblyName().FullName).Order(StringComparer.Ordinal));
    }

    private static bool WrittenBy(string path, LoggedTask task)
    {
        if (!File.Exists(path))
            return false;
        var time = File.GetLastWriteTimeUtc(path).Ticks;
        // Часы файловой системы отстают от часов процесса на тик ядра.
        return time >= task.Start - TimeSpan.TicksPerMillisecond * 20 && time <= task.End + TimeSpan.TicksPerMillisecond * 20;
    }

    private bool HoldsCommit(SideFile side)
    {
        if (commit.Length == 0)
            return false;
        var content = File.ReadAllBytes(ProjectPlans.Expand(side.Path, root)).AsSpan();
        // В версию иногда входит короткий коммит.
        return content.IndexOf(System.Text.Encoding.UTF8.GetBytes(commit[..7])) >= 0 || content.IndexOf(System.Text.Encoding.Unicode.GetBytes(commit[..7])) >= 0;
    }

    private static string[] Values(LoggedTask task, string name) =>
        task.Inputs.GetValueOrDefault(name) ?? task.Outputs.GetValueOrDefault(name) ?? [];

    // В большом решении сотни папок, а журнал называет одни и те же пути миллионы раз.
    private readonly Dictionary<string, bool> _isZone = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Folder, string Value), string[]> _paths = [];

    private bool IsZone(string path)
    {
        if (!_isZone.TryGetValue(path, out var known))
            _isZone[path] = known = _zones.Any(zone => path.StartsWith(zone, StringComparison.Ordinal));
        return known;
    }

    /// <summary>
    /// Чужой шаг проекта, который назвал эту сборку своим входом. Без такого шага неизвестно, кто изменил файл, и верить ему нельзя.
    /// </summary>
    private string? FinisherOf(string project, string assembly) =>
        log.Tasks.FirstOrDefault(task => task.Project == project && !IsOwn(task.Assembly) && task.Assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            && !task.Name.EndsWith("CollectInputs", StringComparison.Ordinal) && task.Inputs.Values.Any(items => items.Any(item => Paths(item, project).Contains(assembly))))?.Target
        ?? log.Skips.FirstOrDefault(skip => skip.Project == project && skip.Target != "_CreateAppHost" && !IsSdk(skip.TargetFile) && skip.Inputs.Any(item => Paths(item, project).Contains(assembly)))?.Target;

    /// <summary>
    /// Хеш всех файлов worktree, которые не видел ни один компилятор. Шаг после компилятора мог прочитать любой из них: настройки он ищет
    /// и в папке проекта, и выше.
    /// </summary>
    public static string Around(PlanFiles files, IEnumerable<(string[] Args, string Cwd)> compilations, string root, FileHashes hashes)
    {
        var read = compilations.SelectMany(one => FilesIn(one.Args, one.Cwd)).ToHashSet(StringComparer.Ordinal);
        return HashOf(string.Join('\n', files.Paths.Select(path => (path, Full: ProjectPlans.Expand(path, root))).Where(file => !read.Contains(file.Full) && File.Exists(file.Full))
            .Select(file => file.path + "\t" + hashes.Get(file.Full).Hash).Order(StringComparer.Ordinal)));
    }

    /// <summary>Просит ли аргумент компилятора записать файлы генераторов.</summary>
    public static bool IsGeneratedFolder(string arg) => arg.StartsWith("/generatedfilesout:", StringComparison.OrdinalIgnoreCase);

    /// <summary>Задача из SDK или из пакета, который приносит другую версию той же сборки SDK: имя и ключ подписи у них одни.</summary>
    private bool IsOwn(string assembly)
    {
        if (IsSdk(assembly))
            return true;
        if (_own.TryGetValue(assembly, out var known))
            return known;
        _tools ??= Directory.EnumerateDirectories(Path.Combine(dotnetRoot, "sdk")).Select(sdk => Path.Combine(sdk, "Sdks")).Where(Directory.Exists)
            .SelectMany(sdks => Directory.EnumerateFiles(sdks, "*.dll", SearchOption.AllDirectories)).ToLookup(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        return _own[assembly] = File.Exists(assembly) && KeyOf(assembly) is { Length: > 0 } key && _tools[Path.GetFileName(assembly)].Any(path => KeyOf(path) == key);

        static string? KeyOf(string path)
        {
            try
            {
                return System.Reflection.AssemblyName.GetAssemblyName(path) is var name && name.GetPublicKeyToken() is { Length: > 0 } token ? $"{name.Name} {Convert.ToHexString(token)}" : null;
            }
            catch (Exception e) when (e is IOException or BadImageFormatException)
            {
                return null;
            }
        }
    }

    private readonly Dictionary<string, bool> _own = new(StringComparer.Ordinal);
    private ILookup<string, string>? _tools;

    private bool IsSdk(string path) => path.StartsWith(dotnetRoot, StringComparison.OrdinalIgnoreCase);

    private static string? Resolve(string item, string project)
    {
        if (item.Length is 0 or > 1000 || item.AsSpan().IndexOfAny("\n\r\t*?|<>\"") >= 0)
            return null;
        try
        {
            return Path.GetFullPath(Path.DirectorySeparatorChar == '/' ? item.Replace('\\', '/') : item, Path.GetDirectoryName(project) is { Length: > 0 } folder ? folder : "/");
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Пути, которые называет значение параметра: само значение или список через точку с запятой.</summary>
    private string[] Paths(string value, string project)
    {
        var key = (Path.GetDirectoryName(project) ?? "", value);
        return _paths.TryGetValue(key, out var known) ? known : _paths[key] = [.. PathsIn(value, project)];
    }

    private static IEnumerable<string> PathsIn(string value, string project)
    {
        foreach (var part in value.Contains(';') ? value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [value])
        {
            // Слово без точки и разделителя — это значение вроде true, а не файл.
            if (part.AsSpan().IndexOfAny("/\\.") >= 0 && Resolve(part, project) is { } path)
                yield return path;
        }
    }

    private string Portable(string value) => WorktreeFiles.Move(value, root, ProjectPlans.RootMark);

    private CopiedFile Portable(CopiedFile copy) => new(Portable(copy.Source), Portable(copy.Target));

    private string Shown(string path) => path.StartsWith(_inside, StringComparison.Ordinal) ? path[_inside.Length..] : path;

    private static string Name(string project) => Path.GetFileNameWithoutExtension(project);

    private static string Shorten(string text) => text.ReplaceLineEndings(" ") is { Length: > 100 } line ? line[..100] + "…" : text.ReplaceLineEndings(" ");
}
