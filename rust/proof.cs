#!/usr/bin/env dotnet
// Сверяет прототип с обычным cargo на открытом проекте из rust/projects.txt: первая сборка, новый worktree, случайные правки, тесты.
//
//   mise run rust:proof -- just                       один проект, итог в artifacts/rust/proof/just.tsv
//   --edits 8 --seed 3                                сколько случайных правок и с какого числа начинать
//   --list [--system macos]                           имена проектов
//
// Сравниваются код выхода, сообщения компилятора и результат каждого теста. Правки одни и те же у обоих; сток правит и собирает в одной
// папке, прототип — в worktree, который начал с чужих результатов, а каждая вторая правка ещё и в новом. Проект, который не собирает
// и сам cargo, о прототипе ничего не говорит: так и записывается.
#:property PublishAot=false
#:include lib/Subjects.cs
#:include lib/Mutations.cs
#:include lib/Messages.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run rust:proof -- <проект>... [--edits 6] [--seed 1] | --list [--system linux|macos]", ["--edits", "--seed", "--system"], ["--list"]);
    var projects = File.ReadAllLines(Host.At("rust/projects.txt")).Where(line => line.Length > 0 && line[0] != '#').Select(line => line.Split(' ')).ToDictionary(fields => fields[0]);
    if (options.Has("--list"))
    {
        foreach (var (name, fields) in projects)
            if (options["--system"] is not { } system || fields[3].Split(',').Contains(system))
                Console.WriteLine(name);
        return;
    }
    if (options.Rest.Count == 0)
        throw new Refusal("назовите проект, список даёт --list");
    var program = Host.At("artifacts/rust/bin/sfah-rust");
    if (!File.Exists(program))
        throw new Refusal("прототип не собран: mise run rust:build");
    var wrong = 0;
    foreach (var name in options.Rest)
    {
        var fields = projects.GetValueOrDefault(name) ?? throw new Refusal($"нет проекта {name}");
        var trial = new Trial(Toolchain.Find(), program, name, $"https://github.com/{fields[1]}", fields[2]);
        wrong += trial.Run(int.Parse(options["--edits"] ?? "6", CultureInfo.InvariantCulture), int.Parse(options["--seed"] ?? "1", CultureInfo.InvariantCulture));
    }
    if (wrong > 0)
        throw new Refusal($"ответов, не равных стоку: {wrong}");
});

internal sealed record Answer(int Code, string[] Messages, SortedDictionary<string, string> Tests, double Seconds, string Raw)
{
    public bool Same(Answer other) => Code == other.Code && Messages.SequenceEqual(other.Messages) && Tests.SequenceEqual(other.Tests);
}

internal sealed class Trial
{
    private const string Header = "project\tstock\tsteps\tdifferences\tedits\tedits_that_compile\tskipped\tcompiled\ttests\tstock_first_s\tours_first_s\tstock_new_s\tours_new_s\tstock_edits_s\tours_edits_s\tnote";

    private readonly Toolchain toolchain;
    private readonly string program, name, url, commit, root, stock, main, edited, fresh, log, report;
    private int steps, differences, skipped, compiled;

    public Trial(Toolchain toolchain, string program, string name, string url, string commit)
    {
        (this.toolchain, this.program, this.name, this.url, this.commit) = (toolchain, program, name, url, commit);
        root = Path.Combine(Subject.Work, "proof", name);
        (stock, main, edited, fresh, log) = (Path.Combine(root, "stock"), Path.Combine(root, "main"), Path.Combine(root, "edited"), Path.Combine(root, "fresh"), Path.Combine(root, "log"));
        report = Directory.CreateDirectory(Host.At("artifacts/rust/proof")).FullName;
    }

