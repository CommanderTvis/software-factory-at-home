#!/usr/bin/env dotnet
// Замер: воркер и движок C# в машинном коде против тех же на среде выполнения .NET. Только Linux: память читается из /proc.
//   mise run profile:native                        все варианты по пять заходов, пишет profiling/results/native/native.tsv и sizes.tsv
//   mise run profile:native -- --rounds 1 --sdk 11.0.100 --subject web --out ПАПКА     проба, данных репозитория не трогает
//   mise run profile:native:report                 docs/native-csharp.md по этим данным, -- --check сверяет готовый с данными
//
// Варианты меняет только окружение, сборка sfah одна и та же:
//   native   как поставляется: анализаторы и генераторы SDK внутри воркера
//   helper   SFAH_NATIVE_ANALYZERS=0: воркер в машинном коде отдаёт все проекты с анализаторами помощнику. Цена границы между процессами
//   runtime  SFAH_NATIVE=0: прежний воркер и прежний движок с машинным кодом crossgen2 и JIT
#:include ../scripts/lib/Provenance.cs
#:include ../scripts/lib/Host.cs
#:include ../scripts/lib/Options.cs
#:include lib/Table.cs
#:include lib/Shell.cs

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

string[] header = ["sdk", "subject", "variant", "round", "metric", "value"];
var data = Path.Combine(Provenance.Root, "profiling/results/native/native.tsv");
var sizes = Path.Combine(Provenance.Root, "profiling/results/native/sizes.tsv");
var document = Path.Combine(Provenance.Root, "docs/native-csharp.md");

return Provenance.Run(() =>
{
    if (args is ["report", ..])
        Report(args.Contains("--check"));
    else
        Measure(new Options(args, "[--rounds 5] [--sdk ВЕРСИЯ] [--subject web|csvhelper] [--out ПАПКА]", ["--rounds", "--sdk", "--subject", "--out"]));
});

