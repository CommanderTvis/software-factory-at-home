#!/usr/bin/env dotnet
// Вставляет в docs/first-check.md таблицы по данным из profiling/results/firstcheck. Текст между таблицами пишется руками.
//
//   dotnet run --file profiling/firstcheck/report.cs               пересобрать таблицы
//   dotnet run --file profiling/firstcheck/report.cs -- --check    убедиться, что они соответствуют данным, ничего не записывая
#:property PublishAot=false
#:include ../../scripts/lib/Provenance.cs

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
return Provenance.Run(() =>
{
    var target = Path.Combine(Provenance.Root, "docs/first-check.md");
    var text = File.ReadAllText(target);
    var page = Regex.Replace(text, @"(<!-- table (\w+) -->\n).*?(<!-- end -->)", match => match.Groups[1].Value + Tables.Render(match.Groups[2].Value) + match.Groups[3].Value, RegexOptions.Singleline);
    if (!args.Contains("--check"))
        File.WriteAllText(target, page);
    else if (page != text)
        throw new Refusal($"{target}: не соответствует данным, пересоздайте: dotnet run --file profiling/firstcheck/report.cs");
    Console.WriteLine(args.Contains("--check") ? $"{target}: соответствует данным" : target);
});

internal sealed record Row(string Subject, string Case, string Side, int Run, double Wall, double Cpu, double Later, double Idle, double Jit, double Methods, double Pause);

internal static class Tables
{
    private static readonly Dictionary<string, string> s_names = new() { ["roslyn"] = "Microsoft.CodeAnalysis.CSharp, 1 project", ["eshop"] = "eShop.Web, 25 projects", ["orchard"] = "OrchardCore, 260 projects", ["nopcommerce"] = "nopCommerce", ["wasabi"] = "Wasabi Wallet" };

    public static string Render(string table)
    {
        // Стадии взяты из тех же записей, что и расчёт.
        var source = table == "stages" ? "calculated" : table;
        var file = Path.Combine(Provenance.Root, "profiling/results/firstcheck", source + ".tsv");
        var passport = Provenance.Load(file);
        var rows = File.ReadAllLines(file).Skip(1).Select(line => line.Split('\t')).Select(p => new Row(p[0], p[1], p[2], int.Parse(p[3]), Number(p[4]), Number(p[5]), Number(p[6]), Number(p[7]), Number(p[8]), Number(p[9]), Number(p[10]))).ToList();
        var body = table switch
        {
            "cold" => Cold(rows), "warm" => Warm(rows), "phases" => Phases(rows), "cases" => Cases(rows), "factors" => Factors(rows), "calculated" => Calculated([.. rows.Where(row => row.Side.EndsWith(" cores", StringComparison.Ordinal))]),
            "stages" => Stages([.. rows.Where(row => !row.Side.EndsWith(" cores", StringComparison.Ordinal))]),
            _ => throw new Refusal($"нет таблицы {table}"),
        };
        var sessions = passport["sessions"]!.AsArray();
        var machine = sessions[^1]!["machine"]!;
        var dates = sessions.Select(session => ((string)session!["date"]!)[..10]).Distinct();
        return $"{body}\n{(string?)machine["cpu"]}, {machine["cores"]} cores, {machine["memory_gb"]} GB, {machine["system"]}; {string.Join(", ", dates)}. "
            + $"Data: `profiling/results/firstcheck/{source}.tsv`, passport next to it.\n";
    }

    private static double Number(string value) => double.Parse(value);

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static string Seconds(double milliseconds) => milliseconds < 9950 ? $"{milliseconds / 1000:0.0}" : $"{milliseconds / 1000:0}";

    /// <summary>Медиана и разброс.</summary>
    private static string Spread(IReadOnlyCollection<Row> rows, Func<Row, double> value) =>
        rows.Count == 0 ? "" : $"{Seconds(Median(rows.Select(value)))} ({Seconds(rows.Min(value))}–{Seconds(rows.Max(value))})";

    private static string Table(string[] header, IEnumerable<string[]> rows)
    {
        var text = new StringBuilder($"| {string.Join(" | ", header)} |\n|{string.Concat(header.Select(_ => "---|"))}\n");
        foreach (var row in rows)
            text.Append($"| {string.Join(" | ", row)} |\n");
        return text.ToString();
    }

    private static string Cold(List<Row> rows) => Table(
        ["", "stock, wall", "before, wall", "now, wall", "stock, CPU", "before, CPU", "now, CPU", "now, CPU with work after the answer", "runs"],
        rows.GroupBy(row => (row.Subject, row.Case)).Select(group =>
        {
            List<Row> Side(string side) => [.. group.Where(row => row.Side == side)];
            var (stock, before, now) = (Side("stock"), Side("before"), Side("now"));
            return (string[])[$"{s_names[group.Key.Subject]}, {group.Key.Case}", Spread(stock, r => r.Wall), Spread(before, r => r.Wall), Spread(now, r => r.Wall),
                Spread(stock, r => r.Cpu), Spread(before, r => r.Cpu), Spread(now, r => r.Cpu), Spread(now, r => r.Later), now.Count.ToString()];
        }));

