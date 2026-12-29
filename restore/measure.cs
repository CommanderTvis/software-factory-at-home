#!/usr/bin/env dotnet
// Сколько занимает restore: штатный и движок, четыре случая. Linux; с cgroup v1 и root память ограничена и считается группой, без них — по дереву процессов. Часа три на все проекты.
//
//   mise run restore:measure                                     все проекты и случаи; таблицы restore/results/runs.tsv и phases.tsv с паспортом
//   mise run restore:measure -- --continue                       после обрыва: проекты, измеренные той же программой, берутся готовыми
//   mise run restore:measure -- --subject abp --case worktree --runs 1    проба, таблицы не пишутся
//
// Случаи: unchanged — ничего не изменилось; worktree — новая копия, все пакеты на машине; changed — одна версия из restore/changes.tsv
// изменена, новой нет на машине; empty — пустая папка пакетов. Сеть — restore/mirror.cs с заданной скоростью и задержкой 20 мс.
// У движка в empty два варианта: engine — о проекте не известно ничего, engine-graph — граф проектов уже вычислен.
#:property PublishAot=false
#:include lib/Lab.cs
#:include lib/Cage.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run restore:measure -- [--subject имя]... [--case имя]... [--runs 5] [--sfah программа] [--continue] [--engine-only]", ["--subject", "--case", "--runs", "--sfah"], ["--continue", "--engine-only"]);
    var program = Path.GetFullPath(options["--sfah"] ?? Host.At("target/release/sfah"));
    if (!File.Exists(program))
        throw new Refusal($"нет {program}: cargo build --release");
    var engineOnly = options.Has("--engine-only");
    var isTrial = options.All("--subject").Length + options.All("--case").Length > 0 || options["--sfah"] is not null || engineOnly;
    var changes = File.ReadLines(Host.At("restore/changes.tsv")).Skip(1).Select(l => l.Split('\t')).ToDictionary(f => f[0], f => new Change(f[1], f[2], f[3], f[4]));
    var subjects = options.All("--subject").Length > 0 ? Subject.Chosen(options) : [.. Subject.All().Where(s => changes.ContainsKey(s.Name))];
    var runs = int.Parse(options["--runs"] ?? "5", CultureInfo.InvariantCulture);
    string[] code = [.. Lab.Code, "restore/measure.cs", "restore/changes.tsv"];
    if (!isTrial)
        Provenance.Require(code);
    var parts = new Parts(isTrial ? null : string.Join(' ', [Lab.Hash(program), $"{runs}", .. code.Select(name => Host.Output("git", "rev-parse", $"HEAD:{name}").Trim())]), options.Has("--continue"));
    Host.Run("dotnet", ["build", Host.At("restore/trace.cs"), "-v:q", "-nologo", "-o", Meter.Tools]);
    using var mirror = new Mirror();
    using var cage = new Cage();
    var table = new Table();
    foreach (var subject in subjects)
        parts.Take(subject.Name, table, part => new Meter(subject, changes[subject.Name], mirror, cage, program, runs, part, engineOnly).Run(options.All("--case")));
    if (isTrial)
        return;
    string[] files = [Host.At("restore/results/runs.tsv"), Host.At("restore/results/phases.tsv")];
    File.WriteAllLines(files[0], [Table.RunsHeader, .. table.Runs]);
    File.WriteAllLines(files[1], [Table.PhasesHeader, .. table.Phases]);
    Provenance.Write(files, "mise run restore:measure", subjects.Select(s => (s.Name, $"{s.Url} {s.Commit}")),
        [("runs", $"{runs}"), ("network", $"restore/mirror.cs on the same machine, {Meter.Latency} ms to each answer, speed in the table"), ("memory_limit_gb", cage.MemoryLimit), ("accounting", cage.Accounting),
         ("sdk", string.Join(", ", subjects.Select(s => $"{s.Name} {s.Sdk}"))), ("measured", string.Join(", ", parts.Dates))],
        code);
    parts.Forget();
});

internal sealed record Change(string File, string Package, string From, string To);

