#!/usr/bin/env dotnet
// Полное попадание: ни код, ни зависимости не менялись с одной из прошлых сборок на этой машине. Архитектор отводит на него 5 секунд.
//
//   mise run rust:hits                                      все проекты, 5 кругов; у стока 2: он почти каждый раз собирает с нуля
//   mise run rust:hits -- --subject ruff --setup prototype --runs 1 --out /tmp/try     короткая проба, паспорт не пишется
//   --resume                                                 продолжить оборванный замер
//
// Пишет hits.tsv с паспортом. Время — вся команда от запуска до конца, вместе с нашей подготовкой и обновлением хранилища.
#:property PublishAot=false
#:include lib/Setups.cs
#:include lib/Series.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run rust:hits -- [--subject имя]... [--command check|build]... [--setup имя]... [--runs 5] [--out папка | --resume]", ["--subject", "--command", "--setup", "--runs", "--out"], ["--resume"]);
    var runs = int.Parse(options["--runs"] ?? "5", CultureInfo.InvariantCulture);
    if (options["--out"] is null && options.All("--subject").Concat(options.All("--setup")).Concat(options.All("--command")).Any())
        throw new Refusal("часть замера — только с --out: таблица в results содержит всё");
    string[] Chosen(string name, string[] all) => options.All(name) is { Length: > 0 } some ? some : all;
    var toolchain = Toolchain.Find();
    var subjects = Subject.All();
    var file = Path.Combine(options["--out"] is { } folder ? Directory.CreateDirectory(folder).FullName : Host.At("rust/results"), "hits.tsv");
    var setups = new Setups(toolchain);
    var chosen = Chosen("--subject", ["ruff", "crates.io"]).Select(name => subjects[name]).ToArray();
    foreach (var subject in chosen)
        subject.Prepare(toolchain);
    using var box = new Box();
    var series = new Series(file, "run\tproject\tcommand\tsetup\tcase\tseconds\tcpu_s\tmemory_mb\tcompiled", options.Has("--resume"), options["--out"] is not null ? null : append =>
        Provenance.Write([file], $"mise run rust:hits -- --runs {runs}", chosen.Select(s => (s.Name, $"{s.Url}@{s.Commit}")),
            [("rustc", Host.Output(toolchain.Rustc, "--version").Trim()), ("cargo", Host.Output(toolchain.Cargo, "--version").Trim()), ("runs", $"{runs}"), ("memory_limit_gb", $"{Box.LimitGb}")],
            ["rust/hits.cs", "rust/lib/Setups.cs", "rust/lib/Subjects.cs", "rust/lib/Box.cs", "rust/subjects.json", "rust/driver", "rust/patches", "rust/build.cs"], append));
    foreach (var subject in chosen)
        foreach (var command in Chosen("--command", ["check", "build"]))
            foreach (var setup in Chosen("--setup", ["stock", "prototype"]))
            {
                if (series.Has(("project", subject.Name), ("command", command), ("setup", setup)))
                    continue;
                new Hits(box, setups, setups.Get(setup), subject, command, series).Measure(runs);
                series.Commit();
            }
});

internal sealed class Hits(Box box, Setups setups, Setup setup, Subject subject, string command, Series series)
{
    private static readonly string Log = Path.Combine(Subject.Work, "hits.log");

    private static readonly string Kept = Path.Combine(Subject.Work, "hits-store");

    private string Target(int worktree) => Path.Combine(subject.At(worktree), "target");

    public void Measure(int runs)
    {
        Clean();
        // Прошлая сборка на этой машине. Её время уже есть в главном замере.
        Run(1);
        // Второго worktree хранилище ещё не видело. К этому состоянию оно возвращается в каждом круге, иначе новой папка была бы один раз.
        if (setup.Store != Store.None)
            Setups.SaveStore(Kept);
        for (var run = 1; run <= (setup.Store == Store.None ? Math.Min(runs, 2) : runs); run++)
        {
            // Прошлый круг вернул хранилище к началу, и первая команда только догоняла бы его.
            Run(1);
            Step(run, "same", 1);
            // Второй worktree тоже без target: иначе удалённое нашлось бы там.
            Directories.Delete(Target(2));
            Directories.Delete(Target(1));
            Step(run, "deleted", 1);
            if (setup.Store != Store.None)
            {
                Setups.ClearStore();
                Setups.RestoreStore(Kept);
            }
            subject.Recreate();
            Step(run, "worktree", 2);
            // Тот же путь ещё раз: worktree удалили и создали заново. Стоку это безразлично.
            if (setup.Store != Store.None)
            {
                subject.Recreate();
                Step(run, "again", 2);
            }

            // Время файлов новое, содержимое прежнее: так бывает после git checkout, распаковки и восстановления кеша CI.
            Touch(2);
            Step(run, "touched", 2);
            // Другая ветка и обратно.
            subject.Deep.Apply(subject.At(2), run);
            Run(2);
            Subject.Reset(subject.At(2));
            Step(run, "back", 2);
            // Новый коммит без изменений: программы, которые записывают в себя его номер, обязаны измениться.
            Host.Run("git", ["-C", subject.At(2), "-c", "user.name=measure", "-c", "user.email=measure@localhost", "commit", "-q", "--allow-empty", "-m", "same"]);
            Step(run, "commit", 2);
            Host.Run("git", ["-C", subject.At(2), "checkout", "-q", "--detach", subject.Commit]);
            Run(2);
        }
        Clean();
    }

    private void Clean()
    {
        Box.Kill();
        foreach (var worktree in new[] { 1, 2 })
        {
            Subject.Reset(subject.At(worktree));
            Directories.Delete(Target(worktree));
        }
        Setups.ClearStore();
        Directories.Delete(Kept);
    }

    private void Touch(int worktree)
    {
        foreach (var name in Host.Output("git", "-C", subject.At(worktree), "ls-files", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries))
            if (Path.Combine(subject.At(worktree), name) is var path && File.Exists(path) && new FileInfo(path).LinkTarget is null)
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
    }

    private Result Run(int worktree)
    {
        var cargo = setups.Cargo(setup, subject, command, worktree);
        File.Delete(Log);
        var result = box.Run(cargo with { Environment = new Dictionary<string, string>(cargo.Environment) { ["SFAH_RUST_LOG"] = Log } });
        return result.Codes is [0] ? result : throw new Refusal($"{subject.Name} {command} {setup.Name}: код {result.Codes[0]}\n{result.Output[0]}");
    }

    private void Step(int run, string name, int worktree)
    {
        // Между шагами замер удаляет и копирует гигабайты. Запись их на диск не должна попасть в чужое время.
        Host.Run("sync", []);
        var result = Run(worktree);
        // У прототипа cargo называет и крейты, взятые готовыми, поэтому настоящие компиляции считает он сам.
        var compiled = setup.Prototype ? (File.Exists(Log) ? File.ReadLines(Log).Count(line => line.Contains("\tкомпилируется")) : 0) : Regex.Count(result.Output[0], @"^\s+(Checking|Compiling) ", RegexOptions.Multiline);
        series.Add(run, subject.Name, command, setup.Name, name, F(result.Seconds), F(result.Cpu), F(result.Memory), compiled);
    }

    private static string F(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
}
