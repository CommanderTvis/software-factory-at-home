#!/usr/bin/env dotnet
// Собирает docs/typescript.md и typescript/results.md из результатов замера с паспортом. Все числа, и в тексте тоже, берутся из данных.
//
//   mise run typescript:report               пересоздать оба документа
//   mise run typescript:report -- --check    убедиться, что они соответствуют данным, ничего не записывая
//   --results ПАПКА --out ПАПКА              другие данные и другое место
#:property PublishAot=false
#:include lib/Data.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

return Host.Script(() =>
{
    var options = new Options(args, "mise run typescript:report -- [--check]", ["--results", "--out"], ["--check"]);
    var results = options["--results"] ?? Host.At("typescript/results");
    var subjects = JsonNode.Parse(File.ReadAllText(Host.At("typescript/subjects.json")))!.AsObject();
    Project[] projects = [.. subjects.Select(s => new Project(s.Key, s.Value!, results))];
    foreach (var (path, text) in new[] { ("docs/typescript.md", Page.Render(projects, results)), ("typescript/results.md", Details.Render(projects)) })
    {
        var target = options["--out"] is { } folder ? Path.Combine(folder, Path.GetFileName(path)) : Host.At(path);
        if (!options.Has("--check"))
            File.WriteAllText(target, text);
        else if (!File.Exists(target) || File.ReadAllText(target) != text)
            throw new Refusal($"{path}: не соответствует данным, пересоздайте: mise run typescript:report");
        Console.WriteLine(options.Has("--check") ? $"{path}: соответствует данным" : target);
    }
});

internal static class Text
{
    public static readonly (string Tool, string Name)[] Tools = [("ts7", "TypeScript 7"), ("tsrs", "tsrs"), ("tsrs-fast", "tsrs --fast"), ("bun", "bun check"), ("ts6", "TypeScript 6")];
    public static readonly string[] Current = ["ts7", "tsrs", "tsrs-fast", "bun"];

    public static string Tool(string tool) => Tools.First(t => t.Tool == tool).Name;

    public static string Project(Project p) => p.Name switch { "hono" => "Hono", "typeorm" => "TypeORM", "vscode" => "VS Code", _ => p.Name };

    public static string Seconds(double s) => $"{s.ToString(s < 0.995 ? "0.00" : s < 9.95 ? "0.0" : "0", CultureInfo.InvariantCulture)} s";

    /// <summary>До 1 ГБ в мегабайтах, дальше в гигабайтах.</summary>
    public static string Memory(double mb) => mb < 1023.5 ? $"{mb:0} MB" : mb < 9.95 * 1024 ? $"{mb / 1024:0.0} GB" : $"{mb / 1024:0} GB";

    public static string Count(double n) => n.ToString("#,0", CultureInfo.InvariantCulture);

    /// <summary>Строки с округлением до двух-трёх значащих цифр.</summary>
    public static string Lines(double n) => n >= 1e6 ? $"{n / 1e6:0.0} million" : Count(Math.Round(n / 1000) * 1000);

    public static string Spread(Spread? s, Func<double, string> format) => s is null ? "" : $"{format(s.Median)} ({format(s.Min)}–{format(s.Max)})";

    public static void Row(StringBuilder text, params string[] cells) => text.Append("| ").AppendJoin(" | ", cells).Append(" |\n");

    public static void Header(StringBuilder text, params string[] cells)
    {
        Row(text, cells);
        text.Append('|').Append(string.Concat(Enumerable.Repeat("---|", cells.Length))).Append('\n');
    }
}

