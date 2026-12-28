// Правило пяти минут: первая сборка каждого репозитория с пустым хранилищем. Пакеты уже скачаны.
using System.Globalization;
using System.Text.RegularExpressions;

internal static partial class CleanBuild
{
    private static readonly string s_table = Host.At("engine/data/clean.tsv");
    private static readonly string s_sfah = Host.At("artifacts/dist/bin/sfah");

    [GeneratedRegex(@"^built: .*; projects (\d+), .*$", RegexOptions.Multiline)]
    private static partial Regex Built();

    public static void Run(Source[] sources, int runs)
    {
        if (!File.Exists(s_sfah))
            throw new Refusal($"нет {s_sfah}, его собирает mise run build");
        var rows = new List<object[]>();
        foreach (var source in sources)
        {
            source.Fetch();
            var lines = Lines(source);
            for (var run = 1; run <= runs; run++)
                foreach (var side in run % 2 == 1 ? new[] { "stock", "engine" } : ["engine", "stock"])
                {
                    // Репозиторий, который не собирает и сама dotnet build, для сравнения не годится.
                    if (Side(source, side, run, lines, rows) || side == "engine")
                        continue;
                    break;
                }
            Clean(source);
        }
        Table.Write(s_table, ["name", "side", "case", "run", "lines", "projects", "seconds", "cpu", "peak_mb", "compile_cpu"], rows);
        Provenance.Write([s_table], $"mise run engine:study -- clean --runs {runs}", sources.Select(s => (s.Name, $"{s.Repository}@{s.Commit}")), [("runs", runs.ToString(CultureInfo.InvariantCulture)), ("meter", Directory.Exists("/sys/fs/cgroup/cpuacct") ? "cgroup" : "proc")], ["src", "worker", "roslyn", "engine/host", "engine/trace", "engine/study"]);
    }

    private static void Clean(Source source) => Shell.Output("git", ["-C", source.Folder, "clean", "-xfdq", "-e", "global.json"]);

    /// <summary>Строки исходников C# в git, вместе с пустыми и комментариями.</summary>
    private static int Lines(Source source) => Shell.Output("git", ["-C", source.Folder, "ls-files", "-z", "--recurse-submodules", "--", "*.cs"]).Split('\0', StringSplitOptions.RemoveEmptyEntries)
        .Select(path => Path.Combine(source.Folder, path)).Where(File.Exists).AsParallel().Sum(path => File.ReadLines(path).Count());

    private static bool Side(Source source, string side, int run, int lines, List<object[]> rows)
    {
        var home = Host.At("artifacts/study/home");
        var trace = Host.At("artifacts/study/stages.txt");
        Shell.Delete(home);
        using var meter = new Meter();
        (string, string)[] environment = [("DOTNET_CLI_USE_MSBUILD_SERVER", ""), ("MSBUILDDISABLENODEREUSE", ""), ("SFAH_ENGINE_FAULT", ""), ("NuGetAudit", "false"), ("EnableWindowsTargeting", "true"), ("SFAH_HOME", home), ("SFAH_TRACE", trace)];
        // Вторая сборка с нуля и с пустым хранилищем в прогретых процессах показывает, во что обходится холодный код.
        foreach (var kind in new[] { "first", "warm processes" })
        {
            Clean(source);
            File.Delete(trace);
            if (side == "engine" && kind != "first")
                foreach (var folder in new[] { "engine", "identities", "movable", "moves", "objects", "results" }.Select(name => Path.Combine(home, "cache", name)).Where(Directory.Exists))
                    Shell.Delete(folder);
            string[] command = side == "stock" ? ["dotnet", "build", source.Target, "-v", "q", "-nologo"] : [s_sfah, "build", source.Target, "--fresh"];
            var spent = meter.Run(Path.GetDirectoryName(source.Target)!, environment, command);
            var projects = side == "engine" && Built().Match(spent.Output) is { Success: true } built ? int.Parse(built.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            Console.WriteLine($"{source.Name}, {side}, {kind}, заход {run}: {spent.Seconds:F1} с, процессор {spent.Cpu:F0} с, память {spent.Peak:F0} МБ, проектов {projects}, строк {lines}{(spent.Code == 0 ? "" : ", НЕ СОБРАЛОСЬ")}");
            if (spent.Code != 0 || side == "engine" && projects == 0)
            {
                Console.WriteLine(Shell.Tail(spent.Output));
                return false;
            }
            // Стадия, файл, начало, конец, процессор: стадии rest и compile и есть работа компилятора.
            var compile = File.Exists(trace) ? File.ReadLines(trace).Select(line => line.Split('\t')).Where(part => part is ["stage", _, not ("key" or "wait"), ..] && part.Length >= 6).Sum(part => double.Parse(part[5], CultureInfo.InvariantCulture)) / 1000 : 0;
            rows.Add([source.Name, side, kind, run, lines, projects, spent.Seconds, spent.Cpu, Math.Round(spent.Peak), compile]);
        }
        return true;
    }
}
