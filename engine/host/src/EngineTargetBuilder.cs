using System.Collections.Concurrent;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;

namespace Sfah.Engine;

/// <summary>Проекты, которые прошли через исполнитель целей, и куда они положили результат.</summary>
internal sealed class ProjectCollector
{
    private readonly ConcurrentDictionary<(string, string), HostOutput> _outputs = new();

    /// <summary>По номеру конфигурации: под ним проект стоит и в событиях.</summary>
    public ConcurrentDictionary<int, ProjectInstance> Projects { get; } = new();

    public HostOutput[] Outputs => [.. _outputs.Values.OrderBy(o => o.Project, StringComparer.Ordinal).ThenBy(o => o.Framework, StringComparer.Ordinal)];

    public void Clear()
    {
        _outputs.Clear();
        Projects.Clear();
    }

    public void AddOutput(ProjectInstance project)
    {
        if (project.GetPropertyValue("TargetPath") is not { Length: > 0 } assembly)
            return;
        assembly = Path.GetFullPath(assembly, project.Directory);
        var output = new HostOutput(project.FullPath, project.GetPropertyValue("TargetFramework"), Path.GetDirectoryName(assembly)!, assembly);
        _outputs[(output.Project, output.Framework)] = output;
    }
}

/// <summary>Стоковый исполнитель целей, перед которым проект получает наш компилятор.</summary>
internal sealed class EngineTargetBuilder(string compiler, bool compileAll, string sdk, ProjectCollector projects) : ITargetBuilder, IBuildComponent
{
    private readonly TargetBuilder _stock = new();

    public void InitializeComponent(IBuildComponentHost host) => _stock.InitializeComponent(host);

    public void ShutdownComponent() => _stock.ShutdownComponent();

    public async Task<BuildResult> BuildTargets(ProjectLoggingContext context, BuildRequestEntry entry, IRequestBuilderCallback callback,
        (string name, TargetBuiltReason reason)[] targets, Lookup lookup, CancellationToken cancellationToken)
    {
        var project = entry.RequestConfiguration.Project;
        projects.Projects[entry.RequestConfiguration.ConfigurationId] = project;
        if (compiler.Length > 0)
            Redirect(project);
        // Несуществующий файл среди результатов CoreCompile. Так же компилятор вызывают Visual Studio и dotnet msbuild с ProvideCommandLineArgs.
        if (compileAll && project.GetPropertyValue("NonExistentFile").Length == 0)
            project.SetProperty("NonExistentFile", Path.Combine("__NonExistentSubDir__", "__NonExistentFile__"));
        if (Fault.WrongCondition)
            project.SetProperty("DefineConstants", project.GetPropertyValue("DefineConstants") + ";LOUD");
        if (Fault.IgnoredTarget && project.FullPath.EndsWith(".csproj", StringComparison.Ordinal))
            foreach (var name in project.Targets.Where(pair => pair.Value.FullPath == project.FullPath).Select(pair => pair.Key).ToArray())
            {
                project.RemoveTarget(name);
                project.AddTarget(name, "false", "", "", "", "", "", "", "", parentProjectSupportsReturnsAttribute: false);
            }
        var result = await _stock.BuildTargets(context, entry, callback, targets, lookup, cancellationToken);
        if (result.OverallResult == BuildResultCode.Success && targets.Any(target => target.name.Equals("Build", StringComparison.OrdinalIgnoreCase))
            && project.GetPropertyValue("IsCrossTargetingBuild") != "true")
            projects.AddOutput(project);
        return result;
    }

    /// <summary>То же, что делает подключённый через <c>sfah link</c> файл, но после вычисления: на свойства проекта подмена не влияет.</summary>
    private void Redirect(ProjectInstance project)
    {
        // Сервер компилятора SDK остался бы в памяти.
        if (project.GetPropertyValue("UseSharedCompilation") is "" or "true")
            project.SetProperty("UseSharedCompilation", "false");
        if (!project.FullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || project.GetPropertyValue("CscToolExe").Length > 0 || project.GetPropertyValue("CscToolPath").Length > 0
            || project.GetPropertyValue("RoslynCompilerType") == "Custom")
            return;
        project.SetProperty("CscToolPath", Path.GetDirectoryName(compiler)!);
        project.SetProperty("CscToolExe", Path.GetFileName(compiler));
        var environment = project.GetPropertyValue("CscEnvironment");
        project.SetProperty("CscEnvironment", (environment.Length > 0 ? environment + ";" : "") + "SFAH_SDK_DIR=" + sdk);
    }
}
