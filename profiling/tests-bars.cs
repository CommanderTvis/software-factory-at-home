#!/usr/bin/env dotnet
// Две границы: полное попадание в кэш не дольше 5 секунд и сборка с нуля не дольше 5 минут. Меряется вся команда вместе с restore, на nopCommerce
// и на тестах OrchardCore: dotnet test, dotnet test после sfah link и sfah test с несколькими тестами.
//
//   mise run profile:tests:bars                                          3 круга; прерванный замер того же кода продолжается
//   mise run profile:tests:bars -- --runs 1 [--subjects orchard] [--ways sfah-test]    пробный прогон
//
// Шаги подряд: clean — после git clone с пустым кэшем, same — та же команда ещё раз, deleted — удалены bin и obj, other — второй worktree с тем же
// содержимым, restarted — первый worktree после остановки демона. Пакеты уже скачаны. Документ строит profile:tests:doc.
#:property PublishAot=false
#:property AllowUnsafeBlocks=true
#:property InvariantGlobalization=true
#:include ../scripts/lib/Provenance.cs
#:include lib/Shell.cs
#:include lib/Table.cs
#:include lib/Toolchain.cs
#:include areas/Study.cs
#:include areas/Marks.cs
#:include areas/Monitor.cs
#:include areas/Session.cs
#:include areas/Subject.cs
#:include areas/Join.cs
#:include areas/NoEmitHost.cs
#:include solution/Projects.cs
#:include solution/Shop.cs
#:include solution/Side.cs
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

return Provenance.Run(() =>
{
    var (runs, subjects, ways) = (Bars.Final, Bars.Subjects, Bars.Ways);
    for (var i = 0; i < args.Length; i += 2)
    {
        var value = i + 1 < args.Length ? args[i + 1] : throw new Refusal($"у {args[i]} нет значения");
        switch (args[i])
        {
            case "--runs":
                runs = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                break;
            case "--subjects":
                subjects = [.. value.Split(',').Select(name => Bars.Subjects.FirstOrDefault(subject => subject.Name == name) ?? throw new Refusal($"нет проекта {name}"))];
                break;
            case "--ways":
                ways = [.. value.Split(',').Select(way => Bars.Ways.Contains(way) ? way : throw new Refusal($"нет способа {way}, есть {string.Join(", ", Bars.Ways)}"))];
                break;
            default:
                throw new Refusal($"непонятно «{args[i]}»: нужны --runs, --subjects и --ways");
        }
    }
    if (!OperatingSystem.IsLinux() || Linux.geteuid() != 0)
        throw new Refusal("нужны Linux и root");
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
    var isFinal = runs >= Bars.Final && subjects.Length == Bars.Subjects.Length && ways.Length == Bars.Ways.Length;
    if (Shell.Output("git", ["-C", Toolchain.Repo, "status", "--porcelain", "--", .. Bars.Code]) is { Length: > 0 } changed && isFinal)
        throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");
    // Ряд на другом коде — другой замер, поэтому сохранённые ряды лежат под своим кодом.
    var code = isFinal ? string.Concat(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
        string.Concat(Bars.Code.Select(path => Shell.Output("git", ["-C", Toolchain.Repo, "rev-parse", $"HEAD:{path}"])))))).Take(16)) : null;
    foreach (var subject in subjects)
        subject.Prepare();
    List<object[]> rows = [];
    for (var run = 1; run <= runs; run++)
    {
        foreach (var subject in subjects)
        {
            foreach (var way in ways)
                rows.AddRange(Bars.Saved(subject, way, run, code));
        }
    }
    var folder = Path.Combine(Toolchain.Repo, "profiling/results/tests");
    Directory.CreateDirectory(folder);
    var file = Path.Combine(folder, isFinal ? "bars.tsv" : "bars.pilot.tsv");
    Table.Write(file, ["subject", "way", "step", "run", "seconds", "tests_s", "cpu_s", "peak_mb", "built_by"], rows);
    var sizes = Path.Combine(folder, isFinal ? "bars.sizes.tsv" : "bars.pilot.sizes.tsv");
    Table.Write(sizes, ["subject", "projects", "cs_lines", "cshtml_files"], subjects.Select(subject => subject.Size()).ToList());
    Console.WriteLine(Provenance.Write([file, sizes], "mise run profile:tests:bars", [.. subjects.Select(subject => (subject.Name, $"{subject.Url}@{subject.Commit}"))],
        [("stage", isFinal ? "final" : "pilot"), ("sdk", Shell.Output("dotnet", ["--version"], subjects[0].Trees[0]).Trim()), ("runs", $"{runs}"), .. subjects.Select(subject => ($"target_{subject.Name}", subject.Target))], Bars.Code));

    static void Stop(PosixSignalContext context)
    {
        Side.Abort();
        Environment.Exit(130);
    }
});

