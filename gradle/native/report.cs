#!/usr/bin/env dotnet
// Собирает docs/native-gradle.md из результатов замеров с паспортами. Все числа, и в тексте тоже, берутся из данных.
//
//   mise run gradle:native:report               пересоздать документ
//   mise run gradle:native:report -- --check    убедиться, что он соответствует данным, ничего не записывая
#:include lib/Work.cs
#:include ../../scripts/lib/Options.cs

using System.Globalization;
using System.Text;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:native:report -- [--check]", [], ["--check"]);
    var target = Host.At("docs/native-gradle.md");
    var text = Page.Render(new Data(Host.At("gradle/native/results")));
    if (!options.Has("--check"))
        File.WriteAllText(target, text);
    else if (!File.Exists(target) || File.ReadAllText(target) != text)
        throw new Refusal("docs/native-gradle.md: не соответствует данным, пересоздайте: mise run gradle:native:report");
    Console.WriteLine(options.Has("--check") ? "docs/native-gradle.md: соответствует данным" : target);
});

/// <summary>Все таблицы results/ с проверенными паспортами.</summary>
internal sealed class Data
{
    private readonly Dictionary<(string Project, string Setup), List<Dictionary<string, string>>> runs = [];
    private readonly Dictionary<(string Project, string Setup), double> caches = [];
    private readonly Dictionary<(string Project, string Setup), string> runMachines = [];
    /// <summary>Сравнение образа со стоком и кэшем на одной машине (подпапка compare/), чтобы никогда не смешивать разные машины в одной таблице.</summary>
    private readonly Dictionary<(string Project, string Setup), List<Dictionary<string, string>>> compareRuns = [];
    private readonly Dictionary<(string Project, string Setup), string> compareMachines = [];
    /// <summary>Полные попадания, раздел времени на наше и чужое, сверка со стоком, долгий прогон одного демона.</summary>
    public List<Dictionary<string, string>> Hits { get; } = [];
    public List<Dictionary<string, string>> Owned { get; } = [];
    public List<Dictionary<string, string>> Checked { get; } = [];
    public List<Dictionary<string, string>> Profiled { get; } = [];
    public HashSet<string> ProfiledMachines { get; } = new(StringComparer.Ordinal);
    public List<Dictionary<string, string>> Sizes { get; } = [];
    public List<Dictionary<string, string>> Soak { get; } = [];
    public HashSet<string> HitsMachines { get; } = new(StringComparer.Ordinal);
    public HashSet<string> OwnedMachines { get; } = new(StringComparer.Ordinal);
    public HashSet<string> SoakMachines { get; } = new(StringComparer.Ordinal);
    public HashSet<string> SizesMachines { get; } = new(StringComparer.Ordinal);
    public string? BaselineMachine => runMachines.Values.Distinct(StringComparer.Ordinal).SingleOrDefault();
    public string? CompareMachine => compareMachines.Values.Distinct(StringComparer.Ordinal).SingleOrDefault();
    public List<Dictionary<string, string>> Split { get; }
    public List<Dictionary<string, string>> Rivals { get; }

    public Data(string folder)
    {
        static string MachineOf(System.Text.Json.Nodes.JsonObject passport) => SessionMachine(passport["sessions"]!.AsArray()[^1]!);
        static string SessionMachine(System.Text.Json.Nodes.JsonNode session)
        {
            var machine = session["machine"]!.AsObject();
            return $"{machine["cpu"]} ({machine["cores"]} cores, {machine["memory_gb"]} GB)";
        }
        foreach (var file in Directory.EnumerateFiles(folder, "*.tsv").Order(StringComparer.Ordinal))
        {
            var passport = Provenance.Load(file);
            var machine = MachineOf(passport);
            var rows = Rows(file);
            var name = Path.GetFileName(file);
            if (name.StartsWith("probe.", StringComparison.Ordinal))
                continue;
            var prefix = name.Split('.')[0];
            if ((prefix switch { "hits" => Hits, "split" => Owned, "verify" => Checked, "sizes" => Sizes, "soak" => Soak, "profile" => Profiled, _ => null }) is { } list)
            {
                list.AddRange(rows);
                (prefix switch { "hits" => HitsMachines, "split" => OwnedMachines, "soak" => SoakMachines, "profile" => ProfiledMachines, _ => null })?.Add(machine);
                // Каждую программу собирают отдельным запуском, и машины у них бывают разные.
                if (prefix == "sizes")
                    SizesMachines.UnionWith(passport["sessions"]!.AsArray().Select(s => SessionMachine(s!)));
                continue;
            }
            var key = (rows[0]["project"], rows[0]["setup"]);
            runs[key] = rows;
            runMachines[key] = machine;
            caches[key] = Number((string)passport["sessions"]!.AsArray()[^1]!["aot_cache_mb"]!);
        }
        var compareFolder = Path.Combine(folder, "compare");
        if (Directory.Exists(compareFolder))
            foreach (var file in Directory.EnumerateFiles(compareFolder, "*.tsv").Order(StringComparer.Ordinal))
            {
                var passport = Provenance.Load(file);
                var rows = Rows(file);
                var key = (rows[0]["project"], rows[0]["setup"]);
                compareRuns[key] = rows;
                compareMachines[key] = MachineOf(passport);
            }
        Split = Rows(Path.Combine(folder, "probe.split.tsv"));
        Rivals = Rows(Path.Combine(folder, "probe.rivals.tsv"));
    }

