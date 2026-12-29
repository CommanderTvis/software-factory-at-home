#!/usr/bin/env dotnet
// Сколько стоят cargo check и cargo build во втором worktree: сток и то, чем его можно ускорить сегодня. Linux x64 с cgroup v1, root.
//
//   mise run rust:measure                                               все проекты и способы, 5 кругов, много часов
//   mise run rust:measure -- --subject ruff --runs 1 --out /tmp/try     короткая проба, паспорт не пишется
//   --command check | build, --setup stock                              часть замера, тоже только с --out
//   --ours                                                              ряд прототипа рядом со стоком: <проект>.<команда>.ours.tsv
//   --mbx                                                               ряд mbx: <проект>.<команда>.mbx.tsv
//   --resume                                                            продолжить оборванный замер
//
// Для каждого проекта и команды пишется <проект>.<команда>.tsv с паспортом.
#:property PublishAot=false
#:include lib/Setups.cs
#:include lib/Series.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run rust:measure -- [--subject имя]... [--command check|build]... [--setup имя]... [--runs 5] [--out папка] [--ours | --mbx] [--resume]", ["--subject", "--command", "--setup", "--runs", "--out"], ["--mbx", "--ours", "--resume"]);
    bool mbx = options.Has("--mbx"), ours = options.Has("--ours");
    var suffix = mbx ? ".mbx" : ours ? ".ours" : "";
    var runs = int.Parse(options["--runs"] ?? "5", CultureInfo.InvariantCulture);
    var trial = options["--out"] is not null;
    if (!trial && options.All("--setup").Length > 0)
        throw new Refusal("с --setup нужна --out: неполные данные не заменяют полные");
    var target = Directory.CreateDirectory(options["--out"] ?? Host.At("rust/results")).FullName;
    var all = Subject.All();
    var subjects = options.All("--subject") is { Length: > 0 } some ? [.. some.Select(n => all.GetValueOrDefault(n) ?? throw new Refusal($"нет проекта {n}"))] : all.Values.ToArray();
    var commands = options.All("--command") is { Length: > 0 } named ? named : ["check", "build"];
    var toolchain = Toolchain.Find();
    if (mbx)
        Mbx.Install();
    else
        Setups.Install();
    foreach (var subject in subjects)
        subject.Prepare(toolchain);
    using var box = new Box();
    foreach (var subject in subjects)
        foreach (var command in commands)
        {
            var file = Path.Combine(target, $"{subject.Name}.{command}{suffix}.tsv");
            var names = (mbx ? Mbx.Names : ours ? Plan.Ours(command) : Plan.Setups(command)).Where(name => options.All("--setup") is var only && (only.Length == 0 || only.Contains(name))).ToArray();
            var series = new Series(file, "run\tsetup\tstep\tseconds\tcpu_s\tmemory_mb\tcrates\tcodes\tdisk_mb", options.Has("--resume"), trial ? null : append => Provenance.Write([file], $"mise run rust:measure -- --subject {subject.Name} --command {command} --runs {runs}{suffix.Replace(".", " --")}", [(subject.Name, $"{subject.Url}@{subject.Commit}")],
                    [("rustc", Host.Output(toolchain.Rustc, "--version").Trim()), ("cargo", Host.Output(toolchain.Cargo, "--version").Trim()), ("runs", $"{runs}"), ("memory_limit_gb", $"{Box.LimitGb}")], mbx ? [.. Plan.Code, "rust/lib/Mbx.cs"] : Plan.Code, append));
            new Round(box, toolchain, subject, command, series).Measure(names, runs);
        }
});

internal static class Plan
{
    /// <summary>От чего зависят числа. Папка rust целиком сюда не годится: в ней и сами данные.</summary>
    public static readonly string[] Code = ["rust/measure.cs", "rust/lib/Setups.cs", "rust/lib/Subjects.cs", "rust/lib/Box.cs", "rust/subjects.json", "rust/driver", "rust/patches", "rust/build.cs"];

    public static string[] Setups(string command) => command == "check"
        ? ["stock", "shared", "sccache", "sccache-worktrees", "copy", "copy-times", "content", "threads"]
        : ["stock", "sccache", "sccache-worktrees", "copy", "mold"];

    /// <summary>Отдельно от чужих способов: прототип меняется чаще, а повторить весь ряд — полдня. Сток измерен заново в том же сеансе.</summary>
    public static string[] Ours(string command) => command == "check" ? ["stock", "prototype", "prototype-stock-rustc"] : ["stock", "prototype"];
}

internal sealed class Round(Box box, Toolchain toolchain, Subject subject, string command, Series series)
{
    private readonly Setups setups = new(toolchain);
    private int number;

    private string Saved(string setup) => Path.Combine(Subject.Work, "saved", $"{subject.Name}.{command}.{setup}");

    private string Target(int worktree) => Path.Combine(subject.At(worktree), "target");

    public void Measure(string[] names, int runs)
    {
        // Состояние прошлого замера могло быть собрано другим прототипом.
        Clean();
        for (var run = 1; run <= runs; run++)
            foreach (var name in names)
                if (!series.Has(("run", run), ("setup", name)))
                {
                    One(setups.Get(name), run);
                    series.Commit();
                }
        Clean();
    }

    /// <summary>Каждая папка target — гигабайты.</summary>
    private void Clean()
    {
        foreach (var directory in new[] { Path.Combine(Subject.Work, "saved"), Target(1), Target(2) })
            Directories.Delete(directory);
        Setups.ClearStore();
    }

