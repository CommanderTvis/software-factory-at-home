#!/usr/bin/env dotnet
// Другой генератор кода или компоновщик вместо LLVM и lld: сам по себе и поверх прототипа. Сборка для разработки. Linux x64 с cgroup v1, root.
//
//   mise run rust:backends                       сами по себе, все проекты, 5 кругов, часы: backends.tsv и passes.tsv
//   mise run rust:backends -- --ours             поверх прототипа: backends.ours.tsv
//   --resume                                     продолжить оборванный замер
//   --subject crates.io --setup forge --runs 1 --out /tmp/try      короткая проба, паспорт не пишется
//
// Шаги: clean — сборка с нуля; new — новый worktree с одной правкой, только у способов, которые берут что-то у другого; body — правка тела
// функции в большом крейте наверху; body-deep — в крейте, от которого зависят многие; public — новая публичная функция там же; tests —
// запуск уже собранных тестов. passes.tsv — сколько всех работ rustc приходится на LLVM: отсюда считается TPDE.
#:property PublishAot=false
#:include lib/Backends.cs
#:include lib/Series.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run rust:backends -- [--ours] [--subject имя]... [--setup имя]... [--runs 5] [--out папка | --resume]", ["--subject", "--setup", "--runs", "--out"], ["--ours", "--resume"]);
    var runs = int.Parse(options["--runs"] ?? "5", CultureInfo.InvariantCulture);
    var ours = options.Has("--ours");
    if (options["--out"] is null && options.All("--subject").Concat(options.All("--setup")).Any())
        throw new Refusal("часть замера — только с --out: таблица в results содержит всё");
    string[] Chosen(string name, string[] all) => options.All(name) is { Length: > 0 } some ? some : all;
    var toolchain = Toolchain.Find();
    Backends.Install();
    var subjects = Subject.All();
    var chosen = Chosen("--subject", ["ruff", "crates.io"]).Select(name => subjects[name]).ToArray();
    foreach (var subject in chosen)
        subject.Prepare(toolchain);
    var target = Directory.CreateDirectory(options["--out"] ?? Host.At("rust/results")).FullName;
    // Прототип меняется чаще, а замеру без него он безразличен.
    string[] code = ["rust/backends.cs", "rust/lib/Backends.cs", "rust/lib/Setups.cs", "rust/lib/Subjects.cs", "rust/lib/Box.cs", "rust/subjects.json", .. ours ? new[] { "rust/driver", "rust/patches", "rust/build.cs" } : []];
    Series Table(string name, string header)
    {
        var file = Path.Combine(target, name);
        return new(file, header, options.Has("--resume"), options["--out"] is not null ? null : append =>
            Provenance.Write([file], $"mise run rust:backends -- --runs {runs}{(ours ? " --ours" : "")}", chosen.Select(s => (s.Name, $"{s.Url}@{s.Commit}")),
                [("rustc", Host.Output(toolchain.Rustc, "--version").Trim()), ("nightly", Host.Output(Backends.Nightly.Rustc, "--version").Trim()), ("forge", Setups.ForgeVersion), ("wild", Backends.WildVersion), ("mold", Setups.MoldVersion), ("runs", $"{runs}"), ("memory_limit_gb", $"{Box.LimitGb}")], code, append));
    }
    var rows = Table(ours ? "backends.ours.tsv" : "backends.tsv", "run\tproject\tsetup\tstep\tseconds\tcpu_s\tmemory_mb\tdisk_mb\tprogram_mb\tfailed\tby_llvm");
    var passes = ours ? null : Table("passes.tsv", "project\tstep\tpass\tseconds");
    using var box = new Box();
    if (passes is not null)
        foreach (var subject in chosen.Where(subject => !passes.Has(("project", subject.Name))))
        {
            new Trial(box, new(toolchain), subject, rows).Passes(passes);
            passes.Commit();
        }
    // Круг за кругом: перемены в самой машине достаются всем способам поровну.
    for (var run = 1; run <= runs; run++)
        foreach (var subject in chosen)
            foreach (var name in Chosen("--setup", ours ? Backends.Ours : Backends.Alone))
                if (!rows.Has(("run", run), ("project", subject.Name), ("setup", name), ("step", "clean")))
                {
                    new Trial(box, new(toolchain), subject, rows).Measure(name, run);
                    rows.Commit();
                }
});

internal sealed partial class Trial(Box box, Backends backends, Subject subject, Series rows)
{
    private static int number;

    [GeneratedRegex(@"^error: (?:could not compile `(?<crate>[^`]+)`.*|.*)$", RegexOptions.Multiline)]
    private static partial Regex Failure { get; }

    private string Target(int worktree) => Path.Combine(subject.At(worktree), "target");

