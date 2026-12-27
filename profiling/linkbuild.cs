#!/usr/bin/env dotnet
// Сборка после sfah link: пик памяти воркера, время и байты результата на Microsoft.CodeAnalysis.CSharp. Три стороны по очереди: нынешний воркер,
// воркер без патча Roslyn 0004 и обычный dotnet build стоковым csc.
//
//   mise run profile:linkbuild                    собрать воркер без патча и замерить, 5 кругов (Linux, около получаса)
//   mise run profile:linkbuild -- --runs 1        пробный прогон, данные не записываются
//   mise run profile:linkbuild:report [-- --check]  построить profiling/LINKBUILD.md по данным или сверить его
//
// Круг одной стороны: дерево как после git clone, dotnet restore, пустой кэш и новый демон, один dotnet build. Пик памяти — VmHWM процесса воркера.
// Порядок сторон сдвигается с каждым кругом.
#:include ../scripts/lib/Probe.cs
using System.Formats.Tar;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

const string Sdk = "11.0.100";
const string Patch = "0004-no-bodies-for-suppressors.patch";
const string Project = "Portable/Microsoft.CodeAnalysis.CSharp.csproj";
const string Assembly = "Microsoft.CodeAnalysis.CSharp";
const int Least = 5, BudgetMb = 6000;
(string Name, string Title)[] sides =
[
    ("patched", "Software Factory at Home"),
    ("unpatched", "Software Factory at Home without patch 0004"),
    ("stock", "Standard compiler, no `sfah link`"),
];
var document = Host.At("profiling/LINKBUILD.md");
var data = Host.At("profiling/results/linkbuild/roslyn.tsv");
var work = Host.At("artifacts/linkbuild");
var subject = Path.Combine(work, "subject");

return Host.Script(() =>
{
    if (args is ["report", ..])
    {
        var text = Report();
        if (!args.Contains("--check"))
            File.WriteAllText(document, text);
        else if (!File.Exists(document) || File.ReadAllText(document) != text)
            throw new Refusal("profiling/LINKBUILD.md не совпадает с данными: mise run profile:linkbuild:report");
        else
            Console.WriteLine("profiling/LINKBUILD.md: соответствует данным");
        return;
    }
    var runs = args switch
    {
        [] => Least,
        ["--runs", var count] => int.Parse(count, CultureInfo.InvariantCulture),
        _ => throw new Refusal("нужно: [--runs N] или report [--check]"),
    };
    if (!OperatingSystem.IsLinux())
        throw new Refusal("замер читает /proc и работает только на Linux");
    var programs = new Dictionary<string, string?> { ["patched"] = Host.At("artifacts/dist/bin/sfah"), ["unpatched"] = BuildUnpatched(), ["stock"] = null };
    PrepareSubject();

    var lines = new List<string> { "side\trun\tseconds\tpeak_mb\tdll_sha256\tpdb_sha256" };
    for (var run = 1; run <= runs; run++)
    {
        for (var turn = 0; turn < sides.Length; turn++)
        {
            var side = sides[(run - 1 + turn) % sides.Length].Name;
            var result = Round(side, programs[side]);
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"{side}\t{run}\t{result.Seconds:0.00}\t{result.Peak}\t{result.Dll}\t{result.Pdb}"));
            Console.WriteLine(lines[^1]);
        }
    }
    if (runs < Least)
        return;
    Directory.CreateDirectory(Path.GetDirectoryName(data)!);
    File.WriteAllText(data, string.Join('\n', lines) + "\n");
    var commit = File.ReadLines(Host.At("roslyn/versions.txt")).First(line => line.StartsWith(Sdk, StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
    Console.WriteLine(Provenance.Write([data], $"mise run profile:linkbuild -- --runs {runs}",
        [("roslyn", $"https://github.com/dotnet/dotnet@{commit}")],
        [("sdk", Sdk), ("runs", $"{runs}"), ("memory_budget_mb", $"{BudgetMb}"), ("without", Patch)],
        [.. Provenance.Code, "scripts/build.cs", "scripts/lib", "profiling/linkbuild.cs"]));
});

