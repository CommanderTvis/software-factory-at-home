#!/usr/bin/env dotnet
// Сколько занимает восстановление зависимостей Gradle, четыре случая. Нужны Linux с cgroup v1 и root.
//
//   mise run gradle:restore:measure                                             все проекты; таблицы gradle/restore/results с паспортом
//   mise run gradle:restore:measure -- --subject petclinic --case worktree --runs 1    проба, таблицы не пишутся
//
// Случаи: unchanged — ничего не изменилось; worktree — новая копия, всё уже на машине; changed — одна версия изменена, новой нет на машине;
// empty — пустая домашняя папка Gradle и новый демон. В первых трёх демон прогрет.
// Сток и наш загрузчик меряются кругами, вперемежку и в обратном порядке через раз: скорость виртуальной машины плывёт за десятки минут,
// и измеренные подряд они получили бы разные машины. В круге один пустой запуск и по два запуска остальных случаев.
// Время меряется без журнала и профиля. В последнем круге каждый случай повторяется ещё раз с ними: из этого запуска берутся части и хозяева времени.
#:property PublishAot=false
#:include lib/Lab.cs
#:include lib/Engine.cs
#:include lib/Split.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:restore:measure -- [--subject имя]... [--case имя]... [--tool stock|sfah]... [--runs 3] [--mbit 1000] [--online] [--save]", ["--subject", "--case", "--tool", "--runs", "--mbit"], ["--online", "--save"]);
    string[] cases = options.All("--case") is { Length: > 0 } some ? some : ["empty", "unchanged", "worktree", "changed"];
    string[] tools = options.All("--tool") is { Length: > 0 } chosen ? chosen : ["stock", Engine.Name];
    var subjects = options.All("--subject") is { Length: > 0 } names ? [.. names.Select(n => Subject.All.FirstOrDefault(s => s.Name == n) ?? throw new Refusal($"нет проекта {n}"))] : Subject.All;
    var runs = int.Parse(options["--runs"] ?? "3", CultureInfo.InvariantCulture);
    var mbit = int.Parse(options["--mbit"] ?? "1000", CultureInfo.InvariantCulture);
    // С --save строки измеренных проектов заменяют прежние, остальные остаются: весь замер идёт часами.
    var isPart = options.Has("--save");
    var isTrial = !isPart && args.Any(a => a is "--subject" or "--case" or "--tool");
    if (isPart && (options.All("--case").Length > 0 || options.All("--tool").Length > 0))
        throw new Refusal("--save пишет проект целиком, без --case и --tool");
    // В замере зеркало интернет не спрашивает: чего в нём нет, то ошибка.
    if (tools.Contains(Engine.Name))
        Engine.Build();
    using var mirror = new Mirror(isOffline: !options.Has("--online"));
    using var box = new Box();
    var tables = new Tables();
    foreach (var subject in subjects)
    {
        subject.Fetch();
        Meter[] meters = [.. tools.Select(t => new Meter(subject, t, mirror, box, mbit, tables))];
        for (var round = 1; round <= runs; round++)
            foreach (var meter in round % 2 == 1 ? meters : meters.Reverse())
                meter.Run(cases, round, round == runs);
    }
    if (isTrial)
        return;
    var files = tables.Write(Host.At("gradle/restore/results"), isPart ? [.. subjects.Select(s => s.Name)] : null);
    Provenance.Write(files, args.Length == 0 ? "mise run gradle:restore:measure" : $"mise run gradle:restore:measure -- {string.Join(' ', args)}", subjects.Select(s => (s.Name, $"{s.Url} {s.Commit}")),
        [("rounds", $"{runs}"), ("runs_in_round", $"1 empty, {Meter.Warm} of the others"), ("network", $"gradle/restore/mirror.cs on the same machine, {mbit} Mbit/s, {Meter.Latency} ms to each answer; a run that needed the internet was discarded"), ("memory_limit_gb", Box.MemoryLimit),
         ("gradle", string.Join(", ", subjects.Select(s => $"{s.Name} {s.Gradle}"))), ("jdk", "Temurin 25")],
        ["gradle/restore/measure.cs", "gradle/restore/mirror.cs", "gradle/restore/lib", "gradle/restore/gradle", "gradle/restore/subjects.json", "gradle/restore/hook", "src", "Cargo.lock"], append: isPart);
});

internal sealed class Tables
{
    private readonly List<string> runs = ["subject\tcase\ttool\tmbit\trun\tseconds\tcpu_s\tpeak_pss_mb\trequests\tbytes\tfiles\tpackages"];
    private readonly List<string> parts = [$"subject\tcase\ttool\tseconds\t{string.Join('\t', Operations.Names)}"];
    private readonly List<string> owners = ["subject\tcase\ttool\towner\twhat\tsamples\tshare"];

    private static string Text(object value) => value is double number ? number.ToString("0.000", CultureInfo.InvariantCulture) : $"{value}";

