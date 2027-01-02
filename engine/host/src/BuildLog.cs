using Microsoft.Build.Execution;
using Microsoft.Build.Framework;

namespace Sfah.Engine;

/// <summary>Слушает события сборки: сообщения для пользователя, команды csc, копии и то, какие задачи и цели могли читать какие файлы.</summary>
internal sealed class BuildLog(string sdk, string root) : ILogger
{
    public LoggerVerbosity Verbosity { get; set; } = LoggerVerbosity.Diagnostic;
    public string? Parameters { get; set; }
    public bool HasErrors { get; private set; }

    private readonly string _root = root + Path.DirectorySeparatorChar;
    private readonly List<string> _messages = [];

    /// <summary>Строки, которые повторит и следующая сборка, и цели, чьи задачи их сказали. Свежую цель стоковая сборка пропустит, и её строк не будет.</summary>
    private readonly List<(string Text, (int Instance, string Name) Target)> _lasting = [];
    private readonly List<(HostLine Line, (int Instance, string Name) Target)> _said = [];
    private readonly List<(string Text, bool IsTest, (int Instance, string Name) Target, string Owner, bool IgnoresExitCode)> _commands = [];
    private readonly HashSet<string> _known = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _projects = [], _owners = [];
    private readonly Dictionary<(int, int), Running> _tasks = [];
    private readonly Dictionary<(int, int), string> _targets = [];
    private readonly HashSet<(int Instance, string Target, string File)> _started = [];
    private readonly List<HostCompilation> _compilations = [];
    private readonly HashSet<(string From, string To)> _pairs = [], _references = [];
    private readonly Dictionary<string, string> _readers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HostHash> _hashes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hiding = new(StringComparer.Ordinal), _gitReaders = new(StringComparer.Ordinal), _skipped = new(StringComparer.Ordinal);
    private readonly HashSet<(int Instance, string Target)> _passed = [], _copying = [];
    private readonly HashSet<string> _markers = new(StringComparer.Ordinal), _assemblies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HostStep> _steps = new(StringComparer.Ordinal);
    private bool _knowsBranch;
    /// <summary>По сборке: какая из её задач встретилась первой.</summary>
    private readonly Dictionary<string, string> _isolated = new(StringComparer.Ordinal);
    private readonly HashSet<string> _compileInputs = new(StringComparer.Ordinal), _uncertain = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _ownerFiles = new(StringComparer.Ordinal);

    private sealed record Running(string Name, bool IsStock, bool IsIsolated, string Project, string Owner, string Assembly, (int Instance, string Name) Target)
    {
        /// <summary>Движок повторит её сам, поэтому нужны все параметры.</summary>
        public bool IsStep { get; } = !IsStock && Knowledge.IsStep(Name, Assembly);

        public bool IgnoresExitCode { get; set; }

        public Dictionary<string, string[]> Named { get; } = [];
    }

    public void Initialize(IEventSource source) => source.AnyEventRaised += (_, e) => Take(e);

    public void Shutdown()
    {
    }

    /// <summary>Восстановление пакетов на вопросы о сборке не отвечает.</summary>
    public void ForgetRestore()
    {
        lock (_messages)
        {
            _said.Clear();
            _readers.Clear();
            _knowsBranch = false;
            _pairs.Clear();
            _references.Clear();
            _started.Clear();
            _uncertain.Clear();
            _isolated.Clear();
            _hashes.Clear();
            _hiding.Clear();
            _gitReaders.Clear();
            _skipped.Clear();
            _passed.Clear();
            _copying.Clear();
            _steps.Clear();
            _commands.Clear();
            _ownerFiles.Clear();
        }
    }

    private void Own(string owner, string path)
    {
        if (owner.Length == 0 || !path.StartsWith(_root, StringComparison.Ordinal))
            return;
        if (!_ownerFiles.TryGetValue(owner, out var set))
            _ownerFiles[owner] = set = new(StringComparer.Ordinal);
        set.Add(path);
    }

    public void Add(string message, bool isLasting = false, (int, string) target = default)
    {
        lock (_messages)
        {
            if (!_known.Add(message))
                return;
            _messages.Add(message);
            if (isLasting)
                _lasting.Add((message, target));
        }
    }

