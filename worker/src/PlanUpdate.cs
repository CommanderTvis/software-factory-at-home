using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Sfah.Worker;

/// <summary>
/// Обновляет план после изменения файлов. Исходники добавляются и убираются без MSBuild, если модель проекта в них уверена.
/// Остальные затронутые проекты MSBuild планирует заново, а нетронутые берутся из старого плана.
/// </summary>
internal sealed partial class PlanUpdate(ProjectPlans plans, string target, string root, string configuration, CancellationToken cancellationToken)
{
    // Тексты проектных файлов по пути и времени записи: в них ищутся упоминания новых файлов.
    private static readonly ConcurrentDictionary<string, (long Ticks, string Text)> Texts = new(StringComparer.Ordinal);

    /// <summary>Проекты, о которых пришлось спросить MSBuild.</summary>
    public HashSet<string> Asked { get; } = new(StringComparer.Ordinal);

    /// <summary>Не спрашивать MSBuild: если без него не обойтись, ответа нет.</summary>
    public bool Offline { get; init; }

    private readonly string _target = Portable(target, root);

    private static string Portable(string path, string root) => path.Replace(root, ProjectPlans.RootMark, StringComparison.Ordinal).Replace('\\', '/');

    /// <summary>Обновлённый план или null, если решение нужно планировать целиком. План с ошибками MSBuild сохранять нельзя.</summary>
    public PlanState? Apply(PlanState old, PlanFiles files)
    {
        var (added, removed, changed) = old.Files.Difference(files);
        if (added.Concat(removed).Concat(changed).Any(IsGlobal) || Exists("Directory.Build.rsp") || Exists("MSBuild.rsp"))
            return null;

        var models = old.Projects.Zip(old.Inputs, (project, inputs) => new SourceModel(project, inputs)).ToArray();
        var affected = new HashSet<string>(StringComparer.Ordinal);
        var resourced = new HashSet<int>();
        var moved = added.Concat(removed).ToArray();
        // Проектный файл вне плана: проект другого языка или вспомогательный, который запускает цель.
        var planned = old.Projects.Select(Name).ToHashSet(StringComparer.Ordinal);
        var foreign = changed.Where(path => !planned.Contains(path)).Select(path => path[(path.LastIndexOf('/') + 1)..]).ToArray();
        for (var i = 0; i < models.Length; i++)
        {
            var project = Name(old.Projects[i]);
            if (affected.Contains(project))
                continue;
            if (!plans.HasSameInputs(old.Projects[i], root) || changed.Any(path => old.Inputs[i].Imports.Contains(path))
                || foreign.Any(name => old.Inputs[i].Imports.Any(import => Mentions(import, name))))
                affected.Add(project);
            else if (moved.Any(path => Asks(old, i, models[i], path, files, resourced)))
                affected.Add(project);
        }

        var projects = old.Projects.ToArray();
        foreach (var i in resourced.Where(i => !affected.Contains(Name(old.Projects[i]))))
        {
            var sources = models[i].Sources(projects[i].Args, files, old.Inputs[i].Intermediate);
            // Настройки анализа MSBuild ищет в папках над исходниками, и с новой папкой их набор мог измениться.
            if (sources is null || !models[i].Configs(files).SetEquals(models[i].Configs(old.Files)))
                affected.Add(Name(projects[i]));
            else
                projects[i] = projects[i] with { Args = sources };
        }

        var state = new PlanState(projects, old.Inputs, files, "");
        if (affected.Count == 0)
            return state;
        if (Offline)
            return null;
        var first = Refresh(state, affected);
        if (first is null || first.Errors.Length > 0)
            return first;

        // Зависимые планируются заново, только если изменилось то, что они видят в этих проектах.
        var exports = old.Projects.Zip(old.Inputs).ToLookup(p => Name(p.First), p => p.Second.Export);
        var exposed = first.Projects.Zip(first.Inputs).Where(p => affected.Contains(Name(p.First))).GroupBy(p => Name(p.First), p => p.Second.Export)
            .Where(group => !group.SequenceEqual(exports[group.Key])).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var dependents = Dependents(first, exposed);
        dependents.ExceptWith(affected);
        return dependents.Count == 0 ? first : Refresh(first, dependents);

        bool Exists(string name) => files.Paths.Any(path => path.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase));
    }

    private static string Name(PlannedProject project) => project.Project.Replace('\\', '/');

    /// <summary>Файлы, которые влияют на решение целиком.</summary>
    private bool IsGlobal(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return path == _target || name is "global.json" or "nuget.config" || name.EndsWith(".rsp", StringComparison.Ordinal)
            || name.StartsWith("directory.solution.", StringComparison.Ordinal) || name.EndsWith(".sln.targets", StringComparison.Ordinal) || name.EndsWith(".slnx.targets", StringComparison.Ordinal)
            || _target.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase) && Path.GetExtension(name) is ".sln" or ".slnx";
    }

    /// <summary>Нужен ли MSBuild проекту, если появился или исчез этот файл.</summary>
    /// <param name="resourced">Сюда попадают проекты, у которых изменился только список исходников.</param>
    private bool Asks(PlanState old, int index, SourceModel model, string path, PlanFiles files, HashSet<int> resourced)
    {
        var (project, inputs) = (old.Projects[index], old.Inputs[index]);
        // О проекте с генератором известно всё, кроме того, что делает генератор. Про остальных нельзя сказать ничего.
        if (inputs.Uncertain is not null && project.CodegenInputs.Count == 0 || inputs.Items.Length == 0)
            return true;
        var name = path[(path.LastIndexOf('/') + 1)..];
        var directory = PlanFiles.DirectoryOf(path);
        var below = path.StartsWith(model.Directory + "/", StringComparison.Ordinal);
        var above = (model.Directory + "/").StartsWith(directory + "/", StringComparison.Ordinal);
        if (above && (name.StartsWith("Directory.Build.", StringComparison.OrdinalIgnoreCase) || name.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)
                || PlanFiles.ConfigNames.Contains(name) || inputs.NamesAbove.Contains(name, StringComparer.OrdinalIgnoreCase)))
            return true;
        if (path == Name(project) || path == Name(project) + ".user" || inputs.Imports.Contains(path) || inputs.ProjectReferences.Contains(path))
            return true;
        if (directory == model.Directory && name.Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase))
            return true;
        if (PlanFiles.ConfigNames.Contains(name) && model.Configs(files).Contains(path) != model.Configs(old.Files).Contains(path))
            return true;
        // Новый .resx анализатора MSBuild должен превратить в ресурс, иначе собранный проверкой анализатор упадёт.
        if (below && name.EndsWith(".resx", StringComparison.OrdinalIgnoreCase) && project.Args.Any(ProjectPlans.IsResource))
            return true;
        // Генератор мог прочитать любой файл своего проекта.
        if (below && project.CodegenInputs.Count > 0 && !name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            return true;
        if (inputs.Watched.Any(watched => Names.Same(watched, path)
                || Names.Compose(path).StartsWith(Names.Compose(watched) + "/", StringComparison.OrdinalIgnoreCase) && old.Files.Under(watched).Any() != files.Under(watched).Any()))
            return true;
        if (model.TargetGlobs.Any(glob => glob.Unrooted ? glob.MayFit(path) : glob.Test(path) != FileMatch.No))
            return true;

        var (lists, source) = model.Evaluate(path);
        if (lists.Any(list => list.Value != FileMatch.No && model.Matters(list.Key, path)))
            return true;
        if (source.Match == FileMatch.Maybe)
            return true;
        if (source.Match == FileMatch.Yes)
            resourced.Add(index);
        // Модель знает маски и пути элементов. Всё остальное, где файл назван по имени, решает MSBuild.
        return !PlanFiles.ConfigNames.Contains(name) && inputs.Imports.Any(import => Mentions(import, name));
    }

    private bool Mentions(string import, string name)
    {
        var file = ProjectPlans.Expand(import, root);
        try
        {
            var ticks = File.GetLastWriteTimeUtc(file).Ticks;
            if (!Texts.TryGetValue(file, out var known) || known.Ticks != ticks)
                Texts[file] = known = (ticks, Names.Compose(Comment().Replace(File.ReadAllText(file), "")));
            name = Names.Compose(name);
            for (var at = 0; (at = known.Text.IndexOf(name, at, StringComparison.OrdinalIgnoreCase)) >= 0; at++)
            {
                // «Item.cs» внутри «OrderItem.cs» — другой файл.
                if (IsBoundary(at - 1) && IsBoundary(at + name.Length))
                    return true;
            }
            return false;

            bool IsBoundary(int index) => index < 0 || index >= known.Text.Length || !(char.IsLetterOrDigit(known.Text[index]) || known.Text[index] is '_' or '-');
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex Comment();

    /// <summary>
    /// Все, кто ссылается на эти проекты, в том числе через другие: ссылки проекта NuGet передаёт дальше.
    /// Регистр не учитывается: на macOS ссылка с другим регистром работает.
    /// </summary>
    private static HashSet<string> Dependents(PlanState state, HashSet<string> projects)
    {
        var users = state.Projects.Zip(state.Inputs).SelectMany(p => p.Second.ProjectReferences.Select(reference => (reference, user: Name(p.First))))
            .ToLookup(p => p.reference, p => p.user, StringComparer.OrdinalIgnoreCase);
        var result = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>(projects);
        while (pending.TryDequeue(out var current))
        {
            foreach (var user in users[current].Where(result.Add))
                pending.Enqueue(user);
        }
        return result;
    }

    /// <summary>Планирует названные проекты через MSBuild и подставляет их в план.</summary>
    private PlanState? Refresh(PlanState state, HashSet<string> names)
    {
        var all = state.Projects.Select(Name).Distinct(StringComparer.Ordinal).Count();
        if (names.Count * 3 > all * 2 && all > 3 || names.Any(name => !state.Files.Contains(name)))
            return null;
        Asked.UnionWith(names);
        var temporary = Directory.CreateTempSubdirectory("sfah-part-").FullName;
        PlanState? part;
        try
        {
            if (PartialTarget(names, temporary) is not { } partial)
                return null;
            (part, _) = plans.Capture(partial, root, configuration, state.Files, target, cancellationToken);
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
        if (part is null)
            return null;
        if (part.Errors.Length > 0 || part.Skipped.Length > 0)
        {
            // Если из нескольких изменённых проектов не подготовлен ни один (например, упал restore),
            // полный проход сможет выделить исправные через .slnf.
            if (part.Projects.Length == 0 && names.Count > 1)
                return null;
            var succeeded = part.Projects.Select(Name).ToHashSet(StringComparer.Ordinal);
            var failedNames = names.Where(name => !succeeded.Contains(name)).ToHashSet(StringComparer.Ordinal);
            var lost = Dependents(state, failedNames);
            lost.ExceptWith(failedNames);
            var kept = state.Projects.Zip(state.Inputs)
                .Where(p => Name(p.First) is var name && !names.Contains(name) && !lost.Contains(name))
                .Concat(part.Projects.Zip(part.Inputs).Where(p => names.Contains(Name(p.First)) && !lost.Contains(Name(p.First))))
                .OrderBy(p => p.First.Project, StringComparer.Ordinal).ThenBy(p => p.First.Framework, StringComparer.Ordinal).ToArray();

            var skippedMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in part.Skipped)
                skippedMap[item.Project.Replace('\\', '/')] = item.Reason;
            foreach (var failed in failedNames)
                skippedMap.TryAdd(failed, "MSBuild could not prepare this project");
            var firstFailed = failedNames.Order(StringComparer.Ordinal).FirstOrDefault();
            foreach (var dep in lost)
            {
                var cause = state.Projects.Zip(state.Inputs)
                    .Where(p => Name(p.First) == dep)
                    .SelectMany(p => p.Second.ProjectReferences)
                    .FirstOrDefault(r => failedNames.Contains(r) || lost.Contains(r)) ?? firstFailed;
                skippedMap.TryAdd(dep, cause is not null ? $"depends on {cause} (not prepared by MSBuild)" : "depends on an unprepared project");
            }
            var skipped = skippedMap.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new SkippedProject(pair.Key.Replace('/', Path.DirectorySeparatorChar), pair.Value)).ToArray();
            return state with
            {
                Projects = [.. kept.Select(p => p.First)],
                Inputs = [.. kept.Select(p => p.Second)],
                Errors = part.Errors,
                Skipped = skipped,
                UnattributedErrors = part.UnattributedErrors,
                Files = new PlanFiles([], state.Files.Hashes),
            };
        }

        var fresh = part.Projects.Zip(part.Inputs).Where(p => names.Contains(Name(p.First))).ToArray();
        if (!names.SetEquals(fresh.Select(p => Name(p.First))))
            return null;
        var merged = state.Projects.Zip(state.Inputs).Where(p => !names.Contains(Name(p.First))).Concat(fresh)
            .OrderBy(p => p.First.Project, StringComparer.Ordinal).ThenBy(p => p.First.Framework, StringComparer.Ordinal).ToArray();

        // Состав решения меняется вместе со ссылками: новый проект мог войти в него, а старый выпасть.
        var known = state.Projects.Select(Name).ToHashSet(StringComparer.Ordinal);
        var before = state.Projects.Zip(state.Inputs).Where(p => names.Contains(Name(p.First))).SelectMany(p => p.Second.ProjectReferences).ToHashSet(StringComparer.Ordinal);
        var after = fresh.SelectMany(p => p.Second.ProjectReferences).ToHashSet(StringComparer.Ordinal);
        if (!before.SetEquals(after) && (!after.IsSubsetOf(known) || !InSolution(known)))
            return null;
        var outputs = merged.SelectMany(p => p.First.Outputs).ToHashSet(StringComparer.Ordinal);
        var unresolved = state.Inputs.SelectMany(i => i.References).Where(path => !outputs.Contains(path)).ToHashSet(StringComparer.Ordinal);
        if (fresh.SelectMany(p => p.Second.References).Any(path => !outputs.Contains(path) && !unresolved.Contains(path)))
            return null;
        return state with { Projects = [.. merged.Select(p => p.First)], Inputs = [.. merged.Select(p => p.Second)] };
    }

    private bool IsSolution => Path.GetExtension(target).ToLowerInvariant() is ".sln" or ".slnx" or ".slnf";

    private bool InSolution(IEnumerable<string> names)
    {
        if (!IsSolution)
            return false;
        var text = File.ReadAllText(target).Replace(@"\\", "/").Replace('\\', '/');
        return names.All(name => text.Contains($"\"{Relative(name)}\"", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Путь проекта от папки решения.</summary>
    private string Relative(string name) =>
        Path.GetRelativePath(Path.GetDirectoryName(SolutionPath())!, ProjectPlans.Expand(name, root)).Replace('\\', '/');

    private string SolutionPath()
    {
        if (!target.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase))
            return target;
        var solution = JsonNode.Parse(File.ReadAllText(target))!["solution"]!["path"]!.GetValue<string>();
        return Path.GetFullPath(solution.Replace('\\', Path.DirectorySeparatorChar), Path.GetDirectoryName(target)!);
    }

    /// <summary>
    /// Что передать MSBuild вместо всего решения: фильтр с нужными проектами. Свойства вроде SolutionDir проекты получают те же.
    /// </summary>
    private string? PartialTarget(HashSet<string> names, string directory)
    {
        if (!IsSolution)
            return names.Count == 1 ? ProjectPlans.Expand(names.First(), root) : null;
        if (!InSolution(names))
            return null;
        var filter = new JsonObject
        {
            ["solution"] = new JsonObject
            {
                ["path"] = Path.GetRelativePath(directory, SolutionPath()),
                ["projects"] = new JsonArray([.. names.Order(StringComparer.Ordinal).Select(name => (JsonNode)Relative(name).Replace('/', '\\'))]),
            },
        };
        var path = Path.Combine(directory, "part.slnf");
        File.WriteAllText(path, filter.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return path;
    }
}