    private static string Warm(List<Row> rows) => Table(
        ["", "stock, wall", "now, wall", "now with PGO on, wall", "stock, CPU", "now, CPU", "now with PGO on, CPU", "runs"],
        rows.GroupBy(row => (row.Subject, row.Case)).OrderBy(group => Array.IndexOf([.. s_names.Keys], group.Key.Subject)).Select(group =>
        {
            List<Row> Side(string side) => [.. group.Where(row => row.Side == side)];
            var (stock, now, pgo) = (Side("stock"), Side("now"), Side("pgo"));
            return (string[])[$"{s_names[group.Key.Subject]}, {group.Key.Case}", Spread(stock, r => r.Wall), Spread(now, r => r.Wall), Spread(pgo, r => r.Wall),
                Spread(stock, r => r.Cpu), Spread(now, r => r.Cpu), Spread(pgo, r => r.Cpu), now.Select(row => row.Run).Distinct().Count().ToString()];
        }));

    private static string Phases(List<Row> rows)
    {
        string[] sides = ["stock", "now", "one thread", "pgo", "stock without PGO"];
        return string.Join("\n", rows.GroupBy(row => row.Subject).Select(subject =>
        {
            string[] Line(string name, IEnumerable<Row> found, Func<Row, double> value) => [name, .. sides.Select(side => Spread([.. found.Where(row => row.Side == side)], value))];
            var whole = subject.Where(row => row.Case == "whole").ToList();
            // Стадии, где хоть одна сторона тратит заметное время. Строка есть в данных только с порога, поэтому пустая клетка значит «меньше».
            var parts = subject.Where(row => row.Case != "whole").GroupBy(row => row.Case)
                .Where(group => group.Key.StartsWith("all projects: ", StringComparison.Ordinal) || group.GroupBy(row => row.Side).Max(side => Median(side.Select(row => row.Wall))) >= 3000)
                .OrderBy(group => group.Key.StartsWith("all projects: ", StringComparison.Ordinal) ? 0 : group.Key.StartsWith("generator ", StringComparison.Ordinal) ? 1 : 2)
                .ThenByDescending(group => group.Key.StartsWith("all projects: ", StringComparison.Ordinal) ? 0 : group.Max(row => row.Wall));
            return $"{s_names[subject.Key]}, {whole.Count(row => row.Side == "now")} runs:\n\n" + Table(["s", "stock", "now", "now, bodies bound on one thread", "now with PGO on", "stock with PGO off"],
                [
                    Line("whole check, wall", whole, row => row.Wall), Line("whole check, CPU", whole, row => row.Cpu),
                    ["worker peak, MB", .. sides.Select(side => whole.Where(row => row.Side == side && row.Idle > 0).Select(row => row.Idle).ToArray() is { Length: > 0 } peaks ? $"{Median(peaks):0} ({peaks.Min():0}–{peaks.Max():0})" : "")],
                    .. parts.Select(group => Line(group.Key, group, row => row.Wall)),
                ]);
        }));
    }

    private static string Cases(List<Row> rows)
    {
        var subjects = rows.Select(row => row.Subject).Distinct().ToArray();
        return Table(["wall, s", .. subjects.Select(subject => s_names[subject])], rows.GroupBy(row => row.Case).Select(group =>
            (string[])[group.Key, .. subjects.Select(subject => Spread([.. group.Where(row => row.Subject == subject)], r => r.Wall))]))
            + $"\n{rows.GroupBy(row => (row.Subject, row.Case)).Min(group => group.Count())} runs or more in every cell. Worker memory after the last case, idle: "
            + string.Join(", ", subjects.Select(subject => $"{s_names[subject].Split(',')[0]} {Median(rows.Where(row => row.Subject == subject && row.Case == "branch switch back").Select(row => row.Idle)):0} MB")) + ".\n";
    }

    private static string Factors(List<Row> rows) => string.Join("\n", rows.GroupBy(row => row.Subject).Select(subject => $"{s_names[subject.Key]}:\n\n" + Table(
        ["", "wall", "CPU", "JIT time", "methods compiled", "GC pauses"],
        subject.GroupBy(row => row.Case).Select(group => (string[])[group.Key, Spread([.. group], r => r.Wall), Spread([.. group], r => r.Cpu),
            Seconds(Median(group.Select(r => r.Jit))), $"{Median(group.Select(r => r.Methods)) / 1000:0.0} k", Seconds(Median(group.Select(r => r.Pause)))]))));

    private static string Stages(List<Row> rows)
    {
        string[] stages = ["read", "restore", "generate", "declare", "bodies", "reference"];
        return Table(["CPU, s", .. stages, "the slowest generators, wall"], rows.GroupBy(row => (row.Subject, row.Case)).Select(group =>
        {
            var slowest = group.Single(row => row.Side.StartsWith("generators of ", StringComparison.Ordinal));
            return (string[])[$"{s_names[group.Key.Subject]}, {group.Key.Case}", .. stages.Select(stage => group.FirstOrDefault(row => row.Side == "stage " + stage) is { } found ? Seconds(found.Cpu) : ""),
                $"{slowest.Side["generators of ".Length..]}: {Seconds(slowest.Wall)}"];
        }));
    }

    private static string Calculated(List<Row> rows)
    {
        var cores = rows.Select(row => row.Side).Distinct().ToArray();
        return Table(["calculated, s", .. cores.Select(name => name.Replace("8+4 cores", "8 fast and 4 slow"))], rows.GroupBy(row => (row.Subject, row.Case)).Select(group =>
            (string[])[$"{s_names[group.Key.Subject]}, {group.Key.Case}", .. cores.Select(name => Seconds(group.Single(row => row.Side == name).Wall))]));
    }
}
