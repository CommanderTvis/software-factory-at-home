#!/usr/bin/env dotnet
// Собирает docs/rustc-worktrees.md из rust/results. Все числа, и в тексте тоже, берутся из данных с паспортом.
//
//   mise run rust:report               пересоздать документ
//   mise run rust:report -- --generators   только страница о генераторах кода, rust/generators.md
//   mise run rust:report -- --check    убедиться, что он соответствует данным, ничего не записывая
#:property PublishAot=false
#:include lib/Subjects.cs
#:include lib/Edits.cs
#:include lib/Generators.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

return Host.Script(() =>
{
    var options = new Options(args, "mise run rust:report -- [--generators] [--check]", ["--results", "--out"], ["--check", "--generators"]);
    var results = options["--results"] ?? Host.At("rust/results");
    List<(string Target, string Text)> pages = [(Host.At("rust/generators.md"), Generators.Render(new GeneratorData(results)))];
    if (!options.Has("--generators"))
        pages.Add((options["--out"] ?? Host.At("docs/rustc-worktrees.md"), Page.Render(new Data(results))));
    foreach (var (target, text) in pages)
    {
        if (!options.Has("--check"))
            File.WriteAllText(target, text);
        else if (!File.Exists(target) || File.ReadAllText(target) != text)
            throw new Refusal($"{target}: не соответствует данным, пересоздайте: mise run rust:report");
        Console.WriteLine(options.Has("--check") ? $"{target}: соответствует данным" : target);
    }
});

internal sealed record Spread(double Median, double Min, double Max, int Count)
{
    public static Spread Of(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        var middle = sorted.Length / 2;
        return new(sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2, sorted[0], sorted[^1], sorted.Length);
    }
}

internal sealed class Data
{
    public static readonly string[] Projects = ["crates.io", "ruff"], Commands = ["check", "build"];

    private readonly Dictionary<(string Project, string Command), Dictionary<string, string>[]> rows = [];
    private readonly Dictionary<string, string>[] hits;

    public JsonObject Passport { get; }
    public Dictionary<string, string>[] Hazards { get; }

    public Data(string results)
    {
        foreach (var project in Projects)
            foreach (var command in Commands)
            {
                // Прототип и сток рядом с ним измерены позже остальных. Верны последние, а близость обоих стоков проверяется.
                Dictionary<string, string>[] main = Read(Path.Combine(results, $"{project}.{command}.tsv")), ours = Read(Path.Combine(results, $"{project}.{command}.ours.tsv"));
                rows[(project, command)] = [.. main.Where(r => !r["setup"].StartsWith("prototype", StringComparison.Ordinal) && r["setup"] != "stock"), .. ours, .. Read(Path.Combine(results, $"{project}.{command}.mbx.tsv"))];
                foreach (var step in new[] { "new", "edit-deep" })
                {
                    double Stock(Dictionary<string, string>[] all) => Spread.Of(all.Where(r => r["setup"] == "stock" && r["step"] == step).Select(r => Number(r, "seconds"))).Median;
                    StockDrift = Math.Max(StockDrift, Math.Abs(Stock(ours) / Stock(main) - 1));
                }
            }
        hits = Read(Path.Combine(results, "hits.tsv"));
        Hazards = Read(Path.Combine(results, "hazards.tsv"));
        Passport = Provenance.Load(Path.Combine(results, $"{Projects[0]}.check.tsv"));
    }

    /// <summary>Насколько сток второго сеанса разошёлся со стоком первого.</summary>
    public double StockDrift { get; }

    public static double Number(Dictionary<string, string> row, string column) => double.Parse(row[column], CultureInfo.InvariantCulture);

    public Spread? Hit(string project, string command, string setup, string @case, string column = "seconds") =>
        hits.Where(r => r["project"] == project && r["command"] == command && r["setup"] == setup && r["case"] == @case).Select(r => Number(r, column)).ToArray() is { Length: > 0 } values ? Spread.Of(values) : null;

