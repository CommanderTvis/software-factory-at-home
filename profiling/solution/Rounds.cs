// Четыре способа узнать, компилируется ли решение, и шаги одного круга.
// Подряд: первое дерево с нуля, второе дерево, снова второе после правки. Затем с нуля оба агента сразу и оба сразу после правок.
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed class Round
{
    public List<Answer> Answers { get; set; } = [];
    public List<Stage> Stages { get; set; } = [];

    /// <summary>Что сообщил сам способ: шаг, агент, проектов, из них без повторной работы, мс на ссылочные сборки (сумма по проектам).</summary>
    public List<int[]> Checked { get; set; } = [];
}

internal static class Rounds
{
    /// <summary>Меньше кругов — пробный прогон, так он и назван в паспорте.</summary>
    public const int Final = 5;

    public static readonly string[] Ways = ["dotnet-build", "stock-errors", "sfah-check", "sfah-build"];
    public static readonly string[] Steps = ["first", "second", "second-again", "both", "both-again"];

    /// <summary>Код, от которого зависят числа.</summary>
    public static readonly string[] Code = [.. Provenance.Code, "profiling/solution.cs", "profiling/solution", "profiling/areas", "profiling/lib", "profiling/tool", "profiling/capture-csc.cs"];

    public static readonly string Sfah = Path.Combine(Toolchain.Repo, "artifacts/dist/bin/sfah");
    // Путь короткий: адрес сокета в Linux не длиннее 108 знаков, а клон может лежать глубоко.
    public const string Home = "/var/tmp/sfah-profile";

    /// <summary>Настройки как у разработчика: ничего от mise и от самого замера. Телеметрия выключена, чтобы не мерить сеть.</summary>
    public static readonly (string, string)[] Settings =
    [
        .. Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(name => name.StartsWith("SFAH_", StringComparison.Ordinal) || name.StartsWith("MSBUILD", StringComparison.Ordinal)).Select(name => (name, "")),
        ("DOTNET_CLI_TELEMETRY_OPTOUT", "1"), ("SFAH_HOME", Home),
    ];

    /// <summary>sfah link пишет импорт в папку расширений MSBuild. Здесь она своя, поэтому прочие способы и настройки пользователя его не видят.</summary>
    private static readonly (string, string)[] s_linked = [.. Settings, ("XDG_DATA_HOME", Home + "/data")];

    private static string FileOf(string way, int run) => Path.Combine(Shop.Base, "runs", way, $"run{run}.json");

    /// <summary>Правка с ошибкой типа в методе, который правит первый агент.</summary>
    private static Edit Wrong => new(Shop.Project.File, Shop.Project.Again[0].Before, Shop.Project.Again[0].Before + "        int wrong = \"text\";\n");

    /// <summary>
    /// Справляется ли скрипт «только ошибки»: чистое решение проходит целиком, после правки в методе компилируется один проект,
    /// после нового открытого метода ещё и зависимые, а ошибки те же, что у dotnet build.
    /// </summary>
    public static void HandlesStock()
    {
        Shop.Clean();
        Shop.AddGenerated();
        var (tree, method) = (Shop.Trees[0], Shop.Project.Difference.Before);
        string[] found;
        using (var side = new Side())
        {
            var host = new ErrorsHost(Shop.Project.Sdk, Settings, side.Inside);
            (bool Failed, string Errors, int Projects, int Compiled, int Images) Check(string what)
            {
                Thread.Sleep(50);
                var start = Clock.Now;
                var result = host.Check(Path.Combine(Shop.Cases, "first"));
                Console.WriteLine($"только ошибки, {what}: {Numbers.Two(Clock.Now - start)} с, скомпилировано {result.Compiled} из {result.Projects}{(result.Failed ? ", есть ошибки" : "")}");
                return result;
            }
            if (Check("чистое решение") is var clean && (clean.Failed || clean.Compiled != Shop.Projects()))
                throw new Refusal($"скрипт «только ошибки» не справился с решением:\n{Shell.Tail(clean.Errors)}");
            Shop.Apply(Shop.Project.Again[0], tree);
            if (Check("правка в методе") is var body && (body.Failed || body.Compiled != 1))
                throw new Refusal($"после правки в методе нужен один проект:\n{Shell.Tail(body.Errors)}");
            Shop.Apply(new Edit(Shop.Project.File, method, "public static int SfahAdded(int value) => value + 1;\n" + method), tree);
            if (Check("новый открытый метод") is var surface && (surface.Failed || surface.Compiled < 2))
                throw new Refusal($"новый метод должен дойти до зависимых:\n{Shell.Tail(surface.Errors)}");
            Shell.Run("git", ["-C", tree, "checkout", "-q", "--", Shop.Project.File]);
            Shop.Apply(Wrong, tree);
            found = Errors(Check("ошибка типа").Errors);
        }
        Shop.Clean();
        Shop.Apply(Wrong, tree);
        var (_, output, errors) = Shell.Capture("dotnet", ["build", "--disable-build-servers", Shop.Project.Solution], tree, Settings);
        var expected = Errors(output + errors);
        Console.WriteLine($"ошибки dotnet build: {string.Join("; ", expected)}\nошибки скрипта: {string.Join("; ", found)}");
        if (expected.Length == 0 || !expected.SequenceEqual(found))
            throw new Refusal("ошибки скрипта и dotnet build разные");
    }

