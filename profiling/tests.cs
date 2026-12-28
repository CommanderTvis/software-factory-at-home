#!/usr/bin/env dotnet
// Сколько времени, процессора и памяти стоит шаг агента «правка, сборка, один тест» на nopCommerce: dotnet test, dotnet build и затем
// dotnet test --no-build, dotnet test после sfah link, sfah test и dotnet test, когда под именем dotnet стоит sfah и собирает его движок.
// Меряется вся команда со всеми её процессами.
//
//   mise run profile:tests                                   5 кругов
//   mise run profile:tests -- --runs 1 [--ways sfah-test]    пробный прогон, он ложится рядом с окончательными данными
//   mise run profile:tests -- --from 3                       продолжить прерванный замер с третьего круга
//
// Перед каждым рядом шагов оба дерева как после git clone и dotnet restore, ни один сервер сборки не запущен. Документ по данным строит
// profile:tests:doc. Нужны Linux и 16 ГБ памяти. С root процессы команды собираются в cgroup v1 cpuacct, без root находятся по метке
// в окружении (PROFILE_SIDE_MODE=marks выбирает метки и с root): процессор у них считается по опросам, мелкие процессы могут выпасть.
#:property PublishAot=false
#:property AllowUnsafeBlocks=true
#:property InvariantGlobalization=true
#:include ../scripts/lib/Provenance.cs
#:include lib/Shell.cs
#:include lib/Table.cs
#:include lib/Toolchain.cs
#:include areas/Study.cs
#:include areas/Marks.cs
#:include areas/Monitor.cs
#:include areas/Session.cs
#:include areas/Subject.cs
#:include areas/Join.cs
#:include areas/NoEmitHost.cs
#:include solution/Projects.cs
#:include solution/Shop.cs
#:include solution/Side.cs
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

return Provenance.Run(() =>
{
    var (runs, from, ways) = (5, 0, Rounds.Ways);
    for (var i = 0; i < args.Length; i += 2)
    {
        var value = i + 1 < args.Length ? args[i + 1] : throw new Refusal($"у {args[i]} нет значения");
        switch (args[i])
        {
            case "--runs":
                runs = int.Parse(value, CultureInfo.InvariantCulture);
                break;
            case "--from":
                from = int.Parse(value, CultureInfo.InvariantCulture) - 1;
                break;
            case "--ways":
                ways = [.. value.Split(',').Select(way => Rounds.Ways.Contains(way) ? way : throw new Refusal($"нет способа {way}, есть {string.Join(", ", Rounds.Ways)}"))];
                break;
            default:
                throw new Refusal($"непонятно «{args[i]}»: нужны --runs, --from и --ways");
        }
    }
    if (!OperatingSystem.IsLinux())
        throw new Refusal("нужен Linux");
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
    Rounds.CheckCode(isNew: from == 0);
    Rounds.Prepare();
    for (var run = from; run < runs; run++)
    {
        foreach (var way in ways)
            Rounds.Run(run, way);
    }
    Rounds.CheckCode(isNew: false);
    var files = Rounds.Write(runs, ways);
    var project = Rounds.Project;
    Console.WriteLine(Provenance.Write(files, $"mise run profile:tests -- --runs {runs}{(ways.Length < Rounds.Ways.Length ? $" --ways {string.Join(',', ways)}" : "")}", [(project.Name, $"{project.Url}@{project.Commit}")],
        [("stage", runs < Rounds.Final ? "pilot" : "final"), ("sdk", project.Sdk), ("runs", $"{runs}"), ("target", Rounds.Target), ("filter", Rounds.Filter),
            ("side", Side.UseCgroup ? "cgroup v1 cpuacct" : "метка в окружении"),
            ("edit", $"{project.File}: {project.Difference.After.Trim().Split('\n')[^1].Trim()}"), ("public_edit", $"{Rounds.Public.File}: {Rounds.Public.After.Split('\n')[0].Trim()}")], Rounds.Code));

    static void Stop(PosixSignalContext context)
    {
        Side.Abort();
        Environment.Exit(130);
    }
});

