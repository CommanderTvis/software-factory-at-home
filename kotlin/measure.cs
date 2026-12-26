#!/usr/bin/env dotnet
// Сколько стоит компиляция проекта Kotlin в нескольких worktree. Нужны Linux x64 с cgroup v1, root, 16 ГБ, сеть при первом запуске.
//
//   mise run kotlin:measure                                      все проекты и способы, 5 кругов, несколько часов
//   mise run kotlin:measure -- --subject service --setup shared --runs 1 --out /tmp/try    короткая проба, паспорт не пишется
//
// Способ worker — прототип, остальные — Gradle. Для каждого проекта пишутся <проект>.runs.tsv и <проект>.size.tsv с паспортом.
#:property PublishAot=false
#:include worker/Worker.cs
#:include lib/Gradle.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run kotlin:measure -- [--subject имя]... [--setup имя]... [--runs 5] [--out папка]", ["--subject", "--setup", "--runs", "--out"]);
    var all = Subject.All();
    var chosen = options.All("--subject") is { Length: > 0 } names ? names.Select(n => all.GetValueOrDefault(n) ?? throw new Refusal($"нет проекта {n}")).ToArray() : [.. all.Values];
    var setups = Setup.All.Where(s => options.All("--setup") is var some && (some.Length == 0 || some.Contains(s.Name))).ToArray();
    var runs = int.Parse(options["--runs"] ?? "5", CultureInfo.InvariantCulture);
    var trial = options["--out"] is not null;
    if (!trial && setups.Length < Setup.All.Length)
        throw new Refusal("с --setup нужна --out: неполные данные не заменяют полные");
    var target = options["--out"] ?? Host.At("kotlin/results");
    string[] code = ["scripts/lib/KotlinWorker.cs", "kotlin/measure.cs", "kotlin/lib", "kotlin/gradle", "kotlin/worker", "kotlin/subjects.json"];
    if (!trial && Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
        throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");

    Directory.CreateDirectory(target);
    Gradle.Prepare(all.Values);
    var classpath = Worker.Build();
    using var box = new Box();
    foreach (var subject in chosen)
    {
        var file = Path.Combine(target, $"{subject.Name}.runs.tsv");
        subject.Prepare(3);
        var size = Path.Combine(target, $"{subject.Name}.size.tsv");
        Table.Start(size, "modules\tfiles\tlines");
        var sources = Host.Output("git", "-C", subject.At(1), "ls-files").Split('\n').Where(f => f.EndsWith(".kt", StringComparison.Ordinal) && f.Contains("src/main/kotlin/", StringComparison.Ordinal)).ToArray();
        Table.Row(size, sources.Select(f => f[..f.IndexOf("src/main/kotlin/", StringComparison.Ordinal)]).Distinct().Count(), sources.Length, sources.Sum(f => File.ReadLines(Path.Combine(subject.At(1), f)).Count()));
        Table.Start(file, "round\tsetup\tcase\tcode\tseconds\tcpu_s\tpeak_pss_mb\tbefore_s\tanalysis_s\tbackend_s\texecuted\tcached\twarnings\tgradle_daemons\tkotlin_daemons");
        var number = 1000;
        // Способ, с которым проект не собирается вовсе, не повторяем: одной строки с кодом хватает.
        var broken = new HashSet<string>();
        for (var round = 1; round <= runs; round++)
            foreach (var setup in setups.Where(s => !broken.Contains(s.Name)))
                if (!Cases.Round(box, subject, setup, classpath, file, round, ref number))
                    broken.Add(setup.Name);
        if (!trial)
            Console.WriteLine(Provenance.Write([file, size], $"mise run kotlin:measure -- --subject {subject.Name} --runs {runs}", [(subject.Name, $"{subject.Url}@{subject.Commit}")],
                [("jdk", subject.Jdk), ("gradle_jdk", Subject.GradleJdk), ("runs", $"{runs}"), ("memory_limit_gb", $"{Box.LimitGb}")], code));
    }
});

internal static class Table
{
    public static void Start(string file, string header) => File.WriteAllText(file, header + "\n");

    public static void Row(string file, params object[] cells)
    {
        var line = string.Join('\t', cells.Select(c => c is double number ? number.ToString(number < 10 ? "0.000" : "0.0", CultureInfo.InvariantCulture) : $"{c}"));
        File.AppendAllText(file, line + "\n");
        Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {line}");
    }
}

