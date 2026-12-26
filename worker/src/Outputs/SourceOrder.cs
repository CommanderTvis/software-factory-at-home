namespace Sfah.Worker;

/// <summary>
/// Порядок исходников в аргументах компилятора. MSBuild перечисляет папку в том порядке, в каком её отдаёт файловая система, и от него
/// зависят байты сборки. План хранит исходники по алфавиту, поэтому для сборки прежний порядок остаётся, а новые файлы встают рядом с соседями.
/// </summary>
internal static class SourceOrder
{
    /// <param name="old">Аргументы плана записанной сборки.</param>
    /// <param name="current">Аргументы плана для нынешних файлов.</param>
    public static string[] Apply(RecordedProject project, string[] old, string[] current, string root)
    {
        string Full(string source) => Path.GetFullPath(ProjectPlans.Expand(source, root), ProjectPlans.Expand(project.Cwd, root));
        var before = old.Where(SourceModel.IsSource).Select(Full).ToHashSet(StringComparer.Ordinal);
        var after = current.Where(SourceModel.IsSource).ToDictionary(Full, source => source, StringComparer.Ordinal);
        if (!old.Where(arg => !SourceModel.IsSource(arg)).SequenceEqual(current.Where(arg => !SourceModel.IsSource(arg))))
            throw new RefusedException($"the compiler options of {Path.GetFileNameWithoutExtension(project.Project)} changed");
        var result = project.Args.Where(arg => !SourceModel.IsSource(arg) || !before.Contains(Full(arg)) || after.ContainsKey(Full(arg))).ToList();
        foreach (var group in after.Where(pair => !before.Contains(pair.Key)).GroupBy(pair => Path.GetDirectoryName(pair.Key)!).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var place = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(group.Key))
                place[file] = place.Count;
            foreach (var (path, source) in group.OrderBy(pair => place.GetValueOrDefault(pair.Key, int.MaxValue)))
            {
                var own = place.GetValueOrDefault(path, int.MaxValue);
                // Перед первым соседом из той же папки, который файловая система отдаёт позже, а иначе за последним.
                int first = -1, last = -1, any = -1;
                for (var index = 0; index < result.Count; index++)
                {
                    if (!SourceModel.IsSource(result[index]))
                        continue;
                    any = index;
                    var neighbour = Full(result[index]);
                    if (Path.GetDirectoryName(neighbour) != group.Key)
                        continue;
                    last = index;
                    if (first < 0 && place.GetValueOrDefault(neighbour, -1) > own)
                        first = index;
                }
                result.Insert(first >= 0 ? first : last >= 0 ? last + 1 : any < 0 ? result.Count : any + 1, Styled(source, project));
            }
        }
        return [.. result];
    }

    /// <summary>MSBuild пишет исходники проекта относительными путями, и план их так же и называет.</summary>
    private static string Styled(string source, RecordedProject project) =>
        project.Args.Any(arg => SourceModel.IsSource(arg) && !Path.IsPathRooted(arg) && !arg.StartsWith(ProjectPlans.RootMark, StringComparison.Ordinal))
        && source.StartsWith(project.Cwd + "/", StringComparison.Ordinal) ? source[(project.Cwd.Length + 1)..] : source;

    /// <summary>Заменяет в списке задачи Hash прежние исходники новыми. Если они стоят не подряд, список остаётся старым и MSBuild соберёт проект ещё раз.</summary>
    public static string[] Replace(string[] items, string[] old, string[] current)
    {
        if (old.Length == 0)
            return items;
        for (var start = Array.IndexOf(items, old[0]); start >= 0; start = Array.IndexOf(items, old[0], start + 1))
        {
            if (items.AsSpan(start).StartsWith(old))
                return [.. items[..start], .. current, .. items[(start + old.Length)..]];
        }
        return items;
    }
}
