#!/usr/bin/env dotnet
// Память и время проверяльщиков TypeScript на открытых проектах. Нужны Linux x64 с cgroup v1, root, сеть при первом запуске.
//
//   mise run typescript:measure                          все проекты, 5 кругов, несколько часов
//   mise run typescript:measure -- --subject hono --runs 1 --out /tmp/try    короткая проба, паспорт не пишется
//   --only checks | kept, --tool ts7                     часть замера, тоже только с --out
//   --csharp                                             посчитать строки проекта C#, числа которого стоят в документе для сравнения
//
// На каждый проект пишутся <проект>.checks.tsv, <проект>.kept.tsv, <проект>.errors.tsv и <проект>.size.tsv с общим паспортом.
#:property PublishAot=false
#:include lib/Resident.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run typescript:measure -- [--subject имя]... [--runs 5] [--only checks|kept] [--tool имя]... [--out папка]", ["--subject", "--runs", "--only", "--tool", "--out"], ["--csharp"]);
    var all = Subject.All();
    var chosen = options.All("--subject") is { Length: > 0 } names ? names.Select(n => all.GetValueOrDefault(n) ?? throw new Refusal($"нет проекта {n}")).ToArray() : [.. all.Values];
    var runs = int.Parse(options["--runs"] ?? "5", CultureInfo.InvariantCulture);
    var trial = options["--out"] is not null || options["--only"] is not null || options["--tool"] is not null;
    if (trial && options["--out"] is null)
        throw new Refusal("с --only и --tool нужна --out: неполные данные не заменяют полные");
    var tools = Checker.All.Where(c => options.All("--tool") is var some && (some.Length == 0 || some.Contains(c.Name))).ToArray();
    var target = options["--out"] ?? Host.At("typescript/results");
    string[] code = ["typescript/measure.cs", "typescript/lib", "typescript/subjects.json", "typescript/tools"];
    if (!trial && Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
        throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");

    Directory.CreateDirectory(target);
    if (options.Has("--csharp"))
    {
        CSharp.Size(Path.Combine(target, "csharp.size.tsv"), code, trial);
        return;
    }
    Subject.InstallTools();
    foreach (var subject in chosen)
        subject.Prepare();
    using var box = new Box();
    foreach (var subject in chosen)
    {
        string FileOf(string kind) => Path.Combine(target, $"{subject.Name}.{kind}.tsv");
        if (options["--only"] is null or "checks")
        {
            Checks.Size(box, subject, FileOf("size"));
            Checks.Measure(box, tools, subject, runs, FileOf("checks"), FileOf("errors"));
        }
        if (options["--only"] is null or "kept")
            Kept.Measure(box, tools, subject, runs, FileOf("kept"));
        if (!trial)
            Console.WriteLine(Provenance.Write([FileOf("checks"), FileOf("kept"), FileOf("errors"), FileOf("size")], $"mise run typescript:measure -- --subject {subject.Name} --runs {runs}",
                [(subject.Name, $"{subject.Url}@{subject.Commit}")],
                [.. Checker.All.Select(c => (c.Name, c.Describe())), ("node", Host.Output("node", "--version").Trim()), ("runs", $"{runs}"), ("memory_limit_gb", $"{Box.LimitGb}")], code));
    }
});

internal static class Table
{
    public static string Number(double value) => value.ToString(value < 10 ? "0.000" : "0.0", CultureInfo.InvariantCulture);

    public static void Start(string file, string header) => File.WriteAllText(file, header + "\n");

    public static void Row(string file, params object[] cells)
    {
        var line = string.Join('\t', cells.Select(c => c is double number ? Number(number) : $"{c}"));
        File.AppendAllText(file, line + "\n");
        Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {line}");
    }
}

internal static partial class Checks
{
    [GeneratedRegex(@"^(?:(?<file>[^\s(][^(]*)\((?<at>\d+,\d+)\): )?error (?<code>TS\d+)", RegexOptions.Multiline)]
    private static partial Regex Error();

    /// <summary>Ошибки как множество «файл, место, код». Тексты сравниваются отдельно: у версий они чуть разные.</summary>
    private static string[] Errors(string output) =>
        [.. Error().Matches(output).Select(m => $"{m.Groups["file"]}({m.Groups["at"]}) {m.Groups["code"]}").Order(StringComparer.Ordinal)];