// Тот же репозиторий из HEAD, но без одного патча: собирается целиком, со своим Roslyn.
string BuildUnpatched()
{
    var folder = Path.Combine(work, "unpatched");
    var program = Path.Combine(folder, "artifacts/dist/bin/sfah");
    var stamp = Path.Combine(folder, ".built");
    var state = string.Join(' ', Provenance.Code.Append("scripts").Select(name => Host.Output("git", "rev-parse", $"HEAD:{name}").Trim()));
    if (File.Exists(program) && File.Exists(stamp) && File.ReadAllText(stamp) == state)
        return program;
    Host.Delete(folder);
    Directory.CreateDirectory(folder);
    var archive = folder + ".tar";
    Host.Run("git", ["archive", "-o", archive, "HEAD"]);
    TarFile.ExtractToDirectory(archive, folder, overwriteFiles: true);
    File.Delete(archive);
    File.Delete(Path.Combine(folder, "roslyn/patches", Sdk, Patch));
    Host.Run("dotnet", ["run", "--file", "scripts/build.cs"], directory: folder);
    File.WriteAllText(stamp, state);
    return program;
}

// Один проект компилятора C# из исходников с нашими патчами. Соседняя Microsoft.CodeAnalysis берётся готовой сборкой, настройки Roslyn — пустые,
// поэтому анализаторы и подавители те, что SDK подключает сам. Так же готовит проект profiling/firstcheck.
void PrepareSubject()
{
    Host.Delete(subject);
    var source = Host.At($".roslyn/{Sdk}/src/roslyn/src/Compilers/CSharp");
    var built = Host.At($"artifacts/obj/roslyn-{Sdk}");
    foreach (var folder in new[] { "Portable", "CSharpAnalyzerDriver" })
        Host.Copy(Path.Combine(source, folder), Path.Combine(subject, folder), "bin", "obj");
    var references = Directory.CreateDirectory(Path.Combine(subject, "refs")).FullName;
    foreach (var file in new[] { "CSharpResources.cs", "Microsoft.CodeAnalysis.CSharp.props", "Microsoft.CodeAnalysis.CSharp.snk" })
        File.Copy(Path.Combine(built, file), Path.Combine(references, file));
    File.Copy(Host.At($"artifacts/roslyn/{Sdk}/Microsoft.CodeAnalysis.dll"), Path.Combine(references, "Microsoft.CodeAnalysis.dll"));
    File.WriteAllText(Path.Combine(subject, "global.json"), "{\"sdk\":{\"version\":\"" + Sdk + "\",\"rollForward\":\"disable\"}}");
    File.WriteAllText(Path.Combine(subject, "Directory.Build.props"), "<Project />");
    File.WriteAllText(Path.Combine(subject, "Directory.Build.targets"), "<Project />");
    File.WriteAllText(Path.Combine(subject, "Directory.Packages.props"), "<Project />");
    File.WriteAllText(Path.Combine(subject, ".gitignore"), "bin/\nobj/\n");
    // Проект ссылается на соседей внутри дерева Roslyn. Здесь их нет, вместо них готовая сборка и лежащие рядом файлы.
    Host.Run("git", ["init", "-q"], directory: subject);
    Host.Run("git", ["apply", "-p2", Host.At("profiling/firstcheck/roslyn.patch")], directory: subject);
    Host.Run("git", ["add", "-A", "-f", "."], directory: subject);
    Host.Run("git", ["-c", "user.name=bench", "-c", "user.email=bench@localhost", "commit", "-q", "-m", "subject"], directory: subject);
}

