#!/usr/bin/env dotnet
// Собирает compat/RESULTS.md из данных с паспортом в compat/results. Все числа, и в тексте тоже, берутся из данных.
//   mise run compat:report               пересоздать документ
//   mise run compat:report -- --check    убедиться, что он соответствует данным, ничего не записывая
#:include ../scripts/lib/Host.cs
#:include ../scripts/lib/Options.cs
#:include src/Rows.cs

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

return Host.Script(() =>
{
    var options = new Options(args, "mise run compat:report -- [--check]", [], ["--check"]);
    const string path = "compat/RESULTS.md";
    var text = Page.Render();
    if (!options.Has("--check"))
        File.WriteAllText(Host.At(path), text);
    else if (!File.Exists(Host.At(path)) || File.ReadAllText(Host.At(path)) != text)
        throw new Refusal($"{path}: не соответствует данным, пересоздайте: mise run compat:report");
    Console.WriteLine(options.Has("--check") ? $"{path}: соответствует данным" : Host.At(path));
});

internal static class Page
{
    private static (Row[] Rows, JsonNode Session) Load(string name)
    {
        var file = Host.At($"compat/results/{name}.tsv");
        var passport = Provenance.Load(file);
        return (Row.Parse(File.ReadLines(file)), passport["sessions"]!.AsArray()[^1]!);
    }

    private static string Text(FormattableString text) => FormattableString.Invariant(text).ReplaceLineEndings("\n");

    private static string Count(double n) => n.ToString("#,0", CultureInfo.InvariantCulture);

    private static string Percent(double share) => (share * 100).ToString("+0.0;−0.0;0.0", CultureInfo.InvariantCulture) + "%";

