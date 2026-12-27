#!/usr/bin/env dotnet
// Замер всей цепочки: команда пользователя как есть, от её начала до слов «ready» работающей программы. Одно за другим, обычная и наша.
//   mise run publish:measure -- standin [--rounds 5] [--case имя ...] [--only stock|ours]
//   mise run publish:measure -- sourcegit
//   mise run publish:measure -- sourcegit --pairs 5    первая сборка парами, обычная и наша: цена наполнения хранилища
// Каждый случай повторяется от того же начального состояния. Строки ложатся в publish/results/<программа>.tsv, рядом паспорт.
#:include lib/Subjects.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run publish:measure -- <standin|sourcegit> [--rounds число] [--case имя ...] [--only stock|ours] [--pairs число]", values: ["--rounds", "--case", "--only", "--pairs"]);
    if (OperatingSystem.IsWindows())
        throw new Refusal("замер идёт на Linux и macOS");
    var name = options.Rest is [var only] ? only : throw new Refusal("назовите одну программу: standin или sourcegit");
    var rounds = int.Parse(options["--rounds"] ?? "5");
    var subject = Subject.Prepare(name);
    using var screen = Screen.Start();
    var bench = new Bench(subject, Setup.Build(isPlanted: false), screen.Name);
    var chosen = options.All("--case");
    if (OperatingSystem.IsMacOS() && name == "sourcegit")
        throw new Refusal("SourceGit замеряется на Linux: его скрипт смотрит в /proc");
    if (chosen.FirstOrDefault(one => !Bench.Cases.Contains(one)) is { } stranger)
        throw new Refusal($"нет случая {stranger}, есть: {string.Join(", ", Bench.Cases)}");
    if (options["--pairs"] is { } pairs)
    {
        Provenance.Require(Bench.Code);
        var table = Host.At($"publish/results/{name}-pairs.tsv");
        List<string> lines = [Pair.Header];
        // Первая сборка греет сервер компилятора и файловый кеш, она не в счёт. Порядок внутри пары чередуется.
        _ = bench.Run("stock", "first", 1).ToList();
        for (var pair = 1; pair <= int.Parse(pairs); pair++)
            foreach (var variant in pair % 2 == 1 ? new[] { "ours", "stock" } : ["stock", "ours"])
            {
                var row = bench.Run(variant, "first", 1).Single();
                lines.Add(Pair.Print(pair, row, bench.Own("restore"), bench.Own("publish")));
                Console.WriteLine(lines[^1]);
            }
        File.WriteAllText(table, string.Join("\n", lines) + "\n");
        Provenance.Write([table], $"mise run publish:measure -- {string.Join(' ', args)}", subject.Sources, [("sdk", Host.Output("dotnet", "--version").Trim()), ("size", subject.Size)], Bench.Code);
        Console.WriteLine(table);
        return;
    }
    var file = Host.At($"publish/results/{name}{(OperatingSystem.IsMacOS() ? "-macos" : "")}.tsv");
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    var isNew = !File.Exists(file);
    var rows = isNew ? [Row.Header] : File.ReadAllLines(file).ToList();
    // Отказ до замера, а не после: незакоммиченный код паспорта не получит.
    Provenance.Require(Bench.Code);
    foreach (var variant in new[] { "ours", "stock" }.Where(variant => options["--only"] is not { } chosenVariant || chosenVariant == variant))
        foreach (var one in Bench.Cases.Where(one => chosen.Length == 0 ? OperatingSystem.IsLinux() || one != "cold-disk" : chosen.Contains(one)))
        {
            rows.RemoveAll(row => row.StartsWith($"{variant}\t{one}\t", StringComparison.Ordinal));
            foreach (var row in bench.Run(variant, one, rounds))
                rows.Add(row.Print());
            File.WriteAllText(file, string.Join("\n", rows) + "\n");
        }
    Provenance.Write([file], $"mise run publish:measure -- {string.Join(' ', args)}", subject.Sources, [("sdk", Host.Output("dotnet", "--version").Trim()), ("size", subject.Size)], Bench.Code, append: !isNew);
    Console.WriteLine(file);
});

/// <summary>Одна команда целиком. Времена в секундах, <c>Restore</c> и <c>Publish</c> — время этих команд внутри неё.</summary>
internal sealed record Row(string Variant, string Case, int Round, double Total, double Restore, double Publish, string By, int Same, double Load)
{
    public const string Header = "variant\tcase\tround\ttotal_s\trestore_s\tpublish_s\tby\tequal_files\tload";

