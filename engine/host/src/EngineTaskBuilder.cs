using System.Runtime.CompilerServices;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Execution;

namespace Sfah.Engine;

/// <summary>
/// Стоковый исполнитель задач. Элемент, который задача вернула из отдельного процесса, приносит с собой %(RecursiveDir) входа. У задачи в самом
/// процессе он там пуст, и путь вида %(RelativeDir)%(RecursiveDir) получался бы другим, чем у dotnet build. Сама это значение задаёт только CreateItem.
/// </summary>
internal sealed class EngineTaskBuilder : ITaskBuilder, IBuildComponent
{
    private const string Name = "RecursiveDir";

    /// <summary>Элементы, которым значение дала CreateItem. Их копия из другого процесса его сохраняет.</summary>
    private static readonly ConditionalWeakTable<ProjectInstance, HashSet<(string, string)>> Created = new();

    private readonly TaskBuilder _stock = new();

    public void InitializeComponent(IBuildComponentHost host) => _stock.InitializeComponent(host);

    public void ShutdownComponent() => _stock.ShutdownComponent();

    public async Task<WorkUnitResult> ExecuteTask(TargetLoggingContext context, BuildRequestEntry entry, ITargetBuilderCallback callback, ProjectTargetInstanceChild task,
        TaskExecutionMode mode, Lookup inferred, Lookup executed, CancellationToken cancellationToken)
    {
        var result = await _stock.ExecuteTask(context, entry, callback, task, mode, inferred, executed, cancellationToken);
        if ((mode & TaskExecutionMode.ExecuteTaskAndGatherOutputs) != 0 && task is ProjectTaskInstance { Outputs.Count: > 0 } called)
            Clean(entry.RequestConfiguration.Project, called, executed);
        return result;
    }

    private static void Clean(ProjectInstance project, ProjectTaskInstance task, Lookup lookup)
    {
        var isCreator = task.Name.EndsWith("CreateItem", StringComparison.OrdinalIgnoreCase);
        foreach (var output in task.Outputs)
        {
            if (output is not ProjectTaskOutputItemInstance items || lookup.GetItems(items.ItemType) is not { } found)
                continue;
            foreach (var item in found)
            {
                if (item.DirectMetadataCount == 0 || item.GetMetadataValue(Name) is not { Length: > 0 } value)
                    continue;
                var created = Created.GetValue(project, static _ => []);
                lock (created)
                {
                    if (isCreator)
                        created.Add((item.EvaluatedInclude, value));
                    else if (!created.Contains((item.EvaluatedInclude, value)))
                        item.RemoveMetadata(Name);
                }
            }
        }
    }
}
