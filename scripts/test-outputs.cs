#!/usr/bin/env dotnet
// Сверяет папки, которые sfah test собрал без MSBuild, с чистой стоковой сборкой тех же исходников на том же месте после каждой случайной правки.
//   mise run test:outputs -- [--steps 12] [--seed 1] [--jobs 4] [--sdk версия] [--keep]
//   mise run test:outputs -- --url адрес --commit коммит --target путь [--restore путь] [--filter выражение]   вместо примера из tests/outputs
//   mise run test:outputs -- --bugs [имя ...]   внести в воркер ошибки из tests/outputs-bugs и убедиться, что сверка находит каждую
// После правки сравниваются имена, права и содержимое всех файлов в bin и obj, результаты каждого теста и код выхода. Время от времени за sfah
// идёт обычная dotnet build: она не должна ни пересобрать, ни изменить ни одной сборки.
#:include lib/Build.cs
#:include lib/Options.cs
#:include lib/Probe.cs

using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

return Host.Script(() =>
{
    string Value(string name, string otherwise) => Array.IndexOf(args, name) is >= 0 and var at && at + 1 < args.Length ? args[at + 1] : otherwise;
    var sdk = Value("--sdk", Build.Versions()[^1].Version);
    var setup = new Setup(
        Value("--url", ""), Value("--commit", ""), Value("--target", ""), Value("--filter", ""), sdk, int.Parse(Value("--steps", "12")), args.Contains("--keep"),
        Host.At($"artifacts/dist/bin/sfah{Host.Exe}"));
    var seed = int.Parse(Value("--seed", "1"));
    var work = Host.At("artifacts/outputs");
    Directory.CreateDirectory(work);
    if (args.Contains("--bugs"))
    {
        var names = args.SkipWhile(arg => arg != "--bugs").Skip(1).TakeWhile(arg => !arg.StartsWith('-')).ToArray();
        Prove(setup, names.Length > 0 ? names : [.. Directory.GetFiles(Host.At("tests/outputs-bugs"), "*.patch").Select(path => Path.GetFileNameWithoutExtension(path)).Order(StringComparer.Ordinal)], work);
        return;
    }
    var jobs = int.Parse(Value("--jobs", setup.Url.Length > 0 ? "1" : "4"));
    var runs = new Arena[jobs];
    Parallel.For(0, jobs, new ParallelOptions { MaxDegreeOfParallelism = jobs }, index =>
    {
        runs[index] = new Arena(setup, Path.Combine(work, $"run{index}-{Path.GetFileNameWithoutExtension(setup.Url)}"), seed + index);
        runs[index].Run();
    });
    Console.WriteLine($"шагов {runs.Sum(run => run.Steps)}, без MSBuild {runs.Sum(run => run.Direct)}, сравнено файлов {runs.Sum(run => run.Compared)}, " +
        $"проверок dotnet build следом {runs.Sum(run => run.Rebuilt)}, расхождений {runs.Sum(run => run.Problems.Count)}");
    foreach (var group in runs.SelectMany(run => run.Reasons).GroupBy(reason => reason).OrderByDescending(group => group.Count()))
        Console.WriteLine($"  отдано dotnet build {group.Count()}: {group.Key}");
    if (runs.Any(run => run.Problems.Count > 0))
        throw new Refusal("папки sfah отличаются от стоковых");
    if (runs.Sum(run => run.Direct) == 0)
        throw new Refusal("ни одна правка не прошла без MSBuild, сверять было нечего");
});

