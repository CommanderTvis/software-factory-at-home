// Числа и таблицы docs/ROI.md. Выражения шаблона считает Values.
using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>Строки одной машины: сток и одна версия sfah.</summary>
internal sealed class Data(List<Row> all, string machine, string version)
{
    public static readonly (string Name, string Title)[] Names = [("eshop", "eShop"), ("quartz", "Quartz.NET"), ("orchard", "OrchardCore")];
    private readonly Row[] rows = [.. all.Where(row => row.Machine == machine && (row.Version == "" || row.Version == version))];

    public string Machine => machine;
    public string Version => version;
    public double Cores => double.Parse(Regex.Match(machine, @"ядер (\d+)$").Groups[1].Value, CultureInfo.InvariantCulture);
    public double CapMb => double.Parse(Notes.Select(line => Regex.Match(line, @"предел cgroup (\d+) МБ")).First(match => match.Success).Groups[1].Value, CultureInfo.InvariantCulture);
    public IReadOnlyList<Row> Rows => rows;

    /// <summary>Строки # из файла с замерами sfah: машина, пределы, бюджет демона.</summary>
    public string[] Notes { get; } = [.. File.ReadAllLines(Path.Combine(Results.Folder, all.First(row => row.Machine == machine && row.Version == version).File)).Where(line => line.StartsWith('#'))];

    public Row[] Find(string repo, Variant variant, int n, string? step = null) =>
        [.. rows.Where(row => row["repo"] == repo && row["compiler"] == variant.Compiler && row["variant"] == variant.Name && row["n"] == $"{n}" && (step ?? row["step"]) == row["step"])];

    public int[] Counts(string repo, params Variant[] variants) =>
        [.. rows.Where(row => row["repo"] == repo && variants.Contains(new Variant(row["compiler"], row["variant"]))).Select(row => int.Parse(row["n"])).Distinct().Order()];

    public string[] Repos(Variant variant) => [.. Names.Select(name => name.Name).Where(repo => Counts(repo, variant).Length > 0)];

    public double[] Walls(string repo, Variant variant, int n, string step) => [.. Find(repo, variant, n, step).Where(row => row.Ok).SelectMany(row => row.Walls)];

    public string? Bad(string repo, Variant variant, int n, string? step = null) => Find(repo, variant, n, step).FirstOrDefault(row => !row.Ok)?["status"] switch
    {
        "oom" => "out of memory",
        "timeout" => "over 900 s",
        "disk" => "out of disk",
        _ => null,
    };

    public string Cell(string repo, Variant variant, int n, string step) =>
        Walls(repo, variant, n, step) is { Length: > 0 } walls ? Results.Spread(walls) : Bad(repo, variant, n, step) ?? "—";

    public double? PeakGb(string repo, Variant variant, int n) =>
        Find(repo, variant, n).Where(row => row.Ok).Select(row => (double?)row.Number("mem_peak_mb")).Max() / 1024;

    public string Peak(string repo, Variant variant, int n)
    {
        var bad = Bad(repo, variant, n);
        return PeakGb(repo, variant, n) is { } peak ? Results.Fixed(peak, 1) + (bad is null ? "" : $", then {bad}") : bad ?? "—";
    }

    /// <summary>Разность медиан, минус значит, что второй медленнее. Если повторы одного и другого перекрываются, разницы не видно.</summary>
    public string Difference(string repo, Variant slowVariant, Variant fastVariant, int n, string step)
    {
        double[] Medians(Variant variant) => [.. Find(repo, variant, n, step).Where(row => row.Ok).Select(row => Results.Median(row.Walls))];
        var (slow, fast) = (Medians(slowVariant), Medians(fastVariant));
        if (slow.Length == 0 || fast.Length == 0)
            return "—";
        if (slow.Min() <= fast.Max() && fast.Min() <= slow.Max())
            return "within spread";
        var value = Results.Median(slow) - Results.Median(fast);
        return (value < 0 ? "−" : "") + Results.Seconds(Math.Abs(value));
    }
}

internal sealed record Variant(string Compiler, string Name)
{
    public static readonly Variant Stock = new("stock", "shared"), Bare = new("stock", "no-analyzers"), StockProject = new("stock", "project");
    public static readonly Variant Check = new("sfah", "check"), Build = new("sfah", "build"), Project = new("sfah", "project");
}

internal static class Tables
{
    // Для какой версии sfah перечитан текст шаблона. Числа в нём обновляются сами, а слова «быстрее» и «медленнее» нет.
    private const string WrittenFor = "8abdc53";