void Measure(Options options)
{
    if (!OperatingSystem.IsLinux())
        throw new Refusal("замер читает /proc, он только для Linux");
    string[] code = ["src", "worker", "engine", "roslyn", "scripts/lib"];
    var target = options["--out"];
    if (target is null)
        Provenance.Require([.. code, "profiling/native.cs"]);
    var rounds = int.Parse(options["--rounds"] ?? "5", CultureInfo.InvariantCulture);
    var work = Path.Combine(Path.GetTempPath(), "sfah-native-bench");
    var rows = new List<object[]>();
    var subjects = Subject.All.Where(subject => options["--subject"] is null || subject.Name == options["--subject"]).ToArray();
    var sdks = File.ReadLines(Host.At("roslyn/versions.txt")).Where(line => line.Trim() is not "" and not ['#', ..]).Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0])
        .Where(sdk => options["--sdk"] is null || sdk == options["--sdk"]).ToArray();
    foreach (var sdk in sdks)
        foreach (var subject in subjects.Where(subject => subject.Sdk is null || subject.Sdk == sdk))
        {
            var tree = Path.Combine(work, $"{subject.Name}-{sdk}");
            subject.Prepare(tree, sdk);
            for (var round = 0; round < rounds; round++)
            {
                // Порядок вариантов меняется от захода к заходу: прогрев диска и машины достаётся всем поровну.
                foreach (var variant in Enumerable.Range(0, Session.Variants.Length).Select(i => Session.Variants[(i + round) % Session.Variants.Length]))
                {
                    using var session = new Session(variant, tree, Path.Combine(work, "home"));
                    foreach (var (metric, value) in session.Run(subject))
                        rows.Add([sdk, subject.Name, variant, round + 1, metric, value]);
                    Console.WriteLine($"{sdk} {subject.Name} {variant} {round + 1}: {string.Join(", ", rows.TakeLast(Session.Metrics.Length).Where(row => (string)row[2] == variant).Select(row => $"{row[4]} {row[5]:0.##}"))}");
                }
            }
        }
    var folder = Directory.CreateDirectory(target ?? Path.GetDirectoryName(data)!).FullName;
    var file = Path.Combine(folder, "native.tsv");
    Table.Write(file, header, rows);
    var weights = Path.Combine(folder, "sizes.tsv");
    Table.Write(weights, ["sdk", "file", "bytes"], sdks.SelectMany(Sizes));
    if (target is null)
        Provenance.Write([data, sizes], "mise run profile:native" + string.Concat(args.Select(argument => " " + argument)), subjects.Select(subject => (subject.Name, subject.Source)),
            [("rounds", rounds.ToString(CultureInfo.InvariantCulture)), ("edits", Session.Edits.ToString(CultureInfo.InvariantCulture))], code);
}

IEnumerable<object[]> Sizes(string sdk)
{
    var folder = Host.At($"artifacts/dist/libexec/sfah/workers/roslyn-{sdk}");
    var native = new[] { "sfah-worker-native", $"engine/{sdk}/MSBuild" };
    foreach (var name in native)
        yield return [sdk, Path.GetFileName(name), new FileInfo(Path.Combine(folder, name)).Length];
    yield return [sdk, "runtime", Host.Files(folder).Where(file => Path.GetExtension(file) is not ".pdb" and not ".so" && !native.Contains(Path.GetRelativePath(folder, file))).Sum(file => new FileInfo(file).Length)];
}

void Report(bool check)
{
    var passport = Provenance.Load(data, sizes);
    var rows = Table.Read(data);
    var weights = Table.Read(sizes);
    double[] Values(string sdk, string subject, string variant, string metric) =>
        [.. rows.Where(row => row["sdk"] == sdk && row["subject"] == subject && row["variant"] == variant && row["metric"] == metric).Select(row => double.Parse(row["value"], CultureInfo.InvariantCulture)).Order()];
    static double Median(double[] values) => values.Length % 2 == 1 ? values[values.Length / 2] : (values[values.Length / 2 - 1] + values[values.Length / 2]) / 2;
    static string Cell(double[] values) => values.Length == 0 ? "–" : $"{Median(values).ToString("0", CultureInfo.InvariantCulture)} ({values[0].ToString("0", CultureInfo.InvariantCulture)}–{values[^1].ToString("0", CultureInfo.InvariantCulture)})";
    var text = new System.Text.StringBuilder();
    var session = passport["sessions"]!.AsArray()[^1]!;
    text.Append($"""
        # The C# compiler and the build engine in native code

        Software Factory at Home compiles its C# worker (the patched Roslyn) and its build engine (MSBuild and the tasks of the SDK) ahead of time
        with NativeAOT. This page compares them with the same code on the .NET runtime, which is still used for analyzers, generators and tasks that
        do not come from the SDK. How it works: [architecture.md](architecture.md).

        `mise run profile:native` repeats the measurement, `mise run profile:native:report` rebuilds this page. Every cell is the median of
        {session["rounds"]} rounds, with the lowest and highest in brackets. Each round starts with an empty cache and new processes.

        - `native`: as shipped on Linux x64.
        - `helper`: the native worker, told to treat the analyzers of the SDK as foreign. It hands every project to a worker on the runtime.
          The difference from `runtime` is the price of the process boundary and of the second process.
        - `runtime`: the same worker and engine on the .NET runtime, precompiled with crossgen2.

        """);
    text.Append("""

        The ASP.NET project shows the usual case and the price of the boundary: its project has the analyzers and generators of the SDK.
        CsvHelper shows a larger compilation: for netstandard2.1 the library has no analyzers, so `native` and `helper` do the same work for it.
        Its small second project has an analyzer from a package, so the first check starts the helper in both columns.

        """);
    foreach (var group in rows.GroupBy(row => (Sdk: row["sdk"], Subject: row["subject"])))
    {
        text.Append($"\n## {Subject.All.Single(subject => subject.Name == group.Key.Subject).Title}, SDK {group.Key.Sdk}\n\n| | {string.Join(" | ", Session.Variants)} |\n|---|{string.Concat(Session.Variants.Select(_ => "--:|"))}\n");
        foreach (var (metric, title) in Session.Metrics)
            text.Append($"| {title} | {string.Join(" | ", Session.Variants.Select(variant => Cell(Values(group.Key.Sdk, group.Key.Subject, variant, metric))))} |\n");
    }
    text.Append("\n## Size on disk, MB\n\n| | worker | build engine | the same on the runtime, both |\n|---|--:|--:|--:|\n");
    foreach (var group in weights.GroupBy(row => row["sdk"]))
    {
        string Size(string name) => (double.Parse(group.Single(row => row["file"] == name)["bytes"], CultureInfo.InvariantCulture) / 1e6).ToString("0.0", CultureInfo.InvariantCulture);
        text.Append($"| SDK {group.Key} | {Size("sfah-worker-native")} | {Size("MSBuild")} | {Size("runtime")} |\n");
    }
    text.Append("\nThe last column does not include the .NET runtime itself, which comes with the SDK. The files on the runtime are still shipped: they serve foreign code.\n");
    var ready = text.ToString();
    if (!check)
        File.WriteAllText(document, ready);
    else if (!File.Exists(document) || File.ReadAllText(document) != ready)
        throw new Refusal("docs/native-csharp.md не совпадает с данными: mise run profile:native:report");
}

/// <param name="Sdk">Единственный SDK, которым собирается проект. null: любой.</param>
/// <param name="Edited">Файл, тело метода в котором правится.</param>
/// <param name="Before">Строка, перед которой встаёт правка.</param>
internal sealed record Subject(string Name, string Title, string Source, string? Sdk, string Project, string Edited, string Before, string Edit)
{
    public static readonly Subject[] All =
    [
        new("web", "New ASP.NET project (`dotnet new webapp`)", "dotnet new webapp", null, "", "Pages/Error.cshtml.cs", "        RequestId = ", "        System.Console.WriteLine(\"edit {0}\");"),
// Собирается под одну платформу: под остальные пакеты приносят ILLink.RoslynAnalyzer, а он чужой, и сравнивать стало бы нечего.
        new("csvhelper", "CsvHelper for netstandard2.1, about 22,000 lines", "https://github.com/JoshClose/CsvHelper@85f60c5ea6c117c9473788aeb79217231921a717", null, "src/CsvHelper", "src/CsvHelper/CsvReader.Records.cs", "\t\treturn Map(mapper);", "\t\tSystem.Diagnostics.Debug.WriteLine(\"edit {0}\");"),
    ];

    public void Prepare(string tree, string sdk)
    {
        if (Directory.Exists(tree))
            Host.Delete(tree);
        Directory.CreateDirectory(tree);
        if (Source.StartsWith("https:", StringComparison.Ordinal))
        {
            var (url, commit) = (Source.Split('@')[0], Source.Split('@')[1]);
            Host.Run("git", ["init", "-q", tree]);
            Host.Run("git", ["-C", tree, "fetch", "-q", "--depth", "1", url, commit]);
            Host.Run("git", ["-C", tree, "checkout", "-q", "FETCH_HEAD"]);
            var project = Directory.GetFiles(Path.Combine(tree, Project), "*.csproj").Single();
            File.WriteAllText(project, Regex.Replace(File.ReadAllText(project), "<TargetFrameworks>.*</TargetFrameworks>", "<TargetFrameworks>netstandard2.1</TargetFrameworks>"));
        }
        File.WriteAllText(Path.Combine(tree, "global.json"), $$"""{ "sdk": { "version": "{{sdk}}", "rollForward": "disable" } }""");
        if (!Source.StartsWith("https:", StringComparison.Ordinal))
        {
            Launch.Run("dotnet", ["new", "webapp", "-n", "Web", "-o", ".", "--no-restore"], tree);
            Host.Run("git", ["init", "-q", tree]);
        }
        Launch.Run("dotnet", ["restore"], Path.Combine(tree, Project));
        Host.Run("git", ["-C", tree, "add", "-A"]);
        Host.Run("git", ["-C", tree, "-c", "user.name=x", "-c", "user.email=x@localhost", "commit", "-qm", "start", "--allow-empty"]);
    }
}

internal static class Launch
{
    public static double Run(string program, string[] arguments, string directory, params (string Name, string Value)[] environment)
    {
        var start = new ProcessStartInfo(program, arguments) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        // dotnet run передаёт свои переменные, а у пользователя их нет.
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase) || name is "DOTNET_ROOT_X64").ToArray())
            start.Environment.Remove(name);
        foreach (var (name, value) in environment)
            start.Environment[name] = value;
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var time = watch.Elapsed.TotalMilliseconds;
        return process.ExitCode == 0 ? time : throw new Refusal($"{program} {string.Join(' ', arguments)}: код {process.ExitCode}\n{output}{errors.Result}");
    }
}

