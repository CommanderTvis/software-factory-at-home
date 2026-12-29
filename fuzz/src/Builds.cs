using System.Diagnostics;
using System.Text.Json;

namespace Sfah.Fuzz;

/// <summary>
/// Сборки после <c>sfah link</c> против стокового csc: каждый записанный файл побайтно, сообщения и код завершения. Несколько worktree
/// с путями разной длины собирают одно и то же одновременно, поэтому почти каждый результат переносится из соседнего.
/// </summary>
internal sealed class Builds(IReadOnlyDictionary<string, string> options, string repository, string program, string temporary, TextWriter output)
{
    /// <summary>Состояние, на котором сборки разошлись. Этого хватает для повтора: первым собирает один worktree, вторым другой.</summary>
    private sealed record Info(string? Sdk, string Target, int Seed, string Parent, bool SameCommit, string[] Places, int First, int Second, string[] Difference);

    private const string File = "build.json";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private string Option(string name, string fallback) => options.TryGetValue(name, out var value) ? value : fallback;

    private int Number(string name, int fallback) => options.TryGetValue(name, out var value) ? int.Parse(value) : fallback;

    private readonly Lock gate = new();
    private int compared, files, solutions, checks, red, next;

    public static bool IsCase(string folder) => System.IO.File.Exists(Path.Combine(folder, File));

    public int Run()
    {
        var root = Search.Root(options, repository);
        var solution = Path.GetFullPath(Option("--solution", Path.Combine(repository, "fuzz/solution/Shop.slnx")));
        string[] sdks = options.TryGetValue("--sdk", out var list) ? list.Split(',') : Search.Supported(repository);
        var limit = options.TryGetValue("--time", out var time) ? Search.Time(time) : (TimeSpan?)null;
        var brief = options.ContainsKey("--short");
        var episodes = Number("--episodes", limit is null ? sdks.Length : int.MaxValue);
        var (original, binary) = State.Read(root);
        binary["signing.snk"] = System.IO.File.ReadAllBytes(Path.Combine(repository, "tests/signing.snk"));
        var cases = Path.GetFullPath(Option("--out", Path.Combine(repository, "artifacts/fuzz/cases")));
        var found = new List<string>();
        var watch = Stopwatch.StartNew();
        var (moved, cached, whole, seen) = (0, 0, 0, 0);
        var refusals = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var seed = Number("--seed", 1);
        for (var episode = 0; episode < episodes && found.Count < Number("--max-cases", int.MaxValue) && !(watch.Elapsed > limit); episode++, seed++)
        {
            var settings = new Settings(program, sdks[episode % sdks.Length], Path.GetRelativePath(root, solution).Replace('\\', '/'), Number("--memory", 1536));
            // У соседних seed первые числа Random почти одинаковы, и целый прогон доставались бы одни и те же настройки.
            var random = new Random((int)((uint)seed * 2654435761));
            var places = BuildSketch.Places(random, Number("--trees", 4));
            output.WriteLine($"seed {seed}, SDK {settings.Sdk}, worktree: {string.Join(", ", places.Select(place => place.Length > 30 ? place[..10] + "…" + place.Length : place))}");
            // Пути с пробелами и не латиницей MSBuild берёт в кавычки: иногда у всех worktree, иногда только у некоторых.
            var parent = random.Next(2) == 0 ? "w" : "w ё";
            var sameCommit = random.Next(2) == 0;
            using var site = new Site(settings, Path.Combine(temporary, "e" + episode), parent, sameCommit, places, repository);
            var finding = Episode(site, random, settings.Pin(original), binary, brief ? 4 : Number("--steps", 60), () => watch.Elapsed > limit);
            var (m, c, w) = site.Served();
            foreach (var reason in site.Refusals())
                refusals[reason] = refusals.GetValueOrDefault(reason) + 1;
            (moved, cached, whole, seen) = (moved + m, cached + c, whole + w, seen + m + c + w);
            if (finding is not { } difference)
                continue;
            found.Add(Report(settings, binary, seed, parent, sameCommit, places, difference, cases));
        }
        output.WriteLine($"\nсверено компиляций {compared}, файлов {files}, из них сборок целиком через dotnet build {solutions}, с ошибками {red}; sfah check рядом со сборками {checks}; {watch.Elapsed.TotalSeconds:0} с");
        output.WriteLine($"ответы воркера на сборки: перенесено {moved}, из кэша как есть {cached}, скомпилировано {whole}");
        foreach (var (reason, count) in refusals.OrderByDescending(pair => pair.Value))
            output.WriteLine($"  не перенесено {count}: {reason}");
        foreach (var line in BuildTree.Unstable)
            output.WriteLine($"  стоковый csc против самого себя, {line}");
        output.WriteLine(found.Count == 0 ? "расхождений нет" : $"расхождений {found.Count}:");
        found.ForEach(folder => output.WriteLine("  " + folder));
        if (found.Count > 0)
            return 1;
        // Подмена csc при любом сбое молча зовёт стоковый, и тогда сравнивать было бы нечего.
        if (moved >= Math.Max(1, (moved + whole) / 10) && seen >= compared * 9 / 10)
            return 0;
        output.WriteLine("прогон недействителен: перенесено слишком мало сборок или часть собрана мимо воркера");
        return 2;
    }