    private static void Add(List<string> table, params object[] cells)
    {
        table.Add(string.Join('\t', cells.Select(Text)));
        Console.WriteLine(table[^1]);
    }

    public void Run(string subject, string name, string tool, int mbit, int run, Outcome outcome, (int Requests, long Bytes, string[] Gaps) network, int packages) =>
        Add(runs, subject, name, tool, mbit, run, outcome.Seconds, outcome.Cpu, outcome.Pss, network.Requests, network.Bytes, Resolved.Read(outcome), packages);

    public void Parts(string subject, string name, string tool, double seconds, Dictionary<string, double> spent) =>
        Add(parts, [subject, name, tool, seconds, .. Operations.Names.Select(n => (object)spent[n])]);

    public void Owners(string subject, string name, string tool, List<Share> shares)
    {
        var all = (double)shares.Sum(s => s.Samples);
        foreach (var share in shares)
            Add(owners, subject, name, tool, share.Owner, share.What, share.Samples, share.Samples / all);
    }

    /// <param name="measured">Проекты этого захода, если таблицы дополняются.</param>
    public string[] Write(string folder, HashSet<string>? measured)
    {
        Directory.CreateDirectory(folder);
        string[] files = [Path.Combine(folder, "runs.tsv"), Path.Combine(folder, "parts.tsv"), Path.Combine(folder, "owners.tsv")];
        var isPart = measured is not null && File.Exists(files[0]);
        if (isPart)
            Provenance.Load(files);
        foreach (var (file, table) in files.Zip([runs, parts, owners]))
        {
            string[] kept = isPart ? [.. File.ReadAllLines(file).Skip(1).Where(r => !measured!.Contains(r.Split('\t')[0]))] : [];
            File.WriteAllLines(file, [table[0], .. kept, .. table.Skip(1)]);
        }
        return files;
    }
}

/// <summary>Сколько файлов разрешила задача sfahResolve и сколько зависимостей не разрешилось.</summary>
internal static class Resolved
{
    private static string[][] Lines(Outcome outcome) => [.. outcome.Outputs[0].Split('\n').Where(l => l.StartsWith("sfah-files ", StringComparison.Ordinal)).Select(l => l.TrimEnd().Split(' '))];

    public static int Read(Outcome outcome) => Lines(outcome).Sum(l => int.Parse(l[2], CultureInfo.InvariantCulture));

    /// <summary>Проект и число отказов в нём. Бывают и у исправного проекта, но в каждом запуске одни и те же.</summary>
    public static string Failures(Outcome outcome) => Lines(outcome) is { Length: > 0 } lines
        ? string.Join("; ", lines.Where(l => l[3] != "0").Select(l => $"{l[1]} {l[3]}").Order(StringComparer.Ordinal))
        : throw new Refusal("задача sfahResolve не выполнялась");
}

internal sealed class Meter(Subject subject, string tool, Mirror mirror, Box box, int mbit, Tables tables)
{
    public const int Latency = 20;
    /// <summary>Запусков в круге у всех случаев, кроме empty.</summary>
    public const int Warm = 2;
    private readonly string home = Lab.Home($"measure-{subject.Name}-{tool}");
    private int number;
    private string? failures;
    private int version;

    private string Trace => Path.Combine(Lab.Root, "trace", $"{subject.Name}-{tool}");