    public static Dictionary<string, string>[] Read(string file)
    {
        // Отказ, если данные изменили после замера.
        Provenance.Load(file);
        var lines = File.ReadAllLines(file);
        var header = lines[0].Split('\t');
        return [.. lines[1..].Select(line => header.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }

    public Spread? Find(string project, string command, string setup, string step, string column = "seconds") =>
        rows[(project, command)].Where(r => r["setup"] == setup && r["step"] == step).Select(r => double.Parse(r[column], CultureInfo.InvariantCulture)).ToArray() is { Length: > 0 } values ? Spread.Of(values) : null;

    public double Get(string project, string command, string setup, string step, string column = "seconds") =>
        (Find(project, command, setup, step, column) ?? throw new Refusal($"нет данных: {project} {command} {setup} {step}")).Median;

    /// <summary>Первую сборку каждый круг повторяют только сток и прототип, остальные начинают с её сохранённого результата.</summary>
    public int Runs => rows.Values.Min(all => all.Where(r => r["step"] != "first").GroupBy(r => (r["setup"], r["step"])).Min(g => g.Count()));
}

internal static class Page
{
    /// <summary>Фраза документа держится на данных: если новый замер её не подтверждает, документ не собирается.</summary>
    public static void Holds(bool fact, string claim)
    {
        if (!fact)
            throw new Refusal($"данные больше не подтверждают фразу «{claim}», перепишите её в rust/report.cs");
    }

    private static readonly (string Setup, string Name)[] Existing =
    [
        ("stock", "plain cargo, own `target`"), ("shared", "one shared `CARGO_TARGET_DIR`"), ("sccache", "sccache"), ("sccache-worktrees", "sccache, worktree switches on"),
        ("mbx", "mbx (Mr Boxington)"), ("mbx-worktrees", "mbx, worktree switches on"), ("copy", "`target` copied"), ("copy-times", "`target` copied, file times restored"),
        ("content", "`target` copied, cargo compares content (unstable)"), ("threads", "parallel frontend, 4 threads (unstable)"), ("mold", "`target` copied, mold linker"),
    ];

    private static readonly (string Setup, string Name)[] Ours = [("prototype-stock-rustc", "prototype, stock rustc"), ("prototype", "prototype")];

    public static string Seconds(double s) => $"{s.ToString(s < 9.95 ? "0.0" : "0", CultureInfo.InvariantCulture)} s";

    public static string Memory(double mb) => mb < 1000 ? $"{mb:0} MB" : $"{mb / 1024:0.0} GB";

    public static string Times(double x) => x < 9.95 ? $"{x:0.0}" : $"{x:0}";

    private static int Lines(string folder, string pattern) => Directory.GetFiles(Host.At(folder), pattern).Sum(file => File.ReadLines(file).Count());

    private static int Patch(char sign) => Directory.GetFiles(Host.At("rust/patches"), "*.patch", SearchOption.AllDirectories).Sum(file => File.ReadLines(file).Count(line => line.StartsWith(sign) && !line.StartsWith(new string(sign, 3), StringComparison.Ordinal)));

    private static readonly (string Case, string Name)[] Cases =
    [
        ("same", "same worktree, nothing changed"), ("deleted", "`target` deleted"), ("worktree", "another worktree, in a folder never used before"), ("again", "another worktree, in a folder used before"),
        ("touched", "all files have new times and the same content"), ("back", "another branch and back"), ("commit", "a new commit that changes no file"),
    ];

    /// <summary>Правило архитектора: полное попадание не дольше стольких секунд.</summary>
    private const double Limit = 5;

    private static void Hits(Data data, Action<string> say, Action<string[], IEnumerable<string[]>> table)
    {
        string Cell(string project, string command, string setup, string name) => data.Hit(project, command, setup, name) is { } s ? s.Median > Limit && setup == "prototype" ? $"**{Seconds(s.Median)}**" : Seconds(s.Median) : "";
        say("## When nothing changed");
        say($"The rule is that a command takes at most {Limit:0} seconds if neither the code nor the dependencies changed since some build on this machine. The time is that of the whole command. Values above the limit are bold.");
        foreach (var project in new[] { "ruff", "crates.io" })
            table([project, "`build`, plain cargo", "`build`, prototype", "`check`, plain cargo", "`check`, prototype"], Cases.Select(string[] (c) =>
                [c.Name, Cell(project, "build", "stock", c.Case), Cell(project, "build", "prototype", c.Case), Cell(project, "check", "stock", c.Case), Cell(project, "check", "prototype", c.Case)]));
    }

    public static string Render(Data data)
    {
        var text = new StringBuilder();
        void Say(string paragraph) => text.Append(paragraph.ReplaceLineEndings("\n")).Append("\n\n");
        void Table(string[] header, IEnumerable<string[]> rows)
        {
            foreach (var row in new[] { header, [.. header.Select(_ => "---")] }.Concat(rows))
                text.Append("| ").AppendJoin(" | ", row).Append(" |\n");
            text.Append('\n');
        }

        string[] projects = Data.Projects, edits = ["edit-top-again", "edit-deep"];
        double Gain(string project, string command, string setup, string step) => data.Get(project, command, "stock", step) / data.Get(project, command, setup, step);
        double Sum(string project, string setup, params string[] steps) => steps.Sum(step => data.Get(project, "check", setup, step));
        string Cell(string project, string command, string setup, string step) => data.Find(project, command, setup, step) is { } s ? Seconds(s.Median) : "";
        string Range(string step) => data.Find(projects[0], "check", "shared", step) is { } s ? $"{Seconds(s.Min)} to {Seconds(s.Max)}" : "";
        string Both(Func<string, string> value) => $"{value(projects[0])} for crates.io and {value(projects[1])} for ruff";

        void Results(string command, (string Setup, string Name)[] setups)
        {
            foreach (var project in projects)
            {
                Table([$"{project}, `cargo {command}`", "New worktree, one changed line", "First edit in the top crate", .. command == "check" ? ["Next edit there"] : Array.Empty<string>(), "Edit in a widely used crate", "Two agents at once", "Peak memory: new worktree", "two agents", "Disk for both worktrees"],
                    setups.Where(s => data.Find(project, command, s.Setup, "new") is not null).Select(string[] (s) =>
                    [
                        s.Name, Cell(project, command, s.Setup, "new"), Cell(project, command, s.Setup, "edit-top"), .. command == "check" ? [Cell(project, command, s.Setup, "edit-top-again")] : Array.Empty<string>(), Cell(project, command, s.Setup, "edit-deep"), Cell(project, command, s.Setup, "two"),
                        Memory(data.Get(project, command, s.Setup, "new", "memory_mb")), data.Find(project, command, s.Setup, "two", "memory_mb") is { } two ? Memory(two.Median) : "", Memory(data.Get(project, command, s.Setup, "new", "disk_mb")),
                    ]));
            }
        }

        foreach (var project in projects)
        {
            Holds(Gain(project, "check", "prototype", "new") >= 5, $"{project}: новый worktree не меньше чем в пять раз быстрее");
            foreach (var step in edits)
                Holds(data.Get(project, "check", "prototype", step) <= data.Get(project, "check", "stock", step) * 1.1, $"{project}: {step} не медленнее стока");
            Holds(Sum(project, "prototype", "new", "edit-top") < Sum(project, "stock", "new", "edit-top") && Sum(project, "prototype", "edit-deep", "api-deep") < Sum(project, "stock", "edit-deep", "api-deep"), $"{project}: пропуск и правка после него вместе дешевле стока");
            Holds(data.Get(project, "check", "prototype", "edit-top") > data.Get(project, "check", "stock", "edit-top"), $"{project}: первая видимая правка после пропуска дороже стока");
            Holds(Gain(project, "check", "copy", "new") > 1.5, $"{project}: копия target уже даёт заметную часть");
            Holds(Gain(project, "check", "threads", "new") < 1.05, $"{project}: параллельный rustc на 4 ядрах не помогает");
        }
        Holds(data.Get(projects[0], "check", "prototype", "api-deep-again") <= data.Get(projects[0], "check", "stock", "api-deep-again") * 1.1, "crates.io: вторая публичная функция не медленнее стока");
        Holds(data.Get(projects[1], "check", "prototype", "api-deep-again") is var second && second > data.Get(projects[1], "check", "stock", "api-deep-again") * 1.05
            && second > data.Get(projects[1], "check", "prototype-stock-rustc", "api-deep-again") * 1.05, "ruff: видимая правка дороже и во второй раз, и платит за это второй слой");
        Holds(data.Hazards.Where(h => h["setup"] is "prototype" or "sccache").All(h => h["expected"] == h["actual"]), "прототип и sccache отвечают верно");
        Holds(data.Hazards.Count(h => h["setup"] == "copy" && h["expected"] != h["actual"]) == 1, "у копии неверен один случай");
        foreach (var setup in new[] { "shared", "sccache-worktrees", "mbx", "mbx-worktrees", "copy", "copy-times", "content" })
            Holds(data.Hazards.Any(h => h["setup"] == setup && h["expected"] != h["actual"]), $"{setup} даёт неверный ответ");

        Say("# Rust in many worktrees: what can be reused");
        Say($"**A new worktree with one changed line answers `cargo check` in {Both(p => Seconds(data.Get(p, "check", "prototype", "new")))} with our prototype. Plain cargo takes {Both(p => Seconds(data.Get(p, "check", "stock", "new")))}. But copying the `target` folder into the new worktree, which anyone can do today, already gives {Both(p => Seconds(data.Get(p, "check", "copy", "new")))}. What only the prototype gives is the rest of that wait, and cheaper edits in crates that many others use.**");
        Say("`cargo check` asks the compiler only whether the code is correct; `cargo build` also produces a program. A crate is a package, the unit the Rust compiler works on. A workspace is a project of several crates. Everything cargo makes goes to the folder `target`, and every git worktree has its own.");

        Hits(data, Say, Table);

        Say("## What people pay today");
        Say($"The first `cargo check` from zero takes {Both(p => $"{Seconds(data.Get(p, "check", "stock", "first"))}, {Memory(data.Get(p, "check", "stock", "first", "memory_mb"))} of memory and {Memory(data.Get(p, "check", "stock", "first", "disk_mb"))} of disk")}. A second worktree pays all of it again.");
        Results("check", Existing);
        Say($"Copying helps because the crates from the internet are the same everywhere. It makes a new worktree {Both(p => $"{Times(Gain(p, "check", "copy", "new"))} times faster")}: ruff has more code of its own. What remains is the project's own crates: git gives every file of a new worktree the current time, cargo compares times, so it checks all of them again. The saved state of the compiler does not help either, because it contains the path of the folder.");
        Say("Existing ways and where they break, on a small project made for this ([rust/fixture](../rust/fixture)):");
        var cases = data.Hazards.Select(h => h["case"]).Distinct().ToArray();
        Table(["", .. cases], data.Hazards.GroupBy(h => h["setup"]).Select(g => new[] { Existing.Concat(Ours).First(e => e.Setup == g.Key).Name }.Concat(cases.Select(c => g.First(h => h["case"] == c) is var h && h["expected"] == h["actual"] ? "right" : $"**wrong: {h["actual"]}**")).ToArray()));
        Say($"The shared folder is the dangerous one. cargo gives the same crate in two worktrees the same name, so after a neighbour's check it takes the neighbour's result for ours: code with an error is reported as correct. It also makes agents wait for each other, because cargo locks the folder: two checks at once took from {Range("two")} on crates.io.");
        Say("A copied `target` is right if it is copied into a new worktree before the first edit. If the edit is older than the last build of the first worktree, cargo sees only times and takes the old result for the new code. Of the existing ways only sccache as installed is right in every case. It does not cache the project's own crates while incremental compilation is on, nor anything that has to be linked.");
        Say("[mbx](https://github.com/jdx/mr-boxington) is a cache made for the same problem as this work: builds in many worktrees of one machine. Both mbx and sccache have switches for worktrees that are off by default: sccache then caches the project's own crates and procedural macros and ignores the folder; mbx also hides the folder from the compiler and lets another worktree continue from a saved state. The rows with the switches on have all of them. The file that only a procedural macro reads is a trap for plain cargo too: inside one worktree it does not notice such a change either. But plain cargo in a new worktree is right, and a cache is not.");

        Say("## What the prototype does");
        Say("The command is `sfah-rust check` or `sfah-rust build` instead of `cargo`. It is stock cargo with a small program between cargo and the compiler, in two layers.");
        Say("The first layer works with the stock compiler. A new worktree gets the `target` of another worktree of the same repository. Files that nobody writes to are shared with hard links, so they take no space. For each of the project's own crates the program compares the content of everything the compiler read; if it is equal, the crate counts as done. The compiler runs with `-Zremap-cwd-prefix=.`, which keeps the folder out of its saved state, so changed crates continue from the state of the other worktree.");
        Say("The second layer avoids work after an edit. For every crate it computes a hash of what other crates can see during a check: signatures, types, `const fn`, whether a future can be sent to another thread. If a crate changed but this hash did not, the crates that use it are not checked again. This needs our own small driver around the compiler's library, with a patched copy of one of its crates, `rustc_metadata`. The compiler itself is not rebuilt: the driver is built from the component `rustc-dev` that rustup ships.");
        Results("check", [("stock", "plain cargo"), ("copy", "`target` copied"), .. Ours]);
        Say($"An edit inside a function of a widely used crate takes {Both(p => $"{Seconds(data.Get(p, "check", "prototype", "edit-deep"))} instead of {Seconds(data.Get(p, "check", "stock", "edit-deep"))}")}. A new public function there is visible, so its users are checked: {Both(p => $"{Seconds(data.Get(p, "check", "prototype", "api-deep"))} against {Seconds(data.Get(p, "check", "stock", "api-deep"))}")}. Reporting a type error takes {Both(p => $"{Seconds(data.Get(p, "check", "prototype", "error"))} against {Seconds(data.Get(p, "check", "stock", "error"))}")}. The first worktree costs the same as with plain cargo: {Both(p => $"{Seconds(data.Get(p, "check", "prototype", "first"))} against {Seconds(data.Get(p, "check", "stock", "first"))}")}.");

        Say($"One part of the goal is not met: the first visible edit after a skip is slower than with plain cargo. Skipping a crate puts its check off, and the first edit that needs this crate pays for the changes it missed. The first edit in the top crate takes {Both(p => $"{Seconds(data.Get(p, "check", "prototype", "edit-top"))} against {Seconds(data.Get(p, "check", "stock", "edit-top"))}")}; the next one takes {Both(p => $"{Seconds(data.Get(p, "check", "prototype", "edit-top-again"))} against {Seconds(data.Get(p, "check", "stock", "edit-top-again"))}")}. A second new public function takes {Both(p => $"{Seconds(data.Get(p, "check", "prototype", "api-deep-again"))} against {Seconds(data.Get(p, "check", "stock", "api-deep-again"))}")}. In ruff it stays slower, because many crates are checked and our compiler also computes the hash of each; with the stock compiler the prototype takes {Seconds(data.Get(projects[1], "check", "prototype-stock-rustc", "api-deep-again"))} there. In these measurements the skip and the edit after it together are always cheaper than with plain cargo. A daemon could catch up while the agent is thinking; that was not tried.");

        Say("## Full builds");
        Results("build", [.. Existing, .. Ours]);
        Say("In a build only the first layer works. Dependent crates copy code of generic and inline functions into themselves, so a change in a body really can change them. That is why the gain in ruff is small: the changed crate is used by many of the others, and all of them are compiled again.");
        foreach (var project in projects)
            Holds(edits.Select(step => step.Replace("-again", "")).All(step => Gain(project, "build", "prototype", step) is > 0.9 and < 1.1), $"{project}: правки при полной сборке стоят столько же");
        Say($"A build in a new worktree is {Both(p => $"{Times(Gain(p, "build", "prototype", "new"))} times faster")} than with plain cargo. A copied `target` with the mold linker, which needs nothing from us, gives {Both(p => $"{Times(Gain(p, "build", "mold", "new"))} times")}. Edits cost about the same everywhere.");

        Say("## What is reused and what is not");
        Say("""
            - Crates from the internet: fully, in `check` and `build`.
            - Unchanged crates of the project: fully, unless the path of the folder is in their code or result, for example through `env!("CARGO_MANIFEST_DIR")`. Those are compiled again.
            - Changed crates: the compiler's saved state, so only the changed parts are checked.
            - Crates that use a changed crate: in `check`, not touched if the change is invisible to them. Adding a closure to a function counts as visible, because it renumbers what follows.
            - Crates that printed warnings are always checked again when something under them changes, because a warning contains line numbers.
            - Memory: only by not starting a compiler. Two compilers at the same moment share just the files they map, so two agents who both changed the same large crate need twice its memory.
            """);

        Say("## How we know the answers are right");
        Say($"`mise run rust:verify` applies {Scenario.All.Length - 1} edits to the small project in three places: a worktree that lives on, a new one, and one that is older than the first build. The edits are a body, a signature, a new, deleted and moved file, a changed dependency, a feature, compiler flags, a procedural macro and others. After each one the exit code, the messages and the output of the program are compared with stock cargo from zero. The same is done with the edits of the real projects. `mise run rust:verify -- --plant` puts {Bug.All.Length} bugs into the prototype, one at a time, and requires the comparison to find each.");
        Say("Any doubt means a normal compilation: another compiler, other flags or variables, an unreadable record, a file that changed while the compiler was running.");
        Say("Known differences from stock. Debug information holds relative paths, so a debugger must be started from the project folder. A procedural macro that reads a variable with the project's path without telling the compiler can bake the old path into a result; the prototype finds it only if the path is written there as text. And stock rustc 1.101.0 crashes on crates.io after an edit with a type error (exit code 101, the error is printed first); the prototype shows the error without the crash.");

        Say("## What a product would take");
        Say($"The first layer is {Lines("rust/driver/front/src", "*.rs")} lines of Rust together with the records the second one needs, and it depends on one unstable flag of the compiler. Missing for a product: macOS and Windows, release and custom profiles, other target folders, Rust tools such as clippy and rust-analyzer, choosing the closest worktree instead of the first one, and tests on more projects.");
        Say($"The second layer is tied to one exact release of rustc. The patch adds {Patch('+')} and removes {Patch('-')} lines. Rust has a new release every six weeks, and for each one somebody has to carry the patch over, reread what the compiler puts into its metadata, run the checks and build the driver for every platform. With any other version the prototype falls back to the first layer by itself. The cost of this layer is that upkeep, not writing it.");
        Say("The daemon is not needed for any of the gain above: all state is in files. It could choose the best worktree to start from, keep a prepared copy ready, and limit how many compilers of all agents run at once, which is what memory depends on. A record of a crate next to its result plays the role that the worker's answer plays for C#.");
        Say("A compiler that stays in memory was studied in the sources and not built. rustc creates its memory arenas at the start of a compilation and drops them at the end (`create_and_enter_global_ctxt` in `rustc_interface`), and the results of its queries point into them. Holding it for the next request needs changes all over the compiler, unlike Roslyn, whose trees are made to be kept.");

        Say("Upstream works on both layers. Cargo has an accepted [goal for 2026](https://goals.rust-lang.org/2026/cargo-cross-workspace-cache.html), a cache shared between workspaces; its first version covers only simple crates and will not be stable this year. The compiler has a draft of the same idea as our second layer, a hash of the public interface ([rust-lang/rust#156940](https://github.com/rust-lang/rust/pull/156940)). In December 2026 it is not merged, and by its description a private item added above a public one still changes the hash, because positions are part of it. If it lands, our patch can go.");

        Say("## Decisions for the architect");
        Say("""
            - Is the first layer worth shipping on its own? It is cheap to keep and gives most of the gain in a new worktree.
            - Is the second layer worth following every Rust release? It pays off in workspaces with many crates, where agents edit the lower ones.
            - Until then, should Software Factory at Home advise its Rust users to copy `target` into a new worktree right after creating it, and warn them about a shared `CARGO_TARGET_DIR`?
            """);

        Say("## How it was measured");
        var session = data.Passport["sessions"]!.AsArray()[^1]!;
        var machine = session["machine"]!;
        Say($"{machine["cpu"]}, {machine["cores"]} cores, {machine["memory_gb"]} GB, {machine["system"]}, {session["rustc"]}. {data.Runs} runs, medians. The first build is repeated in every run for plain cargo and the prototype; the other setups build once and later runs start from that saved result. All processes run in one cgroup with a {session["memory_limit_gb"]} GB limit. Memory is the highest sum of PSS over the whole process tree, where a page shared by several processes is counted once. Disk is what both worktrees take together, a hard link counted once. The disk cache is warm and the network is off. The file system is ext4, which cannot share copied blocks; on APFS or btrfs a copied `target` would take almost no space. Raw rows are in [rust/results](../rust/results), projects and edits in [rust/subjects.json](../rust/subjects.json).");
        Say("To repeat: `mise run rust:build`, `mise run rust:measure`, `mise run rust:hazards`, then `mise run rust:report`. mbx is measured separately, `mise run rust:measure -- --mbx`, on the same machine. More is in [rust/README.md](../rust/README.md).");
        return text.ToString().TrimEnd('\n') + "\n";
    }
}
