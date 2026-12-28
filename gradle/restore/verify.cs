#!/usr/bin/env dotnet
// Сверяет наш загрузчик со стоковым Gradle: граф каждой разрешаемой конфигурации с причинами и ошибками, файлы и их SHA-256.
//
//   mise run gradle:restore:verify                          выдуманные сборки: 6 серий по 40 проектов, потом те же с каждой нарочной ошибкой
//   mise run gradle:restore:verify -- --seeds 20 --no-faults     больше серий без нарочных ошибок
//   mise run gradle:restore:verify -- --gradle 7.6.3        те же серии на другой версии Gradle
//   mise run gradle:restore:verify -- --real                открытые проекты из verify-subjects.json; нужна сеть, пока зеркало не наполнено
//   mise run gradle:restore:verify -- --engine              то же через `sfah gradle`: загрузчик включает сам движок, без `sfah maven on`
//   mise run gradle:restore:verify -- --crowd               много сборок сразу, убитый демон, испорченное хранилище, --offline
//   mise run gradle:restore:verify -- --save                записать итог с паспортом в gradle/restore/results
//
// Серия идёт в три шага: пустые папки; та же сборка после того, как в репозиториях появились новые версии и снимки, а один репозиторий закрыли для группы;
// новая домашняя папка Gradle при полном хранилище демона, а пароли в сборке уже не те.
// Сверяются и запросы: имя не должно дойти до репозитория, куда его не пускают фильтр или порядок репозиториев.
// Код 0 — расхождений нет, и каждая нарочная ошибка найдена.
#:property PublishAot=false
#:include lib/Engine.cs
#:include lib/Invented.cs
#:include lib/Crowd.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:restore:verify -- [--seeds 6] [--first 1] [--projects 40] [--gradle 9.9.4] [--fault имя]... [--no-faults] [--real] [--crowd] [--engine] [--subject имя]... [--online] [--save]", ["--seeds", "--first", "--projects", "--fault", "--subject", "--gradle"], ["--no-faults", "--real", "--crowd", "--engine", "--online", "--save"]);
    string[] code = ["gradle/restore/verify.cs", "gradle/restore/verify-subjects.json", "gradle/restore/lib", "gradle/restore/gradle", "gradle/restore/hook", "gradle/restore/mirror.cs", "src", "Cargo.lock", .. options.Has("--engine") ? new[] { "gradle/engine/java", "gradle/engine/patches", "gradle/engine/plugins", "gradle/engine/build.cs" } : []];
    if (options.Has("--save") && Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
        throw new Refusal($"итог на незакоммиченном коде не повторить:\n{changed}");
    var lab = Path.Combine(Lab.Root, "invented", "repositories");
    Runner.IsPatched = options.Has("--engine");
    Engine.Build(withFaults: !options.Has("--real") && !options.Has("--crowd"));
    using var mirror = new Mirror(isOffline: !options.Has("--online"), lab);
    var (table, bad, file) = options.Has("--real") ? Real.Run(options.All("--subject"))
        : options.Has("--crowd") && Crowd.Run(mirror) is var (rows, wrong) ? (rows, wrong, "verify-crowd.tsv") : Series(options, lab, mirror);
    if (options.Has("--save") && table.Count > 1)
    {
        var path = Host.At($"gradle/restore/results/{file}");
        // Открытые проекты сверяются часами, поэтому таблицу можно дополнять частями: строка проекта заменяет прежнюю.
        var isPart = options.Has("--real") && File.Exists(path);
        if (isPart)
        {
            Provenance.Load(path);
            var known = table.Skip(1).Select(r => r.Split('\t')[0]).ToHashSet();
            table = [table[0], .. File.ReadAllLines(path).Skip(1).Where(r => !known.Contains(r.Split('\t')[0])).Concat(table.Skip(1)).Order(StringComparer.Ordinal)];
        }
        File.WriteAllLines(path, table);
        Console.WriteLine(Provenance.Write([path], $"mise run gradle:restore:verify -- {string.Join(' ', args)}", [], [("jdk", "Temurin 25"), ("gradle", options["--gradle"] ?? Runner.Version)], code, append: isPart));
    }
    if (bad > 0)
        throw new Refusal("сверка не прошла");
});

