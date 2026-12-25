// Таблицы docs/scheduling.md из данных profiling/results/scheduling. В документе каждая стоит между
// <!-- begin имя --> и <!-- end имя -->, остальной текст пишется руками и чисел замеров не содержит.
using System.Globalization;
using System.Text;
using Row = System.Collections.Generic.Dictionary<string, string>;

internal static class Tables
{
    /// <summary>Как настройки рантайма называются в документе. Порядок строк тот же.</summary>
    private static readonly (string Config, string Title)[] s_configs =
        [("workstation", "Workstation"), ("server", "Server (shipped)")];

    private static readonly string[] s_solutions = ["orchard", "eshop"];

    public static void Write(string data, string document, bool check)
    {
        var text = File.ReadAllText(document);
        var result = text;
        foreach (var (name, table) in new (string, Func<string, string>)[]
        {
            ("origin", Origin), ("real", Real), ("laptop", Laptop), ("work", Work), ("headline", Headline), ("memory", Memory), ("growth", Growth), ("idle", Idle),
        })
        {
            var (begin, end) = ($"<!-- begin {name} -->\n", $"<!-- end {name} -->");
            var (from, to) = (result.IndexOf(begin, StringComparison.Ordinal), result.IndexOf(end, StringComparison.Ordinal));
            if (from < 0 || to < from)
                throw new Refusal($"{document}: нет места для таблицы {name}");
            result = result[..(from + begin.Length)] + table(data) + result[to..];
        }
        if (!check)
            File.WriteAllText(document, result);
        else if (result != text)
            throw new Refusal($"{document}: не соответствует данным, пересоздайте: dotnet run --file profiling/scheduling.cs -- report");
        Console.WriteLine(check ? $"{document}: соответствует данным" : document);
    }