    private static List<Dictionary<string, string>> Rows(string path)
    {
        var lines = File.ReadAllLines(path);
        var names = lines[0].Split('\t');
        return [.. lines.Skip(1).Select(line => names.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }

    public static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    public static double Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        return sorted.Length == 0 ? throw new Refusal("в данных нет нужных строк") : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    public bool Has(string project, string setup, string name) => runs.TryGetValue((project, setup), out var rows) && rows.Any(r => Matches(r["case"], name));

    public bool HasCompare(string project, string setup, string name) =>
        (compareRuns.Count > 0 ? compareRuns : runs).TryGetValue((project, setup), out var rows) && rows.Any(r => Matches(r["case"], name));

    public string CompareSourceMachine(string project, string setup) =>
        (compareRuns.Count > 0 ? compareMachines : runMachines)[(project, setup)];

    /// <summary>Случай «edit-warm» — два последних повтора из пяти, «edit-cold» и остальные — как записаны.</summary>
    private static bool Matches(string recorded, string name) => name.EndsWith("-warm", StringComparison.Ordinal) && name is not ("miss-warm" or "hit-warm")
        ? recorded == name[..^4] + "4" || recorded == name[..^4] + "5" : recorded == name;

    public double Of(string project, string setup, string name, string column = "seconds") =>
        Median(runs.GetValueOrDefault((project, setup), []).Where(r => Matches(r["case"], name)).Select(r => Number(r[column])));

    public double OfCompare(string project, string setup, string name, string column = "seconds") =>
        Median((compareRuns.Count > 0 ? compareRuns : runs).GetValueOrDefault((project, setup), []).Where(r => Matches(r["case"], name)).Select(r => Number(r[column])));

    public (double Min, double Max) Range(string project, string setup, string name) =>
        runs[(project, setup)].Where(r => Matches(r["case"], name)).Select(r => Number(r["seconds"])).ToArray() is var all ? (all.Min(), all.Max()) : default;

    public double? Hit(string project, string setup, string name) =>
        Hits.Where(r => r["project"] == project && r["setup"] == setup && r["case"] == name).Select(r => Number(r["seconds"])).ToArray() is { Length: > 0 } all ? Median(all) : null;

    public double Cache(string project, string setup) => caches[(project, setup)];

    public double Splits(string project, string setup, string column) => Median(Split.Where(r => r["project"] == project && r["setup"] == setup).Select(r => Number(r[column])));

    /// <summary>Число кругов; если у проектов оно разное, «2 to 3».</summary>
    public string Rounds => runs.Where(r => r.Key.Setup == "stock").Select(r => r.Value.Max(row => int.Parse(row["round"], CultureInfo.InvariantCulture))).ToArray() is var all && all.Min() == all.Max() ? $"{all.Min()}" : $"{all.Min()} to {all.Max()}";

    public string CompareRounds => (compareRuns.Count > 0 ? compareRuns : runs).Where(r => r.Key.Setup == "image").Select(r => r.Value.Max(row => int.Parse(row["round"], CultureInfo.InvariantCulture))).ToArray() is var all && all.Length > 0
        ? (all.Min() == all.Max() ? $"{all.Min()}" : $"{all.Min()} to {all.Max()}") : "";
}

internal static class Text
{
    public static string Seconds(double s) => $"{s.ToString(s < 0.995 ? "0.00" : s < 9.95 ? "0.0" : "0", CultureInfo.InvariantCulture)} s";
    public static string Memory(double mb) => mb < 1023.5 ? $"{mb:0} MB" : $"{(mb / 1024).ToString("0.0", CultureInfo.InvariantCulture)} GB";
    public static string Percent(double share) => $"{(share * 100).ToString("0", CultureInfo.InvariantCulture)}%";

    public static void Table(StringBuilder text, string[] header, IEnumerable<string[]> rows)
    {
        text.Append("| ").AppendJoin(" | ", header).Append(" |\n|").Append(string.Concat(Enumerable.Repeat("---|", header.Length))).Append('\n');
        foreach (var row in rows)
            text.Append("| ").AppendJoin(" | ", row).Append(" |\n");
        text.Append('\n');
    }
}

internal static class Page
{
    /// <summary>Фраза документа держится на данных: если новый замер её не подтверждает, документ не собирается.</summary>
    private static void Holds(bool fact, string claim)
    {
        if (!fact)
            throw new Refusal($"данные больше не подтверждают фразу «{claim}», перепишите её в gradle/native/report.cs");
    }

    private static readonly (string Name, string Title)[] All = [("empty", "Empty"), ("java", "Java"), ("boot", "Kotlin, Boot"), ("java-modules", "Java, 27 modules"), ("kotlin-modules", "Kotlin, 24 modules"), ("service", "Service")];
    private static readonly (string Column, string Title)[] Parts =
    [
        ("client_s", "Starting the client"), ("daemon_s", "Starting the daemon"), ("settings_s", "Loading the saved configuration"), ("configuration_s", "Configuring"), ("graph_s", "Task graph"),
        ("tasks_s", "Tasks"), ("finish_s", "Finishing"),
    ];

    public static string Render(Data data)
    {
        (string Name, string Title)[] Projects = [.. All.Where(p => data.Has(p.Name, "stock", "help-cold"))];
        string[] Real = [.. Projects.Select(p => p.Name).Where(p => p != "empty")];
        var text = new StringBuilder();
        void Say(string paragraph) => text.Append(paragraph.ReplaceLineEndings("\n")).Append("\n\n");
        string S(string project, string setup, string name) => data.Has(project, setup, name) ? Text.Seconds(data.Of(project, setup, name)) : "–";
        // Предел выигрыша: работа прогретого демона без запуска клиента. Клиент — та же JVM, и образ вернул бы её время в каждой сборке.
        double Ideal(string project, string name) => data.Of(project, "stock", name + "-warm") - data.Of(project, "stock", name + "-warm", "client_s");
        double Lost(string project) => data.Of(project, "stock", "edit-cold") - Ideal(project, "edit");
        // Лучший из соперников, свой для каждого проекта: столько возвращают готовые средства без правки Gradle.
        double Best(string project) => new[] { "c1", "aot25", "aot25-c1", "aot27" }.Where(s => data.Has(project, s, "edit-cold")).Min(s => data.Of(project, s, "edit-cold"));
        double Won(string project) => (data.Of(project, "stock", "edit-cold") - Best(project)) / Lost(project);
        string Between(Func<string, double> value, Func<double, string> format) => format(Real.Min(value)) is var low && format(Real.Max(value)) is var high && low == high ? low : $"{low} to {high}";

        Holds(Real.All(p => Lost(p) / data.Of(p, "stock", "edit-cold") > 0.5), "больше половины первой сборки — запуск и холодный код");
        Holds(Real.All(p => Won(p) is > 0 and < 0.5), "готовые средства возвращают меньшую часть");
        Say("# Can Gradle start at once?");
        Say($"The best possible gain is large. The first build after a restart, with one line changed, takes {Between(p => data.Of(p, "stock", "edit-cold"), Text.Seconds)} in {(Real.Length == 2 ? "two" : "three")} real projects. The work itself takes {Between(p => Ideal(p, "edit"), Text.Seconds)} once a daemon has done it several times. The rest, {Between(p => Lost(p) / data.Of(p, "stock", "edit-cold"), Text.Percent)} of the wait, is starting Java programs and running code for the first time. For `help` in an empty project it is {S("empty", "stock", "help-cold")} against {Text.Seconds(Ideal("empty", "help"))}.");
        Say($"The strongest cheap rival is the ahead-of-time cache of recent JDKs: a file of loaded classes that a JVM writes in one run and reads in the next. With the best JVM settings found for each project, it removes {Between(Won, Text.Percent)} of that loss without any change to Gradle. It does not reach the rest, because most of it is code that the JVM first interprets and only then compiles. A program compiled in advance has no such phase. So the rivals leave most of the gain on the table.");

        if (data.Hits.Count > 0)
            Hits(data, text);
        if (All.Any(p => data.HasCompare(p.Name, "image", "help-cold")))
            Image(data, text, All);
        if (data.Owned.Count > 0)
            Owned(data, text);
        if (data.Profiled.Count > 0)
            Profiled(data, text);
        if (data.Soak.Count > 0)
            Soak(data, text);
        if (data.Checked.Count > 0)
            Checked(data, text);
        if (data.Sizes.Count > 0)
            Sizes(data, text);

        Say("## What users wait for today");
        Say($"Gradle {Pins.GradleVersion} on JDK 25 with the configuration cache, parallel modules and a running daemon where the row says so. The projects are an empty one, [Spring PetClinic](https://github.com/spring-projects/spring-petclinic) in Java, and {(Real.Contains("detekt") ? "two" : "one")} in Kotlin that the [Kotlin measurements](gradle-kotlin.md) also use{(Real.Contains("detekt") ? ": a Spring service and detekt" : ", a Spring service in one large module")}.");
        (string Case, string Title)[] cases =
        [
            ("virgin", "`help`, first run on the machine"), ("help-cold", "`help`, no daemon"), ("help-warm", "`help`, warm daemon"), ("clean-cold", "Clean build, no daemon"), ("clean-warm", "Clean build, warm daemon"),
            ("edit-cold", "One line changed, no daemon"), ("edit-nodaemon", "The same with `--no-daemon`"), ("edit-once", "One line changed, second build of a new daemon"), ("edit-warm", "One line changed, warm daemon"),
            ("miss-warm", "Nothing changed, configuration cache deleted, warm daemon"), ("hit-warm", "Nothing changed, warm daemon"), ("pair-cold", "Two worktrees at once, no daemon"), ("pair-again", "The same again, both daemons running"),
        ];
        Text.Table(text, ["", .. Projects.Select(p => p.Title)], cases.Select(c => new[] { c.Title }.Concat(Projects.Select(p => S(p.Name, "stock", c.Case))).ToArray()));
        var baseMachine = data.BaselineMachine is { } bm ? $" ({bm})" : "";
        Say($"Medians of {data.Rounds} rounds on 4 cores with a 14 GB limit{baseMachine}; \"warm\" is the fourth and fifth repeat of the same work. The files are already in memory, so this is not the cost of the disk. An idle daemon with its compiler keeps {Between(p => data.Of(p, "stock", "idle", "peak_pss_mb"), Text.Memory)}, and two builds at once need up to {Between(p => data.Of(p, "stock", "pair-cold", "peak_pss_mb"), Text.Memory)}.");

        Say("## Where the time goes");
        Say("One line changed, without a daemon and then with a warm one:");
        Text.Table(text, ["", .. Real.Select(r => Projects.Single(p => p.Name == r).Title).SelectMany(t => new[] { t + ", first", "warm" })],
            Parts.Where(p => Real.Any(r => data.Of(r, "stock", "edit-cold", p.Column) >= 0.005)).Select(part => new[] { part.Title }
                .Concat(Real.SelectMany(r => new[] { "edit-cold", "edit-warm" }.Select(name => Text.Seconds(Math.Max(0, data.Of(r, "stock", name, part.Column)))))).ToArray()));
        Holds(Real.All(p => data.Of(p, "stock", "edit-warm", "client_s") > 0.5), "клиент стоит больше полсекунды и при тёплом демоне");
        Say($"Even with a warm daemon, {Between(p => data.Of(p, "stock", "edit-warm", "client_s"), Text.Seconds)} of every build goes to starting the small client program, so a native client would help every build.");
        Say("The first build of a new daemon, seen from inside the JVM:");
        (string, string)[] split = [("empty", "`help`, empty"), ("java", "One line, Java"), ("service", "One line, service")];
        Text.Table(text, ["", "First", "Warm", "JVM start", "Class loading", "Slow new code", "Classes"], split.SelectMany(p => new[] { ("stock", ""), ("aot25", ", with the cache") }.Select(setup =>
        {
            double Of(string column) => data.Splits(p.Item1, setup.Item1, column);
            return new[] { p.Item2 + setup.Item2, Text.Seconds(Of("cold_s")), Text.Seconds(Of("warm_s")), Text.Seconds(Of("vm_start_s")), Text.Seconds(Of("class_loading_s")), Text.Seconds(Of("cold_s") - Of("warm_s") - Of("vm_start_s") - Of("class_loading_s")), Of("classes").ToString("#,0", CultureInfo.InvariantCulture) };
        })));
        Say("\"Slow new code\" is what remains of the difference between the first and the warm build. Class loading is summed over the threads of the daemon. These runs were made apart from the others, so the times differ a little.");

        Say("## What the cheap rivals reach");
        (string Setup, string Title)[] rivals = [("stock", "Stock"), ("c1", "Only the fast compiler of the JVM"), ("aot25", "Cache of JDK 25"), ("aot25-c1", "Cache of JDK 25, only the fast compiler"), ("aot27", "Cache of JDK 27")];
        Text.Table(text, ["One line changed, no daemon", .. Projects.Select(p => p.Name == "empty" ? "Empty, `help`" : p.Title)],
            rivals.Select(r => new[] { r.Title }.Concat(Projects.Select(p => S(p.Name, r.Setup, p.Name == "empty" ? "help-cold" : "edit-cold"))).ToArray()));
        Text.Table(text, ["Clean build, no daemon", .. Real.Select(r => Projects.Single(p => p.Name == r).Title)], rivals.Select(r => new[] { r.Title }.Concat(Real.Select(p => S(p, r.Setup, "clean-cold"))).ToArray()));
        Say($"The cache belongs to one JDK and one class path, and here it was trained on the measured project itself, its best case. It takes {Between(p => data.Cache(p, "aot25"), Text.Memory)} per project.");
        foreach (var rival in data.Rivals)
            Holds(rival["works"] == "False", $"{rival["rival"]} не работает с демоном Gradle");
        string Answer(string name) => data.Rivals.Single(r => r["rival"] == name)["answer"].Split(" | ") is var parts && name == "cds" ? parts[^1] : parts.Where(p => p.Contains("OpenFile", StringComparison.Ordinal)).Select(p => p[(p.LastIndexOf("mirror.impl.", StringComparison.Ordinal) + 12)..]).Order(StringComparer.Ordinal).First();
        Say($"Two more were tried and do not work with the stock daemon. The older class data sharing refuses programs with a Java agent, and the daemon has one: `{Answer("cds")}`. CRaC, a snapshot of a running JVM, refuses while the daemon holds files and connections open: `{Answer("crac")}`.");
        return text.ToString().TrimEnd('\n') + "\n";
    }

    private static string Title(string project) => All.FirstOrDefault(p => p.Name == project).Title is { } title ? title : ((string)Project.All()[project].Title).Split(" (")[0];

    /// <summary>Команда, у которой ничего не менялось: предел 5 с при любом размере проекта.</summary>
    private static void Hits(Data data, StringBuilder text)
    {
        const double Bar = 5;
        Holds(data.HitsMachines.Count == 1, "данные hits собраны на одной машине");
        string[] projects = [.. Project.All().Keys.Where(p => data.Hit(p, "stock", "same") is not null).OrderByDescending(p => data.Hit(p, "stock", "worktree-cold"))];
        text.Append("## Nothing changed: the full cache hit\n\n");
        text.Append($"`assemble` with the build cache and the configuration cache, when this machine has already built the same content. The bar is 5 s for the whole command. \"New daemon\" is the first command after a restart of the machine. Measured on {data.HitsMachines.Single()}.\n\n");
        (string Case, string Title)[] cases = [("same", "Same worktree"), ("deleted", "Outputs deleted"), ("worktree", "Another worktree, other commit"), ("same-cold", "Same worktree, new daemon"), ("deleted-cold", "Outputs deleted, new daemon"), ("worktree-cold", "Another worktree, new daemon")];
        Text.Table(text, ["", .. projects.SelectMany(p => new[] { Title(p), "image" })], cases.Select(c => new[] { c.Title }.Concat(projects.SelectMany(p => new[] { "stock", "image" }.Select(setup =>
            data.Hit(p, setup, c.Case) is { } seconds ? seconds > Bar ? $"**{Text.Seconds(seconds)}**" : Text.Seconds(seconds) : "–"))).ToArray()));
        int Over(string setup) => projects.Sum(p => cases.Count(c => data.Hit(p, setup, c.Case) > Bar));
        text.Append($"Bold is over the bar: {Over("stock")} of {projects.Length * cases.Length} cases for stock, {Over("image")} for the image.\n\n");
    }

    /// <summary>Образ против стока и против лучшего из дешёвых соперников.</summary>
    private static void Image(Data data, StringBuilder text, (string Name, string Title)[] projects)
    {
        var machine = data.CompareMachine ?? data.BaselineMachine ?? throw new Refusal("данные сравнения образа собраны на разных машинах");
        text.Append("## What the native image reaches\n\n");
        text.Append($"The patched Gradle is one executable for client and daemon. The Kotlin compilers it starts are executables too. Plugins and build scripts are loaded at run time and compiled while they run, as on a JVM. Each project has three columns: stock, the best JVM settings with an ahead-of-time cache, and the image. Measured on {machine}, medians of {data.CompareRounds} rounds.\n\n");
        string[] caches = ["aot25", "aot25-c1", "aot27"];
        (string Case, string Title, string Column)[] cases =
        [
            ("virgin", "`help`, first run on the machine", "seconds"), ("help-cold", "`help`, no daemon", "seconds"), ("help-warm", "`help`, warm daemon", "seconds"), ("clean-cold", "Clean build, no daemon", "seconds"), ("clean-warm", "Clean build, warm daemon", "seconds"),
            ("edit-cold", "One line changed, no daemon", "seconds"), ("edit-once", "One line changed, second build", "seconds"), ("edit-warm", "One line changed, warm daemon", "seconds"), ("miss-warm", "Nothing changed, configured again", "seconds"),
            ("hit-warm", "Nothing changed, warm daemon", "seconds"), ("pair-cold", "Two worktrees at once, no daemon", "seconds"), ("pair-again", "The same again", "seconds"), ("pair-cold", "Memory of the two builds, peak", "peak_pss_mb"), ("idle", "Idle daemon", "peak_pss_mb"),
        ];
        foreach (var project in projects.Where(p => data.HasCompare(p.Name, "image", "help-cold")))
        {
            if (data.HasCompare(project.Name, "stock", "help-cold"))
                Holds(data.CompareSourceMachine(project.Name, "stock") == data.CompareSourceMachine(project.Name, "image"), "сток и образ измерены на одной машине");
            string Cell(string setup, string name, string column) => !data.HasCompare(project.Name, setup, name) ? "–" : column == "seconds" ? Text.Seconds(data.OfCompare(project.Name, setup, name)) : Text.Memory(data.OfCompare(project.Name, setup, name, column));
            Text.Table(text, [project.Title, "Stock", "Best cache", "Image", "Image to stock"], cases.Where(c => data.HasCompare(project.Name, "image", c.Case)).Select(c =>
            {
                var best = caches.Where(x => data.HasCompare(project.Name, x, c.Case)).OrderBy(x => data.OfCompare(project.Name, x, c.Case, c.Column)).FirstOrDefault() ?? "none";
                return new[] { c.Title, Cell("stock", c.Case, c.Column), Cell(best, c.Case, c.Column), Cell("image", c.Case, c.Column), data.HasCompare(project.Name, "stock", c.Case) ? Text.Percent(data.OfCompare(project.Name, "image", c.Case, c.Column) / data.OfCompare(project.Name, "stock", c.Case, c.Column)) : "–" };
            }));
        }
    }

    /// <summary>Куда уходит процессор образа (profile.cs): вопрос, стоит ли переводить чужой байт-код в машинный заранее.</summary>
    private static void Profiled(Data data, StringBuilder text)
    {
        Holds(data.ProfiledMachines.Count == 1, "данные profile собраны на одной машине");
        text.Append("## Bytecode from outside the image\n\n");
        var builds = data.Profiled.GroupBy(r => (Project: r["project"], Build: r["build"])).OrderBy(g => Array.IndexOf(["dgs", "service", "java"], g.Key.Project)).ThenBy(g => g.Key.Build == "edit").ToArray();
        static double Value(IEnumerable<Dictionary<string, string>> build, Func<Dictionary<string, string>, bool> rows, string column) =>
            Data.Median(build.GroupBy(r => r["round"]).Select(round => round.Where(rows).Sum(r => r[column] == "" ? 0 : Data.Number(r[column]))));
        static string Number(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
        (string Title, Func<string, bool> Is)[] parts =
        [
            ("1. Plugins and scripts, interpreted", n => n == "interpreted code"), ("2. The JIT compiler", n => n == "JIT compiler"), ("3. Plugins and scripts, after the JIT", n => n == "code from the JIT"),
            ("4. Ahead-of-time code", n => n.StartsWith("ahead-of-time code", StringComparison.Ordinal)),
            .. new[] { "Gradle, JDK and libraries", "loading classes", "garbage collector", "Linux kernel", "native libraries" }.Select(sub => ($"– {sub}", (Func<string, bool>)(n => n == $"ahead-of-time code: {sub}"))),
            ("5. The Kotlin compiler", n => n == "Kotlin compiler"), ("– client, workers and other processes", n => n is "client" or "Gradle worker" or "other process"),
            ("The profiler itself", n => n == "the profiler"), ("Nothing runs", n => n == "waiting"),
        ];
        var rounds = data.Profiled.Select(r => r["round"]).Distinct().Count();
        text.Append($"CPU seconds and wall seconds of the first build after a start and of one changed line after a restart of the daemon, both through `sfah gradle` with an empty cache of the engine. Medians of {rounds} runs, {data.ProfiledMachines.Single()}. The wall time of every 10 ms is shared among what ran in it.\n\n");
        string Title((string Project, string Build) key) => $"{key.Project}, {(key.Build == "first" ? "first build" : "edit")}";
        Text.Table(text, ["CPU / wall, seconds", .. builds.Select(b => Title(b.Key))], [.. parts.Select(part => new[] { part.Title }.Concat(builds.Select(b =>
            $"{Number(Value(b, r => r["row"] == "part" && part.Is(r["name"]), "cpu_s"))} / {Number(Value(b, r => r["row"] == "part" && part.Is(r["name"]), "wall_s"))}")).ToArray()),
            new[] { "Whole build, with the profiler" }.Concat(builds.Select(b => $"{Number(Value(b, r => r["name"] == "profiled", "cpu_s"))} / {Number(Value(b, r => r["name"] == "profiled", "wall_s"))}")).ToArray(),
            new[] { "Whole build, without it" }.Concat(builds.Select(b => $"{Number(Value(b, r => r["name"] == "plain", "cpu_s"))} / {Number(Value(b, r => r["name"] == "plain", "wall_s"))}")).ToArray()]);
        bool Jar(Dictionary<string, string> row) => row["row"] == "jar";
        text.Append("What was loaded from outside the image, and what of it ran:\n\n");
        Text.Table(text, ["", .. builds.Select(b => Title(b.Key))],
        [
            new[] { "Methods that ran" }.Concat(builds.Select(b => Value(b, Jar, "run_methods").ToString("N0", CultureInfo.InvariantCulture))).ToArray(),
            new[] { "Their bytecode, MB" }.Concat(builds.Select(b => (Value(b, Jar, "run_kb") / 1000).ToString("0.00", CultureInfo.InvariantCulture))).ToArray(),
            new[] { "Methods loaded" }.Concat(builds.Select(b => Value(b, Jar, "loaded_methods").ToString("N0", CultureInfo.InvariantCulture))).ToArray(),
            new[] { "Their bytecode, MB" }.Concat(builds.Select(b => (Value(b, Jar, "loaded_kb") / 1000).ToString("0.00", CultureInfo.InvariantCulture))).ToArray(),
        ]);
        foreach (var build in builds)
        {
            text.Append($"The ten most expensive jars, {Title(build.Key)}, CPU seconds:\n\n");
            var top = build.Where(Jar).Select(r => r["name"]).Distinct().Select(name => (Name: name, Cpu: Value(build, r => Jar(r) && r["name"] == name, "cpu_s"))).OrderByDescending(j => j.Cpu).ThenBy(j => j.Name, StringComparer.Ordinal).Take(10);
            Text.Table(text, ["", "Together", "Interpreted", "JIT", "After the JIT", "Methods that ran", "KB"], [.. top.Select(j =>
            {
                double Of(string column) => Value(build, r => Jar(r) && r["name"] == j.Name, column);
                return new[] { j.Name, Of("cpu_s").ToString("0.00", CultureInfo.InvariantCulture), Of("interpreted_s").ToString("0.00", CultureInfo.InvariantCulture), Of("jit_s").ToString("0.00", CultureInfo.InvariantCulture),
                    Of("compiled_s").ToString("0.00", CultureInfo.InvariantCulture), Of("run_methods").ToString("N0", CultureInfo.InvariantCulture), Of("run_kb").ToString("N0", CultureInfo.InvariantCulture) };
            })]);
        }
    }

    /// <summary>Чьё время в первой сборке нового демона.</summary>
    private static void Owned(Data data, StringBuilder text)
    {
        Holds(data.OwnedMachines.Count == 1, "данные split собраны на одной машине");
        text.Append("## Whose time is it?\n\n");
        text.Append($"The first build of a new daemon, by the log of Gradle's own operations. \"Theirs\" is code of plugins and build scripts, counted at the speed of a warm stock daemon. What the same code costs above that is slow because Gradle has just started, so it counts as ours. Measured on {data.OwnedMachines.Single()}.\n\n");
        var groups = data.Owned.GroupBy(r => (Project: r["project"], Work: r["work"])).Where(g => g.Select(r => r["setup"]).Distinct().Count() == 2).ToArray();
        static double Sum(IEnumerable<Dictionary<string, string>> rows, string column) => rows.Sum(r => Data.Number(r[column]));
        static string Largest(IEnumerable<Dictionary<string, string>> rows, string column) => rows.MaxBy(r => Data.Number(r[column])) is { } row && Data.Number(row[column]) >= 0.05 ? $"{row["owner"].Replace("Gradle: ", "", StringComparison.Ordinal)}, {Text.Seconds(Data.Number(row[column]))}" : "–";
        Text.Table(text, ["", "Stock: ours", "theirs", "Image: ours", "theirs", "Largest of ours in the image", "Largest of theirs"], groups.Select(g =>
        {
            var stock = g.Where(r => r["setup"] == "stock").ToArray();
            var image = g.Where(r => r["setup"] == "image").ToArray();
            return new[] { $"{Title(g.Key.Project)}, {(g.Key.Work == "edit" ? "one line" : "configured again")}", Text.Seconds(Sum(stock, "ours_s")), Text.Seconds(Sum(stock, "theirs_s")), Text.Seconds(Sum(image, "ours_s")), Text.Seconds(Sum(image, "theirs_s")), Largest(image, "ours_s"), Largest(image, "theirs_s") };
        }));
    }

    /// <summary>Долгая жизнь одного демона: не меньше 50 сборок подряд в одном процессе без утечки памяти и роста отображений.</summary>
    private static void Soak(Data data, StringBuilder text)
    {
        text.Append("## Long-lived daemon\n\n");
        text.Append($"Consecutive builds with edits and periodic configuration-cache invalidations in a single native daemon process ({string.Join("; ", data.SoakMachines)}). Metaspace mark-and-sweep class unloading and `RuntimeCodeArena` keep both memory and Linux memory mappings flat.\n\n");
        var groups = data.Soak.GroupBy(r => (Project: r["project"], Setup: r["setup"])).ToArray();
        Text.Table(text, ["Project", "Builds", "Daemon PIDs", "Early PSS", "Late PSS", "Peak PSS", "Max mappings", "Warm edit median"], groups.Select(g =>
        {
            var list = g.ToArray();
            var pids = list.Select(r => r["pid"]).Distinct().Count();
            var early = Data.Median(list.Skip(Math.Min(10, list.Length / 4)).Take(10).Select(r => Data.Number(r["daemon_pss_mb"])));
            var late = Data.Median(list.TakeLast(10).Select(r => Data.Number(r["daemon_pss_mb"])));
            var peak = list.Max(r => Data.Number(r["daemon_pss_mb"]));
            var maps = list.Max(r => (int)Data.Number(r["mappings"]));
            var warmEdits = list.Where(r => r["kind"] == "edit").Skip(2).Select(r => Data.Number(r["seconds"])).ToArray();
            return new[]
            {
                Title(g.Key.Project), $"{list.Length}", $"{pids}", Text.Memory(early), Text.Memory(late), Text.Memory(peak),
                maps.ToString("#,0", CultureInfo.InvariantCulture), warmEdits.Length > 0 ? Text.Seconds(Data.Median(warmEdits)) : "–",
            };
        }));
    }

    /// <summary>Сверка со стоком той же версии.</summary>
    private static void Checked(Data data, StringBuilder text)
    {
        var projects = data.Checked.GroupBy(r => r["project"]).ToArray();
        static bool Same(IEnumerable<Dictionary<string, string>> rows) => rows.All(r => r["differences"] == "0");
        text.Append("## Does it build the same?\n\n");
        text.Append($"The same {projects.Max(g => g.Count())} commands run in stock Gradle and in the image: a clean build, repeats, edits, a broken file, a task that does not exist, deleted outputs and a second worktree. Exit codes, outcomes of tasks, messages and output files are compared, files byte for byte where two stock runs agree. {projects.Count(Same)} of {projects.Length} projects have no difference in any step.\n\n");
        Text.Table(text, ["Project", "Steps without a difference", "Task outcomes", "Files compared", "Files that differ between two stock runs", "Differences"], projects.Select(g => new[]
        {
            g.Key, $"{g.Count(r => r["differences"] == "0")} of {g.Count()}", g.Sum(r => Data.Number(r["tasks"])).ToString("#,0", CultureInfo.InvariantCulture), g.Sum(r => Data.Number(r["files"])).ToString("#,0", CultureInfo.InvariantCulture),
            g.Max(r => Data.Number(r["unstable"])).ToString("0", CultureInfo.InvariantCulture), g.Sum(r => Data.Number(r["differences"])).ToString("0", CultureInfo.InvariantCulture),
        }));
    }

    /// <summary>Размер и время сборки образов: последняя запись о каждом.</summary>
    private static void Sizes(Data data, StringBuilder text)
    {
        text.Append("## Size and build time of the executables\n\n");
        if (data.SizesMachines.Count > 0)
            text.Append($"Measured on {string.Join("; ", data.SizesMachines)}.\n\n");
        Text.Table(text, ["Executable", "Size", "Build time", "Classes compiled in advance"], data.Sizes.GroupBy(r => (r["program"], r["build"])).Select(g => g.Last()).Select(r => new[]
        {
            r["build"] == "quick" ? $"{r["program"]}, quick build" : r["program"], Text.Memory(Data.Number(r["size_mb"])), $"{Data.Number(r["seconds"]) / 60:0} min", Data.Number(r["classes"]).ToString("#,0", CultureInfo.InvariantCulture),
        }));
    }
}