/// <summary>Один заход одного варианта: свой демон, пустой кэш.</summary>
internal sealed class Session : IDisposable
{
    public const int Edits = 30;
    public static readonly string[] Variants = ["native", "helper", "runtime"];

    public static readonly (string Name, string Title)[] Metrics =
    [
        ("start", "worker start, ms"), ("first", "first check, ms"), ("early", "check after an edit, 1st to 10th, ms"), ("warm", "check after an edit, 21st to 30th, ms"),
        ("again", "first check of a new worker with a filled cache, ms"), ("idle", "worker memory after its first check, MB"), ("busy", "highest worker memory, MB"),
        ("build", "first build of the project, ms"), ("rebuild", "build after a change of the project file, ms"), ("engine", "build engine memory after a build, MB"),
    ];

    private static readonly string s_sfah = Host.At("artifacts/dist/bin/sfah");
    private readonly string _tree, _home;
    private readonly (string, string)[] _environment;

    public Session(string variant, string tree, string home)
    {
        (_tree, _home) = (tree, home);
        Host.Delete(home);
        _environment = [("SFAH_HOME", home), .. variant switch { "helper" => new[] { ("SFAH_NATIVE_ANALYZERS", "0") }, "runtime" => [("SFAH_NATIVE", "0")], _ => [] }];
        Host.Run("git", ["-C", tree, "checkout", "-q", "."]);
    }