    public static string Render()
    {
        var ((diff, session), (api, _), (depth, _), (suites, _), (perf, _), (planted, _)) = (Load("diff"), Load("api"), Load("depth"), Load("suites"), Load("perf"), Load("planted"));
        string[] sdks = [.. diff.Select(r => r["sdk"]).Distinct()];
        Row[] Of(string sdk) => [.. diff.Where(r => r["sdk"] == sdk)];
        // Причину различия называет человек, поэтому текст ниже верен, только пока различий нет.
        if (new[] { diff, api, depth, suites, planted }.SelectMany(rows => rows).Count(r => r["ok"] == "0") is > 0 and var wrong)
            throw new Refusal($"в данных {wrong} различий, документ утверждает обратное");
        if (depth.Any(r => r["variant"] is "clean" && r["end"] != "stack overflow" && r["shape"] != "calls"))
            throw new Refusal("пределы вложенности изменились, перепишите текст");

        var text = new StringBuilder();
        var machine = session["machine"]!;
        var comparable = diff.Count(r => r["verdict"] != "unstable");
        var tests = suites.Sum(r => r.Number("tests"));
        text.Append(Text($"""
            # Compatibility check results

            Built by `mise run compat:report` from `compat/results/`, do not edit. Measured by `mise run compat`, finished on {((string)session["date"]!)[..10]}, on {(string)machine["system"]!} ({(int)machine["cores"]!} cores, {(double)machine["memory_gb"]!:0} GB) for SDKs {string.Join(" and ", sdks)}. [README.md](README.md) explains the check.

            All four patches were on. They changed the result of none of the {Count(comparable)} comparable compilations and of none of the {Count(tests)} Roslyn tests. One difference from the stock compiler is real, and it comes from the build, not from the patches: our DLLs contain no precompiled machine code (ReadyToRun). Because of that a separate `csc` process starts more slowly and crashes on deeply nested expressions that the stock one compiles.

            ## Command lines of real projects

            Each run is one `csc` command line executed by the stock compiler, by the patched one (`patched`) and by the patched one with `CheckTrace` recording on (`traced`). A run is identical only if both match the stock compiler.


            """));
        Table(text, ["", .. sdks],
        [
            Line("runs", rows => rows.Length), Line("projects", rows => rows.Select(r => r["project"]).Distinct().Count()),
            Line("unedited", rows => rows.Count(r => r["edit"] == "none")), Line("with random edits", rows => rows.Count(r => r["edit"] != "none")),
            Line("compiled successfully", rows => rows.Count(r => r["exit"] == "0")), Line("with errors", rows => rows.Count(r => r["exit"] != "0")),
            Line("identical to the byte", Verdict("same")), Line("identical except for the order of output lines", Verdict("order")),
            Line("different", Verdict("diff")), Line("the stock `csc` does not repeat itself", Verdict("unstable")),
            Line("runs where only suppressors are left of the analyzers (patch 0004)", Covers("only suppressors")), Line("runs that write the default manifest (patch 0003)", Covers("default manifest")),
        ]);
        text.Append(Text($"""

            If the runs are treated as independent, the share of differing runs is at most {300.0 / comparable:0.0}% with 95% confidence. They are not fully independent: the edits are applied to the same commands, and many commands are one project built for several platforms.

            The order of output lines is random in the stock `csc` too, because it checks method bodies in parallel.

            Runs where the stock `csc` gives different results for the same inputs in new processes prove nothing and are not counted as matching. They come from these projects:


            """));
        Table(text, ["project", .. sdks, "why"], diff.Where(r => r["verdict"] == "unstable").GroupBy(r => r["project"]).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (string[])[g.Key, .. sdks.Select(sdk => Of(sdk).All(r => r["project"] != g.Key) ? "not in the set" : Count(g.Count(r => r["sdk"] == sdk))), Why(g.Key)]), sdks.Length + 1);
        text.Append(Text($"""

            ## Planted bugs

            To see that the check can find something, two bugs were planted in the patches, each in its own copy. The runs go from the last one, which has edits, until the first difference.


            """));
        Table(text, ["bug", "SDK", "found on run", "project", "edit", "what differed"], planted.Select(r => (string[])
        [
            r["bug"] switch
            {
                "unchecked-usings" => "0002 skips the check of `using` directives when there is no overlay",
                "windows-manifest" => "0003 writes the default manifest with the line endings of Windows",
                var other => throw new Refusal($"нет описания ошибки {other}"),
            },
            r["sdk"], r["runs"], r["project"], r["edit"], r["detail"].Split(": ", 2)[1],
        ]), 1, 3, 4, 5);
        text.Append(Text($"""

            ## Roslyn tests

            The same tests were built in Debug from Roslyn sources without and with the patches. The outcome of every test is compared.


            """));
        Table(text, ["suite", .. sdks.SelectMany(sdk => new[] { $"{sdk}: tests", "failed in both", "skipped", "differences" })],
            suites.Select(r => r["suite"]).Distinct().Select(suite => (string[])[suite, .. Suite(rows => rows.Where(r => r["suite"] == suite))])
                .Append(["all", .. Suite(rows => rows)]));
        text.Append(Text($"""

            The WinRT suite needs .NET Framework and does not run on Linux. `CheckTrace` is off in these tests.

            ## Public API

            Assembly name, version and key, references, public API and resources are the same for both SDKs. The differences are:

            - the patches add internal members, {string.Join(" and ", sdks.Select(sdk => $"{Added(sdk)} for {sdk}"))}, among them `CheckTrace` and `SymbolOverlay`;
            - the build does not set `AssemblyCopyright`, `NeutralResourcesLanguage` and `RepositoryUrl`, and writes another `AssemblyCompany` and another key in `InternalsVisibleTo` for `DynamicProxyGenAssembly2`;
            - the code is IL only, without ReadyToRun.

            ## Nesting limit

            The depth up to which a separate `csc` process still compiles. `clean` is our build without the patches. `stock, IL only` is the stock compiler told to ignore its precompiled machine code: it crashes at about the same depth as our build, so the missing machine code is the cause.


            """));
        foreach (var sdk in sdks)
        {
            Table(text, [sdk, "stock", "stock, IL only", "clean", "patched"], depth.Where(r => r["sdk"] == sdk).GroupBy(r => r["shape"])
                .Select(g => (string[])[g.Key, .. g.Select(r => r["end"] == "" ? "≥" + r["depth"] : r["end"] == "CS8078" ? $"{r["depth"]}, CS8078" : r["depth"])]));
            text.Append('\n');
        }
        // Слова ниже о шуме верны, только пока это так.
        if (perf.GroupBy(r => (r["sdk"], r["project"], r["mode"])).Any(g =>
        {
            double[] Times(string variant) => [.. g.Where(r => r["variant"] == variant).Select(r => r.Number("seconds"))];
            return new[] { "patched", "traced" }.Any(v => Row.Median(Times(v)) < Times("clean").Min() || Row.Median(Times(v)) > Times("clean").Max());
        }))
            throw new Refusal("цена патчей вышла за разброс, перепишите текст");
        text.Append(Text($"""
            Beyond a number without CS8078 or ≥ the process crashes with a stack overflow.

            ## Cost

            Medians of {perf.Select(r => r["round"]).Distinct().Count()} compilations, with the lowest and highest in brackets. `clean` is our build without the patches, so the last two columns are the cost of the patches themselves, without and with `CheckTrace` recording. Every median time of the patched build lies within the range of `clean`, and the signs vary: the differences are noise, and a cost of a few percent would not be visible here. A separate process is a cold start of `csc`; a warm server is a `VBCSCompiler` that has already compiled the project eight times.


            """));
        Cost("process", "Separate process, s", "seconds", "0.00");
        Cost("process", "Separate process, CPU s", "cpu_s", "0.00");
        Cost("server", "Warm server, s", "seconds", "0.000");
        Cost("process", "Separate process, peak memory, MB", "peak_mb", "0");
        Cost("server", "Server, peak memory, MB", "peak_mb", "0");
        text.Append(Text($"""
            The last table shows one server per variant and project, so it has no range: the peak only grows.

            ## What the check does not prove

            - The incremental mode of the worker, which uses `CheckTrace` and `SymbolOverlay`, was not run: here every compilation is complete and without an overlay. The [fuzzer](../fuzz) covers that mode.
            - macOS and Windows were not checked. Patch 0003 changes the manifest only on Windows, so its effect was not seen here.
            - Some projects build only in part on Linux. Only the commands that ran are in the set.
            - Third-party analyzers ran in every fourth run and in the `analyzers` project; generators and suppressors ran in all of them.
            - Every run has `/deterministic+` added. `/reportanalyzer`, which prints timings, is removed.

            """));
        return text.ToString();