    public void Measure(string name, int run)
    {
        var backend = backends.Get(name);
        Clean(backend);
        if (Step(backend, run, "clean", null, 1, ["build"]))
        {
            var worktree = backend.Shares ? 2 : 1;
            if (backend.Shares)
            {
                subject.Recreate();
                Step(backend, run, "new", subject.Deep, 2, ["build"]);
            }
            Step(backend, run, "body", subject.Top, worktree, ["build"]);
            Step(backend, run, "body-deep", subject.Deep, worktree, ["build"]);
            Step(backend, run, "public", subject.Api, worktree, ["build"]);
            // Без машинного кода запускать нечего. Сборка тестов со своими возможностями крейтов — ещё минуты, поэтому она одна на все
            // круги, а запусков за неё пять подряд.
            if (run == 1 && name != "prototype-none")
            {
                string[] test = ["test", "--no-fail-fast", .. subject.Tests];
                Run(backend, worktree, [.. test, "--no-run"]);
                for (var i = 1; i <= 5; i++)
                    Step(backend, i, "tests", null, worktree, test);
            }
        }
        Clean(backend);
    }

    /// <summary>
    /// Время проходов rustc по всем крейтам, внешним тоже. Отдельно от замера: печать чуть меняет само время. rustc печатает их строками
    /// JSON, а cargo отдаёт такие строки как есть.
    /// </summary>
    public void Passes(Series passes)
    {
        var stock = backends.Get("lld");
        var timed = stock with { Variables = [.. stock.Variables, ("CARGO_ENCODED_RUSTFLAGS", "-Ztime-passes\x1f-Ztime-passes-format=json"), ("RUSTC_BOOTSTRAP", "-allow-unstable-compiler-flags=time-passes,time-passes-format")] };
        Clean(stock);
        foreach (var (step, edit) in new (string, Edit?)[] { ("clean", null), ("body", subject.Top), ("body-deep", subject.Deep), ("public", subject.Api) })
        {
            // Сообщения крейтов, которые не пересобираются, cargo повторил бы из этих файлов.
            if (Directory.Exists(Target(1)))
                foreach (var saved in Directory.EnumerateFiles(Target(1), "output-*", SearchOption.AllDirectories))
                    File.Delete(saved);
            edit?.Apply(subject.At(1), ++number);
            var result = Run(timed, 1, ["build"]);
            if (result.Codes is not [0])
                throw new Refusal($"{subject.Name}, время проходов: код {result.Codes[0]}\n{result.Output[0]}");
            var sums = new SortedDictionary<string, double>(StringComparer.Ordinal);
            foreach (var line in result.Output[0].Split('\n').Where(line => line.StartsWith("time: {", StringComparison.Ordinal)))
            {
                var pass = JsonDocument.Parse(line["time: ".Length..]).RootElement;
                var key = pass.GetProperty("pass").GetString()!;
                sums[key] = sums.GetValueOrDefault(key) + pass.GetProperty("time").GetDouble();
            }
            if (!sums.ContainsKey("total"))
                throw new Refusal($"{subject.Name}: rustc не напечатал время проходов");
            foreach (var (key, seconds) in sums.Where(sum => sum.Value >= 0.05))
                passes.Add(subject.Name, step, key, seconds.ToString("0.00", CultureInfo.InvariantCulture));
        }
        Clean(stock);
    }

    private void Clean(Backend backend)
    {
        Box.Kill();
        foreach (var worktree in new[] { 1, 2 })
        {
            Subject.Reset(subject.At(worktree));
            Directories.Delete(Target(worktree));
        }
        if (backend.Store is not null)
            Directories.Delete(backend.Store);
    }

    private Result Run(Backend backend, int worktree, string[] arguments) => box.Run(backends.Cargo(backend, subject.At(worktree), arguments));

    /// <summary>Неудача — тоже результат: что именно не собралось, попадает в таблицу.</summary>
    private bool Step(Backend backend, int run, string step, Edit? edit, int worktree, string[] arguments)
    {
        edit?.Apply(subject.At(worktree), ++number);
        // Запись на диск того, что оставил прошлый шаг, не должна попасть в это время.
        Host.Run("sync", []);
        var result = Run(backend, worktree, arguments);
        var output = result.Output[0];
        var failed = result.Codes is [0] ? "" : string.Join(", ", Failure.Matches(output).Select(m => m.Groups["crate"] is { Success: true } crate ? crate.Value : m.Value).Distinct().DefaultIfEmpty($"код {result.Codes[0]}")).Replace('\t', ' ').Trim();
        if (failed != "")
            File.WriteAllText(Path.Combine(Subject.Work, $"failed.{subject.Name}.{backend.Name}.{step}.log"), output);
        var disk = Directories.Size([Target(1), Target(2), .. backend.Store is { } store ? [store] : Array.Empty<string>()]);
        var program = new FileInfo(Path.Combine(Target(worktree), "debug", subject.Program));
        // Крейты, которые Forge сам отдал LLVM.
        var fallen = output.Split('\n').Count(line => line.StartsWith("forge", StringComparison.Ordinal) && line.Contains("compiled with LLVM", StringComparison.Ordinal));
        rows.Add(run, subject.Name, backend.Name, step, F(result.Seconds), F(result.Cpu), F(result.Memory), F(disk), program.Exists ? F(program.Length / 1048576.0) : "", failed, fallen);
        return failed == "";
    }

    private static string F(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
}