internal static class Details
{
    public static string Render(Project[] projects)
    {
        var text = new StringBuilder("""
            # TypeScript: every measured row

            Built by `mise run typescript:report` from `typescript/results/`, do not edit. Medians, the fastest and the slowest run in brackets. Memory is the peak of the whole process tree: RSS, and PSS for the pair, where a page shared by both processes counts once. What the cases mean is explained in [README.md](README.md), the conclusions are in [docs/typescript.md](../docs/typescript.md).


            """.ReplaceLineEndings("\n"));
        foreach (var p in projects)
        {
            text.Append($"## {Text.Project(p)}\n\n[{p.Source.Replace("https://github.com/", "").Replace("/tree/", " ")}]({p.Source}): {Text.Count(p.Files)} files, {Text.Count(p.Lines)} lines of its own, {Text.Count(p.PackageLines)} lines of declarations from packages. Errors reported by TypeScript 7: {p.ErrorCount}, after the breaking edit {p.BreakingErrors}.\n\n");
            Text.Header(text, "Tool", "Case", "Runs", "Time", "CPU time", "Peak memory", "Errors");
            foreach (var (tool, name) in Text.Tools)
                foreach (var one in p.Cases)
                    if (p.Check(tool, one, "seconds") is { } seconds)
                        Text.Row(text, name, one, $"{seconds.Count}", Text.Spread(seconds, Text.Seconds), Text.Spread(p.Check(tool, one, "cpu_s"), Text.Seconds),
                            Text.Spread(p.Check(tool, one, one == "pair" ? "peak_pss_mb" : "peak_rss_mb"), Text.Memory), p.Mismatches(tool).Contains(one) ? "differ" : "same");
                    else if (p.Failure(tool, one) is { } failure)
                        Text.Row(text, name, one, "0", failure switch { "oom" => "did not fit in the 14 GB limit", "heap" => "did not fit in a 12 GB heap", _ => failure }, "", "", "");
            text.Append('\n');
            Text.Header(text, "Tool", "Stays in memory", "Ready after", "Peak memory", $"Kept after 5 s", "Kept after 20 s", "of it private", "First edit", "Next edit", "Cores when idle");
            foreach (var (tool, name) in Text.Tools)
                foreach (var mode in new[] { "watch", "lsp", "tsserver" })
                    if (p.Kept(tool, mode, "ready_s") is { } ready)
                        Text.Row(text, name, mode, Text.Spread(ready, Text.Seconds), Text.Spread(p.Kept(tool, mode, "peak_rss_mb"), Text.Memory),
                            Text.Spread(p.Kept(tool, mode, "kept_rss_mb"), Text.Memory), Text.Spread(p.Kept(tool, mode, "rested_rss_mb"), Text.Memory), Text.Memory(p.Kept(tool, mode, "rested_own_mb")!.Median),
                            Text.Spread(p.Kept(tool, mode, "edit_s"), Text.Seconds), Text.Spread(p.Kept(tool, mode, "edit_again_s"), Text.Seconds), $"{p.Kept(tool, mode, "idle_cores")!.Median:0.00}");
            text.Append('\n');
            if (p.Differences.Any())
            {
                text.Append("Errors that differ from TypeScript 7 in a check from scratch:\n\n");
                foreach (var (tool, kind, error) in p.Differences)
                    text.Append($"- {Text.Tool(tool)}, {kind}: `{error}`\n");
                text.Append('\n');
            }
        }
        return text.ToString().TrimEnd('\n') + "\n";
    }
}

internal static class Page
{
    /// <summary>Фраза документа держится на данных: если новый замер её не подтверждает, документ не собирается.</summary>
    private static void Holds(bool fact, string claim)
    {
        if (!fact)
            throw new Refusal($"данные больше не подтверждают фразу «{claim}», перепишите её в typescript/report.cs");
    }

    private static string Cell(Project p, string tool, string name) =>
        p.Check(tool, name, "seconds") is { } seconds ? $"{Text.Seconds(seconds.Median)}, {Text.Memory(p.Check(tool, name, "peak_rss_mb")!.Median)}" : "";

    /// <summary>30 копий режима, который остаётся в памяти: своя память каждой и один раз файлы программы.</summary>
    private static double Thirty(Project p, string tool, string mode) => 30 * p.Kept(tool, mode, "rested_own_mb")!.Median + p.Kept(tool, mode, "rested_files_mb")!.Median;