(double Seconds, long Peak, string Dll, string Pdb) Round(string side, string? sfah)
{
    Host.Run("git", ["clean", "-xdffq"], directory: subject);
    var home = Path.Combine(work, "home-" + side);
    Host.Delete(home);
    // sfah link пишет импорт в папку расширений MSBuild. У каждой стороны она своя, у стоковой пустая.
    (string, string?)[] environment =
    [
        ("SFAH_HOME", home), ("XDG_DATA_HOME", home + "-data"), ("SFAH_MEMORY_MB", $"{BudgetMb}"),
        ("MSBUILDDISABLENODEREUSE", "1"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0"),
    ];
    Host.Delete(home + "-data");
    Probe.Run("dotnet", ["restore", Project, "-v:q"], subject, environment).Require();
    try
    {
        if (sfah is not null)
            Probe.Run(sfah, ["link"], subject, environment).Require();
        // Воркер не запоминает хеш файла, записанного только что.
        Thread.Sleep(1500);
        // Стоковой стороне сервер компилятора не нужен: он пережил бы круг, а воркер каждый раз новый.
        var answer = Probe.Run("dotnet", ["build", Project, "--no-restore", "-v:q", "-clp:NoSummary", .. sfah is null ? new[] { "-p:UseSharedCompilation=false" } : []],
            subject, environment, seconds: 1200);
        answer.Require();
        var peak = 0L;
        if (sfah is not null)
        {
            peak = PeakMb(home);
            // Подмена csc при сбое молча зовёт стоковый, и тогда замерен был бы не sfah.
            if (!Directory.Exists(Path.Combine(home, "cache")) || Directory.GetFiles(Path.Combine(home, "cache"), "*", SearchOption.AllDirectories).Length == 0)
                throw new Refusal($"{side}: сборка прошла мимо sfah");
        }
        return (answer.Seconds, peak, Hash("dll"), Hash("pdb"));
    }
    finally
    {
        if (sfah is not null)
            Probe.Run(sfah, ["stop"], work, environment);
    }

    string Hash(string extension)
    {
        var obj = Path.Combine(subject, "Portable/obj");
        var file = Directory.GetFiles(obj, $"{Assembly}.{extension}", SearchOption.AllDirectories).Single(path => Path.GetDirectoryName(path)! is var at && !at.EndsWith("ref", StringComparison.Ordinal));
        return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
    }
}

// Наибольшая резидентная память воркера этого демона с его запуска.
static long PeakMb(string home)
{
    var peaks = new List<long>();
    foreach (var process in Directory.GetDirectories("/proc").Where(path => int.TryParse(Path.GetFileName(path), out _)))
    {
        try
        {
            if (!File.ReadAllText(Path.Combine(process, "cmdline")).Contains("sfah-worker-roslyn.dll", StringComparison.Ordinal)
                || !File.ReadAllText(Path.Combine(process, "environ")).Split('\0').Contains($"SFAH_HOME={home}"))
                continue;
            var line = File.ReadLines(Path.Combine(process, "status")).First(line => line.StartsWith("VmHWM:", StringComparison.Ordinal));
            peaks.Add(long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024);
        }
        // Процесс завершился, пока его читали, или это чужой процесс.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
    return peaks.Count == 1 ? peaks[0] : throw new Refusal($"воркеров у демона {home}: {peaks.Count}, а нужен один");
}

string Report()
{
    static double Median(double[] values) => values.Order().ToArray() is var sorted ? (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2 : 0;
    static string Cell(double[] values, string format) =>
        $"{Median(values).ToString(format, CultureInfo.InvariantCulture)} ({values.Min().ToString(format, CultureInfo.InvariantCulture)}–{values.Max().ToString(format, CultureInfo.InvariantCulture)})";
    var session = Provenance.Load(data)["sessions"]!.AsArray()[^1]!;
    var rows = File.ReadLines(data).Skip(1).Select(line => line.Split('\t')).ToLookup(row => row[0]);
    double[] Column(string side, int column) => [.. rows[side].Select(row => double.Parse(row[column], CultureInfo.InvariantCulture))];
    // Одинаковы ли файлы во всех запусках всех сторон.
    string Same(int column) => rows.SelectMany(side => side).Select(row => row[column]).Distinct().Count() == 1
        ? "the same in every run of all three sides"
        : "**not** the same in all runs";
    var machine = session["machine"]!;
    var text = new StringBuilder($"""
        # Building after `sfah link`: memory and time

        Built by `mise run profile:linkbuild:report` from `profiling/results/linkbuild`, do not edit.

        After `sfah link` an ordinary `dotnet build` hands the compiling to Software Factory at Home, which does it in a long-running process called the worker. Patch 0004 is a small change to the C# compiler that lets the worker forget parts of its work as soon as nothing needs them. This page shows what the patch saves.

        What is built: the C# compiler itself (`{Assembly}`), one large project. Every run starts with an empty cache and a new worker, and the packages are already downloaded. The sides take turns. Each cell is the median, with the smallest and the largest run in brackets. All numbers are measured.

        | Side | Build time, s | Largest memory of the worker, MB | Runs |
        |---|---|---|---|

        """.ReplaceLineEndings("\n"));
    foreach (var (side, title) in sides)
        text.Append($"| {title} | {Cell(Column(side, 2), "0.0")} | {(side == "stock" ? "not measured" : Cell(Column(side, 3), "0"))} | {rows[side].Count()} |\n");
    var (with, without) = (Median(Column("patched", 3)), Median(Column("unpatched", 3)));
    text.Append(CultureInfo.InvariantCulture, $"""

        Calculated from the medians: with the patch the worker needs {without - with:0} MB less memory at its largest, {(1 - with / without) * 100:0} % of what it needs without the patch.

        The built library is {Same(4)}, and its debugging file is {Same(5)}.

        Machine: {machine["cpu"]}, {machine["cores"]} cores, {machine["memory_gb"]} GB, {machine["system"]}, {((string)session["date"]!)[..10]}. SDK {session["sdk"]}. The data and its passport are in `profiling/results/linkbuild`.

        ```shell
        {session["command"]}
        mise run profile:linkbuild:report -- --check
        ```

        """.ReplaceLineEndings("\n"));
    return text.ToString();
}
