#!/usr/bin/env dotnet
// Сверяет ответы прототипа с обычным cargo, который собирает те же исходники с нуля: код выхода, сообщения компилятора и вывод программы.
//
//   mise run rust:verify                          все правки rust/fixture, check и build
//   mise run rust:verify -- --plant               вносит в прототип ошибки и требует, чтобы сверка нашла каждую
//   mise run rust:verify -- --subject ruff        правки из rust/subjects.json на настоящем проекте, минуты
//   --command check | build, --only signature     часть правок, а с --plant часть ошибок
#:property PublishAot=false
#:include lib/Prototype.cs
#:include lib/Edits.cs
#:include lib/Messages.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Text.Json;

return Host.Script(() =>
{
    var options = new Options(args, "mise run rust:verify -- [--plant] [--subject имя] [--command check|build] [--only часть названия]", ["--subject", "--command", "--only"], ["--plant"]);
    var toolchain = Toolchain.Find();
    var built = Host.At("artifacts/rust/bin");
    if (!File.Exists(Path.Combine(built, "sfah-rust")))
        throw new Refusal("прототип не собран: mise run rust:build");
    var work = Path.Combine(Subject.Work, "verify");
    Directory.CreateDirectory(work);
    string[] commands = options.All("--command") is { Length: > 0 } some ? some : ["check", "build"];

    // Свои папки у каждой команды, поэтому обе идут сразу.
    int Sweep(string bin, string name, bool quiet, string? off = null)
    {
        var failures = commands.AsParallel().Select(command =>
        {
            var world = options["--subject"] is { } subject
                ? World.Real(toolchain, bin, Subject.All()[subject], Path.Combine(work, $"{subject}-{command}"), command)
                : World.Fixture(toolchain, bin, Path.Combine(work, $"{name}-{command}"), command);
            world.Off = off;
            return world.Sweep(quiet ? null : options["--only"], quiet);
        }).ToArray();
        return failures.Sum();
    }

    if (!options.Has("--plant"))
    {
        if (Sweep(built, options["--subject"] ?? "fixture", quiet: false) is > 0 and var wrong)
            throw new Refusal($"ответов, не равных стоку: {wrong}");
        Console.WriteLine("все ответы равны стоку");
        return;
    }
    foreach (var bug in Bug.All.Where(b => options["--only"] is not { } only || b.Name.Contains(only, StringComparison.Ordinal)))
    {
        var bin = Plant(toolchain, bug, Path.Combine(work, "planted"));
        if (Sweep(bin, "planted-fixture", quiet: true, bug.Off) is var found && found == 0)
            throw new Refusal($"сверка не заметила ошибку: {bug.Name}");
        Console.WriteLine($"найдена ошибка «{bug.Name}»");
    }
});