    public static string Render(Project[] projects, string results)
    {
        var (small, medium, large) = (projects.Single(p => p.Size == "small"), projects.Single(p => p.Size == "medium"), projects.Single(p => p.Size == "large"));
        var best = projects.ToDictionary(p => p, p => p.Best(Text.Current));
        var csharp = CSharp(results);
        var text = new StringBuilder();
        void Say(string paragraph) => text.Append(paragraph.ReplaceLineEndings("\n")).Append("\n\n");
        void Table(string[] header, IEnumerable<string[]> rows)
        {
            Text.Header(text, header);
            foreach (var row in rows)
                Text.Row(text, row);
            text.Append('\n');
        }

        Holds(small.Verdict("ts7") == "little" && medium.Verdict("ts7") == "little", "для малого и среднего проекта мало");
        Holds(large.Verdict("ts7") == "a lot" && large.Verdict(best[large]) == "a lot", "для большого много у любого инструмента");
        Holds(projects.All(p => Text.Current.All(p.Counts)), "все новые инструменты дают те же ошибки");
        Holds(projects.All(p => p.MostLeft == 0), "после команды ничего не остаётся");
        Holds(large.Failure("ts7", "pair") == "oom" && large.Failure("ts6", "scratch") == "heap", "пара TypeScript 7 и TypeScript 6 не помещаются");

        Say("# TypeScript with 30 worktrees: is there anything left to win?");
        Say($"**Up to about {Text.Lines(medium.Lines)} lines, no: with TypeScript 7 one check takes under a second and {Text.Memory(Math.Max(small.One("ts7"), medium.One("ts7")))}, and 30 worktrees, each checked once in 5 minutes, need {Text.Memory(Math.Max(small.Average("ts7"), medium.Average("ts7")))} on average. For a project the size of VS Code, {Text.Lines(large.Lines)} lines, it is not little: one check takes {Text.Memory(large.One("ts7"))} and {Text.Seconds(large.Seconds("ts7"))}, and two at once did not fit in 14 GB.**");
        Holds(small.Seconds("ts7") < 1 && medium.Seconds("ts7") < 1, "меньше секунды");
        Say("A type checker reads the whole project and reports type errors without producing any output files. An agent runs it after its edits. Thirty agents in thirty git worktrees, which are almost identical copies of one project, each run their own.");

        Table(["Project", "Checker", "One check", "Peak memory", "30 worktrees, average", "4 at once", "8 at once", "By our threshold"],
            projects.SelectMany(p => new[] { "ts7", best[p] }.Distinct().Select(tool => new[]
            {
                $"{Text.Project(p)}, {Text.Lines(p.Lines)} lines", Text.Tool(tool), Text.Seconds(p.Seconds(tool)), Text.Memory(p.One(tool)), Text.Memory(p.Average(tool)), Text.Memory(p.At(tool, 4)), Text.Memory(p.At(tool, 8)),
                p.Verdict(tool) switch { "little" => "little", "a lot" => "a lot to save", _ => "in between" },
            })));
        Say($"The second row of a project is the checker that does best there by the same threshold. The time and the peak are measured, the rest is calculated. The average assumes that each worktree is checked once in 5 minutes: `30 x peak x seconds / 300`. [The threshold](../typescript/threshold.md) was committed before the first measurement: \"little\" is under 1 GB on average, under 5 s per check and under 4 GB for four checks at once; \"a lot to save\" means that eight at once do not fit in 16 GB with 4 GB left for the system, or that a check after a small edit takes 5 s or more.");
        var (eight, limit) = (large.At("bun", 8), 12 * 1024);
        Holds(best[large] == "bun" && large.Edited("bun") < 5 && eight / limit is > 1 and < 1.02, "bun на VS Code у самой границы");
        Say($"`bun check` on VS Code is right at the border of \"a lot\": eight checks need {Text.Count(eight)} MB against a limit of {Text.Count(limit)} MB, which is less than the spread of the measurement. It is not little by any of the three conditions.");
        Holds(large.Average("bun") > 1024 && large.Seconds("bun") > 5 && large.At("bun", 4) > 4096, "bun на VS Code не «мало» по всем трём условиям");

        // Где между средним и большим проектом TypeScript 7 перестаёт быть «мало»: прямая между двумя точками.
        double Crossing(Func<Project, double> value, double limit) => medium.Lines + (large.Lines - medium.Lines) * (limit - value(medium)) / (value(large) - value(medium));
        var crossing = Math.Min(Crossing(p => p.At("ts7", 4), 4096), Crossing(p => p.Seconds("ts7"), 5));
        Say("## What this means for us");
        Say($"There is no point in our doing TypeScript for projects like the first two. A straight line between TypeORM and VS Code puts the end of \"little\" for TypeScript 7 at roughly {Text.Lines(crossing)} lines. That is an estimate from two points; nothing in between was measured.");
        Holds(large.Check("bun", "incremental-body", "seconds")!.Median < 1 && large.Check("bun", "incremental-type", "seconds")!.Median > 1, "у bun правка тела дешёвая, а правка типа нет");
        Say($"For very large projects sharing would save a lot compared with TypeScript 7. But much of that can be had today without us, by changing the checker: `bun check --incremental` rechecks VS Code after an edit inside a function in {Text.Seconds(large.Check("bun", "incremental-body", "seconds")!.Median)} with {Text.Memory(large.Check("bun", "incremental-body", "peak_rss_mb")!.Median)}, and a new worktree can start from a copy of the first one's state file ({Cell(large, "bun", "incremental-copied")}). What stays expensive even there is a change of a widely used type: {Cell(large, "bun", "incremental-type")}, or {Cell(large, "bun", "incremental-breaking")} when it breaks many files. Watchers and language servers cost far more, see below.");

        Say("## After an edit");
        Say($"With `--incremental` a checker saves its results to a file and next time rechecks only what the edit can affect. VS Code, time and peak memory:");
        Table(["Checker", "Without saved state", "First edit in a function", "Next edit there", "New member in a widely used type", "Second worktree with a copied state file"],
            Text.Current.Select(tool => new[] { Text.Tool(tool), Cell(large, tool, "body"), Cell(large, tool, "incremental-body"), Cell(large, tool, "incremental-body-again"), Cell(large, tool, "incremental-type"), Cell(large, tool, "incremental-copied") }));
        var slowest = new[] { small, medium }.Max(p => Text.Current.Max(tool => new[] { "body", "type", "incremental-body", "incremental-type" }.Max(name => p.Check(tool, name, "seconds")!.Median)));
        var bodyFirst = large.Check("ts7", "incremental-body", "seconds")!.Median;
        Holds(bodyFirst > large.Check("ts7", "body", "seconds")!.Median * 0.9 && large.Check("tsrs", "incremental-body", "seconds")!.Median > large.Check("tsrs", "body", "seconds")!.Median * 0.9, "первая правка у TypeScript 7 и tsrs не дешевле полной проверки");
        Say($"In the two smaller projects no edit takes longer than {Text.Seconds(slowest)} with any of these checkers. With TypeScript 7 and tsrs the first edit after a fresh state file costs as much as a full check, the next ones are cheaper.");
        var again = Text.Current.Select(tool => large.Check(tool, "second", "seconds")!.Median / large.Seconds(tool)).ToArray();
        Holds(again.All(x => x is > 0.85 and < 1.15), "второй worktree стоит столько же");
        Say($"Nothing is reused between worktrees by itself: a check of the second worktree right after the first takes the same time and memory. A copied state file does carry over with all of these checkers, but only if someone copies it.");

        Say("## Many checks at once");
        var pairs = projects.SelectMany(p => Text.Current.Where(tool => p.Check(tool, "pair", "peak_pss_mb") is not null).Select(tool => p.Check(tool, "pair", "peak_pss_mb")!.Median / 2 / p.One(tool))).ToArray();
        var waits = projects.SelectMany(p => Text.Current.Where(tool => p.Check(tool, "pair", "seconds") is not null).Select(tool => p.Check(tool, "pair", "seconds")!.Median / p.Last(tool, 2, 4))).ToArray();
        Holds(pairs.All(x => x is > 0.8 and < 1.1), "умножать можно");
        Say($"Multiplying is right: two checks at the same moment took {pairs.Min() * 100:0}–{pairs.Max() * 100:0}% of twice the memory of one. They share only the program file, and their peaks do not always coincide. Everything in this table is calculated from one check and the pair.");
        Table(["Project", "Checker", "30 at once", "Fit in 16 GB", "Fit in 24 GB", "Last of 8 done, 8 cores", "14 cores", "Last of 30 done, 8 cores", "14 cores"],
            new[] { (medium, "ts7"), (medium, best[medium]) }.Concat(Text.Current.Select(tool => (large, tool))).Distinct().Select(x => new[]
            {
                Text.Project(x.Item1), Text.Tool(x.Item2), Text.Memory(x.Item1.At(x.Item2, 30)), $"{x.Item1.Fit(x.Item2, 16)}", $"{x.Item1.Fit(x.Item2, 24)}",
                Text.Seconds(x.Item1.Last(x.Item2, 8, 8)), Text.Seconds(x.Item1.Last(x.Item2, 8, 14)), Text.Seconds(x.Item1.Last(x.Item2, 30, 8)), Text.Seconds(x.Item1.Last(x.Item2, 30, 14)),
            }));
        Say($"\"Fit\" leaves 4 GB to the system and the agents. For TypeScript 7 on VS Code there is no measured pair, so its memory is simply multiplied. The wait is an estimate: checks times processor seconds, divided by the cores, and never less than one check alone. It ignores memory limits and assumes that a laptop core is as fast as ours. Real pairs on our 4 cores took from {(1 - waits.Min()) * 100:0}% less to {(waits.Max() - 1) * 100:0}% more than the formula says, so with many checks expect longer waits.");
        Say($"Fewer threads save little memory and cost much time: with one checker thread TypeScript 7 takes {Cell(large, "ts7", "checkers1")} on VS Code instead of {Cell(large, "ts7", "scratch")}.");

        Say("## What stays in memory");
        Say($"After a one-shot command nothing: no process is left. A watcher (`--watch`) and a language server stay. A language server loads the project but checks only the files that are open, so it does not answer \"does the project still compile\". Bun's checker has neither mode. Memory of one is measured after 20 s without work, 30 are calculated:");
        string[] Stay(Project p, string tool)
        {
            string One(string mode) => $"{Text.Memory(p.Kept(tool, mode, "rested_rss_mb")!.Median)}";
            return [Text.Project(p), Text.Tool(tool), One("watch"), Text.Memory(Thirty(p, tool, "watch")), One("lsp"), Text.Memory(Thirty(p, tool, "lsp"))];
        }
        Table(["Project", "Checker", "Watcher", "30 watchers", "Language server", "30 language servers"], projects.SelectMany(p => new[] { "ts7", "tsrs" }.Select(tool => Stay(p, tool))));
        Holds(projects.All(p => new[] { "ts7", "tsrs" }.All(tool => Thirty(p, tool, "watch") > 1024 && Thirty(p, tool, "lsp") > 1024)), "30 серверов нигде не мало");
        Say("Thirty of either are above our 1 GB limit in every project, even the small one. Agents should run the one-shot command.");

        Say("## Next to C#");
        Table(["What", "Time", "Memory", "Time per 100,000 lines", "Memory per 100,000 lines"], csharp.Rows.Concat(projects.Select(p => new[]
        {
            $"TypeScript 7, {Text.Project(p)}", Text.Seconds(p.Seconds("ts7")), Text.Memory(p.One("ts7")), Text.Seconds(p.Seconds("ts7") / p.Lines * 1e5), Text.Memory(p.One("ts7") / p.Lines * 1e5),
        })));
        Say($"The C# rows come from [profiling/results/areas/roslyn-body.summary.tsv](../profiling/results/areas/roslyn-body.summary.tsv): the C# compiler project, {Text.Lines(csharp.Lines)} lines, errors only, on a 4-core cloud machine of the same kind, but in another run and maybe on another processor (see its passport). They are not like for like: other projects, another language, and memory taken from the cgroup instead of the process. The last C# row is the memory of the daemon with both worktrees, and the time of the second one only. For 30 worktrees of Quartz.NET the worker of Software Factory at Home held {csharp.Thirty} of live heap ([reuse.md](reuse.md)).");

        Say("## How it was measured");
        var session = small.Passport["sessions"]!.AsArray()[^1]!;
        var machine = session["machine"]!;
        var runs = projects.Min(p => p.Check("ts7", "scratch", "seconds")!.Count);
        Holds(runs >= 5, "не меньше пяти запусков");
        Say($"{machine["cpu"]}, {machine["cores"]} cores, {machine["memory_gb"]} GB, {machine["system"]}, with a 14 GB limit for the checkers. {runs} runs per row, medians here, the spread is in [results.md](../typescript/results.md). Memory of one check is the kernel's peak RSS; for the pair it is PSS, where shared pages count once. The disk cache is warm. The projects were chosen [by a rule fixed beforehand](../typescript/threshold.md): {string.Join(", ", projects.Select(p => $"[{Text.Project(p)}]({p.Source})"))}.");
        Say($"TypeScript 7.1.2 is Microsoft's compiler in Go. [tsrs](https://github.com/oxc-project/tsrs) 7.1.0 is a port of it to Rust; `--fast` is its own preset that its README recommends. `bun check` in Bun 1.5.0 is also a port of the Go compiler, made by the Bun team and built into Bun ([its license file](https://github.com/oven-sh/bun/blob/bun-v1.5.0/LICENSE.md) says so); it does not run or contain tsc or tsrs.");
        var old = medium.Counts("ts6") ? medium : null;
        Say($"All of them reported the same errors as TypeScript 7 in every project, also after an edit that breaks other files ({string.Join(", ", projects.Select(p => $"{p.BreakingErrors} errors in {Text.Project(p)}"))}){Incremental(projects)}. TypeScript 6, the last version in JavaScript, is what people had before: {Cell(small, "ts6", "scratch")} for Hono, {Cell(medium, "ts6", "scratch")} for TypeORM, and VS Code did not fit in a 12 GB heap. {(small.Counts("ts6") ? "" : $"It does not count for Hono, where it misses the {small.ErrorCount} errors that version 7 reports.")}".TrimEnd());
        Say("To repeat: `mise run typescript:measure`, then `mise run typescript:report`. Details are in [typescript/README.md](../typescript/README.md).");

        Say("## What it does not show");
        Say("Three projects are three points, and the time depends on how a project uses types, not only on its lines. Each is checked as one program; repositories split into many `tsconfig.json` files were not measured. Nothing was measured on a Mac. How often agents really check is assumed. More than two checks at once were never run. The edits are artificial: one body, one interface.");
        return text.ToString().TrimEnd('\n') + "\n";
    }