/// <param name="Filter">Параметры dotnet test, которые выбирают тесты.</param>
/// <param name="Passed">Сколько тестов обязано пройти.</param>
internal sealed record Shelf(string Name, string Url, string Commit, string Target, bool IsPlatform, string[] Filter, int Passed)
{
    public string[] Trees { get; } = [Path.Combine(Toolchain.Work, "bars", Name, "first"), Path.Combine(Toolchain.Work, "bars", Name, "second")];

    public void Prepare()
    {
        Toolchain.Checkout(Trees[0], Url, Commit);
        if (!Directory.Exists(Trees[1]))
            Shell.Run("git", ["-C", Trees[0], "worktree", "add", "-q", "--detach", Trees[1]]);
        // Первый restore скачивает пакеты, в замер это не входит.
        Shell.Output("dotnet", ["restore", Target], Trees[0], [("MSBUILDDISABLENODEREUSE", "1")]);
    }

    public string[] Folders => [.. Directory.EnumerateDirectories(Trees[0], "obj", SearchOption.AllDirectories).Where(folder => Directory.EnumerateFiles(folder, "*.FileListAbsolute.txt", SearchOption.AllDirectories).Any()).Select(folder => Path.GetDirectoryName(folder)!)];

    public object[] Size()
    {
        var folders = Folders;
        string[] Sources(string pattern) => [.. folders.SelectMany(folder => Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories)).Distinct()
            .Where(path => !path.Contains("/obj/", StringComparison.Ordinal) && !path.Contains("/bin/", StringComparison.Ordinal))];
        return [Name, folders.Length, Sources("*.cs").Sum(path => File.ReadLines(path).Count()), Sources("*.cshtml").Length];
    }
}

internal static class Bars
{
    public const int Final = 3;

    public static readonly string[] Ways = ["dotnet-test", "sfah-link", "sfah-test"];

    public static readonly Shelf[] Subjects =
    [
        new("nopcommerce", Project.Find("nopcommerce").Url, Project.Find("nopcommerce").Commit, "src/Tests/Nop.Tests/Nop.Tests.csproj", false, ["--filter", "FullyQualifiedName~ProductServiceTests.CanParseRequiredProductIds"], 1),
        new("orchard", Toolchain.Subject("orchard").Url, Toolchain.Subject("orchard").Commit, "test/OrchardCore.Tests/OrchardCore.Tests.csproj", true, ["--filter-class", "OrchardCore.Tests.Localization.CultureDictionaryTests"], 5),
    ];

    public static readonly string[] Code = [.. Provenance.Code, "profiling/tests-bars.cs", "profiling/subjects.txt", "profiling/solution", "profiling/areas", "profiling/lib"];

    // Путь короткий: адрес сокета в Linux не длиннее 108 знаков.
    private const string Home = "/var/tmp/sfah-profile";

    private static readonly string s_sfah = Path.Combine(Toolchain.Repo, "artifacts/dist/bin/sfah");

    private static readonly (string, string)[] s_settings =
    [
        .. Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(name => name.StartsWith("SFAH_", StringComparison.Ordinal)).Select(name => (name, "")),
        ("DOTNET_CLI_TELEMETRY_OPTOUT", "1"), ("MSBUILDDISABLENODEREUSE", "1"), ("SFAH_HOME", Home),
    ];

    // sfah link пишет импорт в папку расширений MSBuild. Здесь она своя, поэтому прочие способы и настройки пользователя его не видят.
    private static readonly (string, string)[] s_linked = [.. s_settings, ("XDG_DATA_HOME", Home + "/data")];

