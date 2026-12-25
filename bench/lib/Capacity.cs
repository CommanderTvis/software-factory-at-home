// Сколько проверок в минуту и сколько агентов выдерживает машина. Считается по замерам, сами агенты не запускаются.
//
// Скорость. Проверка занимает машину на большее из двух времён: её CPU, делённый на ядра (из N = 2), и на сколько второй worktree
// удлинил ожидание (N = 2 минус N = 1). Второе ловит очереди, которые процессор не загружают: план сборки составляется по одному.
// Память. Измеренный пик сборок при N, между измеренными N по прямой, плюс процесс агента на каждый worktree, вместе не больше предела стенда.
// Границы. Нижняя: все агенты проверяют в один миг, память сборок полная. Верхняя: проверки не совпадают никогда, память одной сборки.
using System.Globalization;

internal static class Capacity
{
    public static readonly int[] PerHour = [10, 30, 60];
    private static readonly string[] Existing = ["leaf-body", "root-body", "root-api", "leaf-red"];
    private static readonly string[] All = [.. Existing, "leaf-file", "root-file"];
    private static readonly (Variant Variant, string Title)[] Ways =
        [(Variant.Stock, "full `dotnet build`"), (Variant.Bare, "`dotnet build` without analyzers"), (Variant.Check, "`sfah check`")];

    private static string[] Mix(string name) => name switch { "existing" => Existing, "all" => All, _ => throw new Refusal($"в шаблоне неизвестный набор правок {name}") };

    private static double Slowest(Data data, Variant variant, int n, string step) =>
        data.Find("eshop", variant, n, step).Where(row => row.Ok).Select(row => row.Number("wall_s")).ToArray() is { Length: > 0 } walls ? Results.Median(walls)
            : throw new Refusal($"для расчёта мощности нет замера: {variant}, N = {n}, {step}");

    /// <summary>Сколько секунд машина занята одной проверкой после такой правки.</summary>
    private static double Cost(Data data, Variant variant, string step)
    {
        var cpu = Results.Median(data.Find("eshop", variant, 2, step).Where(row => row.Ok).Select(row => row.Number("cpu_s"))) / 2 / data.Cores;
        return Math.Max(cpu, Slowest(data, variant, 2, step) - Slowest(data, variant, 1, step));
    }

    private static double Cost(Data data, Variant variant, string[] steps) => steps.Average(step => Cost(data, variant, step));

    public static string Rates(Data data)
    {
        string[] Row(string title, Func<Variant, double> rate) => [title, .. Ways.Select(way => Short(rate(way.Variant)))];
        return Tables.Table(["edit before the check", .. Ways.Select(way => way.Title)],
        [
            .. All.Select(step => Row(Results.Title(step), variant => 60 / Cost(data, variant, step))),
            Row("edits in existing files, equal parts", variant => 60 / Cost(data, variant, Existing)),
            Row("all six kinds, equal parts", variant => 60 / Cost(data, variant, All)),
            Row("all six kinds, measured at N = 4", variant => 60 * 4 / All.Average(step => Slowest(data, variant, 4, step))),
        ]);
    }

    public static string Agents(Data data) => Tables.Table(["checks per agent and hour", "edits", .. Ways.Select(way => way.Title)],
        PerHour.SelectMany(perHour => new[] { ("existing files", "existing"), ("all six kinds", "all") }.Select(mix =>
            (string[])[$"{perHour}", mix.Item1, .. Ways.Select(way => Fit(data, way.Variant, Cost(data, way.Variant, Mix(mix.Item2)), perHour))])));

    /// <summary>Каждая такая-то проверка заменена полной сборкой: без неё тесты не запустить. Память берётся по сборке через sfah, там живут и воркер, и узлы MSBuild.</summary>
    public static string Tests(Data data) => Tables.Table(["full builds among checks", .. PerHour.Select(perHour => $"{perHour} per hour")],
        new[] { 0, 10, 50 }.Select(share => (string[])[share == 0 ? "none" : $"{share}%", .. PerHour.Select(perHour =>
            Fit(data, share == 0 ? Variant.Check : Variant.Build, Cost(data, Variant.Check, All) * (1 - share / 100.0) + Cost(data, Variant.Build, All) * share / 100.0, perHour))]));

    public static string Get(Data data, string variant, string perHour, string mix) =>
        Fit(data, Values.Named(variant), Cost(data, Values.Named(variant), Mix(mix)), int.Parse(perHour, CultureInfo.InvariantCulture));

    /// <summary>Память агента, МБ: наибольшая, которую процесс занимал.</summary>
    public static double AgentMb()
    {
        var path = Path.Combine(Results.Folder, "agent.tsv");
        Provenance.Load(path);
        var lines = File.ReadAllLines(path).Select(line => line.Split('\t')).ToArray();
        return lines.Skip(1).Max(row => double.Parse(row[Array.IndexOf(lines[0], "peak_rss_mb")], CultureInfo.InvariantCulture));
    }

    private static string Fit(Data data, Variant variant, double cost, int perHour)
    {
        var points = data.Counts("eshop", variant).Where(n => data.Bad("eshop", variant, n) is null).Select(n => (N: n, Mb: data.PeakGb("eshop", variant, n)!.Value * 1024)).ToArray();
        double Builds(int n)
        {
            var right = Math.Clamp(Array.FindIndex(points, p => p.N >= n) is var i && i < 0 ? points.Length - 1 : i, 1, points.Length - 1);
            var (a, b) = (points[right - 1], points[right]);
            return a.Mb + (b.Mb - a.Mb) * (n - a.N) / (b.N - a.N);
        }
        var agent = AgentMb();
        var byTime = (int)(3600 / cost / perHour);
        int Limit(Func<int, double> builds) => Math.Min(byTime, Enumerable.Range(1, 1000).TakeWhile(n => builds(n) + n * agent <= data.CapMb).Count());
        var (together, apart) = (Limit(Builds), Limit(_ => points[0].Mb));
        // Дальше измеренного sfah check не продолжается: про большее число worktree данных нет.
        if (variant == Variant.Check && apart > points[^1].N)
            return together >= points[^1].N ? $"{points[^1].N} or more" : $"{together} to {points[^1].N} or more";
        return together == apart ? $"{together}" : $"{together} to {apart}";
    }

    private static string Short(double value) => Results.Fixed(value, value >= 10 ? 0 : 1);
}
