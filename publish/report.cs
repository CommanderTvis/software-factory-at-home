#!/usr/bin/env dotnet
// Строит docs/publish.md по publish/results. Ничего не измеряет.
//   mise run publish:report               переписать документ
//   mise run publish:report -- --check    отказ, если документ не соответствует данным
// Каждое число документа считается здесь, а выводы словами проверяются тем же кодом: разошлись с данными — отказ.
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

return Provenance.Run(() =>
{
    if (args is not ([] or ["--check"]))
        throw new Refusal("параметр один: --check");
    var passports = new List<JsonObject>();
    string[][] Table(string name)
    {
        var file = Path.Combine(Provenance.Root, "publish/results", name);
        passports.Add(Provenance.Load(file));
        return [.. File.ReadLines(file).Skip(1).Select(line => line.Split('\t'))];
    }
    var text = Document.Build(Table, passports);
    foreach (var old in passports.SelectMany(Provenance.Outdated).Distinct())
        Console.WriteLine($"после замера изменилось: {old}");
    var document = Path.Combine(Provenance.Root, "docs/publish.md");
    if (args.Length == 0)
        File.WriteAllText(document, text, new UTF8Encoding(false));
    else if (!File.Exists(document) || File.ReadAllText(document) != text)
        throw new Refusal("docs/publish.md не соответствует данным: mise run publish:report");
    Console.WriteLine(args.Length == 0 ? document : "документ соответствует данным");
});

internal sealed record Run(string Variant, string Case, double Total, double Restore, double Publish, string By, int Same)
{
    public static Run Parse(string[] f) => new(f[0], f[1], double.Parse(f[3]), double.Parse(f[4]), double.Parse(f[5]), f[6], int.Parse(f[7]));
}

internal static class Document
{
    /// <summary>Требование: вся цепочка от команды до работающей программы, секунды.</summary>
    private const double Target = 5;

    private static readonly (string Name, string Title)[] Cases =
    [
        ("nothing", "same worktree, nothing changed"),
        ("no-output", "output folder deleted"),
        ("no-obj", "all `obj` and `bin` deleted"),
        ("worktree", "new worktree with the same sources"),
        ("branch", "switched to another branch and back"),
        ("commit", "new commit in the version stamp, same sources"),
        ("cold-disk", "nothing changed, file cache of the system empty"),
        ("first", "first build, empty store"),
    ];

    private static double Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static string Seconds(double value) => value >= 100 ? $"{value:0} s" : value >= 10 ? $"{value:0.0} s" : $"{value:0.00} s";

    /// <summary>Середина и размах. Один прогон — одно число.</summary>
    private static string Spread(IReadOnlyCollection<double> values) => values.Count switch
    {
        0 => "not measured",
        1 => Seconds(values.First()),
        _ => $"{Seconds(Median(values))} ({values.Min():0.0}–{values.Max():0.0})",
    };

    private static void Claim(bool isTrue, string what)
    {
        if (!isTrue)
            throw new Refusal($"вывод не следует из данных: {what}");
    }

    public static string Build(Func<string, string[][]> table, List<JsonObject> passports)
    {
        var text = new StringBuilder();
        void Line(string line = "") => text.Append(line).Append('\n');
        var subjects = new[] { ("standin", "the stand-in"), ("sourcegit", "SourceGit") }
            .Select(subject => (Name: subject.Item1, Title: subject.Item2, Runs: table($"{subject.Item1}.tsv").Select(Run.Parse).ToList(), Passport: passports[^1])).ToList();
        var big = subjects[0];
        List<Run> Of(List<Run> runs, string variant, string one) => [.. runs.Where(run => run.Variant == variant && run.Case == one)];
        double Middle(List<Run> runs, string variant, string one) => Median(Of(runs, variant, one).Select(run => run.Total));
        string[] hits = ["nothing", "no-output", "no-obj", "worktree", "branch", "commit", "cold-disk"];

        Line("# NativeAOT publish from a store");
        Line();
        Line("`dotnet restore` and `dotnet publish` take the finished result from a store when nothing they depend on has changed. The user's script, projects and options stay as they are. How it works and how to turn it on is in [publish/README.md](../publish/README.md). This file is generated from the data; do not edit it.");
        Line();
        Line("## Result");
        Line();
        var worst = hits.Max(one => Of(big.Runs, "ours", one).Max(run => run.Total));
        Claim(hits.All(one => Of(big.Runs, "ours", one).All(run => run.By == "ours")), "все повторы взяты из хранилища");
        Line($"The whole command, from typing it to the running program, takes {Seconds(Middle(big.Runs, "ours", "nothing"))} when nothing has changed; stock takes {Seconds(Middle(big.Runs, "stock", "nothing"))}. In a new worktree with the same sources it takes {Seconds(Middle(big.Runs, "ours", "worktree"))}, stock {Seconds(Middle(big.Runs, "stock", "worktree"))}. The slowest of all repeats took {Seconds(worst)}; the target is {Target:0} s.{(worst <= Target ? "" : " **That is over the target.**")}");
        Line();
        Line("An edit is a miss: the first publish after it runs the stock build in full. Only a repeat is fast.");
        Line();
        foreach (var (name, title, runs, passport) in subjects)
        {
            Line($"### {char.ToUpperInvariant(title[0])}{title[1..]}");
            Line();
            Line($"{(string)passport["sessions"]![0]!["size"]!}.");
            Line();
            Line("| Case | stock | Software Factory at Home | runs |");
            Line("|---|--:|--:|--:|");
            foreach (var (one, caption) in Cases)
                Line($"| {caption} | {Spread([.. Of(runs, "stock", one).Select(run => run.Total)])} | {Spread([.. Of(runs, "ours", one).Select(run => run.Total)])} | {Of(runs, "stock", one).Count} / {Of(runs, "ours", one).Count} |");
            Line();
        }
        Line("Median and range of the time from the command `dotnet run --file run.cs` to the first words of the running program. The packages are already downloaded.");
        Line();
        Line("## Step by step");
        Line();
        Line("The stand-in with nothing changed, medians.");
        Line();
        Line("| Step | stock | Software Factory at Home |");
        Line("|---|--:|--:|");
        string Step(string variant, Func<Run, double> value) => Seconds(Median(Of(big.Runs, variant, "nothing").Select(value)));
        Line($"| `dotnet restore` | {Step("stock", run => run.Restore)} | {Step("ours", run => run.Restore)} |");
        Line($"| `dotnet publish` | {Step("stock", run => run.Publish)} | {Step("ours", run => run.Publish)} |");
        Line($"| start of the script, start of the program | {Step("stock", run => run.Total - run.Restore - run.Publish)} | {Step("ours", run => run.Total - run.Restore - run.Publish)} |");
        Line();
        return text.ToString();
    }
}
