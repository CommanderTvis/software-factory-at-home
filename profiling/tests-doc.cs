#!/usr/bin/env dotnet
// Строит docs/test-command-times.md по profiling/results/tests. Ничего не измеряет.
//   mise run profile:tests:doc               переписать документ
//   mise run profile:tests:doc -- --check    отказ, если документ не соответствует данным
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Shell.cs
#:include lib/Table.cs
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
(string Id, string Name)[] ways = [("dotnet-test", "`dotnet test`"), ("dotnet-build-test", "`dotnet build`, then `dotnet test --no-build`"), ("sfah-link", "`dotnet test` after `sfah link`"), ("sfah-test", "`sfah test`")];
(string Id, string Name)[] steps =
[
    ("first", "First worktree, nothing built"), ("second", "Second worktree, one line different"), ("second-again", "Edit of a method body"),
    ("second-public", "New public method in the lowest project"), ("both", "Two worktrees at once, nothing built"), ("both-again", "Two worktrees at once, an edit in each"),
];

return Provenance.Run(() =>
{
    if (args is not ([] or ["--check"]))
        throw new Refusal("параметр один: --check");
    var results = Path.Combine(Provenance.Root, "profiling/results/tests");
    string[] data = [.. new[] { ".summary.tsv", ".runs.tsv", ".parts.tsv" }.Select(end => Path.Combine(results, "nopcommerce" + end))];
    var survey = Path.Combine(results, "survey.tsv");
    var passport = Provenance.Load(data);
    var other = Provenance.Load(survey);
    var text = Document(Table.Read(data[0]), Table.Read(data[2]), Table.Read(survey), passport["sessions"]![0]!);
    foreach (var old in Provenance.Outdated(passport).Union(Provenance.Outdated(other)))
        Console.WriteLine($"после замера изменилось: {old}");
    var document = Path.Combine(Provenance.Root, "docs/test-command-times.md");
    if (args.Length == 0)
        File.WriteAllText(document, text, new UTF8Encoding(false));
    else if (!File.Exists(document) || File.ReadAllText(document) != text)
        throw new Refusal("docs/test-command-times.md не соответствует данным: mise run profile:tests:doc");
    Console.WriteLine(args.Length == 0 ? document : "документ соответствует данным");
});