    private sealed record Finding(State State, int Tree, string Project, string[] Lines, Compiled? Stock, Compiled? Ours);

    private void Log(string line)
    {
        if (!options.ContainsKey("--quiet"))
            output.WriteLine(line);
    }

    private Finding? Episode(Site site, Random random, State start, IReadOnlyDictionary<string, byte[]> binary, int rounds, Func<bool> expired)
    {
        Finding? finding = null;
        void Compare(State state, int tree, string what, int count, int written, string[] different, Compiled? stock = null, Compiled? ours = null)
        {
            Interlocked.Add(ref compared, count);
            Interlocked.Add(ref files, written);
            if (different.Length == 0)
                return;
            lock (gate)
                finding ??= new Finding(state, tree, what, different, stock, ours);
        }

        var trees = site.Trees;
        // Настоящий MSBuild с пустого места: он же называет аргументы для быстрых шагов.
        for (var attempt = 0; ; attempt++)
        {
            var lead = BuildSketch.Decorate(random, start);
            var built = 0;
            string? reason = null;
            Arena.OnThreads(trees.Length, tree =>
            {
                trees[tree].Write(lead, binary);
                if (trees[tree].Build(out var count, out var stock, out var ours) is not { } different)
                {
                    lock (gate)
                        reason ??= stock.Lines.FirstOrDefault(line => line.Contains("error", StringComparison.Ordinal)) ?? $"код {stock.ExitCode}";
                    return;
                }
                Interlocked.Increment(ref built);
                Interlocked.Increment(ref solutions);
                Compare(lead, tree, "dotnet build", count, trees[tree].Units.Sum(unit => unit.Outputs.Length), different, stock, ours);
            });
            if (finding is not null)
                return finding;
            if (built == trees.Length)
            {
                if (lead.Files["Directory.Build.props"].Contains("<PathMap>", StringComparison.Ordinal))
                    Log("  с PathMap: файлы не переносятся, а копируются");
                start = lead;
                break;
            }
            // Придуманные вместе настройки могли не собраться: тогда нужны другие.
            Log($"  решение не собралось в {trees.Length - built} worktree из {trees.Length}, другой набор настроек: {reason}");
            if (attempt == 5)
                return null;
        }

        var green = new List<State> { start };
        for (var round = 1; round <= rounds && !expired() && finding is null; round++)
        {
            var state = green[^1];
            var note = "";
            var chance = random.NextDouble();
            if (chance < 0.12 && green.Count > 1)
                (state, note) = (green[random.Next(green.Count)], "возврат к прежнему состоянию");
            else if (chance < 0.45)
                (state, note) = BuildSketch.Add(random, state, Interlocked.Increment(ref next) + 1000);
            else
                (state, note) = Edit(random, state);
            // Почти все worktree получают одно и то же, остальные отстают.
            var states = trees.Select((_, tree) => tree == 0 || random.NextDouble() < 0.85 ? state : green[^1]).ToArray();
            var (cold, all, check) = (random.NextDouble() < 0.03, random.NextDouble() < 0.1, random.NextDouble() < 0.15 ? random.Next(trees.Length) : -1);
            var ok = new bool[trees.Length];
            Arena.OnThreads(trees.Length, tree =>
            {
                var current = trees[tree];
                current.Write(states[tree], binary);
                var checking = tree == check ? Task.Factory.StartNew(() => site.Sfah.Check(current.Root, full: false), TaskCreationOptions.LongRunning) : null;
                ok[tree] = current.Compile(all, cold, (unit, different, stock, ours) => Compare(states[tree], tree, unit.Name, 1, unit.Outputs.Length, different, stock, ours));
                if (checking is null)
                    return;
                Interlocked.Increment(ref checks);
                if (checking.Result is var answer && answer.Green != ok[tree])
                    Compare(states[tree], tree, "sfah check", 0, 0, [$"проверка: код {answer.ExitCode}, сборка {(ok[tree] ? "прошла" : "не прошла")}", .. answer.Lines.Where(line => !line.Contains("пропущен", StringComparison.Ordinal)).Take(8), .. answer.Problem is { } problem ? [problem] : Array.Empty<string>()]);
            });
            Interlocked.Add(ref red, ok.Count(good => !good));
            Log($"  {round,4} {(ok[0] ? "зелёный" : "красный"),-7} {note.ReplaceLineEndings(" ")}");
            if (ok[0])
                green.Add(state);
        }
        return finding;
    }

