namespace Sfah.Worker;

/// <summary>
/// Порядок исходников в аргументах компилятора: от него зависят байты сборки. Файлы одного шаблона SDK перечисляет по алфавиту, а файлы,
/// названные в проекте поимённо, стоят там, где названы. Поэтому прежний порядок остаётся, а новый файл встаёт по алфавиту, если по алфавиту
/// стоят и остальные файлы проекта. Иначе место знает только MSBuild.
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
        var folder = Path.GetFullPath(ProjectPlans.Expand(project.Cwd, root)) + Path.DirectorySeparatorChar;
        // Созданные сборкой файлы стоят после всех, в порядке целей, которые их создали.
        var made = Path.GetDirectoryName(ProjectPlans.Expand(project.Outputs[0], root)) + Path.DirectorySeparatorChar;
        bool IsOwn(string arg) => SourceModel.IsSource(arg) && Full(arg) is var path && before.Contains(path)
            && path.StartsWith(folder, StringComparison.Ordinal) && !path.StartsWith(made, StringComparison.Ordinal);
        string[] added = [.. after.Keys.Where(path => !before.Contains(path)).Order(StringComparer.OrdinalIgnoreCase)];
        if (added.Length > 0 && (added.Any(path => !path.StartsWith(folder, StringComparison.Ordinal)) || !IsSorted([.. result.Where(IsOwn).Select(Full)])))
            throw new RefusedException($"only MSBuild knows the order of the sources of {Path.GetFileNameWithoutExtension(project.Project)}");
        foreach (var path in added)
        {
            var next = result.FindIndex(arg => (IsOwn(arg) || SourceModel.IsSource(arg) && added.Contains(Full(arg))) && Compare(Full(arg), path) > 0);
            if (next < 0)
                next = result.FindLastIndex(arg => IsOwn(arg) || SourceModel.IsSource(arg) && added.Contains(Full(arg))) + 1;
            if (next == 0)
                next = Math.Max(result.FindIndex(SourceModel.IsSource), 0);
            result.Insert(next, Styled(after[path], project));
        }
        return [.. result];
    }

    private static int Compare(string a, string b) => StringComparer.OrdinalIgnoreCase.Compare(a, b);

    private static bool IsSorted(string[] paths) => paths.Zip(paths.Skip(1)).All(pair => Compare(pair.First, pair.Second) < 0);

    /// <summary>MSBuild пишет исходники проекта относительными путями, и план их так же и называет.</summary>
    private static string Styled(string source, RecordedProject project) =>
        project.Args.Any(arg => SourceModel.IsSource(arg) && !Path.IsPathRooted(arg) && !arg.StartsWith(ProjectPlans.RootMark, StringComparison.Ordinal))
        && source.StartsWith(project.Cwd + "/", StringComparison.Ordinal) ? source[(project.Cwd.Length + 1)..] : source;

    /// <summary>
    /// Заменяет в списке задачи Hash прежние исходники новыми. Компилятор может знать о файлах, которых в списке ещё не было, поэтому новый файл
    /// встаёт рядом с соседом из аргументов. Если место неоднозначно, список остаётся старым и MSBuild соберёт проект ещё раз.
    /// </summary>
    public static string[] Replace(string[] items, string[] old, string[] current)
    {
        var (before, after) = (old.ToHashSet(StringComparer.Ordinal), current.ToHashSet(StringComparer.Ordinal));
        if (!items.Where(before.Contains).SequenceEqual(old.Where(items.ToHashSet(StringComparer.Ordinal).Contains)))
            return items;
        var result = items.Where(item => !before.Contains(item) || after.Contains(item)).ToList();
        for (var index = 0; index < current.Length; index++)
        {
            if (before.Contains(current[index]))
                continue;
            var previous = index == 0 ? -1 : result.IndexOf(current[index - 1]);
            var next = current.Skip(index + 1).Where(before.Contains).Select(source => result.IndexOf(source)).FirstOrDefault(-1);
            if (previous < 0 && next < 0 || previous >= 0 && next >= 0 && next != previous + 1)
                return items;
            result.Insert(previous >= 0 ? previous + 1 : next, current[index]);
        }
        return [.. result];
    }
}
