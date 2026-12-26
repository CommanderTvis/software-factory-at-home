#!/usr/bin/env dotnet
// Собирает docs/incremental-ilc.md из замеров с паспортом в ilc/results. Все числа, и в тексте тоже, берутся из данных.
//   mise run ilc:report               пересоздать документ
//   mise run ilc:report -- --check    убедиться, что он соответствует данным, ничего не записывая
#:property PublishAot=false
#:include ../scripts/lib/Host.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.Text;

return Host.Script(() =>
{
    var options = new Options(args, "mise run ilc:report -- [--check]", [], ["--check"]);
    const string path = "docs/incremental-ilc.md";
    var text = Page.Render();
    if (!options.Has("--check"))
        File.WriteAllText(Host.At(path), text);
    else if (!File.Exists(Host.At(path)) || File.ReadAllText(Host.At(path)) != text)
        throw new Refusal($"{path}: не соответствует данным, пересоздайте: mise run ilc:report");
    Console.WriteLine(options.Has("--check") ? $"{path}: соответствует данным" : Host.At(path));
});

/// <summary>Таблица из ilc/results. Без паспорта или с чужим содержимым не открывается.</summary>
internal sealed class Table
{
    private readonly Dictionary<string, string>[] _rows;

    public Table(string name)
    {
        var file = Host.At($"ilc/results/{name}.tsv");
        Provenance.Load(file);
        var lines = File.ReadAllLines(file);
        var header = lines[0].Split('\t');
        _rows = [.. lines.Skip(1).Select(line => header.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }

    public Dictionary<string, string>[] Where(params (string Column, string Value)[] filter) => [.. _rows.Where(row => filter.All(f => row[f.Column] == f.Value))];

    public static double Number(Dictionary<string, string> row, string column) => double.Parse(row[column], CultureInfo.InvariantCulture);

    public double Median(string column, params (string, string)[] filter)
    {
        double[] sorted = [.. Where(filter).Select(row => Number(row, column)).Order()];
        if (sorted.Length == 0)
            throw new Refusal($"нет данных: {column} {string.Join(' ', filter)}");
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    public (double Min, double Max, int Count) Range(string column, params (string, string)[] filter)
    {
        double[] values = [.. Where(filter).Select(row => Number(row, column))];
        return (values.Min(), values.Max(), values.Length);
    }
}

internal static class Page
{
    private static readonly (string Name, string Title)[] Subjects = [("hello", "Empty console"), ("api", "ASP.NET Core minimal API"), ("sourcegit", "SourceGit, a desktop Git client")];

    private static readonly (string Name, string Title)[] Variants =
    [
        ("default", "Default"), ("size", "`OptimizationPreference=Size`"), ("speed", "`OptimizationPreference=Speed`"), ("noopt", "Without optimisation"), ("nodebug", "Without native debug data"),
        ("lld", "Linker lld"), ("nodebug-lld", "Without debug data, lld"), ("noopt-nodebug-lld", "Without optimisation and debug data, lld"), ("multi-lld", "Every assembly on its own, framework ready, no debug data, lld"),
    ];

    private static string Text(FormattableString text) => FormattableString.Invariant(text).ReplaceLineEndings("\n");

    public static string Render()
    {
        Table phases = new("phases"), variants = new("variants"), repeat = new("repeat"), messages = new("messages"), warm = new("warm"), check = new("check"), planted = new("planted");
        double Phase(string subject, string column, string scenario = "edit") => phases.Median(column, ("subject", subject), ("scenario", scenario));
        double Tool(string subject, string variant) => variants.Median("ilc_s", ("subject", subject), ("variant", variant), ("ok", "1")) + variants.Median("link_s", ("subject", subject), ("variant", variant), ("ok", "1"));
        double Share(string subject, string kind, string part, string whole) => repeat.Median(part, ("subject", subject), ("kind", kind)) / repeat.Median(whole, ("subject", subject), ("kind", kind));

        var api = Phase("api", "ilc_s");
        var code = Phase("api", "jit_s") * Share("api", "code", "same_jit_ms", "jit_ms");
        var best = Variants.Select(v => v.Name).Where(v => variants.Where(("subject", "api"), ("variant", v)) is { Length: > 0 } rows && rows.All(r => r["ok"] == "1")).MinBy(v => Tool("api", v))!;
        string Codes(string build, string publish) => string.Join(", ", messages.Where(("build", build), ("publish", publish)).Select(r => $"`{r["code"]}`"));

        double Warm(string subject, string column) => warm.Median(column, ("subject", subject));
        string Faster(string subject) => Number(Warm(subject, "stock_s") / Warm(subject, "warm_s"));
        string Edits(string outcome) => string.Join("; ", check.Where(("subject", "lab"), ("outcome", outcome)).Select(row => row["edit"]).Distinct().Where(edit => edit is not ("nothing" or "back to the start")));
        if (check.Where(("same", "0")).Length > 0 || warm.Where(("warm_same", "0")).Length + warm.Where(("first_same", "0")).Length > 0)
            throw new Refusal("тёплая сборка разошлась с чистой, документ утверждает обратное");
        if (warm.Where(("subject", "hello"), ("outcome", "warm")).Length + warm.Where(("subject", "api"), ("outcome", "clean")).Length + warm.Where(("subject", "sourcegit"), ("outcome", "clean")).Length > 0)
            throw new Refusal("другие программы ушли в чистую сборку, перепишите текст");

        var text = new StringBuilder();
        text.Append(Text($"""
            # Incremental NativeAOT compiler

            Built by `mise run ilc:report` from `ilc/results/`, do not edit. Numbers are medians.

            NativeAOT turns a .NET program into one native file. The compiler that does it, ILC, looks at the whole program: the application, its packages and the framework. It keeps nothing between runs, so a one-line edit costs as much as the first build. This page shows where that time goes and how much of it is repeated work.

            ## The answer

            The premise is true. After an edit of one method body ILC needs {Seconds(api)} for a small ASP.NET Core program and {Seconds(Phase("sourcegit", "ilc_s"))} for SourceGit, the same as a clean build, and {Percent(Share("api", "code", "same", "count"))} of the methods it compiles for the first one come out byte for byte the same.

            Keeping compiled methods alone does not help enough. Compiling the unchanged methods takes {Seconds(code)} of those {Seconds(api)}; without it ILC would still be only {Number(api / (api - code))} times faster. The rest is reading the program, walking the graph of what needs what, and writing the object file. An incremental compiler has to skip those too, so it has to keep the whole analysis, not a cache of methods.

            The prototype does that: it stays in memory after the first build. For an edit inside a method body ILC takes {Seconds(Warm("api", "warm_s"))} instead of {Seconds(Warm("api", "stock_s"))} on the web program, {Faster("api")} times faster, and {Seconds(Warm("sourcegit", "warm_s"))} instead of {Seconds(Warm("sourcegit", "stock_s"))} on SourceGit, {Faster("sourcegit")} times faster. The object file is the same to the byte as a clean build by the shipped ILC. An edit that adds a method, a type or a call to something the program did not use yet gets a clean build, as slow as before.

            ## Where the time goes

            Publish after an edit of one method body, 4 cores.


            """));
        Header(text, "Program", "Runs", "Whole publish", "C# compiler", "ILC", "Scan", "Graph", "Method code", "Object file", "Link", "ILC memory");
        foreach (var (name, title) in Subjects)
            Row(text, [title, $"{phases.Where(("subject", name), ("scenario", "edit")).Length}", Spread(phases, "total_s", name), .. new[] { "csc_s", "ilc_s", "scan_s", "mark_s", "jit_s", "write_s", "link_s" }.Select(c => Seconds(Phase(name, c))), Memory(Phase(name, "ilc_mb"))]);
        text.Append(Text($"""

            Scan finds which code the program can reach. Graph works out what goes into the file, on one core. Method code is the JIT, the only part that uses all cores. The five parts of ILC do not add up to its time: starting and preparing data is not listed. A clean build takes the same: {string.Join(", ", Subjects.Select(s => $"{Seconds(Phase(s.Name, "total_s", "clean"))} for {Short(s.Name)}"))}.

            ## How much of it repeats

            We compared every piece of code and data in the object file before and after the edit, by name and content.


            """));
        Header(text, "Program", "Methods", "Same code", "Other data", "Same data", "JIT time spent on the same code");
        foreach (var (name, title) in Subjects)
        {
            Row(text, title, Count(repeat.Median("count", ("subject", name), ("kind", "code"))), Percent(Share(name, "code", "same", "count")),
                Count(repeat.Median("count", ("subject", name), ("kind", "data"))), Percent(Share(name, "data", "same", "count")), Percent(Share(name, "code", "same_jit_ms", "jit_ms")));
        }
        text.Append(Text($"""

            ## What the existing settings give

            ILC and link together. A prototype has to beat the best of these, not the default.


            """));
        Header(text, ["Setting", .. Subjects.Select(s => s.Title)]);
        foreach (var (variant, title) in Variants)
            Row(text, [title, .. Subjects.Select(s => variants.Where(("subject", s.Name), ("variant", variant)) is { Length: > 0 } rows ? rows.All(r => r["ok"] == "1") ? Seconds(Tool(s.Name, variant)) : "does not link" : "not measured")]);
        var first = variants.Where(("variant", "multi-lld-first"));
        text.Append(Text($"""

            The best one that works for the web program is "{Variants.First(v => v.Name == best).Title}", {Number(Tool("api", "default") / Tool("api", best))} times faster than the default, and its program is not the one you ship. Compiling every assembly on its own (`IlcMultiModule`) would be the natural incremental mode, but it is not supported for programs: the web program does not link. {(first.Length > 0 ? $"Its first run, with the framework, took {Seconds(Table.Number(first[0], "total_s"))}." : "")}

            ## The prototype

            The first build runs in a process that stays in memory. After an edit it compares the old and new assembly, compiles again only the methods whose body changed and the methods that read those bodies, for example to inline them. Then it walks the graph again from recorded answers and writes the object file. If anything other than method bodies changed, or the program gained or lost code, it stops and makes a clean build.


            """));
        Header(text, "Program", "Runs", "Shipped ILC", "Prototype after the edit", "Faster", "Prototype, first build", "Shipped ILC, peak memory", "Prototype, peak memory", "Kept between builds");
        foreach (var (name, title) in Subjects)
        {
            var fell = warm.Where(("subject", name), ("outcome", "clean")).Length > 0;
            Row(text, title, $"{warm.Where(("subject", name)).Length}", Seconds(Warm(name, "stock_s")), Seconds(Warm(name, "warm_s")) + (fell ? ", clean build" : ""), fell ? "no" : Faster(name) + "×",
                Seconds(Warm(name, "first_s")), Memory(Warm(name, "stock_mb")), Memory(Warm(name, "peak_mb")), Memory(Warm(name, "kept_mb")));
        }
        text.Append(Text($"""

            These are times of ILC alone. The C# compiler and the linker still run: for the web program they add {Seconds(Phase("api", "csc_s") + Phase("api", "link_s"))}. The edit of the console program calls a framework method that was not in the program, so it falls back. Compared with the fastest existing setting, ILC and link together take {Seconds(Warm("api", "warm_s") + Phase("api", "link_s"))} instead of {Seconds(Tool("api", best))} on the web program, and the result is the optimised program you ship.

            ### Which edits are fast

            `mise run ilc:check` edits a [test program](../ilc/lab/Program.cs), builds it with the shipped ILC and with the prototype, and compares the object files and messages. All {check.Where(("subject", "lab")).Length} builds were the same.

            Fast: {Edits("warm")}.

            Clean build: {Edits("clean")}.

            To test the check itself we planted {planted.Where().Length} bugs in the prototype ([ilc/planted](../ilc/planted)). It found every one: {string.Join("; ", planted.Where().Select(row => $"`{row["bug"]}` by the edit \"{row["edit"]}\""))}.

            ### What blocks more

            Adding code is the common edit that stays slow. ILC first scans the whole program and uses the result to decide about every other method: which virtual calls have one target, which types are ever created. New code can change any of these decisions, so the prototype would have to record which method relied on which one. Added methods and types also shift the numbers in the assembly that all recorded answers refer to. After that comes the object file: it is written whole every time and takes most of a fast build.

            The prototype watches only the assembly being published. A change in a referenced project gets a clean build. It was tested on Linux x64 only.

            ### What a product would take

            Three things are missing. Edits that add code need the records described above; this is the largest part and touches most of ILC. Referenced projects have to be watched like the main one. Each .NET release needs the patch ported and checked again, because upstream does not plan to take such a change: today it is {Count(File.ReadLines(Host.At("ilc/patches/0002-warm-process.patch")).Count(line => line.StartsWith('+') && !line.StartsWith("+++")))} added lines over {File.ReadLines(Host.At("ilc/patches/0002-warm-process.patch")).Count(line => line.StartsWith("+++"))} files.

            The Software Factory at Home daemon could own the process. It would start it, count its memory in the budget, stop it when memory is short, and point `IlcToolsPath` at the patched compiler. The client part inside ILC already returns the same output and exit code, so builds need no other change.

            ## Who gains

            Agents mostly need errors, and nearly all of them come without an AOT build. In a test program with typical mistakes, `dotnet build` with `IsAotCompatible` reported {Codes("1", "1")}{(Codes("1", "0") is { Length: > 0 } only ? $" and, only there, {only}" : "")}. Only the AOT publish reported {Codes("0", "1")}. Those are warnings inside packages, generics that nest without end and native functions that are missing at link time. They depend on the packages and native libraries used, so they rarely change with an edit.

            An AOT build repeats often enough to matter in three kinds of work: fixing behaviour that differs only in the native program, tuning its size or speed, and running tests against the native file. For everything else `dotnet build` with the analyzers answers sooner.

            ## What upstream does

            - [dotnet/runtime#132977](https://github.com/dotnet/runtime/issues/132977) asks for incremental NativeAOT. It is open, without an assignee, in the milestone Future. The maintainers call a proper solution a rearchitecture over several years that they do not plan to fund, and point to the JIT for the daily edit loop.
            - [dotnet/runtime#132962](https://github.com/dotnet/runtime/pull/132962) is a community prototype that keeps the compiler in memory. It was closed without merging. It handles unoptimised Windows builds and edits of constants of the same size.

            ## How to repeat

            `mise run ilc:measure` repeats the measurements of the shipped ILC (Linux x64, clang and lld), `mise run ilc:warm` those of the prototype, `mise run ilc:check -- --save` and `mise run ilc:check -- --planted --save` the comparison. `mise run ilc:report -- --check` checks this page against the data. The timers and the prototype are patches, [ilc/patches](../ilc/patches). How the compiler is built is in [ilc/README.md](../ilc/README.md).

            """));
        return text.ToString();
    }

    private static string Short(string name) => name switch { "hello" => "the console", "api" => "the web program", _ => "SourceGit" };

    private static string Number(double n) => n.ToString("0.0", CultureInfo.InvariantCulture);

    private static string Seconds(double s) => s.ToString(s < 0.995 ? "0.00" : s < 9.95 ? "0.0" : "0", CultureInfo.InvariantCulture) + " s";

    private static string Spread(Table table, string column, string subject)
    {
        (string, string)[] filter = [("subject", subject), ("scenario", "edit")];
        var (min, max, _) = table.Range(column, filter);
        return $"{Seconds(table.Median(column, filter))} ({Seconds(min)[..^2]}–{Seconds(max)[..^2]})";
    }

    private static string Memory(double mb) => mb < 1023.5 ? string.Create(CultureInfo.InvariantCulture, $"{mb:0} MB") : string.Create(CultureInfo.InvariantCulture, $"{mb / 1024:0.0} GB");

    private static string Count(double n) => n.ToString("#,0", CultureInfo.InvariantCulture);

    /// <summary>Доля. 100% только когда совпало всё.</summary>
    private static string Percent(double share) => share == 1 ? "100%" : (Math.Floor(share * 10000) / 100).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    private static void Row(StringBuilder text, params string[] cells) => text.Append("| ").AppendJoin(" | ", cells).Append(" |\n");

    private static void Header(StringBuilder text, params string[] cells)
    {
        Row(text, cells);
        text.Append('|').Append(string.Concat(Enumerable.Repeat("---|", cells.Length))).Append('\n');
    }
}