    public string Print() => string.Create(CultureInfo.InvariantCulture, $"{Variant}\t{Case}\t{Round}\t{Total:0.000}\t{Restore:0.000}\t{Publish:0.000}\t{By}\t{Same}\t{Load:0.00}");
}

internal static class Pair
{
    public const string Header = "pair\tvariant\ttotal_s\trestore_s\tpublish_s\town_restore_s\town_publish_s";

    public static string Print(int pair, Row row, double restore, double publish) =>
        string.Create(CultureInfo.InvariantCulture, $"{pair}\t{row.Variant}\t{row.Total:0.000}\t{row.Restore:0.000}\t{row.Publish:0.000}\t{restore:0.000}\t{publish:0.000}");
}

internal sealed class Bench(Subject subject, Setup setup, string display)
{
    public static readonly string[] Code = ["src", "publish/src", "publish/logger", "publish/front", "publish/standin", "publish/subjects", "publish/lib"];

    /// <summary>Случаи по порядку: первый наполняет хранилище для остальных.</summary>
    public static readonly string[] Cases = ["first", "nothing", "no-output", "no-obj", "worktree", "branch", "commit", "cold-disk"];

    private readonly string _folder = Host.At($"artifacts/publish/measure/{subject.Name}"), _front = Host.At("artifacts/publish/measure/front");
    private string App => Path.Combine(_folder, "app");
    private string Home => Path.Combine(_folder, "home");
    private bool _isStock;

    public IEnumerable<Row> Run(string variant, string one, int rounds)
    {
        _isStock = variant == "stock";
        Settle();
        Directory.CreateDirectory(_front);
        var link = Path.Combine(_front, "dotnet");
        File.Delete(link);
        File.CreateSymbolicLink(link, setup.Sfah);
        if (one == "first")
        {
            // Как у нового пользователя: ни результатов, ни хранилища. Пакеты уже скачаны.
            Host.Delete(_folder);
            Host.Copy(subject.Folder, App);
        }
        else if (!Directory.Exists(App))
        {
            throw new Refusal("сначала нужен случай first");
        }
        // Полная обычная сборка идёт минуты, поэтому один раз.
        var isLong = one == "first" || _isStock && one is "no-obj" or "worktree" or "branch" or "commit";
        if (_isStock && isLong || one == "first")
            rounds = 1;
        if (one != "first")
            _ = Chain(App);
        for (var round = 1; round <= rounds; round++)
        {
            var place = App;
            switch (one)
            {
                case "no-output":
                    Host.Delete(Path.Combine(App, "out"));
                    break;
                case "no-obj":
                    foreach (var folder in Results(App))
                        Host.Delete(folder);
                    break;
                case "worktree":
                    place = Path.Combine(_folder, $"tree-{variant}-{round}");
                    Git("worktree", "add", "-q", "--detach", place, "HEAD");
                    break;
                case "branch":
                    // Ушли на ветку с другим кодом, собрали её и вернулись. У обычной сборки вторую ветку не собираем: важно лишь, что времена файлов новые.
                    Git("checkout", "-q", "-B", "other");
                    var source = Path.Combine(App, subject.Edited);
                    File.AppendAllText(source, "\n// another branch\n");
                    Git("commit", "-q", "-am", "other");
                    if (!_isStock && round == 1)
                        _ = Chain(App);
                    Git("checkout", "-q", "-");
                    break;
                case "commit":
                    Git("commit", "-q", "--allow-empty", "-m", $"{variant} {round}");
                    break;
                case "cold-disk":
                    Host.Run("sync", []);
                    File.WriteAllText("/proc/sys/vm/drop_caches", "3");
                    break;
            }
            // Работа после прошлого ответа кончилась: следующую команду она не задерживает и не меряется вместе с ней.
            Settle();
            var load = OperatingSystem.IsLinux() ? double.Parse(File.ReadAllText("/proc/loadavg").Split(' ')[0]) : 0;
            var row = Chain(place) with { Variant = variant, Case = one, Round = round, Load = load };
            row = row with { Same = Compare(Path.Combine(place, "out"), one) };
            Console.WriteLine($"{variant,-6}{one,-11}{round}: {row.Total,7:0.00} с, restore {row.Restore:0.00}, publish {row.Publish:0.00}, {row.By}, тех же файлов {row.Same}");
            yield return row;
            if (one == "worktree")
                Git("worktree", "remove", "--force", place);
        }
    }

    private void Settle()
    {
        if (Trial.Settle(Home) is { } note)
            throw new Refusal($"результат не запомнен: {note}");
    }