    public HostAnswer Answer(bool isBuilt, ProjectCollector projects)
    {
        lock (_messages)
        {
            if (isBuilt)
                Inspect(projects);
            var fresh = new Dictionary<(int, string), string[]?>();
            // Что цель объявила результатом, если следующая стоковая сборка сочтёт её свежей. null: выполнит снова.
            string[]? Fresh((int Instance, string Name) at) => fresh.TryGetValue(at, out var known) ? known : fresh[at] = FreshOutputs(projects, at);
            static string[][] Pairs(HashSet<(string From, string To)> pairs) => [.. pairs.Select(pair => new[] { pair.From, pair.To })];
            return new HostAnswer
            {
                IsSuccess = isBuilt, Messages = [.. _messages], Lasting = [.. _lasting.Where(line => Fresh(line.Target) is null).Select(line => line.Text)], Said = [.. _said.Where(line => Fresh(line.Target) is null).Select(line => line.Line)],
                Commands = [.. _commands.Select(one => new HostCommand(one.Text, one.IsTest, Fresh(one.Target) is null, Fresh(one.Target) ?? [], one.Owner, one.IgnoresExitCode))], Compilations = [.. _compilations], CompileInputs = [.. _compileInputs],
                Copies = Pairs(_pairs), ReferenceCopies = Pairs(_references), Readers = _readers, Uncertain = [.. _uncertain], KnowsBranch = _knowsBranch, Isolated = [.. _isolated.Select(pair => new[] { pair.Value, pair.Key })], Outputs = projects.Outputs,
                Scopes = isBuilt ? CollectScopes(projects) : [],
                Hashes = [.. _hashes.Values], Hiding = [.. _hiding], Skipped = [.. _skipped], Steps = [.. _steps.Values], Markers = [.. _markers], GitReaders = [.. _gitReaders],
                Imported = [.. projects.Projects.Values.SelectMany(project => project.ImportPaths.Append(project.FullPath)).Distinct(StringComparer.Ordinal)], TaskAssemblies = [.. _assemblies],
                Imports = [.. projects.Projects.Values.SelectMany(project => project.ImportPaths.Append(project.FullPath)).Where(path => path.StartsWith(_root, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal)],
            };
        }
    }

    private HostScope[] CollectScopes(ProjectCollector projects)
    {
        var outputsByProject = projects.Outputs.ToLookup(output => output.Project, output => output.Directory, StringComparer.Ordinal);
        var result = new List<HostScope>();
        foreach (var group in projects.Projects.Values
            .Where(project => project.FullPath.StartsWith(_root, StringComparison.Ordinal) && Path.GetExtension(project.FullPath).ToLowerInvariant() is ".csproj" or ".vbproj" or ".fsproj")
            .GroupBy(project => project.FullPath, StringComparer.Ordinal))
        {
            var projectPath = group.Key;
            var projectDir = (Path.GetDirectoryName(projectPath) ?? "") + Path.DirectorySeparatorChar;
            var imports = new HashSet<string>(StringComparer.Ordinal);
            var references = new HashSet<string>(StringComparer.Ordinal);
            var outputs = new HashSet<string>(outputsByProject[projectPath], StringComparer.Ordinal);
            var touchedFiles = _ownerFiles.TryGetValue(projectPath, out var owned) ? new HashSet<string>(owned, StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
            var touchedFolders = new HashSet<string>(StringComparer.Ordinal);
            foreach (var project in group)
            {
                foreach (var file in project.ImportPaths.Append(project.FullPath))
                    if (file.StartsWith(_root, StringComparison.Ordinal))
                        imports.Add(file);
                foreach (var item in project.GetItems("ProjectReference"))
                    if (Full(item.EvaluatedInclude, project.FullPath) is { } target)
                        references.Add(target);
                foreach (var prop in new[] { "OutDir", "OutputPath", "IntermediateOutputPath", "BaseIntermediateOutputPath" })
                    if (project.GetPropertyValue(prop) is { Length: > 0 } dir && Full(dir, project.FullPath) is { } fullDir)
                        outputs.Add(Path.TrimEndingDirectorySeparator(fullDir));
                foreach (var item in project.Items)
                    if (Full(item.EvaluatedInclude, project.FullPath) is { } itemPath && !itemPath.StartsWith(projectDir, StringComparison.Ordinal))
                    {
                        touchedFiles.Add(itemPath);
                        if (Path.GetDirectoryName(itemPath) is { } parent && parent.StartsWith(_root, StringComparison.Ordinal))
                            touchedFolders.Add(parent);
                    }
            }
            result.Add(new HostScope(projectPath, [.. imports], [.. references], [.. outputs], [.. touchedFiles], [.. touchedFolders]));
        }
        return [.. result.OrderBy(scope => scope.Project, StringComparer.Ordinal)];
    }

    private string[]? FreshOutputs(ProjectCollector projects, (int Instance, string Name) at)
    {
        if (at.Name is null || !projects.Projects.TryGetValue(at.Instance, out var project) || !project.Targets.TryGetValue(at.Name, out var target) || string.IsNullOrEmpty(target.Inputs) || string.IsNullOrEmpty(target.Outputs)
            || Knowledge.Inputs(project, target) is not { Length: > 0 } || Knowledge.Outputs(project, target) is not { Length: > 0 } outputs)
            return null;
        string[] files = [.. outputs.Select(output => Path.GetFullPath(output.Replace('\\', '/'), Path.GetDirectoryName(project.FullPath) ?? "/"))];
        return files.All(File.Exists) ? files : null;
    }

    /// <summary>
    /// Входы целей берутся из самих проектов: если цель выполнялась не для всех своих входов, событие назовёт только часть.
    /// </summary>
    private void Inspect(ProjectCollector projects)
    {
        foreach (var (instance, name) in _passed)
        {
            // Файл цели событие не называет. Проект, которого уже нет, мог содержать что угодно.
            var file = projects.Projects.TryGetValue(instance, out var project) && project.Targets.TryGetValue(name, out var target) ? target.FullPath ?? "" : "";
            if (!IsStock(file))
                _skipped.Add($"the target {name} of {file}");
        }
        foreach (var (instance, name, file) in _started)
        {
            if (!projects.Projects.TryGetValue(instance, out var project))
                continue;
            if (name == "_CopyOutOfDateSourceItemsToOutputDirectory" && IsStock(file))
            {
                var folder = project.GetPropertyValue("OutDir");
                foreach (var item in project.GetItems("_SourceItemsToCopyToOutputDirectory"))
                    AddPair(_pairs, item.EvaluatedInclude, folder + item.GetMetadataValue("TargetPath"), project.FullPath, project.FullPath);
                continue;
            }
            if (_copying.Contains((instance, name)) && !IsStock(file) && project.Targets.TryGetValue(name, out var copying) && !string.IsNullOrEmpty(copying.Inputs))
                _markers.UnionWith((Knowledge.Outputs(project, copying) ?? []).Select(output => Full(output, project.FullPath)).OfType<string>());
            if (Knowledge.IsCovered(name, file, IsStock(file)) || !project.Targets.TryGetValue(name, out var target) || string.IsNullOrEmpty(target.Inputs))
                continue;
            if (Knowledge.Inputs(project, target) is not { } inputs)
            {
                _uncertain.Add($"the target {name} of {file}");
                continue;
            }
            foreach (var input in inputs)
                if (Full(input, project.FullPath) is { } path)
                {
                    _readers.TryAdd(path, (name == Knowledge.StepTarget ? HostStep.Mark : "@") + name);
                    Own(project.FullPath, path);
                }
        }
        foreach (var (project, file) in projects.Projects.Values.Distinct().SelectMany(project => project.ImportPaths.Append(project.FullPath).Where(path => !IsStock(path)).Distinct(StringComparer.Ordinal).Select(file => (project, file))))
        {
            // Пакет хранит имя ветки в своём описании.
            _knowsBranch |= Knowledge.MentionsBranch(file) || project.GetPropertyValue("GeneratePackageOnBuild").Equals("true", StringComparison.OrdinalIgnoreCase);
            if (Knowledge.HashesInEvaluation(file))
                _hiding.Add($"a property function in {file}");
            if (Knowledge.IsXunitEntryPoint(file))
                AddHash(HostHash.Xunit, ignoresCase: false, [project.FullPath], Knowledge.XunitSpace(project.FullPath));
            foreach (var read in Knowledge.ReadsInEvaluation(project, file))
            {
                if (read is null)
                    _uncertain.Add($"a property function in {file}");
                else if (Full(read, project.FullPath) is { } path)
                {
                    _readers.TryAdd(path, $"a property function in {file}");
                    Own(project.FullPath, path);
                }
            }
        }
    }

    private bool IsStock(string? file) => Knowledge.IsStock(sdk, file);

    private void Take(BuildEventArgs e)
    {
        var at = e.BuildEventContext;
        lock (_messages)
        {
            switch (e)
            {
                case BuildErrorEventArgs x:
                    HasErrors = true;
                    Add(Line(x.File, x.LineNumber, x.ColumnNumber, "error", x.Code, x.Message, x.ProjectFile));
                    break;
                case BuildWarningEventArgs x:
                    var warning = Line(x.File, x.LineNumber, x.ColumnNumber, "warning", x.Code, x.Message, x.ProjectFile);
                    var source = at is null ? null : _tasks.GetValueOrDefault((at.ProjectContextId, at.TaskId));
                    var isLasting = source?.Name != "Csc";
                    Add(warning, isLasting, source?.Target ?? default);
                    if (isLasting)
                        _said.Add((new HostLine(warning, IsWarning: true), source?.Target ?? default));
                    break;
                case ProjectStartedEventArgs x when at is not null:
                    var projectFile = x.ProjectFile ?? "";
                    _projects[at.ProjectContextId] = projectFile;
                    _owners[at.ProjectContextId] = Path.GetExtension(projectFile).ToLowerInvariant() is ".csproj" or ".vbproj" or ".fsproj"
                        ? projectFile
                        : x.ParentProjectBuildEventContext is { } parent ? _owners.GetValueOrDefault(parent.ProjectContextId, "") : "";
                    break;
                case TargetStartedEventArgs x when at is not null:
                    _targets[(at.ProjectContextId, at.TargetId)] = x.TargetName;
                    _started.Add((at.ProjectInstanceId, x.TargetName, x.TargetFile ?? ""));
                    break;
                case TargetSkippedEventArgs { SkipReason: TargetSkipReason.OutputsUpToDate } x when at is not null:
                    _passed.Add((at.ProjectInstanceId, x.TargetName));
                    break;
                case TaskStartedEventArgs x when at is not null:
                    var isStock = IsStock(x.TaskAssemblyLocation);
                    var powers = isStock ? default : Knowledge.PowersOf(x.TaskName, x.TaskAssemblyLocation ?? "");
                    var owner = _owners.GetValueOrDefault(at.ProjectContextId, "");
                    if (HostCommand.RunsTests(x.TaskName))
                        _commands.Add((x.TaskName, true, (at.ProjectInstanceId, _targets.GetValueOrDefault((at.ProjectContextId, at.TargetId), "")), owner, false));
                    // О том, что читала задача в отдельном процессе, расскажет слежка, а этой читать нечем.
                    _tasks[(at.ProjectContextId, at.TaskId)] = new Running(x.TaskName, isStock, !isStock && (!powers.Reads || Knowledge.IsIsolated(x.TaskAssemblyLocation ?? "")), _projects.GetValueOrDefault(at.ProjectContextId, ""), owner, isStock ? "" : x.TaskAssemblyLocation ?? "",
                        (at.ProjectInstanceId, _targets.GetValueOrDefault((at.ProjectContextId, at.TargetId), "")));
                    if (isStock)
                        break;
                    _assemblies.Add(x.TaskAssemblyLocation ?? "");
                    var name = $"the task {x.TaskName} of {x.TaskAssemblyLocation}";
                    if (powers is { Hashes: true, Leaves: true })
                        _hiding.Add(name);
                    if (powers.AsksGit)
                        _gitReaders.Add(name);
                    if (!powers.Reads)
                        break;
                    if (x.TaskAssemblyLocation is { Length: > 0 } assembly && Knowledge.IsIsolated(assembly))
                        _isolated.TryAdd(assembly, x.TaskName);
                    else
                        _uncertain.Add(name);
                    break;
                case TaskCommandLineEventArgs x when at is not null && x.TaskName == "Csc" && _tasks.TryGetValue((at.ProjectContextId, at.TaskId), out var csc):
                    _compilations.Add(new HostCompilation(csc.Project, Path.GetDirectoryName(csc.Project) ?? "", x.CommandLine ?? ""));
                    break;
                case TaskCommandLineEventArgs x when at is not null && x.TaskName == "Exec" && _tasks.TryGetValue((at.ProjectContextId, at.TaskId), out var command):
                    _commands.Add((x.CommandLine ?? "", false, command.Target, command.Owner, command.IgnoresExitCode));
                    break;
                case TaskParameterEventArgs { Kind: TaskParameterMessageKind.SkippedTargetInputs } x when at is not null
                    && _targets.GetValueOrDefault((at.ProjectContextId, at.TargetId)) == "CoreCompile":
                    foreach (var item in x.Items)
                        if (Full(Name(item), _projects.GetValueOrDefault(at.ProjectContextId, "")) is { } path)
                            _compileInputs.Add(path);
                    break;
                case TaskParameterEventArgs { Kind: TaskParameterMessageKind.TaskInput } x when at is not null && _tasks.TryGetValue((at.ProjectContextId, at.TaskId), out var task):
                    if (task.Assembly.Length > 0 && x.Items.Cast<object>().Any(item => Knowledge.HidesPath(task.Assembly, x.ParameterName, Name(item))))
                        _hiding.Add($"the task {task.Name} of {task.Assembly}");
                    Remember(task, x);
                    break;
                // Команды и параметры задач тоже сообщения, но при такой подробности их не печатают.
                case BuildMessageEventArgs { Importance: MessageImportance.High, Message: { } text } and not (TaskCommandLineEventArgs or TaskParameterEventArgs)
                    when (at is null ? null : _tasks.GetValueOrDefault((at.ProjectContextId, at.TaskId))) is var speaker && speaker?.Name != "Csc":
                    _said.Add((new HostLine(text, IsWarning: false), speaker?.Target ?? default));
                    break;
                case TaskFinishedEventArgs when at is not null && _tasks.Remove((at.ProjectContextId, at.TaskId), out var finished):
                    Finish(finished);
                    break;
            }
        }
    }

    private void Remember(Running task, TaskParameterEventArgs parameter)
    {
        if (task is { IsStock: true, Name: "Exec" } && parameter.ParameterName == "IgnoreExitCode")
            task.IgnoresExitCode |= parameter.Items.Cast<object>().Any(item => Name(item).Equals("true", StringComparison.OrdinalIgnoreCase));
        if (task is { IsStock: true, Name: "Copy" or "CopyRefAssembly" })
        {
            task.Named[parameter.ParameterName] = [.. parameter.Items.Cast<object>().Select(Name)];
            return;
        }
        if (task is { IsStock: true, Name: "Hash" })
            task.Named[parameter.ParameterName] = [.. parameter.Items.Cast<object>().Select(Name)];
        if (task is { IsStock: true, Name: "ProduceContentAssets" } && parameter.ParameterName == "ContentPreprocessorValues")
            task.Named[parameter.ParameterName] = [.. parameter.Items.OfType<ITaskItem>().GroupBy(item => item.ItemSpec).Select(same => same.First()).OrderBy(item => item.ItemSpec).SelectMany(item => new[] { item.ItemSpec, item.GetMetadata("Value") })];
        if (task.IsStep)
        {
            // Путь может быть и относительным.
            var isPath = parameter.ParameterName is "TargetAssembly" or HostStep.References or "AssemblyOriginatorKeyFile";
            task.Named[parameter.ParameterName] = [.. parameter.Items.Cast<object>().Select(Name).Select(value => isPath && value.Length > 0 ? Path.GetFullPath(value, Path.GetDirectoryName(task.Project) ?? "/") : value)];
            // За ссылками следит тот, кто повторяет задачу: ему видно, поменялись ли их открытые члены.
            if (parameter.ParameterName == HostStep.References)
                return;
        }
        // Что из переданного такая задача прочитала на самом деле, известно от слежки.
        else if (task.IsIsolated)
        {
            return;
        }
        var mark = task.IsStep ? parameter.ParameterName == "TargetAssembly" ? HostStep.Mark : "" : !task.IsStock ? "" : Knowledge.ReadsTypesOnly(task.Name, parameter.ParameterName) ? "=" : Knowledge.ReadsVersionsOnly(task.Name) ? "~" : "";
        foreach (var item in parameter.Items)
            if (Full(Name(item), task.Project) is { } path && Knowledge.ReadsContent(task.Name, task.IsStock, path, task.Project))
            {
                Own(task.Owner, path);
                if (Strength(mark) >= (_readers.TryGetValue(path, out var known) ? Strength(known) : 0))
                    _readers[path] = mark + task.Name;
            }
    }

    private void Finish(Running task)
    {
        string[] Values(string name) => task.Named.GetValueOrDefault(name) ?? [];
        if (task.IsStep && Values("TargetAssembly") is [var weaved])
            _steps[weaved] = new HostStep(task.Project, task.Name, task.Assembly, weaved, [.. task.Named.Where(pair => pair.Value.Length > 0).Select(pair => pair.Value.Prepend(pair.Key).ToArray())]);
        if (!task.IsStock)
            return;
        if (task.Name == "Hash")
        {
            var (items, ignoresCase) = (Values("ItemsToHash"), Values("IgnoreCase").FirstOrDefault()?.Equals("true", StringComparison.OrdinalIgnoreCase) == true);
            if (items.Any(item => item.Contains(root, StringComparison.Ordinal) || Knowledge.HasCommit(item)))
                AddHash(HostHash.Task, ignoresCase, items, Knowledge.Hash(items, ignoresCase));
        }
        else if (task.Name == "ProduceContentAssets")
        {
            if (Values("ContentPreprocessorValues") is var values && values.Any(value => value.Contains(root, StringComparison.Ordinal) || Knowledge.HasCommit(value)))
                AddHash(HostHash.Content, ignoresCase: false, values, Knowledge.ContentHash(values));
        }
        else if (task.Name == "CopyRefAssembly")
        {
            foreach (var (from, to) in Values("SourcePath").Zip(Values("DestinationPath")))
                AddPair(_references, from, to, task.Project, task.Owner);
        }
        else if (task.Name == "Copy")
        {
            _copying.Add(task.Target);
            var (sources, destinations, folder) = (Values("SourceFiles"), Values("DestinationFiles"), Values("DestinationFolder").FirstOrDefault() ?? "");
            for (var i = 0; i < sources.Length; i++)
                AddPair(_pairs, sources[i], i < destinations.Length ? destinations[i] : Path.Combine(folder, Path.GetFileName(sources[i].Replace('\\', '/'))), task.Project, task.Owner);
            // Папку целиком копирует тот же вызов, но состав её он не называет.
            foreach (var directory in Values("SourceFolders"))
                _uncertain.Add($"a copy of the folder {directory}");
        }
    }

    private void AddHash(string kind, bool ignoresCase, string[] items, string value) => _hashes[value] = new HostHash(kind, ignoresCase, items, value);

    private void AddPair(HashSet<(string, string)> pairs, string from, string to, string project, string owner)
    {
        if (Full(from, project) is { } source && Full(to, project) is { } destination && source != destination)
        {
            pairs.Add((source, destination));
            Own(owner, source);
            Own(owner, destination);
        }
    }

    /// <summary>Из нескольких читателей файла важен самый внимательный.</summary>
    private static int Strength(string reader) => reader.Length == 0 || reader[0] is not ('=' or '~') ? 3 : reader[0] == '=' ? 2 : 1;

    // Задача может положить в список и null.
    private static string Name(object? item) => item is ITaskItem known ? known.ItemSpec ?? "" : item?.ToString() ?? "";

    /// <summary>Полный путь файла этого worktree. Всё остальное движку неинтересно.</summary>
    private string? Full(string value, string project)
    {
        if (value.Length is 0 or > 1000 || value.AsSpan().IndexOfAny("\n\0;<>|") >= 0)
            return null;
        try
        {
            var path = Path.GetFullPath(Path.DirectorySeparatorChar == '/' ? value.Replace('\\', '/') : value, Path.GetDirectoryName(project) ?? "/");
            return path.StartsWith(_root, StringComparison.Ordinal) ? path : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string Line(string? file, int line, int column, string kind, string? code, string? message, string? project)
    {
        var place = string.IsNullOrEmpty(file) ? "MSBUILD" : line > 0 ? $"{(Path.IsPathRooted(file) || project is null ? file : Path.GetFullPath(file, Path.GetDirectoryName(project)!))}({line},{column})" : file;
        return $"{place}: {kind} {code}: {message}{(string.IsNullOrEmpty(project) ? "" : $" [{project}]")}";
    }
}