    /// <summary>Строки в файлах, которые загружает проверка: свои и чужие из node_modules. Список даёт TypeScript 7.</summary>
    public static void Size(Box box, Subject subject, string target)
    {
        var command = Checker.All[0].Check(subject, 1, new());
        var listed = box.Run([command with { Arguments = [.. command.Arguments, "--listFilesOnly"] }], pss: false).Outputs[0].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var files = listed.Where(file => file.StartsWith('/') && !file.StartsWith(Subject.Tools, StringComparison.Ordinal)).ToLookup(file => file.Contains("/node_modules/"));
        Table.Start(target, "part\tfiles\tlines");
        foreach (var (name, packages) in new[] { ("project", false), ("packages", true) })
            Table.Row(target, name, files[packages].Count(), files[packages].Sum(file => File.ReadLines(file).LongCount()));
    }

    public static void Measure(Box box, Checker[] tools, Subject subject, int runs, string target, string differences)
    {
        Table.Start(target, "round\ttool\tcase\tstatus\tseconds\tcpu_s\tpeak_rss_mb\tpeak_pss_mb\tleft\terrors\terrors_sha");
        Table.Start(differences, "tool\tdifference\terror");
        var body = Path.Combine(subject.At(1), subject.Body.File);
        var type = Path.Combine(subject.At(1), subject.Type.File);
        var (bodyText, typeText) = (File.ReadAllText(body), File.ReadAllText(type));
        string[] reference = [];
        var broken = new HashSet<string>();
        try
        {
            // Нулевой круг греет дисковый кэш и в таблицу не идёт.
            for (var round = 0; round <= runs; round++)
                foreach (var checker in tools)
                {
                    var info = $".typescript-measure/{checker.Name}/state.tsbuildinfo";
                    string State(int worktree) => Path.GetDirectoryName(Path.Combine(subject.At(worktree), info))!;

                    Result Run(string name, Request request, params int[] worktrees)
                    {
                        var result = box.Run([.. worktrees.Select(w => checker.Check(subject, w, request))], pss: worktrees.Length > 1);
                        var errors = result.Outputs.Select(Errors).ToArray();
                        if (result.Status == "ok" && errors.Any(e => !e.SequenceEqual(errors[0])))
                            throw new Refusal($"{checker.Name} {name}: два worktree дали разные ошибки");
                        if (round > 0)
                            Table.Row(target, round, checker.Name, name, result.Status, result.Seconds, result.Cpu, result.Rss, result.Pss, result.Left,
                                errors[0].Length, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', errors[0]))))[..12]);
                        if (round == 1 && name == "scratch" && result.Status == "ok")
                        {
                            if (checker.Name == "ts7")
                                reference = errors[0];
                            foreach (var (kind, lines) in new[] { ("missing", reference.Except(errors[0])), ("extra", errors[0].Except(reference)) })
                                foreach (var line in lines)
                                    Table.Row(differences, checker.Name, kind, line);
                        }
                        return result;
                    }

                    if (broken.Contains(checker.Name))
                        continue;
                    var scratch = Run("scratch", new(), 1);
                    if (scratch.Status != "ok")
                    {
                        // Не поместился один раз — не поместится и дальше: строка с кругом 0 говорит, чем кончилось.
                        broken.Add(checker.Name);
                        if (round == 0)
                            Table.Row(target, 0, checker.Name, "scratch", scratch.Status, scratch.Seconds, scratch.Cpu, scratch.Rss, 0.0, scratch.Left, 0, "-");
                        continue;
                    }
                    if (round == 0)
                        continue;
                    Run("second", new(), 2);
                    // Если вдвоём они не помещаются в предел, строка скажет oom: это тоже ответ.
                    Run("pair", new(), 1, 2);
                    foreach (var threads in checker.Threads)
                        Run(threads, new(threads), 1);

                    foreach (var worktree in new[] { 1, 2 })
                        Host.Delete(State(worktree));
                    foreach (var worktree in new[] { 1, 2 })
                        Directory.CreateDirectory(State(worktree));
                    Run("incremental-first", new(Info: info), 1);
                    // Файл состояния первого worktree кладём во второй: тот ещё ни разу не проверялся.
                    foreach (var file in Directory.GetFiles(State(1)))
                        File.Copy(file, Path.Combine(State(2), Path.GetFileName(file)), overwrite: true);
                    Run("incremental-copied", new(Info: info), 2);
                    Run("incremental-same", new(Info: info), 1);

                    var number = 1000 + round;
                    File.WriteAllText(body, subject.Body.Apply(bodyText, number));
                    Run("body", new(), 1);
                    Run("incremental-body", new(Info: info), 1);
                    // Первая правка после чистого состояния у TypeScript дороже следующих: подпись файла он вычисляет только тогда.
                    File.WriteAllText(body, subject.Body.Apply(bodyText, number + 500));
                    Run("incremental-body-again", new(Info: info), 1);
                    File.WriteAllText(type, subject.Type.Apply(typeText, number));
                    Run("type", new(), 1);
                    Run("incremental-type", new(Info: info), 1);
                    // Ошибки должны появиться в файлах, которых правка не касалась: так видно, что быстрый ответ ничего не пропускает.
                    File.WriteAllText(type, subject.Breaking.Apply(typeText, number));
                    Run("breaking", new(), 1);
                    Run("incremental-breaking", new(Info: info), 1);
                    File.WriteAllText(body, bodyText);
                    File.WriteAllText(type, typeText);
                }
        }
        finally
        {
            File.WriteAllText(body, bodyText);
            File.WriteAllText(type, typeText);
        }
    }
}

internal static class Kept
{
    public static void Measure(Box box, Checker[] tools, Subject subject, int runs, string target)
    {
        Table.Start(target, "round\ttool\tmode\tstatus\tready_s\tpeak_rss_mb\tkept_rss_mb\tkept_own_mb\tkept_files_mb\trested_rss_mb\trested_own_mb\trested_files_mb\tidle_cores\tedit_s\tedit_again_s\tafter_edit_rss_mb");
        // Что один раз не запустилось, не повторяем: одной строки с причиной хватает.
        var broken = new HashSet<(string, string)>();
        for (var round = 1; round <= runs; round++)
            foreach (var checker in tools)
                foreach (var mode in checker.Kept.Where(mode => !broken.Contains((checker.Name, mode))))
                {
                    var r = Resident.Measure(box, checker, subject, mode, 2000 + round);
                    Table.Row(target, round, checker.Name, mode, r.Status, r.Ready, r.Peak, r.Settled.Rss, r.Settled.Anonymous, r.Settled.Files,
                        r.Rested.Rss, r.Rested.Anonymous, r.Rested.Files, r.Idle, r.Edited, r.Again, r.After.Rss);
                    if (r.Status != "ok")
                        broken.Add((checker.Name, mode));
                }
    }
}

internal static class CSharp
{
    // Тот же коммит, что в паспорте profiling/results/areas/roslyn-body.run.json. Сам C# здесь не измеряется, считаются только строки.
    private const string Url = "https://github.com/dotnet/dotnet", Commit = "297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f", Project = "src/roslyn/src/Compilers/CSharp/Portable";

    public static void Size(string target, string[] code, bool trial)
    {
        var clone = Path.Combine(Subject.Work, "projects", "dotnet");
        if (!Directory.Exists(clone))
        {
            Host.Run("git", ["init", "-q", clone]);
            Host.Run("git", ["-C", clone, "remote", "add", "origin", Url]);
            Host.Run("git", ["-C", clone, "sparse-checkout", "set", Project]);
            Host.Run("git", ["-C", clone, "fetch", "-q", "--depth", "1", "--filter=blob:none", "origin", Commit]);
            Host.Run("git", ["-C", clone, "checkout", "-q", Commit]);
        }
        var files = Directory.GetFiles(Path.Combine(clone, Project), "*.cs", SearchOption.AllDirectories);
        Table.Start(target, "part\tfiles\tlines");
        Table.Row(target, "project", files.Length, files.Sum(file => File.ReadLines(file).LongCount()));
        if (!trial)
            Console.WriteLine(Provenance.Write([target], "mise run typescript:measure -- --csharp", [("roslyn", $"{Url}@{Commit}")], [("folder", Project)], code));
    }
}
