#!/usr/bin/env dotnet
// Рисует HTML-отчёт: сколько агент ждёт после правки, пока соберётся код и пройдёт один тест, со стандартным .NET и с sfah.
//
// Пара полос — один случай. Масштаб у всех один. Данные готовит mise run profile:tests, формат описан у Subject.Load.
// Что рисовать, перечислено в profiling/report.json. Одни и те же данные дают тот же файл до байта.
//
//   mise run report               пересоздать docs/memory-areas.html
//   mise run report -- --check    убедиться, что он соответствует данным, ничего не записывая
//   --contents ФАЙЛ, --out ФАЙЛ   другой список таблиц и другое место
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs

using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
return Provenance.Run(() =>
{
    string Option(string name, string otherwise) => Array.IndexOf(args, name) is >= 0 and var at && at + 1 < args.Length ? args[at + 1] : Path.Combine(Provenance.Root, otherwise);
    var contents = Option("--contents", "profiling/report.json");
    var target = Option("--out", "docs/memory-areas.html");
    var page = Page.Render(JsonNode.Parse(File.ReadAllText(contents))!, Path.GetDirectoryName(Path.GetFullPath(contents))!);
    if (!args.Contains("--check"))
        File.WriteAllText(target, page);
    else if (!File.Exists(target) || File.ReadAllText(target) != page)
        throw new Refusal($"{target}: не соответствует данным, пересоздайте: mise run report");
    Console.WriteLine(args.Contains("--check") ? $"{target}: соответствует данным" : target);
});

/// <summary>Один способ в одном случае: медианы нескольких запусков. Tests — сколько из времени работал сам тест.</summary>
internal sealed record Measured(double Seconds, double Fastest, double Slowest, double Runs, double Megabytes, double Processor, double Tests)
{
    /// <summary>Память по ходу шага из .curve.tsv: секунда от начала и мегабайты компилятора, MSBuild и остального. Пусто, если кривую не записали.</summary>
    /// <summary>Сборка и тест каждого агента отдельно, по номеру агента: медианы из .parts.tsv.</summary>
    public (double Build, double Tests)[] Agents { get; init; } = [];

    public (double At, double Compiler, double Msbuild, double Other)[] Curve { get; init; } = [];
}

internal static class Subject
{
    /// <summary>Таблица .summary.tsv: way, step, seconds, min, max, runs, peak_mb, cpu_s. Рядом .parts.tsv с временем сборки и теста каждого агента. Ключ — способ и случай.</summary>
    public static Dictionary<(string Way, string Step), Measured> Load(string path, string partsPath)
    {
        var tests = Rows(partsPath).Where(row => row["tests_s"] != "").ToLookup(row => (row["way"], row["step"]), row => Number(row["tests_s"]));
        var agents = Rows(partsPath).Where(row => row["build_s"] != "").GroupBy(row => (Way: row["way"], Step: row["step"], Agent: Number(row["agent"])))
            .OrderBy(group => group.Key.Agent)
            .ToLookup(group => (group.Key.Way, group.Key.Step),
                group => (Median([.. group.Select(row => Number(row["build_s"]))]), Median([.. group.Select(row => Number(row["tests_s"]))])));
        var curve = path.Replace(".summary.tsv", ".curve.tsv");
        var curves = (File.Exists(curve) ? Rows(curve) : []).ToLookup(row => (row["way"], row["step"]),
            row => (Number(row["at"]), Number(row["compiler_mb"]), Number(row["msbuild_mb"]), Number(row["other_mb"])));
        return Rows(path).ToDictionary(row => (row["way"], row["step"]), row => new Measured(Number(row["seconds"]), Number(row["min"]), Number(row["max"]), Number(row["runs"]),
            Number(row["peak_mb"]), Number(row["cpu_s"]), Median([.. tests[(row["way"], row["step"])]])) { Curve = [.. curves[(row["way"], row["step"])]], Agents = [.. agents[(row["way"], row["step"])]] });
    }

