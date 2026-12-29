using System.Runtime.CompilerServices;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Execution;

namespace Sfah.Engine;

/// <summary>
/// Стоковый исполнитель задач. Элемент, который задача вернула из отдельного процесса, приносит с собой %(RecursiveDir) входа. У задачи в самом
/// процессе он там пуст, и путь вида %(RelativeDir)%(RecursiveDir) получался бы другим, чем у dotnet build. Сама это значение задаёт только CreateItem.
/// Задачи SDK, не готовые к потокам, работают в узлах отдельно от чужих: иначе прочитанное ими пришлось бы приписать чужой задаче. Чужие остаются на
/// прежних узлах, потому что напечатанное в консоль MSBuild берёт только у одного из них. Ошибка в выборе узла безопасна: чужую сборку видно в записях.
/// </summary>
internal sealed class EngineTaskBuilder(string sdk) : ITaskBuilder, IBuildComponent
{
    private const string Name = "RecursiveDir";

    /// <summary>Элементы, которым значение дала CreateItem. Их копия из другого процесса его сохраняет.</summary>
    private static readonly ConditionalWeakTable<ProjectInstance, HashSet<(string, string)>> Created = new();

    /// <summary>Столько прибавляется к номеру узла для задач SDK. Настоящие номера не больше числа потоков.</summary>
    private const int Apart = 1 << 20;

    private readonly TaskBuilder _stock = new();

    public void InitializeComponent(IBuildComponentHost host) => _stock.InitializeComponent(host);

    public void ShutdownComponent() => _stock.ShutdownComponent();

    public async Task<WorkUnitResult> ExecuteTask(TargetLoggingContext context, BuildRequestEntry entry, ITargetBuilderCallback callback, ProjectTargetInstanceChild task,
        TaskExecutionMode mode, Lookup inferred, Lookup executed, CancellationToken cancellationToken)
    {
        // CallTarget выполняет другие задачи внутри этой, поэтому прежний номер возвращается.
        var scheduled = entry.Request.ScheduledNodeId;
        entry.Request.ScheduledNodeId = scheduled % Apart + (task is ProjectTaskInstance named && IsForeign(entry.RequestConfiguration.Project, named.Name) ? 0 : Apart);
        WorkUnitResult result;
        try
        {
            result = await _stock.ExecuteTask(context, entry, callback, task, mode, inferred, executed, cancellationToken);
        }
        finally
        {
            entry.Request.ScheduledNodeId = scheduled;
        }
        if ((mode & TaskExecutionMode.ExecuteTaskAndGatherOutputs) != 0 && task is ProjectTaskInstance { Outputs.Count: > 0 } called)
            Clean(entry.RequestConfiguration.Project, called, executed);
        return result;
    }

    /// <summary>Объявлена ли задача с таким именем не из SDK. Спрашивать сам MSBuild нельзя: он загрузил бы и сборку задачи, до которой дело не дойдёт.</summary>
    private bool IsForeign(ProjectInstance project, string task) =>
        Foreign.GetValue(project.TaskRegistry, registry => registry.TaskRegistrations.Values.SelectMany(records => records)
            .Where(record => !Knowledge.IsStock(sdk, record.TaskFactoryAssemblyLoadInfo.AssemblyFile)).Select(record => Simple(record.RegisteredName)).ToHashSet(StringComparer.OrdinalIgnoreCase))
        .Contains(Simple(task));

    private static string Simple(string task) => task[(task.LastIndexOf('.') + 1)..];

    private static readonly ConditionalWeakTable<TaskRegistry, HashSet<string>> Foreign = new();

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