    private static string[] Errors(string text) =>
        [.. Regex.Matches(text, @"([^/\s(]+\.cs\(\d+,\d+\)): error (CS\d+)").Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}").Distinct().Order(StringComparer.Ordinal)];

    /// <summary>Справляется ли sfah с решением: сколько проектов проверил, что нашёл, звал ли стоковый компилятор, видит ли ошибку.</summary>
    public static void Handles()
    {
        Shop.Clean();
        Shell.Delete(Home);
        var output = "";
        using (var side = new Side())
        {
            var start = Clock.Now;
            var (code, text, errors) = Shell.Capture("sh", side.Inside(Sfah, "check", Shop.Project.Solution, "-v", "--json"), Shop.Trees[0], Settings);
            output = text + errors;
            var kinds = side.Between(start, Clock.Now).SelectMany(s => s.Kinds).Select(k => k.Name).Distinct().ToArray();
            Console.WriteLine($"код {code}, {Numbers.Two(Clock.Now - start)} с, процессы: {string.Join(", ", kinds)}; у стока проектов {Shop.Projects()}");
            // Ошибка в сервисе должна найтись, иначе «чисто» ничего не значит.
            Shop.Apply(Wrong, Shop.Trees[0]);
            var broken = Shell.Capture("sh", side.Inside(Sfah, "check", Shop.Project.Solution), Shop.Trees[0], Settings);
            Console.WriteLine($"с ошибкой: код {broken.Code}\n{Shell.Tail(broken.Output)}");
            Shell.Capture(Sfah, ["stop"], env: Settings);
            File.WriteAllText(Path.Combine(Shop.Base, "handles.json"), output);
            if (code != 0 || JsonDocument.Parse(text).RootElement.GetProperty("projects").GetInt32() != Shop.Projects() || kinds.Any(k => k is "compiler server" or "csc"))
                throw new Refusal($"sfah не справился с решением:\n{Shell.Tail(output)}");
            if (broken.Code != 1 || !broken.Output.Contains("CS0029", StringComparison.Ordinal))
                throw new Refusal("sfah не нашёл ошибку в сервисе");
        }
    }

    public static void Run(int run, string[] ways)
    {
        foreach (var way in ways)
        {
            var round = new Round();
            Console.WriteLine($"{way} {run + 1}");
            Series(way, round, [("first", [1], null), ("second", [2], null), ("second-again", [2], () => Shop.Apply(Shop.Project.Again[1], Shop.Trees[1]))]);
            Series(way, round, [("both", [1, 2], null), ("both-again", [1, 2], () =>
            {
                Shop.Apply(Shop.Project.Again[0], Shop.Trees[0]);
                Shop.Apply(Shop.Project.Again[1], Shop.Trees[1]);
            })]);
            Directory.CreateDirectory(Path.GetDirectoryName(FileOf(way, run))!);
            File.WriteAllText(FileOf(way, run), JsonSerializer.Serialize(round, Json.Options));
        }
    }