    /// <summary>Ноль, если значений нет: у этого способа сборка и тест не разделены.</summary>
    private static double Median(double[] values)
    {
        Array.Sort(values);
        return values.Length == 0 ? 0 : (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
    }

    public static double Number(string text) => text == "" ? 0 : double.Parse(text, CultureInfo.InvariantCulture);

    public static List<Dictionary<string, string>> Rows(string path)
    {
        var lines = File.ReadAllLines(path);
        var names = lines[0].Split('\t');
        return [.. lines.Skip(1).Select(line => names.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }
}

internal static class Page
{
    private const string Title = "Software Factory at Home: C# compilation for many coding agents";
    private const string Thesis = "People move to cloud software factories for a banal reason: compilers are not good enough.";
    private static readonly string Intro = "<p>Compilers were designed for one developer with one copy of the project. You build once in a while, so waiting is fine.</p>"
        + "<p>Coding agents work differently. An agent changes a few lines, builds the code, runs a few tests, and repeats this all day. Several agents work at the same time, each in its own worktree. The worktrees are almost identical, but the compiler does not know that: it reads and checks the same code again for each of them.</p>"
        + "<p>There are tools that share work between worktrees, but they share only finished results. Build caches such as ccache or those of Bazel and Gradle store the result of a whole build step: change one line, and that step runs again. Go keeps such a cache by default. The C# compiler in .NET 10 and 11 has one too, but it is switched off by default. IntelliJ can download shared indexes: the editor is ready sooner, but your code still has to be compiled.</p>"
        + $"<p class=\"answer\"><svg viewBox=\"-12 -12 24 24\" aria-hidden=\"true\">{Icon("sfah-")}</svg><span>Software Factory at Home runs one background process, a daemon, for all worktrees. It keeps the results of compiling the first worktree in memory and reuses them for everything that is the same in the others.</span></p>";
    private const string Trust = "<section><h2 id=\"trust\">Do you not trust our compiler?</h2><p><b>Keep the standard compiler in CI.</b> We would save you little there anyway: a CI run usually starts on a clean machine, so there is nothing to reuse. Your agents get quick answers while they work, and the standard compiler still checks everything before you merge.</p></section>";

    private const string Setup = "<p>Two agents work on it at the same time. Each has its own worktree. An agent changes the code, builds it and runs one test, again and again.</p>"
        + "<p>Several agents often wait at the same moment: in 20 agent sessions that we measured, 40% of the time went to waiting for builds.</p>"
        + "<p><b>Agents need tests: code that compiles is not yet code that works. We assume that most of the time an agent only checks types and runs a small number of tests.</b></p>";
    private const double Width = 800;

    /// <summary>Из двух стандартных способов взят тот, что быстрее после правки. Второй, просто dotnet test, есть в таблице.</summary>
    private const string Stock = "dotnet-build-test", Own = "sfah-test";

    private static readonly (string Name, string Title)[] Ways = [(Stock, "Standard .NET"), (Own, "Software Factory at Home")];

    private static readonly (string Step, string Title)[] Cases =
    [
        ("both-again", "Both agents change a line in a method"),
        ("second", "An agent starts in a new worktree and changes one line"),
        ("second-public", "An agent adds a public method that all other projects can see"),
        ("both", "Both agents start from zero: nothing is built yet"),
    ];

    /// <summary>На графике только два случая: обычная правка и новый worktree. Остальные есть в таблице.</summary>
    private static readonly (string Step, string Title)[] Shown = [("both", "from zero"), ("both-again", "after an edit")];

    private static readonly (string Step, string Title)[] Steps =
    [
        ("first", "one agent, from zero"), ("second", "new worktree, one line different"), ("second-again", "one agent, a line in a method"),
        ("second-public", "one agent, new public method"), ("both", "two agents at once, from zero"), ("both-again", "two agents at once, a line in a method each"),
    ];

    public static string Render(JsonNode contents, string directory)
    {
        var (body, cloud) = ("", "");
        foreach (var subject in contents["subjects"]!.AsArray())
        {
            var path = Path.Combine(directory, (string)subject!["data"]!);
            var split = path.Replace(".summary.tsv", ".parts.tsv");
            var passport = Provenance.Load(path, split);
            if (Provenance.Outdated(passport) is { Length: > 0 } changed)
                Console.Error.WriteLine($"{Path.GetFileName(path)}: после замера изменились {string.Join(", ", changed)}");
            var data = Subject.Load(path, split);
            body += $"<section><h2 id=\"{subject["id"]}\">{Escape((string)subject["label"]!)}</h2><h3 id=\"tests\" class=\"subtitle\">Change the code, build it, run one test</h3><p>{Escape((string)subject["about"]!).Replace("nopCommerce", $"<a href=\"{Escape((string)subject["url"]!)}\">nopCommerce</a>")}</p>{Setup}"
                + $"<div class=\"chart\">{Bars(data)}</div>{(data[(Own, "both")].Curve.Length > 1 ? AreaLegend : Legend)}{Reading(data)}{Game(data, (string)subject["project"]!, passport, contents["machines"]!).Replace($"conditions\">{Escape((string)subject["project"]!)},", $"conditions\"><a href=\"{Escape((string)subject["url"]!)}\">{Escape((string)subject["project"]!)}</a>,")}"
                + $"<details><summary>All numbers and how they were measured</summary><h4>All runs</h4><p class=\"note\">Medians. Memory is the total of all processes that work for the agents. Files shared by several processes are counted once. For two agents, the time is until the later answer.</p>{Table(data)}"
                + $"<h4>Price on AWS</h4><p class=\"note\">{contents["machines"]!["aws"]!["name"]}, on demand in {contents["machines"]!["aws_region"]}, ${contents["machines"]!["aws"]!["hour"]} an hour on {contents["machines"]!["aws_date"]}. We multiply it by the processor time of the builds and tests. Agents are not included.</p>{Origin(passport)}</details></section>";
            cloud = Cloud(data);
        }
        // Текст «</» закрыл бы тег script раньше времени.
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        string Embed(JsonNode node) => node.ToJsonString(options).Replace("</", "<\\/");
        var main = $"<p class=\"thesis\">{Thesis}</p><section><h2 id=\"why\">Compilers were not designed for this</h2>{Intro}</section>{body}{Skill()}{(contents["typescript"] is { } typescript ? TypeScript(typescript, directory, contents["machines"]!) : "")}{cloud}{Trust}";
        const string Heading = "<h1 id=\"title\">Mom, can we have a software factory?</h1>";
        return $"<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>{Title}</title><style>{Fonts()}{Style}</style></head><body>"
            + $"<a class=\"skip-link\" href=\"#main-content\">Skip to content</a><header>{Heading}<p class=\"subtitle\">We have <b>Software Factory at Home</b>.</p></header>"
            + $"<nav class=\"outline\" aria-label=\"On this page\">{Outline(Heading + main)}</nav><hr><main id=\"main-content\" tabindex=\"-1\">"
            + main + "</main>"
            + $"<script>const MACHINES={Embed(contents["machines"] ?? new JsonObject())};{Script}</script></body></html>\n";
    }

    /// <summary>Главное из скилла его же словами. Абзацы берутся из файла, пропуски отмечены.</summary>
    private static string Skill()
    {
        const string name = "skills/software-factory-at-home/SKILL.md";
        var paragraphs = File.ReadAllText(Path.Combine(Provenance.Root, name)).ReplaceLineEndings("\n").Split("\n\n");
        string[] chosen = ["## Check instead of build", "While you edit", "After each edit", "    sfah check", "<...>", "## Tests", "Every change of behaviour", "<...>", "## When you still need", "- To run the program", "<...>"];
        var text = chosen.Select(start => start == "<...>" ? start : paragraphs.FirstOrDefault(p => p.StartsWith(start, StringComparison.Ordinal)) ?? throw new Refusal($"{name}: нет абзаца «{start}», поправьте выдержку в отчёте"));
        // Из списка нужны только два повода для полной сборки, остальное в нём оговорки.
        text = text.Select(p => p.StartsWith("- ", StringComparison.Ordinal) ? string.Join("\n- ", p.Split("\n- ").Take(2)) : p)
            // Переносы внутри абзаца в файле стоят по 80 знаков, на странице строка переносится сама.
            .Select(p => p.Replace("\n- ", "\r").Replace("\n  ", " ").Replace('\n', ' ').Replace("\r", "\n- "));
        return "<section><h2 id=\"skill\">The skill</h2><p>Software Factory at Home comes with a skill. It tells the agent to check types while it edits, and then to run the tests:</p>"
            + $"<pre>{Escape(string.Join("\n\n", text))}</pre></section>";
    }

    /// <summary>Оглавление собирается из заголовков самой страницы, поэтому разойтись с ними не может.</summary>
    private static string Outline(string main)
    {
        var (text, open) = ("", false);
        foreach (Match heading in Regex.Matches(main, "<h([123]) id=\"([^\"]+)\">(.*?)</h[123]>"))
        {
            var inner = heading.Groups[1].Value == "3";
            text += inner == open ? inner || text == "" ? "" : "</li>" : inner ? "<ul>" : "</ul></li>";
            text += $"<li><a href=\"#{heading.Groups[2].Value}\">{heading.Groups[3].Value}</a>{(inner ? "</li>" : "")}";
            open = inner;
        }
        return $"<ul>{text}{(open ? "</ul>" : "")}</li></ul>";
    }

    /// <summary>Одна значащая цифра: в тексте важен порядок величины.</summary>
    private static double Rough(double value) => Math.Pow(10, Math.Floor(Math.Log10(value))) is var unit ? Math.Round(value / unit) * unit : value;

    /// <summary>Что видно на графике: числа из данных, причины и слабое место.</summary>
    private static string Reading(Dictionary<(string Way, string Step), Measured> data) =>
        $"<p class=\"note\">The weak spot is a new public method in a project that all others use: {Seconds(data[(Own, "second-public")].Seconds)} instead of {Seconds(data[(Stock, "second-public")].Seconds)}.</p>";

    /// <summary>
    /// Память на n worktree сразу: постоянная часть и добавка за каждый, МБ. Добавка измерена: насколько два агента сразу занимают больше одного.
    /// Дальше двух это расчёт.
    /// </summary>
    private static (double Fixed, double Each) Load(Dictionary<(string Way, string Step), Measured> data, string way)
    {
        var first = data[(way, "first")].Megabytes;
        var each = data[(way, "both")].Megabytes - first;
        return (Math.Round(first - each), Math.Round(each));
    }

    /// <summary>Слайдер: сколько памяти займут n задач сразу, с какой рабочей машиной это сравнимо и сколько стоят их сборки и тесты на AWS. Кривой памяти в данных нет, поэтому слои ровные, высотой в пик.</summary>
    private static string Game(Dictionary<(string Way, string Step), Measured> data, string project, JsonObject passport, JsonNode machines)
    {
        var columns = string.Concat(Ways.Select((way, i) =>
        {
            var (constant, each) = Load(data, way.Name);
            // Процессорное время: в новом worktree первая сборка дороже следующих, а самая первая из всех — с нуля.
            var (zero, open, again) = (data[(way.Name, "first")].Processor, data[(way.Name, "second")].Processor, data[(way.Name, "second-again")].Processor);
            return Column(i, way.Title, way.Name == Own,
                [new JsonObject { ["fixed"] = constant, ["each"] = each, ["once"] = Math.Round(zero - open, 2), ["open"] = open, ["cpu"] = again, ["wait"] = data[(way.Name, "second-again")].Seconds, ["curve"] = new JsonArray(1, 1) }]);
        }));
        var session = passport["sessions"]!.AsArray()[^1]!;
        var machine = session["machine"]!;
        var conditions = $"{project}, .NET {((string)session["sdk"]!).Split('.')[0]}. {((string)machine["system"]!).Split(' ')[0]} VM, {machine["cores"]} cores, {Number(Subject.Number(machine["memory_gb"]!.ToString()))} GB. Extrapolated from 2 worktrees.";
        return "<h3 id=\"game\">How many tasks can you give your agents in parallel?</h3>"
            + $"<div class=\"game\">{Slider(10, conditions, columns, Ways.Length, "One test, all at once")}</div>"
            + "<p class=\"note\">Each layer is one more worktree. A dashed line is all the memory of that machine. Most are also sold with other amounts.</p><p class=\"note\">This is a calculation, and it assumes:</p><ul class=\"note\">"
            + "<li>all tasks build and test at the same moment; the time is how long one agent then waits after an edit, on 4 cores shared equally;</li>"
            + $"<li>one task is {machines["compilations_per_task"]} rounds of a build and one test: one in a new worktree, the others after an edit inside one method. A changed declaration takes longer;</li>"
            + "<li>the agents, the editor and the system need memory too, and it is not counted;</li>"
            + $"<li>an AWS machine with {machines["aws"]!["cores"]} cores costs ${(double)machines["aws"]!["hour"]!:0.00} an hour.</li></ul>";
    }

    /// <summary>Столбец под слайдером. Числа частей проекта складывает скрипт страницы.</summary>
    private static string Column(int index, string title, bool own, JsonArray numbers) =>
        $"<div class=\"load\" style=\"--column:{index + 2}\" data-parts=\"{Escape(numbers.ToJsonString())}\"><div class=\"head{(own ? " own" : "")}\"><b>{Escape(title)}</b><strong></strong></div><div class=\"foot\"><span class=\"sum\"></span><span class=\"time\"></span><span class=\"cost\"></span></div></div>";

    private static string Slider(int tasks, string conditions, string columns, int ways, string time) =>
        $"<label class=\"count\"><input type=\"range\" min=\"1\" max=\"100\" value=\"{tasks}\" aria-label=\"Tasks in parallel\"><output>{tasks}</output></label><div class=\"stage\"><div class=\"loads\" style=\"--ways:{ways};--track:{520.0 / ways:0.##}fr\"><p class=\"note conditions\">{Escape(conditions)}</p>{columns}<div class=\"foot names\"><span>Memory</span><span>{time}</span><span>AWS costs</span></div><svg viewBox=\"0 0 800 340\" aria-hidden=\"true\"></svg></div></div>";

    /// <summary>TypeScript: та же задача уже решена. Данные — проверка целиком, медианы. Кривой памяти в них нет, поэтому слои ровные, высотой в пик.</summary>
    private static string TypeScript(JsonNode subject, string directory, JsonNode machines)
    {
        var path = Path.GetFullPath(Path.Combine(directory, (string)subject["data"]!));
        var passport = Provenance.Load(path);
        var rows = Subject.Rows(path);
        double Median(string tool, string step, string column)
        {
            var values = rows.Where(row => row["tool"] == tool && row["case"] == step && row["status"] == "ok").Select(row => Subject.Number(row[column])).Order().ToArray();
            return values.Length % 2 == 1 ? values[values.Length / 2] : throw new Refusal($"{path}: {tool} {step}: нужно нечётное число прогонов");
        }
        var checkers = subject["checkers"]!.AsArray().Select(checker => (Title: (string)checker!["title"]!, Tool: (string)checker["tool"]!)).ToArray();
        var columns = string.Concat(checkers.Select((checker, i) =>
        {
            var (one, pair) = (Median(checker.Tool, "scratch", "peak_rss_mb"), Median(checker.Tool, "pair", "peak_pss_mb"));
            var each = Math.Round(pair - one);
            return Column(i, checker.Title, false,
                [new JsonObject { ["fixed"] = Math.Round(one) - each, ["each"] = each, ["once"] = 0, ["open"] = Median(checker.Tool, "second", "cpu_s"), ["cpu"] = Median(checker.Tool, "body", "cpu_s"), ["wait"] = Median(checker.Tool, "body", "seconds"), ["curve"] = new JsonArray(1, 1) }]);
        }));
        var machine = passport["sessions"]!.AsArray()[^1]!["machine"]!;
        var conditions = $"{subject["project"]}, {Number(Rough((double)subject["lines"]!))} lines of TypeScript. {((string)machine["system"]!).Split(' ')[0]} VM, {machine["cores"]} cores, {Number(Subject.Number(machine["memory_gb"]!.ToString()))} GB. Extrapolated from 2 worktrees.";
        string[] head = ["What was run", "One check", "Memory", "Two checks at once", "Memory of two"];
        var table = string.Concat(checkers.Select(checker => $"<tr><td>{Escape(checker.Title)}</td><td>{Seconds(Median(checker.Tool, "scratch", "seconds"))}</td><td>{Number(Median(checker.Tool, "scratch", "peak_rss_mb"))} MB</td><td>{Seconds(Median(checker.Tool, "pair", "seconds"))}</td><td>{Number(Median(checker.Tool, "pair", "peak_pss_mb"))} MB</td></tr>"));
        return $"<section><h2 id=\"typescript\">TypeScript already does it fine</h2><p>{subject["about"]}</p>"
            + $"<h3 id=\"typescript-game\">How many tasks that need a TypeScript check can you give?</h3><div class=\"game\">{Slider(100, conditions, columns, checkers.Length, "One check, all at once")}</div>"
            + $"<p class=\"note\">Calculated in the same way as for C#: all tasks check the code at the same moment; the time is how long one agent then waits after an edit, on 4 cores shared equally. The cost is for all checks, one task being {machines["compilations_per_task"]} of them. {subject["limits"]}</p>"
            + $"<details><summary>All numbers and how they were measured</summary><div class=\"table-wrap\"><table><thead><tr>{string.Concat(head.Select(h => $"<th>{h}</th>"))}</tr></thead><tbody>{table}</tbody></table></div>{Origin(passport)}</details></section>";
    }

    /// <summary>Возражение: чем плоха фабрика в облаке. Память взята из тех же данных, что и график.</summary>
    private static string Cloud(Dictionary<(string Way, string Step), Measured> data) =>
        "<section><h2 id=\"cloud\">What is wrong with a cloud software factory?</h2>"
        + "<p>Nothing. The work goes on when you close the lid of your laptop. And if your laptop is weak, renting a machine can be cheaper than buying a better one.</p>"
        + $"<p><b>With Software Factory at Home, you can work on more features at the same time on the same rented machine.</b> In our measurement a second worktree added {Number(Load(data, Own).Each / 1000, 1)} GB of memory instead of {Number(Load(data, Stock).Each / 1000, 1)} GB.</p></section>";

    /// <summary>IBM Plex Sans лежит внутри страницы: её открывают и пересылают одним файлом.</summary>
    private static string Fonts() => string.Concat(new[] { ("Regular", 400), ("Bold", 700) }.Select(font =>
        $"@font-face{{font-family:\"IBM Plex Sans\";font-weight:{font.Item2};src:url(data:font/woff2;base64,{Convert.ToBase64String(File.ReadAllBytes(Path.Combine(Provenance.Root, "profiling/fonts", $"IBMPlexSans-{font.Item1}.woff2")))}) format(\"woff2\")}}"));

    /// <summary>Откуда числа и как их получить снова. Всё берётся из паспорта, руками не пишется.</summary>
    private static string Origin(JsonObject passport)
    {
        var text = "";
        foreach (var session in passport["sessions"]!.AsArray().Select(s => s!.AsObject()))
        {
            var machine = session["machine"]!;
            string[] facts =
            [
                $"{((string)session["date"]!)[..10]}: {machine["cpu"]}, {machine["cores"]} cores, {machine["memory_gb"]} GB, {machine["system"]}",
                .. session.Where(p => p.Key is not ("date" or "command" or "machine" or "code" or "sources" or "files")).Select(p => $"{p.Key} {p.Value}"),
                .. session["sources"]!.AsObject().Select(p => $"{p.Key}: {p.Value}"),
                "code: " + string.Join(", ", session["code"]!.AsObject().Select(p => $"{p.Key} {((string)p.Value!)[..10]}")),
            ];
            text += $"<p class=\"note\">{Escape(string.Join("; ", facts))}</p><p class=\"note\">Repeat: <code>{Escape((string)session["command"]!)}</code></p>";
        }
        return text;
    }

    /// <summary>Цвет сравнимых чисел: лучшее зелёное, худшее красное, середина и почти равные без цвета. Меньше значит лучше.</summary>
    private static string[] Judge(params double[] values) =>
        [.. values.Select(v => values.Max() <= values.Min() * 1.05 ? "" : v <= values.Min() * 1.05 ? "good" : v == values.Max() ? "bad" : "mid")];

    private static string[] Colored(Func<double, string> show, params double[] values) =>
        [.. values.Zip(Judge(values), (v, style) => style == "" ? show(v) : $"<span class=\"{style}\">{show(v)}</span>")];

    private static string Escape(string text) => WebUtility.HtmlEncode(text);

    private static string Number(double value, int digits = 0) => value.ToString("N" + digits).Replace('-', '−');

    /// <summary>Один знак после запятой, с округлением вверх. Внутренний Round убирает погрешность двоичной дроби.</summary>
    private static string Seconds(double value) => Number(Math.Ceiling(Math.Round(value * 10, 6)) / 10, 1) + " s";

    private static string Text(double x, double y, string value, string style, string anchor = "start") =>
        $"<text class=\"{style}\" x=\"{x:F1}\" y=\"{y:F1}\" text-anchor=\"{anchor}\">{Escape(value)}</text>";

    private const string AreaLegend = "<ul class=\"legend\"><li><i style=\"background:var(--compiler)\"></i>The compiler</li><li><i style=\"background:var(--mid)\"></i>MSBuild, which plans the build</li><li><i style=\"background:var(--rest)\"></i>Tests and other processes</li></ul><p class=\"note\">Height is memory over time. The test starts at the dashed line.</p>";

    private const string Legend = "<ul class=\"legend\"><li><i style=\"background:var(--compiler)\"></i>Building</li><li><i style=\"background:var(--rest)\"></i>Running the test</li></ul><p class=\"note\">Each agent has its own row. Both rows together are as high as the memory the two took; how it divides between them was not measured.</p>";

    /// <summary>Агенты работают одновременно: у каждого своя строка от общего начала. Вместе строки высотой в пик памяти обоих.</summary>
    private static string Lanes(Measured run, double x, double floor, double scale, double height)
    {
        var lane = (height - 3) / run.Agents.Length;
        return string.Concat(run.Agents.Select((agent, i) =>
        {
            var top = floor - height + i * (lane + 3);
            return $"<rect class=\"build\" x=\"{x:F1}\" y=\"{top:F1}\" width=\"{agent.Build * scale:F1}\" height=\"{lane:F1}\"/>"
                + $"<rect class=\"test\" x=\"{x + agent.Build * scale:F1}\" y=\"{top:F1}\" width=\"{Math.Max(agent.Tests * scale - 2, 1):F1}\" height=\"{lane:F1}\"/>";
        }));
    }

    /// <summary>Площади друг на друге: компилятор снизу, над ним MSBuild, сверху остальное.</summary>
    private static string Areas(Measured run, double x, double floor, double width, double rise)
    {
        var last = run.Curve[^1].At;
        var low = run.Curve.Select(_ => 0.0).ToArray();
        var svg = "";
        foreach (var (style, value) in new (string, Func<(double At, double Compiler, double Msbuild, double Other), double>)[] { ("build", p => p.Compiler), ("msbuild", p => p.Msbuild), ("test", p => p.Other) })
        {
            var high = low.Zip(run.Curve, (under, point) => under + value(point)).ToArray();
            var top = run.Curve.Select((point, i) => $"{x + point.At / last * width:F1},{floor - high[i] * rise:F1}");
            var bottom = run.Curve.Select((point, i) => $"{x + point.At / last * width:F1},{floor - low[i] * rise:F1}").Reverse();
            svg += $"<path class=\"{style}\" d=\"M{string.Join('L', top.Concat(bottom))}Z\"/>";
            low = high;
        }
        return svg;
    }

    /// <summary>Команды замера из profiling/tests.cs, фильтр записан коротко.</summary>
    private static readonly string[] s_stock = ["$ dotnet build", "$ dotnet test --no-build --filter CanParseRequiredProductIds"];
    private static readonly string[] s_ours = ["$ sfah test --filter CanParseRequiredProductIds"];

    /// <summary>
    /// Две рамки, по одной на способ: слева агенты и их компиляторы, справа прогоны подряд. Ширина прогона это время, высота это пик памяти,
    /// под каждым выносная линия. Кривой памяти в этих замерах нет, поэтому прямоугольники ровные.
    /// </summary>
    private static string Bars(Dictionary<(string Way, string Step), Measured> data)
    {
        const double left = 140, plot = 150, frame = 100;
        var scale = (Width - left - 24) / Ways.Max(way => Shown.Sum(item => data[(way.Name, item.Step)].Seconds));
        var rise = plot / (Shown.SelectMany(item => Ways, (item, way) => data[(way.Name, item.Step)].Megabytes).Max() * 1.1);
        var (y, parts) = (58.0, Text(0, 20, "Two agents run a test at the same time. Their waiting time and memory:", "way"));
        foreach (var way in Ways)
        {
            var own = way.Name == Own;
            double top = y + 70, floor = top + plot, middle = top + plot / 2, x = left;
            parts += Text(0, y, way.Title, own ? "way own" : "way")
                + string.Concat((own ? s_ours : s_stock).Select((command, line) => Text(left, y + 34 + 19 * line, command, "command")))
                + $"<rect class=\"process{(own ? " own" : "")}\" x=\"{frame:F1}\" y=\"{y + 12:F1}\" width=\"{left + Math.Max(Shown.Sum(item => data[(way.Name, item.Step)].Seconds) * scale, (own ? s_ours : s_stock).Max(command => command.Length) * 8.5) + 16 - frame:F1}\" height=\"{plot + 124:F0}\" rx=\"6\"/>";
            foreach (var (label, side) in new[] { ("Agent 1", -1), ("Agent 2", 1) })
            {
                double from = middle + side * 40, to = own ? middle + side * 6 : from;
                parts += Agent(24, from) + Text(24, from + 30, label, "tick", "middle") + Flow(44, from, frame - 14, to);
                if (!own)
                    parts += Compiler(frame, from, way.Name);
            }
            if (own)
                parts += Compiler(frame, middle, way.Name);
            foreach (var (step, title) in Shown)
            {
                var run = data[(way.Name, step)];
                double width = run.Seconds * scale, build = (run.Seconds - run.Tests) * scale, height = run.Megabytes * rise, end = x + width;
                var others = Ways.Select(other => data[(other.Name, step)]).ToArray();
                var index = Array.FindIndex(Ways, other => other.Name == way.Name);
                string time = Judge([.. others.Select(o => o.Seconds)])[index], memory = Judge([.. others.Select(o => o.Megabytes)])[index];
                parts += (run.Curve.Length > 1 ? Areas(run, x, floor, width - 2, rise) : Lanes(run, x, floor, scale, height))
                    + Text(x + width / 2, floor - height - 8, $"{Number(run.Megabytes / 1000, 1)} GB", "value " + memory, "middle")
                    + Line("extension", x, floor + 2, x, floor + 18) + Line("extension", end - 2, floor + 2, end - 2, floor + 18)
                    + Line("arrow", x + 1, floor + 14, end - 3, floor + 14, " marker-start=\"url(#head)\" marker-end=\"url(#head)\"")
                    + Text(x + width / 2, floor + 36, Seconds(run.Seconds), "value " + time, "middle")
                    + Text(x + width / 2, floor + 56, title, "label", "middle");
                x = end;
            }
            y = floor + 104;
        }
        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" class=\"bench\" viewBox=\"0 0 {Width:F0} {y - 20:F0}\" width=\"100%\" role=\"img\" aria-label=\"Seconds and memory until the code is built and one test has passed\">"
            + "<defs><marker id=\"head\" viewBox=\"0 0 10 10\" refX=\"9\" refY=\"5\" markerWidth=\"6\" markerHeight=\"6\" orient=\"auto-start-reverse\"><path d=\"M0,0 L10,5 L0,10 z\" class=\"arrowhead\"/></marker></defs>"
            + $"{parts}</svg>";
    }

    private static string Line(string style, double x1, double y1, double x2, double y2, string extra = "") =>
        $"<line class=\"{style}\" x1=\"{x1:F1}\" y1=\"{y1:F1}\" x2=\"{x2:F1}\" y2=\"{y2:F1}\"{extra}/>";

    /// <summary>Значок агента, голова робота.</summary>
    private static string Agent(double x, double y) =>
        $"<g class=\"agent\" transform=\"translate({x:F1} {y + 3:F1}) scale(.85)\"><rect x=\"-14\" y=\"-10\" width=\"28\" height=\"21\" rx=\"6\"/><path d=\"M0,-10V-16M-18,-3V4M18,-3V4M-5,6H5\"/>"
        + "<circle cx=\"0\" cy=\"-18\" r=\"2\"/><circle cx=\"-6\" cy=\"-1\" r=\"2\"/><circle cx=\"6\" cy=\"-1\" r=\"2\"/></g>";

    private static string Flow(double x1, double y1, double x2, double y2)
    {
        var middle = (x1 + x2) / 2;
        return $"<path class=\"flow\" d=\"M{x1:F1},{y1:F1}C{middle:F1},{y1:F1} {middle:F1},{y2:F1} {x2:F1},{y2:F1}\" marker-end=\"url(#head)\"/>";
    }

    private static string Compiler(double x, double y, string run) => $"<g transform=\"translate({x:F1} {y:F1}) scale(1.2)\"><circle class=\"bg\" r=\"13\"/>{Icon(run)}</g>";

    /// <summary>Значок компилятора, 20 на 20 вокруг нуля: стандартный — шестерёнка, наш демон — дом с фабричной трубой.</summary>
    private static string Icon(string run) => run.StartsWith("sfah", StringComparison.Ordinal)
        ? "<path class=\"icon own\" d=\"M-9,9V-1L0,-9L9,-1V9ZM3,-6.3V-11H7V-2.8M-2.5,9V3H2.5V9\"/>"
        : "<path class=\"icon\" d=\"M-1.9,-6.7L-1.7,-9.9L1.7,-9.9L1.9,-6.7L3.5,-6.1L5.8,-8.2L8.2,-5.8L6.1,-3.5L6.7,-1.9L9.9,-1.7L9.9,1.7L6.7,1.9L6.1,3.5L8.2,5.8L5.8,8.2L3.5,6.1L1.9,6.7L1.7,9.9L-1.7,9.9L-1.9,6.7L-3.5,6.1L-5.8,8.2L-8.2,5.8L-6.1,3.5L-6.7,1.9L-9.9,1.7L-9.9,-1.7L-6.7,-1.9L-6.1,-3.5L-8.2,-5.8L-5.8,-8.2L-3.5,-6.1ZM3,0A3,3 0 1 1 -3,0A3,3 0 1 1 3,0Z\"/>";

    private static string Table(Dictionary<(string Way, string Step), Measured> data)
    {
        string[] head = ["What was run", "Time", "Fastest – slowest", "The test", "Most memory, MB", "Processor time", "Runs"];
        var rows = "";
        foreach (var (way, name) in new[] { (Stock, "dotnet build, then dotnet test --no-build"), ("dotnet-test", "dotnet test"), (Own, "sfah test") })
            foreach (var (step, title) in Steps)
            {
                var run = data[(way, step)];
                string[] cells = [$"{name}: {title}", Seconds(run.Seconds), $"{Seconds(run.Fastest)} – {Seconds(run.Slowest)}", run.Tests > 0 ? Seconds(run.Tests) : "—", Number(run.Megabytes), Seconds(run.Processor), Number(run.Runs)];
                rows += "<tr>" + string.Concat(cells.Select(c => $"<td>{Escape(c)}</td>")) + "</tr>";
            }
        return $"<div class=\"table-wrap\"><table><thead><tr>{string.Concat(head.Select(h => $"<th>{h}</th>"))}</tr></thead><tbody>{rows}</tbody></table></div>";
    }

    private const string Light = "--bg:#fff;--fg:#222;--muted:#555;--line:#ccc;--grid:#e4e4e4;--link:#1a0dab;--good:#0a7a2f;--mid:#8f6400;--bad:#c62828;--own:#7c3aed;--compiler:#257de0;--rest:#a9a9b0";
    private const string Dark = "--bg:#111;--fg:#ddd;--muted:#aaa;--line:#444;--grid:#2c2c2c;--link:#8ab4f8;--good:#4cd07d;--mid:#f0c541;--bad:#ff6f6f;--own:#b794ff;--compiler:#338ced;--rest:#66666e";
    private static readonly string Style = """
        :root{color-scheme:light dark;LIGHT}
        @media(prefers-color-scheme:dark){:root{DARK}}
        /* Текст стоит узкой колонкой по центру, графики и таблицы шире неё. Оглавление на широком экране справа, на узком прилипает сверху. */
        body,.bench text{font-family:"IBM Plex Sans","Helvetica Neue",Arial,sans-serif}
        body{font-size:1rem;line-height:1.6;max-width:1100px;margin:40px auto;padding:0 20px;color:var(--fg);background:var(--bg);overflow-wrap:anywhere}
        h1{font-size:2.25rem;line-height:1.2;margin:0 0 8px}h2{font-size:1.25rem}h3{font-size:1rem}h2,h3{scroll-margin-top:64px}
        hr{border:none;border-top:1px solid var(--line);margin-block:24px}a,a:visited{color:var(--link)}a:focus-visible{outline:3px solid currentColor;outline-offset:3px}
        header,.outline,hr,.thesis,section>:is(h2,h3,p,pre,ul,ol),.game .count,.legend,summary,details>:is(h4,p){max-width:50rem;margin-inline:auto}h2{margin-block:56px 8px}h3{margin-block:40px 8px}ul,ol{padding-left:20px}li{margin-bottom:6px}
        .answer{display:flex;gap:20px;align-items:center;box-sizing:border-box;margin-block:32px;padding:20px 24px;border:2px solid var(--own);border-radius:8px;font-size:1.25rem;font-weight:600;line-height:1.45}.answer svg{flex:none;width:56px;height:56px}
        .thesis{font-size:2rem;font-weight:700;line-height:1.25;margin-block:40px 8px;text-wrap:balance}
        .subtitle{font-size:1.25rem;margin-top:0}.note{color:var(--muted);margin-block:4px}ul.note{max-width:50rem;box-sizing:border-box;margin-inline:auto;padding-left:1.25rem}ul.note li{margin-block:4px}
        code{font-family:ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;font-size:.875em}
        .game .count{display:flex;align-items:center;gap:16px;margin-block:8px 24px}.game [type=range]{flex:1;height:28px;accent-color:var(--link);cursor:pointer}.game output{min-width:3ch;text-align:right;font-size:2rem;font-weight:700;line-height:1;font-variant-numeric:tabular-nums}
        /* Столбцы совпадают с координатами общего графика: 130 на шкалу и названия строк, 520 поровну на способы, 150 на машины. */
        .stage{overflow-x:auto;margin-bottom:16px}.loads{display:grid;grid-template-columns:130fr repeat(var(--ways),var(--track)) 150fr;min-width:700px;font-variant-numeric:tabular-nums}.load{display:contents}.load .head,.load .foot{grid-column:var(--column);padding-right:8px;min-width:0}
        .load .head{grid-row:1;display:flex;flex-direction:column;justify-content:flex-end}.conditions{grid-row:2;grid-column:2/-1;margin:8px 0 -12px}.foot{grid-row:4;padding-top:8px}.foot span{display:block;white-space:nowrap}.foot.names{grid-column:1;font-weight:700}.load strong{font-size:2rem;line-height:1.3}
        .loads>svg{grid-row:3;grid-column:1/-1;display:block;width:100%}.loads>svg path{fill:var(--compiler);stroke-width:.6}.loads text{font:14px "IBM Plex Sans","Helvetica Neue",Arial,sans-serif;fill:var(--muted)}.loads .full text{fill:var(--fg);font-weight:700}.loads line{stroke:var(--grid)}.loads .full line{stroke:var(--fg);stroke-dasharray:5 4}.loads .floor{stroke:var(--fg)}
        pre{box-sizing:border-box;margin-block:16px;padding:16px;border:1px solid var(--line);border-radius:6px;white-space:pre-wrap;font:.9375rem/1.5 ui-monospace,SFMono-Regular,Menlo,Consolas,monospace}
        .skip-link{position:absolute;top:8px;left:20px;padding:8px 12px;background:var(--bg);transform:translateY(-200%)}.skip-link:focus{transform:none}
        .outline{position:sticky;top:0;z-index:1;margin-top:12px;padding-block:8px;background:var(--bg)}.outline ul{display:flex;flex-wrap:wrap;column-gap:20px;margin:0;padding:0;list-style:none}.outline li{margin:0}
        .outline li ul{display:none}.outline a{display:inline-block;padding-block:4px}.outline a[aria-current]{color:var(--fg);font-weight:700}
        @media(min-width:1400px){body{max-width:min(1100px,calc(100vw - 424px))}
        .outline{position:fixed;top:40px;right:max(8px,calc(50% - 770px));background:none;box-sizing:border-box;width:180px;font-size:.9375rem;max-height:calc(100vh - 56px);margin:0;padding:4px;overflow-y:auto;line-height:1.4}
        .outline ul,.outline li ul{display:block}.outline li ul{padding-left:12px}.outline a,.outline a:visited{color:var(--muted);text-decoration:none}.outline a:hover{text-decoration:underline}
        .outline a[aria-current]{color:var(--fg)}}
        @media(max-width:480px){body{margin-block:24px;padding-inline:16px}h1{font-size:1.625rem}.thesis{font-size:1.5rem}}
        .chart{overflow-x:auto}.bench{min-width:700px}.chart,.loads{max-width:50rem;margin-inline:auto}
        .bench{display:block;margin-top:8px}.bench text{fill:var(--fg);font-size:16px;font-variant-numeric:tabular-nums}
        .bench .way{font-size:18px}.bench .value{font-size:18px;font-weight:700}.bench .label{font-size:16px;fill:var(--muted)}.bench .own{fill:var(--own);font-weight:700}.bench .build{fill:var(--compiler)}.bench .test{fill:var(--rest)}.bench .msbuild{fill:var(--mid)}.bench .tests{stroke:var(--fg);stroke-dasharray:4 3}.bench .tick{font-size:14px;fill:var(--muted)}.bench .command{font:14px ui-monospace,SFMono-Regular,Menlo,Consolas,monospace}.bench circle.bg{fill:var(--bg)}.bench .process{fill:none;stroke:var(--line);stroke-width:1.5}.bench .process.own{stroke:var(--own);stroke-width:2.5}.bench .extension,.bench .arrow{stroke:var(--fg);stroke-width:1}
        .bench .agent rect,.bench .agent path{fill:none;stroke:var(--fg);stroke-width:1.5;stroke-linecap:round}.bench .agent circle{fill:var(--fg)}.bench .flow{fill:none;stroke:var(--fg);stroke-width:1.5}.bench .arrowhead{fill:var(--fg)}.bench .icon,.bench .icon.own{fill:none}
        .icon{fill:none;stroke:var(--fg);stroke-width:1.5;stroke-linejoin:round}.icon.own{stroke:var(--own);stroke-width:2}.head b{white-space:nowrap;font-size:.95rem;font-weight:400}.head.own b{color:var(--own);font-weight:700}
        .table-wrap{width:fit-content;max-width:100%;margin-inline:auto;overflow-x:auto}.good{color:var(--good)}.mid{color:var(--mid)}.bad{color:var(--bad)}.bench .good{fill:var(--good)}.bench .mid{fill:var(--mid)}.bench .bad{fill:var(--bad)}h4{font-size:1rem;margin-block:32px 8px}.legend{display:flex;flex-wrap:wrap;gap:4px 20px;margin-block:12px 0;padding:0;list-style:none;color:var(--muted)}.legend li{margin:0}.legend i,td i{display:inline-block;width:12px;height:12px;border-radius:1px;margin-right:8px}details{margin-top:40px}details td:first-child{white-space:normal;min-width:16rem}summary{cursor:pointer}table{border-collapse:collapse;margin:8px 0 16px;white-space:nowrap;font-variant-numeric:tabular-nums}
        td,th{border-bottom:1px solid var(--line);padding:4px 0 4px 24px;text-align:right}td:first-child,th:first-child{text-align:left;padding-left:0}
        """.Replace("LIGHT", Light).Replace("DARK", Dark);
    private const string Script = """
        document.querySelectorAll('.game').forEach(game=>{const LEFT=130,STEP=520/game.querySelectorAll('.load').length,W=STEP-24,RIGHT=LEFT+496,H=338,svg=game.querySelector('.loads>svg'),input=game.querySelector('[type=range]'),still=matchMedia('(prefers-reduced-motion:reduce)').matches;
        const loads=[...game.querySelectorAll('.load')].map(l=>({l,parts:JSON.parse(l.dataset.parts)}));
        const pick=()=>loads.forEach(o=>{const sum=f=>o.parts.reduce((v,p)=>v+f(p),0);
        for(const key of ['fixed','each','once','open','cpu','wait'])o[key]=sum(p=>p[key]||0);
        o.curve=o.parts[0].curve.map((_,i,all)=>[i/(all.length-1),sum(p=>p.curve[i]*(p.fixed+p.each))/(o.fixed+o.each)])});
        const spent=(o,n)=>(o.once+n*(o.open+o.cpu*(MACHINES.compilations_per_task-1)))/3600/MACHINES.aws.cores;
        const need=(o,n)=>(o.fixed+o.each*n)/1000;let scale=0,frame=0;
        // Слои кладутся друг на друга, график у всех трёх общий: шкала слева, справа для сравнения вся память рабочих машин. Слои тоньше пяти точек рисуются без линий, иначе линии их закрывают.
        const draw=n=>{const y=gb=>H-gb/scale*H,step=[.2,.5,1,2,5,10,20,50,100].find(s=>scale/s<=6)||100;let back='',front='',layers='',seen=1e9;
        for(let gb=step;gb<scale*.97;gb+=step)back+='<line x1="'+LEFT+'" x2="'+RIGHT+'" y1="'+y(gb)+'" y2="'+y(gb)+'"/><text x="'+(LEFT-8)+'" y="'+(y(gb)+5)+'" text-anchor="end">'+(+gb.toFixed(1))+' GB</text>';
        for(const m of MACHINES.devices){if(m.gb>scale*.94||seen-y(m.gb)<20||H-y(m.gb)<8)continue;seen=y(m.gb);
        front+='<g class="full"><line x1="'+LEFT+'" x2="'+RIGHT+'" y1="'+seen+'" y2="'+seen+'"/><text x="'+(RIGHT+8)+'" y="'+(seen+5)+'">'+m.name+', '+m.gb+' GB</text></g>'}
        loads.forEach((o,j)=>{const edge=o.each/1000/scale*H<5?'none':'var(--bg)';let low=o.curve.map(()=>0);for(let k=0;k<n;k++){const top=(k?o.each:o.fixed+o.each)/1000,high=low.map((v,i)=>v+o.curve[i][1]*top);
        const line=v=>v.map((gb,i)=>(LEFT+j*STEP+o.curve[i][0]*W).toFixed(1)+','+y(gb).toFixed(2));layers+='<path opacity="'+(k%2?.7:1)+'" stroke="'+edge+'" d="M'+line(high).join('L')+'L'+line(low).reverse().join('L')+'Z"/>';low=high}});
        svg.innerHTML=back+layers+front+'<line class="floor" x1="'+LEFT+'" x2="'+RIGHT+'" y1="'+H+'" y2="'+H+'"/>'};
        const play=()=>{const n=+input.value,all=loads.map(o=>need(o,n)),low=Math.min(...all),high=Math.max(...all),goal=high*1.12;
        game.querySelector('output').textContent=n;
        loads.forEach((o,i)=>{const gb=all[i],sum=o.l.querySelector('strong');sum.textContent=gb.toFixed(1)+' GB';o.l.querySelector('.sum').textContent=(o.fixed>0?o.fixed.toLocaleString('en-US')+' MB + ':'')+o.each.toLocaleString('en-US')+' MB × '+n;sum.className=gb===low?'good':gb===high?'bad':'mid';
        const hours=spent(o,n),cost=hours*MACHINES.aws.hour,shown=l=>l.wait?Math.max(l.wait,n*l.cpu/MACHINES.aws.cores)/3600:spent(l,n),mine=shown(o),style=mine===Math.min(...loads.map(shown))?'good':mine===Math.max(...loads.map(shown))?'bad':'mid';
        const time=o.l.querySelector('.time'),price=o.l.querySelector('.cost');time.className='time '+style;price.className='cost '+style;
        time.textContent=mine>=1?mine.toFixed(1)+' hours':mine*60>=1.5?(mine*60).toFixed(mine*60<10?1:0)+' minutes':Math.round(mine*3600)+' seconds';price.textContent='$'+cost.toFixed(cost<.1?3:2)});
        cancelAnimationFrame(frame);const zoom=()=>{scale=!scale||still||Math.abs(goal-scale)<goal*.01?goal:scale+(goal-scale)*.2;draw(n);if(scale!==goal)frame=requestAnimationFrame(zoom)};zoom()};
        input.addEventListener('input',play);
        pick();play()});
        const links=[...document.querySelectorAll('.outline a')],targets=links.map(a=>document.getElementById(a.hash.slice(1)));
        const mark=()=>{const end=scrollY>0&&innerHeight+scrollY>=document.documentElement.scrollHeight-2;
        const current=end?targets.length-1:targets.findLastIndex(t=>t.getBoundingClientRect().top<=innerHeight/4);
        links.forEach((a,i)=>i===current?a.setAttribute('aria-current','location'):a.removeAttribute('aria-current'))};
        addEventListener('scroll',mark,{passive:true});addEventListener('resize',mark);mark();
        """;
}