    /// <summary>Правка обычного фаззера, которой не нужен новый план MSBuild.</summary>
    private static (State, string) Edit(Random random, State state)
    {
        while (true)
        {
            var at = random.Next(Edits.All.Sum(edit => edit.Weight));
            var edit = Edits.All.First(edit => (at -= edit.Weight) < 0);
            var context = new EditContext(random, state, [], []);
            if (!edit.Apply(context) || context.State.Hash == state.Hash || state.Difference(context.State).Keys.Any(path => !State.IsSource(path) || state.Projects.Owner(path) is null))
                continue;
            return (context.State, $"{edit.Name}: {context.Note}");
        }
    }

    /// <summary>Повторяет находку двумя сборками на пустом кэше, убирает лишние файлы и записывает случай.</summary>
    private string Report(Settings settings, IReadOnlyDictionary<string, byte[]> binary, int seed, string parent, bool sameCommit, string[] places, Finding finding, string cases)
    {
        output.WriteLine($"расхождение: {finding.Project} в worktree {places[finding.Tree]}");
        foreach (var line in finding.Lines.Take(8))
            output.WriteLine("  " + line);
        var folder = Path.Combine(cases, $"build-{settings.Sdk}-seed{seed}");
        Tool.Delete(folder);
        var trials = 0;
        // Сжатие не должно добавлять ошибок компиляции: красное состояние годится, только если таким оно было с самого начала.
        var canBeRed = true;
        string[]? Try(State state, int first)
        {
            var again = Repeat(settings, state, binary, parent, sameCommit, places, first, finding.Tree, Path.Combine(temporary, "shrink" + trials++), out _, out var isGreen);
            if (!isGreen && !canBeRed)
                return null;
            if (again is { Length: > 0 })
                canBeRed = !isGreen;
            return again;
        }
        var (state, lines, from) = (finding.State, (string[]?)null, -1);
        for (var first = 0; first < places.Length && lines is null; first++)
        {
            if (first != finding.Tree && Try(state, first) is { Length: > 0 } again)
                (lines, from) = (again, first);
        }
        if (lines is not null)
        {
            var watch = Stopwatch.StartNew();
            var limit = Search.Time(Option("--shrink-time", "5m"));
            // Сначала уходят добавленные файлы, половинами, потом остальные файлы кода и проекты поодиночке.
            for (var size = Removable(state).Length; size >= 1 && watch.Elapsed < limit; size = size == 1 ? 0 : (size + 1) / 2)
            {
                foreach (var chunk in Removable(state).Chunk(size))
                {
                    if (watch.Elapsed > limit)
                        break;
                    var smaller = state.With(chunk.Select(path => KeyValuePair.Create(path, (string?)null)));
                    if (Try(smaller, from) is { Length: > 0 } still)
                        (state, lines) = (smaller, still);
                }
            }
        }
        State.Write(Path.Combine(folder, "start"), state, binary);
        // Сами файлы нужны, если случай держится на порядке потоков и больше не повторится.
        Save(folder, finding.Stock, finding.Ours, finding.Lines);
        System.IO.File.WriteAllText(Path.Combine(folder, File), JsonSerializer.Serialize(new Info(settings.Sdk, settings.Target, seed, parent, sameCommit, places, from, finding.Tree, lines ?? finding.Lines), Json));
        output.WriteLine(lines is null ? $"Две сборки с пустым кэшем расхождения не дают. Случай записан как есть: {folder}" : $"Сжато за {trials} запусков. Случай: {folder}");
        foreach (var line in lines ?? [])
            output.WriteLine("  " + line);
        return folder;
    }

