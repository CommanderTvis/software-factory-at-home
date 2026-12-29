using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <inheritdoc cref="IProjectEvaluator"/>
internal sealed class ProjectEvaluator(Hosts hosts) : IProjectEvaluator
{
    /// <summary>Цели, которыми NuGet собирает свои входы: проекты и пакеты могут добавлять элементы в них.</summary>
    private static readonly string[] Targets =
    [
        "CollectPackageReferences", "CollectCentralPackageVersions", "CollectPackageDownloads", "CollectFrameworkReferences", "CollectNuGetAuditSuppressions", "CollectPrunePackageReferences",
        "_GetRestoreSettings",
    ];

    public HostEvaluation[] Evaluate(EvaluationOrder order, CancellationToken cancellationToken) => Ask(order, new Dictionary<string, string>(order.Properties), [], [], [], cancellationToken);

    public ProjectPackages[] GetPackages(EvaluationOrder order, CancellationToken cancellationToken)
    {
        // С теми же свойствами проекты вычисляет Restore: файлы, которые принесли сами пакеты, на список пакетов не влияют.
        var properties = new Dictionary<string, string>(order.Properties, StringComparer.OrdinalIgnoreCase) { ["ExcludeRestorePackageImports"] = "true" };
        string[] items = ["PackageReference", "PackageVersion", "PackageDownload", "_FrameworkReferenceForRestore", "ProjectReference", "PrunePackageReference", "NuGetAuditSuppress"];
        var evaluations = Ask(order, properties, ProjectPackages.PropertyNames, items, Targets, cancellationToken).ToLookup(evaluation => evaluation.Project, StringComparer.Ordinal);
        return [.. order.Projects.Select(project => Describe(project, [.. evaluations[project]]))];
    }

    private static ProjectPackages Describe(string project, HostEvaluation[] evaluations)
    {
        // У проекта с одним target framework внешнее вычисление и есть внутреннее.
        var outer = evaluations[0];
        var inner = evaluations.Length > 1 ? evaluations[1..] : evaluations;
        return new ProjectPackages
        {
            Project = project, Properties = outer.Properties, Imports = [.. evaluations.SelectMany(evaluation => evaluation.Imports).Append(project).Distinct(StringComparer.Ordinal)],
            Frameworks = [.. inner.Select(evaluation => new FrameworkPackages
            {
                Framework = evaluation.Properties["TargetFramework"], Properties = evaluation.Properties,
                PackageReferences = Items(evaluation, "PackageReference"), PackageVersions = Items(evaluation, "PackageVersion"), PackageDownloads = Items(evaluation, "PackageDownload"),
                FrameworkReferences = Items(evaluation, "_FrameworkReferenceForRestore"), ProjectReferences = Items(evaluation, "ProjectReference"),
                PrunedPackages = Items(evaluation, "PrunePackageReference"), AuditSuppressions = Items(evaluation, "NuGetAuditSuppress"),
            })],
        };
    }

    private static ProjectItem[] Items(HostEvaluation evaluation, string type) => [.. evaluation.Items[type].Select(item => new ProjectItem(item.Include, item.Metadata))];

    private HostEvaluation[] Ask(EvaluationOrder order, Dictionary<string, string> properties, string[] names, string[] items, string[] targets, CancellationToken cancellationToken)
    {
        if (order.Projects.Length == 0)
            return [];
        var path = hosts.NewAnswer();
        try
        {
            HostAnswer? Once() => hosts.Use(order.Environment, Path.GetDirectoryName(order.Projects[0])!, process =>
            {
                var found = process.Ask(new HostOrder
                {
                    Op = "evaluate", Answer = path, Projects = order.Projects, Properties = properties, PropertyNames = names, ItemTypes = items, Targets = targets,
                }, cancellationToken);
                var read = found.Error is null ? hosts.Variables.In(found.Evaluations.SelectMany(one => one.Imports.Append(one.Project)).Distinct(StringComparer.Ordinal), []) : Variables.Everything;
                return hosts.Accepts(process, order.Environment, read) ? found : null;
            }, cancellationToken);
            // Второй раз процесс уже запущен с окружением этого заказа.
            var answer = Once() ?? Once() ?? throw new InvalidOperationException("the process that evaluates projects does not see the environment");
            return answer.Error is null ? answer.Evaluations : throw new InvalidOperationException(answer.Error);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