internal sealed class Table
{
    public const string RunsHeader = "subject\tcase\tmbit\ttool\trun\tseconds\tcpu_seconds\tpeak_mb\trequests\tbytes\tpackages\tprojects\tsame_files\tdetail";
    public const string PhasesHeader = "subject\tcase\tmbit\tseconds\tevaluation\tresolving\tnetwork\tunpacking\twriting";
    public List<string> Runs { get; } = [];
    public List<string> Phases { get; } = [];
}

/// <summary>Готовые проекты лежат отдельно, и обрыв в последнем не отнимает остальных. Годятся только измеренные той же программой и тем же кодом.</summary>
internal sealed class Parts(string? identity, bool isContinued)
{
    private static readonly string Folder = Host.At("artifacts/restore-tools/parts");
    public List<string> Dates { get; } = [];

    public void Take(string name, Table table, Action<Table> measure)
    {
        var file = Path.Combine(Folder, name + ".tsv");
        var part = new Table();
        string date;
        if (isContinued && identity is not null && File.Exists(file) && File.ReadAllLines(file) is [var known, var when, var count, .. var rows] && known == identity)
        {
            var split = int.Parse(count, CultureInfo.InvariantCulture);
            part.Runs.AddRange(rows[..split]);
            part.Phases.AddRange(rows[split..]);
            date = when;
            Console.WriteLine($"{name}: измерен {when}");
        }
        else
        {
            measure(part);
            date = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture);
            if (identity is not null)
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllLines(file + ".new", [identity, date, $"{part.Runs.Count}", .. part.Runs, .. part.Phases]);
                File.Move(file + ".new", file, overwrite: true);
            }
        }
        table.Runs.AddRange(part.Runs);
        table.Phases.AddRange(part.Phases);
        Dates.Add($"{name} {date}");
    }

    public void Forget() => Directory.Delete(Folder, recursive: true);
}

internal sealed class Meter(Subject subject, Change change, Mirror mirror, Cage cage, string program, int runs, Table table, bool engineOnly = false)
{
    public const int Latency = 20;
    public static readonly string Tools = Host.At("artifacts/restore-tools/trace");
    // Ноль — без предела: виден не канал, а сама программа.
    private static readonly int[] Speeds = [100, 300, 1000, 0];

    // Как у человека за терминалом: узлы MSBuild живут между запусками. Так штатному restore лучше всего.
    private static readonly (string, string?)[] Usual = [("MSBUILDDISABLENODEREUSE", null), ("DOTNET_CLI_USE_MSBUILD_SERVER", null)];

    private readonly Box box = new($"measure-{subject.Name}", mirror);
    private readonly string folder = subject.Folder;

    public void Run(string[] cases)
    {
        bool Is(string name) => cases.Length == 0 || cases.Contains(name);
        subject.Prepare();
        box.Clear();
        Lab.Forget(folder);
        mirror.Set(0, 0);
        // Сначала вся загрузка в зеркало: в замерах оно интернет уже не спрашивает.
        // Узлы MSBuild рождаются здесь и живут до конца, поэтому первый запуск тоже внутри: иначе их время и память остались бы несосчитанными.
        if (!engineOnly)
            cage.Measure(() => Stock(folder)).Answer.Require();
        Engine(folder).Require();
        if (Is("unchanged"))
        {
            mirror.Set(300, Latency);
            Series("unchanged", 300, () => { }, () => { });
        }
        if (Is("worktree"))
        {
            mirror.Set(300, Latency);
            Series("worktree", 300, () => { }, () => { }, isCopy: true);
        }
        if (Is("changed"))
            Changed();
        if (Is("empty"))
        {
            foreach (var speed in Speeds)
            {
                mirror.Set(speed, Latency);
                void Empty()
                {
                    box.Clear(box.Packages, box.Http, Path.Combine(box.Root, "scratch"), Path.Combine(box.Home, "restore/http"), Path.Combine(box.Home, "restore/nuspecs"), Path.Combine(box.Home, "restore/states"));
                    Lab.Forget(folder);
                }
                Series("empty", speed, Empty, () => { }, times: speed == 300 ? runs : Math.Min(runs, 3), hasGraph: true);
            }
        }
        box.Clear();
        Lab.Forget(folder);
    }