    private static void Save(string folder, Compiled? stock, Compiled? ours, string[] lines)
    {
        foreach (var (side, answer) in new[] { ("csc", stock), ("sfah", ours) })
        {
            Directory.CreateDirectory(Path.Combine(folder, "files", side));
            foreach (var (name, content) in (answer?.Files ?? []).Where(file => lines.Any(line => line.Contains(file.Key, StringComparison.Ordinal))))
                System.IO.File.WriteAllBytes(Path.Combine(folder, "files", side, name.Replace('/', '_')), content);
        }
    }

    private static string[] Removable(State state) => [.. state.Sources.Where(path => state.Projects.Owner(path) is not null).OrderByDescending(BuildSketch.IsExtra)];

    /// <param name="isGreen">Решение собралось целиком. Если нет, сравнивались только собранные проекты.</param>
    /// <returns>Расхождения во втором worktree, пусто, если их нет, null, если не собирается ни один проект.</returns>
    private string[]? Repeat(Settings settings, State state, IReadOnlyDictionary<string, byte[]> binary, string parent, bool sameCommit, string[] places, int first, int second, string directory, out string served, out bool isGreen, string? keep = null)
    {
        (served, isGreen) = ("", false);
        using var site = new Site(settings, directory, parent, sameCommit, places, repository);
        foreach (var tree in new[] { first, second })
        {
            site.Trees[tree].Write(state, binary);
            if (site.Trees[tree].Build(out _, out var stock, out var ours, partly: true) is not { } different)
                return null;
            isGreen = stock.ExitCode == 0;
            if (different.Length == 0 && tree == first)
                continue;
            var (moved, cached, whole) = site.Served();
            if (keep is not null && different.Length > 0)
                Save(keep, stock, ours, different);
            served = string.Join("; ", site.Refusals().Prepend($"перенесено {moved}, скомпилировано {whole}"));
            return different;
        }
        return [];
    }

    public int Replay(string folder)
    {
        var info = JsonSerializer.Deserialize<Info>(System.IO.File.ReadAllText(Path.Combine(folder, File)), Json)!;
        var (state, binary) = State.Read(Path.Combine(folder, "start"));
        var different = Repeat(new Settings(program, info.Sdk, info.Target, Number("--memory", 1536)), state, binary, info.Parent, info.SameCommit, info.Places, Math.Max(info.First, 0), info.Second, temporary, out var served, out var isGreen, keep: folder);
        output.WriteLine($"{Path.GetFileName(folder.TrimEnd('/'))}: {(different is null ? "решение не собирается" : different.Length == 0 ? "расхождения нет" : "расхождение: " + string.Join("\n  ", different))} ({served}{(isGreen ? "" : "; в решении есть ошибки, сравнивались собранные проекты")})");
        return different is null ? 2 : different.Length == 0 ? 0 : 1;
    }