    public int Run(int edits, int seed)
    {
        Host.Delete(root);
        foreach (var old in Directory.GetFiles(report, $"{name}.*"))
            File.Delete(old);
        Prepare();
        var (first, ours) = (Cargo(stock, false, "build"), Cargo(main, true, "build"));
        if (first.Code != 0)
        {
            File.WriteAllText(Path.Combine(report, $"{name}.stock.txt"), first.Raw);
            // Прототип обязан отказать так же.
            Compare("first build", first, ours);
            return Finish("does not build", new string[11]);
        }
        Compare("first build", first, ours);
        // Обычный cargo в новой папке собирает с нуля, поэтому его время здесь — время первой сборки.
        Worktree(edited);
        var second = Cargo(edited, true, "build");
        Compare("new worktree", first, second);
        Compare("check", Cargo(stock, false, "check"), Cargo(edited, true, "check"));

        var random = new Random(seed);
        var files = Mutation.Files(stock, Members());
        double stockEdits = 0, oursEdits = 0;
        var good = 0;
        string[] commands = ["build", "check"];
        for (var i = 1; i <= edits && files.Length > 0; i++)
        {
            var change = Mutation.Next(random, files, stock);
            foreach (var worktree in new[] { stock, edited })
                change.Apply(worktree);
            var command = commands[i % commands.Length];
            var what = $"edit {i}, {command}: {change}";
            var expected = Cargo(stock, false, command);
            var actual = Cargo(edited, true, command);
            Compare(what, expected, actual);
            stockEdits += expected.Seconds;
            oursEdits += actual.Seconds;
            good += expected.Code == 0 ? 1 : 0;
            if (i % 2 == 0)
            {
                // Все правки до этой уже в edited; новый worktree получает их разом.
                Worktree(fresh);
                foreach (var file in Host.Output("git", "-C", edited, "diff", "--name-only", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries))
                    File.Copy(Path.Combine(edited, file), Path.Combine(fresh, file), true);
                Compare(what + ", new worktree", expected, Cargo(fresh, true, command));
            }
            // Правка, с которой не собирается, скрыла бы все следующие.
            if (expected.Code != 0)
                foreach (var worktree in new[] { stock, edited })
                    Host.Run("git", ["-C", worktree, "checkout", "-q", "--", change.File]);
        }
        var tests = Tests();
        return Finish("builds", [$"{edits}", $"{good}", $"{skipped}", $"{compiled}", $"{tests}", F(first.Seconds), F(ours.Seconds), F(first.Seconds), F(second.Seconds), F(stockEdits), F(oursEdits)]);
    }

    /// <summary>Тест, который и у стока отвечает то так, то этак, ничего не доказывает и из сравнения уходит.</summary>
    private int Tests()
    {
        // cargo test на первой ошибке останавливается, и какие сообщения успели появиться, решает случай. Поэтому сначала сборка всех тестов,
        // а если правка их сломала, тесты идут на исходном коммите.
        var programs = Cargo(stock, false, "build", "--tests");
        Compare("build of all tests", programs, Cargo(edited, true, "build", "--tests"));
        if (programs.Code != 0)
            foreach (var worktree in new[] { stock, edited })
                Host.Run("git", ["-C", worktree, "checkout", "-q", "--", "."]);
        var expected = Cargo(stock, false, "test", "--no-fail-fast");
        var actual = Cargo(edited, true, "test", "--no-fail-fast");
        if (!expected.Same(actual))
        {
            var (again, other) = (Cargo(stock, false, "test", "--no-fail-fast"), Cargo(edited, true, "test", "--no-fail-fast"));
            var unsteady = Unequal(expected, again).Concat(Unequal(actual, other)).ToHashSet();
            foreach (var answer in new[] { expected, actual })
                foreach (var test in unsteady)
                    answer.Tests.Remove(test);
            // Код выхода складывается из тех же тестов.
            if (unsteady.Count > 0)
                actual = actual with { Code = expected.Code };
        }
        Compare("tests", expected, actual);
        return expected.Tests.Count;
    }

    private static IEnumerable<string> Unequal(Answer one, Answer two) =>
        one.Tests.Keys.Union(two.Tests.Keys).Where(test => one.Tests.GetValueOrDefault(test) != two.Tests.GetValueOrDefault(test));

    private void Prepare()
    {
        Directory.CreateDirectory(root);
        Host.Run("git", ["init", "-q", main]);
        Host.Run("git", ["-C", main, "fetch", "-q", "--depth", "1", url, commit]);
        Host.Run("git", ["-C", main, "-c", "advice.detachedHead=false", "checkout", "-q", commit]);
        // Библиотеки не хранят Cargo.lock. Он нужен один на всех, поэтому попадает в коммит, от которого идут worktree.
        if (!File.Exists(Path.Combine(main, "Cargo.lock")))
            Host.Run(toolchain.Cargo, ["generate-lockfile", "-q"], [("PATH", $"{toolchain.Bin}:/usr/bin:/bin")], main);
        Host.Run(toolchain.Cargo, ["fetch", "-q"], [("PATH", $"{toolchain.Bin}:/usr/bin:/bin")], main);
        Host.Run("git", ["-C", main, "add", "-f", "Cargo.lock"]);
        Host.Run("git", ["-C", main, "-c", "user.name=proof", "-c", "user.email=proof@localhost", "-c", "commit.gpgsign=false", "commit", "-qm", "proof", "--allow-empty"]);
        // Отдельный репозиторий: worktree стока нашёлся бы прототипу как готовый.
        Host.Run("git", ["clone", "-q", "--no-hardlinks", main, stock]);
    }

    private void Worktree(string path)
    {
        if (Directory.Exists(path))
        {
            Host.Delete(path);
            Host.Run("git", ["-C", main, "worktree", "prune"]);
        }
        Host.Run("git", ["-C", main, "worktree", "add", "-q", "--detach", path]);
    }