    /// <summary>Где --incremental разошёлся с полной проверкой TypeScript 7.</summary>
    private static string Incremental(Project[] projects)
    {
        string[] different = [.. projects.SelectMany(p => Text.Current.Select(tool => (p, tool, cases: p.Mismatches(tool))).Where(x => x.cases.Length > 0).Select(x => $"{Text.Tool(x.tool)} on {Text.Project(x.p)} ({string.Join(", ", x.cases)})"))];
        return different.Length == 0 ? ", with `--incremental` and without" : $"; with `--incremental` there were differences: {string.Join("; ", different)}";
    }

    private static (double Lines, List<string[]> Rows, string Thirty) CSharp(string results)
    {
        string At(string name) => Host.At($"profiling/results/areas/roslyn-body.{name}");
        Provenance.Load(At("tsv"), At("summary.tsv"));
        var size = Path.Combine(results, "csharp.size.tsv");
        Provenance.Load(size);
        var lines = double.Parse(Project.Rows(size)[0]["lines"], CultureInfo.InvariantCulture);
        var summary = Project.Rows(At("summary.tsv")).ToDictionary(r => r["scenario"]);
        string[] Row(string name, string scenario)
        {
            var seconds = double.Parse(summary[scenario]["seconds"], CultureInfo.InvariantCulture);
            var memory = double.Parse(summary[scenario]["peak_mb"], CultureInfo.InvariantCulture);
            return [name, Text.Seconds(seconds), Text.Memory(memory), Text.Seconds(seconds / lines * 1e5), Text.Memory(memory / lines * 1e5)];
        }
        var worktrees = File.ReadLines(Host.At("docs/reuse.md")).FirstOrDefault(line => line.StartsWith("| 30 |", StringComparison.Ordinal)) ?? throw new Refusal("docs/reuse.md: нет строки про 30 worktree");
        return (lines, [Row("C#, standard compiler, one worktree", "stock-root-noemit"), Row("C#, Software Factory at Home, first worktree", "sfah-root"), Row("C#, Software Factory at Home, second worktree", "sfah-worktree")], worktrees.Split('|')[3].Trim());
    }
}