static void Prove(Setup setup, string[] bugs, string work)
{
    var missed = new List<string>();
    Parallel.ForEach(bugs, new ParallelOptions { MaxDegreeOfParallelism = 2 }, bug =>
    {
        var tree = Path.Combine(work, "bug-" + bug);
        Host.Delete(tree);
        foreach (var name in new[] { "worker", "scripts", "roslyn", "src/sfah.targets" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(tree, name))!);
            if (Directory.Exists(Host.At(name)))
                Host.Copy(Host.At(name), Path.Combine(tree, name));
            else
                File.Copy(Host.At(name), Path.Combine(tree, name));
        }
        foreach (var name in new[] { "mise.toml", "mise.lock" })
            File.Copy(Host.At(name), Path.Combine(tree, name));
        Host.Copy(Host.At("artifacts/roslyn"), Path.Combine(tree, "artifacts/roslyn"));
        Host.Copy(Host.At("artifacts/stamps"), Path.Combine(tree, "artifacts/stamps"));
        // Только отметка: Roslyn берётся готовый, а если он устарел, сборка копии откажет, а не соберёт другой.
        var fetched = Path.Combine(".roslyn", setup.Sdk, ".fetched");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(tree, fetched))!);
        File.Copy(Host.At(fetched), Path.Combine(tree, fetched));
        Probe.Run("git", ["apply", "--ignore-whitespace", Host.At($"tests/outputs-bugs/{bug}.patch")], tree, [("GIT_CEILING_DIRECTORIES", work)]).Require();
        Probe.Run("dotnet", ["run", "--file", "scripts/build.cs", "--", "worker", setup.Sdk], tree, seconds: 1200).Require();
        var dist = Path.Combine(tree, "dist");
        Directory.CreateDirectory(Path.Combine(dist, "bin"));
        File.Copy(setup.Sfah, Path.Combine(dist, "bin", Path.GetFileName(setup.Sfah)));
        Directory.CreateDirectory(Path.Combine(dist, "libexec/sfah"));
        Directory.Move(Path.Combine(tree, "artifacts/workers"), Path.Combine(dist, "libexec/sfah/workers"));
        var broken = setup with { Sfah = Path.Combine(dist, "bin", Path.GetFileName(setup.Sfah)), Steps = 7 };
        // Первая строка патча: правки, на которых ошибка обязана проявиться. Сверка о ней ничего не знает.
        var history = File.ReadLines(Host.At($"tests/outputs-bugs/{bug}.patch")).First()["edits: ".Length..].Split(", ");
        foreach (var seed in new[] { 1 })
        {
            var arena = new Arena(broken, Path.Combine(tree, "run"), seed) { StopAtFirst = true, IsQuiet = true, History = history };
            arena.Run();
            if (arena.Problems.Count > 0)
            {
                // Расхождение, которое видно и у исправного sfah, ничего о внесённой ошибке не говорит.
                var clean = new Arena(setup with { Steps = arena.Steps }, Path.Combine(tree, "clean"), seed) { IsQuiet = true, History = history };
                clean.Run();
                if (clean.Problems.Count > 0)
                {
                    Console.WriteLine($"{bug}: исправный sfah расходится сам: {clean.Problems[0]}");
                    break;
                }
                Console.WriteLine($"{bug}: найдена, seed {seed}, шаг {arena.Steps}: {arena.Problems[0]}");
                Host.Delete(tree);
                return;
            }
        }
        lock (missed)
            missed.Add(bug);
        Console.WriteLine($"{bug}: НЕ НАЙДЕНА");
    });
    if (missed.Count > 0)
        throw new Refusal($"сверка не нашла: {string.Join(", ", missed)}");
}

internal sealed record Setup(string Url, string Commit, string Target, string Filter, string Sdk, int Steps, bool Keep, string Sfah)
{
    public string[] Targets => Url.Length > 0 ? [Target] : ["XTests", "NTests", "MTests", "PTests"];
}

/// <summary>Одно дерево исходников и история правок в нём.</summary>
internal sealed partial class Arena(Setup setup, string work, int seed)
{
    private readonly Random _random = new(seed);
    // Пути попадают в PDB, поэтому обе сборки идут в одной и той же папке, а готовая пока отодвигается.
    private readonly string _tree = Path.Combine(work, "tree");
    private readonly string _ours = Path.Combine(work, "ours");
    private readonly string _home = Path.Combine(work, "home");

    public int Steps { get; private set; }
    public int Direct { get; private set; }
    public int Compared { get; private set; }
    public int Rebuilt { get; private set; }
    public List<string> Problems { get; } = [];
    public List<string> Reasons { get; } = [];
    public bool StopAtFirst { get; init; }
    public bool IsQuiet { get; init; }
    /// <summary>Правки каждого шага по именам. Без них правки случайные.</summary>
    public string[] History { get; init; } = [];

