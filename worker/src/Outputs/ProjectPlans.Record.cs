using System.Collections.Concurrent;

namespace Sfah.Worker;

internal sealed partial class ProjectPlans
{
    public PlanFiles FilesOf(string root) => Snapshot(root);

    /// <summary>Список файлов без тех, которые пишет сама сборка.</summary>
    public static PlanFiles Without(PlanFiles files, string[] placed) => placed.Length == 0 ? files : new PlanFiles(files.Paths.Except(placed, StringComparer.Ordinal), files.Hashes);

    /// <summary>Все файлы worktree, кроме папок сборки.</summary>
    public static IEnumerable<string> TreeOf(string root) => Files(root);

    /// <summary>Проекты, которые записала цель SfahRecord во время обычной сборки.</summary>
    public Recorder.Captured[] ReadRecorded(string directory, string root, PlanFiles files)
    {
        var outer = Directory.GetFiles(directory, "*.outer").Select(ReadInputs).OfType<ProjectInputs>()
            .GroupBy(inputs => inputs.Imports.FirstOrDefault(path => path.EndsWith("proj", StringComparison.OrdinalIgnoreCase)) ?? "").ToDictionary(g => g.Key, g => g.First());
        var exports = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        return
        [
            .. Directory.GetFiles(directory, "*.txt").AsParallel().Select(file =>
            {
                var lines = File.ReadAllLines(file);
                var values = lines.Select(line => line.Split('\t')).Where(parts => parts.Length >= 2).ToLookup(parts => parts[0], parts => parts[1..]);
                var parsed = ParseCapture(lines, root, files, outer, exports);
                var project = values["project"].First()[0];
                return new Recorder.Captured(
                    project, values["framework"].FirstOrDefault()?[0] ?? "", parsed?.Project, parsed?.Inputs,
                    [.. values["folder"].Select(parts => Path.GetFullPath(parts[0], Path.GetDirectoryName(project)!)).Distinct()], values["intermediate"].First()[0],
                    [.. values["output"].Select(parts => Path.GetFullPath(parts[0], Path.GetDirectoryName(project)!)).Distinct()],
                    values["value"].DistinctBy(parts => parts[0]).ToDictionary(parts => parts[0], parts => Uri.UnescapeDataString(string.Join('\t', parts[1..]))));
            }).AsSequential()
            .GroupBy(project => (project.Project, project.Framework)).Select(group => group.First())
            .OrderBy(project => project.Project, StringComparer.Ordinal).ThenBy(project => project.Framework, StringComparer.Ordinal),
        ];
    }

    /// <summary>Тот же план для нынешних файлов worktree или причина, по которой без MSBuild его не получить.</summary>
    public (PlanState? State, string Reason) Follow(PlanState old, PlanFiles files, string target, string root, string configuration, CancellationToken cancellationToken)
    {
        var update = new PlanUpdate(this, target, root, configuration, cancellationToken) { Offline = true };
        if (update.Apply(old, files) is { } state)
            return (state, "");
        var (added, removed, changed) = old.Files.Difference(files);
        var first = changed.Concat(added).Concat(removed).FirstOrDefault(path => !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) ?? added.Concat(removed).FirstOrDefault();
        var what = first is null ? "a file the project files read changed"
            : $"{first.Replace(RootMark + "/", "", StringComparison.Ordinal)} was {(changed.Contains(first) ? "changed" : added.Contains(first) ? "added" : "removed")}";
        return (null, what + ", and only MSBuild knows what follows from it");
    }
}
