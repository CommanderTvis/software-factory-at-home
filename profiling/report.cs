#!/usr/bin/env dotnet
// Рисует HTML-отчёт: сколько времени и памяти стоит ответ «компилируется ли код» на целом решении, у стока и у демона sfah.
//
// Каждый ряд — один способ работы двух агентов: сборка стоковым компилятором, скрипт, который только ищет ошибки, и демон.
// Масштаб у всех рядов один, ширина подписана временем компиляции. Данные готовит mise run profile:solution, формат описан у Subject.Load.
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
    /// <summary>Длинная таблица: way, step, ms, process, mb. Рядом .summary.tsv: way, step, seconds, runs, peak_mb, cpu_s. Сценарий — способ и шаг.</summary>
    public static Dictionary<string, Scenario> Load(string path, string summaryPath)
    {
        static string Name(Dictionary<string, string> row) => $"{row["way"]}-{row["step"]}";
        var summaries = Rows(summaryPath).ToDictionary(Name);
        var scenarios = new Dictionary<string, Scenario>();
        foreach (var rows in Rows(path).GroupBy(Name))
        {
            if (!summaries.TryGetValue(rows.Key, out var summary))
                throw new Refusal($"{path}: нет сводки для {rows.Key}");
            var moments = rows.GroupBy(row => Number(row["ms"])).OrderBy(g => g.Key)
                .Select(g => new Moment(g.Key / 1000, "", g.GroupBy(row => Area(row["process"])).ToDictionary(a => a.Key, a => a.Sum(row => Number(row["mb"]))))).ToList();
            var seconds = Number(summary["seconds"]);
            var last = moments[^1].At is > 0 and var end ? end : 1;
            scenarios[rows.Key] = new([.. moments.Select(m => m with { At = m.At * seconds / last })], summary, seconds);
        }
        return scenarios;

        static string Area(string process) => process switch
        {
            "compiler server" or "errors-only compiler" or "worker" => "compiler",
            "MSBuild" or "MSBuild node" => "msbuild",
            _ => "rest",
        };
    }

    public static double Number(string text) => text == "" ? 0 : double.Parse(text, CultureInfo.InvariantCulture);

    public static List<Dictionary<string, string>> Rows(string path)
    {
        var lines = File.ReadAllLines(path);
        var names = lines[0].Split('\t');
        return [.. lines.Skip(1).Select(line => names.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }
}

/// <summary>Часть проекта, которую читатель отмечает у слайдера: какого она рода и на чём измерена.</summary>
internal sealed record Part(string Label, string Project, string Url, Dictionary<string, Scenario> Data, JsonObject Passport)
{
    public double Lines => Subject.Number((string)Passport["sessions"]!.AsArray()[^1]!["lines"]!);

    public static Part Load(JsonNode part, string directory)
    {
        var path = Path.Combine(directory, (string)part["data"]!);
        var summary = Path.ChangeExtension(path, ".summary.tsv");
        return new((string)part["label"]!, (string)part["project"]!, (string)part["url"]!, Subject.Load(path, summary), Provenance.Load(path, summary));
    }
}

internal static class Page
{
    private const string Title = "Software Factory at Home: C# compilation for many coding agents";
    private const string Thesis = "People move to cloud software factories for a banal reason: compilers are not good enough.";
    private static readonly string Intro = "<p>Compilers were designed for one developer with one copy of the project. You build once in a while, so waiting is fine.</p>"
        + "<p>Coding agents work differently. An agent changes a few lines, asks whether the code still compiles, and repeats this all day. Several agents work at the same time, each in its own worktree. The worktrees are almost identical, but the compiler does not know that: it reads and checks the same code again for each of them.</p>"
        + "<p>There are tools that share work between worktrees, but they share only finished results. Build caches such as ccache or those of Bazel and Gradle store the result of a whole build step: change one line, and that step runs again. Go keeps such a cache by default. The C# compiler in .NET 10 and 11 has one too, but it is switched off by default. IntelliJ can download shared indexes: the editor is ready sooner, but your code still has to be compiled.</p>"
        + $"<p class=\"answer\"><svg viewBox=\"-12 -12 24 24\" aria-hidden=\"true\">{Icon("sfah-")}</svg><span>Software Factory at Home runs one background process, a daemon, for all worktrees. It keeps the results of compiling the first worktree in memory and reuses them for everything that is the same in the others.</span></p>";
    private const string Trust = "<section><h2 id=\"trust\">Do you not trust our compiler?</h2><p><b>Keep the standard compiler in CI.</b> We would save you little there anyway: a CI run usually starts on a clean machine, so there is nothing to reuse. Your agents get quick answers while they work, and the standard compiler still checks everything before you merge.</p></section>";

    private const string Setup = "<p>Two agents work on it one after the other. Each has its own worktree, and the worktrees differ by one line.</p>"
        + "<p>We compare three ways to find out whether the code still compiles:</p><ol>"
        + "<li>A full build.</li>"
        + "<li>A script that only looks for errors. We wrote it ourselves, because the standard compiler has no such option. It gets the files that MSBuild generates ready-made, and after an edit it skips the projects that the edit does not affect.</li>"
        + "<li>Software Factory at Home.</li></ol>";
    private const double Pad = 4, Agents = 100, Axis = 72, Gap = 150, Width = 1100, Plot = 170;

    // Снизу вверх.
    public static readonly OrderedDictionary<string, string> Areas = new()
    {
        ["compiler"] = "The compiler",
        ["msbuild"] = "MSBuild, which plans the build",
        ["rest"] = "Other processes",
    };

    /// <summary>Способ работы двух агентов. Runs — их запуски по порядку. Frames — подписи рамок: у каждого агента своя работа или одна рамка на двоих, где работа общая.</summary>
    private sealed record Way(string Title, string Note, string Short, string[] Runs, string Second, string[] Frames)
    {
        public bool Shared => Frames.Length == 1;

        /// <summary>Другой шаг того же способа.</summary>
        public string Step(string step) => Runs[0][..^"first".Length] + step;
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
            new("1. Standard compiler, full build", "You pay for what the agent does not need.", "Full build", ["dotnet-build-first", "dotnet-build-second"], Again, ["build of agent 1", "build of agent 2"]),
            new("2. Standard compiler, errors only", "You still pay for every worktree.", "With a script", ["stock-errors-first", "stock-errors-second"], Again, ["check of agent 1", "check of agent 2"]),
            new("3. Software Factory at Home", "One daemon for both agents. The second worktree costs only the difference.", "Software Factory at Home", ["sfah-check-first", "sfah-check-second"], "second worktree", ["one daemon"]),
        ]),
    ];

    private static readonly (string Step, string Title)[] Steps =
    [
        ("first", "first worktree, from zero"), ("second", "second worktree, one line different"), ("second-again", "second worktree again after an edit"),
        ("both", "both agents at once, from zero"), ("both-again", "both agents again after an edit each"),
    ];

    public static string Render(JsonNode contents, string directory)
    {
        var body = "";
        var zones = new JsonArray();
        foreach (var subject in contents["subjects"]!.AsArray())
        {
            var path = Path.Combine(directory, (string)subject!["data"]!);
            var summary = Path.ChangeExtension(path, ".summary.tsv");
            var passport = Provenance.Load(path, summary);
            if (Provenance.Outdated(passport) is { Length: > 0 } changed)
                Console.Error.WriteLine($"{Path.GetFileName(path)}: после замера изменились {string.Join(", ", changed)}");
            var data = Subject.Load(path, summary);
            var id = Path.GetFileNameWithoutExtension(path);
            var numbers = "";
            body += $"<section><h2 id=\"{id}\">{Escape((string)subject["label"]!)}</h2><p>{Escape($"{(string?)subject["about"]}{Files(passport)}.").Replace("nopCommerce", $"<a href=\"{Escape((string)subject["url"]!)}\">nopCommerce</a>")}</p>{Setup}{Result(data)}{((string?)subject["version"] is { } version ? $"<p>{Escape(version)}</p>" : "")}";
            foreach (var figure in Figures)
            {
                // Первая картинка рисуется всегда, с пустыми местами вместо того, что не измерено. Остальные только целиком.
                if (figure != Figures[0] && !figure.Scenarios.All(data.ContainsKey))
                    continue;
                var (svg, found) = Draw(data, figure);
                zones.Add(found);
                var place = $"{id}-{Array.IndexOf(Figures, figure) + 1}";
                body += $"<h3 id=\"{place}\">{Escape(figure.Title)}</h3><p>{Escape(figure.Note)}</p><div class=\"chart\">{svg}</div>{Legend(data, figure)}";
                if (contents["machines"] is { } machines && Complete(data, figure))
                {
                    body += Game([.. contents["parts"]!.AsArray().Select(part => Part.Load(part!, directory))], figure, machines);
                }
                numbers += $"<h4>{Escape(figure.Title)}</h4>{Price(data, figure)}{Breakdown(data, figure)}";
            }
            body += $"<details><summary>All numbers and how they were measured</summary>{numbers}<h4>All runs</h4><p class=\"note\">Memory is the total of all processes that work for the agents, including those that wait for the next command. Files shared by several processes are counted once. For two agents, the time is until the later answer.</p>{Table(data, figures: Figures[0])}{(contents["machines"] is { } used ? $"<h4>Price on AWS</h4><p class=\"note\">{used["aws"]!["name"]}, on demand in {used["aws_region"]}, ${used["aws"]!["hour"]} an hour on {used["aws_date"]}. We multiply it by the processor time of the compilations. Agents and tests are not included.</p>" : "")}{Origin(passport)}</details></section>";
        }
        // Текст «</» закрыл бы тег script раньше времени.
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        string Embed(JsonNode node) => node.ToJsonString(options).Replace("</", "<\\/");
        var areas = new JsonObject(Areas.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value)));
        var main = $"<p class=\"thesis\">{Thesis}</p><section><h2 id=\"why\">Compilers were not designed for this</h2>{Intro}</section>{body}{Skill()}{(contents["typescript"] is { } typescript ? TypeScript(typescript, directory, contents["machines"]!) : "")}{Cloud()}{Trust}";
        return $"<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><title>{Title}</title><style>{Fonts()}{Style}</style></head><body>"
            + $"<a class=\"skip-link\" href=\"#main-content\">Skip to content</a><header><h1>Mom, can we have a software factory?</h1><p class=\"subtitle\">We have <b>Software Factory at Home</b>.</p></header>"
            + $"<nav class=\"outline\" aria-label=\"On this page\">{Outline(main)}</nav><hr><main id=\"main-content\" tabindex=\"-1\">"
            + main + "</main>"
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
        return "<section><h2 id=\"skill\">The skill</h2><p>Software Factory at Home comes with a skill. It tells the agent to only check the code while it works:</p>"
            + $"<pre>{Escape(string.Join("\n\n", text))}</pre></section>";
    }

    /// <summary>Оглавление собирается из заголовков самой страницы, поэтому разойтись с ними не может.</summary>
    private static string Outline(string main)
    {
        var (text, open) = ("", false);
        foreach (Match heading in Regex.Matches(main, "<h([23]) id=\"([^\"]+)\">(.*?)</h[23]>"))
        {
            var inner = heading.Groups[1].Value == "3";
            text += inner == open ? inner || text == "" ? "" : "</li>" : inner ? "<ul>" : "</ul></li>";
            text += $"<li><a href=\"#{heading.Groups[2].Value}\">{heading.Groups[3].Value}</a>{(inner ? "</li>" : "")}";
            open = inner;
        }
        return $"<ul>{text}{(open ? "</ul>" : "")}</li></ul>";
    }

    private static string Files(JsonObject passport) =>
        passport["sessions"]!.AsArray()[^1]!["files"] is { } files ? $" and about {Number(Rough(Subject.Number(files.ToString())))} source files" : "";

    /// <summary>Одна значащая цифра: в тексте важен порядок величины.</summary>
    private static double Rough(double value) => Math.Pow(10, Math.Floor(Math.Log10(value))) is var unit ? Math.Round(value / unit) * unit : value;

    private static double Processor(Dictionary<string, Scenario> data, string name) => Subject.Number(data[name].Summary["cpu_s"]);

    /// <summary>Во что способ обходится: ожидание и память. Всё измерено, в том числе оба агента сразу.</summary>
    private static string Price(Dictionary<string, Scenario> data, Figure figure)
    {
        if (!Complete(data, figure))
            return "";
        string[] Column(Func<double, string> show, Func<Way, double> value) => Colored(show, [.. figure.Ways.Select(value)]);
        string[][] columns =
        [
            Column(Seconds, way => data[way.Step("first")].Seconds), Column(Seconds, way => data[way.Step("second")].Seconds), Column(Seconds, way => data[way.Step("second-again")].Seconds),
            Column(Seconds, way => data[way.Step("both")].Seconds), Column(gb => Number(gb, 1) + " GB", way => data[way.Step("both")].Peak.Total / 1000),
        ];
        var rows = string.Concat(figure.Ways.Select((way, i) => $"<tr><td>{Escape(way.Title)}</td>{string.Concat(columns.Select(column => $"<td>{column[i]}</td>"))}</tr>"));
        string[] head = ["What it costs", "Agent 1 waits", "Agent 2 waits", "After an edit", "Both at once", "Memory, both"];
        return $"<div class=\"table-wrap price\"><table><thead><tr>{string.Concat(head.Select(h => $"<th>{h}</th>"))}</tr></thead><tbody>{rows}</tbody></table></div>";
    }

    private static bool Complete(Dictionary<string, Scenario> data, Figure figure) =>
        figure.Ways.All(way => Steps.All(step => data.TryGetValue(way.Step(step.Step), out var scenario) && scenario.Summary.GetValueOrDefault("cpu_s") is { Length: > 0 }));

    /// <summary>
    /// Память на n worktree сразу: постоянная часть и добавка за каждый, МБ. Добавка измерена: насколько два агента сразу занимают больше одного.
    /// Дальше двух это расчёт. На eShop прямая держалась до 16 worktree у стока и до 30 у нас.
    /// </summary>
    private static (double Fixed, double Each) Load(Dictionary<string, Scenario> data, Way way)
    {
        var first = data[way.Step("first")].Peak.Total;
        var each = data[way.Step("both")].Peak.Total - first;
        // Каждый агент держит свой процесс, и общего у них нет: тогда на каждого приходится половина памяти двоих.
        return each > first ? (0, Math.Round((first + each) / 2)) : (Math.Round(first - each), Math.Round(each));
    }

    /// <summary>Условия замера одной строкой, из паспортов.</summary>
    private static string Conditions(Part[] parts)
    {
        var sessions = parts.Select(part => part.Passport["sessions"]!.AsArray()[^1]!).ToArray();
        var machine = sessions[0]["machine"]!;
        var versions = string.Join(" and ", sessions.Select(s => ((string)s["sdk"]!).Split('.')[0]).Distinct().Order());
        return $"C#, .NET {versions}. {((string)machine["system"]!).Split(' ')[0]} VM, {machine["cores"]} cores, {Number(Subject.Number(machine["memory_gb"]!.ToString()))} GB. Extrapolated from 2 worktrees{(sessions.All(s => (string?)s["runs"] == "1") ? ", one run" : "")}.";
    }

    /// <summary>Форма кривой памяти: доли пика в равноотстоящих точках. У всех проектов точек поровну, поэтому их можно сложить.</summary>
    private static JsonArray Curve(Scenario scenario)
    {
        const int points = 60;
        var (shares, last) = (new JsonArray(), 0.0);
        for (var i = 0; i <= points; i++)
        {
            var near = scenario.Moments.Where(m => Math.Abs(m.At / scenario.Seconds * points - i) <= .5).Select(m => m.Total / scenario.Peak.Total).ToArray();
            last = near.Length > 0 ? near.Max() : last;
            shares.Add(Math.Round(last, 3));
        }
        return shares;
    }

    /// <summary>Слайдер: сколько памяти займут n задач сразу, с какой рабочей машиной это сравнимо и сколько стоят их компиляции на AWS.</summary>
    private static string Game(Part[] parts, Figure figure, JsonNode machines)
    {
        var rows = string.Concat(figure.Ways.Select((way, i) =>
        {
            var numbers = new JsonArray([.. parts.Select(part =>
            {
                var (constant, each) = Load(part.Data, way);
                // Процессорное время: в новом worktree первая компиляция дороже следующих, а самая первая из всех — с нуля.
                var (zero, open, again) = (Processor(part.Data, way.Step("first")), Processor(part.Data, way.Step("second")), Processor(part.Data, way.Step("second-again")));
                return (JsonNode)new JsonObject { ["fixed"] = constant, ["each"] = each, ["once"] = Math.Round(zero - open, 2), ["open"] = open, ["cpu"] = again, ["curve"] = Curve(part.Data[way.Runs[0]]) };
            })]);
            return Column(i, way.Title, way.Shared, numbers);
        }));
        var choice = string.Concat(parts.Select((part, i) => $"<label><input type=\"checkbox\"{(i == 0 ? " checked" : "")}><span>{Escape(part.Label)}, {Number(Rough(part.Lines))} lines (<a href=\"{Escape(part.Url)}\">{Escape(part.Project)}</a>)</span></label>"));
        return "<h3 id=\"game\">How many tasks can you give your agents in parallel?</h3>"
            + $"<div class=\"game\"><fieldset><legend>What is in your project?</legend>{choice}</fieldset>"
            + Slider(10, Conditions(parts), rows, "Compiling takes") + "</div>"
            + "<p class=\"note\">Each layer is one more worktree. A dashed line is all the memory of that machine. Most are also sold with other amounts.</p><p class=\"note\">This is a calculation, and it assumes:</p><ul class=\"note\">"
            + "<li>all tasks check the code at the same moment;</li>"
            + "<li>if you tick several parts, their numbers are added up;</li>"
            + $"<li>one task is {machines["compilations_per_task"]} compilations: one in a new worktree, the others after an edit inside one method. A new file or a changed declaration takes us longer;</li>"
            + $"<li>the agents, the editor and the system need memory too, and it is not counted;</li>"
            + $"<li>an AWS machine with {machines["aws"]!["cores"]} cores costs ${(double)machines["aws"]!["hour"]!:0.00} an hour.</li></ul>";
    }

    /// <summary>Столбец под слайдером. Числа частей проекта складывает скрипт страницы.</summary>
    private static string Column(int index, string title, bool own, JsonArray numbers) =>
        $"<div class=\"load\" style=\"--column:{index + 2}\" data-parts=\"{Escape(numbers.ToJsonString())}\"><div class=\"head{(own ? " own" : "")}\"><b>{Escape(title)}</b><strong></strong></div><div class=\"foot\"><span class=\"sum\"></span><span class=\"time\"></span><span class=\"cost\"></span></div></div>";

    private static string Slider(int tasks, string conditions, string columns, string time) =>
        $"<label class=\"count\"><input type=\"range\" min=\"1\" max=\"100\" value=\"{tasks}\" aria-label=\"Tasks in parallel\"><output>{tasks}</output></label><div class=\"stage\"><div class=\"loads\"><p class=\"note conditions\">{Escape(conditions)}</p>{columns}<div class=\"foot names\"><span>Memory</span><span>{time}</span><span>AWS costs</span></div><svg viewBox=\"0 0 1100 340\" aria-hidden=\"true\"></svg></div></div>";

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
                [new JsonObject { ["fixed"] = Math.Round(one) - each, ["each"] = each, ["once"] = 0, ["open"] = Median(checker.Tool, "second", "cpu_s"), ["cpu"] = Median(checker.Tool, "body", "cpu_s"), ["curve"] = new JsonArray(1, 1) }]);
        }));
        var machine = passport["sessions"]!.AsArray()[^1]!["machine"]!;
        var conditions = $"{subject["project"]}, {Number(Rough((double)subject["lines"]!))} lines of TypeScript. {((string)machine["system"]!).Split(' ')[0]} VM, {machine["cores"]} cores, {Number(Subject.Number(machine["memory_gb"]!.ToString()))} GB. Extrapolated from 2 worktrees.";
        string[] head = ["What was run", "One check", "Memory", "Two checks at once", "Memory of two"];
        var table = string.Concat(checkers.Select(checker => $"<tr><td>{Escape(checker.Title)}</td><td>{Seconds(Median(checker.Tool, "scratch", "seconds"))}</td><td>{Number(Median(checker.Tool, "scratch", "peak_rss_mb"))} MB</td><td>{Seconds(Median(checker.Tool, "pair", "seconds"))}</td><td>{Number(Median(checker.Tool, "pair", "peak_pss_mb"))} MB</td></tr>"));
        return $"<section><h2 id=\"typescript\">TypeScript already does it fine</h2><p>{subject["about"]}</p>"
            + $"<h3 id=\"typescript-game\">How many tasks that need a TypeScript check can you give?</h3><div class=\"game\">{Slider(100, conditions, columns, "Checking takes")}</div>"
            + $"<p class=\"note\">Calculated in the same way as for C#: all tasks check the code at the same moment, and one task is {machines["compilations_per_task"]} checks. {subject["limits"]}</p>"
            + $"<details><summary>All numbers and how they were measured</summary><div class=\"table-wrap\"><table><thead><tr>{string.Concat(head.Select(h => $"<th>{h}</th>"))}</tr></thead><tbody>{table}</tbody></table></div>{Origin(passport)}</details></section>";
    }

    /// <summary>Возражение: чем плоха фабрика в облаке.</summary>
    private static string Cloud()
    {
        return "<section><h2 id=\"cloud\">What is wrong with a cloud software factory?</h2>"
            + "<p>Nothing. The work goes on when you close the lid of your laptop. And if your laptop is weak, renting a machine can be cheaper than buying a better one.</p>"
            + "<p><b>With Software Factory at Home, you can work on more features at the same time on the same rented machine, as long as the agents mostly check the code and rarely need a full build.</b></p>"
            + "<p>How many more features depends on how the agents work. We calculated it for another project, eShop, also with an earlier version. Agents that check often gain the most. For agents that check only ten times an hour we could not show a gain. If one check in ten is a full build, for example to run tests, most of the gain is lost.</p></section>";
    }

    /// <summary>IBM Plex Sans лежит внутри страницы: её открывают и пересылают одним файлом.</summary>
    private static string Fonts() => string.Concat(new[] { ("Regular", 400), ("Bold", 700) }.Select(font =>
        $"@font-face{{font-family:\"IBM Plex Sans\";font-weight:{font.Item2};src:url(data:font/woff2;base64,{Convert.ToBase64String(File.ReadAllBytes(Path.Combine(Provenance.Root, "profiling/fonts", $"IBMPlexSans-{font.Item1}.woff2")))}) format(\"woff2\")}}"));

    /// <summary>Главный вывод словами, при равной работе. Числа берутся из данных.</summary>
    private static string Result(Dictionary<string, Scenario> data)
    {
        if (!Complete(data, Figures[0]))
            return "";
        string[] Times(string step) => Colored(Seconds, [.. Figures[0].Ways.Select(way => data[way.Step(step)].Seconds)]);
        var (first, second, again) = (Times("first"), Times("second"), Times("second-again"));
        static string Row(string who, string[] times, string after = "") => $"<li>{who}: {times[0]} for a full build, {times[1]} with the script, <b>{times[2]} with Software Factory at Home</b>.{after}</li>";
        return "<p>How long they wait for the answer:</p><ul>" + Row("The second agent, in its new worktree", second) + Row("The second agent, after its next edit", again)
            + Row("The first agent", first, data[Figures[0].Ways[2].Step("first")].Seconds > data[Figures[0].Ways[1].Step("first")].Seconds ? " There is nothing to reuse yet, so the script is faster than we are." : " There is nothing to reuse yet.") + "</ul>";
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
        [.. values.Select(v => values.Max() <= values.Min() * 1.05 ? "" : v <= values.Min() * 1.05 ? "good" : v == values.Max() ? "bad" : "mid")];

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
            var peaks = Judge([.. figure.Ways.Select(way => data[way.Runs[i]].Peak.Total)]);
            foreach (var (way, time, peak) in figure.Ways.Zip(times, peaks))
                marks[way.Runs[i]] = (time, peak);
        }
        return marks;
    }

    private static string Escape(string text) => WebUtility.HtmlEncode(text);

    private static string Number(double value, int digits = 0) => value.ToString("N" + digits).Replace('-', '−');

    /// <summary>Один знак после запятой, с округлением вверх. Внутренний Round убирает погрешность двоичной дроби.</summary>
    private static string Seconds(double value) => Number(Math.Ceiling(Math.Round(value * 10, 6)) / 10, 1) + " s";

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
            parts.Add(Text(Pad, y, way.Title, way.Shared ? "way own" : "way"));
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
        ? "<path class=\"icon own\" d=\"M-9,9V-1L0,-9L9,-1V9ZM3,-6.3V-11H7V-2.8M-2.5,9V3H2.5V9\"/>"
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
        var step = new[] { 50, 100, 200, 250, 500, 1000, 2000 }.First(s => limit / s <= 4);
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
        var start = left + width - data[known[^1]].Seconds * sx;
        var last = Math.Max((start + left + width) / 2 + labels[Array.IndexOf(names, known[^1])].Length * 3.7, start + 68);
        parts.Add($"<rect class=\"process{(names.Length > 1 ? " own" : "")}\" x=\"{edge:F1}\" y=\"{top - 34:F1}\" width=\"{Math.Max(left + width, last) + 8 - edge:F1}\" height=\"{Plot + 92:F0}\" rx=\"6\"/>");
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
            // Что осталось от первого агента, бледнее: иначе кажется, что второй занял всё это сам.
            if (names.Length == 1 && moments[0].Total > scenario.Peak.Total * .1)
            {
                var kept = moments[0].Total;
                parts.Add(Shape("kept", "var(--bg)", new double[moments.Count], [.. moments.Select(m => Math.Min(m.Total, kept))]));
                parts.Add(Text((x0 + x1) / 2, floor - kept * sy / 2 + 5, "left by agent 1", "name", "middle"));
            }
            double px = x0 + scenario.Peak.At * sx, py = floor - scenario.Peak.Total * sy;
            parts.Add($"<circle class=\"peak\" cx=\"{px:F1}\" cy=\"{py:F1}\" r=\"3\"/>");
            // Подпись пика не выходит за свой сценарий, если он достаточно широк.
            parts.Add(Text(Math.Min(Math.Max(px, x0 + 34), Math.Max(x1 - 34, x0 + 34)), py - 8, Number(scenario.Peak.Total) + " MB", "value " + marks.GetValueOrDefault(name).Peak, "middle"));
            // Выносная линия с временем.
            var dimension = floor + 14;
            parts.Add(Line("extension", x0, floor + 2, x0, dimension + 4));
            parts.Add(Line("extension", x1, floor + 2, x1, dimension + 4));
            // Между близкими линиями стрелкам нет места, остаётся сама линия.
            parts.Add(Line("arrow", x0 + 1, dimension, x1 - 1, dimension, x1 - x0 > 16 ? " marker-start=\"url(#head)\" marker-end=\"url(#head)\"" : ""));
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
        $"<ul class=\"legend\">{string.Concat(Shown(data, figure).Select(area => $"<li>{Swatch(area)}</li>"))}</ul><p class=\"note\">Among the ways compared, <span class=\"good\">green</span> is the best number, <span class=\"bad\">red</span> the worst{(figure.Ways.Length > 2 ? ", <span class=\"mid\">yellow</span> in between" : "")}. The memory is the total of all processes. The faded part was in use before agent 2 started: the processes that worked for agent 1 are still running.</p>";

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

    private static string Table(Dictionary<string, Scenario> data, Figure figures)
    {
        string[] head = ["What was run", "Time", "Fastest – slowest", "Most memory, MB", "Processor time", "Runs"];
        var rows = "";
        foreach (var way in figures.Ways)
        {
            foreach (var (step, title) in Steps)
            {
                if (!data.TryGetValue(way.Step(step), out var scenario))
                    continue;
                string Field(string key, Func<double, string> show) => scenario.Summary.GetValueOrDefault(key) is { Length: > 0 } text ? show(Subject.Number(text)) : "—";
                string[] cells =
                [
                    $"{way.Short}, {title}", Seconds(scenario.Seconds), scenario.Summary["runs"] != "1" ? Field("min", Seconds) + " – " + Field("max", Seconds) : "—",
                    Field("peak_mb", v => Number(v)), Field("cpu_s", Seconds), Field("runs", v => Number(v)),
                ];
                rows += "<tr>" + string.Concat(cells.Select(c => $"<td>{Escape(c)}</td>")) + "</tr>";
            }
        }
        return $"<div class=\"table-wrap\"><table><thead><tr>{string.Concat(head.Select(h => $"<th>{h}</th>"))}</tr></thead><tbody>{rows}</tbody></table></div>";
    }

    private const string Light = "--bg:#fff;--fg:#222;--muted:#555;--line:#ccc;--grid:#e4e4e4;--link:#1a0dab;--good:#0a7a2f;--mid:#8f6400;--bad:#c62828;--own:#7c3aed;--compiler:#257de0;--msbuild:#f2a600;--rest:#a9a9b0";
    private const string Dark = "--bg:#111;--fg:#ddd;--muted:#aaa;--line:#444;--grid:#2c2c2c;--link:#8ab4f8;--good:#4cd07d;--mid:#f0c541;--bad:#ff6f6f;--own:#b794ff;--compiler:#338ced;--msbuild:#d28e05;--rest:#66666e";
    private static readonly string Style = """
        :root{color-scheme:light dark;LIGHT}
        @media(prefers-color-scheme:dark){:root{DARK}}
        /* Текст стоит узкой колонкой по центру, графики и таблицы шире неё. Оглавление на широком экране справа, на узком прилипает сверху. */
        body,.bench text{font-family:"IBM Plex Sans","Helvetica Neue",Arial,sans-serif}
        body{font-size:1rem;line-height:1.6;max-width:1100px;margin:40px auto;padding:0 20px;color:var(--fg);background:var(--bg);overflow-wrap:anywhere}
        h1{font-size:2.25rem;line-height:1.2;margin:0 0 8px}h2{font-size:1.25rem}h3{font-size:1rem}h2,h3{scroll-margin-top:64px}
        hr{border:none;border-top:1px solid var(--line);margin-block:24px}a,a:visited{color:var(--link)}a:focus-visible{outline:3px solid currentColor;outline-offset:3px}
        header,.outline,hr,.thesis,section>:is(h2,h3,p,pre,ul,ol),.game .count,.legend,summary,details>:is(h4,p){max-width:43rem;margin-inline:auto}h2{margin-block:56px 8px}h3{margin-block:40px 8px}ul,ol{padding-left:20px}li{margin-bottom:6px}
        .answer{display:flex;gap:20px;align-items:center;box-sizing:border-box;margin-block:32px;padding:20px 24px;border:2px solid var(--own);border-radius:8px;font-size:1.25rem;font-weight:600;line-height:1.45}.answer svg{flex:none;width:56px;height:56px}
        .thesis{font-size:2rem;font-weight:700;line-height:1.25;margin-block:40px 8px;text-wrap:balance}.price{margin-top:16px}.price table{margin-bottom:4px}
        .subtitle{font-size:1.25rem;margin-top:0}.note{color:var(--muted);margin-block:4px}ul.note{max-width:43rem;box-sizing:border-box;margin-inline:auto;padding-left:1.25rem}ul.note li{margin-block:4px}
        code{font-family:ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;font-size:.875em}
        .game fieldset{max-width:43rem;margin:8px auto 24px;padding:0;border:0}.game legend{padding:0;margin-bottom:4px}.game fieldset label{display:flex;align-items:center;gap:10px;padding-block:4px;cursor:pointer}.game [type=checkbox]{width:20px;height:20px;margin:0;accent-color:var(--link)}.game .count{display:flex;align-items:center;gap:16px;margin-block:8px 24px}.game [type=range]{flex:1;height:28px;accent-color:var(--link);cursor:pointer}.game output{min-width:3ch;text-align:right;font-size:2rem;font-weight:700;line-height:1;font-variant-numeric:tabular-nums}
        /* Столбцы совпадают с координатами общего графика: 148 на шкалу и названия строк, по 268 на способ, 148 на макбуки. */
        .stage{overflow-x:auto;margin-bottom:16px}.loads{display:grid;grid-template-columns:148fr repeat(3,268fr) 148fr;min-width:980px;font-variant-numeric:tabular-nums}.load{display:contents}.load .head,.load .foot{grid-column:var(--column);padding-right:8px;min-width:0}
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
        .chart{overflow-x:auto}.bench{min-width:860px}
        .bench{display:block;margin-top:8px}.bench text{fill:var(--fg);font-size:14px;font-variant-numeric:tabular-nums}.bench .bg{fill:var(--bg)}
        .bench .way{font-size:18px}.bench .lead{font-size:16px}.bench .name,.bench .value{font-size:15px;font-weight:600}.bench .label{fill:var(--muted)}
        .bench .tick{font-size:13px;fill:var(--muted)}
        .bench .area{stroke:var(--fg);stroke-width:.7;stroke-linejoin:round}        .bench .peak{fill:var(--fg)}
        .bench .grid{stroke:var(--grid);stroke-width:1}.bench .axis,.bench .extension,.bench .arrow,.bench .cursor{stroke:var(--fg);stroke-width:1}
        .icon{fill:none;stroke:var(--fg);stroke-width:1.5;stroke-linejoin:round}.icon.own{stroke:var(--own);stroke-width:2}.bench .kept{opacity:.6}.bench .way.own{fill:var(--own);font-weight:700}.head b{white-space:nowrap;font-size:.95rem;font-weight:400}.head.own b{color:var(--own);font-weight:700}
        .bench .agent rect,.bench .agent path{fill:none;stroke:var(--fg);stroke-width:1.5;stroke-linecap:round}.bench .agent circle{fill:var(--fg)}.bench .flow{fill:none;stroke:var(--fg);stroke-width:1.5}.bench .arrowhead{fill:var(--fg)}.bench .process{fill:none;stroke:var(--line);stroke-width:1.5}.bench .process.own{stroke:var(--own);stroke-width:2.5}.bench .missing{fill:none;stroke:var(--muted);stroke-dasharray:4 4}
        .table-wrap{width:fit-content;max-width:100%;margin-inline:auto;overflow-x:auto}.good{color:var(--good)}.mid{color:var(--mid)}.bad{color:var(--bad)}.bench .good{fill:var(--good)}.bench .mid{fill:var(--mid)}.bench .bad{fill:var(--bad)}h4{font-size:1rem;margin-block:32px 8px}.legend{display:flex;flex-wrap:wrap;gap:4px 20px;margin-block:12px 0;padding:0;list-style:none;color:var(--muted)}.legend li{margin:0}.legend i,td i{display:inline-block;width:12px;height:12px;border-radius:1px;margin-right:8px}details{margin-top:40px}details td:first-child{white-space:normal;min-width:16rem}summary{cursor:pointer}table{border-collapse:collapse;margin:8px 0 16px;white-space:nowrap;font-variant-numeric:tabular-nums}
        td,th{border-bottom:1px solid var(--line);padding:4px 0 4px 24px;text-align:right}td:first-child,th:first-child{text-align:left;padding-left:0}
        #tip{position:fixed;display:none;pointer-events:none;background:var(--bg);border:1px solid var(--line);border-radius:6px;padding:8px 10px;font-size:14px;box-shadow:0 2px 10px #0003}
        #tip div{display:flex;gap:8px;justify-content:space-between}#tip i{display:inline-block;width:9px;height:9px;margin-right:6px}
        """.Replace("LIGHT", Light).Replace("DARK", Dark);
    private const string Script = """
        document.querySelectorAll('.game').forEach(game=>{const LEFT=148,STEP=268,W=244,RIGHT=LEFT+3*STEP-24,H=338,svg=game.querySelector('.loads>svg'),input=game.querySelector('[type=range]'),boxes=[...game.querySelectorAll('[type=checkbox]')],still=matchMedia('(prefers-reduced-motion:reduce)').matches;
        const loads=[...game.querySelectorAll('.load')].map(l=>({l,parts:JSON.parse(l.dataset.parts)}));
        // Отмеченные части складываются: и числа, и кривые, каждая со своим весом.
        const pick=()=>loads.forEach(o=>{const on=o.parts.filter((_,i)=>!boxes.length||boxes[i].checked),sum=f=>on.reduce((v,p)=>v+f(p),0);
        for(const key of ['fixed','each','once','open','cpu'])o[key]=sum(p=>p[key]);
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
        const hours=spent(o,n),cost=hours*MACHINES.aws.hour,style=hours===Math.min(...loads.map(l=>spent(l,n)))?'good':hours===Math.max(...loads.map(l=>spent(l,n)))?'bad':'mid';
        const time=o.l.querySelector('.time'),price=o.l.querySelector('.cost');time.className='time '+style;price.className='cost '+style;
        time.textContent=hours>=1?hours.toFixed(1)+' hours':hours*60>=1?(hours*60).toFixed(hours*60<10?1:0)+' minutes':Math.round(hours*3600)+' seconds';price.textContent='$'+cost.toFixed(cost<.1?3:2)});
        cancelAnimationFrame(frame);const zoom=()=>{scale=!scale||still||Math.abs(goal-scale)<goal*.01?goal:scale+(goal-scale)*.2;draw(n);if(scale!==goal)frame=requestAnimationFrame(zoom)};zoom()};
        input.addEventListener('input',play);
        // Без единой части считать нечего, последняя отметка не снимается.
        boxes.forEach(b=>b.addEventListener('change',()=>{if(!boxes.some(x=>x.checked))b.checked=true;pick();play()}));pick();play()});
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