    private static readonly string[] AllSteps = [.. Results.Steps.Select(s => s.Name)];
    private static readonly string[] EditSteps = [.. AllSteps.Where(step => !step.StartsWith("first", StringComparison.Ordinal))];

    public static string Get(Data data, string name) => name switch
    {
        "conditions" => Conditions(data),
        "edits" => Edits(data),
        "growth" => Growth(data),
        "memory" => Memory(data),
        "analyzers" => Analyzers(data),
        "project" => Project(data),
        "worker" => Worker(data),
        "rates" => Capacity.Rates(data),
        "agents" => Capacity.Agents(data),
        "tests" => Capacity.Tests(data),
        _ => throw new Refusal($"в шаблоне неизвестная таблица {name}"),
    } is { Length: > 0 } content ? content : "Not measured.";

    private static string Title(string repo) => Data.Names.Single(name => name.Name == repo).Title;

    public static string Table(string[] head, IEnumerable<string[]> rows) =>
        string.Join("\n", [$"| {string.Join(" | ", head)} |", "|---|" + string.Concat(Enumerable.Repeat("--:|", head.Length - 1)), .. rows.Select(row => $"| {string.Join(" | ", row)} |")]);

    /// <summary>Сколько воркер держал после первой проверки и в конце прогона: последний прогон каждого N.</summary>
    private static string Worker(Data data)
    {
        var file = Path.ChangeExtension(data.Rows.First(row => row.Version == data.Version).File, ".worker.tsv");
        var lines = File.ReadAllLines(Path.Combine(Results.Folder, file)).Where(line => !line.StartsWith('#')).Select(line => line.Split('\t')).ToArray();
        int At(string column) => Array.IndexOf(lines[0], column);
        var own = lines.Skip(1).Where(row => row[At("repo")] == "eshop" && row[At("variant")] == "check").GroupBy(row => int.Parse(row[At("n")])).OrderBy(g => g.Key);
        return Table(["N", "total after the first check, MB", "of it .NET heap", "total at the end of the run", "of it .NET heap"], own.Select(group =>
        {
            var session = group.Where(row => row[At("session")] == group.Max(r => r[At("session")])).ToArray();
            string[] Cells(string[] row) => [row[At("working_set_mb")], row[At("managed_mb")]];
            return (string[])[$"{group.Key}", .. Cells(session.First(row => row[At("step")] == "first")), .. Cells(session[^1])];
        }));
    }

    private static string Conditions(Data data)
    {
        var lines = data.Notes;
        var budget = lines.Where(line => line.StartsWith("# демон: ", StringComparison.Ordinal)).Select(line => line["# демон: ".Length..]).Distinct().Order(StringComparer.Ordinal);
        return $"Software Factory at Home version: {data.Version}. Machine: {Results.English(lines[0][2..])}. Daemon with default settings: {Results.English(string.Join("; ", budget))}."
            + (data.Version == WrittenFor ? "" : $"\n\n**The conclusions in the text were written for version {WrittenFor} and have not been reread against these numbers.**");
    }

    private static string Edits(Data data)
    {
        var parts = new List<string>();
        foreach (var repo in data.Repos(Variant.Check))
            foreach (var n in new[] { 1, 4 })
            {
                var rows = AllSteps.Where(step => data.Walls(repo, Variant.Stock, n, step).Length > 0 && data.Walls(repo, Variant.Check, n, step).Length > 0)
                    .Select(step => new[] { Results.Title(step), data.Cell(repo, Variant.Stock, n, step), data.Cell(repo, Variant.Check, n, step),
                        data.Difference(repo, Variant.Stock, Variant.Check, n, step), data.Cell(repo, Variant.Build, n, step) }).ToArray();
                if (rows.Length > 0)
                    parts.Add($"{Title(repo)}, N = {n}, seconds:\n\n" + Table(["step", "`dotnet build`", "`sfah check`", "saved", "`dotnet build` through Software Factory at Home"], rows));
            }
        return string.Join("\n\n", parts);
    }

    private static string Growth(Data data)
    {
        string[] chosen = ["leaf-body", "root-api", "leaf-file"];
        return string.Join("\n\n", data.Repos(Variant.Check).Select(repo => $"{Title(repo)}, seconds:\n\n" + Table(
            ["N", .. chosen.SelectMany(step => new[] { "stock", "check" }.Select(name => $"{Results.Title(step)}: {name}"))],
            data.Counts(repo, Variant.Stock, Variant.Check).Select(n => (string[])
                [$"{n}", .. chosen.SelectMany(step => new[] { Variant.Stock, Variant.Check }.Select(variant => data.Cell(repo, variant, n, step)))]))));
    }