/// <summary>Части ответа: сколько шла сборка и сколько тесты. Способ, который делает всё одной командой, сборку не отделяет.</summary>
internal sealed record Parts(string Step, int Agent, double Seconds, double? Build, double? Tests, bool ByMSBuild);

internal sealed record Round(List<Stage> Stages, List<Parts> Parts);

internal static class Rounds
{
    /// <summary>Меньше кругов — пробный прогон, так он и назван в паспорте.</summary>
    public const int Final = 5;

    public static readonly string[] Ways = ["dotnet-test", "dotnet-build-test", "sfah-link", "sfah-test", "sfah-dotnet"];

    /// <summary>Те же шаги, что в profiling/solution, и новый открытый метод в нижнем проекте.</summary>
    public static readonly string[] Steps = ["first", "second", "second-again", "second-public", "both", "both-again"];

    public const string Target = "src/Tests/Nop.Tests/Nop.Tests.csproj";
    public const string Filter = "FullyQualifiedName~ProductServiceTests.CanParseRequiredProductIds";

    public static readonly Project Project = Project.Find("nopcommerce");

    /// <summary>От Nop.Core зависят все остальные проекты, а внутри них от этого метода не меняется ничего.</summary>
    public static readonly Edit Public = new("src/Libraries/Nop.Core/CommonHelper.cs", "    public static bool IsValidEmail(string email)\n",
        "    public static int SfahAdded(int value) => value + 1;\n    public static bool IsValidEmail(string email)\n");

    public static readonly string[] Code = [.. Provenance.Code, "profiling/tests.cs", "profiling/solution", "profiling/areas", "profiling/lib"];

    // Путь короткий: адрес сокета в Linux не длиннее 108 знаков.
    private const string Home = "/var/tmp/sfah-profile";

    private static readonly string s_sfah = Path.Combine(Toolchain.Repo, "artifacts/dist/bin/sfah");
    private static readonly string s_base = Path.Combine(Toolchain.Work, "tests");
    private static readonly string[] s_trees = [Path.Combine(s_base, "first"), Path.Combine(s_base, "second")];

    private static readonly (string, string)[] s_settings =
    [
        .. Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(name => name.StartsWith("SFAH_", StringComparison.Ordinal) || name.StartsWith("MSBUILD", StringComparison.Ordinal)).Select(name => (name, "")),
        ("DOTNET_CLI_TELEMETRY_OPTOUT", "1"), ("SFAH_HOME", Home), (Side.MarkName, Side.Mark),
    ];

    // sfah link пишет импорт в папку расширений MSBuild. Здесь она своя, поэтому прочие способы и настройки пользователя его не видят.
    private static readonly (string, string)[] s_linked = [.. s_settings, ("XDG_DATA_HOME", Home + "/data")];

    private static readonly string s_front = Path.Combine(s_base, "front");

    // Настоящий dotnet остаётся в PATH следом: тесты запускает он.
    private static (string, string)[] Front(int agent) => [.. s_settings, ("PATH", $"{s_front}:{Environment.GetEnvironmentVariable("PATH")}"), ("SFAH_BUILD_LOG", LogOf(agent))];

    private static string LogOf(int agent) => Path.Combine(s_base, $"front{agent}.log");

    private static string FileOf(string way, int run) => Path.Combine(s_base, "runs", way, $"run{run}.json");

