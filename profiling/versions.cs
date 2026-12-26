#!/usr/bin/env dotnet
// Не стала ли эта версия sfah медленнее прежней: два собранных sfah по очереди на одном большом решении, nopCommerce или OrchardCore.
//
//   mise run profile:versions -- --before 6ced16e            собрать прежнюю версию из коммита и замерить обе, 3 круга
//   mise run profile:versions -- --before 6ced16e --runs 1   пробный прогон, данные не записываются
//   mise run profile:versions -- --before 6ced16e --project orchardcore   первая проверка и правка API в решении из 260 проектов
//   mise run profile:versions:report [-- --check]            построить docs/merged-speed.md по данным или сверить его
//
// Круг одной версии: пустой кэш и новый демон, проверка первого дерева, проверка второго, двадцать правок тела, пять правок API, sfah link и dotnet build
// в обоих деревьях. У OrchardCore только первая проверка и правка API: сборка в круге заняла бы больше всего остального. Между кругами деревья возвращаются к виду после git clone и dotnet restore. Порядок версий в кругах чередуется.
#:include ../scripts/lib/Probe.cs
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.Text;

const string Sdk = "11.0.100";
// Проверка правки тела длится треть секунды, и пяти правок мало, чтобы отличить её от шума.
const int Edits = 5, BodyEdits = 20;
Subject[] subjects =
[
    new("nopcommerce", "nopCommerce", "https://github.com/nopSolutions/nopCommerce", "3df67943621acec9ce23a6067a0e720c698cc566", "src/NopCommerce.sln",
        "src/Libraries/Nop.Services/Catalog/ProductService.cs", "    public virtual async Task DeleteProductAsync(Product product)\n    {\n",
        "        ArgumentNullException.ThrowIfNull(product);\n", "    public virtual Task Probe{0}ProductAsync(Product product) => Task.CompletedTask;\n\n", ["first", "second", "body", "api", "build", "build-second"]),
    new("orchardcore", "OrchardCore", "https://github.com/OrchardCMS/OrchardCore", "61ed01683a5fa7d5ac9f9bc60cdba3acda0aef84", "OrchardCore.slnx",
        "src/OrchardCore/OrchardCore.Abstractions/Modules/Extensions/StringExtensions.cs", "    public static byte[] ToByteArray(this string hex)\n    {\n",
        "        ArgumentNullException.ThrowIfNull(hex);\n", "    public static int Probe{0}() => {0};\n\n", ["first", "api"]),
];
(string Name, string Title)[] steps =
[
    ("first", "First check, empty cache"), ("second", "The same code in a second worktree"), ("body", "Check after an edit in a method body"),
    ("api", "Check after a new public method in a project others depend on"), ("build", "`dotnet build` after `sfah link`, first worktree"), ("build-second", "`dotnet build` after `sfah link`, second worktree"),
];
var document = Host.At("docs/merged-speed.md");
var work = Host.At("artifacts/versions");
var subject = subjects[0];
string[] trees = [];

return Host.Script(() =>
{
    if (args is ["report", ..])
    {
        var text = Report();
        if (!args.Contains("--check"))
            File.WriteAllText(document, text);
        else if (!File.Exists(document) || File.ReadAllText(document) != text)
            throw new Refusal("docs/merged-speed.md не совпадает с данными: mise run profile:versions:report");
        return;
    }
    string Option(string name, string fallback) => Array.IndexOf(args, name) is >= 0 and var at && at + 1 < args.Length ? args[at + 1] : fallback;
    var runs = int.Parse(Option("--runs", "3"));
    var project = Option("--project", subject.Name);
    subject = subjects.FirstOrDefault(known => known.Name == project) ?? throw new Refusal($"--project: {string.Join(" или ", subjects.Select(known => known.Name))}");
    trees = [Path.Combine(work, subject.Name, "first"), Path.Combine(work, subject.Name, "second-worktree")];
    var before = Option("--before", "") is { Length: > 0 } revision ? Git("--short=7", revision) : throw new Refusal("нужен --before <коммит>");
    var programs = new[] { ("before", BuildBefore(before)), ("after", Host.At("artifacts/dist/bin/sfah")) };
    if (!Directory.Exists(trees[1]))
    {
        Host.Delete(trees[0]);
        Directory.CreateDirectory(trees[0]);
        Host.Run("git", ["init", "-q"], directory: trees[0]);
        Host.Run("git", ["fetch", "-q", "--depth", "1", subject.Url, subject.Commit], directory: trees[0]);
        Host.Run("git", ["checkout", "-q", "FETCH_HEAD"], directory: trees[0]);
        Host.Run("git", ["worktree", "add", "-q", "--detach", trees[1]], directory: trees[0]);
    }
    var lines = new List<string> { "version\trun\tstep\tseconds" };
    for (var run = 1; run <= runs; run++)
    {
        foreach (var (version, sfah) in run % 2 == 1 ? programs : programs.Reverse())
        {
            foreach (var (step, seconds) in Round(sfah))
            {
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"{version}\t{run}\t{step}\t{seconds:0.00}"));
                Console.WriteLine(lines[^1]);
            }
        }
    }
    if (runs < 3)
        return;
    var data = Data(subject);
    Directory.CreateDirectory(Path.GetDirectoryName(data)!);
    File.WriteAllLines(data, lines);
    Console.WriteLine(Provenance.Write([data], $"mise run profile:versions -- --before {before} --project {subject.Name} --runs {runs}", [(subject.Name, $"{subject.Url}@{subject.Commit}")],
        [("sdk", Sdk), ("runs", $"{runs}"), ("solution", subject.Solution), ("before", before), .. Provenance.Code.Select(name => ("before " + name, Git($"{before}:{name}")))]));
});