    private static string Memory(Data data)
    {
        Variant[] variants = [Variant.Stock, Variant.Check, Variant.Build];
        return string.Join("\n\n", data.Repos(Variant.Check).Select(repo => $"{Title(repo)}, peak over all steps, GB:\n\n" + Table(
            ["N", "`dotnet build`", "`sfah check`", "`dotnet build` through Software Factory at Home"],
            data.Counts(repo, variants).Select(n => (string[])[$"{n}", .. variants.Select(variant => data.Peak(repo, variant, n))]))));
    }

    private static string Analyzers(Data data)
    {
        var parts = new List<string>();
        foreach (var repo in data.Repos(Variant.Bare))
        {
            var check = data.Repos(Variant.Check).Contains(repo);
            string[] head = ["step", "stock", "stock without analyzers", "due to analyzers", .. check ? new[] { "`sfah check`", "due to Software Factory at Home" } : []];
            foreach (var n in data.Counts(repo, Variant.Bare))
            {
                var rows = AllSteps.Where(step => data.Walls(repo, Variant.Stock, n, step).Length > 0 && data.Walls(repo, Variant.Bare, n, step).Length > 0)
                    .Select(step => (string[])[Results.Title(step), data.Cell(repo, Variant.Stock, n, step), data.Cell(repo, Variant.Bare, n, step),
                        data.Difference(repo, Variant.Stock, Variant.Bare, n, step),
                        .. check ? new[] { data.Cell(repo, Variant.Check, n, step), data.Difference(repo, Variant.Bare, Variant.Check, n, step) } : []]).ToArray();
                if (rows.Length > 0)
                    parts.Add($"{Title(repo)}, N = {n}, seconds:\n\n" + Table(head, rows));
            }
        }
        return string.Join("\n\n", parts);
    }

    private static string Project(Data data)
    {
        var parts = new List<string>();
        foreach (var repo in data.Repos(Variant.Project))
            foreach (var n in new[] { 1, 4 })
            {
                var rows = EditSteps.Where(step => data.Walls(repo, Variant.StockProject, n, step).Length > 0)
                    .Select(step => new[] { Results.Title(step), data.Cell(repo, Variant.StockProject, n, step), data.Cell(repo, Variant.Project, n, step) }).ToArray();
                if (rows.Length > 0)
                    parts.Add($"{Title(repo)}, N = {n}, seconds:\n\n" + Table(["step", "`dotnet build <project>`", "`sfah check <project>`"], rows));
            }
        return string.Join("\n\n", parts);
    }
}

/// <summary>
/// Выражения шаблона. Проект, вариант (stock, bare, stock-project, check, build, project) и N идут в этом порядке, время в секундах.
/// </summary>
internal static class Values
{
    public static string Get(Data data, string[] words) => words switch
    {
        ["table", var name] => Tables.Get(data, name),
        // Сколько ждёт один агент: медиана и самый долгий ответ.
        ["wait", var repo, var variant, var n, var step] => Results.Seconds(Wait(data, repo, variant, n, step)),
        ["longest", var repo, var variant, var n, var step] => Results.Seconds(Measured(data, repo, variant, n, step).Max()),
        // Разность медиан двух вариантов на одном шаге, по нескольким шагам от и до.
        ["saved", var repo, var slow, var fast, var n, .. var steps] => Range(steps.Select(step => Wait(data, repo, slow, n, step) - Wait(data, repo, fast, n, step))),
        // Разность медиан двух шагов одного варианта.
        ["gap", var repo, var variant, var n, var slow, var fast] => Range([Wait(data, repo, variant, n, slow) - Wait(data, repo, variant, n, fast)]),
        // Через сколько друг за другом приходят ответы разных worktree.
        ["queue", var repo, var variant, var n, var step] => Results.Seconds(Results.Median(data.Find(repo, Named(variant), int.Parse(n), step).Where(row => row.Ok)
            .Select(row => row.Walls.Order().ToArray()).SelectMany(walls => walls.Skip(1).Zip(walls, (next, wall) => next - wall)))),
        ["peak", var repo, var variant, var n] => Results.Fixed(data.PeakGb(repo, Named(variant), int.Parse(n)) ?? throw Missing(words), 1),
        // Наибольшее N, где прошли все шаги, и N, на котором вариант остановился.
        ["largest", var repo, var variant] => $"{data.Counts(repo, Named(variant)).Where(n => data.Bad(repo, Named(variant), n) is null).Max()}",
        ["stopped", var repo, var variant] => $"{data.Counts(repo, Named(variant)).First(n => data.Bad(repo, Named(variant), n) is not null)}",
        ["disk", var repo, var variant] => Results.Fixed(data.Rows.Where(row => row["repo"] == repo && Of(row) == Named(variant) && row["disk_mb"] != "-").Max(row => row.Number("disk_mb")), 0),
        ["cache", var repo, var variant, var n] => data.Find(repo, Named(variant), int.Parse(n)).Max(row => row.Number("cache_mb")).ToString(CultureInfo.InvariantCulture),
        ["rounds", var repo, var variant, var n] => $"{data.Find(repo, Named(variant), int.Parse(n)).Max(row => int.Parse(row["round"]))}",
        ["repeat", var repo] => Repeat(data, repo),
        ["repeat-memory", var repo] => $"{Results.Fixed(Repeats(data, repo, row => [row.Number("mem_peak_mb")]).Max(p => 100 * (p.High / p.Low - 1)), 0)}%",
        // Сколько агентов помещается при стольких проверках в час и таком наборе правок (existing, all).
        ["agents", var variant, var perHour, var mix] => Capacity.Get(data, variant, perHour, mix),
        ["agent-memory"] => Results.Fixed(Capacity.AgentMb(), 0),
        ["cores"] => Results.Fixed(data.Cores, 0),
        ["ram"] => Results.Fixed(Note(data, @"ОЗУ (\d+) МБ") / 1024, 0),
        ["cap"] => Results.Fixed(Note(data, @"предел cgroup (\d+) МБ") / 1024, 0),
        ["limit"] => Results.Fixed(Note(data, @"предел шага (\d+)"), 0),
        ["slots"] => Results.Fixed(Note(data, @"мест (\d+)"), 0),
        _ => throw new Refusal($"в шаблоне непонятное выражение {string.Join(' ', words)}"),
    };

