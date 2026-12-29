using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.SdkResolution;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;

namespace Sfah.Engine;

/// <summary>
/// Вычисляет проекты и выполняет цели. Правила MSBuild не переписаны: работают его собственные вычислитель и исполнитель целей из того же SDK,
/// но в одном долгоживущем процессе, с общими для всех worktree файлами SDK и с нашим компилятором.
/// </summary>
internal sealed class TargetHost(string sdk) : IDisposable
{
    private readonly BuildManager _manager = new("sfah");
    private ProjectCollection? _projects;

    // MSBuild 11 считает пути от папки потока сам, а процесс держит в пустой папке и проверяет, что тот её не сменил.
    private readonly bool _isParallel = Program.Version(sdk) >= 11 || Tracing.FollowThreads();

    public HostAnswer Build(HostOrder order)
    {
        if (order.Trace.Length > 0)
            Tracing.Rotate(order.Trace);
        var target = order.Projects[0];
        Enter(target, order.Cwd);
        var log = new BuildLog(sdk, order.Root);
        var console = new System.Text.StringBuilder();
        var loggers = new List<ILogger> { log };
        // Те же настройки, с которыми dotnet build запускает MSBuild, когда вывод идёт не в терминал.
        if (order.Verbosity.Length > 0)
            loggers.Add(new Microsoft.Build.Logging.ConsoleLogger(order.Verbosity == "quiet" ? LoggerVerbosity.Quiet : LoggerVerbosity.Minimal, text => console.Append(text), static _ => { }, static () => { })
            {
                Parameters = "ENABLEMPLOGGING;SHOWPROJECTFILE=TRUE" + (order.Summary ? ";Summary" : ""),
            });
        // Для замеров: полный журнал этой сборки, как у ключа -bl.
        if (Environment.GetEnvironmentVariable("SFAH_ENGINE_LOG") is { Length: > 0 } folder)
            loggers.Add(new Microsoft.Build.Logging.BinaryLogger { Parameters = $"LogFile={Path.Combine(folder, DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture))}.binlog;ProjectImports=None" });
        var outputs = new ProjectCollector();
        // Разобранные файлы SDK и пакетов остаются в памяти между сборками, MSBuild сверяет у них время записи.
        var projects = _projects ??= new ProjectCollection(null, null, null, ToolsetDefinitionLocations.Default, order.Cores, onlyLogCriticalEvents: false, loadProjectsReadOnly: true);
        ((IBuildComponentHost)_manager).RegisterFactory(BuildComponentType.TargetBuilder, _ => new EngineTargetBuilder(order.Compiler, order.CompileAll, sdk, outputs));
        ((IBuildComponentHost)_manager).RegisterFactory(BuildComponentType.TaskBuilder, _ => new EngineTaskBuilder(sdk));
        Factories(_manager).AddFactory(BuildComponentType.SdkResolverService, Resolvers, BuildComponentFactoryCollection.CreationPattern.CreateAlways);
        var parameters = new BuildParameters(projects)
        {
            MaxNodeCount = _isParallel ? order.Cores : 1, MultiThreaded = _isParallel && order.Cores > 1, EnableNodeReuse = true, Loggers = loggers,
            LogTaskInputs = true, UseSynchronousLogging = false, ResetCaches = true, UICulture = CultureInfo.CurrentUICulture,
        };
        var isBuilt = true;
        var (watch, restored) = (System.Diagnostics.Stopwatch.StartNew(), 0.0);
        _manager.BeginBuild(parameters);
        try
        {
            if (order.Restore)
            {
                // Так же восстанавливает пакеты и dotnet build: отдельным вычислением, после которого проекты читаются заново.
                var properties = new Dictionary<string, string?>(order.Properties!, StringComparer.OrdinalIgnoreCase)
                {
                    ["MSBuildRestoreSessionId"] = Guid.NewGuid().ToString("D"), ["MSBuildIsRestoring"] = "True",
                };
                // dotnet build -f восстанавливает пакеты для всех target framework.
                properties.Remove("TargetFramework");
                isBuilt = Run(new BuildRequestData(target, properties, null, ["Restore"], null,
                    BuildRequestDataFlags.ClearCachesAfterBuild | BuildRequestDataFlags.SkipNonexistentTargets
                    | BuildRequestDataFlags.IgnoreMissingEmptyAndInvalidImports | BuildRequestDataFlags.FailOnUnresolvedSdk));
                log.ForgetRestore();
                outputs.Clear();
                restored = watch.Elapsed.TotalSeconds;
            }
            if (isBuilt)
                isBuilt = Run(new BuildRequestData(target, order.Properties.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.OrdinalIgnoreCase), null, order.Targets, null));
        }
        finally
        {
            _manager.EndBuild();
        }
        var answer = log.Answer(isBuilt, outputs) with { Console = console.ToString(), RestoreSeconds = restored, Seconds = watch.Elapsed.TotalSeconds };
        // Иначе все проекты этой сборки остались бы в памяти до следующей.
        outputs.Clear();
        _manager.ResetCaches();
        return answer;