    private void Changed()
    {
        var file = Path.Combine(folder, change.File);
        var old = File.ReadAllText(file);
        var changed = System.Text.RegularExpressions.Regex.Replace(old, $"(\"{change.Package}\"\\s+Version=\"){System.Text.RegularExpressions.Regex.Escape(change.From)}\"", m => $"{m.Groups[1].Value}{change.To}\"");
        if (changed == old)
            throw new Refusal($"{file}: нет {change.Package} {change.From}");
        HashSet<string> Known() => [.. Directory.GetDirectories(box.Packages).SelectMany(Directory.GetDirectories)];
        var known = Known();
        mirror.Set(300, Latency);
        Series("changed", 300, () => File.WriteAllText(file, changed), () =>
        {
            // Назад к исходной версии, а пакеты, которых до правки не было, удалить.
            File.WriteAllText(file, old);
            foreach (var extra in Known().Except(known))
                Directory.Delete(extra, true);
            mirror.Set(0, 0);
            Engine(folder).Require();
            if (!engineOnly)
                Stock(folder).Require();
            box.Clear(box.Http, Path.Combine(box.Home, "restore/http"));
            mirror.Set(300, Latency);
        });
    }

    /// <summary>Замеры одного случая. <paramref name="before"/> и <paramref name="after"/> в время не входят.</summary>
    private void Series(string name, int speed, Action before, Action after, bool isCopy = false, int? times = null, bool hasGraph = false)
    {
        Dictionary<string, string>? expected = null;
        var trace = Path.Combine(box.Root, "trace.tsv");
        string[] tools = engineOnly
            ? (hasGraph ? ["engine-graph", "engine"] : ["engine"])
            : (hasGraph ? ["stock", "engine-graph", "engine"] : ["stock", "engine"]);
        foreach (var tool in tools)
        {
            // Нулевой запуск не считается: у штатного он с записью событий, у движка — разогрев.
            for (var run = 0; run <= (times ?? runs); run++)
            {
                before();
                if (tool == "engine" && hasGraph)
                    box.Clear(Path.Combine(box.Home, "restore"));
                var target = isCopy ? Copy(run) : folder;
                mirror.Requests();
                File.Delete(trace);
                var from = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var (answer, cpu, peak) = cage.Measure(() => tool == "stock" ? Stock(target, run == 0 ? trace : null) : Engine(target));
                var requests = mirror.Requests();
                answer.Require();
                if (tool == "stock" && run == 0)
                    table.Phases.Add($"{subject.Name}\t{name}\t{speed}\t{Phases(trace, from, from + (long)(answer.Seconds * 1000), requests)}");
                string same = "";
                if (run == 0)
                {
                    var written = Lab.Outputs(target);
                    if (tool == "stock")
                        expected = written;
                    else if (expected is null)
                        expected = written;
                    else if (!isCopy)
                    {
                        var difference = Difference.Of(expected!, written);
                        // Пакет, одноимённый с проектом: см. restore/verify.cs.
                        same = difference.Different.All(f => f.EndsWith("project.nuget.cache", StringComparison.Ordinal)) && difference.OnlyFirst.Length + difference.OnlySecond.Length == 0 ? "yes" : "no: " + string.Join(", ", difference.Different.Take(3));
                    }
                }
                var detail = answer.Text.Split('\n').FirstOrDefault(l => l.StartsWith("graph: ", StringComparison.Ordinal)) ?? "";
                var row = string.Create(CultureInfo.InvariantCulture, $"{subject.Name}\t{name}\t{speed}\t{tool}\t{run}\t{answer.Seconds:F3}\t{cpu:F2}\t{peak}\t{requests.Length}\t{requests.Sum(r => r.Bytes)}\t{requests.Count(r => r.Path.EndsWith(".nupkg", StringComparison.Ordinal))}\t{expected!.Keys.Count(k => k.EndsWith("project.assets.json", StringComparison.Ordinal))}\t{same}\t{detail}");
                table.Runs.Add(row);
                Console.WriteLine(row);
                if (isCopy)
                    box.Clear(target);
                after();
            }
        }
    }

