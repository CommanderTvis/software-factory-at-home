#!/usr/bin/env dotnet
// Где существующие способы делить работу между worktree дают неверный ответ. Проект — rust/fixture, эталон — обычный cargo с нуля.
//
//   mise run rust:hazards                   rust/results/hazards.tsv
//   mise run rust:hazards -- --out /tmp/x   проба, паспорт не пишется
#:property PublishAot=false
#:include lib/Setups.cs
#:include lib/Edits.cs
#:include ../scripts/lib/Options.cs

return Host.Script(() =>
{
    var options = new Options(args, "mise run rust:hazards -- [--out папка]", ["--out"]);
    var toolchain = Toolchain.Find();
    Setups.Install();
    Mbx.Install();
    Host.Run("mise", ["install", $"{Setups.ForgeTool}@{Setups.ForgeVersion}"]);
    using var box = new Box();
    var file = Path.Combine(Directory.CreateDirectory(options["--out"] ?? Host.At("rust/results")).FullName, "hazards.tsv");
    File.WriteAllText(file, "setup\tcase\texpected\tactual\n");
    foreach (var name in new[] { "shared", "sccache", "sccache-worktrees", "mbx", "mbx-worktrees", "copy", "copy-times", "content", "forge", "prototype" })
        foreach (var hazard in new Hazards(box, toolchain, name).All())
        {
            File.AppendAllText(file, $"{name}\t{hazard.Case}\t{hazard.Expected}\t{hazard.Actual}\n");
            Console.WriteLine($"{name}\t{hazard.Case}\t{(hazard.Expected == hazard.Actual ? "верно" : $"НЕВЕРНО: {hazard.Actual}, а должно быть {hazard.Expected}")}");
        }
    if (options["--out"] is null)
        Console.WriteLine(Provenance.Write([file], "mise run rust:hazards", [("fixture", "rust/fixture")],
            [("rustc", Host.Output(toolchain.Rustc, "--version").Trim()), ("cargo", Host.Output(toolchain.Cargo, "--version").Trim())],
            ["rust/hazards.cs", "rust/fixture", "rust/lib", "rust/driver", "rust/patches", "rust/build.cs"]));
});

internal sealed class Hazards(Box box, Toolchain toolchain, string name)
{
    private readonly string root = Path.Combine(Subject.Work, "hazards");
    private readonly Setup setup = new Setups(toolchain).Get(name);

    private string At(int worktree) => Path.Combine(root, $"{worktree}");

    public IEnumerable<(string Case, string Expected, string Actual)> All()
    {
        // Первый агент внёс ошибку, но спросил только после того, как второй проверил свой исправный worktree.
        Start();
        Cargo(1, "check");
        new Change("base/src/lib.rs", "let bonus = 1;", "let bonus = \"\";").Apply(At(1));
        Fresh();
        Cargo(2, "check");
        yield return ("an error is asked about after a neighbour's check", "error", Cargo(1, "check").Codes[0] == 0 ? "no errors" : "error");

        Start();
        Cargo(1, "build");
        Fresh();
        Cargo(2, "build");
        yield return ("a program prints the folder it was built in", "its own folder", Printed(2).Contains($"{At(2)}/place", StringComparison.Ordinal) ? "its own folder" : "the folder of the first worktree");

        Start();
        Cargo(1, "check");
        Fresh(new Change("macros/functions.txt", "beta", "gamma"));
        yield return ("a file that only a procedural macro reads is different", "error", Cargo(2, "check").Codes[0] == 0 ? "no errors" : "error");

        // Второй worktree создан и исправлен раньше, чем собран первый: по времени файлов правка не видна.
        Start();
        Host.Run("git", ["-C", At(1), "worktree", "add", "-q", "--detach", At(2)]);
        new Change("base/src/lib.rs", "let bonus = 1;", "let bonus = \"\";").Apply(At(2));
        Thread.Sleep(50);
        Cargo(1, "check");
        Setups.Seed(setup, At(1), At(2));
        yield return ("an error was written before the first worktree was built", "error", Cargo(2, "check").Codes[0] == 0 ? "no errors" : "error");

        // То же с файлом, который читает build.rs: крейт собирается из того, что тот написал в target.
        Start();
        Host.Run("git", ["-C", At(1), "worktree", "add", "-q", "--detach", At(2)]);
        new Change("table/table.txt", "two", "two\nthree").Apply(At(2));
        Thread.Sleep(50);
        Cargo(1, "build");
        Setups.Seed(setup, At(1), At(2));
        Cargo(2, "build");
        yield return ("a file read by build.rs was changed before the first worktree was built", "the new value", Printed(2).Contains("<9> 6 ", StringComparison.Ordinal) ? "the new value" : "the old value");
        if (setup.Store == Store.Sccache)
            box.Run(Command(1, "check") with { Program = Setups.Sccache, Arguments = ["--stop-server"] });
        Box.Kill();
    }

    private void Start()
    {
        Box.Kill();
        Directories.Delete(root);
        Host.Copy(Host.At("rust/fixture"), At(1));
        Host.Run("git", ["init", "-q", At(1)]);
        Host.Run("git", ["-C", At(1), "add", "-A"]);
        Host.Run("git", ["-C", At(1), "-c", "user.name=measure", "-c", "user.email=measure@localhost", "commit", "-qm", "fixture"]);
    }

    /// <summary>Новый worktree, подготовленный этим способом.</summary>
    private void Fresh(Change? change = null)
    {
        Host.Run("git", ["-C", At(1), "worktree", "add", "-q", "--detach", At(2)]);
        change?.Apply(At(2));
        Setups.Seed(setup, At(1), At(2));
    }

    private Command Command(int worktree, string command)
    {
        var line = new Setups(toolchain).Cargo(setup, At(worktree), At(1), command);
        // Сам по себе sccache не берётся за крейты с инкрементальной сборкой, а в проекте только такие.
        var environment = new Dictionary<string, string>(line.Environment) { ["SCCACHE_DIR"] = Path.Combine(root, "cache"), ["MBX_CACHE_DIR"] = Path.Combine(root, "cache"), ["FORGE_HOME"] = Path.Combine(root, "cache"), ["SFAH_RUST_STORE"] = Path.Combine(root, "cache") };
        if (setup.Name == "sccache")
            environment["CARGO_INCREMENTAL"] = "0";
        return line with { Environment = environment };
    }

    private Result Cargo(int worktree, string command) => box.Run(Command(worktree, command));

    private string Printed(int worktree) =>
        box.Run(Command(worktree, "build") with { Program = Path.Combine(At(setup.Shared ? 1 : worktree), "target/debug/top"), Arguments = [] }).Output[0];
}
