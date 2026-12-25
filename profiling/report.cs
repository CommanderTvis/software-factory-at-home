#!/usr/bin/env dotnet
// Рисует HTML-отчёт: чем занята память компилятора от начала компиляции до конца, у стока и у демона sfah.
//
// Каждый ряд — один способ работы двух агентов: сборка стоковым компилятором, скрипт, который только ищет ошибки, и демон.
// Масштаб у всех рядов один, ширина подписана временем компиляции. Данные готовит mise run profile:areas, формат описан у Subject.Load.
// Что рисовать, перечислено в profiling/report.json. Одни и те же данные дают тот же файл до байта.
//
//   mise run report               пересоздать docs/memory-areas.html
//   mise run report -- --check    убедиться, что он соответствует данным, ничего не записывая
//   --contents ФАЙЛ, --out ФАЙЛ   другой список таблиц и другое место
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs

using System.Globalization;
using System.Net;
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

internal sealed record Moment(double At, string Phase, Dictionary<string, double> Areas)
{
    public double Total => Areas.Values.Sum();
}

internal sealed record Scenario(List<Moment> Moments, Dictionary<string, string> Summary, double Seconds)
{
    public Moment Peak { get; } = Moments.MaxBy(m => m.Total)!;
}

internal static class Subject
{
    /// <summary>Длинная таблица: scenario, ms, phase, area, mb, shared_mb. Рядом .summary.tsv: scenario, seconds, runs, peak_mb...</summary>
    public static Dictionary<string, Scenario> Load(string path, string summaryPath)
    {
        var summaries = Rows(summaryPath).ToDictionary(row => row["scenario"]);
        var scenarios = new Dictionary<string, Scenario>();
        foreach (var rows in Rows(path).GroupBy(row => row["scenario"]))
        {
            if (!summaries.TryGetValue(rows.Key, out var summary))
                throw new Refusal($"{path}: нет сводки для {rows.Key}");
            var moments = rows.GroupBy(row => Number(row["ms"])).OrderBy(g => g.Key).Select(g => new Moment(
                g.Key / 1000,
                g.First()["phase"],
                // У отдельного процесса в mb входит и первый, который жив и простаивает. Рисуется только свой.
                g.ToDictionary(Area, row => Number(row["mb"]) - (rows.Key.Contains("-own", StringComparison.Ordinal) ? Number(row["shared_mb"]) : 0)))).ToList();
            // Состав снят отдельными запусками, поэтому ход растянут до медианы времени.
            var seconds = Number(summary["seconds"]);
            var last = moments[^1].At is > 0 and var end ? end : 1;
            scenarios[rows.Key] = new([.. moments.Select(m => m with { At = m.At * seconds / last })], summary, seconds);
        }
        return scenarios;

        string Area(Dictionary<string, string> row) => Page.Areas.ContainsKey(row["area"]) ? row["area"] : throw new Refusal($"{path}: неизвестная область {row["area"]}");
    }

    public static double Number(string text) => text == "" ? 0 : double.Parse(text, CultureInfo.InvariantCulture);