    /// <summary>Сколько файлов результата до байта те же, что у первой сборки. -1 — их стало другое число.</summary>
    private int Compare(string output, string one)
    {
        var first = Path.Combine(_folder, "first-output");
        if (one == "first")
        {
            Host.Delete(first);
            Host.Copy(output, first);
        }
        string[] Names(string folder) => [.. Host.Files(folder).Select(file => Path.GetRelativePath(folder, file)).Order(StringComparer.Ordinal)];
        var names = Names(output);
        return names.SequenceEqual(Names(first)) ? names.Count(name => File.ReadAllBytes(Path.Combine(output, name)).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(first, name)))) : -1;
    }

    /// <summary>Сколько секунд команда ждала нас, а не настоящий dotnet: до его запуска и после его конца.</summary>
    public double Own(string verb)
    {
        var fields = File.ReadAllLines(Path.Combine(_folder, "times")).Select(line => line.Split('\t')).First(fields => fields[0] == verb);
        var marks = fields.ElementAtOrDefault(4)?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(mark => mark.Split('=')).ToDictionary(mark => mark[0], mark => double.Parse(mark[1]));
        if (marks is null || !marks.TryGetValue("command", out var ended))
            return 0;
        Console.WriteLine($"  {verb}: {fields[4]}");
        return (double.Parse(fields[2]) - double.Parse(fields[1]) - (ended - marks["ready"])) / 1000;
    }

    private static IEnumerable<string> Results(string app) => Directory.EnumerateFiles(app, "*.csproj", SearchOption.AllDirectories)
        .SelectMany(project => new[] { "obj", "bin" }.Select(name => Path.Combine(Path.GetDirectoryName(project)!, name))).Where(Directory.Exists).ToList();

    private void Git(params string[] arguments) => Probe.Run("git", ["-C", App, "-c", "user.name=standin", "-c", "user.email=standin@localhost", .. arguments]).Require();

    /// <summary>Запускает команду пользователя и ждёт работающей программы. Конец — момент, когда прочитано её «ready».</summary>
    private Row Chain(string place)
    {
        var times = Path.Combine(_folder, "times");
        File.Delete(times);
        var start = new ProcessStartInfo("dotnet", ["run", "--file", "run.cs", "--", "--check"]) { WorkingDirectory = place, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (name, value) in new[]
        {
            ("PATH", $"{_front}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}"), ("SFAH_HOME", Home), ("SFAH_PUBLISH_LOGGER", setup.Logger),
            ("SFAH_PUBLISH_TIMES", times), ("SFAH_PUBLISH", _isStock ? "off" : "on"), ("DISPLAY", display),
        })
            start.Environment[name] = value;
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        double? ready = null;
        var text = new List<string>();
        while (process.StandardOutput.ReadLine() is { } line)
        {
            text.Add(line);
            if (ready is null && line.StartsWith("ready", StringComparison.Ordinal))
                ready = watch.Elapsed.TotalSeconds;
        }
        process.WaitForExit();
        if (process.ExitCode != 0 || ready is null)
            throw new Refusal($"цепочка не дошла до программы, код {process.ExitCode}\n{string.Join('\n', text.TakeLast(20))}\n{errors.Result}");
        var steps = File.ReadAllLines(times).Select(line => line.Split('\t')).ToDictionary(fields => fields[0], fields => (Time: (double.Parse(fields[2]) - double.Parse(fields[1])) / 1000, By: fields[3]));
        return new Row("", "", 0, ready.Value, steps["restore"].Time, steps["publish"].Time, steps["publish"].By, 0, 0);
    }
}

/// <summary>Экран для программ с окном. Он один на весь замер и во время не входит.</summary>
internal sealed class Screen(Process? process, string name) : IDisposable
{
    public string Name => name;

    public static Screen Start()
    {
        // На Mac окно откроется на настоящем экране.
        if (OperatingSystem.IsMacOS())
            return new Screen(null, "");
        var number = Enumerable.Range(90, 100).First(number => !File.Exists($"/tmp/.X{number}-lock"));
        var process = Process.Start(new ProcessStartInfo("Xvfb", [$":{number}", "-screen", "0", "1280x1024x24", "-nolisten", "tcp"]) { RedirectStandardError = true })!;
        while (!File.Exists($"/tmp/.X11-unix/X{number}"))
            Thread.Sleep(50);
        return new Screen(process, $":{number}");
    }

    public void Dispose()
    {
        process?.Kill();
        process?.Dispose();
    }
}