static (List<string> Table, int Bad, string File) Series(Options options, string lab, Mirror mirror)
{
    var seeds = Enumerable.Range(int.Parse(options["--first"] ?? "1", CultureInfo.InvariantCulture), int.Parse(options["--seeds"] ?? "6", CultureInfo.InvariantCulture)).ToArray();
    var projects = int.Parse(options["--projects"] ?? "40", CultureInfo.InvariantCulture);
    string[] all = ["missing", "no-module", "server-error", "order", "truncated", "flipped", "classifier", "versions", "version", "stale", "kept-missing", "password", "filter", "eager", "trail"];
    // У каждой ошибки свой демон движка, и все пятнадцать в память не войдут. Сами ошибки те же, что без --engine.
    string[] faults = options.Has("--no-faults") ? [] : options.All("--fault") is { Length: > 0 } some ? some : Runner.IsPatched ? ["flipped", "password", "filter"] : all;
    var table = new List<string> { "fault\tseed\tstep\tconfigurations\tfailed_in_stock\tdifferent\tleaked" };
    var bad = 0;
    var found = new Dictionary<string, int>();
    foreach (var seed in seeds)
    {
        // Демоны прошлой серии держали бы папки, которые сейчас удаляются.
        if (Runner.IsPatched)
            Lab.KillDaemons();
        var invented = new Invented(seed, lab);
        invented.Repositories();
        var root = Path.Combine(Lab.Root, "invented", "build");
        invented.Build(root, projects);
        // С нарочной ошибкой второй серии не нужно, если её уже нашли.
        var wrong = faults.Where(f => !found.ContainsKey(f)).ToArray();
        var runners = new[] { new Runner("stock", null), new Runner("again", null), new Runner("sfah", "") }.Concat(wrong.Select(f => new Runner("sfah", f))).ToArray();
        for (var step = 1; step <= 3; step++)
        {
            if (step == 2)
            {
                invented.Republish();
                invented.Close(root);
            }
            if (step == 3)
                Invented.Logout(root);
            Dump? expected = null;
            HashSet<string> usual = [];
            var isHonest = true;
            foreach (var runner in runners)
            {
                if (runner.Fault is { Length: > 0 } name && found.ContainsKey(name))
                    continue;
                mirror.Asked();
                var actual = runner.Run(root, isNew: step != 2, isEmpty: step == 1, version: options["--gradle"]);
                var asked = mirror.Asked();
                if (expected is null)
                {
                    expected = actual.Count > 0 ? actual : throw new Refusal($"сток не разрешил ни одной конфигурации, сверять нечего:\n{actual.Error}");
                    usual = asked;
                    continue;
                }
                var different = expected.Compare(actual);
                // Имена, которые дошли до репозитория, хотя сборка их туда не пускает и сам сток не посылал.
                var leaked = invented.Leaks(asked, usual);
                // Сток против стока: пока и он сам с собой не сходится, сверять с ним нечего.
                var label = runner.Fault switch { null => "stock again", "" => "none", var it => it };
                table.Add($"{label}\t{seed}\t{step}\t{expected.Count}\t{expected.Failed}\t{different.Count}\t{leaked.Length}");
                Console.WriteLine($"серия {seed}, шаг {step}, {label}: конфигураций {expected.Count}, из них с отказом у стока {expected.Failed}, расхождений {different.Count}, утечек имён {leaked.Length}");
                if (runner.Fault is { Length: > 0 } fault && (different.Count > 0 || leaked.Length > 0) && isHonest)
                    found[fault] = seed;
                if (string.IsNullOrEmpty(runner.Fault) && (different.Count > 0 || leaked.Length > 0))
                {
                    bad++;
                    // На неровном месте находка ничего не доказывает.
                    isHonest = false;
                    foreach (var line in different.Take(8).Concat(leaked.Take(8)))
                        Console.WriteLine(line);
                }
            }
        }
    }
    foreach (var fault in faults.Where(f => !found.ContainsKey(f)))
    {
        Console.WriteLine($"{fault}: НЕ НАЙДЕНА");
        bad++;
    }
    return (table, bad, $"verify-{options["--gradle"] ?? Runner.Version}{(Runner.IsPatched ? "-engine" : "")}.tsv");
}

/// <summary>Одна сторона сверки: своя домашняя папка Gradle, а у нашего загрузчика и своё хранилище.</summary>
/// <param name="Fault">null — сток, пусто — без нарочной ошибки.</param>
internal sealed record Runner(string Tool, string? Fault)
{
    public const string Version = "9.9.4";
    /// <summary>Наша сторона идёт через `sfah gradle`, и `sfah maven on` никто не выполнял.</summary>
    public static bool IsPatched { get; set; }
    private string Home => Lab.Home($"verify-{Tool}{(Fault is { Length: > 0 } ? "-" + Fault : "")}");