        bool Run(BuildRequestData request)
        {
            var result = _manager.BuildRequest(request);
            if (result.Exception is { } failure && !log.HasErrors)
                log.Add($"{target} : error : {failure.Message}");
            return result.OverallResult == BuildResultCode.Success;
        }
    }

    private IBuildComponent? _resolvers;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_componentFactories")]
    private static extern ref BuildComponentFactoryCollection Factories(BuildManager manager);

    /// <summary>
    /// Стоковая сборка вычисляет проекты в папке, из которой её вызвали: от неё зависит, станет ли `папка\` путём Unix. В потоках одного процесса MSBuild
    /// вместо этого берёт папку проекта. Эту службу он просит прямо перед вычислением, в том же потоке, а перед целями сам ставит папку проекта.
    /// </summary>
    private IBuildComponent Resolvers(BuildComponentType type)
    {
        // У потока, который проектов не собирает, своей папки нет, и заводить её незачем.
        if (Microsoft.Build.Framework.FileUtilities.CurrentThreadWorkingDirectory is { Length: > 0 })
            Microsoft.Build.Framework.FileUtilities.CurrentThreadWorkingDirectory = BuildParameters.StartupDirectory;
        if (_resolvers is { } known)
            return known;
        var made = MainNodeSdkResolverService.CreateComponent(type);
        return Interlocked.CompareExchange(ref _resolvers, made, null) ?? made;
    }

    /// <summary>Папка, из которой вызвали dotnet build: она видна проектам как MSBuildStartupDirectory.</summary>
    private static void Enter(string target, string cwd = "")
    {
        Environment.CurrentDirectory = cwd.Length > 0 ? cwd : Path.GetDirectoryName(target)!;
        BuildParameters.StartupDirectory = Environment.CurrentDirectory;
    }

    /// <summary>Свойства и элементы проектов без сборки. Проект с несколькими target framework даёт запись снаружи и по одной на каждый.</summary>
    public HostAnswer Evaluate(HostOrder order)
    {
        var projects = _projects ??= new ProjectCollection(null, null, null, ToolsetDefinitionLocations.Default, order.Cores, onlyLogCriticalEvents: false, loadProjectsReadOnly: true);
        var results = new List<HostEvaluation>();
        foreach (var path in order.Projects)
        {
            Enter(path);
            var outer = Load(path, order.Properties);
            results.Add(Describe(outer, order));
            if (outer.GetPropertyValue("TargetFramework").Length > 0)
                continue;
            foreach (var framework in outer.GetPropertyValue("TargetFrameworks").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase))
                results.Add(Describe(Load(path, new Dictionary<string, string>(order.Properties, StringComparer.OrdinalIgnoreCase) { ["TargetFramework"] = framework }), order));
        }
        return new HostAnswer { IsSuccess = true, Evaluations = [.. results] };

        ProjectInstance Load(string path, Dictionary<string, string> properties)
        {
            var instance = ProjectInstance.FromFile(path, new Microsoft.Build.Definition.ProjectOptions { GlobalProperties = properties, ProjectCollection = projects });
            string[] targets = [.. order.Targets.Where(instance.Targets.ContainsKey)];
            var errors = new ErrorList();
            if (targets.Length > 0 && !instance.Build(targets, [errors]))
                throw new InvalidOperationException($"{path}: {(errors.Texts.Count > 0 ? string.Join('\n', errors.Texts) : $"these targets failed: {string.Join(", ", targets)}")}");
            return instance;
        }
    }

    private static HostEvaluation Describe(ProjectInstance project, HostOrder order) => new()
    {
        Project = project.FullPath,
        Globals = new(project.GlobalProperties),
        Properties = order.PropertyNames.Length > 0
            ? order.PropertyNames.ToDictionary(name => name, project.GetPropertyValue)
            : project.Properties.ToDictionary(property => property.Name, property => property.EvaluatedValue),
        Items = (order.ItemTypes.Length > 0 ? order.ItemTypes : project.ItemTypes).ToDictionary(type => type, type => project.GetItems(type)
            .Select(item => new HostItem(item.EvaluatedInclude, item.MetadataNames.Except(FileUtilities, StringComparer.OrdinalIgnoreCase).ToDictionary(name => name, item.GetMetadataValue))).ToArray()),
        Imports = [.. project.ImportPaths],
    };

    /// <summary>Метаданные, которые MSBuild выводит из самого пути.</summary>
    private static readonly string[] FileUtilities =
        ["FullPath", "RootDir", "Filename", "Extension", "RelativeDir", "Directory", "RecursiveDir", "Identity", "ModifiedTime", "CreatedTime", "AccessedTime",
         "DefiningProjectFullPath", "DefiningProjectDirectory", "DefiningProjectName", "DefiningProjectExtension"];

    public void Dispose()
    {
        _manager.ShutdownAllNodes();
        _manager.Dispose();
    }

    /// <summary>Чем именно недовольны цели, которые собирают список пакетов.</summary>
    private sealed class ErrorList : ILogger
    {
        public List<string> Texts { get; } = [];
        public LoggerVerbosity Verbosity { get; set; } = LoggerVerbosity.Quiet;
        public string? Parameters { get; set; }

        public void Initialize(IEventSource eventSource) => eventSource.ErrorRaised += (_, error) => Texts.Add($"{error.File}({error.LineNumber}): error {error.Code}: {error.Message}");

        public void Shutdown()
        {
        }
    }
}
