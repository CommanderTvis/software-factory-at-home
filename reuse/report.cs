#!/usr/bin/env dotnet
// Таблицы docs/reuse.md по reuse/numbers: mise run reuse:report, с --check только сверка.
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs

using System.Globalization;
using System.Text;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
(string Row, string Change, string Target)[] changes =
[
    ("body", "Edit of a method body", "≥99%"),
    ("api", "Edit of one type's API", "≥95%"),
    ("nowarn", "`NoWarn`, warning levels", "everything"),
    ("optimize", "Optimize, debug, output file", "everything"),
    ("define-unused", "A preprocessor symbol nobody asks about", "everything"),
    ("define-used", "A preprocessor symbol that is asked about", "except files with `#if` and dependents"),
    ("dependency", "Another version of one dependency", "everything except it and its dependents"),
    ("langversion", "Language version", "part of the syntax, metadata"),
    ("nullable", "Nullable", "trees, metadata, declarations"),
    ("checked", "Overflow checking", "trees, metadata, declarations"),
    ("unsafe", "`unsafe`", "trees, metadata, declarations"),
    ("framework", "Another target framework", "syntax without `#if`, packages"),
];

return Provenance.Run(() =>
{
    var folder = Path.Combine(Provenance.Root, "reuse/numbers");
    string[] names = ["json", "cs", "core", "polly"];
    var passport = Provenance.Load([.. names.Select(name => Path.Combine(folder, name + ".tsv"))]);
    var session = passport["sessions"]!.AsArray()[^1]!;
    var data = names.ToDictionary(name => name, name => File.ReadLines(Path.Combine(folder, name + ".tsv")).Skip(1).Select(line => line.Split('\t')).ToDictionary(f => (f[0], f[1])));

    double Own(string name, string side, string row) => double.Parse(data[name][(side, row)][2]) / 1e6;
    double Share(string name, string side, string row) => 100 * double.Parse(data[name][(side, row)][4]) / double.Parse(data[name][(side, row)][3]);
    string Cells(string name, string row) => $"{Own(name, "before", row):0.0} MB, {Share(name, "before", row):0.0}% | {Own(name, "after", row):0.0} MB, {Share(name, "after", row):0.0}%";
    string Table(string first, string firstTitle, string second, string secondTitle)
    {
        var text = new StringBuilder($"| What changed | Target | {firstTitle}, before | after | {secondTitle}, before | after |\n|---|---|---|---|---|---|\n");
        foreach (var (row, change, target) in changes)
            text.Append($"| {change} | {target} | {Cells(first, row)} | {Cells(second, row)} |\n");
        return text.ToString();
    }

    var machine = session["machine"]!;
    var sources = session["sources"]!;
    string Link(string key) => ((string)sources[key]!).Split('@') is [var url, var commit] ? $"[{url.Split('/')[^1]}]({url}/tree/{commit})" : "";
    var sizes = new StringBuilder("| Project | Files | Root, MB | Files repeated after an API edit | after a preprocessor symbol that is asked about |\n|---|---|---|---|---|\n");
    foreach (var (name, title) in new[] { ("json", "Newtonsoft.Json"), ("cs", "C# compiler"), ("core", "Roslyn core"), ("polly", "Polly.Core") })
        sizes.Append($"| {title} | {session[$"files {name}"]} | {Own(name, "after", "base"):0} | {data[name][("after", "api")][5]} | {data[name][("after", "define-used")][5]} |\n");

    var document = Path.Combine(Provenance.Root, "docs/reuse.md");
    var text = File.ReadAllText(document);
    var result = text;
    foreach (var (name, block) in new[]
    {
        ("main", Table("json", "Newtonsoft.Json", "cs", "C# compiler")),
        ("other", Table("polly", "Polly.Core", "core", "Roslyn core")),
        ("sizes", sizes.ToString()),
        ("origin", $"Measured with `mise run reuse:measure` on {((string)session["date"]!)[..10]}: {machine["cpu"]}, {machine["cores"]} cores, {machine["memory_gb"]} GB, {machine["system"]}. SDK {session["sdk"]}. Sources: {Link("json")}, {Link("polly")} and the two compiler projects of {Link("roslyn")}. The dependency that changes is `{session["dependency"]}` with one method renamed.\n"),
    })
    {
        string begin = $"<!-- begin {name} -->\n", end = $"<!-- end {name} -->";
        var (from, to) = (result.IndexOf(begin, StringComparison.Ordinal), result.IndexOf(end, StringComparison.Ordinal));
        if (from < 0 || to < from)
            throw new Refusal($"{document}: нет места для блока {name}");
        result = result[..(from + begin.Length)] + block + result[to..];
    }
    if (!args.Contains("--check"))
        File.WriteAllText(document, result);
    else if (result != text)
        throw new Refusal($"{document}: не соответствует данным, пересоздайте: mise run reuse:report");
    Console.WriteLine(args.Contains("--check") ? "docs/reuse.md: соответствует данным" : document);
});