string Document(List<Dictionary<string, string>> summary, List<Dictionary<string, string>> parts, List<Dictionary<string, string>> survey, System.Text.Json.Nodes.JsonNode session)
{
    double Of(string way, string step, string column) => Numbers.Parse(summary.Single(row => row["way"] == way && row["step"] == step)[column]);
    double Part(string way, string step, string column) => Numbers.Median(parts.Where(row => row["way"] == way && row["step"] == step).Select(row => Numbers.Parse(row[column])));
    // Время сверх самих тестов считается в каждом прогоне, а не разностью медиан.
    double Beyond(string step) => Numbers.Median(parts.Where(row => row["way"] == "sfah-test" && row["step"] == step).Select(row => Numbers.Parse(row["seconds"]) - Numbers.Parse(row["tests_s"])));
    var runs = summary[0]["runs"];
    var text = new StringBuilder();
    void Line(string line = "") => text.Append(line).Append('\n');
    void Grid(string title, Func<string, string, string> cell)
    {
        Line($"| {title} | {string.Join(" | ", ways.Select(way => way.Name))} |");
        Line($"|---|{string.Concat(ways.Select(_ => "---:|"))}");
        foreach (var step in steps)
            Line($"| {step.Name} | {string.Join(" | ", ways.Select(way => cell(way.Id, step.Id)))} |");
        Line();
    }
    Line("# What an edit followed by one test costs");
    Line();
    Line($"This page is built by `mise run profile:tests:doc` from `profiling/results/tests`; do not edit it. `mise run profile:tests` repeats the measurement and `mise run profile:tests:survey` the survey. How the command works is in [test-command.md](test-command.md).");
    Line();
    var machine = session["machine"]!.AsObject();
    Line($"nopCommerce, one test of `{session["target"]}`, SDK {session["sdk"]}, {string.Join(", ", machine.Select(pair => $"{pair.Key} {pair.Value}"))}. Packages are restored before every series. Medians of {runs} runs, in brackets the fastest and the slowest. With two worktrees at once the time is that of the slower one.");
    Line();
    Grid("Seconds", (way, step) => $"{Of(way, step, "seconds"):F1} ({Of(way, step, "min"):F1}–{Of(way, step, "max"):F1})");
    Grid("CPU seconds", (way, step) => $"{Of(way, step, "cpu_s"):F0}");
    Grid("Peak memory, MB", (way, step) => $"{Of(way, step, "peak_mb"):F0}");
    Line("## The build and the test host");
    Line();
    Line("The test host installs a shop into a database before the first test, and that takes most of a short run. The build part and the test part of the two ways that separate them:");
    Line();
    Line("| Seconds | `dotnet build` | `dotnet test --no-build` | `sfah test`, build | `sfah test`, tests | `sfah test`, all but the tests |");
    Line("|---|---:|---:|---:|---:|---:|");
    foreach (var step in steps)
        Line($"| {step.Name} | {Part("dotnet-build-test", step.Id, "build_s"):F1} | {Part("dotnet-build-test", step.Id, "tests_s"):F1} | {Part("sfah-test", step.Id, "build_s"):F1} | {Part("sfah-test", step.Id, "tests_s"):F1} | {Beyond(step.Id):F1} |");
    Line();
    Line("## The targets");
    Line();
    var (body, open, moved) = (Beyond("second-again"), Of("sfah-test", "second-public", "seconds") / Of("dotnet-test", "second-public", "seconds"), Beyond("second"));
    var build = Part("sfah-test", "second-public", "build_s") / Part("dotnet-build-test", "second-public", "build_s");
    string Verdict(bool isMet) => isMet ? "met" : "not met";
    Line("| Case | Target | Measured | |");
    Line("|---|---|---:|---|");
    Line($"| Edit of a method body, one test | at most 1.5 s on top of the tests | {body:F1} s | {Verdict(body <= 1.5)} |");
    Line($"| New public method in a low project, one test | at most a third of the stock time | {open:P0} | {Verdict(open <= 1.0 / 3)} |");
    Line($"| The same without the test host, against `dotnet build` | | {build:P0} | |");
    Line($"| First run in a second worktree | at most 5 s on top of the tests | {moved:F1} s | {Verdict(moved <= 5)} |");
    Line();
    Line("## Which projects need MSBuild");
    Line();
    Line("Every project with tests of six repositories was run twice without an edit. The first run is always an ordinary build, which is recorded; the second one should do without MSBuild.");
    Line();
    Line("| Repository | Projects with tests | Second run without MSBuild | With `dotnet build` | Do not build with the stock SDK here |");
    Line("|---|---:|---:|---:|---:|");
    foreach (var group in survey.GroupBy(row => row["repository"]).Append(survey.GroupBy(_ => "All").Single()))
        Line($"| {group.Key} | {group.Count()} | {group.Count(row => row["second_run"] == "direct")} | {group.Count(row => row["second_run"] == "msbuild")} | {group.Count(row => row["second_run"] == "not built")} |");
    Line();
    var reasons = survey.Where(row => row["reason"].Length > 0).GroupBy(row => row["reason"]).OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal).ToArray();
    if (reasons.Length > 0)
    {
        Line("| Reason | Projects |");
        Line("|---|---:|");
        foreach (var reason in reasons)
            Line($"| {Regex.Replace(Regex.Replace(reason.Key, @"^\S+: error ", ""), @"[|`]", "'")} | {reason.Count()} |");
        Line();
    }
    return text.ToString().TrimEnd('\n') + "\n";
}
