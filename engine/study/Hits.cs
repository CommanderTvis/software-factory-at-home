// Полное попадание и короткий цикл агента на OrchardCore: та же папка без правок, другой worktree с тем же содержимым,
// затем правка внутри метода, сборка и один тест; то же начиная с нового worktree и в четырёх новых worktree сразу. Стоковая сборка и движок по очереди, время, процессор и память.
using System.Text.RegularExpressions;

internal static class Hits
{
    private static readonly string s_table = Host.At("engine/data/hits.tsv");
    private static readonly string s_sfah = Host.At("artifacts/dist/bin/sfah");
    private static readonly (string, string)[] Usual = [("DOTNET_CLI_USE_MSBUILD_SERVER", ""), ("MSBUILDDISABLENODEREUSE", ""), ("SFAH_ENGINE_FAULT", "")];

    private const string Edited = "src/OrchardCore/OrchardCore.Abstractions/TextHelper.cs";
    private const string TestProject = "test/OrchardCore.Abstractions.Tests";
    private const string TestClass = "OrchardCore.TextHelperTests";

    private static int s_number = Environment.TickCount;

    public static void Run(int runs)
    {
        var source = Source.Pick(["orchard"])[0];
        source.Fetch();
        if (!File.Exists(s_sfah))
            throw new Refusal($"нет {s_sfah}, его собирает mise run build");
        var rows = new List<object[]>();
        var method = "";
        for (var run = 1; run <= runs; run++)
        {
            // Стороны чередуются: медленный час машины достаётся обеим.
            foreach (var side in run % 2 == 1 ? new[] { "stock", "engine" } : ["engine", "stock"])
                method = Side(source, side, run, rows);
        }
        Reset(source);
        Table.Write(s_table, ["name", "side", "scenario", "run", "seconds", "cpu", "peak_mb", "work"], rows);
        Provenance.Write([s_table], $"mise run engine:study -- hits --runs {runs}", [(source.Name, $"{source.Repository}@{source.Commit}")],
            [("sdk", source.Sdk), ("runs", runs.ToString()), ("meter", method), ("test", $"{TestProject} {TestClass}")], ["src", "worker", "roslyn", "engine/host", "engine/trace", "engine/study"]);
    }

    private static string Other(Source source) => source.Folder + ".hit";

    /// <summary>Новые worktree для цикла агента: сначала один, потом столько сразу.</summary>
    private const int Agents = 4;

    private static string[] Others(Source source) => [Other(source), .. Enumerable.Range(0, Agents + 1).Select(number => $"{source.Folder}.agent{number}")];

    private static void Reset(Source source)
    {
        foreach (var other in Others(source))
        {
            Shell.Capture("git", ["-C", source.Folder, "worktree", "remove", "--force", other]);
            Shell.Delete(other);
        }
        Shell.Capture("git", ["-C", source.Folder, "worktree", "prune"]);
        Shell.Output("git", ["-C", source.Folder, "checkout", "-q", "--force", source.Commit]);
        Shell.Output("git", ["-C", source.Folder, "clean", "-xfdq", "-e", "global.json"]);
        source.Fetch();
    }

    private static void Body(string root)
    {
        var path = Path.Combine(root, Edited);
        var text = File.ReadAllText(path);
        var place = Regex.Match(text, @"public static string Truncate\([^)]*\)\s*\{\n", RegexOptions.Multiline);
        if (!place.Success)
            throw new Refusal($"{Edited}: нет места для правки");
        File.WriteAllText(path, text.Insert(place.Index + place.Length, $"        _ = \"{s_number++}\";\n"));
    }

