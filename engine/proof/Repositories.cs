using System.Diagnostics;

/// <summary>
/// Настоящие репозитории из engine/study/repositories.txt: движок против двух стоковых сборок с нуля по тому же пути, затем сборка без правок,
/// правка и новый worktree. Каждый отказ движка и каждая разница попадают в таблицу.
/// </summary>
internal static class Repositories
{
    private static readonly string s_table = Host.At("engine/data/coverage.tsv");

    private sealed record Result(string Name, string Commit, string Stock, int Projects, string Engine, int Differences, string Again, string Edit, string EditSame, string Worktree, string WorktreeSame, string Problem);

    private static readonly string[] s_code = ["src", "worker", "roslyn", "engine/host", "engine/trace", "engine/proof"];

    /// <param name="isResumed">Взять готовые итоги прерванного прогона. Итог годится, только если записан тем же кодом из git.</param>
    /// <param name="isStrict">Для CI: отказ движка, его ошибка или любая разница со стоком — провал всего прогона, но после всех репозиториев.</param>
    public static void Run(IReadOnlyList<Source> sources, bool isFull, bool isResumed, bool isStrict = false, string? list = null)
    {
        Provenance.Require(s_code);
        var code = string.Join('\n', s_code.Select(path => Shell.Output("git", ["-C", Host.Root, "rev-parse", $"HEAD:{path}"]).Trim()));
        var failed = new List<string>();
        var ran = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            var mark = Host.At($"artifacts/proof/repositories/{source.Name}.code");
            if (isResumed && File.Exists(mark) && File.ReadAllText(mark) == code)
            {
                Console.WriteLine($"{source.Name}: уже проверен этим же кодом");
                continue;
            }
            ran.Add(source.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(mark)!);
            File.Delete(mark);
            source.Fetch();
            var log = Host.At($"artifacts/proof/repositories/{source.Name}.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            var clock = Stopwatch.StartNew();
            var result = Check(source, log, RepeatCommand(source.Name, list, isStrict));
            Console.WriteLine($"{source.Name}, {clock.Elapsed.TotalMinutes:0.0} мин: {result}");
            File.WriteAllText(Path.ChangeExtension(log, ".tsv"), string.Join('\t', Row(result)));
            File.WriteAllText(mark, code);
        }
        if (isStrict)
            foreach (var source in sources)
                if (Failure(File.ReadAllText(Host.At($"artifacts/proof/repositories/{source.Name}.tsv")).Split('\t')) is { } failure)
                {
                    failed.Add($"{source.Name}: {failure}");
                    if (!ran.Contains(source.Name))
                        PrintSavedDifferences(source.Name);
                }
        if (failed.Count > 0)
            throw new Refusal($"движок не равен стоку (журналы в artifacts/proof/repositories):\n{string.Join('\n', failed)}");
        if (!isFull)
            return;
        Table.Write(s_table, ["name", "commit", "stock", "projects", "engine", "differences", "again", "edit", "edit_same", "worktree", "worktree_same", "problem"],
            Source.All.Select(source => (object[])File.ReadAllText(Host.At($"artifacts/proof/repositories/{source.Name}.tsv")).Split('\t')));
        Provenance.Write([s_table], "mise run engine:proof -- repositories", Source.All.Select(s => (s.Name, $"{s.Repository}@{s.Commit}")), [], s_code);
    }

    private static string RepeatCommand(string name, string? list, bool isStrict) =>
        $"mise run engine:proof -- repositories{(isStrict ? " --strict" : "")}{(list is null ? "" : $" --list {list}")} {name}";

    /// <summary>Печатает сохранённые файлы различий, когда --resume пропустил сам прогон.</summary>
    private static void PrintSavedDifferences(string name)
    {
        var dir = Host.At("artifacts/proof/repositories");
        if (!Directory.Exists(dir))
            return;
        foreach (var file in Directory.EnumerateFiles(dir, $"{name}.*.differences").OrderBy(p => p, StringComparer.Ordinal))
            PrintReport(file, File.ReadAllLines(file));
    }

    /// <summary>
    /// Что в строке таблицы не даёт считать движок равным стоку, или null. Повторная сборка с целями не ошибка, а лишь медленнее:
    /// так и должно быть у проектов Avalonia Community и Trial.
    /// </summary>
    private static string? Failure(string[] row)
    {
        string[] same = ["yes", "as a second stock build"];
        var problem = row.Length > 11 && row[11].Length > 0 ? $" ({row[11]})" : "";
        return row switch
        {
            [_, _, var stock, ..] when stock != "builds" => $"stock: {stock}{problem}",
            [_, _, _, _, var engine, ..] when engine != "builds" => $"engine: {engine}{problem}",
            [_, _, _, _, _, var differences, ..] when differences != "0" => $"differences after the first build: {differences}",
            [_, _, _, _, _, _, var again, ..] when again is not ("nothing" or "targets") => $"repeat build: {again}{problem}",
            [_, _, _, _, _, _, _, var edit, var editSame, ..] when !same.Contains(editSame) => $"edit: {edit}, equal to stock: {editSame}{problem}",
            [_, _, _, _, _, _, _, _, _, var worktree, var worktreeSame, ..] when !same.Contains(worktreeSame) => $"new worktree: {worktree}, equal to stock: {worktreeSame}{problem}",
            _ => null,
        };
    }