    /// <summary>Папки пакетов workspace относительно корня.</summary>
    private string[] Members()
    {
        var metadata = JsonDocument.Parse(Host.Output(toolchain.Cargo, "metadata", "--no-deps", "--offline", "--format-version", "1", "--manifest-path", $"{stock}/Cargo.toml")).RootElement;
        return [.. metadata.GetProperty("packages").EnumerateArray().Select(package => Path.GetRelativePath(stock, Path.GetDirectoryName(package.GetProperty("manifest_path").GetString()!)!))];
    }

    private void Compare(string what, Answer expected, Answer actual)
    {
        steps++;
        Console.WriteLine($"{(expected.Same(actual) ? "равно" : "НЕ РАВНО")}\t{name}\t{what}\t{F(expected.Seconds)} с и {F(actual.Seconds)} с");
        if (expected.Same(actual))
            return;
        differences++;
        var lines = new List<string> { what, $"code {expected.Code} and {actual.Code}" };
        lines.AddRange(expected.Messages.Except(actual.Messages).Select(text => "=== only stock\n" + text));
        lines.AddRange(actual.Messages.Except(expected.Messages).Select(text => "=== only ours\n" + text));
        lines.AddRange(Unequal(expected, actual).Select(test => $"=== test {test}: {expected.Tests.GetValueOrDefault(test)} and {actual.Tests.GetValueOrDefault(test)}"));
        lines.AddRange(["=== stock, whole", expected.Raw, "=== ours, whole", actual.Raw, "=== log", File.Exists(log) ? File.ReadAllText(log) : ""]);
        File.WriteAllLines(Path.Combine(report, $"{name}.{differences}.txt"), lines);
    }

    private int Finish(string verdict, string[] rest)
    {
        File.WriteAllText(Path.Combine(report, $"{name}.tsv"), $"{Header}\n{name}\t{verdict}\t{steps}\t{differences}\t{string.Join('\t', rest)}\t\n");
        Console.WriteLine($"{name}: {verdict}, шагов {steps}, различий {differences}, крейтов без повторной компиляции {skipped}, скомпилировано {compiled}");
        // Место на машине кончается быстрее всего.
        Host.Delete(root);
        return differences;
    }

    private Answer Cargo(string directory, bool ours, string command, params string[] arguments)
    {
        File.Delete(log);
        // --keep-going: иначе от порядка крейтов зависело бы, какие сообщения успели появиться. У test его нет, он сам собирает всё.
        string[] all = [command, "--offline", .. command == "test" ? arguments : ["--keep-going", .. arguments], "--message-format", "json"];
        var start = new ProcessStartInfo(ours ? program : toolchain.Cargo, all) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment.Clear();
        foreach (var (key, value) in new[] { ("PATH", $"{toolchain.Bin}:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin"), ("HOME", Environment.GetEnvironmentVariable("HOME")!), ("LANG", "C.UTF-8"), ("CARGO_TERM_COLOR", "never"),
            ("SFAH_RUST_STORE", Path.Combine(root, "store")), ("SFAH_RUST_LOG", log) })
            if (ours || !key.StartsWith("SFAH", StringComparison.Ordinal))
                start.Environment[key] = value;
        if (Environment.GetEnvironmentVariable("CARGO_HOME") is { Length: > 0 } home)
            start.Environment["CARGO_HOME"] = home;
        var clock = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var seconds = clock.Elapsed.TotalSeconds;
        if (ours && File.Exists(log))
            foreach (var line in File.ReadLines(log))
            {
                skipped += line.EndsWith("\tпропущен", StringComparison.Ordinal) || line.EndsWith("\tвзят из хранилища", StringComparison.Ordinal) ? 1 : 0;
                compiled += line.Contains("\tкомпилируется", StringComparison.Ordinal) ? 1 : 0;
            }
        var messages = new List<string>();
        var tests = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n'))
            if (line.StartsWith("{\"reason\":\"compiler-message\"", StringComparison.Ordinal))
                messages.Add(Messages.Unnamed(JsonDocument.Parse(line).RootElement.GetProperty("message").GetProperty("rendered").GetString()!.Replace(directory, "$ROOT")));
            // Тест может сам напечатать что-то в ту же строку, поэтому важны только начало и конец.
            else if (Regex.Match(line, @"^test (.+?) \.\.\. .*?(ok|FAILED|ignored)") is { Success: true } test)
            {
                var key = Messages.Unnamed(test.Groups[1].Value.Replace(directory, "$ROOT"));
                // Одинаковые имена бывают в разных программах.
                tests[key] = tests.GetValueOrDefault(key) + test.Groups[2].Value + " ";
            }
        foreach (var (test, results) in tests.ToArray())
            tests[test] = string.Join(' ', results.Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
        return new(process.ExitCode, [.. messages.Order(StringComparer.Ordinal)], tests, seconds, errors.Result + (command == "test" ? output : ""));
    }

    private static string F(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
}