    private static List<Dictionary<string, string>> Rows(string path)
    {
        var lines = File.ReadAllLines(path);
        var names = lines[0].Split('\t');
        return [.. lines.Skip(1).Select(line => names.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }
}

internal static class Page
{
    private const string Title = "Software Factory at Home: C# compilation for many coding agents";
    private const string Subtitle = "C# compilation for many coding agents, compared with the standard compiler";
    private const string Thesis = "People move to cloud software factories for a banal reason: compilers are not good enough.";
    private static readonly string Intro = "<p>Compilers were designed for one developer with one copy of the project. You write code for a while, build, fix the errors and go on. Builds are rare, so waiting for them is fine.</p>"
        + "<p>Coding agents work differently. An agent changes a few lines, asks whether the code still compiles, and repeats this all day. Several agents work at the same time, each in its own worktree. The worktrees are almost identical, but the compiler does not know that: it reads and checks the same code again for each of them.</p>"
        + "<p>There are tools that share work between worktrees, but they share only finished results. Build caches such as ccache or those of Bazel and Gradle store the result of a whole build step: change one line, and that step runs again. Go keeps such a cache by default. The C# compiler in .NET 10 and 11 has one too, but it is switched off by default. IntelliJ can download shared indexes: the editor is ready sooner, but your code still has to be compiled.</p>"
        + $"<p class=\"answer\"><svg viewBox=\"-12 -12 24 24\" aria-hidden=\"true\">{Icon("sfah-")}</svg><span>Software Factory at Home runs one background process, a daemon, for all worktrees. It keeps the results of compiling the first worktree in memory and reuses them for everything that is the same in the others.</span></p>";
    private const string Trust = "<section><h2 id=\"trust\">Do you not trust our compiler?</h2><p><b>Keep the standard compiler in CI.</b> We would save you little there anyway: a CI run usually starts on a clean machine, so there is nothing to reuse. Your agents get quick answers while they work, and the standard compiler still checks everything before you merge.</p></section>";

    private const string Setup = "Two agents work on it one after the other. Each has its own worktree, and the worktrees differ by one line. We compare three ways to find out whether the code still compiles: a full build, a script that only looks for errors, and Software Factory at Home. We wrote the script ourselves, because the standard compiler has no such option.";
    private const double Pad = 4, Agents = 100, Axis = 56, Gap = 150, Width = 1100, Plot = 170;

    // Снизу вверх. Цвет закреплён за областью: у серых нет объектов, которые можно переиспользовать.
    public static readonly OrderedDictionary<string, string> Areas = new()
    {
        ["runtime"] = "The compiler program itself",
        ["text"] = "Source code, read and parsed",
        ["trees"] = "Structure of the code",
        ["metadata"] = "Libraries the project uses",
        ["symbols"] = "Types and members of the project",
        ["bodies"] = "Checking the code inside methods",
        ["emit"] = "The DLL being written",
        ["other"] = "Everything else in use",
        ["garbage"] = "Not in use: garbage and spare space",
    };

    /// <summary>Способ работы двух агентов. Runs — их запуски по порядку. Frames — подписи рамок: у каждого агента своя работа или одна рамка на двоих, где работа общая.</summary>
    private sealed record Way(string Title, string Note, string Short, string[] Runs, string Second, string[] Frames)
    {
        public bool Shared => Frames.Length == 1;
    }

    private const string Again = "second worktree: everything again";

    private sealed record Figure(string Title, string Note, Way[] Ways)
    {
        public IEnumerable<string> Scenarios => Ways.SelectMany(way => way.Runs).Distinct();
    }

    private static readonly Figure[] Figures =
    [
        new("Does it still compile?", "After an edit, this is all an agent needs to know.",
        [
            new("1. Standard compiler, full build", "You pay for what the agent does not need.", "Full build", ["stock-root", "stock-worktree"], Again, ["build of agent 1", "build of agent 2"]),
            new("2. Standard compiler with a script that only looks for errors", "You still pay for every worktree.", "With a script", ["stock-root-noemit", "stock-worktree-own-noemit"], Again, ["check of agent 1", "check of agent 2"]),
            new("3. Software Factory at Home", "One daemon for both agents. The second worktree costs only the difference.", "Software Factory at Home", ["sfah-root", "sfah-worktree"], "second worktree", ["one daemon"]),
        ]),
        new("When you do need a full build", "An agent needs one only to run tests or to ship an artifact. Here both compilers write a DLL and run code analyzers.",
        [
            new("Standard compiler", "You pay for every worktree.", "Standard compiler", ["stock-root", "stock-worktree"], Again, ["build of agent 1", "build of agent 2"]),
            new("Software Factory at Home", "The second worktree reuses a part of the work.", "Software Factory at Home", ["sfah-build-root", "sfah-build-worktree"], "second worktree", ["one daemon"]),
        ]),
    ];

    private static readonly Dictionary<string, string> Names = new()
    {
        ["stock-root"] = "Standard compiler, full build, first worktree", ["stock-worktree"] = "Standard compiler, full build, second worktree", ["stock-worktree-own"] = "Standard compiler started anew, full build, second worktree",
        ["stock-root-noemit"] = "Standard compiler, errors only, first worktree", ["stock-worktree-noemit"] = "Standard compiler, errors only, second worktree", ["stock-worktree-own-noemit"] = "Standard compiler, errors only, second process",
        ["sfah-root"] = "Software Factory at Home, errors only, first worktree", ["sfah-worktree"] = "Software Factory at Home, errors only, second worktree",
        ["sfah-build-root"] = "Software Factory at Home, full build, first worktree", ["sfah-build-worktree"] = "Software Factory at Home, full build, second worktree",
    };

    public static string Render(JsonNode contents, string directory)
    {
        var outline = "<li><a href=\"#why\">Why</a></li>";
        var body = "";
        var cloud = "";
        var zones = new JsonArray();
        foreach (var subject in contents["subjects"]!.AsArray())
        {
            var path = Path.Combine(directory, (string)subject!["data"]!);
            var summary = Path.ChangeExtension(path, ".summary.tsv");
            var passport = Provenance.Load(path, summary);
            if (Provenance.Outdated(passport) is { Length: > 0 } changed)
                Console.Error.WriteLine($"{Path.GetFileName(path)}: после замера изменились {string.Join(", ", changed)}");
            var data = Subject.Load(path, summary);
            if (cloud == "")
                cloud = Cloud(data, passport);
            var id = Path.GetFileNameWithoutExtension(path);
            var entries = "";
            var numbers = "";
            body += $"<section><h2 id=\"{id}\">Project: {Escape((string)subject["label"]!)}</h2><p>{Escape(string.Join(" ", (string?)subject["about"], Files(passport), Setup))}</p>{Result(data)}{((string?)subject["version"] is { } version ? $"<p>{Escape(version)}</p>" : "")}";
            foreach (var figure in Figures)
            {
                // Первая картинка рисуется всегда, с пустыми местами вместо того, что не измерено. Остальные только целиком.
                if (figure != Figures[0] && !figure.Scenarios.All(data.ContainsKey))
                    continue;
                var (svg, found) = Draw(data, figure);
                zones.Add(found);
                var place = $"{id}-{Array.IndexOf(Figures, figure) + 1}";
                entries += $"<li><a href=\"#{place}\">{Escape(figure.Title)}</a></li>";
                body += $"<h3 id=\"{place}\">{Escape(figure.Title)}</h3><p>{Escape(figure.Note)}{(figure == Figures[1] ? Build(data) : "")}</p><div class=\"chart\">{svg}</div>{Legend(data, figure)}";
                if (figure == Figures[0] && contents["machines"] is { } machines && figure.Scenarios.All(name => data.TryGetValue(name, out var scenario) && scenario.Summary.GetValueOrDefault("cpu_s") is { Length: > 0 }))
                {
                    body += Game(data, figure, machines);
                    entries += "<li><a href=\"#game\">How many tasks in parallel?</a></li>";
                }
                numbers += $"<h4>{Escape(figure.Title)}</h4>{Price(data, figure)}{Breakdown(data, figure)}";
            }
            body += $"<details><summary>All numbers and how they were measured</summary>{numbers}<h4>All runs</h4><p class=\"note\">For rows with several runs, the middle result is shown. For the second process, memory includes the first one, which is still there. What the memory is spent on was recorded in separate runs, so the highest points in the charts are not exactly the same.</p>{Table(data)}{(contents["machines"] is { } used ? $"<h4>Price on AWS</h4><p class=\"note\">{used["aws"]!["name"]}, on demand in {used["aws_region"]}, ${used["aws"]!["hour"]} an hour on {used["aws_date"]}. We multiply it by the processor time of the compilations. Agents and tests are not included.</p>" : "")}{Origin(passport)}</details></section>";
            outline += $"<li><a href=\"#{id}\">{Escape(Capital((string)subject["label"]!))}</a><ul>{entries}</ul></li>";
        }
        outline += "<li><a href=\"#skill\">The skill</a></li>";
        if (cloud != "")
            outline += "<li><a href=\"#cloud\">In the cloud</a></li>";
        outline += "<li><a href=\"#trust\">In CI</a></li>";
        // Текст «</» закрыл бы тег script раньше времени.
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        string Embed(JsonNode node) => node.ToJsonString(options).Replace("</", "<\\/");
        var areas = new JsonObject(Areas.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value)));
        return $"<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>{Title}</title><style>{Fonts()}{Style}</style></head><body>"
            + $"<a class=\"skip-link\" href=\"#main-content\">Skip to content</a><header><h1>Software Factory at Home</h1><p class=\"subtitle\">{Subtitle}</p></header>"
            + $"<nav class=\"outline\" aria-label=\"On this page\"><ul>{outline}</ul></nav><hr><main id=\"main-content\" tabindex=\"-1\">"
            + $"<p class=\"thesis\">{Thesis}</p><section><h2 id=\"why\">Compilers were not designed for this</h2>{Intro}</section>{body}{Skill()}{cloud}{Trust}</main>"
            + $"<div id=\"tip\"></div><script>const AREAS={Embed(areas)},ZONES={Embed(zones)},MACHINES={Embed(contents["machines"] ?? new JsonObject())};{Script}</script></body></html>\n";
    }

    /// <summary>Главное из скилла его же словами. Абзацы берутся из файла, пропуски отмечены.</summary>
    private static string Skill()
    {
        const string name = "skills/software-factory-at-home/SKILL.md";
        var paragraphs = File.ReadAllText(Path.Combine(Provenance.Root, name)).ReplaceLineEndings("\n").Split("\n\n");
        string[] chosen = ["## Check instead of build", "Only type-check", "After each edit", "    sfah check", "<...>", "## When you still need", "- To run the code or tests", "<...>"];
        var text = chosen.Select(start => start == "<...>" ? start : paragraphs.FirstOrDefault(p => p.StartsWith(start, StringComparison.Ordinal)) ?? throw new Refusal($"{name}: нет абзаца «{start}», поправьте выдержку в отчёте"));
        // Из списка нужны только два повода для полной сборки, остальное в нём оговорки.
        text = text.Select(p => p.StartsWith("- ", StringComparison.Ordinal) ? string.Join("\n- ", p.Split("\n- ").Take(2)) : p)
            // Переносы внутри абзаца в файле стоят по 80 знаков, на странице строка переносится сама.
            .Select(p => p.Replace("\n- ", "\r").Replace("\n  ", " ").Replace('\n', ' ').Replace("\r", "\n- "));
        return "<section><h2 id=\"skill\">What we tell the agent</h2><p>Software Factory at Home comes with a skill. It tells the agent to only check the code while it works:</p>"
            + $"<pre>{Escape(string.Join("\n\n", text))}</pre></section>";
    }

    private static string Files(JsonObject passport) =>
        passport["sessions"]!.AsArray()[^1]!["files"] is { } files ? $"It has {Number(Subject.Number(files.ToString()))} source files." : "";

    /// <summary>Во что способ обходится: ожидание, процессор и память. Память двух процессов — расчёт, одновременно они не запускались.</summary>
    private static string Price(Dictionary<string, Scenario> data, Figure figure)
    {
        if (!figure.Scenarios.All(name => data.TryGetValue(name, out var scenario) && scenario.Summary.GetValueOrDefault("cpu_s") is { Length: > 0 }))
            return "";
        static bool Ours(Way way) => way.Runs[0].StartsWith("sfah-", StringComparison.Ordinal);
        string[] Column(Func<double, string> show, Func<Way, double> value) => Colored(show, [.. figure.Ways.Select(value)]);
        var first = Column(Seconds, way => data[way.Runs[0]].Seconds);
        var second = Column(Seconds, way => data[way.Runs[1]].Seconds);
        var processor = Column(Seconds, way => way.Runs.Sum(name => Subject.Number(data[name].Summary["cpu_s"])));
        var memory = Column(gb => Number(gb, 1) + " GB", way => Load(data, way) is var (fixedMb, each) ? (fixedMb + 2 * each) / 1000 : 0);
        var rows = string.Concat(figure.Ways.Select((way, i) =>
            $"<tr><td>{Escape(way.Title)}</td><td>{first[i]}</td><td>{second[i]}</td><td>{processor[i]}</td><td>{(Ours(way) ? "" : "about ")}{memory[i]}</td></tr>"));
        string[] head = ["What it costs", "Agent 1 waits", "Agent 2 waits", "Processor time, both", "Memory if both run at once"];
        return $"<div class=\"table-wrap price\"><table><thead><tr>{string.Concat(head.Select(h => $"<th>{h}</th>"))}</tr></thead><tbody>{rows}</tbody></table></div>"
            + (figure != Figures[0] ? "" : "<p class=\"note\">Memory of the full build is calculated: a second compilation inside the same process. For Software Factory at Home it is the highest point measured with the second agent starting after the first. If both really start at once, they also share the processor cores and wait longer.</p>");
    }

    /// <summary>
    /// Память на n worktree сразу: постоянная часть и добавка за каждый, МБ. Прямая проверена на eShop: там она держится до 16 worktree у стока и до 30 у нас.
    /// Демон и отдельные процессы измерены: добавка — второй worktree. У сборки общий процесс, вместе сборки не мерились:
    /// добавка — самое большое, что одна сборка держит сама, без программы компилятора и мусора.
    /// </summary>
    private static (double Fixed, double Each) Load(Dictionary<string, Scenario> data, Way way)
    {
        var (first, second) = (data[way.Runs[0]], data[way.Runs[1]]);
        var each = way.Runs[1].Contains("-own", StringComparison.Ordinal) ? second.Peak.Total
            : way.Runs[0].StartsWith("sfah-", StringComparison.Ordinal) ? second.Peak.Total - first.Peak.Total
            : first.Moments.Max(m => m.Total - m.Areas.GetValueOrDefault("garbage") - m.Areas.GetValueOrDefault("runtime"));
        return (Math.Round(first.Peak.Total - each), Math.Round(each));
    }

    /// <summary>Слайдер: сколько памяти займут n задач сразу, на какой макбук это не влезет и сколько стоят их компиляции на AWS.</summary>
    private static string Game(Dictionary<string, Scenario> data, Figure figure, JsonNode machines)
    {
        var rows = string.Concat(figure.Ways.Select((way, i) =>
        {
            var (constant, each) = Load(data, way);
            var first = data[way.Runs[0]];
            // Форма кривой одна на все слои: доля времени и доля пика.
            var curve = first.Moments.Where((_, at) => at % Math.Max(1, first.Moments.Count / 60) == 0 || at == first.Moments.Count - 1)
                .Select(m => $"{m.At / first.Seconds:0.###},{m.Total / first.Peak.Total:0.###}");
            // Процессорное время одной компиляции в worktree, где агент работает. У демона сверху один раз первая проверка.
            double Processor(string run) => Subject.Number(data[run].Summary["cpu_s"]);
            var once = way.Runs[0].StartsWith("sfah-", StringComparison.Ordinal) ? Processor(way.Runs[0]) : 0;
            return $"<div class=\"load\" style=\"--column:{i + 2}\" data-once=\"{once:0.##}\" data-cpu=\"{Processor(way.Runs[1]):0.##}\" data-fixed=\"{constant:F0}\" data-each=\"{each:F0}\" data-curve=\"{string.Join(' ', curve)}\"><div class=\"head\"><b>{Escape(way.Title)}</b><strong></strong></div><div class=\"foot\"><span>{Number(constant)} MB + {Number(each)} MB × <output>n</output></span><span class=\"time\"></span><span class=\"cost\"></span></div></div>";
        }));
        return "<h3 id=\"game\">How many tasks can you give your agents in parallel?</h3>"
            + "<div class=\"game\"><label><input type=\"range\" min=\"1\" max=\"100\" value=\"10\" aria-label=\"Tasks in parallel\"><output>10</output></label><div class=\"stage\"><div class=\"loads\">" + rows + "<div class=\"foot names\"><span>Memory</span><span>Compiling takes</span><span>AWS costs</span></div><svg viewBox=\"0 0 1100 340\" aria-hidden=\"true\"></svg></div></div></div>"
            + "<p class=\"note\">Each layer is one more worktree. This is a calculation, and it assumes:</p><ul class=\"note\">"
            + "<li>all tasks check the code at the same moment;</li>"
            + $"<li>one task is {machines["compilations_per_task"]} compilations, each after an edit inside one method. A new file or a changed declaration takes us longer;</li>"
            + $"<li>{machines["reserved_gb"]} GB of a MacBook are left for everything else. The agents themselves are not counted;</li>"
            + $"<li>an AWS machine with {machines["aws"]!["cores"]} cores costs ${(double)machines["aws"]!["hour"]!:0.00} an hour.</li></ul>";
    }

    /// <summary>Возражение: чем плоха фабрика в облаке. Ответ опирается на процессорное время второго worktree.</summary>
    private static string Cloud(Dictionary<string, Scenario> data, JsonObject passport)
    {
        if (!Figures[0].Scenarios.All(name => data.TryGetValue(name, out var scenario) && scenario.Summary.GetValueOrDefault("cpu_s") is { Length: > 0 }))
            return "";
        var processor = Colored(Seconds, [.. new[] { "stock-worktree", "stock-worktree-own-noemit", "sfah-worktree" }.Select(name => Subject.Number(data[name].Summary["cpu_s"]))]);
        var machine = passport["sessions"]![0]!["machine"]!;
        return "<section><h2 id=\"cloud\">What is wrong with a cloud software factory?</h2>"
            + "<p>Nothing. The work goes on when you close the lid of your laptop. And if your laptop is weak, renting a machine can be cheaper than buying a better one.</p>"
            + "<p><b>With Software Factory at Home, you can work on more features at the same time on the same rented machine, as long as the agents mostly check the code and rarely need a full build.</b> "
            + $"The measurements on this page come from a machine with {machine["cores"]} processor cores and {Number(Subject.Number(machine["memory_gb"]!.ToString()))} GB of memory. There, checking one more worktree took {processor[0]} of processor time with a full build, {processor[1]} with a script and {processor[2]} with Software Factory at Home.</p>"
            + "<p>How many more features depends on how the agents work. We calculated it for another project, eShop, also with an earlier version. Agents that check often gain the most. For agents that check only ten times an hour we could not show a gain. If one check in ten is a full build, for example to run tests, most of the gain is lost.</p></section>";
    }

    /// <summary>IBM Plex Sans лежит внутри страницы: её открывают и пересылают одним файлом.</summary>
    private static string Fonts() => string.Concat(new[] { ("Regular", 400), ("Bold", 700) }.Select(font =>
        $"@font-face{{font-family:\"IBM Plex Sans\";font-weight:{font.Item2};src:url(data:font/woff2;base64,{Convert.ToBase64String(File.ReadAllBytes(Path.Combine(Provenance.Root, "profiling/fonts", $"IBMPlexSans-{font.Item1}.woff2")))}) format(\"woff2\")}}"));

    /// <summary>Главный вывод словами, при равной работе. Числа берутся из данных.</summary>
    private static string Result(Dictionary<string, Scenario> data)
    {
        if (!Figures[0].Scenarios.All(data.ContainsKey))
            return "";
        string[] Times(params string[] names) => Colored(Seconds, [.. names.Select(name => data[name].Seconds)]);
        var second = Times("stock-worktree", "stock-worktree-own-noemit", "sfah-worktree");
        var first = Times("stock-root", "stock-root-noemit", "sfah-root");
        return $"<p><b>The second agent waits {second[0]} for a full build, {second[1]} with a script and {second[2]} with Software Factory at Home.</b> For the first agent there is nothing to reuse yet: our first check takes {first[2]}, against {first[0]} for a full build and {first[1]} with a script.</p>";
    }

    /// <summary>Вывод про полную сборку: первый worktree у нас медленнее, второй быстрее.</summary>
    private static string Build(Dictionary<string, Scenario> data)
    {
        string[] Times(params string[] names) => Colored(Seconds, [.. names.Select(name => data[name].Seconds)]);
        var second = Times("stock-worktree", "sfah-build-worktree");
        var first = Times("stock-root", "sfah-build-root");
        return $" <b>The second agent waits {second[0]} with the standard compiler and {second[1]} with Software Factory at Home.</b> The first agent waits {first[0]} and {first[1]}.";
    }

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
        [.. values.Select(v => values.Max() <= values.Min() * 1.05 ? "" : v == values.Min() ? "good" : v == values.Max() ? "bad" : "mid")];

    private static string[] Colored(Func<double, string> show, params double[] values) =>
        [.. values.Zip(Judge(values), (v, style) => style == "" ? show(v) : $"<span class=\"{style}\">{show(v)}</span>")];

    /// <summary>Цвета времени и пика памяти на графике. Способы сравниваются отдельно на первом и на втором worktree.</summary>
    private static Dictionary<string, (string Time, string Peak)> Marks(Dictionary<string, Scenario> data, Figure figure)
    {
        var marks = new Dictionary<string, (string, string)>();
        if (!figure.Scenarios.All(data.ContainsKey))
            return marks;
        for (var i = 0; i < 2; i++)
        {
            var times = Judge([.. figure.Ways.Select(way => data[way.Runs[i]].Seconds)]);
            // Ко второму worktree у отдельных процессов память складывается: первый ещё жив.
            var peaks = Judge([.. figure.Ways.Select(way => !way.Runs[i].Contains("-own", StringComparison.Ordinal) ? data[way.Runs[i]].Peak.Total : way.Runs.Take(i + 1).Sum(run => data[run].Peak.Total))]);
            foreach (var (way, time, peak) in figure.Ways.Zip(times, peaks))
                marks[way.Runs[i]] = (time, peak);
        }
        return marks;
    }

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private static string Escape(string text) => WebUtility.HtmlEncode(text);

    private static string Number(double value, int digits = 0) => value.ToString("N" + digits).Replace('-', '−');

    private static string Seconds(double value) => Number(value, value >= 100 ? 0 : value >= 1 ? 1 : 2) + " s";

    private static string Text(double x, double y, string value, string style, string anchor = "start") =>
        $"<text class=\"{style}\" x=\"{x:F1}\" y=\"{y:F1}\" text-anchor=\"{anchor}\">{Escape(value)}</text>";

    private static string Line(string style, double x1, double y1, double x2, double y2, string extra = "") =>
        $"<line class=\"{style}\" x1=\"{x1:F1}\" y1=\"{y1:F1}\" x2=\"{x2:F1}\" y2=\"{y2:F1}\"{extra}/>";

    private static (string Svg, JsonArray Zones) Draw(Dictionary<string, Scenario> data, Figure figure)
    {
        double Time(string name) => data.TryGetValue(name, out var scenario) ? scenario.Seconds : 0;
        double Breaks(Way way) => way.Shared ? 0 : Gap * (way.Runs.Length - 1);
        var limit = figure.Scenarios.Where(data.ContainsKey).Max(name => data[name].Peak.Total) * 1.12;
        const double left = Pad + Agents + Axis;
        // Справа 40 точек на подписи короткого второго worktree.
        const double free = Width - Pad - left - 40;
        var sx = figure.Ways.Where(way => way.Runs.Any(data.ContainsKey)).Min(way => (free - Breaks(way)) / way.Runs.Sum(Time));
        var sy = Plot / limit;
        var y = 18.0;
        var parts = new List<string>();
        var zones = new JsonArray();
        var marks = Marks(data, figure);
        foreach (var way in figure.Ways)
        {
            parts.Add(Text(Pad, y, way.Title, "way"));
            parts.Add(Text(Pad, y + 23, way.Note, "lead"));
            double top = y + 74, middle = top + Plot / 2;
            // Стрелка везде значит одно: агент просит скомпилировать. Где работа общая, оба агента сходятся в одну точку.
            if (way.Shared)
            {
                Scale(left, left + Math.Max(way.Runs.Sum(Time) * sx, 150), top, sy, limit, parts, numbers: true);
                Panel(data, way.Runs, left, top, sx, sy, parts, zones, ["first worktree", way.Second], way.Frames[0], left - Axis + 8, marks);
                foreach (var (label, side) in new[] { ("Agent 1", -1), ("Agent 2", 1) })
                {
                    Agent(Pad + 20, middle + side * 44, label, parts);
                    Flow(Pad + 44, middle + side * 44, left - Axis - 11, middle + side * 6, parts);
                }
                Compiler(left - Axis + 8, middle, way.Runs[0], parts);
            }
            else
            {
                var x = left;
                foreach (var (run, i) in way.Runs.Select((run, i) => (run, i)))
                {
                    var span = Math.Max(Time(run) * sx, 150);
                    var edge = i == 0 ? x - Axis + 8 : x - 24;
                    Scale(x, x + span, top, sy, limit, parts, numbers: i == 0);
                    Panel(data, [run], x, top, sx, sy, parts, zones, [i == 0 ? "first worktree" : way.Second], way.Frames[i], edge, marks);
                    var from = i == 0 ? Pad + 20 : x - Gap + 44;
                    Agent(from, middle, $"Agent {i + 1}", parts);
                    Flow(from + 24, middle, edge - 19, middle, parts);
                    Compiler(edge, middle, run, parts);
                    x += span + Gap;
                }
            }
            y = top + Plot + 108;
        }
        var height = y - 24;
        const double width = Width;
        var head = $"<svg xmlns=\"http://www.w3.org/2000/svg\" class=\"bench\" viewBox=\"0 0 {width:F0} {height:F0}\" width=\"100%\" role=\"img\" aria-label=\"Compiler memory areas over time\">"
            + "<defs><marker id=\"head\" viewBox=\"0 0 10 10\" refX=\"9\" refY=\"5\" markerWidth=\"6\" markerHeight=\"6\" orient=\"auto-start-reverse\"><path d=\"M0,0 L10,5 L0,10 z\" class=\"arrowhead\"/></marker></defs>"
            + $"<rect class=\"bg\" width=\"{width:F0}\" height=\"{height:F0}\"/>";
        return (head + string.Concat(parts) + "<line class=\"cursor\" visibility=\"hidden\"/></svg>", zones);
    }

    /// <summary>Значок компилятора, 20 на 20 вокруг нуля: стандартный — шестерёнка, наш демон — дом с фабричной трубой.</summary>
    private static string Icon(string run) => run.StartsWith("sfah-", StringComparison.Ordinal)
        ? "<path class=\"icon\" d=\"M-9,9V-1L0,-9L9,-1V9ZM3,-6.3V-11H7V-2.8M-2.5,9V3H2.5V9\"/>"
        : "<path class=\"icon\" d=\"M-1.9,-6.7L-1.7,-9.9L1.7,-9.9L1.9,-6.7L3.5,-6.1L5.8,-8.2L8.2,-5.8L6.1,-3.5L6.7,-1.9L9.9,-1.7L9.9,1.7L6.7,1.9L6.1,3.5L8.2,5.8L5.8,8.2L3.5,6.1L1.9,6.7L1.7,9.9L-1.7,9.9L-1.9,6.7L-3.5,6.1L-5.8,8.2L-8.2,5.8L-6.1,3.5L-6.7,1.9L-9.9,1.7L-9.9,-1.7L-6.7,-1.9L-6.1,-3.5L-8.2,-5.8L-5.8,-8.2L-3.5,-6.1ZM3,0A3,3 0 1 1 -3,0A3,3 0 1 1 3,0Z\"/>";

    /// <summary>Компилятор стоит на рамке своего процесса, в него упирается стрелка агента.</summary>
    private static void Compiler(double x, double y, string run, List<string> parts) =>
        parts.Add($"<g transform=\"translate({x:F1} {y:F1}) scale(1.2)\"><circle class=\"bg\" r=\"14\"/>{Icon(run)}</g>");

    /// <summary>Значок агента, голова робота, и подпись под ним.</summary>
    private static void Agent(double x, double y, string label, List<string> parts)
    {
        parts.Add($"<g class=\"agent\" transform=\"translate({x:F1} {y:F1})\"><rect x=\"-14\" y=\"-10\" width=\"28\" height=\"21\" rx=\"6\"/><path d=\"M0,-10V-16M-18,-3V4M18,-3V4M-5,6H5\"/>"
            + "<circle cx=\"0\" cy=\"-18\" r=\"2\"/><circle cx=\"-6\" cy=\"-1\" r=\"2\"/><circle cx=\"6\" cy=\"-1\" r=\"2\"/></g>");
        parts.Add(Text(x, y + 31, label, "label", "middle"));
    }

    private static void Flow(double x1, double y1, double x2, double y2, List<string> parts)
    {
        var middle = (x1 + x2) / 2;
        parts.Add($"<path class=\"flow\" d=\"M{x1:F1},{y1:F1}C{middle:F1},{y1:F1} {middle:F1},{y2:F1} {x2:F1},{y2:F1}\" marker-end=\"url(#head)\"/>");
    }

    /// <summary>Линии шкалы памяти и, если нужно, её числа слева.</summary>
    private static void Scale(double left, double right, double top, double sy, double limit, List<string> parts, bool numbers)
    {
        var step = new[] { 50, 100, 200, 250, 500, 1000, 2000 }.First(s => limit / s <= 6);
        for (var mb = 0; mb <= limit; mb += step)
        {
            parts.Add(Line("grid", left, top + Plot - mb * sy, right, top + Plot - mb * sy));
            if (numbers)
                parts.Add(Text(left - 6, top + Plot - mb * sy + 4, Number(mb), "tick", "end"));
        }
        if (numbers)
            parts.Add(Text(left - 6, top - 10, "MB", "tick", "end"));
    }

    /// <summary>График в подписанной рамке: сценарии идут подряд, под каждым выносная линия с временем.</summary>
    private static void Panel(Dictionary<string, Scenario> data, string[] names, double left, double top, double sx, double sy, List<string> parts, JsonArray zones, string[] labels, string process, double edge, Dictionary<string, (string Time, string Peak)> marks)
    {
        var floor = top + Plot;
        var known = names.Where(data.ContainsKey).ToArray();
        var width = known.Sum(name => data[name].Seconds) * sx;
        if (known.Length == 0)
        {
            parts.Add($"<rect class=\"missing\" x=\"{left:F1}\" y=\"{top:F1}\" width=\"150\" height=\"{Plot:F0}\"/>");
            parts.Add(Text(left + 75, top + Plot / 2, "not measured yet", "label", "middle"));
            return;
        }
        // Подпись короткого последнего worktree шире его самого, рамка обходит и её.
        var last = left + width - data[known[^1]].Seconds * sx / 2 + labels[Array.IndexOf(names, known[^1])].Length * 3.7;
        parts.Add($"<rect class=\"process\" x=\"{edge:F1}\" y=\"{top - 34:F1}\" width=\"{Math.Max(left + width, last) + 8 - edge:F1}\" height=\"{Plot + 92:F0}\" rx=\"6\"/>");
        parts.Add(Text(left, top - 14, process, "name"));
        var x0 = left;
        foreach (var name in known)
        {
            var scenario = data[name];
            var moments = scenario.Moments;
            var x1 = x0 + scenario.Seconds * sx;
            double[] xs = [.. moments.Select(m => x0 + m.At * sx)];
            var low = new double[moments.Count];
            foreach (var area in Areas.Keys)
            {
                double[] high = [.. low.Zip(moments, (v, m) => v + m.Areas.GetValueOrDefault(area))];
                if (moments.Any(m => m.Areas.GetValueOrDefault(area) > 0))
                    parts.Add(Shape("area", $"var(--{area})", low, high));
                low = high;
            }
            double px = x0 + scenario.Peak.At * sx, py = floor - scenario.Peak.Total * sy;
            parts.Add($"<circle class=\"peak\" cx=\"{px:F1}\" cy=\"{py:F1}\" r=\"3\"/>");
            // Подпись пика не выходит за свой сценарий, если он достаточно широк.
            parts.Add(Text(Math.Min(Math.Max(px, x0 + 34), Math.Max(x1 - 34, x0 + 34)), py - 8, Number(scenario.Peak.Total) + " MB", "value " + marks.GetValueOrDefault(name).Peak, "middle"));
            // Выносная линия с временем.
            var dimension = floor + 14;
            parts.Add(Line("extension", x0, floor + 2, x0, dimension + 4));
            parts.Add(Line("extension", x1, floor + 2, x1, dimension + 4));
            if (x1 - x0 > 16)
                parts.Add(Line("arrow", x0 + 1, dimension, x1 - 1, dimension, " marker-start=\"url(#head)\" marker-end=\"url(#head)\""));
            parts.Add(Text((x0 + x1) / 2, dimension + 19, Seconds(scenario.Seconds), "value " + marks.GetValueOrDefault(name).Time, "middle"));
            parts.Add(Text((x0 + x1) / 2, dimension + 37, labels[Array.IndexOf(names, name)], "label", "middle"));
            zones.Add(new JsonObject
            {
                ["x0"] = Math.Round(x0, 1), ["x1"] = Math.Round(x1, 1), ["top"] = top, ["base"] = floor,
                ["moments"] = new JsonArray([.. moments.Zip(xs, (m, x) => (JsonNode)new JsonArray(Math.Round(x, 1), Math.Round(m.At, 2), m.Phase,
                    new JsonObject(m.Areas.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)Math.Round(p.Value, 1))))))]),
            });
            x0 = x1;

            string Shape(string style, string fill, double[] bottom, double[] ceiling)
            {
                var points = xs.Zip(ceiling).Concat(xs.Zip(bottom).Reverse()).Select(p => $"{p.First:F1},{floor - p.Second * sy:F1}");
                return $"<path class=\"{style}\" style=\"fill:{fill}\" d=\"M{string.Join('L', points)}Z\"/>";
            }
        }
        parts.Add(Line("axis", left, floor, left + width, floor));
    }

    private static IEnumerable<string> Shown(Dictionary<string, Scenario> data, Figure figure) =>
        Areas.Keys.Reverse().Where(area => figure.Scenarios.Any(name => data.TryGetValue(name, out var scenario) && scenario.Moments.Any(m => m.Areas.GetValueOrDefault(area) > 0)));

    private static string Swatch(string area) => $"<i style=\"background:var(--{area})\"></i>{Escape(Areas[area])}";

    /// <summary>Что значат цвета, в том же порядке, что и на графике сверху вниз.</summary>
    private static string Legend(Dictionary<string, Scenario> data, Figure figure) =>
        $"<ul class=\"legend\">{string.Concat(Shown(data, figure).Select(area => $"<li>{Swatch(area)}</li>"))}</ul><p class=\"note\">Among the ways compared, <span class=\"good\">green</span> is the best number, <span class=\"bad\">red</span> the worst{(figure.Ways.Length > 2 ? ", <span class=\"mid\">yellow</span> in between" : "")}.{(figure == Figures[0] ? " The second full build starts with much memory in use, because .NET keeps the compiler running after the first one. The script starts anew for each agent, so there the memory of both agents adds up." : "")}</p>";

    /// <summary>Числа на пике каждого сценария: видно, какая область дала разницу.</summary>
    private static string Breakdown(Dictionary<string, Scenario> data, Figure figure)
    {
        string Row(string title, Func<Moment, double> value) =>
            $"<tr><td>{title}</td>{string.Concat(figure.Ways.SelectMany(way => way.Runs).Select(name => $"<td>{(data.TryGetValue(name, out var scenario) ? Number(value(scenario.Peak)) : "—")}</td>"))}</tr>";
        var ways = string.Concat(figure.Ways.Select(way => $"<th colspan=\"{way.Runs.Length}\">{Escape(way.Short)}</th>"));
        var runs = string.Concat(figure.Ways.SelectMany(way => way.Runs.Select((_, i) => $"<th>{(i == 0 ? "1st worktree" : "2nd worktree")}</th>")));
        return $"<div class=\"table-wrap\"><table><thead><tr><th></th>{ways}</tr><tr><th>What the memory is spent on, MB</th>{runs}</tr></thead><tbody>"
            + string.Concat(Shown(data, figure).Select(area => Row(Swatch(area), moment => moment.Areas.GetValueOrDefault(area)))) + Row("<b>Total</b>", moment => moment.Total) + "</tbody></table></div>";
    }

    private static string Table(Dictionary<string, Scenario> data)
    {
        string[] head = ["What was run", "Time", "Fastest – slowest", "Most memory, MB", "Kept in memory after, MB", "Processor time", "Runs"];
        var rows = "";
        foreach (var (name, scenario) in data)
        {
            string Field(string key, Func<double, string> show) => scenario.Summary.GetValueOrDefault(key) is { Length: > 0 } text ? show(Subject.Number(text)) : "—";
            string[] cells =
            [
                Names.GetValueOrDefault(name, name), Seconds(scenario.Seconds), scenario.Summary.GetValueOrDefault("min") is { Length: > 0 } && scenario.Summary["runs"] != "1" ? Field("min", Seconds) + " – " + Field("max", Seconds) : "—", Field("peak_mb", v => Number(v)),
                Field("retained_mb", v => Number(v)), Field("cpu_s", Seconds), Field("runs", v => Number(v)),
            ];
            rows += "<tr>" + string.Concat(cells.Select(c => $"<td>{Escape(c)}</td>")) + "</tr>";
        }
        return $"<div class=\"table-wrap\"><table><thead><tr>{string.Concat(head.Select(h => $"<th>{h}</th>"))}</tr></thead><tbody>{rows}</tbody></table></div>";
    }

    private const string Light = "--bg:#fff;--fg:#222;--muted:#555;--line:#ccc;--grid:#e4e4e4;--link:#1a0dab;--good:#0a7a2f;--mid:#8f6400;--bad:#c62828;--runtime:#77777f;--text:#257de0;--trees:#f47230;--metadata:#00b894;--symbols:#f2a600;--bodies:#ee7fac;--emit:#008a17;--other:#a9a9b0;--garbage:#dedee3";
    private const string Dark = "--bg:#111;--fg:#ddd;--muted:#aaa;--line:#444;--grid:#2c2c2c;--link:#8ab4f8;--good:#4cd07d;--mid:#f0c541;--bad:#ff6f6f;--runtime:#8a8a92;--text:#338ced;--trees:#e76624;--metadata:#00a888;--symbols:#d28e05;--bodies:#e24d8b;--emit:#0aac23;--other:#66666e;--garbage:#3a3a40";
    private static readonly string Style = """
        :root{color-scheme:light dark;LIGHT}
        @media(prefers-color-scheme:dark){:root{DARK}}
        /* Текст стоит узкой колонкой по центру, графики и таблицы шире неё. Оглавление на широком экране справа, на узком прилипает сверху. */
        body,.bench text{font-family:"IBM Plex Sans","Helvetica Neue",Arial,sans-serif}
        body{font-size:1rem;line-height:1.6;max-width:1100px;margin:40px auto;padding:0 20px;color:var(--fg);background:var(--bg);overflow-wrap:anywhere}
        h1{font-size:1.625rem;margin:0 0 4px}h2{font-size:1.25rem}h3{font-size:1rem}h2,h3{scroll-margin-top:64px}
        hr{border:none;border-top:1px solid var(--line);margin-block:24px}a,a:visited{color:var(--link)}a:focus-visible{outline:3px solid currentColor;outline-offset:3px}
        header,.outline,hr,.thesis,section>:is(h2,h3,p,pre),.game label,.legend,summary,details>:is(h4,p){max-width:43rem;margin-inline:auto}h2{margin-block:56px 8px}h3{margin-block:40px 8px}ul{padding-left:20px}li{margin-bottom:6px}
        .answer{display:flex;gap:20px;align-items:center;box-sizing:border-box;margin-block:32px;padding:20px 24px;border:2px solid var(--fg);border-radius:8px;font-size:1.25rem;font-weight:600;line-height:1.45}.answer svg{flex:none;width:56px;height:56px}
        .thesis{font-size:2rem;font-weight:700;line-height:1.25;margin-block:40px 8px;text-wrap:balance}.price{margin-top:16px}.price table{margin-bottom:4px}
        .subtitle{color:var(--muted);margin-top:0}.note{color:var(--muted);margin-block:4px}ul.note{max-width:43rem;box-sizing:border-box;margin-inline:auto;padding-left:1.25rem}ul.note li{margin-block:4px}
        code{font-family:ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;font-size:.875em}
        .game label{display:flex;align-items:center;gap:16px;margin-block:8px 24px}.game input{flex:1;height:28px;accent-color:var(--link);cursor:pointer}.game label output{min-width:3ch;text-align:right;font-size:2rem;font-weight:700;line-height:1;font-variant-numeric:tabular-nums}
        /* Столбцы совпадают с координатами общего графика: 148 на шкалу и названия строк, по 268 на способ, 148 на макбуки. */
        .stage{overflow-x:auto;margin-bottom:16px}.loads{display:grid;grid-template-columns:148fr repeat(3,268fr) 148fr;min-width:980px;font-variant-numeric:tabular-nums}.load{display:contents}.load .head,.load .foot{grid-column:var(--column);padding-right:8px;min-width:0}
        .load .head{grid-row:1;display:flex;flex-direction:column;justify-content:flex-end}.foot{grid-row:3;padding-top:8px}.foot span{display:block;white-space:nowrap}.foot.names{grid-column:1;font-weight:700}.load strong{font-size:2rem;line-height:1.3}
        .loads>svg{grid-row:2;grid-column:1/-1;display:block;width:100%}.loads>svg path{fill:var(--text);stroke-width:.6}.loads text{font:14px "IBM Plex Sans","Helvetica Neue",Arial,sans-serif;fill:var(--muted)}.loads .full text{fill:var(--fg);font-weight:700}.loads line{stroke:var(--grid)}.loads .full line{stroke:var(--fg);stroke-dasharray:5 4}.loads .floor{stroke:var(--fg)}
        pre{box-sizing:border-box;margin-block:16px;padding:16px;border:1px solid var(--line);border-radius:6px;white-space:pre-wrap;font:.9375rem/1.5 ui-monospace,SFMono-Regular,Menlo,Consolas,monospace}
        .skip-link{position:absolute;top:8px;left:20px;padding:8px 12px;background:var(--bg);transform:translateY(-200%)}.skip-link:focus{transform:none}
        .outline{position:sticky;top:0;z-index:1;margin-top:12px;padding-block:8px;background:var(--bg)}.outline ul{display:flex;flex-wrap:wrap;column-gap:20px;margin:0;padding:0;list-style:none}.outline li{margin:0}
        .outline li ul{display:none}.outline a{display:inline-block;padding-block:4px}.outline a[aria-current]{color:var(--fg);font-weight:700}
        @media(min-width:1400px){body{max-width:min(1100px,calc(100vw - 424px))}
        .outline{position:fixed;top:40px;right:max(8px,calc(50% - 770px));background:none;box-sizing:border-box;width:180px;font-size:.9375rem;max-height:calc(100vh - 56px);margin:0;padding:4px;overflow-y:auto;line-height:1.4}
        .outline ul,.outline li ul{display:block}.outline li ul{padding-left:12px}.outline a,.outline a:visited{color:var(--muted);text-decoration:none}.outline a:hover{text-decoration:underline}
        .outline a[aria-current]{color:var(--fg)}}
        @media(max-width:480px){body{margin-block:24px;padding-inline:16px}.thesis{font-size:1.5rem}}
        .chart{overflow-x:auto}.bench{min-width:860px}
        .bench{display:block;margin-top:8px}.bench text{fill:var(--fg);font-size:14px;font-variant-numeric:tabular-nums}.bench .bg{fill:var(--bg)}
        .bench .way{font-size:18px;font-weight:700}.bench .lead{font-size:16px}.bench .name,.bench .value{font-size:15px;font-weight:600}.bench .label{fill:var(--muted)}
        .bench .tick{font-size:13px;fill:var(--muted)}
        .bench .area{stroke:var(--fg);stroke-width:.7;stroke-linejoin:round}        .bench .peak{fill:var(--fg)}
        .bench .grid{stroke:var(--grid);stroke-width:1}.bench .axis,.bench .extension,.bench .arrow,.bench .cursor{stroke:var(--fg);stroke-width:1}
        .icon{fill:none;stroke:var(--fg);stroke-width:1.5;stroke-linejoin:round}
        .bench .agent rect,.bench .agent path{fill:none;stroke:var(--fg);stroke-width:1.5;stroke-linecap:round}.bench .agent circle{fill:var(--fg)}.bench .flow{fill:none;stroke:var(--fg);stroke-width:1.5}.bench .arrowhead{fill:var(--fg)}.bench .process{fill:none;stroke:var(--line);stroke-width:1.5}.bench .missing{fill:none;stroke:var(--muted);stroke-dasharray:4 4}
        .table-wrap{width:fit-content;max-width:100%;margin-inline:auto;overflow-x:auto}.good{color:var(--good)}.mid{color:var(--mid)}.bad{color:var(--bad)}.bench .good{fill:var(--good)}.bench .mid{fill:var(--mid)}.bench .bad{fill:var(--bad)}h4{font-size:1rem;margin-block:32px 8px}.legend{display:flex;flex-wrap:wrap;gap:4px 20px;margin-block:12px 0;padding:0;list-style:none;color:var(--muted)}.legend li{margin:0}.legend i,td i{display:inline-block;width:12px;height:12px;border-radius:1px;margin-right:8px}details{margin-top:40px}details td:first-child{white-space:normal;min-width:16rem}summary{cursor:pointer}table{border-collapse:collapse;margin:8px 0 16px;white-space:nowrap;font-variant-numeric:tabular-nums}
        td,th{border-bottom:1px solid var(--line);padding:4px 0 4px 24px;text-align:right}td:first-child,th:first-child{text-align:left;padding-left:0}
        #tip{position:fixed;display:none;pointer-events:none;background:var(--bg);border:1px solid var(--line);border-radius:6px;padding:8px 10px;font-size:14px;box-shadow:0 2px 10px #0003}
        #tip div{display:flex;gap:8px;justify-content:space-between}#tip i{display:inline-block;width:9px;height:9px;margin-right:6px}
        """.Replace("LIGHT", Light).Replace("DARK", Dark);
    private const string Script = """
        const game=document.querySelector('.game');
        if(game){const LEFT=148,STEP=268,W=244,RIGHT=LEFT+3*STEP-24,H=338,svg=game.querySelector('.loads>svg'),input=game.querySelector('input'),still=matchMedia('(prefers-reduced-motion:reduce)').matches;
        const loads=[...game.querySelectorAll('.load')].map(l=>({l,fixed:+l.dataset.fixed,each:+l.dataset.each,once:+l.dataset.once,cpu:+l.dataset.cpu,curve:l.dataset.curve.split(' ').map(p=>p.split(',').map(Number))}));
        const spent=(o,n)=>(o.once+o.cpu*n*MACHINES.compilations_per_task)/3600/MACHINES.aws.cores;
        const need=(o,n)=>(o.fixed+o.each*n)/1000;let scale=0,frame=0;
        // Слои кладутся друг на друга, график у всех трёх общий: шкала слева, макбуки справа. Полоса «full» отмечает, где на макбуке кончается свободная память.
        const draw=n=>{const y=gb=>H-gb/scale*H,step=[.2,.5,1,2,5,10,20,50].find(s=>scale/s<=6)||50;let back='',front='',layers='',seen=1e9;
        for(let gb=step;gb<scale*.97;gb+=step)back+='<line x1="'+LEFT+'" x2="'+RIGHT+'" y1="'+y(gb)+'" y2="'+y(gb)+'"/><text x="'+(LEFT-8)+'" y="'+(y(gb)+5)+'" text-anchor="end">'+(+gb.toFixed(1))+' GB</text>';
        for(const m of MACHINES.macbooks){const at=m.gb-MACHINES.reserved_gb;if(at>scale*.94||seen-y(at)<20)continue;seen=y(at);
        front+='<g class="full"><line x1="'+LEFT+'" x2="'+RIGHT+'" y1="'+seen+'" y2="'+seen+'"/><text x="'+(RIGHT+8)+'" y="'+(seen+5)+'">'+m.gb+' GB MacBook is full</text></g>'}
        loads.forEach((o,j)=>{let low=o.curve.map(()=>0);for(let k=0;k<n;k++){const top=(k?o.each:o.fixed+o.each)/1000,high=low.map((v,i)=>v+o.curve[i][1]*top);
        const line=v=>v.map((gb,i)=>(LEFT+j*STEP+o.curve[i][0]*W).toFixed(1)+','+y(gb).toFixed(2));layers+='<path opacity="'+(k%2?.7:1)+'"'+(n>40?' stroke="none"':' stroke="var(--bg)"')+' d="M'+line(high).join('L')+'L'+line(low).reverse().join('L')+'Z"/>';low=high}});
        svg.innerHTML=back+layers+front+'<line class="floor" x1="'+LEFT+'" x2="'+RIGHT+'" y1="'+H+'" y2="'+H+'"/>'};
        const play=()=>{const n=+input.value,all=loads.map(o=>need(o,n)),low=Math.min(...all),high=Math.max(...all),goal=high*1.12;
        game.querySelectorAll('output').forEach(o=>o.textContent=n);
        loads.forEach((o,i)=>{const gb=all[i],sum=o.l.querySelector('strong');sum.textContent=gb.toFixed(1)+' GB';sum.className=gb===low?'good':gb===high?'bad':'mid';
        const hours=spent(o,n),cost=hours*MACHINES.aws.hour,style=hours===Math.min(...loads.map(l=>spent(l,n)))?'good':hours===Math.max(...loads.map(l=>spent(l,n)))?'bad':'mid';
        const time=o.l.querySelector('.time'),price=o.l.querySelector('.cost');time.className='time '+style;price.className='cost '+style;
        time.textContent=hours>=1?hours.toFixed(1)+' hours':hours*60>=1?(hours*60).toFixed(hours*60<10?1:0)+' minutes':Math.round(hours*3600)+' seconds';price.textContent='$'+cost.toFixed(cost<.1?3:2)});
        cancelAnimationFrame(frame);const zoom=()=>{scale=!scale||still||Math.abs(goal-scale)<goal*.01?goal:scale+(goal-scale)*.2;draw(n);if(scale!==goal)frame=requestAnimationFrame(zoom)};zoom()};
        input.addEventListener('input',play);play()}
        const tip=document.getElementById('tip');
        const links=[...document.querySelectorAll('.outline a')],targets=links.map(a=>document.getElementById(a.hash.slice(1)));
        const mark=()=>{const end=scrollY>0&&innerHeight+scrollY>=document.documentElement.scrollHeight-2;
        const current=end?targets.length-1:targets.findLastIndex(t=>t.getBoundingClientRect().top<=innerHeight/4);
        links.forEach((a,i)=>i===current?a.setAttribute('aria-current','location'):a.removeAttribute('aria-current'))};
        addEventListener('scroll',mark,{passive:true});addEventListener('resize',mark);mark();
        document.querySelectorAll('svg.bench').forEach((svg,i)=>{const cursor=svg.querySelector('.cursor');
        const hide=()=>{tip.style.display='none';cursor.setAttribute('visibility','hidden')};
        svg.addEventListener('pointerleave',hide);svg.addEventListener('pointermove',e=>{
        const p=new DOMPoint(e.clientX,e.clientY).matrixTransform(svg.getScreenCTM().inverse());
        const z=ZONES[i].find(z=>p.x>=z.x0&&p.x<=z.x1&&p.y>=z.top-20&&p.y<=z.base);if(!z)return hide();
        const m=z.moments.reduce((a,b)=>Math.abs(b[0]-p.x)<Math.abs(a[0]-p.x)?b:a);
        for(const [k,v] of Object.entries({x1:m[0],x2:m[0],y1:z.top,y2:z.base,visibility:'visible'}))cursor.setAttribute(k,v);
        const f=v=>Math.round(v).toLocaleString('en');const sum=Object.values(m[3]).reduce((a,b)=>a+b,0);tip.replaceChildren();
        const row=(name,value,color)=>{const d=document.createElement('div'),s=document.createElement('span'),b=document.createElement('b');
        if(color){const c=document.createElement('i');c.style.background='var(--'+color+')';s.append(c)}s.append(name);b.textContent=value;d.append(s,b);tip.append(d)};
        row(m[1].toLocaleString('en')+' s',f(sum)+' MB');for(const [a,name] of Object.entries(AREAS).reverse())if(m[3][a]>=.5)row(name,f(m[3][a]),a);
        tip.style.display='block';const r=tip.getBoundingClientRect();
        tip.style.left=Math.min(e.clientX+14,innerWidth-r.width-8)+'px';tip.style.top=Math.min(e.clientY+14,innerHeight-r.height-8)+'px'})});
        """;
}
