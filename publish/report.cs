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
        void Line(string line) => text.Append(line).Append('\n');
        var subjects = new[] { ("standin", "the stand-in"), ("sourcegit", "SourceGit") }
            .Select(subject => (Name: subject.Item1, Title: subject.Item2, Runs: table($"{subject.Item1}.tsv").Select(Run.Parse).ToList(), Passport: passports[^1])).ToList();
        var big = subjects[0];
        List<Run> Of(List<Run> runs, string variant, string one) => [.. runs.Where(run => run.Variant == variant && run.Case == one)];
        double Middle(List<Run> runs, string variant, string one) => Median(Of(runs, variant, one).Select(run => run.Total));
        string[] hits = ["nothing", "no-output", "no-obj", "worktree", "branch", "commit", "cold-disk"];

        Line("# NativeAOT publish from a store");
        Line("");
        Line("`dotnet restore` and `dotnet publish` take the finished result from a store when nothing they depend on has changed. The user's script, projects and options stay as they are. How it works and how to turn it on is in [publish/README.md](../publish/README.md). This file is generated from the data; do not edit it.");
        Line("");
        Line("## Result");
        Line("");
        var worst = hits.Max(one => Of(big.Runs, "ours", one).Max(run => run.Total));
        Claim(hits.All(one => Of(big.Runs, "ours", one).All(run => run.By == "ours")), "все повторы взяты из хранилища");
        Line($"The whole command, from typing it to the running program, takes {Seconds(Middle(big.Runs, "ours", "nothing"))} when nothing has changed; stock takes {Seconds(Middle(big.Runs, "stock", "nothing"))}. In a new worktree with the same sources it takes {Seconds(Middle(big.Runs, "ours", "worktree"))}, stock {Seconds(Middle(big.Runs, "stock", "worktree"))}. The slowest of all repeats took {Seconds(worst)}; the target is {Target:0} s.{(worst <= Target ? "" : " **That is over the target.**")}");
        Line("");
        Line("An edit is a miss: the first publish after it runs the stock build in full. Only a repeat is fast.");
        Line("");
        foreach (var (name, title, runs, passport) in subjects)
        {
            Line($"### {char.ToUpperInvariant(title[0])}{title[1..]}");
            Line("");
            Line($"{(string)passport["sessions"]![0]!["size"]!}.");
            Line("");
            Line("| Case | stock | Software Factory at Home | runs |");
            Line("|---|--:|--:|--:|");
            foreach (var (one, caption) in Cases)
                Line($"| {caption} | {Spread([.. Of(runs, "stock", one).Select(run => run.Total)])} | {Spread([.. Of(runs, "ours", one).Select(run => run.Total)])} | {Of(runs, "stock", one).Count} / {Of(runs, "ours", one).Count} |");
            Line("");
        }
        Line("Median and range of the time from the command `dotnet run --file run.cs` to the first words of the running program. The packages are already downloaded.");
        Line("");
        Line("## What stays above the target");
        Line("");
        Claim(subjects.All(subject => hits.All(one => Of(subject.Runs, "ours", one).All(run => run.By == "ours" && run.Total <= Target))), "все повторы обеих программ быстрее предела");
        Line("No repeat of either program. What still runs the stock build in full:");
        Line("");
        Line($"- The first build on a machine and the first build after an edit: {Spread([.. Of(big.Runs, "ours", "first").Select(run => run.Total)])} for the stand-in. See below.");
        Line("- The first commit after a tag in a project that writes `git describe` into the program, as SourceGit does. The answer grows from `v2026.26` to `v2026.26-1-1a870305`, and text of another length does not fit into a finished program. The same happens when the number of commits after the tag gets one more digit.");
        Line("");
        Line("Why longer text cannot be put in: a release program is compiled as a whole. The text of an attribute lies in one block with all other reflection data, records there are found by their position, and the tables that hold these positions are spread over the program. One more character moves everything behind it. So the compiler for native code (ILC) has to run again over the whole program, and that is most of the build. The stock build already compiles only the assemblies whose text changed, if `obj` is still there.");
        Line("");
        Line("Separate object files do not help a release. In that mode a changed assembly is compiled alone, but only because nothing is optimised or removed across assemblies: the program is another one, larger and slower. Its own description says that release builds stay as they are. What could help is an ILC that keeps its analysis from the last build and writes only the reflection data and the object file again. The research on an incremental ILC has a prototype like that. It takes a clean build for a changed attribute today, so this is a large piece of work and is not done here.");
        Line("");
        Line("## Step by step");
        Line("");
        Line("The stand-in with nothing changed, medians.");
        Line("");
        Line("| Step | stock | Software Factory at Home |");
        Line("|---|--:|--:|");
        string Step(string variant, Func<Run, double> value) => Seconds(Median(Of(big.Runs, variant, "nothing").Select(value)));
        Line($"| `dotnet restore` | {Step("stock", run => run.Restore)} | {Step("ours", run => run.Restore)} |");
        Line($"| `dotnet publish` | {Step("stock", run => run.Publish)} | {Step("ours", run => run.Publish)} |");
        Line($"| start of the script, start of the program | {Step("stock", run => run.Total - run.Restore - run.Publish)} | {Step("ours", run => run.Total - run.Restore - run.Publish)} |");
        Line("");
        Line("## Is it the same result");
        Line("");
        var moved = Of(big.Runs, "ours", "worktree").Concat(Of(big.Runs, "ours", "nothing")).Select(run => run.Same).Distinct().ToList();
        Claim(moved.Count == 1, "готовое всегда то же");
        Line($"All {moved[0]} files of the output folder are byte for byte those of the full build that filled the store, in the same worktree and in a new one. Two things differ from a clean stock build made at that moment in that folder:");
        Line("");
        Line("- With a new version stamp or a new commit the program carries the new text, but the module ids, the build id and the checksum of its `.dbg` file stay those of the build that made the code. This is intended: only the stamp changed, the code is the same, and by these ids a debugger finds the debug files of exactly this code. A `.pdb` file may contain the source of the attributes, and it keeps the old text there. If source generators from outside the SDK see the stamp, they are run again with the new text first, and the finished program is used only if they produce the same.");
        Line("- In another worktree the debug files name the sources of the worktree that was built. A clean build there also writes the methods in another order, because the module id depends on that path.");
        Line("");
        Line("Advice for projects that want the second difference gone: `<PathMap>$(MSBuildThisFileDirectory)=/_/</PathMap>` in `Directory.Build.props`. Then a hit in a new worktree equals a clean build there to the byte. It is not needed for speed, and Software Factory at Home does not change any project by itself.");
        Line("");
        var cases = table("checks-cases.tsv");
        var planted = table("checks-planted.tsv");
        var random = table("checks-random.tsv");
        Claim(cases.Concat(planted).Concat(random).All(row => row[2] == "good"), "все проверки прошли");
        Line($"`mise run publish:check` compares answers with clean stock builds of a small program with C# and C code: files, permissions, messages, exit code and what the program prints. {cases.Length} cases pass. `mise run publish:prove` plants {planted.Length} bugs, one in each rule, and the checks find all of them. Then {random.Length} random edits in a row: {random.Count(row => row[1] == "store")} answers came from the store and {random.Count(row => row[1] == "build")} from a build, all equal to a clean one.");
        Line("");
        Line("| Planted bug | Found by |");
        Line("|---|---|");
        foreach (var row in planted.OrderBy(row => row[1], StringComparer.Ordinal))
            Line($"| `{row[1]}` | {row[0]} |");
        Line("");
        string[] full = ["first", "no-obj", "worktree", "branch", "commit"];
        Filling(Line, [("SourceGit", table("sourcegit-pairs.tsv")), ("the stand-in", table("standin-pairs.tsv"))]);
        Clean(Line, table("clean.tsv"), [.. full.SelectMany(one => Of(big.Runs, "stock", one)).Select(run => run.Total)]);
        return text.ToString();
    }

    /// <summary>Больше этой доли сборки наполнение хранилища занимать не должно.</summary>
    private const double FillingLimit = 0.02;

    private static void Filling(Action<string> line, (string Title, string[][] Rows)[] programs)
    {
        line("## What filling the store costs");
        line("");
        line("First builds in pairs, stock and with an empty store, in changing order. Clocks inside show how long the command waited for the store and not for `dotnet`.");
        line("");
        line("| Program | Pairs | stock | with an empty store | difference in a pair | waited for the store | share |");
        line("|---|--:|--:|--:|--:|--:|--:|");
        foreach (var (title, rows) in programs)
        {
            var pairs = rows.GroupBy(row => row[0]).Select(pair => pair.ToDictionary(row => row[1], row => row.Skip(2).Select(double.Parse).ToArray())).ToList();
            double[] Total(string variant) => [.. pairs.Select(pair => pair[variant][0])];
            double[] differences = [.. pairs.Select(pair => pair["ours"][0] - pair["stock"][0])], own = [.. pairs.Select(pair => pair["ours"][3] + pair["ours"][4])];
            Claim(own.Max() <= FillingLimit * Total("stock").Min(), "до ответа наполнение занимает не больше предела");
            line($"| {title} | {pairs.Count} | {Median(Total("stock")):0} s ({Total("stock").Min():0}–{Total("stock").Max():0}) | {Median(Total("ours")):0} s ({Total("ours").Min():0}–{Total("ours").Max():0}) | {Median(differences):+0.0;-0.0} s ({differences.Min():+0.0;-0.0} to {differences.Max():+0.0;-0.0}) | {Median(own):0.00} s | {Median(own) / Median(Total("stock")) * 100:0.0} % |");
        }
        line("");
        line($"The limit is {FillingLimit * 100:0} %. While the command waits, the output is copied aside, because a script may move or sign it right away. Hashing and storing come after the answer, in a process with low priority.");
        line("");
        line("In the tables above, the stock rows of the stand-in come from an earlier session in which the same machine was faster. Only the pairs compare first builds fairly.");
        line("");
    }

    /// <summary>Требование к чистой сборке с пустым хранилищем, секунды.</summary>
    private const double CleanLimit = 300;

    private static void Clean(Action<string> line, string[][] rows, double[] others)
    {
        var sizes = rows.GroupBy(row => int.Parse(row[0])).OrderBy(group => group.Key)
            .Select(group => (Projects: int.Parse(group.First()[1]), Lines: int.Parse(group.First()[2]), Step: group.ToDictionary(row => row[3], row => double.Parse(row[4])))).ToList();
        line("## The first build");
        line("");
        line($"With an empty store the stock build runs in full. The limit for it is {CleanLimit / 60:0} minutes. The table shows the stand-in at {sizes.Count} sizes, one run each, restore and publish together.");
        line("");
        line("| Projects | Lines of C# | Whole | Restore | C# and XAML | ILC | Link | ILC, cores used | ILC memory |");
        line("|--:|--:|--:|--:|--:|--:|--:|--:|--:|");
        static double Whole(Dictionary<string, double> step) => step["restore"] + step["publish"];
        foreach (var (projects, lines, step) in sizes)
            line($"| {projects} | {lines:N0} | {Whole(step):0} s | {step["restore"]:0} s | {step["publish"] - step["ilc"] - step["link"]:0} s | {step["ilc"]:0} s | {step["link"]:0} s | {step["ilc.processor"] / step["ilc"]:0.0} | {step["ilc.memory.gb"]:0.0} GB |");
        line("");
        // Прямая по двум крайним размерам.
        var (small, large) = (sizes[0], sizes[^1]);
        var slope = (Whole(large.Step) - Whole(small.Step)) / (large.Lines - small.Lines);
        var lines300 = large.Lines + (CleanLimit - Whole(large.Step)) / slope;
        var projects300 = large.Projects + (lines300 - large.Lines) * (large.Projects - small.Projects) / (large.Lines - small.Lines);
        Claim(slope > 0, "время растёт с размером");
        line($"A straight line through the smallest and the largest size crosses {CleanLimit / 60:0} minutes at about {Math.Round(lines300 / 5000) * 5000:N0} lines in {Math.Round(projects300 / 5) * 5:0} projects. {(Whole(large.Step) <= CleanLimit ? "The stand-in is within the limit." : $"The stand-in itself needs {Whole(large.Step):0} s: it is over the limit by {Whole(large.Step) - CleanLimit:0} s, and the store does not change that.")}");
        line("");
        double[] all = [.. others, Whole(large.Step)];
        Claim(all.Max() - all.Min() > 60, "разброс полных сборок велик");
        line($"Both numbers are rough. The {all.Length} full stock builds of the stand-in on this page took from {all.Min():0} to {all.Max():0} s, and only this table starts each build with a new compiler server. So the stand-in is near the limit, not clearly on one side of it.");
        line("");
        line("What stands in the way at the largest size, longest first. The parts of ILC come from a second run of it with clocks inside; its object file was the same to the byte.");
        line("");
        line("| Part | Time |");
        line("|---|--:|");
        var step1 = large.Step;
        var parts = new (string Title, double Seconds)[]
        {
            ("ILC: write the object file", step1["phase.write"]),
            ("ILC: find the code that the program can reach", step1["phase.scan"]),
            ("ILC: machine code of the methods", step1["phase.compile.methods"]),
            ("ILC: walk the graph of what needs what, sort it", step1["phase.compile.mark"] + step1["phase.compile.sort"]),
            ("C# compiler, XAML, copying and the rest of MSBuild", step1["publish"] - step1["ilc"] - step1["link"]),
            ("link and split off debug data", step1["link"]),
            ("restore", step1["restore"]),
        };
        foreach (var (title, seconds) in parts.OrderByDescending(part => part.Seconds))
            line($"| {title} | {seconds:0} s |");
        line("");
        var cores = step1["ilc.processor"] / step1["ilc"];
        Claim(cores < 2.5, "ILC не занимает все ядра");
        line($"ILC uses {cores:0.0} cores of 4 on average.");
    }
}
