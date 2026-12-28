// Один и тот же набор действий на nopCommerce стоковой сборкой и движком: время, процессор, память.
using System.Text.RegularExpressions;

internal static class Measure
{
    private static readonly string[] Files = [Host.At("engine/data/build.tsv"), Host.At("engine/data/memory.tsv"), Host.At("engine/data/breakdown.tsv")];
    private static readonly string s_sfah = Host.At("artifacts/dist/bin/sfah");
    private static readonly string[] s_others = [.. Enumerable.Range(1, 3).Select(number => Host.At($"artifacts/study/nopcommerce.worktree{number}"))];
    private static readonly (string, string)[] Usual = [("DOTNET_CLI_USE_MSBUILD_SERVER", ""), ("MSBUILDDISABLENODEREUSE", ""), ("SFAH_ENGINE_FAULT", "")];

    private static int s_number = Environment.TickCount;

    /// <summary>Действия идут по порядку, и каждое начинается с готового результата предыдущего.</summary>
    private static readonly (string Name, Action<string>? Edit)[] Steps =
    [
        ("from zero", null),
        ("nothing changed", _ => { }),
        ("outputs deleted", Clean),
        ("another worktree, equal content", null),
        ("next worktree, equal content", null),
        ("new commit, equal content", root => Commit(root)),
        ("the previous commit again", root => Shell.Output("git", ["-C", root, "checkout", "-q", "HEAD~1"])),
        (Restarted, _ => { }),
        ("method body, Nop.Core", root => Body(root, "src/Libraries/Nop.Core/CommonHelper.cs")),
        ("method body, Nop.Services", root => Body(root, "src/Libraries/Nop.Services/Catalog/ProductService.cs")),
        ("method body, Nop.Web", root => Body(root, "src/Presentation/Nop.Web/Factories/ProductModelFactory.cs")),
        ("page, Nop.Web", root => File.AppendAllText(Path.Combine(root, "src/Presentation/Nop.Web/Views/Home/Index.cshtml"), $"<p>{s_number++}</p>\n")),
        ("new source file, Nop.Services", root => File.WriteAllText(Path.Combine(root, "src/Libraries/Nop.Services/Catalog/Added.cs"), $"namespace Nop.Services.Catalog;\n\npublic class Added{s_number++};\n")),
        ("project file, Nop.Core", root => File.AppendAllText(Path.Combine(root, "src/Libraries/Nop.Core/Nop.Core.csproj"), $"<!-- {s_number++} -->\n")),
        ("new worktree with one changed line", null),
    ];

    private const string Restarted = "nothing changed, everything restarted";

    /// <summary>Всё, чего нет в git, кроме подставленного global.json.</summary>
    private static void Clean(string root) => Shell.Output("git", ["-C", root, "clean", "-xfdq", "-e", "global.json"]);

