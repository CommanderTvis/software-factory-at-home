#!/usr/bin/env dotnet
// Строит docs/stock-cache.md по bench/results/stock-cache/. Замера не делает, при тех же данных даёт те же байты.
// Каждый вывод в тексте проверяется по данным: если они его не подтверждают, документ не пишется.
//
//   mise run bench:cache:report                # записать документ
//   mise run bench:cache:report -- --check     # сверить документ с данными
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs

using System.Globalization;
using System.Text;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
return Provenance.Run(() =>
{
    if (args is not ([] or ["--check"]))
        throw new Refusal("есть только параметр --check");
    var document = Path.Combine(Provenance.Root, "docs/stock-cache.md");
    var text = Report.Build(Path.Combine(Provenance.Root, "bench/results/stock-cache/stock-cache.tsv"));
    if (args is [])
    {
        Directory.CreateDirectory(Path.GetDirectoryName(document)!);
        File.WriteAllText(document, text);
    }
    else if (!File.Exists(document) || File.ReadAllText(document) != text)
    {
        throw new Refusal("docs/stock-cache.md не совпадает с данными, запустите mise run bench:cache:report");
    }
    Console.WriteLine($"docs/stock-cache.md: {(args is [] ? "записан" : "совпадает с данными")}");
});

internal static class Report
{
    private static readonly (string Step, string Title)[] Steps =
    [
        ("first-w1", "first worktree, first build, cache empty"),
        ("fresh-none", "second worktree, first build, no edit"),
        ("fresh-leaf-body", "clean rebuild of a worktree built before, with a new body edit in the leaf"),
        ("fresh-root-body", "clean rebuild of a worktree built before, with a new body edit in the root"),
        ("fresh-root-api", "clean rebuild of a worktree built before, with a new API edit in the root"),
        ("noop", "no-op"),
        ("new-leaf-body", "body edit in the leaf, new"),
        ("repeat-leaf-body", "the same edit in the second worktree"),
        ("new-root-body", "body edit in the root, new"),
        ("repeat-root-body", "the same edit in the second worktree"),
        ("new-root-api", "API edit in the root, new"),
        ("repeat-root-api", "the same edit in the second worktree"),
        ("new-undo", "undo of the API edit"),
        ("repeat-undo", "the same undo in the second worktree"),
    ];

    private static List<Dictionary<string, string>> _rows = [], _checks = [];

