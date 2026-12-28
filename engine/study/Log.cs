// Разбор binlog: сколько длились вычисление проектов, цели и задачи и откуда они взялись.
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;

/// <summary>Чей файл объявил цель или задачу.</summary>
internal enum Origin { Sdk, Package, Repository }

/// <param name="Own">Время цели без вложенных задач и без ожидания других проектов, мс.</param>
internal sealed record TargetRun(string Project, string Name, Origin Origin, string File, double Own, bool Skipped);

internal sealed record TaskRun(string Project, string Target, Origin TargetOrigin, string Name, Origin Origin, string Assembly, double Milliseconds, string Command);

/// <summary>Одна сборка по её журналу.</summary>
internal sealed class Log
{
    public List<(string Project, double Milliseconds)> Evaluations { get; } = [];
    public List<TargetRun> Targets { get; } = [];
    public List<TaskRun> Tasks { get; } = [];
    public HashSet<string> Projects { get; } = new(StringComparer.Ordinal);
    public double Wall { get; private set; }
    public bool Succeeded { get; private set; }
    public int Nodes { get; private set; }

    /// <summary>Задачи, которые только ждут другие проекты: их время — это время тех проектов.</summary>
    public static readonly HashSet<string> Waits = new(StringComparer.OrdinalIgnoreCase) { "MSBuild", "CallTarget" };

    public static Log Read(string path, string dotnet, string packages)
    {
        var log = new Log();
        var source = new BinaryLogReplayEventSource { AllowForwardCompatibility = true };
        var projects = new Dictionary<int, string>();
        var evaluations = new Dictionary<int, (string File, DateTime Start)>();
        var targets = new Dictionary<(int, int), (string Name, string File, DateTime Start, double Inner)>();
        var tasks = new Dictionary<(int, int, int), (string Name, string File, string Assembly, DateTime Start, string Command)>();
        var nodes = new HashSet<int>();
        DateTime? begin = null;
        Origin From(string file) => file.StartsWith(dotnet, StringComparison.Ordinal) ? Origin.Sdk : file.StartsWith(packages, StringComparison.Ordinal) ? Origin.Package : Origin.Repository;
        source.AnyEventRaised += (_, e) =>
        {
            begin ??= e.Timestamp;
            log.Wall = Math.Max(log.Wall, (e.Timestamp - begin.Value).TotalMilliseconds);
            if (e is BuildFinishedEventArgs finished)
                log.Succeeded = finished.Succeeded;
            if (e.BuildEventContext is not { } at)
                return;
            switch (e)
            {
                case ProjectEvaluationStartedEventArgs x:
                    evaluations[at.EvaluationId] = (x.ProjectFile ?? "", x.Timestamp);
                    break;
                case ProjectEvaluationFinishedEventArgs x when evaluations.Remove(at.EvaluationId, out var known):
                    log.Evaluations.Add((known.File, (x.Timestamp - known.Start).TotalMilliseconds));
                    break;
                case ProjectStartedEventArgs x:
                    nodes.Add(at.NodeId);
                    projects[at.ProjectContextId] = x.ProjectFile ?? "";
                    log.Projects.Add(x.ProjectFile ?? "");
                    break;
                case TargetStartedEventArgs x:
                    targets[(at.ProjectContextId, at.TargetId)] = (x.TargetName, x.TargetFile, x.Timestamp, 0);
                    break;
                case TargetSkippedEventArgs { SkipReason: TargetSkipReason.OutputsUpToDate } x:
                    log.Targets.Add(new TargetRun(projects.GetValueOrDefault(at.ProjectContextId, ""), x.TargetName, From(x.TargetFile ?? ""), x.TargetFile ?? "", 0, true));
                    break;
                case TargetFinishedEventArgs x when targets.Remove((at.ProjectContextId, at.TargetId), out var known):
                    log.Targets.Add(new TargetRun(projects.GetValueOrDefault(at.ProjectContextId, ""), known.Name, From(known.File), known.File,
                        Math.Max(0, (x.Timestamp - known.Start).TotalMilliseconds - known.Inner), false));
                    break;
                case TaskStartedEventArgs x:
                    tasks[(at.ProjectContextId, at.TargetId, at.TaskId)] = (x.TaskName, x.TaskFile, x.TaskAssemblyLocation ?? "", x.Timestamp, "");
                    break;
                case TaskCommandLineEventArgs x when tasks.TryGetValue((at.ProjectContextId, at.TargetId, at.TaskId), out var running):
                    tasks[(at.ProjectContextId, at.TargetId, at.TaskId)] = running with { Command = x.CommandLine ?? "" };
                    break;
                case TaskFinishedEventArgs x when tasks.Remove((at.ProjectContextId, at.TargetId, at.TaskId), out var known):
                    var spent = (x.Timestamp - known.Start).TotalMilliseconds;
                    if (targets.TryGetValue((at.ProjectContextId, at.TargetId), out var owner))
                        targets[(at.ProjectContextId, at.TargetId)] = owner with { Inner = owner.Inner + spent };
                    log.Tasks.Add(new TaskRun(projects.GetValueOrDefault(at.ProjectContextId, ""), owner.Name ?? "", From(owner.File ?? ""), known.Name,
                        From(known.Assembly.Length > 0 ? known.Assembly : known.File), known.Assembly, spent, known.Command));
                    break;
            }
        };
        source.Replay(path);
        log.Nodes = nodes.Count;
        return log;
    }
}