    /// <summary>Старый Gradle не идёт под новой Java: 25 знает только 9.1, 21 — только 8.5.</summary>
    private static string Java(string gradle) => System.Version.Parse(gradle) switch { var v when v >= new System.Version(9, 1) => "25", var v when v >= new System.Version(8, 5) => "21", _ => "17" };

    /// <param name="isNew">С новой домашней папкой Gradle.</param>
    /// <param name="isEmpty">И с пустым хранилищем демона.</param>
    public Dump Run(string worktree, bool isNew, bool isEmpty = true, string? version = null, string? home = null, string label = "", string? state = null, string[]? extra = null, bool mayFall = false, params (string, string?)[] environment)
    {
        home ??= Home;
        var isPatched = IsPatched && Fault is not null;
        if (isNew)
        {
            if (Fault is not null && isEmpty)
                Engine.Forget(home);
            Host.Delete(home);
            Lab.PrepareHome(Path.GetFileName(home));
            if (Fault is not null && !isPatched)
                Engine.On(home, state);
        }
        var output = Path.Combine(Lab.Root, "invented", "out" + label);
        Host.Delete(output);
        // Демон Gradle один на все домашние папки: иначе каждая поднимала бы свой. Демон движка служит одной папке и помнит её между шагами,
        // даже когда её удалили, поэтому рядом с ним и у стока демон на каждую папку свой.
        var registry = Path.Combine(Lab.Root, "daemons", IsPatched ? Path.GetFileName(home) : "all");
        var answer = Probe.Run(isPatched ? Engine.Program : Path.Combine(Lab.Root, "gradle", $"gradle-{version ?? Version}", "bin", "gradle"),
            [.. isPatched ? ["gradle"] : new[] { $"-Dorg.gradle.daemon.registry.base={registry}" }, "--console=plain", "-I", Host.At("gradle/restore/gradle/resolve.init.gradle"), "--no-configuration-cache", .. System.Version.Parse(version ?? Version) >= new System.Version(8, 14) ? new[] { "--no-problems-report" } : [],
                // Задача записи заходит во все проекты, а изолированные проекты это запрещают.
                "-Dorg.gradle.isolated-projects=false", "-Dorg.gradle.unsafe.isolated-projects=false", "--continue", "--warning-mode=summary", $"-Dsfah.resolve.out={output}", .. extra ?? [], "sfahResolve"],
            worktree,
            [("GRADLE_USER_HOME", home), ("JAVA_HOME", Lab.Jdk(Java(version ?? Version))), ("SFAH_HOME", state ?? Engine.State(home)), ("SFAH_FAULT", Fault ?? ""), Lab.TestKit(home), ("_JAVA_OPTIONS", null), ("HTTPS_PROXY", null), ("https_proxy", null), ("SFAH_GRADLE_DIST", isPatched ? Engine.Patched(version ?? Version) : null), .. environment], seconds: 900);
        if (answer.Code != 0 && !Directory.Exists(output))
            return new([], $"код {answer.Code}\n{string.Join('\n', answer.Text.Split('\n').SkipWhile(l => !l.StartsWith("* What went wrong", StringComparison.Ordinal)).DefaultIfEmpty(answer.Text).Take(30))}");
        if (!mayFall && answer.Text.Contains("sfah: ", StringComparison.Ordinal))
            throw new Refusal($"загрузчик не включился:\n{string.Join('\n', answer.Text.Split('\n').Where(l => l.Contains("sfah: ", StringComparison.Ordinal)))}");
        return Dump.Read(output);
    }
}

/// <summary>Записи всех конфигураций: имя и строки.</summary>
/// <param name="Error">Сборка не дошла до записи: сверяется сам отказ.</param>
internal sealed record Dump(Dictionary<string, string[]> Configurations, string Error = "")
{
    public int Count => Configurations.Count;
    public int Failed => Configurations.Values.Count(lines => lines.Any(l => l.Contains(" unresolved ", StringComparison.Ordinal) || l.TrimStart().StartsWith("fail", StringComparison.Ordinal) || l.StartsWith("  file failed", StringComparison.Ordinal) || l.StartsWith("  files failed", StringComparison.Ordinal)));

