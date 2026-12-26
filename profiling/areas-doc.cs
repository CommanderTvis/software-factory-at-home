#!/usr/bin/env dotnet
// Строит profiling/AREAS.md по таблицам из profiling/results/areas, ничего не измеряя. Каждое число текста берётся из таблиц.
//
//   mise run profile:areas:doc                 записать документ
//   mise run profile:areas:doc -- --check      отказ, если документ не совпадает с данными
#:property PublishAot=false
#:property InvariantGlobalization=true
#:include ../scripts/lib/Provenance.cs
#:include lib/Table.cs
#:include lib/Shell.cs
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

string folder = Path.Combine(Provenance.Root, "profiling/results/areas"), document = Path.Combine(Provenance.Root, "profiling/AREAS.md");
string[] areas = ["runtime", "text", "trees", "metadata", "symbols", "bodies", "emit", "other", "garbage"];
var names = new Dictionary<string, string>
{
    ["roslyn"] = "C# compiler (`Microsoft.CodeAnalysis.CSharp`)", ["roslyn-asis"] = "C# compiler, sources unchanged", ["mudblazor"] = "MudBlazor", ["quartz"] = "Quartz.NET",
};

return Provenance.Run(() =>
{
    var text = Build();
    if (args is ["--check"])
    {
        if (!File.Exists(document) || File.ReadAllText(document) != text)
            throw new Refusal("profiling/AREAS.md не совпадает с данными: mise run profile:areas:doc");
        Console.WriteLine("profiling/AREAS.md совпадает с данными");
        return;
    }
    if (args.Length > 0)
        throw new Refusal("параметр один: --check");
    File.WriteAllText(document, text);
    Console.WriteLine(document);
});

string Build()
{
    var series = names.Keys.SelectMany(subject => new[] { "body", "api" }.Select(edit => $"{subject}-{edit}")).Where(name => File.Exists(Path.Combine(folder, name + ".tsv")))
        .Select(name => new Series(folder, name)).ToArray();
    var main = series.First(s => s.Name == "roslyn-body");
    var result = new StringBuilder(File.ReadAllText(Path.Combine(Provenance.Root, "profiling/areas-doc/intro.md")));
    foreach (var one in series)
        Describe(result, one);
    result.Append(Fill(File.ReadAllText(Path.Combine(Provenance.Root, "profiling/areas-doc/method.md")), main, series));
    return result.ToString();
}

void Describe(StringBuilder text, Series one)
{
    var session = one.Passport["sessions"]!.AsArray()[^1]!;
    var (subject, edit) = (one.Name[..one.Name.LastIndexOf('-')], one.Name[(one.Name.LastIndexOf('-') + 1)..]);
    text.Append($"## {names[subject]}, {(edit == "body" ? "edit in one method body" : "new public member")}\n\n");
    text.Append($"{session["files"]} source files, {Runs(one)}. Edit in the second worktree: `{((string)session["edit"]!).Replace("\n", " ")}`.\n\n");
    if ((string?)session["notes"] is { } notes)
        text.Append(notes + "\n\n");
    text.Append("| Scenario | Time, s | Peak, MB | Held when idle, MB | CPU, s |\n|---|---|---|---|---|\n");
    foreach (var row in one.Summary)
        text.Append($"| `{row["scenario"]}` | {Range(row, "seconds")} | {Whole(row["peak_mb"])} | {Whole(row["retained_mb"])} | {Whole(row["cpu_s"])} |\n");
    text.Append($"\nMemory at the highest moment, MB. In brackets: what was there before the scenario and is not its own.\n\n| Scenario | {string.Join(" | ", areas)} |\n|---{string.Concat(areas.Select(_ => "|---"))}|\n");
    foreach (var row in one.Summary)
    {
        var peak = one.Peak(row["scenario"]);
        text.Append($"| `{row["scenario"]}` | {string.Join(" | ", areas.Select(area => Whole(peak[area].Mb) + (Math.Round(peak[area].Shared) > 0 ? $" ({Whole(peak[area].Shared)})" : "")))} |\n");
    }
    text.Append('\n');
}

// Ряд мог дополняться, поэтому число прогонов у сценариев бывает разным.
static string Runs(Series one)
{
    var groups = one.Summary.GroupBy(row => row["runs"]).OrderByDescending(g => g.Count()).ToArray();
    static string Count(string runs) => runs == "1" ? "1 run" : $"{runs} runs";
    return $"{Count(groups[0].Key)} per scenario" + string.Concat(groups.Skip(1).Select(g => $", {Count(g.Key)} for {string.Join(" and ", g.Select(row => $"`{row["scenario"]}`"))}"));
}

static string Whole(object value) => Math.Round(value is string s ? Numbers.Parse(s) : (double)value, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture);

static string Tenth(double value) => value.ToString(value < 3 ? "F2" : "F1", CultureInfo.InvariantCulture);

static string Range(Dictionary<string, string> row, string median) =>
    row["runs"] == "1" ? Tenth(Numbers.Parse(row[median])) : $"{Tenth(Numbers.Parse(row[median]))} ({Tenth(Numbers.Parse(row["min"]))}–{Tenth(Numbers.Parse(row["max"]))})";