static string Git(params string[] revision) => Host.Output("git", ["-C", Host.Root, "rev-parse", .. revision]).Trim();

// Прежняя версия собирается из git в отдельной папке. Roslyn с патчами берётся готовый, если патчи те же.
string BuildBefore(string revision)
{
    var folder = Path.Combine(work, revision);
    var program = Path.Combine(folder, "artifacts/dist/bin/sfah");
    if (File.Exists(program))
        return program;
    Host.Delete(folder);
    Directory.CreateDirectory(folder);
    var archive = folder + ".tar";
    Host.Run("git", ["-C", Host.Root, "archive", "-o", archive, revision]);
    TarFile.ExtractToDirectory(archive, folder, overwriteFiles: true);
    File.Delete(archive);
    if (Git($"{revision}:roslyn") == Git("HEAD:roslyn"))
    {
        foreach (var ready in new[] { "artifacts/roslyn", "artifacts/stamps", ".roslyn" })
            Host.Copy(Host.At(ready), Path.Combine(folder, ready));
    }
    Host.Run("dotnet", ["run", "--file", "scripts/build.cs"], directory: folder);
    return program;
}

List<(string Step, double Seconds)> Round(string sfah)
{
    foreach (var tree in trees)
    {
        Probe.Run("git", ["checkout", "-q", "--", "."], tree).Require();
        Probe.Run("git", ["clean", "-xdffq"], tree).Require();
        File.WriteAllText(Path.Combine(tree, "global.json"), "{\"sdk\":{\"version\":\"" + Sdk + "\",\"rollForward\":\"disable\"}}");
        Probe.Run("dotnet", ["restore", subject.Solution, "-v:q"], tree, [("MSBUILDDISABLENODEREUSE", "1")]).Require();
    }
    var home = Path.Combine(work, "home");
    Host.Delete(home);
    // sfah link пишет импорт в папку расширений MSBuild. Здесь она своя.
    (string, string?)[] environment = [("SFAH_HOME", home), ("XDG_DATA_HOME", home + "/data"), ("MSBUILDDISABLENODEREUSE", "1"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0")];
    var answers = new List<(string, double)>();
    // Воркер не запоминает хеш файла, записанного только что.
    void Settle() => Thread.Sleep(1500);
    void Timed(string step, string program, string[] command, string tree)
    {
        Settle();
        var answer = Probe.Run(program, command, tree, environment, seconds: 1200);
        answer.Require();
        answers.Add((step, answer.Seconds));
    }
    try
    {
        Timed("first", sfah, ["check", subject.Solution], trees[0]);
        if (subject.Has("second"))
            Timed("second", sfah, ["check", subject.Solution], trees[1]);
        // Правка короткая, и один замер на круг тонет в шуме.
        for (var edit = 1; edit <= BodyEdits && subject.Has("body"); edit++)
        {
            Insert(trees[0], subject.Method + subject.Statement);
            Timed("body", sfah, ["check", subject.Solution], trees[0]);
        }
        for (var edit = 1; edit <= Edits; edit++)
        {
            Insert(trees[0], string.Format(CultureInfo.InvariantCulture, subject.Member, edit) + subject.Method);
            Timed("api", sfah, ["check", subject.Solution], trees[0]);
        }
        if (!subject.Has("build"))
            return answers;
        Probe.Run("git", ["checkout", "-q", "--", subject.Source], trees[0]).Require();
        Probe.Run(sfah, ["link"], trees[0], environment).Require();
        Timed("build", "dotnet", ["build", subject.Solution, "-v:q", "-clp:NoSummary"], trees[0]);
        Timed("build-second", "dotnet", ["build", subject.Solution, "-v:q", "-clp:NoSummary"], trees[1]);
        // Подмена csc при сбое молча зовёт стоковый, и тогда замерен был бы не sfah.
        if (Directory.GetFiles(Path.Combine(home, "cache"), "*", SearchOption.AllDirectories).Length == 0)
            throw new Refusal("сборки прошли мимо sfah");
    }
    finally
    {
        Probe.Run(sfah, ["stop"], work, environment);
    }
    return answers;
}

void Insert(string tree, string text)
{
    var path = Path.Combine(tree, subject.Source);
    var bytes = File.ReadAllBytes(path);
    var source = Encoding.UTF8.GetString(bytes);
    var newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
    var from = subject.Method.Replace("\n", newline, StringComparison.Ordinal);
    if (!source.Contains(from, StringComparison.Ordinal))
        throw new Refusal($"{subject.Source}: место правки не найдено");
    File.WriteAllBytes(path, Encoding.UTF8.GetBytes(source.Replace(from, text.Replace("\n", newline, StringComparison.Ordinal), StringComparison.Ordinal)));
}

string Data(Subject subject) => Host.At($"profiling/results/versions/{subject.Name}.tsv");

string Report()
{
    static double Median(IEnumerable<double> values) => values.Order().ToArray() is var sorted ? sorted[sorted.Length / 2] : 0;
    static string Cell(IEnumerable<double> values) => string.Create(CultureInfo.InvariantCulture, $"{Median(values):0.0} ({values.Min():0.0}–{values.Max():0.0})");
    var text = new StringBuilder($"""
        # Speed of the merged version

        Two versions of Software Factory at Home on the same solutions, SDK {Sdk}. "Before" is the commit named above each table, "after" is the code of the passport. Times are seconds of the whole command: the median, the smallest and the largest in parentheses. Every run makes {BodyEdits} edits in a body and {Edits} of the other kind, and all of them count. The versions take turns; every round starts with an empty cache and a new daemon, and the packages are already restored.

        """.ReplaceLineEndings("\n"));
    foreach (var measured in subjects.Where(subject => File.Exists(Data(subject))))
    {
        var session = Provenance.Load(Data(measured))["sessions"]!.AsArray()[^1]!;
        var rows = File.ReadLines(Data(measured)).Skip(1).Select(line => line.Split('\t')).ToLookup(row => (row[0], row[2]), row => double.Parse(row[3], CultureInfo.InvariantCulture));
        text.Append($"\n## {measured.Title}\n\n{measured.Url}, commit `{measured.Commit[..7]}`, {measured.Solution}. Before: `{session["before"]}`. Runs: {session["runs"]}.\n\n| Step | Before | After | Change |\n|---|---|---|---|\n");
        foreach (var (name, title) in steps.Where(step => measured.Has(step.Name)))
        {
            var (old, now) = (rows[("before", name)], rows[("after", name)]);
            text.Append(CultureInfo.InvariantCulture, $"| {title} | {Cell(old)} | {Cell(now)} | {(Median(now) / Median(old) - 1) * 100:+0;−0;0} % |\n");
        }
        var machine = session["machine"]!;
        text.Append(CultureInfo.InvariantCulture, $"\nMachine: {machine["cpu"]}, {machine["cores"]} cores, {machine["memory_gb"]} GB, {machine["system"]}, {((string)session["date"]!)[..10]}. Data and passport: `profiling/results/versions`.\n\n");
        text.Append($"```shell\n{session["command"]}\n```\n");
    }
    text.Append("\nThis page is checked with `mise run profile:versions:report -- --check`.\n");
    return text.ToString();
}

/// <param name="Source">Файл правок в проекте, от которого зависят другие.</param>
/// <param name="Method">Начало метода в нём: после него встаёт Statement, перед ним Member.</param>
internal sealed record Subject(string Name, string Title, string Url, string Commit, string Solution, string Source, string Method, string Statement, string Member, string[] Steps)
{
    public bool Has(string step) => Steps.Contains(step);
}