    // Описания модулей Gradle просит сразу несколько. Какой отказ оказался первым и отключил репозиторий, у стока случайно; сам факт отключения сверяется.
    private static readonly System.Text.RegularExpressions.Regex Racing = new(@"(is disabled due to earlier error below:).*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // Ошибка самого Gradle 8 называет свой временный файл.
    private static readonly System.Text.RegularExpressions.Regex Temporary = new(@"(Binary store in) \S+ offset \d+", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // Отчёт о проверке подписей и сумм лежит в папке с временем сборки в имени.
    private static readonly System.Text.RegularExpressions.Regex Report = new(@"(/dependency-verification/at-)\d+", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static Dump Read(string folder)
    {
        var all = new Dictionary<string, string[]>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.txt", SearchOption.AllDirectories))
        {
            var project = Path.GetRelativePath(folder, file);
            foreach (var part in Temporary.Replace(Report.Replace(File.ReadAllText(file), "$1"), "$1").Split("configuration ", StringSplitOptions.RemoveEmptyEntries))
            {
                var lines = part.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                all[$"{project} {lines[0]}"] = [.. lines[1..].Select(l => Racing.Replace(l, "$1"))];
            }
        }
        return new(all);
    }

    /// <summary>Чем отличается другая сторона: конфигурация и первые отличающиеся строки.</summary>
    public List<string> Compare(Dump other)
    {
        List<string> result = [];
        if (Error != other.Error)
            result.Add($"отказ сборки:\n  сток: {Error}\n  sfah: {other.Error}");
        foreach (var name in Configurations.Keys.Union(other.Configurations.Keys).Order(StringComparer.Ordinal))
        {
            var (left, right) = (Configurations.GetValueOrDefault(name) ?? ["нет"], other.Configurations.GetValueOrDefault(name) ?? ["нет"]);
            if (!left.SequenceEqual(right))
                result.Add($"{name}\n  сток: {string.Join("\n        ", left.Except(right).Take(3))}\n  sfah: {string.Join("\n        ", right.Except(left).Take(3))}");
        }
        return result;
    }
}

/// <summary>Открытые проекты: каждый с пустыми папками у обеих сторон.</summary>
internal static class Real
{
    public static (List<string> Table, int Bad, string File) Run(string[] names)
    {
        var all = System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(Host.At("gradle/restore/verify-subjects.json")), LabJson.Default.SubjectArray)!;
        var table = new List<string> { "subject\tcommit\tgradle\tconfigurations\tfailed_in_stock\tfiles\tdifferent\tasked\tready\tleft_to_gradle" };
        var bad = 0;
        foreach (var subject in all.Where(s => names.Length == 0 || names.Contains(s.Name)))
        {
            // Ждущие демоны разных версий Gradle вместе не помещаются в память.
            Lab.KillDaemons();
            subject.Fetch();
            var worktree = subject.Worktree("verify");
            var stock = new Runner("stock", null).Run(worktree, isNew: true, version: subject.Gradle, home: Lab.Home("real-stock"));
            if (stock.Count == 0)
            {
                // Сверять нечего, и строки в таблице не будет.
                Console.WriteLine($"{subject.Name}: сток не разрешил ничего\n{stock.Error}");
                bad++;
                continue;
            }
            Host.Delete(worktree);
            worktree = subject.Worktree("verify");
            var home = Lab.Home("real-sfah");
            var ours = new Runner(Engine.Name, "").Run(worktree, isNew: true, version: subject.Gradle, home: home);
            var status = Engine.Status(home);
            var different = stock.Compare(ours);
            var files = stock.Configurations.Values.SelectMany(l => l).Where(l => l.StartsWith("  file ", StringComparison.Ordinal)).Select(l => l.Split(' ')[^1]).Distinct().Count();
            var left = string.Join("; ", status["leftToGradle"]!.AsObject().Select(p => $"{p.Key}: {p.Value}"));
            table.Add($"{subject.Name}\t{subject.Commit}\t{subject.Gradle}\t{stock.Count}\t{stock.Failed}\t{files}\t{different.Count}\t{status["asked"]}\t{status["ready"]}\t{left}");
            Console.WriteLine(table[^1]);
            foreach (var line in different.Take(5))
                Console.WriteLine(line);
            bad += different.Count > 0 ? 1 : 0;
            Host.Delete(worktree);
        }
        return (table, bad, Runner.IsPatched ? "verify-real-engine.tsv" : "verify-real.tsv");
    }
}