    /// <summary>Шаги, между которыми процессы живут дальше, как в обычной работе. Перед первым не запущено ничего.</summary>
    private static void Series(string way, Round round, (string Step, int[] Agents, Action? Edit)[] steps)
    {
        Quiet();
        Shop.Clean();
        Shell.Delete(Home);
        if (way == "stock-errors")
            Shop.AddGenerated();
        if (way == "sfah-build")
            Shell.Output(Sfah, ["link"], Shop.Trees[0], s_linked);
        using var side = new Side();
        var hosts = new ErrorsHost?[2];
        foreach (var (step, agents, edit) in steps)
        {
            edit?.Invoke();
            Thread.Sleep(1500);
            var (cpu, machine, start) = (side.Cpu, Proc.MachineTime(), Clock.Now);
            Task<Answer>[] work = [.. agents.Select(agent => Task.Factory.StartNew(() =>
            {
                Ask(way, step, agent, side, hosts, round);
                return new Answer(step, agent, start, Clock.Now);
            }, TaskCreationOptions.LongRunning))];
            // Отказ приходит сам, а не внутри AggregateException: иначе программа упала бы, не остановив процессы.
            Task.WhenAll(work).GetAwaiter().GetResult();
            var end = Clock.Now;
            var (now, spent) = (Proc.MachineTime(), side.Cpu - cpu);
            Thread.Sleep(1500);
            var stage = new Stage(step, start, end, spent, 100.0 * (now.Stolen - machine.Stolen) / Math.Max(now.Total - machine.Total, 1), side.Between(start, end), side.Between(end, Clock.Now)[^1]);
            round.Stages.Add(stage);
            round.Answers.AddRange(work.Select(w => w.Result));
            var kinds = stage.Samples.SelectMany(s => s.Kinds).Select(k => k.Name).Distinct().ToArray();
            Console.WriteLine($"  {step}: {string.Join(" и ", work.Select(w => Numbers.Two(w.Result.End - start)))} с, процессор {stage.Cpu:F0} с, пик {stage.Samples.Max(s => s.Total) / Study.Mb:F0} МБ, {string.Join(", ", kinds)}; остались {string.Join(", ", stage.Alive.Kinds.Select(k => $"{k.Name} ×{k.Count}"))}");
            if (way.StartsWith("sfah-", StringComparison.Ordinal) && (kinds.Any(k => k is "compiler server" or "csc") || !kinds.Contains("worker")))
                throw new Refusal("компилировал не sfah, а стоковый компилятор");
            if (way == "sfah-build")
                Console.WriteLine($"    {Shell.Output(Sfah, ["status"], Shop.Trees[0], Settings).ReplaceLineEndings("; ")}");
        }
        if (way.StartsWith("sfah-", StringComparison.Ordinal))
            Shell.Capture(Sfah, ["stop"], env: Settings);
    }

    private static void Ask(string way, string step, int agent, Side side, ErrorsHost?[] hosts, Round round)
    {
        var tree = Shop.Trees[agent - 1];
        switch (way)
        {
            case "dotnet-build":
                Shell.Output("sh", side.Inside("dotnet", "build", Shop.Project.Solution), tree, Settings);
                break;
            case "sfah-build":
                Shell.Output("sh", side.Inside("dotnet", "build", Shop.Project.Solution), tree, s_linked);
                break;
            case "stock-errors":
                // Свой процесс у каждого агента, у деревьев ничего общего. Процесс остаётся жить и помнит, с каким входом проект прошёл.
                var host = hosts[agent - 1] ??= new ErrorsHost(Shop.Project.Sdk, Settings, side.Inside);
                var result = host.Check(Path.Combine(Shop.Cases, Path.GetFileName(tree)));
                if (result.Failed)
                    throw new Refusal($"скрипт «только ошибки» нашёл ошибки в чистом коде:\n{Shell.Tail(result.Errors)}");
                Console.WriteLine($"    агент {agent}: проектов {result.Projects}, скомпилировано {result.Compiled}");
                lock (round)
                    round.Checked.Add([Array.IndexOf(Steps, step), agent, result.Projects, result.Projects - result.Compiled, result.Images]);
                break;
            default:
                var answer = JsonDocument.Parse(Shell.Output("sh", side.Inside(Sfah, "check", Shop.Project.Solution, "--json"), tree, Settings)).RootElement;
                var (projects, cached, errors) = (answer.GetProperty("projects").GetInt32(), answer.GetProperty("cachedProjects").GetInt32(), answer.GetProperty("errors").GetInt32());
                lock (round)
                    round.Checked.Add([Array.IndexOf(Steps, step), agent, projects, cached, 0]);
                Console.WriteLine($"    агент {agent}: проектов {projects}, из кэша {cached}");
                if (errors > 0 || projects != Shop.Projects())
                    throw new Refusal($"sfah проверил не всё: проектов {projects} из {Shop.Projects()}, ошибок {errors}");
                break;
        }
    }

    /// <summary>Чужой сервер компиляции или узел MSBuild занял бы память и ядра.</summary>
    public static void Quiet()
    {
        var busy = Proc.All().Where(pid => Proc.Command(pid).Any(a => a.Contains("VBCSCompiler") || a.Contains("nodemode:") || a.Contains("sfah-worker-roslyn"))).ToArray();
        if (busy.Length > 0)
            throw new Refusal($"работают серверы сборки: {string.Join(", ", busy)}");
    }

    // ---- Таблицы ----