    private static void Clean(string tree) => Shell.Run("git", ["-C", tree, "clean", "-xdffq"]);

    /// <summary>Готовый ряд прерванного замера или новый.</summary>
    public static List<object[]> Saved(Shelf subject, string way, int run, string? code)
    {
        var file = Path.Combine(Toolchain.Work, "bars", "runs", code ?? "", $"{subject.Name}.{way}.{run}.json");
        if (code is not null && File.Exists(file))
            return [.. System.Text.Json.JsonSerializer.Deserialize<object[][]>(File.ReadAllText(file))!.Select(row => row.Select(Plain).ToArray())];
        List<object[]> rows = [];
        Run(subject, way, run, rows);
        if (code is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(rows));
        }
        return rows;

        static object Plain(object value) => value is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } number
            ? number.TryGetInt32(out var whole) ? whole : number.GetDouble() : value.ToString()!;
    }

    public static void Run(Shelf subject, string way, int run, List<object[]> rows)
    {
        Console.WriteLine($"{subject.Name} {way} {run}");
        if (Proc.All().Where(pid => Proc.Command(pid).Any(a => a.Contains("VBCSCompiler") || a.Contains("nodemode:") || a.Contains("sfah-worker-roslyn"))).ToArray() is { Length: > 0 } busy)
            throw new Refusal($"работают серверы сборки: {string.Join(", ", busy)}");
        foreach (var tree in subject.Trees)
            Clean(tree);
        Shell.Delete(Home);
        if (way == "sfah-link")
            Shell.Output(s_sfah, ["link"], subject.Trees[0], s_linked);
        using var side = new Side();
        void Step(string step, int tree, Action? before = null)
        {
            before?.Invoke();
            Thread.Sleep(1500);
            var (cpu, start) = (side.Cpu, Clock.Now);
            var output = Ask(subject, way, subject.Trees[tree], side);
            var (end, spent) = (Clock.Now, side.Cpu - cpu);
            // Тесты обязаны пройти, иначе время ничего не значит.
            if (!Regex.IsMatch(output, $@"(Passed|succeeded):\s+{subject.Passed}\b") || Regex.IsMatch(output, @"[Ff]ailed:\s+[1-9]"))
                throw new Refusal($"{way}, {step}: тесты не прошли\n{Shell.Tail(output)}");
            var times = Regex.Match(output, @"^passed; build ([\d.]+) s, tests ([\d.]+) s", RegexOptions.Multiline);
            if (way == "sfah-test" && !times.Success)
                throw new Refusal($"{step}: в ответе нет времени\n{Shell.Tail(output)}");
            var isDirect = way == "sfah-test" && !output.Contains("building with dotnet build", StringComparison.Ordinal);
            var peak = side.Between(start, end).Max(sample => sample.Total) / Study.Mb;
            rows.Add([subject.Name, way, step, run, end - start, times.Success ? Numbers.Parse(times.Groups[2].Value) : "", spent, peak, isDirect ? "direct" : "msbuild"]);
            Console.WriteLine($"  {step}: {Numbers.Two(end - start)} с{(times.Success ? $", тесты {times.Groups[2].Value}" : "")}{(isDirect ? "" : ", через MSBuild")}, процессор {spent:F0} с, пик {peak:F0} МБ");
        }
        Step("clean", 0);
        Step("same", 0);
        Step("deleted", 0, () => Clean(subject.Trees[0]));
        Step("other", 1);
        if (way != "dotnet-test")
            Step("restarted", 0, () => Shell.Capture(s_sfah, ["stop"], env: s_settings));
        if (way != "dotnet-test")
            Shell.Capture(s_sfah, ["stop"], env: s_settings);
    }

    private static string Ask(Shelf subject, string way, string tree, Side side)
    {
        string[] command = way == "sfah-test"
            ? [s_sfah, "test", subject.Target, "--deadline", "1200", .. subject.IsPlatform ? ["--", .. subject.Filter] : subject.Filter]
            : ["dotnet", "test", .. subject.IsPlatform ? ["--project", subject.Target] : new[] { subject.Target }, .. subject.Filter];
        return Shell.Output("sh", side.Inside(command), tree, way == "sfah-link" ? s_linked : s_settings);
    }
}
