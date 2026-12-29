#!/usr/bin/env dotnet
// Corgi рядом со стоком, прототипом и mbx: новый worktree, правка, правка и один тест, два worktree сразу. Linux x64 с cgroup, root.
//
//   mise run rust:compare                                           оба проекта, около двух часов
//   mise run rust:compare -- --subject ruff --out /tmp/try          проба без паспорта
//   mise run rust:compare -- --report                               rust/corgi.md по данным, с --check только сверка
//   --setup corgi                                                   часть способов, тоже только с --out
//   --resume                                                        продолжить оборванный замер
#:property PublishAot=false
#:include lib/Setups.cs
#:include lib/Series.cs
#:include lib/Comparison.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run rust:compare -- [--subject имя]... [--setup имя]... [--out папка] [--resume] | --report [--check]", ["--subject", "--setup", "--out"], ["--resume", "--report", "--check"]);
    if (options.Has("--report"))
    {
        var page = Host.At("rust/corgi.md");
        var text = Comparison.Render(Host.At("rust/results"));
        if (!options.Has("--check"))
            File.WriteAllText(page, text);
        else if (!File.Exists(page) || File.ReadAllText(page) != text)
            throw new Refusal($"{page}: не соответствует данным, пересоздайте: mise run rust:compare -- --report");
        Console.WriteLine(page);
        return;
    }
    var trial = options["--out"] is not null;
    if (!trial && options.All("--setup").Length > 0)
        throw new Refusal("с --setup нужна --out: неполные данные не заменяют полные");
    var target = Directory.CreateDirectory(options["--out"] ?? Host.At("rust/results")).FullName;
    var all = Subject.All();
    var subjects = options.All("--subject") is { Length: > 0 } some ? some.Select(name => all[name]).ToArray() : [.. all.Values];
    var toolchain = Toolchain.Find();
    Mbx.Install();
    Corgi.Install(toolchain);
    foreach (var subject in subjects)
        subject.Prepare(toolchain);
    using var box = new Box();
    foreach (var subject in subjects)
    {
        var file = Path.Combine(target, $"compare.{subject.Name}.tsv");
        var series = new Series(file, "setup\tstep\tn\tseconds\tcpu_s\tmemory_mb\tcodes\tdisk_mb", options.Has("--resume"), trial ? null : append => Provenance.Write([file], $"mise run rust:compare -- --subject {subject.Name}", [(subject.Name, $"{subject.Url}@{subject.Commit}"), ("corgi", $"{Corgi.Url}@{Corgi.Commit}")],
            [("rustc", Host.Output(toolchain.Rustc, "--version").Trim()), ("cargo", Host.Output(toolchain.Cargo, "--version").Trim()), ("memory_limit_gb", $"{Box.LimitGb}")], Comparison.Code, append));
        foreach (var name in Comparison.Setups.Where(name => options.All("--setup") is var only && (only.Length == 0 || only.Contains(name)) && !series.Has(("setup", name))))
        {
            new Pass(box, toolchain, subject, new Setups(toolchain).Get(name), series).Measure();
            series.Commit();
        }
    }
});

/// <summary>Один способ на одном проекте. Правки повторяются: они дёшевы, а первая сборка — нет.</summary>
internal sealed class Pass(Box box, Toolchain toolchain, Subject subject, Setup setup, Series series)
{
    private const int Edits = 3;
    private readonly Setups setups = new(toolchain);
    private readonly bool corgi = setup.Store == Store.Corgi;
    private int number;

    private string Target(int worktree) => Path.Combine(subject.At(worktree), "target");

    public void Measure()
    {
        Clean();
        Ready(1);
        Warm();
        Step("first", 1, [Build(1)]);
        subject.Recreate();
        Ready(2);
        Edit(2, subject.Deep);
        Step("new", 1, [Build(2)]);
        Step("test-first", 1, [Test(2)]);
        for (var i = 1; i <= Edits; i++)
        {
            Edit(2, subject.Deep);
            Step("edit", i, [Build(2)]);
            Edit(2, subject.Probe!.Edit);
            Step("edit-test", i, [Test(2)]);
        }
        Edit(1, subject.Deep);
        box.Run(Build(1));
        for (var i = 1; i <= Edits; i++)
        {
            Edit(1, subject.Deep);
            Edit(2, subject.Deep);
            Step("two", i, [Build(1), Build(2)]);
        }
        Clean();
    }

    private void Clean()
    {
        Box.Kill();
        Directories.Delete(Target(1));
        Directories.Delete(Target(2));
        Setups.ClearStore();
    }

    private void Ready(int worktree)
    {
        Subject.Reset(subject.At(worktree));
        if (corgi)
            Corgi.Adapt(subject.At(worktree), toolchain);
    }

    private void Warm()
    {
        if (!corgi)
            return;
        var result = box.Run(Of("build", 1, ["-p", subject.Small!]));
        if (result.Codes[0] != 0)
            throw new Refusal($"Corgi не собрал {subject.Small}\n{result.Output[0]}");
        Corgi.Forget(Setups.Cache);
    }

    private void Edit(int worktree, Edit edit) => edit.Apply(subject.At(worktree), ++number);

    private Command Build(int worktree) => Of("build", worktree, corgi && subject.Virtual ? ["--workspace"] : []);

    private Command Test(int worktree) => Of("test", worktree, ["-p", subject.Probe!.Package, "--lib", .. corgi ? new[] { subject.Probe.Test } : ["--", subject.Probe.Test]]);

    private Command Of(string command, int worktree, string[] arguments)
    {
        var cargo = setups.Cargo(setup, subject, command, worktree);
        return cargo with { Arguments = corgi ? [command, .. arguments] : [.. cargo.Arguments, .. arguments] };
    }

    private void Step(string step, int n, Command[] commands)
    {
        var result = box.Run(commands);
        if (result.Codes.Any(code => code != 0))
            throw new Refusal($"{subject.Name} {setup.Name} {step}: код {string.Join(',', result.Codes)}\n{string.Join('\n', result.Output.Select(text => text.Length > 6000 ? text[^6000..] : text))}");
        if (step.Contains("test", StringComparison.Ordinal) && !Regex.IsMatch(result.Output[0], @"1 passed|1 tests? in"))
            throw new Refusal($"{subject.Name} {setup.Name} {step}: прошёл не один тест\n{result.Output[0]}");
        var disk = Directories.Size([Target(1), Target(2), .. setup.Store == Store.None ? Array.Empty<string>() : [Setups.Cache]]);
        series.Add(setup.Name, step, n, F(result.Seconds), F(result.Cpu), F(result.Memory), string.Join(',', result.Codes), F(disk));
    }

    private static string F(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
}