    private static void Commit(string root) =>
        Shell.Output("git", ["-C", root, "-c", "user.name=study", "-c", "user.email=study@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "--allow-empty", "-m", "empty"]);

    private static void Body(string root, string file)
    {
        var path = Path.Combine(root, file);
        var text = File.ReadAllText(path);
        var place = Regex.Match(text, @"^(\s+)ArgumentNullException\.ThrowIfNull\(", RegexOptions.Multiline);
        if (!place.Success)
            throw new Refusal($"{file}: нет места для правки");
        File.WriteAllText(path, text.Insert(place.Index, $"{place.Groups[1].Value}_ = \"{s_number++}\";"));
    }

    public static void Run(int runs)
    {
        var source = Source.Pick(["nopcommerce"])[0];
        source.Fetch();
        if (!File.Exists(s_sfah))
            throw new Refusal($"нет {s_sfah}, его собирает mise run build");
        var build = new List<object[]>();
        var memory = new List<object[]>();
        for (var run = 1; run <= runs; run++)
        {
            // Стороны чередуются: медленный час машины достаётся обеим.
            foreach (var side in run % 2 == 1 ? new[] { "stock", "engine" } : ["engine", "stock"])
                Side(source, side, run, build, memory);
        }
        var breakdown = Breakdown(source);
        Reset(source);
        Table.Write(Files[0], ["side", "scenario", "run", "seconds", "cpu", "peak_mb", "work"], build);
        Table.Write(Files[1], ["state", "process", "run", "mb", "private_mb"], memory);
        Table.Write(Files[2], ["scenario", "kind", "name", "count", "seconds"], breakdown);
        Provenance.Write(Files, $"mise run engine:study -- measure --runs {runs}", [(source.Name, $"{source.Repository}@{source.Commit}")], [("sdk", source.Sdk), ("runs", runs.ToString()), ("meter", Directory.Exists("/sys/fs/cgroup/cpuacct") ? "cgroup" : "proc")], ["src", "worker", "roslyn", "engine/host", "engine/trace", "engine/study"]);
    }

    private static void Reset(Source source)
    {
        foreach (var other in s_others)
            Shell.Capture("git", ["-C", source.Folder, "worktree", "remove", "--force", other]);
        Shell.Capture("git", ["-C", source.Folder, "worktree", "prune"]);
        Shell.Output("git", ["-C", source.Folder, "checkout", "-q", "--force", source.Commit]);
        Shell.Output("git", ["-C", source.Folder, "clean", "-xfdq"]);
        source.Fetch();
    }

    /// <summary>Готовит действие и говорит, что собирать.</summary>
    private static string Prepare(Source source, string name, Action<string>? edit)
    {
        if (name.Contains("worktree", StringComparison.Ordinal))
        {
            var other = s_others.First(path => !Directory.Exists(path));
            Shell.Output("git", ["-C", source.Folder, "worktree", "add", "-q", "--detach", other]);
            File.Copy(Path.Combine(source.Folder, "global.json"), Path.Combine(other, "global.json"), overwrite: true);
            // Отличие в одну строку — от первого worktree в его нынешнем виде.
            foreach (var path in Shell.Output("git", ["-C", source.Folder, "ls-files", "-m", "-o", "--exclude-standard"]).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                File.Copy(Path.Combine(source.Folder, path), Path.Combine(other, path), overwrite: true);
            if (name.Contains("changed line", StringComparison.Ordinal))
                Body(other, "src/Libraries/Nop.Services/Catalog/ProductService.cs");
            return Path.Combine(other, source.Solution);
        }
        edit?.Invoke(source.Folder);
        return source.Target;
    }

    private static void Side(Source source, string side, int run, List<object[]> build, List<object[]> memory)
    {
        Reset(source);
        var home = Host.At("artifacts/study/home");
        Shell.Delete(home);
        using var meter = new Meter();
        (string, string)[] environment = [.. Usual, ("SFAH_HOME", home)];
        foreach (var (name, edit) in Steps)
        {
            var target = Prepare(source, name, edit);
            if (name == Restarted)
                Shell.Capture(side == "stock" ? "dotnet" : s_sfah, side == "stock" ? ["build-server", "shutdown"] : ["stop"], source.Folder, environment);
            string[] command = side == "stock" ? ["dotnet", "build", target, "-v", "q", "-nologo"] : [s_sfah, "build", target];
            var spent = meter.Run(Path.GetDirectoryName(target)!, environment, command);
            if (spent.Code != 0)
                throw new Refusal($"{side}, {name}: код {spent.Code}\n{Shell.Tail(spent.Output)}");
            var work = side == "stock" ? "" : Regex.Match(spent.Output.TrimEnd().Split('\n')[^1], @" s; (.*)$").Groups[1].Value.Replace(Host.At("artifacts/study") + "/", "", StringComparison.Ordinal);
            if (side == "engine" && work.Length == 0)
                throw new Refusal($"движок отказался: {name}\n{Shell.Tail(spent.Output)}");
            build.Add([side, name, run, spent.Seconds, spent.Cpu, Math.Round(spent.Peak), work]);
            Console.WriteLine($"{side}, {name}, заход {run}: {spent.Seconds:F2} с, процессор {spent.Cpu:F1} с, память {spent.Peak:F0} МБ {work}");
            if (name == "from zero" || name.Contains("worktree", StringComparison.Ordinal))
            {
                // Процессы отдают лишнее не сразу.
                Thread.Sleep(5000);
                foreach (var group in meter.Memory().GroupBy(process => Kind(process.Command)))
                    memory.Add([$"{side}, {s_others.Count(Directory.Exists) switch { 0 => "one worktree", 1 => "two worktrees", 2 => "three worktrees", _ => "four worktrees" }}", group.Key, run, Math.Round(group.Sum(p => p.Megabytes)), Math.Round(group.Sum(p => p.Private))]);
            }
        }
    }

    private static string Kind(string command) => command switch
    {
        _ when command.Contains("sfah-engine.dll", StringComparison.Ordinal) => "engine host",
        _ when command.Contains("sfah-worker", StringComparison.Ordinal) => "worker with the compiler",
        _ when command.Contains("sfah", StringComparison.Ordinal) && command.Contains("daemon", StringComparison.Ordinal) => "daemon",
        _ when command.Contains("VBCSCompiler", StringComparison.Ordinal) => "compiler server",
        _ when command.Contains("nodemode", StringComparison.OrdinalIgnoreCase) => "MSBuild nodes",
        _ => "other",
    };

    /// <summary>Те же действия стоком с журналом: на что ушло время. Цели и задачи складываются по всем узлам, поэтому сумма больше времени сборки.</summary>
    private static List<object[]> Breakdown(Source source)
    {
        Reset(source);
        var rows = new List<object[]>();
        var dotnet = Survey.Dotnet + "/";
        foreach (var (name, edit) in Steps.Where(step => step.Name is "from zero" or "nothing changed" or "method body, Nop.Core" or "new worktree with one changed line"))
        {
            var target = Prepare(source, name, edit);
            var path = Host.At("artifacts/study/breakdown.binlog");
            Shell.Output("dotnet", ["build", target, "-v", "q", "-nologo", $"-bl:{path};ProjectImports=None"], Path.GetDirectoryName(target), Usual);
            var log = Log.Read(path, dotnet, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget/packages/"));
            rows.Add([name, "build", "wall time", 1, log.Wall / 1000]);
            rows.Add([name, "evaluation", "all projects", log.Evaluations.Count, log.Evaluations.Sum(e => e.Milliseconds) / 1000]);
            rows.AddRange(log.Tasks.Where(task => !Log.Waits.Contains(task.Name)).GroupBy(task => task.Name).Select(g => (g.Key, Count: g.Count(), Time: g.Sum(t => t.Milliseconds) / 1000))
                .OrderByDescending(g => g.Time).Take(15).Select(g => (object[])[name, "task", g.Key, g.Count, g.Time]));
            rows.AddRange(log.Targets.Where(run => !run.Skipped).GroupBy(run => run.Name).Select(g => (g.Key, Count: g.Count(), Time: g.Sum(t => t.Own) / 1000))
                .OrderByDescending(g => g.Time).Take(8).Select(g => (object[])[name, "target without its tasks", g.Key, g.Count, g.Time]));
        }
        return rows;
    }
}