    private static string[] Row(Result result) =>
    [
        result.Name, result.Commit, result.Stock, result.Projects.ToString(), result.Engine, result.Differences.ToString(), result.Again, result.Edit, result.EditSame, result.Worktree, result.WorktreeSame,
        result.Problem.ReplaceLineEndings(" ").Replace('\t', ' '),
    ];

    private static Result Check(Source source, string log, string repeat)
    {
        var reportDir = Path.GetDirectoryName(log)!;
        // Убираем следы прошлых прогонов этого репозитория, включая прежнюю папку *.differences.
        var legacy = Host.At($"artifacts/proof/repositories/{source.Name}.differences");
        if (File.Exists(legacy))
            File.Delete(legacy);
        else
            Host.Delete(legacy);
        foreach (var old in Directory.EnumerateFiles(reportDir, $"{source.Name}.*.differences"))
            File.Delete(old);
        foreach (var old in Directory.EnumerateDirectories(reportDir, $"{source.Name}.*.files"))
            Host.Delete(old);
        using var writer = new StreamWriter(log) { AutoFlush = true };
        var root = source.Folder;
        var result = new Result(source.Name, source.Commit, "", 0, "", 0, "", "", "", "", "", "");
        Clean(root);
        var clean = Stock(source.Target);
        writer.WriteLine(clean.Text);
        if (clean.Code != 0)
            return result with { Stock = "fails", Problem = clean.Text.Split('\n').FirstOrDefault(line => line.Contains("error", StringComparison.Ordinal))?.Trim() ?? "" };
        // Сток и сам падает, когда его проекты мешают друг другу. Его неудача — не образец для движка, и в журнале она нужна целиком.
        bool Builds(string folder, string[] kept, Func<Answer> build)
        {
            for (var left = 2; left > 0; left--)
            {
                Clean(folder, kept);
                var answer = build();
                if (answer.Code == 0)
                    return true;
                writer.WriteLine($"стоковая сборка {folder} не удалась:\n{answer.Text}");
            }
            return false;
        }
        var stable = new Snapshot(root);
        var variance = new Trees.StockVariance();
        if (Builds(root, [], () => Reference.FreshStock(source.Target)))
            stable.Vary(new Snapshot(root), variance);
        void LogVariance(string label)
        {
            foreach (var line in variance.FormatSummary(label))
            {
                writer.WriteLine(line);
                Console.WriteLine(line);
            }
        }
        LogVariance(source.Name);
        result = result with { Stock = "builds" };

        Clean(root);
        var home = Host.At($"artifacts/proof/repositories/{source.Name}.home");
        Host.Delete(home);
        using var engine = new Engine(home);
        Snapshot? built = null;
        var first = Host.At($"artifacts/proof/repositories/{source.Name}.first");
        (string Kind, string Text) Build(string target)
        {
            var answer = engine.Build(target);
            writer.WriteLine(answer.Text);
            var last = answer.Text.TrimEnd().Split('\n')[^1];
            return (answer.Text.Contains("the engine did not build this", StringComparison.Ordinal) ? "refused" : answer.Code != 0 ? "failed" : last.Contains("ran the targets", StringComparison.Ordinal) ? "targets" : "quick", last);
        }
        // Файл, который меняется редко, две стоковые сборки могли и не выдать. Поэтому при разнице они повторяются.
        // -1: разницы с чистой сборкой есть, но так же вышло у стоковой сборки, которая до правки уже собирала эту папку. -2: сравнить не с чем, сток не собрался.
        int Differences(string stage, string folder, string target, Snapshot actual, Snapshot? expected, string? edited = null)
        {
            // Файлы движка остаются для разбора разницы.
            var aside = actual == built ? first : Host.At($"artifacts/proof/repositories/{source.Name}.engine");
            if (actual != built)
                Copy(folder, aside);
            string[] kept = edited is null ? [] : [edited];
            var racedChecked = false;
            var seqChecked = false;
            for (var left = 6; ; left--)
            {
                if (expected is null)
                {
                    if (!Builds(folder, kept, () => Stock(target)))
                    {
                        Host.Delete(aside);
                        return -2;
                    }
                    expected = new Snapshot(folder);
                }
                var differences = CompareSnapshots(expected, actual, variance);
                if (!racedChecked && differences.Count > 0 && (left == 0 || differences.All(d => d.StartsWith("differs ", StringComparison.Ordinal) && d.EndsWith(".xml", StringComparison.Ordinal))))
                {
                    racedChecked = true;
                    if (Raced(folder, aside, differences, actual, kept) is { Count: > 0 } raced)
                    {
                        writer.WriteLine($"пишут несколько target framework, остаётся любой: {string.Join(", ", raced)}");
                        differences = [.. differences.Except(raced)];
                    }
                }
                if (differences.Count > 0 && RacedAssemblies(folder, differences, actual, expected) is { Count: > 0 } racedDlls)
                {
                    writer.WriteLine($"сборка в стоке сама выходит в нескольких вариантах с одинаковыми метаданными и IL: {string.Join(", ", racedDlls)}");
                    differences = [.. differences.Except(racedDlls)];
                }
                if (differences.Count == 0 || left == 0)
                {
                    if (differences.Count == 0)
                    {
                        Host.Delete(aside);
                    }
                    else
                    {
                        // Сначала формируем отчёт по обоим деревьям, потом Keep переносит копии и удаляет временную папку движка.
                        var report = FormatDifferences(source.Name, stage, repeat, differences, actual, expected, variance, aside, folder);
                        var reportFile = Host.At($"artifacts/proof/repositories/{source.Name}.{stage}.differences");
                        File.WriteAllLines(reportFile, report);
                        foreach (var line in report)
                            writer.WriteLine(line);
                        PrintReport(reportFile, report);
                        Keep(differences, aside, folder, Host.At($"artifacts/proof/repositories/{source.Name}.{stage}.files"));
                    }
                    return differences.Count;
                }
                if (left == 6 && edited is not null && CompareSnapshots(Second(folder, target, edited), actual, variance).Count == 0)
                {
                    writer.WriteLine($"как у второй стоковой сборки, у чистой иначе: {string.Join(", ", differences)}");
                    Host.Delete(aside);
                    return -1;
                }
                // Если все оставшиеся отличия — .dll с одинаковыми метаданными/IL или с гонкой Compute[ReadOnly]SpanHash
                // (ошибка параллельной генерации Roslyn в DecisionDagRewriter), одна стоковая сборка с ConcurrentBuild=false
                // воспроизводит второй исход гонки детерминированно вместо случайных повторов.
                if (!seqChecked && LooksLikeSpanHashRace(differences, expected, actual))
                {
                    seqChecked = true;
                    if (Builds(folder, kept, () => Reference.FreshStock(target, "-p:ConcurrentBuild=false")))
                        expected.Vary(new Snapshot(folder), variance);
                    LogVariance($"{source.Name} ({stage}, +stock ConcurrentBuild=false)");
                    continue;
                }
                if (Builds(folder, kept, () => Reference.FreshStock(target)))
                    expected.Vary(new Snapshot(folder), variance);
                LogVariance($"{source.Name} ({stage}, +stock retry)");
            }
        }
        // Все target framework проекта могут писать документацию в один файл, и остаётся она от того, кто закончил последним (а при
        // параллельном копировании на Linux — и у стока, и у движка — оборванный на границе 4 КБ точный префикс одного из них).
        // Такая разница законна, только если файл совпадает с одним из вариантов по байтам (или его 4 КБ-префиксом) и лежит в том же или зависимом проекте.
        static List<string> Raced(string folder, string aside, List<string> differences, Snapshot actual, string[] kept)
        {
            const string Mark = "differs ";
            string[] documents = [.. differences.Where(one => one.StartsWith(Mark, StringComparison.Ordinal) && one.EndsWith(".xml", StringComparison.Ordinal)).Select(one => one[Mark.Length..])];
            if (documents.Length == 0)
                return [];
            var wantedNames = documents.Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var candidates = documents.Select(path => Owner(folder, path)).OfType<string>()
                .Concat(Directory.EnumerateFiles(folder, "*.csproj", SearchOption.AllDirectories).Where(p => !p.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
                .Distinct(StringComparer.Ordinal).ToArray();
            var racedByProject = new List<(string Project, string FileName, Dictionary<string, byte[]> Variants)>();
            foreach (var project in candidates)
            {
                System.Xml.Linq.XDocument doc;
                try { doc = System.Xml.Linq.XDocument.Load(project); }
                catch { continue; }
                if (doc.Descendants("TargetFrameworks").FirstOrDefault()?.Value is not { } frameworks || frameworks.Contains('$'))
                    continue;
                var docFiles = doc.Descendants("DocumentationFile").Select(e => Path.GetFileName(e.Value.Replace('\\', '/'))).ToHashSet(StringComparer.Ordinal);
                if (!docFiles.Overlaps(wantedNames) && !documents.Any(d => Owner(folder, d) == project && Path.GetFileNameWithoutExtension(project) == Path.GetFileNameWithoutExtension(d)))
                    continue;
                var projectDir = Path.GetDirectoryName(project)!;
                var perPath = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);
                foreach (var framework in frameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    Clean(folder, kept);
                    if (Reference.Stock(project, "-f", framework).Code != 0)
                        continue;
                    foreach (var xml in Directory.EnumerateFiles(projectDir, "*.xml", SearchOption.AllDirectories).Where(f => wantedNames.Contains(Path.GetFileName(f))))
                    {
                        var rel = Path.GetRelativePath(folder, xml);
                        var bytes = File.ReadAllBytes(xml);
                        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
                        (perPath.TryGetValue(rel, out var map) ? map : perPath[rel] = new(StringComparer.Ordinal)).TryAdd(hash, bytes);
                    }
                }
                foreach (var (rel, variants) in perPath.Where(pair => pair.Value.Count > 1))
                    racedByProject.Add((project, Path.GetFileName(rel), variants));
            }
            if (racedByProject.Count == 0)
                return [];
            static bool MatchesVariant(Dictionary<string, byte[]> variants, string hash, string actualPath) =>
                variants.ContainsKey(hash)
                || (File.Exists(actualPath) && File.ReadAllBytes(actualPath) is { Length: >= 4096 } bytes && bytes.Length % 4096 == 0
                    && variants.Values.Any(v => bytes.Length < v.Length && v.AsSpan(0, bytes.Length).SequenceEqual(bytes)));
            return [.. documents.Where(path => Owner(folder, path) is { } owner && racedByProject.Any(r => r.FileName == Path.GetFileName(path) && MatchesVariant(r.Variants, actual.Hash(path), Path.Combine(aside, path)) && Uses(owner, r.Project))).Select(path => Mark + path)];
        }
        // Один и тот же проект в параллельной сборке (например, через NuGetizer с другим RuntimeIdentifier) может собраться дважды с разным
        // порядком сгенерированных файлов: у его .dll разные MVID при одинаковых метаданных и IL, и разные потребители в той же стоковой
        // сборке берут разные варианты. Законно, только если сама стоковая сборка уже дала >= 2 разных байтовых варианта с одинаковыми
        // метаданными и IL, копия движка совпадает по байтам с одним из них, а у зависимого проекта совпадают метаданные и IL.
        static List<string> RacedAssemblies(string folder, List<string> differences, Snapshot actual, Snapshot expected)
        {
            const string Mark = "differs ";
            string[] dlls = [.. differences.Where(one => one.StartsWith(Mark, StringComparison.Ordinal) && one.EndsWith(".dll", StringComparison.Ordinal)).Select(one => one[Mark.Length..])];
            if (dlls.Length == 0)
                return [];
            var stockGroups = new Dictionary<(string FileName, string TextHash), (HashSet<string> Hashes, HashSet<string> Owners)>();
            foreach (var (rel, rawHash) in expected.RawFiles)
            {
                if (!rel.EndsWith(".dll", StringComparison.Ordinal))
                    continue;
                var textHash = expected.TextHash(rel);
                if (textHash.Length == 0)
                    continue;
                var key = (Path.GetFileName(rel), textHash);
                if (!stockGroups.TryGetValue(key, out var group))
                    stockGroups[key] = group = (new(StringComparer.Ordinal), new(StringComparer.Ordinal));
                group.Hashes.Add(rawHash);
                if (Owner(folder, rel) is { } owner && (Path.GetFileNameWithoutExtension(owner) == Path.GetFileNameWithoutExtension(key.Item1) || rel.Split(Path.DirectorySeparatorChar).Contains("obj")))
                    group.Owners.Add(owner);
            }
            var racedByKey = stockGroups.Where(pair => pair.Value.Hashes.Count > 1).ToDictionary(pair => pair.Key, pair => pair.Value);
            if (racedByKey.Count == 0)
                return [];
            var racedProjects = racedByKey.Values.SelectMany(g => g.Owners).ToHashSet(StringComparer.Ordinal);
            var accepted = new List<string>();
            foreach (var rel in dlls)
            {
                var textHash = actual.TextHash(rel);
                if (textHash.Length == 0 || textHash != expected.TextHash(rel))
                    continue;
                var fileName = Path.GetFileName(rel);
                if (racedByKey.TryGetValue((fileName, textHash), out var raced) && raced.Hashes.Contains(actual.Hash(rel)))
                {
                    accepted.Add(Mark + rel);
                    continue;
                }
                if (Owner(folder, rel) is { } owner && racedProjects.Any(project => Uses(owner, project)))
                    accepted.Add(Mark + rel);
            }
            return accepted;
        }
        static bool Uses(string consumer, string target)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { Path.GetFullPath(consumer) };
            var queue = new Queue<string>(seen);
            var wanted = Path.GetFullPath(target);
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                if (cur == wanted)
                    return true;
                System.Xml.Linq.XDocument doc;
                try { doc = System.Xml.Linq.XDocument.Load(cur); }
                catch { continue; }
                foreach (var inc in doc.Descendants("ProjectReference").Select(e => e.Attribute("Include")?.Value).OfType<string>())
                {
                    var next = Path.GetFullPath(inc.Replace('\\', '/'), Path.GetDirectoryName(cur)!);
                    if (File.Exists(next) && seen.Add(next))
                        queue.Enqueue(next);
                }
            }
            return false;
        }
        static string? Owner(string root, string path)
        {
            for (var folder = Path.GetDirectoryName(Path.Combine(root, path)); folder is not null && folder.Length >= root.Length; folder = Path.GetDirectoryName(folder))
                if (Directory.Exists(folder) && Directory.EnumerateFiles(folder).FirstOrDefault(f => Path.GetExtension(f) is ".csproj" or ".fsproj" or ".vbproj") is { } project)
                    return project;
            return null;
        }
        // Сборка до правки и сборка после неё. Проект может сам создать папку, которую его следующая сборка уже увидит.
        static Snapshot Second(string folder, string target, string edited)
        {
            var path = Path.Combine(folder, edited);
            var content = File.ReadAllBytes(path);
            Clean(folder);
            Shell.Output("git", ["-C", folder, "checkout", "-q", "--", edited]);
            Stock(target);
            File.WriteAllBytes(path, content);
            Stock(target);
            return new Snapshot(folder);
        }
        // Файлы сборки понадобятся, когда в папке уже другое. Одна и та же сборка лежит в десятках bin, поэтому повторы — ссылки: иначе у большого проекта это гигабайты.
        static void Copy(string from, string to)
        {
            Host.Delete(to);
            var known = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).Where(path => Trees.IsOutput(Path.GetRelativePath(from, path)) && !Path.GetRelativePath(from, path).StartsWith(".git", StringComparison.Ordinal)))
            {
                var target = Path.Combine(to, Path.GetRelativePath(from, path));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var content = File.OpenRead(path);
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content));
                if (known.TryGetValue(hash, out var same))
                    File.CreateHardLink(target, same);
                else
                    File.Copy(path, known[hash] = target);
            }
        }
        static void Keep(List<string> differences, string engine, string stock, string to)
        {
            Host.Delete(to);
            foreach (var one in differences.Take(40))
                foreach (var (from, side) in new[] { (engine, "engine"), (stock, "stock") })
                {
                    var path = one[(one.IndexOf(' ') + 1)..].Split(": ", 2)[0];
                    if (!File.Exists(Path.Combine(from, path)))
                        continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(to, side, path))!);
                    File.Copy(Path.Combine(from, path), Path.Combine(to, side, path), overwrite: true);
                }
            Host.Delete(engine);
        }
        static string Verdict(int differences) => differences == 0 ? "yes" : differences == -2 ? "stock does not build it" : differences < 0 ? "as a second stock build" : $"no ({differences})";

        var (kind, text) = Build(source.Target);
        result = result with { Engine = kind == "targets" ? "builds" : kind, Projects = text.Split("projects ") is [_, var tail] ? int.Parse(tail.Split(',')[0]) : 0, Problem = kind is "refused" or "failed" ? Reason(text, log) : Remembered(text) };
        if (kind is "refused" or "failed")
            return result;
        built = new Snapshot(root);
        Copy(root, first);
        (kind, text) = Build(source.Target);
        result = result with { Again = kind == "quick" ? "nothing" : kind, Problem = result.Problem.Length > 0 ? result.Problem : kind == "quick" ? "" : text };

        // Новый worktree берёт исходники у главного вместе с его подставленным global.json.
        var other = Host.At($"artifacts/proof/repositories/{source.Name}.worktree");
        Shell.Capture("git", ["-C", root, "worktree", "remove", "--force", other]);
        Host.Delete(other);
        Shell.Capture("git", ["-C", root, "worktree", "prune"]);
        if (Shell.Capture("git", ["-C", root, "worktree", "add", "-q", "--detach", other]).Code == 0)
        {
            Shell.Capture("git", ["-C", other, "submodule", "update", "-q", "--init", "--depth", "1"]);
            foreach (var changed in Shell.Capture("git", ["-C", root, "ls-files", "-m"]).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(path => File.Exists(Path.Combine(root, path))))
                File.Copy(Path.Combine(root, changed), Path.Combine(other, changed), overwrite: true);
            foreach (var added in Shell.Capture("git", ["-C", root, "ls-files", "-o", "--exclude-standard", "--", "global.json", "*/global.json"]).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                File.Copy(Path.Combine(root, added), Path.Combine(other, added), overwrite: true);
            var target = Path.Combine(other, source.Solution);
            (kind, text) = Build(target);
            result = result with { Worktree = kind };
            if (kind is "quick" or "targets")
            {
                if (kind == "targets")
                    result = result with { Problem = $"{result.Problem} worktree: {text}".Trim() };
                result = result with { WorktreeSame = Verdict(Differences("worktree", other, target, new Snapshot(other), null)) };
            }
            Shell.Capture("git", ["-C", root, "worktree", "remove", "--force", other]);
        }

        var edited = Edit(root);
        (kind, text) = Build(source.Target);
        result = result with { Edit = kind };
        if (kind is "quick" or "targets")
        {
            if (kind == "targets")
                result = result with { Problem = $"{result.Problem} edit: {text}".Trim() };
            result = result with { EditSame = Verdict(Differences("edit", root, source.Target, new Snapshot(root), null, edited)) };
        }
        Shell.Capture("git", ["-C", root, "checkout", "-q", "--", edited]);
        result = result with { Differences = Differences("first", root, source.Target, built, stable) };
        Clean(root);
        return result;
    }

    /// <summary>Сравнивает два снимка, принимая для .dll только отличия, доказанные на повторных стоковых сборках.</summary>
    private static List<string> CompareSnapshots(Snapshot expected, Snapshot actual, Trees.StockVariance variance)
    {
        var differences = Trees.Differences(expected.Files(variance.Files), actual.Files(variance.Files));
        if (differences.Count == 0)
            return differences;
        const string Mark = "differs ";
        var kept = new List<string>(differences.Count);
        foreach (var diff in differences)
        {
            if (diff.StartsWith(Mark, StringComparison.Ordinal))
            {
                var path = diff[Mark.Length..].Split(": ", 2)[0];
                var masked = Trees.MaskedName(path);
                if (path.EndsWith(".dll", StringComparison.Ordinal)
                    && variance.Files.Contains(masked)
                    && expected.Assembly(path) is { } expAsm
                    && actual.Assembly(path) is { } actAsm
                    && variance.CompareDll(masked, expAsm, actAsm).Count == 0)
                    continue;
            }
            kept.Add(diff);
        }
        return kept;
    }

    /// <summary>
    /// Все ли оставшиеся отличия — .dll, которые совпадают по метаданным/IL (только сырые байты PE/MVID) или расходятся
    /// только в порядке словарей и гонке Compute[ReadOnly]SpanHash (ошибка параллельной генерации Roslyn).
    /// </summary>
    private static bool LooksLikeSpanHashRace(List<string> differences, Snapshot expected, Snapshot actual)
    {
        const string Mark = "differs ";
        var sawSpanHash = false;
        foreach (var diff in differences)
        {
            if (!diff.StartsWith(Mark, StringComparison.Ordinal))
                return false;
            var path = diff[Mark.Length..].Split(": ", 2)[0];
            if (!path.EndsWith(".dll", StringComparison.Ordinal))
                return false;
            if (expected.Assembly(path) is not { } expAsm || actual.Assembly(path) is not { } actAsm)
                return false;
            var analysis = Trees.AnalyzeAssemblyPair(expAsm, actAsm);
            if (analysis.OtherDifferences.Count > 0)
                return false;
            if (analysis.SpanHashRaceMethods.Count > 0)
                sawSpanHash = true;
        }
        return sawSpanHash;
    }

    private static List<string> FormatDifferences(string name, string stage, string repeat, List<string> differences, Snapshot actual, Snapshot expected, Trees.StockVariance variance, string engineDir, string stockDir)
    {
        var lines = new List<string>
        {
            $"{name} ({stage}): {differences.Count} difference(s)",
            $"repeat: {repeat}",
        };
        foreach (var one in differences)
        {
            var header = one.Split(": ", 2)[0];
            lines.Add(header);
            lines.AddRange(actual.ExplainLines(one, expected, variance, engineDir, stockDir));
        }
        return lines;
    }

    private static void PrintReport(string reportFile, IReadOnlyList<string> lines)
    {
        const int Limit = 60;
        foreach (var line in lines.Take(Limit))
            Console.WriteLine(line.Length > 300 ? line[..300] : line);
        if (lines.Count > Limit)
            Console.WriteLine($"... ({lines.Count - Limit} more lines in {Path.GetRelativePath(Host.Root, reportFile)})");
    }

    /// <summary>Файлы одной сборки: хеши, небольшие тексты и разобранные сборки (по одному на уникальный SHA-256).</summary>
    private sealed class Snapshot
    {
        private readonly Dictionary<string, string> _files;
        private readonly Dictionary<string, string> _texts;
        // Разобранный IL тысяч сборок занимает гигабайты, а нужен только у отличающихся, поэтому лежит сжатым.
        private readonly Dictionary<string, byte[]?> _assemblies;

        public Snapshot(string root)
        {
            _files = Trees.Read(root);
            var texts = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            var assemblies = new System.Collections.Concurrent.ConcurrentDictionary<string, (byte[]? Packed, string Hash)>(StringComparer.Ordinal);
            Parallel.ForEach(_files, pair =>
            {
                var path = Path.Combine(root, pair.Key);
                if (Path.GetExtension(pair.Key).Equals(".dll", StringComparison.Ordinal))
                {
                    var entry = assemblies.GetOrAdd(pair.Value, _ =>
                    {
                        var lines = new FileInfo(path).Length < 1 << 26 ? Trees.AssemblyLines(path) : null;
                        var hash = lines is null ? "" : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', lines))));
                        return (lines is null ? null : Pack(lines), hash);
                    });
                    if (entry.Hash.Length > 0)
                        texts[pair.Key] = entry.Hash;
                }
                else if (Trees.Text(path) is { } text)
                {
                    texts[pair.Key] = text;
                }
            });
            _texts = new(texts, StringComparer.Ordinal);
            _assemblies = assemblies.ToDictionary(pair => pair.Key, pair => pair.Value.Packed, StringComparer.Ordinal);
        }

        private static byte[] Pack(string[] lines)
        {
            using var packed = new MemoryStream();
            using (var writer = new BinaryWriter(new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionLevel.Fastest)))
            {
                writer.Write(lines.Length);
                foreach (var line in lines)
                    writer.Write(line);
            }
            return packed.ToArray();
        }

        private static string[]? Unpack(byte[]? packed)
        {
            if (packed is null)
                return null;
            using var reader = new BinaryReader(new System.IO.Compression.GZipStream(new MemoryStream(packed), System.IO.Compression.CompressionMode.Decompress));
            var lines = new string[reader.ReadInt32()];
            for (var index = 0; index < lines.Length; index++)
                lines[index] = reader.ReadString();
            return lines;
        }

        public IReadOnlyDictionary<string, string> RawFiles => _files;

        public string Hash(string path) => _files.GetValueOrDefault(path, "");

        public string TextHash(string path) => _texts.GetValueOrDefault(path, "");

        public string[]? Assembly(string path) =>
            Unpack(_files.TryGetValue(path, out var hash) ? _assemblies.GetValueOrDefault(hash)
            : _files.FirstOrDefault(pair => Trees.MaskedName(pair.Key) == path) is { Value: { Length: > 0 } maskedHash } ? _assemblies.GetValueOrDefault(maskedHash)
            : null);

        /// <summary>Добавляет к непостоянным файлы, которые в другой такой же сборке вышли иначе, и фиксирует точный вид отличий для .dll.</summary>
        public void Vary(Snapshot other, Trees.StockVariance variance)
        {
            var changed = _files.Where(pair => other._files.GetValueOrDefault(pair.Key) != pair.Value).Select(pair => pair.Key)
                .Concat(other._files.Keys.Where(path => !_files.ContainsKey(path)))
                .Distinct(StringComparer.Ordinal);
            foreach (var rel in changed)
            {
                var masked = Trees.MaskedName(rel);
                if (rel.EndsWith(".dll", StringComparison.Ordinal))
                    variance.RecordDllPair(masked, Assembly(rel), other.Assembly(rel));
                else
                    variance.Files.Add(masked);
            }
        }

        public Dictionary<string, string> Files(IReadOnlySet<string> unstable) => Trees.Without(_files, unstable, path => _texts.GetValueOrDefault(path, ""));

        /// <summary>Первые строки отличия файла: для текста — строки и столбец, для двоичных и сборок — размер, смещение и состав метаданных/IL.</summary>
        public IReadOnlyList<string> ExplainLines(string difference, Snapshot expected, Trees.StockVariance variance, string engineDir, string stockDir)
        {
            var space = difference.IndexOf(' ');
            var kind = space > 0 ? difference[..space] : "";
            var path = (space > 0 ? difference[(space + 1)..] : difference).Split(": ", 2)[0];
            if (kind is "missing" or "extra")
            {
                var file = Path.Combine(kind == "missing" ? stockDir : engineDir, path);
                var side = kind == "missing" ? "stock" : "engine";
                return ExplainSingle(file, side);
            }
            var masked = Trees.MaskedName(path);
            var isUnstable = variance.Files.Contains(masked);
            var enginePath = Path.Combine(engineDir, path);
            var stockPath = Path.Combine(stockDir, path);
            if (File.Exists(enginePath) && File.Exists(stockPath))
                return ExplainFiles(path, enginePath, stockPath, isUnstable, variance);
            var mine = FindText(path);
            var theirs = expected.FindText(path);
            if (mine is null || theirs is null)
                return [];
            if (isUnstable)
                (mine, theirs) = (Trees.Loose(path, _ => mine, variance.Files), Trees.Loose(path, _ => theirs, variance.Files));
            return ExplainText(mine, theirs);
        }

        private string? FindText(string path) =>
            _texts.TryGetValue(path, out var exact) ? exact : _texts.FirstOrDefault(pair => Trees.MaskedName(pair.Key) == path).Value;

        private static List<string> ExplainSingle(string path, string side)
        {
            if (!File.Exists(path))
                return [];
            var info = new FileInfo(path);
            var lines = new List<string> { $"    {side}: {info.Length} bytes" };
            if (info.Length > 0 && info.Length <= 1 << 20)
            {
                var bytes = File.ReadAllBytes(path);
                if (bytes.AsSpan().IndexOf((byte)0) < 0)
                    foreach (var line in System.Text.Encoding.UTF8.GetString(bytes).Split('\n').Take(3))
                        lines.Add($"    {side}: {Clip(line.TrimEnd('\r'))}");
            }
            return lines;
        }

        private static List<string> ExplainFiles(string relative, string enginePath, string stockPath, bool isUnstable, Trees.StockVariance variance)
        {
            var eLen = new FileInfo(enginePath).Length;
            var sLen = new FileInfo(stockPath).Length;
            if (eLen > 8 << 20 || sLen > 8 << 20)
                return [$"    binary: engine {eLen} bytes, stock {sLen} bytes"];
            var eBytes = File.ReadAllBytes(enginePath);
            var sBytes = File.ReadAllBytes(stockPath);
            if (eBytes.AsSpan().IndexOf((byte)0) < 0 && sBytes.AsSpan().IndexOf((byte)0) < 0)
            {
                var eText = System.Text.Encoding.UTF8.GetString(eBytes);
                var sText = System.Text.Encoding.UTF8.GetString(sBytes);
                if (isUnstable && (Path.GetExtension(relative) is ".json" or ".cs" || relative.EndsWith("BrowserTools.Config.js", StringComparison.Ordinal)))
                    (eText, sText) = (Trees.Loose(relative, _ => eText, variance.Files), Trees.Loose(relative, _ => sText, variance.Files));
                var textDiff = ExplainText(eText, sText);
                if (textDiff.Count > 0)
                    return textDiff;
            }
            var limit = Math.Min(eBytes.Length, sBytes.Length);
            var off = 0;
            while (off < limit && eBytes[off] == sBytes[off])
                off++;
            var lines = new List<string> { $"    binary: engine {eBytes.Length} bytes, stock {sBytes.Length} bytes, first diff at byte {off}" };
            lines.Add($"    engine@{off}: {HexSnippet(eBytes, off)}");
            lines.Add($"    stock@{off}:  {HexSnippet(sBytes, off)}");
            if (Path.GetExtension(relative).Equals(".dll", StringComparison.OrdinalIgnoreCase)
                && Trees.AssemblyLines(enginePath) is { } eAsm && Trees.AssemblyLines(stockPath) is { } sAsm)
            {
                if (eAsm.SequenceEqual(sAsm, StringComparer.Ordinal))
                {
                    lines.Add("    assembly: metadata, IL and references match (only raw PE bytes differ)");
                }
                else if (isUnstable)
                {
                    var rejected = variance.CompareDll(Trees.MaskedName(relative), sAsm, eAsm);
                    if (rejected.Count == 0)
                        lines.Add($"    assembly: matches stock variance ({variance.DllKind(Trees.MaskedName(relative))})");
                    else
                        foreach (var item in rejected.Take(6))
                            lines.Add($"    assembly {Clip(item)}");
                }
                else
                {
                    var eSet = eAsm.ToHashSet(StringComparer.Ordinal);
                    var sSet = sAsm.ToHashSet(StringComparer.Ordinal);
                    foreach (var only in eAsm.Where(l => !sSet.Contains(l)).Take(3))
                        lines.Add($"    assembly engine: {Clip(only)}");
                    foreach (var only in sAsm.Where(l => !eSet.Contains(l)).Take(3))
                        lines.Add($"    assembly stock:  {Clip(only)}");
                }
            }
            return lines;
        }

        private static List<string> ExplainText(string mine, string theirs)
        {
            var left = mine.Split('\n');
            var right = theirs.Split('\n');
            var total = Math.Max(left.Length, right.Length);
            var lines = new List<string>();
            var crlfOnly = true;
            var shown = 0;
            for (var i = 0; i < total; i++)
            {
                var rawA = i < left.Length ? left[i] : null;
                var rawB = i < right.Length ? right[i] : null;
                if (rawA == rawB)
                    continue;
                var a = rawA?.TrimEnd('\r') ?? "<EOF>";
                var b = rawB?.TrimEnd('\r') ?? "<EOF>";
                if (a != b)
                    crlfOnly = false;
                if (shown >= 3)
                    continue;
                shown++;
                var (la, lb, col) = a == b
                    ? (VisibleCr(rawA ?? "<EOF>"), VisibleCr(rawB ?? "<EOF>"), "")
                    : ClipAroundDiff(a, b);
                lines.Add($"    line {i + 1}{col}: engine: {la}");
                lines.Add($"    line {i + 1}{col}: stock:  {lb}");
            }
            if (shown > 0 && crlfOnly)
                lines.Insert(0, "    line endings differ (CRLF vs LF)");
            return lines;
        }

        private static string VisibleCr(string s) => Clip(s.Replace("\r", "\\r", StringComparison.Ordinal));

        private static string Clip(string s) => s.Length > 220 ? s[..220] + "..." : s;

        private static (string Left, string Right, string Col) ClipAroundDiff(string a, string b)
        {
            const int Max = 220;
            if (a.Length <= Max && b.Length <= Max)
                return (a, b, "");
            var limit = Math.Min(a.Length, b.Length);
            var col = 0;
            while (col < limit && a[col] == b[col])
                col++;
            var start = Math.Max(0, col - 40);
            static string Slice(string s, int start, int max)
            {
                if (start >= s.Length)
                    return start > 0 ? "...<EOL>" : "<EOL>";
                var len = Math.Min(max, s.Length - start);
                return (start > 0 ? "..." : "") + s.Substring(start, len) + (start + len < s.Length ? "..." : "");
            }
            return (Slice(a, start, Max), Slice(b, start, Max), $", col {col + 1}");
        }

        private static string HexSnippet(byte[] bytes, int off)
        {
            if (off >= bytes.Length)
                return "<EOF>";
            var count = Math.Min(16, bytes.Length - off);
            var slice = bytes.AsSpan(off, count);
            var hex = Convert.ToHexStringLower(slice);
            var ascii = new string([.. slice.ToArray().Select(b => b is >= 32 and < 127 ? (char)b : '.')]);
            return $"{hex} |{ascii}|";
        }
    }

    private static string Reason(string last, string log) =>
        File.ReadLines(log).LastOrDefault(line => line.StartsWith("sfah: the engine did not", StringComparison.Ordinal)) ?? File.ReadLines(log).LastOrDefault(line => line.Contains(": error ", StringComparison.Ordinal)) ?? last;

    private static string Remembered(string text) => text.Contains("not remembered: ", StringComparison.Ordinal) ? text[text.IndexOf("not remembered: ", StringComparison.Ordinal)..] : "";

    private static Answer Stock(string target) => Reference.Stock(target);

    /// <summary>Комментарий в конце исходника, который лежит глубже и правее остальных: выбор должен быть один и тот же.</summary>
    private static string Edit(string root)
    {
        string[] all = Shell.Capture("git", ["-C", root, "ls-files", "--", "*.cs"]).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var sources = all.Where(path => !path.Contains("est", StringComparison.Ordinal) && !path.Contains("ample", StringComparison.Ordinal) && !path.Contains("emplate", StringComparison.Ordinal) && !path.Contains("enchmark", StringComparison.Ordinal)).ToArray();
        // Одно из этих слов может быть и в имени самого проекта.
        var chosen = (sources.Length > 0 ? sources : all) is var known ? known[known.Length / 2] : "";
        File.AppendAllText(Path.Combine(root, chosen), "\n// edited\n");
        return chosen;
    }

    /// <summary>Убирает всё, чего нет в git, кроме подставленного global.json.</summary>
    internal static void Clean(string root, params string[] kept) =>
        Shell.Output("git", ["-C", root, "clean", "-xfdq", "-e", "global.json", .. kept.SelectMany(path => new[] { "-e", path })]);
}