    private (string, string?)[] Environment(bool own) =>
    [
        ("SFAH_HOME", _home), ("SFAH_TEST_DEADLINE", "3600"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0"), ("MSBUILDDISABLENODEREUSE", "1"),
        // Стоковая сборка не должна проходить через sfah link пользователя.
        ("SfahDisabled", own ? null : "true"), ("DOTNET_CLI_TELEMETRY_OPTOUT", "1"),
    ];

    private Answer Git(params string[] arguments) =>
        Probe.Run("git", ["-c", "user.name=test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", .. arguments], _tree);

    public void Run()
    {
        Host.Delete(work);
        Directory.CreateDirectory(work);
        if (setup.Url.Length == 0)
        {
            Host.Copy(Host.At("tests/outputs"), _tree, "bin", "obj", "TestResults");
            Git("init", "-q").Require();
            File.WriteAllText(Path.Combine(_tree, "global.json"), $$$"""{"sdk":{"version":"{{{setup.Sdk}}}","rollForward":"disable"}}""");
            Git("add", "-A").Require();
            Git("commit", "-q", "-m", "start").Require();
        }
        else
        {
            var source = Host.At($"artifacts/outputs/source-{Path.GetFileNameWithoutExtension(setup.Url)}");
            if (!Directory.Exists(source))
            {
                Host.Run("git", ["init", "-q", source]);
                Host.Run("git", ["-C", source, "fetch", "-q", "--depth", "1", setup.Url, setup.Commit]);
                Host.Run("git", ["-C", source, "checkout", "-q", "FETCH_HEAD"]);
            }
            Host.Copy(source, _tree);
        }
        try
        {
            for (Steps = 0; Steps < setup.Steps && !(StopAtFirst && Problems.Count > 0); Steps++)
            {
                var edits = Steps == 0 ? "без правок" : string.Join(", ", History.Length > 0 ? History.Select(Edit) : Enumerable.Range(0, _random.Next(1, 3)).Select(_ => Edit()));
                Step(edits, setup.Targets[seed % setup.Targets.Length]);
            }
        }
        finally
        {
            Probe.Run(setup.Sfah, ["stop"], _tree, Environment(own: true));
            if (!setup.Keep && Problems.Count == 0)
                Host.Delete(work);
        }
    }

    /// <summary>Строки итога: сколько тестов прошло, упало и пропущено.</summary>
    private static HashSet<string> Counts(string text) => [.. CountLine().Matches(text).Select(match => $"{match.Groups[1].Value} {match.Groups[2].Value}")];

    [GeneratedRegex(@"^\s*(total|failed|succeeded|skipped): (\d+)\s*$", RegexOptions.Multiline)]
    private static partial Regex CountLine();

    private void Step(string edits, string target)
    {
        string[] filter = setup.Filter.Length > 0 ? ["--filter", setup.Filter] : [];
        var ours = Probe.Run(setup.Sfah, ["test", target, "-v", .. filter], _tree, Environment(own: true), seconds: 1200);
        var handed = Handed().Match(ours.Text);
        if (handed.Success)
            Reasons.Add(Regex.Replace(handed.Groups[1].Value.Trim(), @"\d+", "N"));
        else
            Direct++;
        var results = Trx(Path.Combine(_home, "tests"));
        foreach (var file in Host.Files(Path.Combine(_home, "tests")).Where(path => path.EndsWith(".trx", StringComparison.Ordinal)).ToList())
            File.Delete(file);

        Directory.Move(_tree, _ours);
        Host.Copy(_ours, _tree, "bin", "obj", "TestResults");
        var built = Probe.Run("dotnet", ["build", target, "-nologo", "-v:q", "-tl:off", "-p:UseSharedCompilation=false"], _tree, Environment(own: false), seconds: 1800);
        var expected = built.Code != 0 ? 1 : 0;
        if (built.Code == 0)
        {
            var folder = Path.Combine(work, "trx");
            Host.Delete(folder);
            // Приложение Microsoft.Testing.Platform файла с результатами без расширения не пишет, там сравниваются числа тестов и код выхода.
            var isPlatform = target == "PTests" || File.Exists(Path.Combine(_tree, "global.json")) && File.ReadAllText(Path.Combine(_tree, "global.json")).Contains("Microsoft.Testing.Platform", StringComparison.Ordinal);
            string[] test = isPlatform && target != "PTests" ? ["test", "--project", target, "--no-build"] : ["test", target, "--no-build", "--logger", "trx", "--results-directory", folder];
            var tested = Probe.Run("dotnet", [.. test, .. filter], _tree, Environment(own: false), seconds: 1800);
            expected = tested.Code == 0 ? 0 : 3;
            var stock = Trx(folder);
            // dotnet test считает успехом и запуск, где не нашлось ни одного теста, а sfah test — нет.
            if (stock.Count == 0 && !isPlatform || tested.Text.Contains("Zero tests ran", StringComparison.Ordinal))
                expected = 2;
            if (isPlatform)
                (stock, results) = (Counts(tested.Text), Counts(ours.Text));
            if ((!isPlatform || target != "PTests") && !stock.SetEquals(results))
                Problem(edits, target, $"результаты тестов: только у стока [{string.Join("; ", stock.Except(results).Take(3))}], только у sfah [{string.Join("; ", results.Except(stock).Take(3))}]\n{ours.Text}");
            Compare(edits, target);
        }
        if (expected != ours.Code)
            Problem(edits, target, $"код выхода {ours.Code}, а по стоковой сборке {expected}:\n{ours.Text}\n{built.Text}");
        Host.Delete(_tree);
        Directory.Move(_ours, _tree);
        if (!IsQuiet)
            Console.WriteLine($"seed {seed}, шаг {Steps}, {target}: {edits}; код {ours.Code}, {(handed.Success ? "dotnet build: " + handed.Groups[1].Value.Trim() : "без MSBuild")}, {ours.Seconds:0.0} с");
        if (built.Code == 0 && _random.Next(3) == 0)
            Rebuild(edits, target);
    }

    /// <summary>Обычная сборка следом обязана признать всё готовым.</summary>
    private void Rebuild(string edits, string target)
    {
        Rebuilt++;
        var before = Assemblies();
        var answer = Probe.Run("dotnet", ["build", target, "-nologo", "-v:d", "-tl:off", "-p:UseSharedCompilation=false"], _tree, Environment(own: false), seconds: 1800);
        if (answer.Code != 0)
            Problem(edits, target, "dotnet build следом не прошла:\n" + answer.Text);
        var changed = Assemblies().Where(pair => !before.TryGetValue(pair.Key, out var old) || old != pair.Value).Select(pair => pair.Key).ToList();
        if (changed.Count > 0)
            Problem(edits, target, $"dotnet build следом заново записала {string.Join(", ", changed.Take(4))}: {string.Join("; ", Newer().Matches(answer.Text).Select(match => match.Value).Distinct().Take(3))}");
    }

    [GeneratedRegex(@"Input file ""[^""]*"" is newer than output file ""[^""]*""|Output file ""[^""]*"" does not exist")]
    private static partial Regex Newer();

    /// <summary>Время записи и содержимое сборок в obj: туда их пишет только компилятор.</summary>
    private Dictionary<string, string> Assemblies() => Outputs(_tree)
        .Where(name => (name.EndsWith(".dll", StringComparison.Ordinal) || name.EndsWith(".pdb", StringComparison.Ordinal)))
        .ToDictionary(name => name, name => $"{(name.Contains("/obj/") ? File.GetLastWriteTimeUtc(Path.Combine(_tree, name)).Ticks : 0)} {Host.Hash(_tree, [Path.Combine(_tree, name)])}");

    private static IEnumerable<string> Outputs(string root) => Host.Files(root).Select(file => Host.Slashes(Path.GetRelativePath(root, file)))
        .Where(name => name.Split('/').Any(part => part is "bin" or "obj") && !name.Contains("/TestResults/", StringComparison.Ordinal) && !name.StartsWith(".git/", StringComparison.Ordinal));

    /// <summary>Файлы, которые и две стоковые сборки одних исходников пишут по-разному: в них случайные ключи и время.</summary>
    private HashSet<string>? _unstable;

    /// <summary>Имя без хешей содержимого, которые SDK вставляет в имена сжатых файлов.</summary>
    private static string Stable(string name) => name.Contains("/compressed/", StringComparison.Ordinal) ? name[..(name.IndexOf("/compressed/", StringComparison.Ordinal) + 12)] : name;

    private HashSet<string> FindUnstable(string target)
    {
        var other = Path.Combine(work, "other");
        Directory.Move(_tree, other);
        Host.Copy(other, _tree, "bin", "obj", "TestResults");
        Probe.Run("dotnet", ["build", target, "-nologo", "-v:q", "-tl:off", "-p:UseSharedCompilation=false"], _tree, Environment(own: false), seconds: 1800).Require();
        var (first, second) = (Outputs(other).ToHashSet(StringComparer.Ordinal), Outputs(_tree).ToHashSet(StringComparer.Ordinal));
        var result = first.Except(second).Concat(second.Except(first)).Concat(first.Intersect(second)
            .Where(name => !File.ReadAllBytes(Path.Combine(other, name)).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(_tree, name))))).Select(Stable).ToHashSet(StringComparer.Ordinal);
        Host.Delete(other);
        // Сборки и описания зависимостей обязаны совпадать всегда. В чужом проекте бывает генератор, который каждый раз пишет другое:
        // тогда у стока нет одного верного ответа, и такую сборку сверяют только тесты.
        string[] random = [.. result.Where(name => Regex.IsMatch(name, @"\.(dll|pdb|exe|deps\.json|runtimeconfig\.json|resources)$")).Order(StringComparer.Ordinal)];
        if (random.Length > 0 && (setup.Url.Length == 0 || random.Any(name => !Regex.IsMatch(name, @"\.(dll|pdb)$"))))
            throw new Refusal($"стоковая сборка сама пишет {random[0]} по-разному");
        if (random.Length > 0)
            Console.WriteLine($"{target}: стоковая сборка каждый раз пишет по-разному, поэтому побайтно не сверяются {string.Join(", ", random)}");
        if (!IsQuiet && result.Count > 0)
            Console.WriteLine($"{target}: и у стока непостоянны {string.Join(", ", result.Order(StringComparer.Ordinal))}");
        return result;
    }

    private void Compare(string edits, string target)
    {
        _unstable ??= FindUnstable(target);
        // Стоковая сборка собрала только нужное этой цели, у sfah рядом лежат папки прошлых целей.
        var stock = Outputs(_tree).ToHashSet(StringComparer.Ordinal);
        var folders = stock.Select(Folder).ToHashSet(StringComparer.Ordinal);
        var ours = Outputs(_ours).Where(name => folders.Contains(Folder(name))).ToHashSet(StringComparer.Ordinal);
        foreach (var name in stock.Except(ours).Where(name => !IsDisposable(name) && !_unstable.Contains(Stable(name))))
            Problem(edits, target, $"нет файла {name}");
        foreach (var name in ours.Except(stock).Where(name => !IsDisposable(name) && !_unstable.Contains(Stable(name))))
            Problem(edits, target, $"лишний файл {name}");
        foreach (var name in stock.Intersect(ours).Where(name => !IsDisposable(name) && !_unstable.Contains(Stable(name))))
        {
            Compared++;
            var (expected, actual) = (File.ReadAllBytes(Path.Combine(_tree, name)), File.ReadAllBytes(Path.Combine(_ours, name)));
            if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(Path.Combine(_tree, name)) is var mode && File.GetUnixFileMode(Path.Combine(_ours, name)) is var other && mode != other)
                Problem(edits, target, $"другие права {name}: {other} вместо {mode}");
            if (expected.AsSpan().SequenceEqual(actual))
                continue;
            // Порядок строк списка файлов зависит от того, что сборка застала на месте.
            if (name.EndsWith(".FileListAbsolute.txt", StringComparison.Ordinal) && Lines(expected).SetEquals(Lines(actual)))
                continue;
            Problem(edits, target, $"другое содержимое {name}");
        }

        static HashSet<string> Lines(byte[] content) => [.. Encoding.UTF8.GetString(content).Split('\n')];
        static string Folder(string name) => name[..Math.Max(name.LastIndexOf("/obj/", StringComparison.Ordinal), name.LastIndexOf("/bin/", StringComparison.Ordinal))];
    }

    /// <summary>Файлы, которые не читает никто, кроме задачи, которая их пишет: без них она просто начинает сначала.</summary>
    private static bool IsDisposable(string name) => Path.GetFileName(name) is "project.nuget.cache" || name.EndsWith(".nuget.dgspec.json", StringComparison.Ordinal)
        || name.EndsWith(".AssemblyReference.cache", StringComparison.Ordinal) || name.EndsWith(".GenerateResource.cache", StringComparison.Ordinal)
        // В этих кэшах время записи файлов wwwroot, и с другим временем задача считает заново.
        || name.EndsWith(".dswa.cache.json", StringComparison.Ordinal);

    private void Problem(string edits, string target, string text)
    {
        Problems.Add($"seed {seed}, шаг {Steps}, {target}, {edits}: {text}");
        if (!IsQuiet)
            Console.WriteLine("РАСХОЖДЕНИЕ " + Problems[^1]);
    }

    private static HashSet<string> Trx(string folder) => [.. Host.Files(folder).Where(path => path.EndsWith(".trx", StringComparison.Ordinal))
        .SelectMany(path => XDocument.Load(path).Descendants().Where(element => element.Name.LocalName == "UnitTestResult"))
        .Select(result => $"{result.Attribute("testName")?.Value}={result.Attribute("outcome")?.Value}")];

    [GeneratedRegex(@"^sfah: building with dotnet build: (.*)$", RegexOptions.Multiline)]
    private static partial Regex Handed();

    // Правки

    private int _number;

    private string Edit(string? wanted = null)
    {
        _number++;
        var edits = setup.Url.Length > 0 ? General() : [.. General(), .. General(), .. Sample()];
        var (name, apply) = wanted is null ? edits[_random.Next(edits.Length)] : edits.First(edit => edit.Item1 == wanted);
        return apply() is { } file ? $"{name} {file}" : $"{name} (нечего менять)";
    }

    private string? Change(string path, Func<string, string?> change)
    {
        var full = Path.Combine(_tree, path);
        if (!File.Exists(full) || change(File.ReadAllText(full)) is not { } text)
            return null;
        File.WriteAllText(full, text);
        return path;
    }

    private string? Pick(Func<string, bool> filter)
    {
        var files = Git("ls-files", "-co", "--exclude-standard").Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (setup.Url.Length > 0)
        {
            // В чужом решении много проектов, а цели нужны немногие: их назвала сборка.
            const string List = ".FileListAbsolute.txt";
            var projects = Outputs(_tree).Where(name => name.EndsWith(List, StringComparison.Ordinal)).Select(name => Path.GetFileName(name[..^List.Length])).ToHashSet(StringComparer.Ordinal);
            string[] folders = [.. files.Where(name => projects.Contains(Path.GetFileName(name))).Select(name => Host.Slashes(Path.GetDirectoryName(name)!) + "/")];
            if (folders.Length > 0)
                files = [.. files.Where(name => folders.Any(folder => name.StartsWith(folder, StringComparison.Ordinal)))];
        }
        var names = files
            .Where(name => File.Exists(Path.Combine(_tree, name)) && filter(name)).Order(StringComparer.Ordinal).ToArray();
        return names.Length == 0 ? null : names[_random.Next(names.Length)];
    }

    private static bool IsCode(string name) => name.EndsWith(".cs", StringComparison.Ordinal);

    /// <summary>Вставляет строку после открывающей скобки, перед которой стоит <paramref name="before"/>.</summary>
    private string? Insert(Regex before, string text)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            if (Pick(IsCode) is { } path && Change(path, old => before.Matches(old) is { Count: > 0 } found && found[_random.Next(found.Count)] is var match
                    ? old[..(match.Index + match.Length)] + text + old[(match.Index + match.Length)..] : null) is { } changed)
                return changed;
        }
        return null;
    }

    [GeneratedRegex(@"^    (public|private|protected|internal)[^=;{}\n]*\([^;{}]*\)\s*\n    \{", RegexOptions.Multiline)]
    private static partial Regex Method();

    [GeneratedRegex(@"^(public|internal)[^=;{}\n]* class [^;{}()\n]*\s*\n\{", RegexOptions.Multiline)]
    private static partial Regex Type();

    private (string, Func<string?>)[] General() =>
    [
        ("тело метода", () => Insert(Method(), $" System.GC.KeepAlive({_number});")),
        ("тело метода", () => Insert(Method(), $" System.GC.KeepAlive(\"{_number}\");")),
        ("открытый метод", () => Insert(Type(), $" public static int Added{_number}(int value) => value + {_number};")),
        ("закрытый метод", () => Insert(Type(), $" private static int Hidden{_number}(int value) => value;")),
        ("комментарий", () => Insert(Type(), $" // {_number}\n")),
        // В чужом проекте ошибку снимает только возврат к коммиту, поэтому там она реже, а сам возврат ведёт к первому коммиту.
        ("ошибка компиляции", () => _random.Next(setup.Url.Length > 0 ? 6 : 3) == 0 ? Insert(Method(), $" missing{_number}();") : null),
        ("новый файл", () =>
        {
            var near = Pick(IsCode);
            var path = near is null ? null : Path.Combine(Path.GetDirectoryName(near)!, $"Extra{_number}.cs");
            if (path is not null)
                File.WriteAllText(Path.Combine(_tree, path), $"namespace Extra; internal static class Extra{_number} {{ public static string Text => \"{_number}\"; }}\n");
            return path;
        }),
        ("удалённый файл", () =>
        {
            var path = Pick(name => IsCode(name) && Path.GetFileName(name).StartsWith("Extra", StringComparison.Ordinal));
            if (path is not null)
                File.Delete(Path.Combine(_tree, path));
            return path;
        }),
        ("переименованный файл", () =>
        {
            var path = Pick(name => IsCode(name) && Path.GetFileName(name) != "Program.cs");
            if (path is not null)
                File.Move(Path.Combine(_tree, path), Path.Combine(_tree, Path.GetDirectoryName(path)!, $"Extra{_number}{Path.GetFileName(path)}"));
            return path;
        }),
        ("возврат к коммиту", () => { Git("checkout", "-q", setup.Url.Length > 0 ? setup.Commit : "HEAD", "--", "."); Git("clean", "-fdq"); return "."; }),
        ("коммит", () => { Git("add", "-A"); Git("commit", "-q", "-m", $"edit {_number}"); return "."; }),
        ("новое время записи", () =>
        {
            var path = Pick(IsCode);
            if (path is not null)
                File.SetLastWriteTimeUtc(Path.Combine(_tree, path), DateTime.UtcNow);
            return path;
        }),
    ];

    private (string, Func<string?>)[] Sample() =>
    [
        // CA2211 в .editorconfig примера — ошибка: её находит анализатор, а не компилятор.
        ("ошибка анализатора", () => _random.Next(3) == 0 || History.Length > 0 ? Insert(Type(), $" public static int Visible{_number};") : null),
        ("константа", () => Change("Core/Rates.cs", old => Regex.Replace(old, @"PerPage = \d+", $"PerPage = {_number + 3}"))),
        ("упавший тест", () => Change("Core/Rates.cs", old => old.Replace("\"large\"", "\"huge\""))),
        ("исправленный тест", () => Change("Core/Rates.cs", old => old.Replace("\"huge\"", "\"large\""))),
        ("файл содержимого", () => Change("Text/greeting.txt", _ => $"Hello {_number}\n")),
        ("вложенный ресурс", () => Change("Text/notes.txt", _ => $"note {_number}\n")),
        ("ресурс .resx", () => Change("Text/Words.resx", old => Regex.Replace(old, "<value>shelf[^<]*<", $"<value>shelf {_number}<"))),
        ("перевод .resx", () => Change("Text/Words.de.resx", old => Regex.Replace(old, "<value>Regal[^<]*<", $"<value>Regal {_number}<"))),
        ("страница Razor", () => Change("Web/Pages/Index.cshtml", old => old + $"<p>{_number}</p>\n")),
        ("файл wwwroot", () => Change("Web/wwwroot/site.css", old => old + $"p {{ margin: {_number}px }}\n")),
        ("новый файл wwwroot", () => { File.WriteAllText(Path.Combine(_tree, $"Web/wwwroot/extra{_number}.css"), $"i {{ top: {_number}px }}\n"); return $"Web/wwwroot/extra{_number}.css"; }),
        ("настройки", () => Change("Web/appsettings.json", _ => $$"""{ "Title": "Shelf {{_number}}" }""" + "\n")),
        ("файл проекта", () => Change("Core/Core.csproj", _ => $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><Version>1.0.{_number}</Version></PropertyGroup></Project>\n")),
        ("Directory.Build.props", () => Change("Directory.Build.props", old => Regex.Replace(old, "<LangVersion>|<NoWarn>.*</NoWarn><LangVersion>", $"<NoWarn>CS{_number + 1000}</NoWarn><LangVersion>"))),
        (".editorconfig", () => { File.WriteAllText(Path.Combine(_tree, ".editorconfig"), $"root = true\n[*.cs]\ndotnet_diagnostic.CA{1000 + _number}.severity = warning\n"); return ".editorconfig"; }),
    ];
}