    public void Run(string[] cases, int round, bool isLast)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Trace)!);
        Box.Kill();
        if (cases.Contains("empty"))
            Series("empty", round, 1, isLast, () =>
            {
                Box.Kill();
                Host.Delete(home);
                // Вместе с домашней папкой забыты и скачанные версии.
                version = 0;
                Prepare();
                return subject.Worktree("empty");
            });
        else
            Prepare();
        if (!cases.Except(["empty"]).Any())
            return;
        // Прогрев: всё скачано, демон сделал ту же работу четыре раза.
        Box.Kill();
        mirror.Set(0, 0);
        var main = subject.Worktree("main");
        for (var i = 0; i < 4; i++)
        {
            Host.Delete(Path.Combine(main, ".gradle", "configuration-cache"));
            Measure(main, []);
        }
        if (cases.Contains("unchanged"))
            Series("unchanged", round, Warm, isLast, () => main);
        if (cases.Contains("worktree"))
            Series("worktree", round, Warm, isLast, () => subject.Worktree($"new{number++}"));
        if (cases.Contains("changed") && subject.Change is { } change)
        {
            if (change.To.Length < version + Warm + (isLast ? 1 : 0))
                throw new Refusal($"{subject.Name}: для этих замеров мало {change.To.Length} версий");
            Series("changed", round, Warm, isLast, () =>
            {
                change.Apply(main, version++);
                return main;
            }, () => Host.Run("git", ["-C", main, "checkout", "-q", "--", change.File]));
        }
        Box.Kill();
    }

    /// <summary>Домашняя папка Gradle. У нашего загрузчика в случае empty пусто и собственное хранилище.</summary>
    private void Prepare()
    {
        var isEmpty = !Directory.Exists(home);
        Lab.PrepareHome(Path.GetFileName(home));
        if (tool != Engine.Name)
            return;
        if (isEmpty)
            Engine.Forget(home);
        Engine.On(home);
    }

    /// <summary>Модули в домашней папке Gradle: группа, имя, версия. Модуль — то же, что пакет у uv и Bun, но это два–четыре файла с описаниями родителей.</summary>
    private int Packages() => Directory.Exists(Path.Combine(home, "caches", "modules-2", "files-2.1"))
        ? Directory.EnumerateDirectories(Path.Combine(home, "caches", "modules-2", "files-2.1")).SelectMany(Directory.EnumerateDirectories).SelectMany(Directory.EnumerateDirectories).Count() : 0;

    /// <summary>Замеры одного случая и ещё один запуск с журналом операций и профилем.</summary>
    private void Series(string name, int round, int runs, bool isLast, Func<string> prepare, Action? restore = null)
    {
        var discarded = 0;
        for (var run = 1; run <= (isLast ? runs + 1 : runs); run++)
        {
            var worktree = prepare();
            var isTraced = run > runs;
            mirror.Set(mbit, Latency);
            mirror.Stats();
            File.Delete($"{Trace}-log.txt");
            var recording = $"{Trace}-{name}.jfr";
            if (isTraced && name != "empty")
                Record("JFR.start", "name=sfah", "settings=profile");
            var outcome = Measure(worktree, isTraced ? [$"-Dorg.gradle.internal.operations.trace={Trace}", .. name == "empty" ? new[] { $"-Dorg.gradle.jvmargs={Arguments(worktree)} -XX:StartFlightRecording=name=sfah,settings=profile" } : []] : []);
            var network = mirror.Stats();
            // Пробел в зеркале меняет и ответ, и время: такой запуск не меряет ничего.
            // Догадки нашего загрузчика от запуска к запуску немного разные, поэтому с --online запуск повторяется, пока зеркало не ответит на всё само.
            if (network.Gaps.Length > 0 && mirror.IsOnline && discarded++ < 3)
            {
                Console.WriteLine($"# запуск отброшен: зеркало дописало {network.Gaps.Length} адресов");
                restore?.Invoke();
                run--;
                continue;
            }
            if (network.Gaps.Length > 0)
                throw new Refusal($"{subject.Name}, {name}, {tool}: зеркало не ответило на {network.Gaps.Length} адресов, заполните его заходом с --online: {string.Join(' ', network.Gaps.Take(5))}");
            if (isTraced)
            {
                Record("JFR.dump", "name=sfah", $"filename={recording}");
                Record("JFR.stop", "name=sfah");
                tables.Parts(subject.Name, name, tool, outcome.Seconds, Operations.Read($"{Trace}-log.txt"));
                tables.Owners(subject.Name, name, tool, Profile.Read(recording));
            }
            else
                tables.Run(subject.Name, name, tool, mbit, (round - 1) * runs + run, outcome, network, Packages());
            if (tool == Engine.Name)
                Console.WriteLine($"# {Engine.Status(home).ToJsonString()}");
            restore?.Invoke();
        }
    }

    /// <summary>Параметры JVM демона из проекта: добавка к ним не должна их заменить.</summary>
    private static string Arguments(string worktree)
    {
        var file = Path.Combine(worktree, "gradle.properties");
        var own = File.Exists(file) ? File.ReadLines(file).FirstOrDefault(l => l.StartsWith("org.gradle.jvmargs=", StringComparison.Ordinal))?.Split('=', 2)[1] : null;
        return own ?? "-Xmx512m -XX:MaxMetaspaceSize=384m";
    }

    private static void Record(params string[] command)
    {
        foreach (var pid in Box.Pids().Where(p => File.ReadAllText($"/proc/{p}/cmdline").Contains("GradleDaemon", StringComparison.Ordinal)))
            Probe.Run(Path.Combine(Lab.Jdk("25"), "bin", "jcmd"), [$"{pid}", .. command]).Require();
    }

    private Outcome Measure(string worktree, string[] extra)
    {
        var outcome = box.Run(Lab.Gradle(subject, worktree, home, extra));
        if (outcome.Codes[0] != 0)
            throw new Refusal($"{subject.Name}: код {outcome.Codes[0]}\n{string.Join('\n', outcome.Outputs[0].Split('\n').TakeLast(50))}");
        // Неразрешённая зависимость сборку не роняет, и без этой сверки отказ сошёл бы за быстрый результат.
        var failed = Resolved.Failures(outcome);
        failures ??= failed;
        return failed == failures ? outcome : throw new Refusal($"{subject.Name}: не разрешилось «{failed}», а в первом запуске «{failures}»");
    }
}