    private string Copy(int run)
    {
        var copy = Path.Combine(box.Root, $"worktree-{run}");
        Host.Copy(folder, copy, "obj", "bin", ".git");
        File.WriteAllText(Path.Combine(copy, ".git"), "gitdir: elsewhere\n");
        return copy;
    }

    private Answer Stock(string at, string? trace = null) => box.Stock(at, subject.Solution, environment:
        trace is null ? Usual : [.. Usual, ("DOTNET_STARTUP_HOOKS", Path.Combine(Tools, "trace.dll")), ("SFAH_RESTORE_TRACE", trace)]);

    private Answer Engine(string at) => Probe.Run(program, ["restore", subject.Solution, "--strict", "--verbose"], at, box.Environment(Usual), 900);

    /// <summary>
    /// Делит время штатного restore по этапам. Проекты идут параллельно, поэтому каждая миллисекунда делится поровну между этапами,
    /// которые в неё шли. До первого проекта — вычисление MSBuild. Сеть — пока зеркало отвечало; распаковка с проверкой подписей —
    /// пока проект строил граф, но не решал.
    /// </summary>
    private static string Phases(string trace, long from, long to, (string Host, string Path, long Bytes, long From, long To)[] requests)
    {
        var events = File.Exists(trace) ? File.ReadLines(trace).Select(l => l.Split('\t')).Select(f => (Time: long.Parse(f[0], CultureInfo.InvariantCulture), Name: f[1])).ToList() : [];
        var points = new List<(long Time, int Kind, int Step)>();
        void Add(string name, int kind) => points.AddRange(events.Where(e => e.Name == name + "Start" || e.Name == name + "Stop").Select(e => (e.Time, kind, e.Name.EndsWith("Start", StringComparison.Ordinal) ? 1 : -1)));
        const int Resolve = 0, Network = 1, Graph = 2, Write = 3, Project = 4;
        Add("DependencyGraphResolver_ResolveDependencyGraphItems", Resolve);
        Add("RestoreCommand_BuildRestoreGraph", Graph);
        Add("RestoreCommand_BuildAssetsFile", Write);
        Add("RestoreRunner_CommitAsync", Write);
        Add("RestoreRunner_RestoreProject", Project);
        points.AddRange(requests.SelectMany(r => new[] { (r.From, Network, 1), (r.To, Network, -1) }));
        points.Add((to, Project, 0));
        points.Sort((a, b) => a.Time.CompareTo(b.Time));
        var first = events.Where(e => e.Name.StartsWith("RestoreRunner", StringComparison.Ordinal)).Select(e => e.Time).DefaultIfEmpty(to).Min();
        var active = new int[5];
        double resolving = 0, network = 0, unpacking = 0, writing = 0, evaluation = first - from;
        var last = first;
        foreach (var (time, kind, step) in points)
        {
            var passed = Math.Min(time, to) - last;
            if (passed > 0)
            {
                var kinds = new[] { active[Resolve] > 0, active[Network] > 0, active[Graph] > active[Resolve], active[Write] > 0 };
                var count = kinds.Count(k => k);
                // Проект идёт, но ни один этап не назван: проверка входов и сборка ответа.
                if (count == 0)
                    writing += passed;
                else
                {
                    var share = (double)passed / count;
                    resolving += kinds[0] ? share : 0;
                    network += kinds[1] ? share : 0;
                    unpacking += kinds[2] ? share : 0;
                    writing += kinds[3] ? share : 0;
                }
                last = time;
            }
            active[kind] += step;
        }
        return string.Join('\t', new[] { to - from, evaluation, resolving, network, unpacking, writing }.Select(v => (v / 1000).ToString("F2", CultureInfo.InvariantCulture)));
    }
}