    private static string Side(Source source, string side, int run, List<object[]> rows)
    {
        Reset(source);
        var home = Host.At("artifacts/study/home-hits");
        Shell.Delete(home);
        Directory.CreateDirectory(home);
        using var meter = new Meter();
        (string, string)[] environment = [.. Usual, ("SFAH_HOME", home)];
        void Step(string scenario, string root, params string[] command)
        {
            var spent = meter.Run(root, environment, command);
            if (spent.Code != 0)
                throw new Refusal($"{side}, {scenario}: код {spent.Code}\n{Shell.Tail(spent.Output)}");
            var work = command[0] == s_sfah ? Regex.Match(spent.Output.TrimEnd().Split('\n')[^1], @" s; (.*)$").Groups[1].Value.Replace(Host.At("artifacts/study") + "/", "", StringComparison.Ordinal) : "";
            if (command[0] == s_sfah && work.Length == 0)
                throw new Refusal($"движок отказался: {scenario}\n{Shell.Tail(spent.Output)}");
            rows.Add([source.Name, side, scenario, run, spent.Seconds, spent.Cpu, Math.Round(spent.Peak), work]);
            Console.WriteLine($"{side}, {scenario}, заход {run}: {spent.Seconds:F2} с, процессор {spent.Cpu:F1} с, память {spent.Peak:F0} МБ {work}");
        }
        string[] Build(string root) => side == "stock" ? ["dotnet", "build", Path.Combine(root, source.Solution), "-v", "q", "-nologo"] : [s_sfah, "build", Path.Combine(root, source.Solution)];

        Step("from zero", source.Folder, Build(source.Folder));
        Step("nothing changed", source.Folder, Build(source.Folder));
        void Create(string root)
        {
            Shell.Output("git", ["-C", source.Folder, "worktree", "add", "-q", "--detach", root]);
            File.Copy(Path.Combine(source.Folder, "global.json"), Path.Combine(root, "global.json"), overwrite: true);
        }
        var other = Other(source);
        Create(other);
        Step("another worktree, equal content", other, Build(other));
        Step("another worktree, nothing changed", other, Build(other));
        Body(source.Folder);
        Step("method body, OrchardCore.Abstractions", source.Folder, Build(source.Folder));
        // Тест запускается прямо из папки результата, как его запустил бы агент: сборка уже прошла.
        var program = Path.Combine(TestProject, "bin/Debug/net11.0", Path.GetFileName(TestProject));
        Step("one test class", source.Folder, Path.Combine(source.Folder, program), "-class", TestClass);

        // Весь цикл агента: новый worktree, правка, обычная команда dotnet build и один тест. Время — пока не закончит последний.
        var front = Path.Combine(home, "front/dotnet");
        if (side == "engine")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(front)!);
            File.Delete(front);
            File.CreateSymbolicLink(front, s_sfah);
        }
        void Cycle(string scenario, params string[] roots)
        {
            foreach (var root in roots)
            {
                Create(root);
                Body(root);
            }
            var log = Path.Combine(home, "builds.tsv");
            File.Delete(log);
            // Всё, что скрипту надо знать, стоит в аргументах: переменные окружения видит сборка, и с другими она уже другая.
            const string script = "dotnet=$1 solution=$2 program=$3 class=$4; shift 4; pids=; for root in \"$@\"; do (cd \"$root\" && $dotnet build $solution -v q -nologo && $program -class $class) & pids=\"$pids $!\"; done; for pid in $pids; do wait $pid || exit 1; done";
            var spent = meter.Run(source.Folder, [.. environment, ("SFAH_BUILD_LOG", log)], ["sh", "-c", script, "sh", side == "stock" ? "dotnet" : front, source.Solution, program, TestClass, .. roots]);
            if (spent.Code != 0)
                throw new Refusal($"{side}, {scenario}: код {spent.Code}\n{Shell.Tail(spent.Output)}");
            var builds = side == "stock" ? [] : File.ReadAllLines(log);
            if (side == "engine" && (builds.Length != roots.Length || builds.Any(line => !line.Contains("\tengine\t", StringComparison.Ordinal))))
                throw new Refusal($"движок отказался: {scenario}\n{string.Join('\n', builds)}");
            var work = string.Join(" | ", builds.Select(line => line[(line.IndexOf("\tengine\t", StringComparison.Ordinal) + 8)..].Replace('\t', ' ').Replace(Host.At("artifacts/study") + "/", "", StringComparison.Ordinal)));
            rows.Add([source.Name, side, scenario, run, spent.Seconds, spent.Cpu, Math.Round(spent.Peak), work]);
            Console.WriteLine($"{side}, {scenario}, заход {run}: {spent.Seconds:F2} с, процессор {spent.Cpu:F1} с, память {spent.Peak:F0} МБ {work}");
        }
        var agents = Others(source)[1..];
        Cycle("new worktree, edit, build, one test class", agents[0]);
        // Стоковые сборки сразу не меряются: они уже поодиночке занимают все ядра и большую часть памяти.
        if (side != "engine")
            return meter.Method;
        // Собранный worktree здесь занимает 6 ГБ, а эти двое своё сделали.
        foreach (var done in new[] { other, agents[0] })
            Shell.Output("git", ["-C", source.Folder, "worktree", "remove", "--force", done]);
        Cycle($"{Agents} new worktrees at once, edit, build, one test class", agents[1..]);
        return meter.Method;
    }
}
