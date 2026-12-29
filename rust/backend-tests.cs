#!/usr/bin/env dotnet
// Верный ли код делают Cranelift и Forge: целые наборы тестов с ними и с LLVM, в отладочной и в выпускной сборке.
//
//   mise run rust:backend-tests                                            всё, часы
//   mise run rust:backend-tests -- --suite memchr --setup forge --out /tmp/try      проба, паспорт не пишется
//
// Отличие — тест, который с LLVM проходит, а с другим генератором нет, или программа с тестами, которая не дошла до конца либо не
// собралась; тесты, до которых в ней не дошло, по одному не считаются. Такой набор
// запускается ещё два раза с обоими генераторами: тест, который и сам по себе проходит не всегда, отличием не считается.
// Пишет backend-tests.tsv; названия отличий — в последнем столбце. --resume продолжает оборванную проверку.
#:property PublishAot=false
#:include lib/Backends.cs
#:include lib/Series.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run rust:backend-tests -- [--suite имя]... [--profile dev|release]... [--setup имя]... [--out папка | --resume]", ["--suite", "--profile", "--setup", "--out"], ["--resume"]);
    if (options["--out"] is null && options.All("--suite").Concat(options.All("--setup")).Concat(options.All("--profile")).Any())
        throw new Refusal("часть проверки — только с --out: таблица в results содержит всё");
    string[] Chosen(string name, string[] all) => options.All(name) is { Length: > 0 } some ? some : all;
    var toolchain = Toolchain.Find();
    Backends.Install();
    var work = Directory.CreateDirectory(Path.Combine(Subject.Work, "suites")).FullName;
    var target = Directory.CreateDirectory(options["--out"] ?? Host.At("rust/results")).FullName;
    var file = Path.Combine(target, "backend-tests.tsv");
    var subjects = Subject.All();
    var small = JsonSerializer.Deserialize<Dictionary<string, Small>>(File.ReadAllText(Host.At("rust/suites.json")), JsonSerializerOptions.Web)!;
    var series = new Series(file, "suite\tprofile\tsetup\tpassed\tfailed\tlost\tdifferent\tby_llvm\tnames", options.Has("--resume"), options["--out"] is not null ? null : append =>
        Provenance.Write([file], "mise run rust:backend-tests", [.. small.Select(s => (s.Key, $"{s.Value.Url}@{s.Value.Commit}")), .. subjects.Values.Select(s => (s.Name, $"{s.Url}@{s.Commit}"))],
            [("rustc", Host.Output(toolchain.Rustc, "--version").Trim()), ("nightly", Host.Output(Backends.Nightly.Rustc, "--version").Trim()), ("forge", Setups.ForgeVersion)],
            ["rust/backend-tests.cs", "rust/lib/Backends.cs", "rust/lib/Setups.cs", "rust/lib/Subjects.cs", "rust/subjects.json", "rust/suites.json", "rust/suites", "rust/probes"], append));
    var suites = Chosen("--suite", ["probes/common", "probes/variadic", .. small.Keys, .. subjects.Keys]);
    // Сначала вся сборка для разработки: выпуск у обоих генераторов под вопросом в любом случае.
    foreach (var profile in Chosen("--profile", ["dev", "release"]))
    foreach (var name in suites)
    {
        var folder = Path.Combine(work, name);
        if (subjects.TryGetValue(name, out var subject))
        {
            subject.Prepare(toolchain);
            folder = subject.At(1);
        }
        else if (small.TryGetValue(name, out var one))
            one.Prepare(toolchain, name, folder);
        else if (name.StartsWith("probes/", StringComparison.Ordinal) && Directory.Exists(Host.At("rust/" + name)))
        {
            Directories.Delete(folder);
            Host.Copy(Host.At("rust/" + name), folder, "target");
        }
        else
            throw new Refusal($"нет набора {name}");
        // У Cranelift свой выпуск rustc, поэтому и сравнивается он с LLVM того же выпуска.
        foreach (var (setup, reference) in new[] { ("forge", "lld"), ("cranelift", "nightly") }.Where(pair => Chosen("--setup", ["forge", "cranelift"]).Contains(pair.Item1)))
            if (!series.Has(("suite", name), ("profile", profile), ("setup", setup)))
                new Suite(new(toolchain), name, folder, profile, series).Compare(setup, reference);
    }
});

/// <summary>Небольшой крейт. Своего Cargo.lock у библиотек нет, поэтому он закреплён в rust/suites.</summary>
internal sealed record Small(string Url, string Commit, string What)
{
    public void Prepare(Toolchain toolchain, string name, string folder)
    {
        if (!Directory.Exists(folder))
        {
            Host.Run("git", ["init", "-q", folder]);
            Host.Run("git", ["-C", folder, "fetch", "-q", "--depth", "1", Url, Commit]);
            Host.Run("git", ["-C", folder, "-c", "advice.detachedHead=false", "checkout", "-q", Commit]);
        }
        var pinned = Host.At($"rust/suites/{name}.lock");
        if (File.Exists(pinned))
            File.Copy(pinned, Path.Combine(folder, "Cargo.lock"), overwrite: true);
        Host.Run(toolchain.Cargo, File.Exists(pinned) ? ["fetch", "--locked", "-q"] : ["fetch", "-q"], [("PATH", $"{toolchain.Bin}:/usr/bin:/bin")], folder);
        if (!File.Exists(pinned))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(pinned)!);
            File.Copy(Path.Combine(folder, "Cargo.lock"), pinned);
        }
    }
}