    private static List<Dictionary<string, string>> Read(string file)
    {
        var lines = File.ReadAllLines(file);
        var names = lines[0].Split('\t');
        return [.. lines.Skip(1).Select(line => names.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }

    private static double[] Values(string repo, string mode, string step, string column) =>
        [.. _rows.Where(r => r["repo"] == repo && r["mode"] == mode && r["step"] == step && r["logged"] == "0").Select(r => double.Parse(r[column])).Order()];

    private static double Median(double[] sorted) => (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;

    private static double Wall(string repo, string mode, string step) => Median(Values(repo, mode, step, "wall_s"));

    private static string Number(double value) => value >= 10 ? $"{value:F0}" : $"{value:F1}";

    private static string Spread(double[] sorted) => $"{Number(Median(sorted))} ({Number(sorted[0])}–{Number(sorted[^1])})";

    private static Dictionary<string, string> Logged(string repo, string mode, string step) =>
        _rows.Single(r => r["repo"] == repo && r["mode"] == mode && r["step"] == step && r["logged"] == "1");

    private static int Count(string repo, string mode, string step, string column) => int.Parse(Logged(repo, mode, step)[column]);

    private static string Hits(string repo, string mode, string step)
    {
        var (hits, misses) = (Count(repo, mode, step, "hits"), Count(repo, mode, step, "misses"));
        return hits + misses == 0 ? "nothing compiled" : $"{hits} of {hits + misses}";
    }

    private static (string Exit, string Result) Check(string repo, string mode, string check)
    {
        var row = _checks.Single(r => r["repo"] == repo && r["mode"] == mode && r["check"] == check);
        return (row["exit"], row["result"]);
    }

    /// <summary>Вывод, который держится на данных. Если после нового замера он неверен, текст надо переписать.</summary>
    private static void Claim(bool holds, string what)
    {
        if (!holds)
            throw new Refusal($"данные больше не подтверждают вывод: {what}");
    }

    public static string Build(string data)
    {
        var checks = data.Replace(".tsv", "-check.tsv");
        var passport = Provenance.Load(data, checks);
        (_rows, _checks) = (Read(data), Read(checks));
        string[] repos = [.. _rows.Select(r => r["repo"]).Distinct()];
        var session = passport["sessions"]!.AsArray()[^1]!;
        var text = new StringBuilder();
        void Line(string line = "") => text.Append(line).Append('\n');

        // Доля времени, которую кэш с PathMap снимает со стоковой сборки.
        double Saved(string repo, string step) => 1 - Wall(repo, "cache-pathmap", step) / Wall(repo, "default", step);
        string Percent(double share) => $"{100 * share:F0}%";
        string Change(double share) => (100 * share).ToString("+0;-0;0") + "%";
        string PerRepo(Func<string, string> value) => string.Join(", ", repos.Select(repo => $"{value(repo)} on {repo}"));

        foreach (var repo in repos)
        {
            foreach (var (step, _) in Steps.Where(s => s.Step.StartsWith("fresh-none") || s.Step.StartsWith("repeat-") && s.Step != "repeat-undo" || s.Step == "first-w1"))
                Claim(Count(repo, "cache", step, "hits") == 0, $"{repo} {step}: без PathMap между worktree попаданий нет");
            foreach (var mode in (string[])["cache", "cache-pathmap"])
            {
                foreach (var (step, _) in Steps)
                    Claim(Count(repo, mode, step, "hits") - Count(repo, mode, step, "restored") is var lost && (lost == 0 || repo == "quartz" && lost == 2), $"{repo} {mode} {step}: каждое попадание вернуло файл, кроме двух Quartz.Benchmark");
                foreach (var step in (string[])["new-leaf-body", "new-root-body", "new-root-api"])
                    Claim(Count(repo, mode, step, "hits") == 0, $"{repo} {mode} {step}: новая правка всегда промах");
                Claim(Check(repo, mode, "error-w1") == Check(repo, "default", "error-w1") && Check(repo, mode, "error-w2") == Check(repo, "default", "error-w2"), $"{repo} {mode}: ошибки те же");
                Claim(Check(repo, mode, "warning-w1") == Check(repo, "default", "warning-w1"), $"{repo} {mode}: первая сборка показывает предупреждение");
                Claim(Check(repo, mode, "editorconfig") is ("0", "nothing"), $"{repo} {mode}: строгость из .editorconfig потеряна");
            }
            Claim(Check(repo, "default", "editorconfig") is ("1", var strict) && strict.Contains("error CS0219"), $"{repo}: без кэша .editorconfig делает предупреждение ошибкой");
            // Предупреждение теряется только при попадании: у Quartz лист между worktree промахивается.
            Claim(Check(repo, "default", "warning-w2").Result.Contains("warning CS0219")
                && Check(repo, "cache-pathmap", "warning-w2").Result == "nothing" == (Count(repo, "cache-pathmap", "repeat-leaf-body", "hits") > 0), $"{repo}: предупреждение пропадает при попадании и только при нём");
        }

        Line("# The output cache inside the stock compiler");
        Line();
        Line("The compiler in SDK 10.0.404 and 11.0.100 can store finished outputs in a folder and copy them back when the same inputs come again. It is off by default: `ROSLYN_CACHE_PATH=<folder>` or the feature `use-global-cache` turns it on. "
            + "This page measures what it gives a second git worktree, because it is the strongest thing the stock tools offer against Software Factory at Home. This file is generated from the data; do not edit it.");
        Line();
        Line("## Conclusion");
        Line();
        Line($"- Without `PathMap` the cache does nothing between worktrees: the second worktree gets 0 hits, because the key contains source paths. It only helps when the same worktree compiles inputs it has compiled before: after an undo or in a clean rebuild.");
        Line($"- With `PathMap` it makes the first build of a second worktree shorter by {PerRepo(r => Percent(Saved(r, "fresh-none")))} ({PerRepo(r => $"{Hits(r, "cache-pathmap", "fresh-none")} compilations are hits")}). "
            + "If that worktree already has an edit of its own, the projects the edit reaches miss.");
        Line($"- A new edit never hits, and this is what agents do most. The cache changes these builds by {PerRepo(r => $"{Change(-Saved(r, "new-leaf-body"))} (leaf body), {Change(-Saved(r, "new-root-body"))} (root body) and {Change(-Saved(r, "new-root-api"))} (root API)")}, where plus means slower. Compare these with the spread below.");
        Line($"- An edit that another worktree has already built, for example after both take the same commit, is shorter by {PerRepo(r => $"{Percent(Saved(r, "repeat-root-api"))} for the root API edit")}.");
        // Случаи, где стоковый кэш сам снимает не меньше половины времени.
        double SavedBy(string repo, string mode, string step) => 1 - Wall(repo, mode, step) / Wall(repo, "default", step);
        var large = repos.SelectMany(repo => Steps.SelectMany(s => (((string, string)[])[("cache", "without `PathMap`"), ("cache-pathmap", "with `PathMap`")])
            .Where(m => SavedBy(repo, m.Item1, s.Step) >= 0.5).Select(m => (repo, s.Title, s.Step, Mode: m.Item2, Saved: SavedBy(repo, m.Item1, s.Step))))).ToList();
        if (large.Count > 0)
        {
            Line("- In these cases the stock cache alone removes half of the stock time or more, so it takes away most of what a faster compiler could gain there:");
            foreach (var group in large.GroupBy(c => (c.repo, c.Step)))
                Line($"  - {group.Key.repo}, {group.First().Title}{(group.Key.Step.StartsWith("repeat-") && group.Key.Step != "repeat-undo" ? $" ({(group.Key.Step.EndsWith("api") ? "API edit" : "body edit")} in the {(group.Key.Step.Contains("leaf") ? "leaf" : "root")})" : "")}: {string.Join(", ", group.Select(c => $"{Percent(c.Saved)} {c.Mode}"))}");
        }
        Line($"- It is not safe to use as it is. A hit drops warnings and ignores severities from `.editorconfig`, so a build that must fail passes. Details are below.");
        Line();
        Line("Software Factory at Home is not measured here: its worker does not build in the snapshot this was run on. The column \"cache + PathMap\" is the time it has to beat on a repeated build, and \"default\" the time on a new edit.");
        foreach (var repo in repos)
        {
            Line();
            Line($"## {repo}");
            Line();
            Line("Wall time in seconds, median and range. Hits: compilations taken from the cache out of all that reached the compiler.");
            Line();
            Line("| build | default | cache | cache + PathMap | hits, cache | hits, cache + PathMap | Software Factory at Home |");
            Line("|---|--:|--:|--:|--:|--:|--:|");
            foreach (var (step, title) in Steps)
                Line($"| {title} | {string.Join(" | ", ((string[])["default", "cache", "cache-pathmap"]).Select(mode => Spread(Values(repo, mode, step, "wall_s"))))} | {Hits(repo, "cache", step)} | {Hits(repo, "cache-pathmap", step)} | not measured |");
            Line();
            Line("CPU time of all processes in seconds and peak memory in MB, medians.");
            Line();
            Line("| build | CPU, default | CPU, cache | CPU, cache + PathMap | memory, default | memory, cache | memory, cache + PathMap |");
            Line("|---|--:|--:|--:|--:|--:|--:|");
            foreach (var (step, title) in Steps)
                Line($"| {title} | {string.Join(" | ", ((string[])["cpu_s", "mem_peak_mb"]).SelectMany(column => ((string[])["default", "cache", "cache-pathmap"]).Select(mode => Number(Median(Values(repo, mode, step, column))))))} |");
            Line();
            double Disk(string mode, string step) => Median(Values(repo, mode, step, "cache_mb"));
            Line($"Disk size of the cache with `PathMap`: {Number(Disk("cache-pathmap", "first-w1"))} MB after the first worktree, {Number(Disk("cache-pathmap", "fresh-none"))} MB after the second, {Number(Disk("cache-pathmap", "fresh-root-api"))} MB after all builds in the table. "
                + $"Without `PathMap`: {Number(Disk("cache", "first-w1"))}, {Number(Disk("cache", "fresh-none"))} and {Number(Disk("cache", "fresh-root-api"))} MB. Nothing is deleted automatically.");
            var missed = Logged(repo, "cache-pathmap", "fresh-none")["missed"];
            Line();
            Line(missed == "-" ? "With `PathMap` every compilation of the unedited second worktree is a hit."
                : $"With `PathMap` these assemblies of the unedited second worktree still miss: {string.Join(", ", missed.Split(';').Select(name => $"`{name}`"))}.");
        }
        Line();
        Line("## Is the result the same");
        Line();
        Line("| check | project | default | cache | cache + PathMap |");
        Line("|---|---|---|---|---|");
        foreach (var (check, title) in ((string, string)[])[("error-w1", "type error, first worktree"), ("error-w2", "the same error, second worktree"), ("warning-w1", "compiler warning, first worktree"),
            ("warning-w2", "the same warning, second worktree"), ("editorconfig", "`.editorconfig` then turns this warning into an error, first worktree")])
            foreach (var repo in repos)
            {
                string Cell(string mode) => Check(repo, mode, check) is var (exit, result) ? $"{(exit == "0" ? "passes" : "fails")}, {(result == "nothing" ? "**prints nothing**" : string.Join(' ', result.Split(' ').Take(2)))}" : "";
                Line($"| {title} | {repo} | {Cell("default")} | {Cell("cache")} | {Cell("cache-pathmap")} |");
            }
        Line();
        Line("Errors are the same because a failed compilation is never stored. Warnings are lost on every hit, because an entry holds only the output files, and a hit returns success without running analyzers. "
            + "The key holds the type of the `.editorconfig` options but not their values, so a changed severity does not cause a miss.");
        Line();
        Line("After every hit the harness compared the assembly in `obj` with the cache entry, and they were equal"
            + (repos.Contains("quartz") ? ", except for the two builds of `Quartz.Benchmark`: there `BenchmarkDotNet.Weaver` rewrites the assembly after the compiler, with or without the cache." : "."));
        Line();
        foreach (var repo in repos)
        {
            var parts = Check(repo, "cache-pathmap", "files").Result.Split("; ");
            Line($"- {repo}: compared with a compilation of the same worktree with the same `PathMap` but without the cache, {parts[0]} `.dll` and `.pdb` files are identical{(parts[1] == "" ? "." : $"; different: {string.Join(", ", parts[1].Split(' ').Select(n => $"`{n}`"))}.")}");
        }
        Line();
        if (repos.Contains("eshop"))
        {
            Claim(Logged("eshop", "cache-pathmap", "fresh-none")["missed"].Contains("eShop.AppHost.dll") && Check("eshop", "cache-pathmap", "files").Result.Contains("WebApp.dll"), "eshop: промахивается AppHost, отличается Razor");
            Line("Both kinds of difference in eShop come from absolute paths that `PathMap` does not reach. Aspire writes the project path into the generated sources of `eShop.AppHost`, so it misses, and so does everything that references it. "
                + "The Razor generator receives paths through options that are not in the key, so the restored Razor assemblies hit but their debug information points to the files of the first worktree.");
            Line();
        }
        if (repos.Contains("quartz"))
        {
            Claim(Logged("quartz", "cache-pathmap", "fresh-none")["missed"].Contains("Quartz.Tests.Unit.dll") && Check("quartz", "cache-pathmap", "files").Result.Contains("Quartz.Jobs.dll"), "quartz: промахиваются тесты, отличается Quartz.Jobs");
            Line("In Quartz the misses have the same reason: a generated file contains the path of the worktree, for example an `AssemblyMetadata` attribute with a folder in the test projects. "
                + "The different files are not caused by the cache: these assemblies are not reproducible, and two compilations of one worktree without the cache differ in the same files. This was checked by hand on the same commit, and the two assemblies looked at had the same size and differed only in about as many bytes as identifiers, checksums and the signature take; the rest is in the debug information.");
            Line();
        }
        Line("## How it was measured");
        Line();
        Line("Two worktrees of the same commit share one compiler server. Every session starts with clean worktrees, an empty cache and no servers, and runs the builds in this order: first build in both worktrees, no-op, then each edit in the first worktree and the same edit in the second, then three clean rebuilds of the second worktree, each with a new edit. In these rebuilds the hits come mostly from what this worktree has compiled before, so they also happen without `PathMap`. "
            + "Settings, edits, memory cap and memory metric are those of `bench/README.md`. `PathMap` maps the worktree to `/_/`, and Source Link is off in that mode, as in `eng/targets/CachingCompiler.props` of Roslyn. "
            + "Hits come from the server log of one extra session per mode; its times are not used, because the log itself costs time. The server writes this log without a lock and sometimes loses or repeats a line, so a count can be wrong by one.");
        Line();
        foreach (var repo in repos)
        {
            var spreads = Steps.SelectMany(s => ((string[])["default", "cache", "cache-pathmap"]).Select(mode => Values(repo, mode, s.Step, "wall_s"))).Select(v => v[^1] / v[0] - 1).Order().ToArray();
            Line($"- {repo}: SDK {session[$"sdk_{repo}"]}, {session["sources"]![repo]}, {Values(repo, "default", "noop", "wall_s").Length} timed sessions. The slowest run of a step is longer than the fastest by {Percent(Median(spreads))} in the median step and by {Percent(spreads[^1])} in the worst one.");
        }
        Line();
        Line($"Machine: {session["machine"]!["cpu"]}, {session["machine"]!["cores"]} cores, {session["machine"]!["memory_gb"]} GB, {session["machine"]!["system"]}. "
            + "On this machine a repeated run should land inside or near the ranges above; a difference between modes smaller than the range of a step is noise. Another machine changes all times, but the hit counts (give or take one line of the log) and the table of checks must stay the same: if they differ, that is a contradiction, not a spread.");
        Line();
        Line("```shell");
        Line($"{session["command"]}   # measure, needs Linux with cgroup v1 and root");
        Line("mise run bench:cache:report               # build this document from the data");
        Line("mise run bench:cache:report -- --check    # compare it with the data");
        Line("```");
        return text.ToString();
    }
}
