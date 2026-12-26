// Четыре способа узнать, компилируется ли решение, и шаги одного круга.
// Подряд: первое дерево с нуля, второе дерево, снова второе после правки. Затем с нуля оба агента сразу и оба сразу после правок.
using System.Text.Json;

internal sealed class Round
{
    public List<Answer> Answers { get; set; } = [];
    public List<Stage> Stages { get; set; } = [];

    /// <summary>Что сообщил сам способ: шаг, агент, проектов, из них без повторной работы, мс на ссылочные сборки (сумма по проектам).</summary>
    public List<int[]> Checked { get; set; } = [];
}

internal static class Rounds
{
    public static readonly string[] Ways = ["dotnet-build", "stock-errors", "sfah-check", "sfah-build"];
    public static readonly string[] Steps = ["first", "second", "second-again", "both", "both-again"];

    /// <summary>Код, от которого зависят числа.</summary>
    public static readonly string[] Code = [.. Provenance.Code, "profiling/solution.cs", "profiling/solution", "profiling/areas", "profiling/lib", "profiling/tool", "profiling/capture-csc.cs"];

    private static readonly string s_sfah = Path.Combine(Toolchain.Repo, "artifacts/dist/bin/sfah");
    // Путь короткий: адрес сокета в Linux не длиннее 108 знаков, а клон может лежать глубоко.
    private const string Home = "/var/tmp/sfah-profile";

    /// <summary>Настройки как у разработчика: ничего от mise и от самого замера. Телеметрия выключена, чтобы не мерить сеть.</summary>
    private static readonly (string, string)[] s_environment =
    [
        .. Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(name => name.StartsWith("SFAH_", StringComparison.Ordinal) || name.StartsWith("MSBUILD", StringComparison.Ordinal)).Select(name => (name, "")),
        ("DOTNET_CLI_TELEMETRY_OPTOUT", "1"), ("SFAH_HOME", Home),
    ];

    /// <summary>sfah link пишет импорт в папку расширений MSBuild. Здесь она своя, поэтому прочие способы и настройки пользователя его не видят.</summary>
    private static readonly (string, string)[] s_linked = [.. s_environment, ("XDG_DATA_HOME", Home + "/data")];

    private static string FileOf(string way, int run) => Path.Combine(Shop.Base, "runs", way, $"run{run}.json");

    /// <summary>Справляется ли sfah с решением: сколько проектов проверил, что нашёл, звал ли стоковый компилятор, видит ли ошибку.</summary>
    public static void Handles()
    {
        Shop.Clean();
        Shell.Delete(Home);
        var output = "";
        using (var side = new Side())
        {
            var start = Clock.Now;
            var (code, text, errors) = Shell.Capture("sh", side.Inside(s_sfah, "check", Shop.Solution, "-v", "--json"), Shop.Trees[0], s_environment);
            output = text + errors;
            var kinds = side.Between(start, Clock.Now).SelectMany(s => s.Kinds).Select(k => k.Name).Distinct().ToArray();
            Console.WriteLine($"код {code}, {Numbers.Two(Clock.Now - start)} с, процессы: {string.Join(", ", kinds)}; у стока проектов {Shop.Projects()}");
            // Ошибка в сервисе должна найтись, иначе «чисто» ничего не значит.
            Shop.Apply(new Edit(Shop.File, Shop.Again[0].Before, Shop.Again[0].Before + "        int wrong = \"text\";\n"), Shop.Trees[0]);
            var broken = Shell.Capture("sh", side.Inside(s_sfah, "check", Shop.Solution), Shop.Trees[0], s_environment);
            Console.WriteLine($"с ошибкой: код {broken.Code}\n{Shell.Tail(broken.Output)}");
            Shell.Capture(s_sfah, ["stop"], env: s_environment);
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
            Series(way, round, [("first", [1], null), ("second", [2], null), ("second-again", [2], () => Shop.Apply(Shop.Again[1], Shop.Trees[1]))]);
            Series(way, round, [("both", [1, 2], null), ("both-again", [1, 2], () =>
            {
                Shop.Apply(Shop.Again[0], Shop.Trees[0]);
                Shop.Apply(Shop.Again[1], Shop.Trees[1]);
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
            Shell.Output(s_sfah, ["link"], Shop.Trees[0], s_linked);
        using var side = new Side();
        var hosts = new NoEmitHost?[2];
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
                Console.WriteLine($"    {Shell.Output(s_sfah, ["status"], Shop.Trees[0], s_environment).ReplaceLineEndings("; ")}");
        }
        if (way.StartsWith("sfah-", StringComparison.Ordinal))
            Shell.Capture(s_sfah, ["stop"], env: s_environment);
    }

    private static void Ask(string way, string step, int agent, Side side, NoEmitHost?[] hosts, Round round)
    {
        var tree = Shop.Trees[agent - 1];
        switch (way)
        {
            case "dotnet-build":
                Shell.Output("sh", side.Inside("dotnet", "build", Shop.Solution), tree, s_environment);
                break;
            case "sfah-build":
                Shell.Output("sh", side.Inside("dotnet", "build", Shop.Solution), tree, s_linked);
                break;
            case "stock-errors":
                // Свой процесс у каждого агента, у деревьев ничего общего. Процесс остаётся жить и помнит, с каким входом проект прошёл.
                var host = hosts[agent - 1] ??= new NoEmitHost(s_environment, side.Inside, "errors");
                int[] counts = [.. host.Compile(Path.Combine(Shop.Cases, Path.GetFileName(tree)))[2..].Select(int.Parse)];
                lock (round)
                    round.Checked.Add([Array.IndexOf(Steps, step), agent, counts[0], counts[0] - counts[1], counts[2]]);
                break;
            default:
                var answer = JsonDocument.Parse(Shell.Output("sh", side.Inside(s_sfah, "check", Shop.Solution, "--json"), tree, s_environment)).RootElement;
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
    private static void Quiet()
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
        string At(string suffix) => Path.Combine(folder, "nopcommerce" + suffix);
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