    /// <summary>Один способ: первая сборка, новый worktree с одной изменённой строкой, правки в нём, оба worktree сразу.</summary>
    private void One(Setup setup, int run)
    {
        Box.Kill();
        Age(1);
        Directories.Delete(Target(1));
        Directories.Delete(Target(2));
        First(setup, run);
        // Только теперь: файлы нового worktree новее всего, что собрано в первом.
        subject.Recreate();
        Step(setup, run, "new", subject.Deep, [2], seed: true);
        // Параллельный rustc дороже стока уже здесь, а его правки идут теми же крейтами по одному.
        if (setup.Name == "threads")
            return;
        Step(setup, run, "edit-top", subject.Top, [2]);
        // Прототип мог не проверять этот крейт в новом worktree, и тогда первая видимая правка платит и за пропущенное. Обычную цену
        // показывает повтор.
        if (command == "check")
            Step(setup, run, "edit-top-again", subject.Top, [2]);
        Step(setup, run, "edit-deep", subject.Deep, [2]);
        if (command == "check")
        {
            Step(setup, run, "api-deep", subject.Api, [2]);
            Step(setup, run, "api-deep-again", subject.Api, [2]);
            Step(setup, run, "error", subject.Error, [2]);
            // Ошибка остаётся в файле до сброса, поэтому дальше worktree возвращается к исходникам и один раз собирается без замера.
            Subject.Reset(subject.At(2));
            box.Run(setups.Cargo(setup, subject, command, 2));
        }
        // Первая правка в первом worktree: его состояние не должно быть свежее, чем у второго.
        subject.Deep.Apply(subject.At(1), ++number);
        box.Run(setups.Cargo(setup, subject, command, 1));
        Step(setup, run, "two", subject.Deep, [1, 2]);
        if (setup.Store == Store.Sccache)
            Server(setup, "--stop-server");
        Subject.Reset(subject.At(1));
    }

    /// <summary>
    /// Первый worktree после сборки с нуля. Время этой сборки в каждом круге нужно только у стока и прототипа, остальным во втором
    /// и следующих кругах возвращается сохранённое после неё состояние.
    /// </summary>
    private void First(Setup setup, int run)
    {
        var own = Saved(setup.OwnFirst ? setup.Name : "stock");
        // У mbx target — ссылка в его кеш, поэтому о сохранённом состоянии говорит кеш.
        var saved = Directory.Exists(setup.Store is Store.None or Store.Own ? own : own + ".cache");
        if (setup.Store != Store.None)
        {
            Setups.ClearStore();
            if (saved && setup.Store != Store.Own)
                Setups.RestoreStore(own + ".cache");
        }
        if (setup.Store == Store.Sccache)
            Server(setup, "--start-server");
        // У параллельного rustc второй worktree начинает с пустого target, и первый ему не нужен.
        if (setup.Name == "threads")
            return;
        // Прототипу без своего rustc внешние крейты достаются готовыми: они у обоих те же.
        if (setup.Name == "prototype-stock-rustc" && Directory.Exists(Saved("prototype")))
        {
            Directories.Copy(Saved("prototype"), Target(1));
            box.Run(setups.Cargo(setup, subject, command, 1));
            return;
        }
        if (setup.Name is not ("stock" or "prototype") && saved)
        {
            Directories.Copy(own, Target(1));
            return;
        }
        Step(setup, run, "first", null, [1]);
        // У mold копия заняла бы ещё гигабайты ради одной сборки за круг.
        if (saved || setup.Name == "mold")
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(own)!);
        Directories.Copy(Target(1), own);
        if (setup.Store is not (Store.None or Store.Own))
            Setups.SaveStore(own + ".cache");
    }

    /// <summary>Исходники первого worktree старше любой сборки, как в папке, где давно работают.</summary>
    private void Age(int worktree)
    {
        Subject.Reset(subject.At(worktree));
        foreach (var path in Host.Output("git", "-C", subject.At(worktree), "ls-files", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(f => Path.Combine(subject.At(worktree), f)))
            if (File.Exists(path) && new FileInfo(path).LinkTarget is null)
                File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    private void Server(Setup setup, string action) =>
        box.Run(setups.Cargo(setup, subject, command, 1) with { Program = Setups.Sccache, Arguments = [action] });

    private void Step(Setup setup, int run, string step, Edit? edit, int[] worktrees, bool seed = false)
    {
        number++;
        foreach (var worktree in worktrees)
            edit?.Apply(subject.At(worktree), number);
        var clock = Stopwatch.StartNew();
        if (seed)
            Setups.Seed(setup, subject.At(1), subject.At(2));
        var seeding = clock.Elapsed.TotalSeconds;
        var result = box.Run([.. worktrees.Select(w => setups.Cargo(setup, subject, command, w))]);
        var expected = step == "error" ? 101 : 0;
        if (result.Codes.Any(code => code != expected))
            throw new Refusal($"{subject.Name} {command} {setup.Name} {step}: код {string.Join(',', result.Codes)}, ожидался {expected}\n{string.Join('\n', result.Output)}");
        var crates = result.Output.Sum(text => Regex.Count(text, @"^\s+(Checking|Compiling) ", RegexOptions.Multiline));
        // Хранилище прототипа ссылается на те же файлы, поэтому считается вместе с target.
        var disk = setup.Store == Store.Own ? Directories.Size(Target(1), Target(2), Setups.Cache) : Directories.Size(Target(1), Target(2)) + (setup.Store != Store.None ? Setups.StoreSize() : 0);
        series.Add(run, setup.Name, step, F(seeding + result.Seconds), F(result.Cpu), F(result.Memory), crates, string.Join(',', result.Codes), F(disk));
    }

    private static string F(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
}