        // Причины найдены вручную по сохранённым выводам двух запусков, поэтому о новом проекте документ не выдумывает.
        static string Why(string project) => project switch
        {
            "YamlDotNet" => "its own source generator puts random GUIDs into names",
            "jint" or "scriban" or "serilog" or "MessagePack" => "the PolySharp generator emits its files in a random order",
            "orleans" => "the logging generator of Microsoft.Extensions orders classes at random",
            "quartznet" => "the logging generator, and PolySharp in `Quartz.Analyzers`",
            _ => throw new Refusal($"не установлено, почему {project} компилируется каждый раз по-разному"),
        };

        string[] Line(string title, Func<Row[], int> value) => [title, .. sdks.Select(sdk => Count(value(Of(sdk))))];
        Func<Row[], int> Verdict(string verdict) => rows => rows.Count(r => r["verdict"] == verdict);
        Func<Row[], int> Covers(string what) => rows => rows.Count(r => r["covers"].Contains(what));
        IEnumerable<string> Suite(Func<IEnumerable<Row>, IEnumerable<Row>> filter) => sdks.SelectMany(sdk =>
        {
            var rows = filter(suites.Where(r => r["sdk"] == sdk)).ToArray();
            return new[] { Count(rows.Sum(r => r.Number("tests"))), Count(rows.Sum(r => r.Number("failed"))), Count(rows.Sum(r => r.Number("skipped"))), Count(rows.Count(r => r["ok"] == "0")) };
        });
        // Строки об атрибутах и класс ресурсов, который сборка пишет сама, к патчам не относятся.
        string Added(string sdk) => Count(api.Count(r => r["sdk"] == sdk && r["section"] == "internal API" && r["change"] == "added" && !r["text"].Contains("Attribute(") && !r["text"].Contains("Resources")));

        void Cost(string mode, string title, string column, string format)
        {
            string[] variants = ["stock", "clean", "patched", "traced"];
            Table(text, [title, .. variants, "patched to clean", "traced to clean"], perf.Where(r => r["mode"] == mode).GroupBy(r => $"{r["project"].Split(' ')[0]}, {r["files"]} files, {r["sdk"]}").Select(g =>
            {
                double[] Values(string variant) => [.. g.Where(r => r["variant"] == variant).Select(r => r.Number(column))];
                string N(double value) => value.ToString(format, CultureInfo.InvariantCulture);
                double Peak(string variant) => mode == "server" && column == "peak_mb" ? Values(variant).Max() : Row.Median(Values(variant));
                string Cell(string variant) => mode == "server" && column == "peak_mb" ? N(Peak(variant)) : $"{N(Peak(variant))} ({N(Values(variant).Min())}–{N(Values(variant).Max())})";
                return (string[])[g.Key, .. variants.Select(Cell), Percent(Peak("patched") / Peak("clean") - 1), Percent(Peak("traced") / Peak("clean") - 1)];
            }));
            text.Append('\n');
        }
    }

    private static void Table(StringBuilder text, string[] header, IEnumerable<string[]> rows, params int[] words)
    {
        text.Append("| ").AppendJoin(" | ", header).Append(" |\n|---|").Append(string.Concat(Enumerable.Range(1, header.Length - 1).Select(i => words.Contains(i) ? "---|" : "---:|"))).Append('\n');
        foreach (var row in rows)
            text.Append("| ").AppendJoin(" | ", row.Select(cell => cell.Replace("|", "\\|"))).Append(" |\n");
    }
}
