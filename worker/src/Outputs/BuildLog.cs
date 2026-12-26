using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Build.Framework;

namespace Sfah.Worker;

/// <summary>Одна выполненная задача MSBuild с её параметрами.</summary>
/// <param name="Assembly">Сборка, из которой взята задача.</param>
/// <param name="TargetFile">Файл, в котором написана цель.</param>
internal sealed record LoggedTask(
    string Project, string Target, string TargetFile, string Name, string Assembly, long Start, long End,
    Dictionary<string, string[]> Inputs, Dictionary<string, string[]> Outputs, string Command);

/// <summary>Цель, которую MSBuild пропустил, потому что её выходы не старше входов.</summary>
internal sealed record LoggedSkip(string Project, string Target, string TargetFile, string[] Inputs, string[] Outputs);

/// <summary>Что сделала одна сборка.</summary>
internal sealed record LoggedBuild
{
    public bool Succeeded { get; init; }
    public long Start { get; init; }
    public long End { get; init; }
    public LoggedTask[] Tasks { get; init; } = [];
    public LoggedSkip[] Skips { get; init; } = [];

    /// <summary>Переменные окружения, которые прочитали проектные файлы.</summary>
    public string[] Variables { get; init; } = [];
}

[JsonSerializable(typeof(LoggedBuild))]
internal sealed partial class LogJson : JsonSerializerContext;

/// <summary>
/// Логгер MSBuild: записывает задачи с параметрами одним файлом. Подключается через <c>-logger:Sfah.Worker.BuildRecorder,сборка;файл</c>.
/// Без <c>MSBUILDLOGTASKINPUTS=1</c> MSBuild входов задач не сообщает.
/// </summary>
public sealed class BuildRecorder : Microsoft.Build.Utilities.Logger
{
    private sealed class Running(LoggedTask task)
    {
        public LoggedTask Task = task;
    }

    private readonly Dictionary<BuildEventContext, Running> _running = [];
    private readonly Dictionary<BuildEventContext, (string Name, string File)> _targets = [];
    // Списки входов и выходов пропущенной цели приходят отдельными событиями вслед за самим пропуском.
    private readonly Dictionary<BuildEventContext, (LoggedSkip Skip, List<string> Inputs, List<string> Outputs)> _skipped = [];
    private readonly List<LoggedTask> _tasks = [];
    private readonly HashSet<string> _variables = new(StringComparer.Ordinal);
    private readonly long _start = DateTime.UtcNow.Ticks;
    private bool _succeeded;

    public override void Initialize(IEventSource eventSource)
    {
        if (eventSource is IEventSource4 source)
            source.IncludeTaskInputs();
        eventSource.AnyEventRaised += (_, e) => Take(e);
    }

    private void Take(BuildEventArgs e)
    {
        var context = e.BuildEventContext ?? BuildEventContext.Invalid;
        switch (e)
        {
            case TargetStartedEventArgs target:
                _targets[Target(context)] = (target.TargetName, target.TargetFile ?? "");
                break;
            case TargetFinishedEventArgs:
                _targets.Remove(Target(context));
                break;
            case TaskStartedEventArgs task:
                var owner = _targets.GetValueOrDefault(Target(context), ("", task.TaskFile ?? ""));
                _running[context] = new Running(new LoggedTask(
                    task.ProjectFile ?? "", owner.Item1, owner.Item2, task.TaskName, task.TaskAssemblyLocation ?? "", Ticks(e), 0, [], [], ""));
                break;
            case TaskFinishedEventArgs:
                if (_running.Remove(context, out var finished))
                    _tasks.Add(finished.Task with { End = Ticks(e) });
                break;
            case TaskCommandLineEventArgs command:
                // Командную строку компилятора передаёт цель SfahRecord, здесь она заняла бы мегабайты.
                if (_running.TryGetValue(context, out var called) && called.Task.Name != "Csc")
                    called.Task = called.Task with { Command = command.CommandLine ?? "" };
                break;
            case TaskParameterEventArgs parameter:
                Take(parameter, context);
                break;
            case TargetSkippedEventArgs { SkipReason: TargetSkipReason.OutputsUpToDate } skipped:
                var file = _targets.GetValueOrDefault(Target(context), ("", skipped.TargetFile ?? "")).Item2;
                _skipped.TryAdd(Target(context), (new LoggedSkip(skipped.ProjectFile ?? "", skipped.TargetName, file, [], []), [], []));
                break;
            case EnvironmentVariableReadEventArgs variable:
                _variables.Add(variable.EnvironmentVariableName);
                break;
            case BuildFinishedEventArgs build:
                _succeeded = build.Succeeded;
                break;
        }
    }

    private void Take(TaskParameterEventArgs parameter, BuildEventContext context)
    {
        string[] Items() => [.. parameter.Items.Cast<object?>().Select(item => item is ITaskItem named ? named.ItemSpec : item?.ToString() ?? "")];
        // Имя параметра задачи лежит в ParameterName, а в ItemType у выходов — имя списка, куда они записаны.
        var name = parameter.ParameterName ?? parameter.ItemType ?? "";
        switch (parameter.Kind)
        {
            case TaskParameterMessageKind.TaskInput when _running.TryGetValue(context, out var task):
                Add(task.Task.Inputs, parameter.ItemType is { Length: > 0 } type && parameter.ParameterName is null ? type : name, Items());
                break;
            case TaskParameterMessageKind.TaskOutput when _running.TryGetValue(context, out var task):
                Add(task.Task.Outputs, name, Items());
                break;
            case TaskParameterMessageKind.SkippedTargetInputs or TaskParameterMessageKind.SkippedTargetOutputs:
                if (_skipped.TryGetValue(Target(context), out var lists))
                    (parameter.Kind == TaskParameterMessageKind.SkippedTargetInputs ? lists.Inputs : lists.Outputs).AddRange(Items());
                break;
        }

        static void Add(Dictionary<string, string[]> values, string name, string[] items) =>
            values[name] = values.TryGetValue(name, out var known) ? [.. known, .. items] : items;
    }

    private static long Ticks(BuildEventArgs e) => e.Timestamp.ToUniversalTime().Ticks;

    private static BuildEventContext Target(BuildEventContext context) =>
        new(context.SubmissionId, context.NodeId, context.EvaluationId, context.ProjectInstanceId, context.ProjectContextId, context.TargetId, BuildEventContext.InvalidTaskId);

    public override void Shutdown()
    {
        var build = new LoggedBuild
        {
            Succeeded = _succeeded, Start = _start, End = DateTime.UtcNow.Ticks, Tasks = [.. _tasks], Skips = [.. _skipped.Values.Select(skip => skip.Skip with { Inputs = [.. skip.Inputs], Outputs = [.. skip.Outputs] })],
            Variables = [.. _variables.Order(StringComparer.Ordinal)],
        };
        File.WriteAllBytes(Parameters!, JsonSerializer.SerializeToUtf8Bytes(build, LogJson.Default.LoggedBuild));
    }
}