internal sealed partial class Suite(Backends backends, string suite, string folder, string profile, Series series)
{
    /// <param name="Passed">Названия вместе с программой, в которой тест лежит.</param>
    /// <param name="ByLlvm">Крейты, которые Forge сам отдал LLVM: их тесты о нём ничего не говорят.</param>
    /// <param name="Lost">Программы, которые упали, не сообщив итога, и то, что не собралось.</param>
    private sealed record Outcome(HashSet<string> Passed, HashSet<string> Failed, HashSet<string> Lost, int ByLlvm, string Output);

    [GeneratedRegex(@"^\s+(?:Running (?:unittests )?(?<name>\S+)|Doc-tests (?<name>\S+))")]
    private static partial Regex Program { get; }

    [GeneratedRegex(@"^test (?<name>.+?) \.\.\. .*?(?<result>ok|FAILED)$")]
    private static partial Regex Test { get; }

    public void Compare(string setup, string reference)
    {
        var expected = Run(reference);
        var actual = Run(setup);
        HashSet<string> different = [.. Different(expected, actual)];
        for (var again = 0; again < 2 && different.Count > 0; again++)
        {
            // Отличие остаётся, если с LLVM тест проходит каждый раз, а здесь — ни разу.
            different.IntersectWith(Different(Run(reference), Run(setup)));
        }
        foreach (var (name, outcome, count) in new[] { (reference, expected, 0), (setup, actual, different.Count) })
            series.Add(suite, profile, name, outcome.Passed.Count, outcome.Failed.Count, outcome.Lost.Count, count, outcome.ByLlvm, count > 0 ? string.Join("; ", different.Order(StringComparer.Ordinal)) : "");
        series.Commit();
        if (different.Count > 0)
            File.WriteAllText(Path.Combine(Subject.Work, "suites", $"{suite.Replace('/', '-')}.{profile}.{setup}.log"), actual.Output);
        Directories.Delete(Path.Combine(folder, "target"));
    }

    private static IEnumerable<string> Different(Outcome expected, Outcome actual) =>
        // Тест может пропасть только вместе со своей программой; пропавший сам по себе — тоже отличие.
        expected.Passed.Where(name => actual.Lost.Count > 0 ? actual.Failed.Contains(name) : !actual.Passed.Contains(name)).Concat(actual.Lost.Except(expected.Lost));

    private Outcome Run(string name)
    {
        var backend = backends.Get(name);
        // Общая компоновка всей программы (lto) у выпуска ruff — часы на все его тесты, а код отдельных крейтов тот же.
        backend = backend with { Variables = [.. backend.Variables, ("CARGO_PROFILE_RELEASE_LTO", "off"), ("CARGO_INCREMENTAL", "0")] };
        // Генераторы не должны видеть чужие результаты.
        Directories.Delete(Path.Combine(folder, "target"));
        if (backend.Store is not null)
            Directories.Delete(backend.Store);
        var command = backends.Cargo(backend, folder, ["test", "--workspace", "--no-fail-fast", .. profile == "release" ? new[] { "--release" } : []]);
        // Заголовки программ cargo пишет в stderr, а сами тесты — в stdout. Какой тест чей, видно только в общем потоке.
        var start = new ProcessStartInfo("/bin/sh", ["-c", "exec \"$@\" 2>&1", "sh", command.Program, .. command.Arguments]) { WorkingDirectory = folder, RedirectStandardOutput = true };
        start.Environment.Clear();
        foreach (var (key, value) in command.Environment)
            start.Environment[key] = value;
        using var process = Process.Start(start)!;
        using var limit = new Timer(_ => process.Kill(entireProcessTree: true), null, TimeSpan.FromHours(1), Timeout.InfiniteTimeSpan);
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return Read(output);
    }

    private static Outcome Read(string output)
    {
        HashSet<string> passed = new(StringComparer.Ordinal), failed = new(StringComparer.Ordinal), lost = new(StringComparer.Ordinal);
        var program = "";
        foreach (var line in output.Split('\n'))
            if (Program.Match(line) is { Success: true } header)
                program = header.Groups["name"].Value;
            else if (Test.Match(line) is { Success: true } test)
                // Номер строки у doc-теста — часть названия, а папка — нет.
                (test.Groups["result"].Value == "ok" ? passed : failed).Add($"{program}: {test.Groups["name"].Value}");
            else if (line.Contains("(signal: ", StringComparison.Ordinal) || line.StartsWith("error: could not compile", StringComparison.Ordinal))
                lost.Add(Regex.Replace(line.Trim(), @"-[0-9a-f]{16}|/\S*/target/", ""));
        passed.ExceptWith(failed);
        return new(passed, failed, lost, output.Split('\n').Where(line => line.Contains("compiled with LLVM", StringComparison.Ordinal)).Distinct().Count(), output);
    }
}