internal static class Cases
{
    /// <summary>Круг начинается без демонов и без общего кэша сборки, дальше демоны живут до его конца, как у пользователя.</summary>
    public static bool Round(Box box, Subject subject, Setup setup, string classpath, string file, int round, ref int number)
    {
        Box.Kill();
        Gradle.ForgetBuildCache();
        for (var worktree = 1; worktree <= 3; worktree++)
            subject.Clean(worktree);
        var cache = Path.Combine(Subject.Work, "measure");
        Host.Delete(cache);
        Directory.CreateDirectory(cache);
        var pipe = Path.Combine(cache, "worker.sock");
        Process? worker = null;

        // Те же случаи у прототипа. Воркер запускается внутри первого случая: его старт входит во время первой проверки.
        bool Ask(string name, bool fails, int[] worktrees)
        {
            var replies = new Reply[worktrees.Length];
            var result = box.Measure(() =>
            {
                if (worker is null)
                {
                    var (program, arguments, environment) = Worker.Command(classpath, cache, pipe);
                    worker = box.Start(new(program, arguments, cache, environment), input: true);
                    // Вывод никто не читает, но полный канал остановил бы воркер.
                    _ = worker.StandardOutput.ReadToEndAsync();
                    _ = worker.StandardError.ReadToEndAsync();
                }
                var threads = worktrees.Select((worktree, i) => new Thread(() => replies[i] = Worker.Check(pipe, subject.At(worktree), ["--offline", "-I", Gradle.Scripts[1], .. subject.Flags]))).ToArray();
                foreach (var thread in threads)
                    thread.Start();
                foreach (var thread in threads)
                    thread.Join();
                return ([.. replies.Select(r => r.ExitCode)], [.. replies.Select(r => r.Error ?? r.Output)]);
            });
            var raw = replies[0].Raw;
            if (replies.Any(r => r.Error is not null || r.ExitCode != (fails ? 1 : 0)))
                throw new Refusal($"{subject.Name} {setup.Name} {name}: код {string.Join(' ', result.Codes)}\n{result.Outputs[0]}");
            var (projects, cached) = ((int)(double)raw["projects"]!, (int)(double)raw["cachedProjects"]!);
            Table.Row(file, round, setup.Name, name, result.Codes.Max(), result.Seconds, result.Cpu, result.Pss, replies[0].PlanMilliseconds / 1000, 0.0, 0.0, projects - cached, cached,
                replies[0].Output.Split('\n').Count(l => l.StartsWith("w: ", StringComparison.Ordinal)), 0, 0);
            return true;
        }

        bool Run(string name, bool fails, params int[] worktrees)
        {
            if (setup.Name == Setup.Prototype)
                return Ask(name, fails, worktrees);
            foreach (var worktree in worktrees)
                Gradle.Forget(subject, worktree);
            var commands = worktrees.Select(w => Gradle.Build(subject, w, setup)).ToArray();
            var started = DateTimeOffset.UtcNow;
            var result = box.Run(commands);
            var split = Gradle.Read(subject, worktrees[0], started);
            Table.Row(file, round, setup.Name, name, result.Codes.Max(), result.Seconds, result.Cpu, result.Pss, split.Before, split.Analysis, split.Backend, split.Executed, split.Cached,
                result.Outputs[0].Split('\n').Count(l => l.StartsWith("w: ", StringComparison.Ordinal)), Box.Count("GradleDaemon"), Box.Count("KotlinCompileDaemon"));
            if (name == "first" && result.Codes[0] != 0 && setup.Name == "isolated")
            {
                Console.WriteLine(string.Join('\n', result.Outputs[0].Split('\n').SkipWhile(l => !l.Contains("What went wrong")).Take(3)));
                return false;
            }
            if (result.Codes.Any(code => code != (fails ? 1 : 0)))
                throw new Refusal($"{subject.Name} {setup.Name} {name}: код {string.Join(' ', result.Codes)}\n{string.Join('\n', result.Outputs[0].Split('\n').Where(l => !l.StartsWith("w: ")).TakeLast(60))}");
            return true;
        }

        // Первый worktree с нуля: демонов нет, готового нет.
        if (!Run("first", false, 1))
            return false;
        // Новый worktree, в котором до первой сборки изменили одну строку.
        subject.Edit(2, "body", ++number);
        Run("second", false, 2);
        subject.Edit(2, "body", ++number);
        Run("edit", false, 2);
        subject.Edit(2, "api", ++number);
        Run("api", false, 2);
        subject.Edit(2, "error", ++number);
        Run("error", true, 2);
        // Правка, после которой не компилируются другие файлы.
        subject.Edit(2, "break", ++number);
        Run("break", true, 2);
        // Приём без нового кода: собрать новый worktree до первой правки, чтобы Gradle достал из кэша и состояние компилятора.
        Run("prime", false, 3);
        subject.Edit(3, "body", ++number);
        Run("primed-edit", false, 3);
        // Два агента одновременно, у каждого новый worktree и своя строка.
        foreach (var worktree in new[] { 2, 3 })
        {
            subject.Clean(worktree);
            subject.Edit(worktree, "body", ++number);
        }
        return Run("pair", false, 2, 3);
    }
}