    private static List<Row> Load(string data, string name)
    {
        var path = Path.Combine(data, name);
        if (Provenance.Outdated(Provenance.Load(path)) is { Length: > 0 } changed)
            Console.Error.WriteLine($"{name}: после замера изменились {string.Join(", ", changed)}");
        var lines = File.ReadAllLines(path);
        var names = lines[0].Split('\t');
        return [.. lines.Skip(1).Select(line => names.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }

    private static double Number(Row row, string name) => double.Parse(row[name], CultureInfo.InvariantCulture);

    private static string Table(string[] header, IEnumerable<string[]> rows)
    {
        var text = new StringBuilder();
        text.Append("| ").AppendJoin(" | ", header).Append(" |\n|").AppendJoin("|", header.Select(_ => "---")).Append("|\n");
        foreach (var row in rows)
            text.Append("| ").AppendJoin(" | ", row).Append(" |\n");
        return text.ToString();
    }

    /// <summary>Медиана и разброс: «69 (67–72)».</summary>
    private static string Spread(IEnumerable<double> values, string format)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? "" : sorted.Length == 1 ? sorted[0].ToString(format)
            : $"{Bench.Median(sorted).ToString(format)} ({sorted[0].ToString(format)}–{sorted[^1].ToString(format)})";
    }

    private static string Gigabytes(double megabytes) => (megabytes / 1024).ToString("0.00");

    private static string Origin(string data)
    {
        var sessions = new[] { "memory.tsv", "headline.tsv", "wakeups.tsv", "real.tsv", "orchard.trace.tsv.gz" }
            .SelectMany(name => Provenance.Load(Path.Combine(data, name))["sessions"]!.AsArray()).ToList();
        var machines = sessions.Select(s => s!["machine"]!).Select(m => $"{m["cpu"]}, {m["cores"]} cores, {m["memory_gb"]} GB, {m["system"]}").Distinct();
        var sources = sessions.SelectMany(s => s!["sources"]!.AsObject()).Select(p => (string)p.Value!).Distinct();
        return $"Machine: {string.Join("; ", machines)}. SDK {string.Join(", ", sessions.Select(s => (string)s!["sdk"]!).Distinct())}. Sources: {string.Join(", ", sources.Select(s => s.Split('@') is [var url, var commit] ? $"[{url.Split('/')[^1]}]({url}/tree/{commit})" : s))}.\n";
    }

    private static readonly Policy[] s_policies = Schedule.Policies(null);

    private static OrderedDictionary<string, TracedProject> Trace(string data, string solution)
    {
        // Паспорт у обеих записей общий и лежит у первой.
        Provenance.Load(Path.Combine(data, "orchard.trace.tsv.gz"));
        return Schedule.Load(Path.Combine(data, solution + ".trace.tsv.gz")).Single();
    }

    private static string Real(string data)
    {
        var runs = Load(data, "real.tsv");
        return Table(["Solution", "Cores", "Calculated, s", "Measured, s", "Measured / calculated"], s_solutions.SelectMany(solution =>
        {
            var trace = Trace(data, solution);
            return new[] { 1, 2, 4 }.Select(cores =>
            {
                var calculated = Schedule.Simulate(trace, 4, Schedule.Speeds(cores), s_policies[^1]).Seconds;
                var measured = runs.Where(r => r["solution"] == solution && r["cores"] == cores.ToString()).Select(r => Number(r, "seconds")).ToArray();
                return new[] { solution == "orchard" ? $"OrchardCore, {trace.Count} projects" : $"eShop.Web, {trace.Count} projects", cores.ToString(),
                    calculated.ToString("0.0"), Spread(measured, "0.0"), measured.Length == 0 ? "" : (Bench.Median(measured) / calculated).ToString("0.00") };
            });
        }));
    }

    private static string Laptop(string data)
    {
        string[] titles = ["Fixed places (a third of the cores), dependents wait for bodies", "and dependents do not wait for bodies", "and projects start while cores are idle",
            "and the longest path goes first", "and bodies go after declarations (current)"];
        double[][] machines = [Schedule.Speeds(8), Schedule.Speeds(12), Schedule.Speeds(8, 4, 0.4)];
        var trace = Trace(data, "orchard");
        return Table(["", "8 cores", "12 cores", "8 fast and 4 slow"], titles.Zip(s_policies, (title, policy) =>
            (string[])[title, .. machines.Select(speeds => Schedule.Simulate(trace, 4, speeds, policy).Seconds.ToString("0"))]));
    }

    private static string Work(string data)
    {
        var trace = Trace(data, "orchard");
        var heaviest = trace.Select(p => (Name: Path.GetFileNameWithoutExtension(p.Key), Cpu: p.Value.Stages.Values.Sum(s => s.Cpu))).OrderByDescending(p => p.Cpu).Take(3);
        return $"The trace holds {Schedule.Work(trace):0} s of work and its critical path is {Schedule.CriticalPath(trace, 4, pipeline: true):0} s ({Schedule.CriticalPath(trace, 4, pipeline: false):0} s if dependents wait for bodies). "
            + $"The heaviest projects: {string.Join(", ", heaviest.Select(p => $"`{p.Name}` {p.Cpu:0} s"))}.\n";
    }

    private static string Headline(string data)
    {
        var rows = Load(data, "headline.tsv");
        (string, string)[] stages = [("cold", "Cold check"), ("body-leaf", "Body edit in a leaf project"), ("body-base", "Body edit in a base project"), ("api-base", "API edit in a base project")];
        return Table(["", "Seconds", "Peak worker memory, GB"], stages.Select(stage =>
        {
            var runs = rows.Where(r => r["stage"] == stage.Item1).ToList();
            return new[] { stage.Item2, Spread(runs.Select(r => Number(r, "seconds")), "0.0"), Spread(runs.Select(r => Number(r, "peak_mb") / 1024), "0.00") };
        }));
    }

    private static IEnumerable<(string Title, string Cores, string Budget, Func<string, string, string, IEnumerable<double>> Get)> Cells(List<Row> rows) =>
        from cores in rows.Select(r => r["cores"]).Distinct()
        from budget in rows.Select(r => r["budget_mb"]).Distinct()
        from config in s_configs
        let found = rows.Where(r => r["config"] == config.Config && r["cores"] == cores && r["budget_mb"] == budget).ToList()
        where found.Count > 0
        select (config.Title, cores, budget, (Func<string, string, string, IEnumerable<double>>)((trees, stage, column) =>
            // Пик снимается каждые 50 мс, и замер сразу после ответа мог застать больше.
            found.Where(r => r["trees"] == trees && r["stage"] == stage).Select(r => column == "peak_mb" ? Math.Max(Number(r, column), Number(r, "footprint_mb")) : Number(r, column))));

    private static string Median(IEnumerable<double> values, string format) => values.ToArray() is { Length: > 0 } all ? Bench.Median(all).ToString(format) : "";

    private static string Memory(string data) =>
        Table(["GC", "Cores", "Budget, MB", "Runs", "Cold check, s", "Peak", "After the check", "Idle", "After ten edits", "Idle after edits", "Edit, s"], Cells(Load(data, "memory.tsv")).Select(cell =>
        {
            string Size(string stage, string column = "footprint_mb") => Median(cell.Get("1", stage, column).Select(v => v / 1024), "0.00");
            return new[] { cell.Title, cell.Cores, cell.Budget, cell.Get("1", "cold", "seconds").Count().ToString(), Median(cell.Get("1", "cold", "seconds"), "0"), Size("cold", "peak_mb"),
                Size("cold"), Size("cold-idle"), Size("edits"), Size("edits-idle"), Median(cell.Get("1", "edits", "seconds"), "0.0") };
        }));

    private static string Growth(string data) =>
        Table(["GC", "Cores", "Budget, MB", "After they join", "Idle", "After ten edits in each", "Idle after edits", "Peak during edits", "Round of four edits, s"], Cells(Load(data, "memory.tsv")).Select(cell =>
        {
            string Size(string stage, string column = "footprint_mb") => Median(cell.Get("4", stage, column).Select(v => v / 1024), "0.00");
            return new[] { cell.Title, cell.Cores, cell.Budget, Size("join"), Size("join-idle"), Size("edits"), Size("edits-idle"), Size("edits", "peak_mb"), Median(cell.Get("4", "edits", "seconds"), "0.0") };
        }));

    private static string Idle(string data)
    {
        var rows = Load(data, "wakeups.tsv");
        return Table(["GC", "Before, GB", "After, GB", "Returned after, s", "Daemon, wakeups/s", "Worker, wakeups/s", "Together"], s_configs.SelectMany(config => rows.Where(r => r["config"] == config.Config)
            .Select(r => new[] { config.Title, Gigabytes(Number(r, "footprint_before_mb")), Gigabytes(Number(r, "footprint_after_mb")), Number(r, "relieved_s").ToString("0"), r["daemon_per_s"], r["worker_per_s"],
                (Number(r, "daemon_per_s") + Number(r, "worker_per_s")).ToString("0.00") })));
    }
}