    private static Refusal Missing(params string[] words) => new($"для текста ROI.md нет замера: {string.Join(' ', words)}");

    public static Variant Named(string name) => name switch
    {
        "stock" => Variant.Stock,
        "bare" => Variant.Bare,
        "stock-project" => Variant.StockProject,
        "check" => Variant.Check,
        "build" => Variant.Build,
        "project" => Variant.Project,
        _ => throw new Refusal($"в шаблоне неизвестный вариант {name}"),
    };

    private static Variant Of(Row row) => new(row["compiler"], row["variant"]);

    private static double[] Measured(Data data, string repo, string variant, string n, string step) =>
        data.Walls(repo, Named(variant), int.Parse(n), step) is { Length: > 0 } walls ? walls : throw Missing(repo, variant, n, step);

    private static double Wait(Data data, string repo, string variant, string n, string step) => Results.Median(Measured(data, repo, variant, n, step));

    private static string Range(IEnumerable<double> values)
    {
        static string Signed(double value) => (value < 0 ? "−" : "") + Results.Seconds(Math.Abs(value));
        var (low, high) = (Signed(values.Min()), Signed(values.Max()));
        return low == high ? low : $"{low}–{high}";
    }

    private static double Note(Data data, string pattern) =>
        data.Notes.Select(line => Regex.Match(line, pattern)).FirstOrDefault(match => match.Success) is { } match ? double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : throw Missing(pattern);

    /// <summary>Насколько расходятся медианы одного шага в повторных прогонах. Короткие шаги сравниваются в секундах: доля там ничего не значит.</summary>
    private static string Repeat(Data data, string repo)
    {
        var pairs = Repeats(data, repo, row => row.Walls);
        var shares = pairs.Where(p => p.High >= 1).Select(p => 100 * (p.High / p.Low - 1)).ToArray();
        var small = pairs.Where(p => p.High < 1).Select(p => p.High - p.Low).ToArray();
        return $"{Results.Fixed(Results.Median(shares), 0)}% in the middle case and {Results.Fixed(shares.Max(), 0)}% at most ({shares.Length} steps of 1 s and longer), and by at most {Results.Seconds(small.Max())} s for the {small.Length} shorter steps";
    }

    /// <summary>Наименьшая и наибольшая медиана каждого шага, который мерили в нескольких прогонах.</summary>
    private static (double Low, double High)[] Repeats(Data data, string repo, Func<Row, IEnumerable<double>> values) =>
        [.. data.Rows.Where(row => row["repo"] == repo && row.Ok).GroupBy(row => (Of(row), row["n"], row["step"]))
            .Select(step => step.GroupBy(row => row["session"]).Select(run => Results.Median(run.SelectMany(values))).ToArray())
            .Where(medians => medians.Length > 1).Select(medians => (medians.Min(), medians.Max()))];
}