    /// <summary>Настоящие git worktree по выбранным путям, каждый на своём коммите, и один sfah на всех.</summary>
    private sealed class Site : IDisposable
    {
        private readonly string directory, trace;

        public Sfah Sfah { get; }

        public BuildTree[] Trees { get; }

        public Site(Settings settings, string directory, string parent, bool sameCommit, string[] places, string repository)
        {
            this.directory = directory;
            trace = Path.Combine(directory, "trace.tsv");
            Tool.Delete(directory);
            var origin = Path.Combine(directory, "origin");
            Directory.CreateDirectory(origin);
            Tool.Git(origin, "init", "-q", "-b", "main");
            // С адресом репозитория SDK вкладывает в PDB файл SourceLink, а в нём стоит путь worktree. Без него и с одним коммитом
            // проекты с PathMap берутся из соседнего worktree как есть.
            if (!sameCommit)
                Tool.Git(origin, "remote", "add", "origin", "https://github.com/example/example");
            Tool.Git(origin, "commit", "-q", "--allow-empty", "-m", "начало");
            string[] roots = [.. places.Select(place => Path.Combine(directory, parent, place))];
            foreach (var (root, index) in roots.Select((root, index) => (root, index)).OrderBy(pair => pair.root.Length))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(root)!);
                Tool.Git(origin, "worktree", "add", "-q", "--detach", root);
                if (!sameCommit)
                    Tool.Git(root, "commit", "-q", "--allow-empty", "-m", "worktree " + index);
            }
            Sfah = new Sfah(settings, Path.Combine(directory, "home"), parallel: null, trace: trace);
            var shim = Path.Combine(directory, "shim");
            var sdk = Tool.Run("dotnet", "/", ["--list-sdks"]).Output.Split('\n').First(line => line.StartsWith(settings.Sdk + " ", StringComparison.Ordinal));
            BuildTree.Install(shim, settings.Program, repository, Path.Combine(sdk[(sdk.IndexOf('[') + 1)..].TrimEnd().TrimEnd(']'), settings.Sdk!, "Roslyn/bincore"));
            Trees = [.. roots.Select(root => new BuildTree(root, settings, Sfah, shim, directory, roots))];
        }

        /// <summary>Чем воркер отвечал на сборки. Генератор решения собирают и проверки, но в папку кэша: такие строки не в счёт.</summary>
        public (int Moved, int Cached, int Whole) Served()
        {
            if (!System.IO.File.Exists(trace))
                return default;
            var stages = System.IO.File.ReadLines(trace).Select(line => line.Split('\t')).Where(parts => parts.Length > 2 && parts[0] == "stage" && !parts[1].StartsWith(Path.Combine(directory, "home"), StringComparison.Ordinal)).Select(parts => parts[2]).CountBy(stage => stage).ToDictionary();
            return (stages.GetValueOrDefault("moved"), stages.GetValueOrDefault("copied"), stages.GetValueOrDefault("built"));
        }

        /// <summary>Почему воркер отказался переносить сборки. Про исключение остаётся только его первая строка.</summary>
        public string[] Refusals()
        {
            // Сначала пробуется перенос без компиляции, потом с ней: отказать могут оба.
            string[] marks = ["результат другого worktree не перенесён: ", "без компиляции не перенесён: "];
            var logs = Path.Combine(directory, "home/logs");
            return !Directory.Exists(logs) ? [] : [.. Directory.GetFiles(logs, "roslyn*").SelectMany(System.IO.File.ReadLines)
                .Select(line => (Line: line, Mark: marks.FirstOrDefault(mark => line.Contains(mark, StringComparison.Ordinal)))).Where(pair => pair.Mark is not null)
                .Select(pair => pair.Line[pair.Line.IndexOf(pair.Mark!, StringComparison.Ordinal)..])];
        }

        public void Dispose()
        {
            Sfah.Dispose();
            Tool.Delete(directory);
        }
    }
}