    /// <summary>Все круги должны идти на одном закоммиченном коде.</summary>
    public static void CheckCode(bool isNew)
    {
        var file = Path.Combine(s_base, "code");
        var code = string.Concat(Code.Select(path => $"{path} {Shell.Output("git", ["-C", Toolchain.Repo, "rev-parse", $"HEAD:{path}"])}"));
        if (Shell.Output("git", ["-C", Toolchain.Repo, "status", "--porcelain", "--", .. Code]) is { Length: > 0 } changed)
            throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");
        if (isNew)
        {
            Directory.CreateDirectory(s_base);
            File.WriteAllText(file, code);
        }
        else if (!File.Exists(file) || File.ReadAllText(file) != code)
        {
            throw new Refusal("код изменился после прошлых кругов, нужен новый замер");
        }
    }

    public static void Prepare()
    {
        Toolchain.Checkout(s_trees[0], Project.Url, Project.Commit);
        if (!Directory.Exists(s_trees[1]))
            Shell.Run("git", ["-C", s_trees[0], "worktree", "add", "-q", "--detach", s_trees[1]]);
        Shell.Delete(s_front);
        Directory.CreateDirectory(s_front);
        File.CreateSymbolicLink(Path.Combine(s_front, "dotnet"), s_sfah);
    }

    /// <summary>Подряд: первое дерево с нуля, второе, второе после правки метода и после открытого метода внизу. Затем с нуля оба сразу и оба после правок.</summary>
    public static void Run(int run, string way)
    {
        Console.WriteLine($"{way} {run + 1}");
        var round = new Round([], []);
        Series(way, round, [("first", [1], null), ("second", [2], null), ("second-again", [2], () => Shop.Apply(Project.Again[1], s_trees[1])), ("second-public", [2], () => Shop.Apply(Public, s_trees[1]))]);
        Series(way, round, [("both", [1, 2], null), ("both-again", [1, 2], () =>
        {
            Shop.Apply(Project.Again[0], s_trees[0]);
            Shop.Apply(Project.Again[1], s_trees[1]);
        })]);
        Directory.CreateDirectory(Path.GetDirectoryName(FileOf(way, run))!);
        File.WriteAllText(FileOf(way, run), JsonSerializer.Serialize(round, Json.Options));
    }

    private static void Series(string way, Round round, (string Step, int[] Agents, Action? Edit)[] steps)
    {
        if (Proc.All().Where(pid => Proc.Command(pid).Any(a => a.Contains("VBCSCompiler") || a.Contains("nodemode:") || a.Contains("sfah-worker-roslyn") || a.Contains("sfah-engine"))).ToArray() is { Length: > 0 } busy)
            throw new Refusal($"работают серверы сборки: {string.Join(", ", busy)}");
        foreach (var tree in s_trees)
        {
            Shell.Run("git", ["-C", tree, "checkout", "-q", "--", "."]);
            Shell.Run("git", ["-C", tree, "clean", "-xdffq"]);
            Shell.Output("dotnet", ["restore", Target], tree, [("MSBUILDDISABLENODEREUSE", "1")]);
        }
        Shop.Apply(Project.Difference, s_trees[1]);
        Shell.Delete(Home);
        if (way == "sfah-link")
            Shell.Output(s_sfah, ["link"], s_trees[0], s_linked);
        using var side = new Side();
        foreach (var (step, agents, edit) in steps)
        {
            edit?.Invoke();
            Thread.Sleep(1500);
            var (cpu, machine, start) = (side.Cpu, Proc.MachineTime(), Clock.Now);
            Task<Parts>[] work = [.. agents.Select(agent => Task.Factory.StartNew(() => Ask(way, step, agent, side), TaskCreationOptions.LongRunning))];
            Parts[] parts = Task.WhenAll(work).GetAwaiter().GetResult();
            var end = Clock.Now;
            var (now, spent) = (Proc.MachineTime(), side.Cpu - cpu);
            var stage = new Stage(step, start, end, spent, 100.0 * (now.Stolen - machine.Stolen) / Math.Max(now.Total - machine.Total, 1), side.Between(start, end), side.Between(start, end)[^1]);
            round.Stages.Add(stage);
            round.Parts.AddRange(parts);
            Console.WriteLine($"  {step}: {string.Join(" и ", parts.Select(p => $"{Numbers.Two(p.Seconds)} (сборка {p.Build:F1}, тесты {p.Tests:F1}{(p.ByMSBuild ? ", через MSBuild" : "")})"))} с, процессор {stage.Cpu:F0} с, пик {stage.Samples.Max(s => s.Total) / Study.Mb:F0} МБ");
        }
        if (way.StartsWith("sfah-", StringComparison.Ordinal))
            Shell.Capture(s_sfah, ["stop"], env: s_settings);
    }