static string Plant(Toolchain toolchain, Bug bug, string directory)
{
    // Папка одна на все ошибки, и переписываются только файлы с другим содержимым: cargo судит об изменениях по времени и пути.
    foreach (var (from, to) in new[] { ("rust/driver", "driver"), ("rust/.rustc/current/rustc_metadata", ".rustc/current/rustc_metadata") })
        foreach (var file in Host.Files(Host.At(from)))
        {
            var path = Path.Combine(to, Path.GetRelativePath(Host.At(from), file));
            var text = File.ReadAllText(file);
            if (path == bug.File)
                text = Change.Replace(path, text, bug.From, bug.To);
            var copy = Path.Combine(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            if (!File.Exists(copy) || File.ReadAllText(copy) != text)
                File.WriteAllText(copy, text);
        }
    var bin = Path.Combine(directory, "bin");
    Prototype.Build(toolchain, Path.Combine(directory, "driver"), Path.Combine(directory, "target"), bin, "-q", "--offline");
    if (OperatingSystem.IsLinux())
        File.Copy(Host.At("artifacts/rust/bin/libsfah_trace.so"), Path.Combine(bin, "libsfah_trace.so"), overwrite: true);
    return bin;
}

/// <summary>Ответ cargo, в котором путь папки заменён.</summary>
internal sealed record Answer(int Code, string Messages, string Printed, string Raw);

/// <summary>
/// Репозиторий main, собранный прототипом, рабочий worktree edited, в котором идут все правки подряд, новый worktree fresh на каждую
/// правку и папка stock, где те же исходники каждый раз с нуля собирает обычный cargo.
/// </summary>
internal sealed class World(Toolchain toolchain, string bin, string root, string command, Scenario[] scenarios, string? program)
{
    private readonly string main = Path.Combine(root, "main"), edited = Path.Combine(root, "edited"), fresh = Path.Combine(root, "fresh"), stock = Path.Combine(root, "stock");
    private readonly string log = Path.Combine(root, "log");
    /// <summary>У настоящего проекта внешние зависимости стока сохраняются: заново собираются только крейты workspace.</summary>
    private string[]? members;
    /// <summary>SFAH_RUST_OFF.</summary>
    public string? Off { get; set; }

    public static World Fixture(Toolchain toolchain, string bin, string root, string command)
    {
        var world = new World(toolchain, bin, root, command, Scenario.All, "top");
        Directories.Delete(root);
        Directory.CreateDirectory(root);
        Host.Copy(Host.At("rust/fixture"), world.main);
        Host.Run("git", ["init", "-q", world.main]);
        Host.Run("git", ["-C", world.main, "add", "-A"]);
        Host.Run("git", ["-C", world.main, "-c", "user.name=verify", "-c", "user.email=verify@localhost", "commit", "-qm", "fixture"]);
        Host.Copy(world.main, world.stock, ".git");
        return world;
    }

    public static World Real(Toolchain toolchain, string bin, Subject subject, string root, string command)
    {
        subject.Prepare(toolchain);
        Scenario[] scenarios = [new("nothing", []), .. new[] { ("body on top", subject.Top), ("body deep", subject.Deep), ("new public function", subject.Api), ("error", subject.Error) }
            .Select(e => new Scenario(e.Item1, [Of(subject, e.Item2)]))];
        var world = new World(toolchain, bin, root, command, scenarios, null);
        Directories.Delete(root);
        Directory.CreateDirectory(root);
        foreach (var directory in new[] { world.main, world.stock })
            Host.Run("git", ["clone", "-q", "--no-hardlinks", subject.At(1), directory]);
        var metadata = JsonDocument.Parse(Host.Output(toolchain.Cargo, "metadata", "--no-deps", "--offline", "--format-version", "1", "--manifest-path", $"{world.stock}/Cargo.toml")).RootElement;
        world.members = [.. metadata.GetProperty("packages").EnumerateArray().Select(p => p.GetProperty("name").GetString()!)];
        return world;
    }

    private static Change Of(Subject subject, Edit edit)
    {
        var path = Path.Combine(subject.At(1), edit.File);
        var before = File.ReadAllText(path);
        edit.Apply(subject.At(1), 1);
        var after = File.ReadAllText(path);
        File.WriteAllText(path, before);
        return new(edit.File, null, after);
    }

    public int Sweep(string? only, bool quiet)
    {
        var wrong = 0;
        var cuts = 0;
        var blind = 0;
        void Compare(string what, Answer expected, Answer actual)
        {
            if (expected.Code == actual.Code && expected.Messages == actual.Messages && expected.Printed == actual.Printed)
                return;
            wrong++;
            if (quiet)
            {
                Console.WriteLine($"\t{command}, {what}");
                return;
            }
            Console.WriteLine($"НЕ РАВНО\t{command}\t{what}: код {actual.Code}, у стока {expected.Code}");
            var file = Path.Combine(root, $"wrong-{wrong}.txt");
            File.WriteAllText(file, $"{what}\n\n=== сток ===\n{expected.Printed}{expected.Messages}\n{expected.Raw}\n=== прототип ===\n{actual.Printed}{actual.Messages}\n{actual.Raw}");
            Console.WriteLine($"\t{file}");
            // Файл остаётся на той машине, а в CI от неё есть только этот вывод.
            foreach (var (mark, one, other) in new[] { ("сток", expected, actual), ("прототип", actual, expected) })
                foreach (var line in (one.Printed + one.Messages).Split('\n').Except((other.Printed + other.Messages).Split('\n')).Take(12))
                    Console.WriteLine($"\tтолько {mark}: {line}");
            if (expected.Code != actual.Code)
                Console.WriteLine($"\t{string.Join("\n\t", (actual.Code != 0 ? actual : expected).Raw.TrimEnd().Split('\n').TakeLast(20))}");
        }

        // Всё, что собиралось в этой папке, должно вернуться без единой компиляции, если сборка удалась.
        void Deleted(string what, Scenario scenario, Answer expected)
        {
            Directories.Delete(Path.Combine(edited, "target"));
            // Лишнюю работу объясняет прошлый шаг: почему его результат не сохранился.
            var before = File.Exists(log) ? File.ReadAllLines(log) : [];
            File.Delete(log);
            Compare(what, expected, Prototype(edited, scenario, log));
            if (quiet || expected.Code != 0 || !File.Exists(log) || File.ReadAllLines(log).Where(line => line.Contains("\tкомпилируется")).ToArray() is not { Length: > 0 } again)
                return;
            wrong++;
            Console.WriteLine($"ЛИШНЯЯ РАБОТА\t{command}, {what}\n\t{string.Join("\n\t", again)}\n\tшаг до этого:\n\t{string.Join("\n\t", before)}");
        }

        var none = scenarios[0];
        var original = Stock(none);
        Compare("первая сборка", original, Prototype(main, none));
        // Правки другого worktree не должны испортить файлы, на которые из него ведут ссылки.
        var untouched = Contents(main);
        Worktree(edited);
        Compare("новый worktree без правок", original, Prototype(edited, none));
        foreach (var scenario in scenarios.Where(s => only is null || s.Name.Contains(only, StringComparison.Ordinal)))
        {
            // Для внесённой ошибки достаточно одного неверного ответа.
            if (quiet && wrong > 0)
                return wrong;
            if (scenario.Observed && !OperatingSystem.IsLinux())
            {
                blind++;
                continue;
            }
            var expected = Stock(scenario);
            Worktree(fresh);
            Apply(scenario, fresh);
            if (scenario.FreshOnly)
            {
                Compare($"{scenario.Name}, новый worktree", expected, Prototype(fresh, scenario));
                continue;
            }
            // Worktree, созданный и исправленный раньше, чем собран первый: по времени файлов его правка не видна.
            foreach (var file in Host.Files(fresh).Where(f => new FileInfo(f).LinkTarget is null))
                File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            Compare($"{scenario.Name}, старый worktree", expected, Prototype(fresh, scenario));
            Worktree(fresh);
            Apply(scenario, fresh);
            // Оба сразу, как два агента.
            Apply(scenario, edited);
            File.Delete(log);
            var beside = Task.Run(() => Prototype(fresh, scenario));
            Compare($"{scenario.Name}, та же папка", expected, Prototype(edited, scenario, log));
            Compare($"{scenario.Name}, новый worktree", expected, beside.Result);
            var steps = File.Exists(log) ? File.ReadAllLines(log) : [];
            // Повтор прячет сбой: ответ верный, но время ушло, а рядом могла идти вторая компиляция того же крейта.
            if (steps.Where(line => line.Contains("\tвнутренняя ошибка rustc, повтор")).ToArray() is { Length: > 0 } crashes)
            {
                wrong++;
                if (!quiet)
                    Console.WriteLine($"СБОЙ RUSTC\t{command}, {scenario.Name}\n\t{string.Join("\n\t", crashes)}");
            }
            if (scenario.Cut && command == "check" && !steps.Any(line => line is "middle\tпропущен" or "middle\tвзят из хранилища") && !quiet)
            {
                wrong++;
                Console.WriteLine($"ЛИШНЯЯ РАБОТА\t{scenario.Name}: middle проверен заново\n\t{string.Join("\n\t", steps)}");
            }
            cuts += steps.Count(line => line.EndsWith("\tпропущен", StringComparison.Ordinal) || line.EndsWith("\tвзят из хранилища", StringComparison.Ordinal));
            Deleted($"{scenario.Name}, target удалён", scenario, expected);
            Restore(edited);
            Compare($"{scenario.Name}, правка отменена", original, Prototype(edited, none));
            Deleted($"{scenario.Name}, правка отменена и target удалён", none, original);
        }
        if (Contents(main) != untouched)
        {
            wrong++;
            Console.WriteLine($"ИСПОРЧЕНО\t{command}: файлы target первого worktree изменились");
        }
        Compare("первый worktree после всех правок", original, Prototype(main, none));
        // У настоящего проекта это гигабайты. Описания неверных ответов остаются.
        if (members is not null)
            foreach (var directory in new[] { main, edited, fresh, stock, Path.Combine(root, "store") })
                Directories.Delete(directory);
        if (!quiet)
            Console.WriteLine($"{command}: правок {scenarios.Length - blind}, неверных ответов {wrong}, крейтов без повторной проверки {cuts}{(blind > 0 ? $"; не проверено без наблюдателя: {blind}" : "")}");
        return wrong;
    }

    private void Worktree(string path)
    {
        if (Directory.Exists(path))
        {
            Directories.Delete(path);
            Host.Run("git", ["-C", main, "worktree", "prune"]);
        }
        Host.Run("git", ["-C", main, "worktree", "add", "-q", "--detach", path]);
    }

    private static void Apply(Scenario scenario, string directory)
    {
        foreach (var change in scenario.Changes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(directory, change.File))!);
            change.Apply(directory);
        }
    }

    private static void Restore(string directory)
    {
        Host.Run("git", ["-C", directory, "checkout", "-q", "--", "."]);
        Host.Run("git", ["-C", directory, "clean", "-fdq"]);
    }

    /// <summary>Имена и содержимое всех файлов target.</summary>
    private static string Contents(string directory) => Host.Hash(directory, Host.Files(Path.Combine(directory, "target")).Where(f => new FileInfo(f).LinkTarget is null));

    private Answer Stock(Scenario scenario)
    {
        var target = Path.Combine(stock, "target");
        if (members is null)
        {
            Directories.Delete(stock);
            Host.Copy(main, stock, ".git", "target");
        }
        else
        {
            Restore(stock);
            Directories.Delete(Path.Combine(target, "debug/incremental"));
            foreach (var member in members)
                Directories.Delete(Path.Combine(target, "debug/build", member));
        }
        Apply(scenario, stock);
        return Run(toolchain.Cargo, stock, scenario, null);
    }

    private Answer Prototype(string directory, Scenario scenario, string? log = null) => Run(Path.Combine(bin, "sfah-rust"), directory, scenario, log);

    private Answer Run(string cargo, string directory, Scenario scenario, string? log)
    {
        var environment = new Dictionary<string, string> { ["PATH"] = $"{toolchain.Bin}:/usr/bin:/bin", ["HOME"] = Environment.GetEnvironmentVariable("HOME")!, ["LANG"] = "C.UTF-8", ["CARGO_TERM_COLOR"] = "never",
            // Своё хранилище: общее ответило бы результатами прошлой проверки.
            ["SFAH_RUST_STORE"] = Path.Combine(root, "store"),
        };
        if (Environment.GetEnvironmentVariable("CARGO_HOME") is { Length: > 0 } cargoHome)
            environment["CARGO_HOME"] = cargoHome;
        if (Off is not null)
            environment["SFAH_RUST_OFF"] = Off;
        if (scenario.Flags is not null)
            environment["RUSTFLAGS"] = scenario.Flags;
        if (scenario.Variable?.Split('=') is [var variable, var set])
            environment[variable] = set;
        if (log is not null)
            environment["SFAH_RUST_LOG"] = log;
        // --keep-going: иначе от порядка крейтов зависело бы, какие сообщения успели появиться до остановки.
        var (code, output, errors) = Execute(cargo, [command, "--offline", "--keep-going", "--message-format", "json", .. scenario.Arguments ?? []], directory, environment);
        var messages = output.Split('\n').Where(line => line.StartsWith("{\"reason\":\"compiler-message\"", StringComparison.Ordinal))
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("message").GetProperty("rendered").GetString()!).Order(StringComparer.Ordinal);
        var printed = "";
        if (command == "build" && code == 0 && program is not null)
            foreach (var name in new[] { program, scenario.Program }.OfType<string>())
                printed += Execute(Path.Combine(directory, "target", scenario.Arguments?.Contains("--release") == true ? "release" : "debug", name), [], directory, environment).Output;
        string Same(string text) => Messages.Unnamed(text.Replace(directory, "$ROOT"));
        return new(code, Same(string.Concat(messages)), Same(printed), errors);
    }

    private static (int Code, string Output, string Errors) Execute(string program, string[] arguments, string directory, Dictionary<string, string> environment)
    {
        var start = new ProcessStartInfo(program, arguments) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment.Clear();
        foreach (var (name, value) in environment)
            start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, errors.Result);
    }
}