    /// <summary>Пишет таблицы. Строки способов, которых в этом замере не было, остаются прежними.</summary>
    public static string[] Write(int runs, string[] ways)
    {
        var folder = Path.Combine(Toolchain.Repo, "profiling/results/solution");
        Directory.CreateDirectory(folder);
        // Пробный прогон не затирает окончательные данные, если они уже есть: он ложится рядом.
        var file = Path.Combine(folder, Shop.Project.Name);
        if (runs < Final && File.Exists(file + ".run.json") && !File.ReadAllText(file + ".run.json").Contains("\"stage\": \"pilot"))
            file += ".pilot";
        string At(string suffix) => file + suffix;
        List<object[]> course = [], summary = [], each = [], answers = [], alive = [];
        foreach (var way in ways)
        {
            Round[] all = [.. Enumerable.Range(0, runs).Select(run => JsonSerializer.Deserialize<Round>(File.ReadAllText(FileOf(way, run)), Json.Options)!)];
            foreach (var step in Steps)
            {
                Stage[] stages = [.. all.Select(round => round.Stages.Single(s => s.Step == step))];
                double[] seconds = [.. stages.Select(s => s.End - s.Start)];
                double Peak(Stage stage) => stage.Samples.Max(s => s.Total) / Study.Mb;
                summary.Add([way, step, Numbers.Median(seconds), seconds.Min(), seconds.Max(), runs, Numbers.Median(stages.Select(Peak)), Numbers.Median(stages.Select(s => s.Cpu))]);
                for (var run = 0; run < runs; run++)
                {
                    // Оба дерева подряд и оба агента сразу — две последовательности, каждая начинается с нуля.
                    var origin = all[run].Stages.Single(s => s.Step == (step.StartsWith("both", StringComparison.Ordinal) ? "both" : "first")).Start;
                    long Ms(double at) => (long)Math.Round((at - origin) * 1000);
                    foreach (var kind in stages[run].Alive.Kinds.OrderBy(k => k.Name, StringComparer.Ordinal))
                        alive.Add([way, step, run + 1, kind.Name, kind.Count, kind.Bytes / Study.Mb]);
                    alive.Add([way, step, run + 1, "shared files", 1, stages[run].Alive.Files / Study.Mb]);
                    var counted = all[run].Checked.Where(c => Steps[c[0]] == step).ToDictionary(c => c[1]);
                    each.Add([way, step, run + 1, seconds[run], Peak(stages[run]), stages[run].Cpu, stages[run].Steal]);
                    foreach (var answer in all[run].Answers.Where(a => a.Step == step).OrderBy(a => a.Agent))
                        answers.Add([way, step, run + 1, answer.Agent, answer.End - answer.Start, Ms(stages[run].Start), Ms(answer.Start), Ms(answer.End), counted.TryGetValue(answer.Agent, out var c) ? $"{c[2]}" : "", counted.TryGetValue(answer.Agent, out c) ? $"{c[3]}" : "", way == "stock-errors" ? $"{counted[answer.Agent][4]}" : ""]);
                }
                // Ход памяти берётся из прогона с медианным временем.
                var median = stages.OrderBy(s => s.End - s.Start).ElementAt(runs / 2);
                var peak = median.Samples.MaxBy(s => s.Total);
                var every = Math.Max(1, (int)Math.Ceiling(median.Samples.Length / 395.0));
                foreach (var sample in median.Samples.Where((s, i) => i % every == 0 || s == peak || i == median.Samples.Length - 1))
                {
                    var ms = (long)Math.Round((sample.At - median.Start) * 1000);
                    foreach (var kind in sample.Kinds.OrderBy(k => k.Name, StringComparer.Ordinal))
                        course.Add([way, step, ms, kind.Name, kind.Count, kind.Bytes / Study.Mb]);
                    course.Add([way, step, ms, "shared files", 1, sample.Files / Study.Mb]);
                }
            }
        }
        Write(At(".tsv"), ["way", "step", "ms", "process", "count", "mb"], course);
        Write(At(".summary.tsv"), ["way", "step", "seconds", "min", "max", "runs", "peak_mb", "cpu_s"], summary);
        Write(At(".runs.tsv"), ["way", "step", "run", "seconds", "peak_mb", "cpu_s", "steal_pct"], each);
        Write(At(".agents.tsv"), ["way", "step", "run", "agent", "seconds", "step_start_ms", "start_ms", "end_ms", "projects", "cached_projects", "reference_ms"], answers);
        Write(At(".alive.tsv"), ["way", "step", "run", "process", "count", "mb"], alive);
        void Write(string path, string[] header, List<object[]> rows)
        {
            // Новая колонка дописана справа, у прежних строк она пустая.
            var kept = File.Exists(path) ? File.ReadLines(path).Skip(1).Select(line => line.Split('\t')).Where(f => !ways.Contains(f[0]))
                .Select(f => (object[])[.. f, .. Enumerable.Repeat("", header.Length - f.Length)]) : [];
            Table.Write(path, header, kept.Concat(rows).OrderBy(row => Array.IndexOf(Ways, (string)row[0])).ToArray());
        }
        Console.Write(File.ReadAllText(At(".summary.tsv")));
        return [.. new[] { ".tsv", ".summary.tsv", ".runs.tsv", ".agents.tsv", ".alive.tsv" }.Select(At)];
    }
}