    private static Parts Ask(string way, string step, int agent, Side side)
    {
        var tree = s_trees[agent - 1];
        var start = Clock.Now;
        string Command((string, string)[] settings, params string[] command) => Shell.Output("sh", side.Inside(command), tree, settings);
        void Check(string output)
        {
            // Один тест обязан пройти, иначе время ничего не значит.
            if (!Regex.IsMatch(output, @"Passed:\s+1\b") || Regex.IsMatch(output, @"Failed:\s+[1-9]"))
                throw new Refusal($"{way}, {step}: тест не прошёл\n{Shell.Tail(output)}");
        }
        switch (way)
        {
            case "dotnet-test" or "sfah-link":
                Check(Command(way == "sfah-link" ? s_linked : s_settings, "dotnet", "test", Target, "--filter", Filter));
                return new Parts(step, agent, Clock.Now - start, null, null, true);
            case "dotnet-build-test":
                Command(s_settings, "dotnet", "build", Target);
                var built = Clock.Now;
                Check(Command(s_settings, "dotnet", "test", Target, "--no-build", "--filter", Filter));
                return new Parts(step, agent, Clock.Now - start, built - start, Clock.Now - built, true);
            case "sfah-dotnet":
                File.Delete(LogOf(agent));
                Check(Command(Front(agent), "dotnet", "test", Target, "--filter", Filter));
                var whole = Clock.Now - start;
                // Строка журнала: команда, папка и кто собирал, у движка ещё и миллисекунды.
                var log = File.ReadLines(LogOf(agent)).Last().Split('\t');
                var at = Array.IndexOf(log, "engine");
                double? inside = at >= 0 ? Numbers.Parse(log[at + 1]) / 1000 : null;
                return new Parts(step, agent, whole, inside, whole - inside, at < 0);
            default:
                var output = Command(s_settings, s_sfah, "test", Target, "--filter", Filter, "--deadline", "240");
                var seconds = Clock.Now - start;
                Check(output);
                var times = Regex.Match(output, @"^passed; build ([\d.]+) s, tests ([\d.]+) s", RegexOptions.Multiline);
                if (!times.Success)
                    throw new Refusal($"{step}: в ответе нет времени\n{Shell.Tail(output)}");
                return new Parts(step, agent, seconds, Numbers.Parse(times.Groups[1].Value), Numbers.Parse(times.Groups[2].Value), output.Contains("building with dotnet build", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// Память по ходу шага, по видам процессов: из круга со средним временем, по одной точке на полсекунды, самой высокой в ней.
    /// Из этого рисуется площадной график отчёта.
    /// </summary>
    private static List<object[]> Curve(int runs, string[] ways)
    {
        List<object[]> rows = [];
        foreach (var way in ways)
        {
            Round[] all = [.. Enumerable.Range(0, runs).Select(run => JsonSerializer.Deserialize<Round>(File.ReadAllText(FileOf(way, run)), Json.Options)!)];
            foreach (var step in Steps)
            {
                var stage = all.Select(round => round.Stages.Single(s => s.Step == step)).OrderBy(s => s.End - s.Start).ElementAt(runs / 2);
                foreach (var bucket in stage.Samples.GroupBy(sample => (int)((sample.At - stage.Start) * 2)))
                {
                    var sample = bucket.MaxBy(s => s.Total)!;
                    double Sum(Func<string, bool> of) => sample.Kinds.Where(kind => of(kind.Name)).Sum(kind => kind.Bytes) / Study.Mb;
                    bool Compiles(string name) => name is "compiler server" or "csc" or "worker" or "errors-only compiler" or "sfah daemon" or "sfah client";
                    bool Plans(string name) => name is "MSBuild" or "MSBuild node" or "dotnet build";
                    rows.Add([way, step, Math.Round(sample.At - stage.Start, 2), Math.Round(Sum(Compiles)), Math.Round(Sum(Plans)),
                        Math.Round(sample.Files / Study.Mb + Sum(name => !Compiles(name) && !Plans(name)))]);
                }
            }
        }
        return rows;
    }

    public static string[] Write(int runs, string[] ways)
    {
        var folder = Path.Combine(Toolchain.Repo, "profiling/results/tests");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, Project.Name + (runs < Final || ways.Length < Ways.Length ? ".pilot" : ""));
        List<object[]> summary = [], each = [], parts = [], kinds = [];
        foreach (var way in ways)
        {
            Round[] all = [.. Enumerable.Range(0, runs).Select(run => JsonSerializer.Deserialize<Round>(File.ReadAllText(FileOf(way, run)), Json.Options)!)];
            foreach (var step in Steps)
            {
                Stage[] stages = [.. all.Select(round => round.Stages.Single(stage => stage.Step == step))];
                double[] seconds = [.. stages.Select(stage => stage.End - stage.Start)];
                double Peak(Stage stage) => stage.Samples.Max(sample => sample.Total) / Study.Mb;
                summary.Add([way, step, Numbers.Median(seconds), seconds.Min(), seconds.Max(), runs, Numbers.Median(stages.Select(Peak)), Numbers.Median(stages.Select(stage => stage.Cpu))]);
                for (var run = 0; run < runs; run++)
                {
                    each.Add([way, step, run + 1, seconds[run], Peak(stages[run]), stages[run].Cpu, stages[run].Steal]);
                    // Что занимало память в самой высокой точке шага: по видам процессов, и отдельно общие файлы среды.
                    var top = stages[run].Samples.MaxBy(sample => sample.Total)!;
                    kinds.Add([way, step, run + 1, "shared files", "", Math.Round(top.Files / Study.Mb)]);
                    foreach (var kind in top.Kinds.OrderByDescending(kind => kind.Bytes))
                        kinds.Add([way, step, run + 1, kind.Name, kind.Count, Math.Round(kind.Bytes / Study.Mb)]);
                    foreach (var part in all[run].Parts.Where(part => part.Step == step).OrderBy(part => part.Agent))
                        parts.Add([way, step, run + 1, part.Agent, part.Seconds, part.Build is { } build ? build : "", part.Tests is { } tests ? tests : "", part.ByMSBuild ? "msbuild" : "direct"]);
                }
            }
        }
        Table.Write(file + ".curve.tsv", ["way", "step", "at", "compiler_mb", "msbuild_mb", "other_mb"], Curve(runs, ways));
        Table.Write(file + ".summary.tsv", ["way", "step", "seconds", "min", "max", "runs", "peak_mb", "cpu_s"], summary);
        Table.Write(file + ".runs.tsv", ["way", "step", "run", "seconds", "peak_mb", "cpu_s", "steal_pct"], each);
        Table.Write(file + ".parts.tsv", ["way", "step", "run", "agent", "seconds", "build_s", "tests_s", "built_by"], parts);
        Table.Write(file + ".kinds.tsv", ["way", "step", "run", "kind", "processes", "mb_at_peak"], kinds);
        Console.Write(File.ReadAllText(file + ".summary.tsv"));
        return [file + ".summary.tsv", file + ".runs.tsv", file + ".parts.tsv", file + ".curve.tsv", file + ".kinds.tsv"];
    }
}
