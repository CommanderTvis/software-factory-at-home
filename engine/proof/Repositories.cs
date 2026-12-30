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
    public static void Run(IReadOnlyList<Source> sources, bool isFull, bool isResumed, bool isStrict = false)
    {
        Provenance.Require(s_code);
        var code = string.Join('\n', s_code.Select(path => Shell.Output("git", ["-C", Host.Root, "rev-parse", $"HEAD:{path}"]).Trim()));
        var failed = new List<string>();
        foreach (var source in sources)
        {
            var mark = Host.At($"artifacts/proof/repositories/{source.Name}.code");
            if (isResumed && File.Exists(mark) && File.ReadAllText(mark) == code)
            {
                Console.WriteLine($"{source.Name}: уже проверен этим же кодом");
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(mark)!);
            File.Delete(mark);
            source.Fetch();
            var log = Host.At($"artifacts/proof/repositories/{source.Name}.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            var clock = Stopwatch.StartNew();
            var result = Check(source, log);
            Console.WriteLine($"{source.Name}, {clock.Elapsed.TotalMinutes:0.0} мин: {result}");
            File.WriteAllText(Path.ChangeExtension(log, ".tsv"), string.Join('\t', Row(result)));
            File.WriteAllText(mark, code);
        }
        if (isStrict)
            foreach (var source in sources)
                if (Failure(File.ReadAllText(Host.At($"artifacts/proof/repositories/{source.Name}.tsv")).Split('\t')) is { } failure)
                    failed.Add($"{source.Name}: {failure}");
        if (failed.Count > 0)
            throw new Refusal($"движок не равен стоку (журналы в artifacts/proof/repositories):\n{string.Join('\n', failed)}");
        if (!isFull)
            return;
        Table.Write(s_table, ["name", "commit", "stock", "projects", "engine", "differences", "again", "edit", "edit_same", "worktree", "worktree_same", "problem"],
            Source.All.Select(source => (object[])File.ReadAllText(Host.At($"artifacts/proof/repositories/{source.Name}.tsv")).Split('\t')));
        Provenance.Write([s_table], "mise run engine:proof -- repositories", Source.All.Select(s => (s.Name, $"{s.Repository}@{s.Commit}")), [], s_code);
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

    private static Result Check(Source source, string log)
    {
        using var writer = new StreamWriter(log) { AutoFlush = true };
        var root = source.Folder;
        var result = new Result(source.Name, source.Commit, "", 0, "", 0, "", "", "", "", "", "");
        Clean(root);
        var clean = Stock(source.Target);
        writer.WriteLine(clean.Text);
        if (clean.Code != 0)
            return result with { Stock = "fails", Problem = clean.Text.Split('\n').FirstOrDefault(line => line.Contains("error", StringComparison.Ordinal))?.Trim() ?? "" };
        var stable = new Snapshot(root);
        var unstable = new HashSet<string>();
        Clean(root);
        Reference.FreshStock(source.Target);
        stable.Vary(new Snapshot(root), unstable);
        writer.WriteLine($"меняются от раза к разу: {string.Join(", ", unstable)}");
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
        // -1: разницы с чистой сборкой есть, но так же вышло у стоковой сборки, которая до правки уже собирала эту папку.
        int Differences(string folder, string target, Snapshot actual, Snapshot? expected, string? edited = null)
        {
            // Файлы движка остаются для разбора разницы.
            var aside = actual == built ? first : Host.At($"artifacts/proof/repositories/{source.Name}.engine");
            if (actual != built)
                Copy(folder, aside);
            string[] kept = edited is null ? [] : [edited];
            var racedChecked = false;
            for (var left = 6; ; left--)
            {
                if (expected is null)
                {
                    Clean(folder, kept);
                    Stock(target);
                    expected = new Snapshot(folder);
                }
                var differences = Trees.Differences(expected.Files(unstable), actual.Files(unstable));
                if (!racedChecked && differences.Count > 0 && (left == 0 || differences.All(d => d.StartsWith("differs ", StringComparison.Ordinal) && d.EndsWith(".xml", StringComparison.Ordinal))))
                {
                    racedChecked = true;
                    if (Raced(folder, aside, differences, actual, kept) is { Count: > 0 } raced)
                    {
                        writer.WriteLine($"пишут несколько target framework, остаётся любой: {string.Join(", ", raced)}");
                        differences = [.. differences.Except(raced)];
                    }
                }
                if (differences.Count == 0 || left == 0)
                {
                    if (differences.Count == 0)
                        Host.Delete(aside);
                    else
                        Keep(differences, aside, folder, Host.At($"artifacts/proof/repositories/{source.Name}.differences"));
                    foreach (var one in differences)
                        writer.WriteLine($"{one}{actual.Explain(one, expected)}");
                    return differences.Count;
                }
                if (left == 6 && edited is not null && Trees.Differences(Second(folder, target, edited).Files(unstable), actual.Files(unstable)).Count == 0)
                {
                    writer.WriteLine($"как у второй стоковой сборки, у чистой иначе: {string.Join(", ", differences)}");
                    Host.Delete(aside);
                    return -1;
                }
                Clean(folder, kept);
                Reference.FreshStock(target);
                expected.Vary(new Snapshot(folder), unstable);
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
                    var path = one[(one.IndexOf(' ') + 1)..];
                    if (!File.Exists(Path.Combine(from, path)))
                        continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(to, side, path))!);
                    File.Copy(Path.Combine(from, path), Path.Combine(to, side, path), overwrite: true);
                }
            Host.Delete(engine);
        }
        static string Verdict(int differences) => differences == 0 ? "yes" : differences < 0 ? "as a second stock build" : $"no ({differences})";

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
                result = result with { WorktreeSame = Verdict(Differences(other, target, new Snapshot(other), null)) };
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
            result = result with { EditSame = Verdict(Differences(root, source.Target, new Snapshot(root), null, edited)) };
        }
        Shell.Capture("git", ["-C", root, "checkout", "-q", "--", edited]);
        result = result with { Differences = Differences(root, source.Target, built, stable) };
        Clean(root);
        return result;
    }

    /// <summary>Файлы одной сборки: хеши и сами небольшие тексты, чтобы разницу было видно, когда файлов уже нет.</summary>
    private sealed class Snapshot(string root)
    {
        private readonly Dictionary<string, string> _files = Trees.Read(root);
        private readonly Dictionary<string, string> _texts = Texts(root);

        private static Dictionary<string, string> Texts(string root)
        {
            var found = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            Parallel.ForEach(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories), path =>
            {
                var relative = Path.GetRelativePath(root, path);
                if (!relative.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal) && Trees.IsOutput(relative) && Trees.Text(path) is { } text)
                    found[relative] = text;
            });
            return new(found, StringComparer.Ordinal);
        }

        public string Hash(string path) => _files.GetValueOrDefault(path, "");

        /// <summary>Добавляет к непостоянным файлы, которые в другой такой же сборке вышли иначе. Для .xml свободное сравнение сверяет канонический состав member, а гонки target framework по-прежнему проверяет Raced.</summary>
        public void Vary(Snapshot other, HashSet<string> unstable) =>
            unstable.UnionWith(_files.Where(pair => other._files.GetValueOrDefault(pair.Key) != pair.Value).Select(pair => pair.Key).Concat(other._files.Keys.Where(path => !_files.ContainsKey(path))).Select(Trees.MaskedName));

        public Dictionary<string, string> Files(IReadOnlySet<string> unstable) => Trees.Without(_files, unstable, path => _texts.GetValueOrDefault(path, ""));

        /// <summary>Первая строка, в которой расходятся два текста.</summary>
        public string Explain(string difference, Snapshot expected)
        {
            var path = difference[(difference.IndexOf(' ') + 1)..];
            if (!_texts.TryGetValue(path, out var mine) || !expected._texts.TryGetValue(path, out var theirs))
                return "";
            var (left, right) = (mine.Split('\n'), theirs.Split('\n'));
            var at = Enumerable.Range(0, Math.Min(left.Length, right.Length)).FirstOrDefault(i => left[i] != right[i], Math.Min(left.Length, right.Length) - 1);
            static string Short(string line) => line.Length > 300 ? line[..300] : line;
            return $"\n    движок: {Short(left[at])}\n    сток:   {Short(right[at])}";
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
