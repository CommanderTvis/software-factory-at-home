#!/usr/bin/env dotnet
// Собирает docs/direct-aot.md из замеров с паспортом в direct/results. Все числа, и в тексте тоже, берутся из данных.
//   mise run direct:report               пересоздать документ
//   mise run direct:report -- --check    убедиться, что он соответствует данным, ничего не записывая
#:property PublishAot=false
#:include ../scripts/lib/Host.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.Text;

return Host.Script(() =>
{
    var options = new Options(args, "mise run direct:report -- [--check]", [], ["--check"]);
    const string path = "docs/direct-aot.md";
    var text = Page.Render();
    if (!options.Has("--check"))
        File.WriteAllText(Host.At(path), text);
    else if (!File.Exists(Host.At(path)) || File.ReadAllText(Host.At(path)) != text)
        throw new Refusal($"{path}: не соответствует данным, пересоздайте: mise run direct:report");
    Console.WriteLine(options.Has("--check") ? $"{path}: соответствует данным" : Host.At(path));
});

/// <summary>Таблица из direct/results. Без паспорта или с чужим содержимым не открывается.</summary>
internal sealed class Table
{
    private readonly Dictionary<string, string>[] _rows;

    public Table(string name)
    {
        var file = Host.At($"direct/results/{name}.tsv");
        Provenance.Load(file);
        var lines = File.ReadAllLines(file);
        var header = lines[0].Split('\t');
        _rows = [.. lines.Skip(1).Select(line => header.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }

    public static bool Exists(string name) => File.Exists(Host.At($"direct/results/{name}.tsv"));

    public Dictionary<string, string>[] Where(params (string Column, string Value)[] filter) => [.. _rows.Where(row => filter.All(f => row[f.Column] == f.Value))];

    public static double Number(Dictionary<string, string> row, string column) => double.Parse(row[column], CultureInfo.InvariantCulture);

    public double Sum(string column) => _rows.Sum(row => Number(row, column));

    public double Median(Func<Dictionary<string, string>, double> value, params (string, string)[] filter)
    {
        double[] sorted = [.. Where(filter).Select(value).Order()];
        return sorted.Length > 0 ? (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2 : throw new Refusal($"нет данных: {string.Join(' ', filter)}");
    }
}

internal static class Page
{
    /// <summary>Цели из задания: секунды от IL до программы на четырёх ядрах и отношения времени работы.</summary>
    private const double ApiTarget = 3, SourceGitTarget = 10, MeanTarget = 1.2, WorstTarget = 2;

    private static readonly (string Name, string Title)[] Subjects = [("hello", "Empty console"), ("api", "ASP.NET Core minimal API"), ("sourcegit", "SourceGit, a desktop Git client")];

    private static string Text(FormattableString text) => FormattableString.Invariant(text).ReplaceLineEndings("\n");

    public static string Render()
    {
        Table build = new("build"), bench = new("bench"), check = new("check");
        double Native(string subject, string side) => build.Median(row => Table.Number(row, "ilc_s") + Table.Number(row, "link_s"), ("subject", subject), ("side", side));
        double Build(string subject, string side, string column) => build.Median(row => Table.Number(row, column), ("subject", subject), ("side", side));
        string Against(string subject, double target) => Native(subject, "direct") is var seconds && seconds <= target ? "met" : $"not met, {Seconds(seconds)}";

        // Скорость кода: только строки времени работы, без пуска, размеров и памяти, как считает сам замер.
        var run = bench.Where(("label", "direct")).Where(row => row["unit"].Contains("cycles") && row["group"] != "start").ToArray();
        if (run.Length == 0)
            throw new Refusal("в direct/results/bench.tsv нет метки direct: mise run direct:bench -- --save");
        double Ratio(Dictionary<string, string> row) => Table.Number(row, "ratio");
        double Mean(IEnumerable<Dictionary<string, string>> rows) => Math.Exp(rows.Average(row => Math.Log(Ratio(row))));
        var worst = run.OrderByDescending(Ratio).ToArray();

        if (check.Sum("different") + check.Sum("unstable") > 0 || check.Where(("outcome", "failed")).Length > 0)
            throw new Refusal("сверка нашла отличия, документ утверждает обратное");
        double ours = check.Sum("ours"), fallback = check.Sum("fallback"), same = check.Sum("same") + check.Sum("frames");
        var refused = check.Where(("outcome", "refused")).Length;

        var text = new StringBuilder();
        text.Append(Text($"""
            # Direct AOT compiler for .NET

            Built by `mise run direct:report` from `direct/results/`, do not edit. Numbers are medians.

            NativeAOT turns IL into an executable in three slow steps: an optimising JIT, an object file, and a system linker. This compiler takes one: it reads the same IL, generates the machine code itself and writes the finished Linux x64 file, on all cores. It is an experiment for the loop in which an agent publishes a program and tests it. The stock compiler stays the default for releases.

            ## The answer

            From IL to an executable, the ASP.NET Core minimal API takes {Seconds(Native("api", "direct"))} instead of {Seconds(Native("api", "stock"))}, {Times(Native("api", "stock") / Native("api", "direct"))} faster, and SourceGit {Seconds(Native("sourcegit", "direct"))} instead of {Seconds(Native("sourcegit", "stock"))}, {Times(Native("sourcegit", "stock") / Native("sourcegit", "direct"))} faster. The target of {ApiTarget} s for the first is {Against("api", ApiTarget)}. The target of {SourceGitTarget} s for the second is {Against("sourcegit", SourceGitTarget)}.

            The programs run at {Mean(run):0.00} of the stock time, a geometric mean over {run.Length} benchmarks; the slowest is `{worst[0]["name"]}` at {Ratio(worst[0]):0.00}. The limits were {MeanTarget:0.0} for the mean and {WorstTarget:0} for any one: {(Mean(run) <= MeanTarget && Ratio(worst[0]) <= WorstTarget ? "both met" : "not met")}.

            In {Count(check.Sum("tests"))} tests in {check.Where().Length} programs no difference from stock was found.

            ## Build time

            Clean publish, 4 cores, the two compilers in turn. The columns before the arrow are stock, after it direct.

            | Program | Runs | IL to executable | Whole publish | Processor time | Compiler memory | File size |
            |---|---|---|---|---|---|---|

            """));
        foreach (var (name, title) in Subjects)
        {
            string Pair(Func<string, string> show) => $"{show("stock")} → {show("direct")}";
            text.Append($"| {title} | {build.Where(("subject", name), ("side", "direct")).Length} | {Pair(s => Seconds(Native(name, s)))} | {Pair(s => Seconds(Build(name, s, "publish_s")))} | {Pair(s => Seconds(Build(name, s, "cpu_s")))} | {Pair(s => Memory(Build(name, s, "ilc_mb")))} | {Pair(s => Memory(Build(name, s, "bytes") / (1 << 20)))} |\n");
        }
        text.Append(Text($"""

            "IL to executable" is the ILC step and the link step of the publish. The rest of a publish is MSBuild and the C# compiler, which this work does not touch. Stock files keep their debug data in a separate `.dbg` file; the direct compiler writes none.

            """));
        Phases(text);
        Edits(text);
        text.Append(Text($"""

            ## Speed of the produced code

            Processor cycles against stock, less is better. Every benchmark returns a checksum that must be equal on both sides.

            | Group | Benchmarks | Mean ratio | Slowest |
            |---|---|---|---|

            """));
        foreach (var group in run.GroupBy(row => row["group"]).OrderBy(g => g.Key, StringComparer.Ordinal))
            text.Append(Text($"| {group.Key} | {group.Count()} | {Mean(group):0.00} | `{group.MaxBy(Ratio)!["name"]}` {group.Max(Ratio):0.00} |\n"));
        text.Append(Text($"""

            The slowest ten: {string.Join(", ", worst.Take(10).Select(row => Text($"`{row["name"]}` {Ratio(row):0.00}")))}.

            ## Is it the same program

            Each program is compiled to IL once and to native code by both compilers. Output, exit code, exceptions and stack traces must be equal. {Count(same)} tests matched, {Count(check.Sum("frames"))} of them with a different number of frames in a stack trace, because different methods were inlined. In {Count(check.Sum("varies"))} more, stock does not repeat its own output (times, heap sizes, thread order), so only the exit code was compared. {Count(check.Sum("excluded"))} tests are excluded with a written reason, and {Count(check.Sum("stock_fails"))} fail in stock too.

            Of {Count(ours + fallback)} methods, {Percent(ours / (ours + fallback))} were compiled by the new generator. It refused the rest openly and RyuJIT compiled them, method by method; `SFAH_DIRECT_NOFALLBACK=1` turns such a refusal into an error. {(refused == 0 ? "No program was refused as a whole." : $"{refused} programs were refused as a whole.")}

            """));
        Variant(text, "check-mixed", "Half of the methods by each generator, so that every calling convention is tried from both sides");
        Variant(text, "check-gcstress", "Under a collector that never stops compacting");
        text.Append(Text($"""

            ## How to repeat

            `mise run direct:measure` repeats the build times, `mise run direct:measure-edits` the edits, `mise run direct:measure-phases` the phases, `mise run direct:bench -- --save --label direct` the speed of the code and `mise run direct:check -- --all --save` the comparison. `mise run direct:report -- --check` checks this page against the data. Linux x64 and clang are needed, clang only for stock. How the compiler works and how to use it is in [direct/README.md](../direct/README.md).

            """));
        return text.ToString();
    }

    // Где кончается время одной сборки. Без данных документ об этом молчит.
    private static void Phases(StringBuilder text)
    {
        if (!Table.Exists("phases") || !Table.Exists("profile"))
            return;
        Table phases = new("phases"), profile = new("profile");
        text.Append(Text($"""

            ## Where the time goes

            One run of the compiler, phase after phase. Each cell is the time on the clock and the number of cores that were busy.

            | Program | Runs | Start | Scan of the whole program | Between | Compile | Order of the output | Link | Finish | Total |
            |---|---|---|---|---|---|---|---|---|---|

            """));
        List<string> notes = [];
        foreach (var (name, title) in Subjects.Where(s => phases.Where(("subject", s.Name)).Length > 0))
        {
            var runs = phases.Where(("subject", name)).GroupBy(row => row["run"]).ToArray();
            double Phase(string phase, string column) => phases.Median(row => Table.Number(row, column), ("subject", name), ("phase", phase));
            double Total(string column) => runs.Select(run => run.Sum(row => Table.Number(row, column))).Order().ElementAt(runs.Length / 2);
            string Cell(double wall, double cpu) => Text($"{Short(wall)}, {cpu / Math.Max(wall, 1e-9):0.0}");
            string[] cells = [.. ((string[])["start", "scan", "prepare", "compile", "order", "link", "finish"]).Select(phase => Cell(Phase(phase, "wall_s"), Phase(phase, "cpu_s"))), Cell(Total("wall_s"), Total("cpu_s"))];
            text.Append($"| {title} | {runs.Length} | {string.Join(" | ", cells)} |\n");
            var functions = profile.Where(("subject", name), ("kind", "function"));
            notes.Add(Text($"{title}: {Seconds(Total("cpu_s"))} of processor time, so {Seconds(Total("cpu_s") / 4)} on 4 cores that never wait. By part: {string.Join(", ", profile.Where(("subject", name), ("kind", "part")).Select(row => $"{row["name"]} {Percent(Table.Number(row, "share"))}"))}. The hottest single function, `{functions[0]["name"]}`, takes {Percent(Table.Number(functions[0], "share"))}, the first {functions.Length} together {Percent(functions.Sum(row => Table.Number(row, "share")))}."));
        }
        text.Append($"\n{string.Join("\n\n", notes)}\n");
    }

    private static string Short(double s) => s.ToString("0.00", CultureInfo.InvariantCulture) + " s";

    // Постоянный процесс: правка против полной сборки тем же компилятором.
    private static void Edits(StringBuilder text)
    {
        var edits = new Table("edit");
        if (edits.Where(("same", "0")).Length > 0)
            throw new Refusal("edit: программа после правки отличается от чистой сборки, документ утверждает обратное");
        text.Append(Text($"""

            ## An edit with the compiler kept in memory

            A resident compiler process recompiles only what an edit changed and writes the executable again. The time is from IL to the executable, without the C# compiler. Every result was byte for byte the file of a clean build.

            | Program | Edit | Runs | Clean build | After the edit | Methods compiled |
            |---|---|---|---|---|---|

            """));
        foreach (var edit in edits.Where().Where(row => row["edit"] != "clean build").GroupBy(row => (Program: row["program"], Edit: row["edit"])))
        {
            var methods = edit.Select(row => row["methods"]).Distinct().ToArray();
            double Time(string name) => edits.Median(row => Table.Number(row, "seconds"), ("program", edit.Key.Program), ("edit", name));
            text.Append($"| {Subjects.First(s => s.Name == edit.Key.Program).Title} | {edit.Key.Edit} | {edit.Count()} | {Seconds(Time("clean build"))} | {Seconds(Time(edit.Key.Edit))} | {string.Join(" or ", methods)} |\n");
        }
    }

    // Дополнительные прогоны идут не по всему набору: без данных о них документ молчит.
    private static void Variant(StringBuilder text, string name, string title)
    {
        if (!Table.Exists(name))
            return;
        var table = new Table(name);
        if (table.Sum("different") + table.Sum("unstable") > 0 || table.Where(("outcome", "failed")).Length > 0)
            throw new Refusal($"{name}: сверка нашла отличия, документ утверждает обратное");
        text.Append(Text($"\n{title}: {Count(table.Sum("same") + table.Sum("frames"))} tests in {table.Where().Length} programs, no difference.\n"));
    }

    private static string Seconds(double s) => s.ToString(s < 0.995 ? "0.00" : s < 9.95 ? "0.0" : "0", CultureInfo.InvariantCulture) + " s";

    private static string Times(double n) => n.ToString("0.0", CultureInfo.InvariantCulture) + " times";

    private static string Memory(double mb) => mb < 1023.5 ? string.Create(CultureInfo.InvariantCulture, $"{mb:0.#} MB") : string.Create(CultureInfo.InvariantCulture, $"{mb / 1024:0.0} GB");

    private static string Count(double n) => n.ToString("#,0", CultureInfo.InvariantCulture);

    /// <summary>Доля. 100% только когда совпало всё.</summary>
    private static string Percent(double share) => share == 1 ? "100%" : (Math.Floor(share * 1000) / 10).ToString("0.0", CultureInfo.InvariantCulture) + "%";
}
