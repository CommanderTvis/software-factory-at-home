using System.Text.Json;
using System.Text.Json.Nodes;
using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <summary>
/// Частичный перезапуск целей: если правка или повторяемая команда касается только части проектов решения,
/// пересобирает через <c>.slnf</c> лишь эти проекты и всех, кто от них зависит. Любое сомнение — отказ в пользу полной сборки.
/// </summary>
internal static class PartialBuild
{
    /// <summary>Дополняет границы проектов путями, которых касались их команды <c>Exec</c>.</summary>
    public static HostScope[] Enrich(HostScope[] scopes, IReadOnlyCollection<TracedCommand> traced, HostAnswer answer, string root)
    {
        if (scopes.Length == 0 || traced.Count == 0)
            return scopes;
        var prefix = root + Path.DirectorySeparatorChar;
        var byProject = scopes.ToDictionary(scope => scope.Project, scope => (
            Scope: scope,
            Files: new HashSet<string>(scope.TouchedFiles, StringComparer.Ordinal),
            Folders: new HashSet<string>(scope.TouchedFolders, StringComparer.Ordinal)), StringComparer.Ordinal);
        var known = answer.Commands.Where(command => !command.IsTest).ToLookup(command => command.Text.Trim(), StringComparer.Ordinal);
        foreach (var command in traced)
        {
            if (command.Script.Length == 0)
                continue;
            var owners = known[command.Script.Trim()].Select(item => item.Project).Where(project => project.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            foreach (var owner in owners)
            {
                if (!byProject.TryGetValue(owner, out var entry))
                    continue;
                foreach (var file in command.Read.Concat(command.Written).Concat(command.Deleted).Concat(command.Asked))
                    if (file.StartsWith(prefix, StringComparison.Ordinal))
                        entry.Files.Add(file);
                foreach (var folder in command.Listed)
                    if (folder == root || folder.StartsWith(prefix, StringComparison.Ordinal))
                        entry.Folders.Add(folder);
                foreach (var file in command.Deleted.Concat(command.Asked))
                    if (Path.GetDirectoryName(file) is { } parent && (parent == root || parent.StartsWith(prefix, StringComparison.Ordinal)))
                        entry.Folders.Add(parent);
            }
        }
        return [.. byProject.Values.Select(entry => entry.Scope with { TouchedFiles = [.. entry.Files], TouchedFolders = [.. entry.Folders] }).OrderBy(scope => scope.Project, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Строгое подмножество проектов решения, чьи цели нужно выполнить заново, с учётом всех зависимых.
    /// null: частичный запуск не доказан или затрагивает все проекты — нужна полная сборка.
    /// </summary>
    public static string[]? Affected(BuildRecord record, BuildOrder order, List<Difference> differences)
    {
        if (Path.GetExtension(order.Target).ToLowerInvariant() is not (".sln" or ".slnx"))
            return null;
        if (record.Scopes.Length <= 1 || record.IsOpaque || record.Uncertain.Length > 0 || record.Isolated.Length > 0)
            return null;
        // Имя ветки и коммит попадают в результаты любого проекта.
        if (GitPlace.Of(order.Root) is var git && ((git?.Commit ?? "") != record.Commit || (git?.Branch ?? "") != record.Branch))
            return null;
        if (record.Checks.Settled.Length > 0 && record.Checks.Day != Checks.Today)
            return null;
        if (record.Checks.RepeatedProjects.Contains("*", StringComparer.Ordinal))
            return null;

        var all = record.Scopes.Select(scope => scope.Project).ToHashSet(StringComparer.Ordinal);
        var affected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in record.Checks.RepeatedProjects)
        {
            if (!all.Contains(project))
                return null;
            affected.Add(project);
        }

        var prefix = order.Root + Path.DirectorySeparatorChar;
        var projectDirs = record.Scopes.ToDictionary(scope => scope.Project, scope => (Path.GetDirectoryName(scope.Project) ?? "") + Path.DirectorySeparatorChar, StringComparer.Ordinal);
        var compilationByPath = record.Compilations
            .SelectMany(one => one.Inputs.Concat(one.Outputs).Select(path => (path, one.Project)))
            .ToLookup(pair => pair.path, pair => pair.Project, StringComparer.Ordinal);

        foreach (var (path, kind) in differences)
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
                return null;
            // Чей шаблон или условие Exists заметит новый или исчезнувший исходник, по прежней сборке не узнать.
            if (kind != Change.Edited && !GeneratedFiles.IsInOutputs(path, order.Root))
                return null;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (path == order.Target || ext is ".sln" or ".slnx" or ".slnf" or ".rsp")
                return null;
            if (Path.GetFileName(path) is "global.json" or "NuGet.Config" or "nuget.config" or "Directory.Packages.props" or "packages.lock.json")
                return null;
            var matched = false;
            foreach (var scope in record.Scopes)
            {
                if (Owns(scope, projectDirs[scope.Project], path, compilationByPath))
                {
                    affected.Add(scope.Project);
                    matched = true;
                }
            }
            if (!matched)
                return null;
        }
        if (affected.Count == 0)
            return null;

        // Транзитивные зависимые: по ProjectReference и по входам компиляции/копирования.
        var dependents = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Link(string dependency, string user)
        {
            if (dependency == user || !all.Contains(dependency) || !all.Contains(user))
                return;
            if (!dependents.TryGetValue(dependency, out var set))
                dependents[dependency] = set = new(StringComparer.Ordinal);
            set.Add(user);
        }
        foreach (var scope in record.Scopes)
            foreach (var reference in scope.References)
                Link(reference, scope.Project);
        var producers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var one in record.Compilations)
            foreach (var output in one.Outputs)
                producers[output] = one.Project;
        foreach (var (from, to) in record.Copies.Concat(record.ReferenceCopies))
            if (producers.TryGetValue(from, out var owner))
                producers.TryAdd(to, owner);
        foreach (var one in record.Compilations)
            foreach (var input in one.Inputs)
                if (producers.TryGetValue(input, out var owner))
                    Link(owner, one.Project);

        // Проект может взять чужой результат и без ссылки: копированием, своей задачей или командой.
        foreach (var scope in record.Scopes)
            foreach (var file in scope.TouchedFiles)
                if (producers.TryGetValue(file, out var owner))
                    Link(owner, scope.Project);

        var queue = new Queue<string>(affected);
        while (queue.TryDequeue(out var current))
        {
            if (!dependents.TryGetValue(current, out var users))
                continue;
            foreach (var user in users)
                if (affected.Add(user))
                    queue.Enqueue(user);
        }
        return affected.Count > 0 && affected.Count < all.Count ? [.. affected.OrderBy(p => p, StringComparer.Ordinal)] : null;
    }

    private static bool Owns(HostScope scope, string projectDir, string path, ILookup<string, string> compilationByPath)
    {
        if (path == scope.Project || path.StartsWith(projectDir, StringComparison.Ordinal))
            return true;
        if (scope.Imports.Contains(path, StringComparer.Ordinal) || scope.TouchedFiles.Contains(path, StringComparer.Ordinal))
            return true;
        if (scope.TouchedFolders.Any(folder => path == folder || Path.GetDirectoryName(path) == folder))
            return true;
        if (scope.Outputs.Any(dir => path == dir || path.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            return true;
        return compilationByPath[path].Contains(scope.Project, StringComparer.Ordinal);
    }

    public static bool NeedsRestore(BuildRecord record, List<Difference> differences) =>
        differences.Any(difference => difference.Kind != Change.Edited || BuildEngine.IsRestore(difference.Path) || record.Imports.Contains(difference.Path)
            || Path.GetExtension(difference.Path).ToLowerInvariant() is ".csproj" or ".vbproj" or ".fsproj" or ".props" or ".targets");

    /// <summary>Пишет временный <c>.slnf</c> для подмножества проектов решения.</summary>
    public static string WriteFilter(string directory, string solutionPath, string[] projects)
    {
        Directory.CreateDirectory(directory);
        var solutionDir = Path.GetDirectoryName(solutionPath)!;
        var filter = new JsonObject
        {
            ["solution"] = new JsonObject
            {
                ["path"] = Path.GetRelativePath(directory, solutionPath),
                ["projects"] = new JsonArray([.. projects.Select(p => (JsonNode)Path.GetRelativePath(solutionDir, p).Replace('/', '\\'))]),
            },
        };
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}.slnf");
        File.WriteAllText(path, filter.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return path;
    }

    /// <summary>Проверяет, что частичный запуск не писал и не удалял файлы чужих проектов.</summary>
    public static bool WroteOutside(Trace trace, BuildRecord earlier, HashSet<string> affected, string root)
    {
        var prefix = root + Path.DirectorySeparatorChar;
        var byProject = earlier.Scopes.ToDictionary(scope => scope.Project, StringComparer.Ordinal);
        // Через ProjectReference MSBuild проверяет и зависимости выбранных проектов, но посторонние проекты не трогает.
        var allowed = new HashSet<string>(affected, StringComparer.Ordinal);
        var queue = new Queue<string>(affected);
        while (queue.TryDequeue(out var project))
            if (byProject.TryGetValue(project, out var scope))
                foreach (var reference in scope.References)
                    if (byProject.ContainsKey(reference) && allowed.Add(reference))
                        queue.Enqueue(reference);
        var others = earlier.Scopes.Where(scope => !allowed.Contains(scope.Project)).ToArray();
        var otherDirs = others.Select(scope => (Path.GetDirectoryName(scope.Project) ?? "") + Path.DirectorySeparatorChar).ToArray();
        var affectedScopes = earlier.Scopes.Where(scope => allowed.Contains(scope.Project)).ToArray();
        var affectedDirs = affectedScopes.Select(scope => (Path.GetDirectoryName(scope.Project) ?? "") + Path.DirectorySeparatorChar).ToArray();
        var nonAffectedInputs = earlier.Compilations.Where(one => !affected.Contains(one.Project)).SelectMany(one => one.Inputs)
            .Concat(earlier.Scopes.Where(scope => !affected.Contains(scope.Project)).SelectMany(scope => scope.TouchedFiles)).ToHashSet(StringComparer.Ordinal);
        // Посторонний проект перечислял эту папку: новый или исчезнувший файл в ней ему важен.
        var watched = others.SelectMany(scope => scope.TouchedFolders).ToHashSet(StringComparer.Ordinal);
        foreach (var (path, use) in trace.Files)
        {
            if ((use & FileUse.Output) == 0 || !path.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            // Если изменилось содержимое входа непересобранного проекта — нужна полная сборка.
            if (nonAffectedInputs.Contains(path) && (!File.Exists(path) || Facts.Hash(path) != earlier.Facts.HashOf(path)))
                return true;
            if (File.Exists(path) != (earlier.Facts.HashOf(path) is not null) && watched.Contains(Path.GetDirectoryName(path)!))
                return true;
            // Запись внутри собственного дерева или папки вывода пересобранных проектов допустима.
            if (affectedDirs.Any(dir => path.StartsWith(dir, StringComparison.Ordinal))
                || affectedScopes.Any(scope => scope.Outputs.Any(dir => path == dir || path.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    || scope.TouchedFiles.Contains(path, StringComparer.Ordinal)
                    || scope.TouchedFolders.Any(folder => Path.GetDirectoryName(path) == folder)))
                continue;
            if (otherDirs.Any(dir => path.StartsWith(dir, StringComparison.Ordinal))
                || others.Any(scope => scope.Outputs.Any(dir => path == dir || path.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    || scope.TouchedFiles.Contains(path, StringComparer.Ordinal)))
                return true;
        }
        return false;
    }

    /// <summary>Сливает результаты частичной сборки в полную запись решения.</summary>
    public static BuildRecord Merge(BuildRecord earlier, HostAnswer answer, Trace trace, Facts partialFacts, BuiltProject[] builtProjects, Compilation[] repeatedCompilations,
        HostScope[] partialScopes, Checks partialChecks, string[] isolated, string[] uncertain)
    {
        var mergedFacts = earlier.Facts.Clone();
        var removed = trace.Files.Where(pair => (pair.Value & FileUse.Output) != 0 && !File.Exists(pair.Key)).Select(pair => pair.Key).ToArray();
        mergedFacts.Merge(partialFacts, removed);

        var compilations = new Dictionary<string, Compilation>(StringComparer.Ordinal);
        foreach (var one in earlier.Compilations.Where(one => File.Exists(one.Assembly)))
            compilations[one.Assembly] = one;
        foreach (var one in repeatedCompilations)
            compilations[one.Assembly] = one;

        bool IsLive((string From, string To) pair) => mergedFacts.HashOf(pair.From) is { Length: > 0 } hash && mergedFacts.HashOf(pair.To) == hash;
        static IEnumerable<(string, string)> Pairs(string[][] pairs) => pairs.Select(pair => (pair[0], pair[1]));

        var readers = new Dictionary<string, string>(earlier.Readers, StringComparer.Ordinal);
        foreach (var (key, value) in answer.Readers)
            readers[key] = value;

        var projectsByKey = earlier.Projects.ToDictionary(p => (p.Project, p.Framework));
        foreach (var one in builtProjects)
            projectsByKey[(one.Project, one.Framework)] = one;

        var scopesByProject = earlier.Scopes.ToDictionary(scope => scope.Project, StringComparer.Ordinal);
        foreach (var scope in partialScopes)
            scopesByProject[scope.Project] = scope;

        var checks = new Checks
        {
            Always = partialChecks.Always,
            RepeatedProjects = partialChecks.RepeatedProjects,
            Elsewhere = [.. earlier.Checks.Elsewhere.Union(partialChecks.Elsewhere)],
            Marks = [.. earlier.Checks.Marks.Where(File.Exists).Union(partialChecks.Marks)],
            Timed = [.. earlier.Checks.Timed.Union(partialChecks.Timed)],
            Settled = [.. earlier.Checks.Settled.Union(partialChecks.Settled)],
            Day = Checks.Today,
        };

        return new BuildRecord
        {
            Root = earlier.Root,
            Commit = earlier.Commit,
            Branch = earlier.Branch,
            GitReaders = [.. earlier.GitReaders.Union(answer.GitReaders)],
            Facts = mergedFacts,
            Compilations = [.. compilations.Values.Where(one => mergedFacts.HashOf(one.Assembly) is not null)],
            Copies = [.. earlier.Copies.Union(Pairs(answer.Copies)).Where(IsLive)],
            ReferenceCopies = [.. earlier.ReferenceCopies.Union(Pairs(answer.ReferenceCopies))],
            Readers = readers,
            Uncertain = [.. earlier.Uncertain.Union(uncertain)],
            Isolated = [.. earlier.Isolated.Union(isolated)],
            KnowsBranch = earlier.KnowsBranch || answer.KnowsBranch,
            Hashes = [.. earlier.Hashes.UnionBy(answer.Hashes, hash => hash.Value)],
            Hiding = [.. earlier.Hiding.Union(answer.Hiding)],
            Steps = [.. answer.Steps.UnionBy(earlier.Steps, step => step.Target)],
            Imports = [.. earlier.Imports.Union(answer.Imports)],
            Projects = [.. projectsByKey.Values.OrderBy(p => p.Project, StringComparer.Ordinal).ThenBy(p => p.Framework, StringComparer.Ordinal)],
            Messages = [.. earlier.Messages.Union(answer.Lasting)],
            Said = [.. earlier.Said.Union(answer.Said)],
            Leftovers = [],
            Undeclared = earlier.Undeclared,
            Markers = [.. earlier.Markers.Union(answer.Markers)],
            Checks = checks,
            Scopes = [.. scopesByProject.Values.OrderBy(scope => scope.Project, StringComparer.Ordinal)],
        };
    }
}
