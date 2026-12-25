// Результаты замера TypeScript и всё, что из них считается. Формулы здесь одни для обеих таблиц: docs/typescript.md и typescript/results.md.
#:include ../../scripts/lib/Host.cs

using System.Globalization;
using System.Text.Json.Nodes;

internal sealed record Spread(double Median, double Min, double Max, int Count)
{
    public static Spread? Of(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        if (sorted.Length == 0)
            return null;
        var middle = sorted.Length / 2;
        return new(sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2, sorted[0], sorted[^1], sorted.Length);
    }
}

/// <summary>Один проект: строки таблиц, размер, паспорт.</summary>
internal sealed class Project
{
    public string Name { get; }
    public string Size { get; }
    public string Source { get; }
    public double Lines { get; }
    public double Files { get; }
    public double PackageLines { get; }
    public JsonObject Passport { get; }
    private readonly List<Dictionary<string, string>> checks, kept, errors;

    public Project(string name, JsonNode subject, string folder)
    {
        string At(string kind) => Path.Combine(folder, $"{name}.{kind}.tsv");
        Passport = Provenance.Load(At("checks"), At("kept"), At("errors"), At("size"));
        (Name, Size, Source) = (name, (string)subject["size"]!, $"{subject["url"]}/tree/{subject["tag"]}");
        (checks, kept, errors) = (Rows(At("checks")), Rows(At("kept")), Rows(At("errors")));
        var size = Rows(At("size"));
        Lines = double.Parse(size[0]["lines"], CultureInfo.InvariantCulture);
        Files = double.Parse(size[0]["files"], CultureInfo.InvariantCulture);
        PackageLines = double.Parse(size[1]["lines"], CultureInfo.InvariantCulture);
    }

    public static List<Dictionary<string, string>> Rows(string path)
    {
        var lines = File.ReadAllLines(path);
        var names = lines[0].Split('\t');
        return [.. lines.Skip(1).Select(line => names.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }

    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    public Spread? Check(string tool, string name, string column) =>
        Spread.Of(checks.Where(r => r["tool"] == tool && r["case"] == name && r["status"] == "ok").Select(r => Number(r[column])));

    public Spread? Kept(string tool, string mode, string column) =>
        Spread.Of(kept.Where(r => r["tool"] == tool && r["mode"] == mode && r["status"] == "ok").Select(r => Number(r[column])));

    /// <summary>Чем кончились неудачные запуски: oom, heap, timeout.</summary>
    public string? Failure(string tool, string name) => checks.Find(r => r["tool"] == tool && r["case"] == name && r["status"] != "ok")?["status"];

    public IEnumerable<string> Cases => checks.Select(r => r["case"]).Distinct();

    public double MostLeft => checks.Max(r => Number(r["left"]));

    public int ErrorCount => int.Parse(checks.First(r => r["tool"] == "ts7" && r["case"] == "scratch")["errors"], CultureInfo.InvariantCulture);

    public IEnumerable<(string Tool, string Kind, string Error)> Differences => errors.Select(r => (r["tool"], r["difference"], r["error"]));

    /// <summary>Случаи, где ошибки не те, что у полной проверки TypeScript 7 в том же круге.</summary>
    public string[] Mismatches(string tool)
    {
        var reference = checks.Where(r => r["tool"] == "ts7" && r["case"] is "scratch" or "breaking").ToDictionary(r => (r["round"], r["case"]), r => r["errors_sha"]);
        return [.. checks.Where(r => r["tool"] == tool && r["status"] == "ok" && r["errors_sha"] != reference[(r["round"], r["case"].EndsWith("breaking", StringComparison.Ordinal) ? "breaking" : "scratch")])
            .Select(r => r["case"]).Distinct()];
    }

    /// <summary>В зачёт идёт инструмент, у которого каждая полная проверка дала те же ошибки, что TypeScript 7.</summary>
    public bool Counts(string tool) => Check(tool, "scratch", "seconds") is not null && !Mismatches(tool).Any(name => !name.StartsWith("incremental", StringComparison.Ordinal));

    /// <summary>Сколько ошибок называет полная проверка после ломающей правки.</summary>
    public string BreakingErrors => checks.First(r => r["tool"] == "ts7" && r["case"] == "breaking")["errors"];

    public double One(string tool) => Check(tool, "scratch", "peak_rss_mb")!.Median;

    public double Seconds(string tool) => Check(tool, "scratch", "seconds")!.Median;

    public double Cpu(string tool) => Check(tool, "scratch", "cpu_s")!.Median;

    /// <summary>Сколько добавляет каждая следующая одновременная проверка: из пары, а без пары — столько же, сколько первая.</summary>
    public double Next(string tool) => Check(tool, "pair", "peak_pss_mb") is { } pair ? pair.Median - One(tool) : One(tool);

    /// <summary>Память k одновременных проверок, МБ.</summary>
    public double At(string tool, int count) => One(tool) + (count - 1) * Next(tool);

    /// <summary>Средняя память 30 worktree, МБ, если каждый проверяют раз в 5 минут.</summary>
    public double Average(string tool) => 30 * One(tool) * Seconds(tool) / 300;

    /// <summary>Сколько проверок помещается, если 4 ГБ оставить системе и агентам.</summary>
    public int Fit(string tool, int gigabytes) => Math.Max(0, (int)Math.Floor(((gigabytes - 4) * 1024 - One(tool)) / Next(tool)) + 1);

    /// <summary>Секунды до конца последней из k проверок на стольких ядрах: не быстрее одной и не быстрее, чем ядра выполнят всю работу.</summary>
    public double Last(string tool, int count, int cores) => Math.Max(Seconds(tool), count * Cpu(tool) / cores);

    /// <summary>Лучшее время проверки после первой правки тела: с --incremental или без.</summary>
    public double Edited(string tool) => new[] { "body", "incremental-body" }.Select(c => Check(tool, c, "seconds")?.Median ?? double.MaxValue).Min();

    /// <summary>Порог из typescript/threshold.md, закоммичен до замеров.</summary>
    public string Verdict(string tool) =>
        Average(tool) < 1024 && Seconds(tool) < 5 && At(tool, 4) < 4096 ? "little"
        : At(tool, 8) > 12 * 1024 || Edited(tool) >= 5 ? "a lot"
        : "in between";

    /// <summary>Лучший из инструментов, которые идут в зачёт: сначала по приговору, потом по памяти четырёх проверок.</summary>
    public string Best(IEnumerable<string> tools) =>
        tools.Where(Counts).OrderBy(t => Verdict(t) switch { "little" => 0, "in between" => 1, _ => 2 }).ThenBy(t => At(t, 4)).First();
}