// Подставляет числа вместо {ключ сценарий поле}. Незнакомый ключ — отказ, поэтому забытых мест в тексте не остаётся.
string Fill(string template, Series main, Series[] series) => System.Text.RegularExpressions.Regex.Replace(template, @"\{([^{}]+)\}", match =>
{
    var key = match.Groups[1].Value.Split(' ');
    // Без имени проекта число берётся из первого ряда.
    if (names.ContainsKey(key[0]))
        (main, key) = (series.First(s => s.Name == key[0] + "-body"), key[1..]);
    else
        main = series.First(s => s.Name == "roslyn-body");
    switch (key)
    {
        case ["peak", var scenario, var area]: return Whole(main.Peak(scenario)[area].Mb);
        case ["max", var scenario, var area]: return Whole(main.Largest(scenario, area));
        case ["own", var scenario, var area]: return Whole(main.Peak(scenario)[area].Mb - main.Peak(scenario)[area].Shared);
        case ["summary", var scenario, "seconds"]: return Tenth(Numbers.Parse(main.Of(scenario)["seconds"]));
        case ["summary", var scenario, var field]: return Whole(main.Of(scenario)[field]);
        case ["spread", var field]:
            // Наибольший разброс между прогонами одного сценария, в процентах медианы, по рядам, где прогонов несколько.
            var spreads = series.SelectMany(s => s.Runs.GroupBy(row => row["scenario"]).Where(g => g.Count() > 1).Select(g => g.Select(row => Numbers.Parse(row[field])).ToArray()))
                .Select(values => 100 * (values.Max() - values.Min()) / Numbers.Median(values)).ToArray();
            return $"{Whole(Numbers.Median(spreads))} % (at most {Whole(spreads.Max())} %)";
        case ["error", var field, "median"]: return Whole(Numbers.Median(series.SelectMany(s => s.Error).Select(row => Numbers.Parse(row[field]))));
        case ["error", var field, "max"]: return Whole(series.SelectMany(s => s.Error).Max(row => Numbers.Parse(row[field])));
        case ["live"]:
            // Генераторы и объявления проходят несколько раз. Начало разбора ссылок и генераторов берётся первое, остальных фаз — последнее.
            var rows = series.SelectMany(s => s.Live.GroupBy(row => row["phase_start"]).Select(g => (s.Name, Row: g.Key is "refs" or "generators" ? g.First() : g.Last()))).ToArray();
            return rows.Length == 0 ? throw new Refusal("нет ни одной таблицы .live.tsv") : "| Series | Start of phase | Live after a full GC, MB | Live in snapshots, MB |\n|---|---|---|---|\n"
                + string.Join('\n', rows.Select(r => $"| {r.Name} | {r.Row["phase_start"]} | {Whole(r.Row["live_after_gc_mb"])} | {Whole(r.Row["live_in_shots_mb"])} |"));
        default: throw new Refusal($"непонятная подстановка {match.Value}");
    }
});

/// <summary>Таблицы одного ряда с проверенным паспортом.</summary>
internal sealed class Series
{
    private readonly List<Dictionary<string, string>> _moments;
    private readonly Dictionary<string, Dictionary<string, (double Mb, double Shared)>> _peaks;

    public string Name { get; }
    public JsonObject Passport { get; }
    public List<Dictionary<string, string>> Summary { get; }
    public List<Dictionary<string, string>> Runs { get; }
    public List<Dictionary<string, string>> Error { get; }
    public List<Dictionary<string, string>> Live { get; }

    public Series(string folder, string name)
    {
        string At(string suffix) => Path.Combine(folder, name + suffix);
        Name = name;
        Passport = Provenance.Load(At(".tsv"), At(".summary.tsv"), At(".runs.tsv"), At(".error.tsv"));
        (Summary, Runs, Error) = (Table.Read(At(".summary.tsv")), Table.Read(At(".runs.tsv")), Table.Read(At(".error.tsv")));
        Live = File.Exists(At(".live.tsv")) ? Table.Read(At(".live.tsv")) : [];
        _moments = Table.Read(At(".tsv"));
        _peaks = _moments.GroupBy(row => row["scenario"]).ToDictionary(scenario => scenario.Key, scenario => scenario
            .GroupBy(row => row["ms"]).MaxBy(moment => moment.Sum(row => Numbers.Parse(row["mb"])))!
            .GroupBy(row => row["area"]).ToDictionary(g => g.Key, g => (Numbers.Parse(g.First()["mb"]), Numbers.Parse(g.First()["shared_mb"]))));
    }

    public double Largest(string scenario, string area) => _moments.Where(row => row["scenario"] == scenario && row["area"] == area).Max(row => Numbers.Parse(row["mb"]));

    public Dictionary<string, (double Mb, double Shared)> Peak(string scenario) => _peaks[scenario];

    public Dictionary<string, string> Of(string scenario) => Summary.First(row => row["scenario"] == scenario);
}