    private double Sfah(Subject subject, params string[] arguments) => Launch.Run(s_sfah, arguments, Path.Combine(_tree, subject.Project), _environment);

    public IEnumerable<(string, double)> Run(Subject subject)
    {
        // План проекта и папки obj для всех одинаковы: первая проверка тратит время на компиляцию, а не на MSBuild.
        Sfah(subject, "check");
        Sfah(subject, "stop");
        foreach (var folder in new[] { "results", "objects" }.Select(name => Path.Combine(_home, "cache", name)).Where(Directory.Exists))
            Directory.Delete(folder, recursive: true);
        var log = Path.Combine(_home, "logs", "daemon.log");
        File.Delete(log);
        yield return ("first", Sfah(subject, "check"));
        yield return ("start", Started(log));
        yield return ("idle", Memory(worker: true, "Pss"));
        var file = Path.Combine(_tree, subject.Edited);
        var text = File.ReadAllText(file);
        var at = text.IndexOf(subject.Before, StringComparison.Ordinal);
        if (at < 0)
            throw new Refusal($"{subject.Edited}: нет строки {subject.Before}");
        var times = new List<double>();
        for (var i = 1; i <= Edits; i++)
        {
            File.WriteAllText(file, text.Insert(at, string.Format(CultureInfo.InvariantCulture, subject.Edit, i) + "\n"));
            times.Add(Sfah(subject, "check"));
        }
        yield return ("early", times.Take(10).Order().ElementAt(5));
        yield return ("warm", times.TakeLast(10).Order().ElementAt(5));
        yield return ("busy", Memory(worker: true, "VmHWM"));
        Sfah(subject, "stop");
        File.WriteAllText(file, text);
        yield return ("again", Sfah(subject, "check"));
        foreach (var folder in Directory.GetDirectories(Path.Combine(_tree, subject.Project), "bin", SearchOption.TopDirectoryOnly).Concat(Directory.GetDirectories(Path.Combine(_tree, subject.Project), "obj")))
            Directory.Delete(folder, recursive: true);
        yield return ("build", Sfah(subject, "build"));
        var project = Directory.GetFiles(Path.Combine(_tree, subject.Project), "*.csproj").Single();
        File.WriteAllText(project, File.ReadAllText(project).Replace("</Project>", "<PropertyGroup><Changed>1</Changed></PropertyGroup></Project>", StringComparison.Ordinal));
        yield return ("rebuild", Sfah(subject, "build"));
        yield return ("engine", Memory(worker: false, "Pss"));
    }

    /// <summary>Сколько демон ждал первого ответа нового воркера.</summary>
    private static double Started(string log) =>
        Regex.Match(File.ReadAllText(log), @"запущен за ([\d.]+) мс") is { Success: true } found ? double.Parse(found.Groups[1].Value, CultureInfo.InvariantCulture) : throw new Refusal($"в {log} нет запуска воркера");

    /// <summary>Мегабайты воркера с помощником или процессов движка с узлами MSBuild. Общие страницы делятся между процессами, пик у каждого свой.</summary>
    private double Memory(bool worker, string field)
    {
        var total = 0L;
        foreach (var process in Directory.GetDirectories("/proc").Where(folder => int.TryParse(Path.GetFileName(folder), out _)))
        {
            try
            {
                if (!File.ReadAllText(process + "/environ").Contains("SFAH_HOME=" + _home + "\0", StringComparison.Ordinal))
                    continue;
                var command = File.ReadAllText(process + "/cmdline");
                var isWorker = command.Contains("sfah-worker-", StringComparison.Ordinal);
                var isEngine = command.Contains("sfah-engine.dll", StringComparison.Ordinal) || command.Contains("/MSBuild\0", StringComparison.Ordinal);
                if (worker ? !isWorker : !isEngine)
                    continue;
                total += long.Parse(Regex.Match(File.ReadAllText(process + (field == "Pss" ? "/smaps_rollup" : "/status")), $@"^{field}:\s+(\d+)", RegexOptions.Multiline).Groups[1].Value, CultureInfo.InvariantCulture);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Процесс закончился или чужой.
            }
        }
        return total > 0 ? total / 1024.0 : throw new Refusal(worker ? "нет процесса воркера" : "нет процесса движка");
    }

    public void Dispose()
    {
        Launch.Run(s_sfah, ["stop"], _tree, _environment);
        Host.Run("git", ["-C", _tree, "checkout", "-q", "."]);
    }
}
