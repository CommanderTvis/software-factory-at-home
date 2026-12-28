#!/usr/bin/env dotnet
// Шаг агента «правка строки, сборка, несколько тестов» в 1, 2, 4 и 8 worktree и первая сборка нового worktree.
// Нужны Linux x64, 16 ГБ, сеть при первом запуске. Root не нужен: процессы замера помечены (lib/Box.cs).
//
//   mise run gradle:measure                                                        все проекты, сток и движок, часы
//   mise run gradle:measure -- --project java --setup stock --runs 1 --out /tmp/x  короткая проба, паспорт не пишется
//
//   mise run gradle:measure -- --clean                                             первая сборка всего проекта с пустым кэшем
//
// На каждый проект и способ пишется results/<проект>.<способ>.tsv с паспортом, а рядом .split.tsv: на что ушло время шага.
#:include lib/Runner.cs
#:include ../../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var clean = args.Contains("--clean");
    var hits = args.Contains("--hits");
    var options = new Options([.. args.Where(a => a is not "--clean" and not "--hits")], "mise run gradle:measure -- [--clean | --hits] [--project имя]... [--setup stock|engine]... [--runs 2] [--repeats 4] [--worktrees 8] [--out папка]", ["--project", "--setup", "--runs", "--repeats", "--worktrees", "--out"]);
    int Number(string name, int other) => options[name] is { } text ? int.Parse(text, CultureInfo.InvariantCulture) : other;
    var projects = Project.All().Where(p => options.All("--project") is not { Length: > 0 } names || names.Contains(p.Name)).ToArray();
    var setups = Enum.GetValues<Setup>().Where(s => options.All("--setup") is not { Length: > 0 } names || names.Contains(s.ToString().ToLowerInvariant())).ToArray();
    var (runs, repeats, most) = (Number("--runs", 2), Number("--repeats", 4), Number("--worktrees", 8));
    var trial = options["--out"] is not null;
    var target = Directory.CreateDirectory(options["--out"] ?? Host.At("gradle/engine/results")).FullName;
    string[] code = ["gradle/engine/measure.cs", "gradle/engine/lib", "gradle/engine/pins.json", "gradle/engine/projects.json", "gradle/engine/patches", "gradle/engine/java", "gradle/engine/plugins", "gradle/engine/workers", "gradle/engine/compat", "gradle/engine/init", "gradle/engine/build.cs", "src", "gradle/engine/gradle"];
    code = [.. code.Where(path => File.Exists(Host.At(path)) || Directory.Exists(Host.At(path)))];
    if (!trial && Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
        throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");
    Runner.PrepareHome();
    using var box = new Box();
    foreach (var project in projects)
    {
        var hitOnly = hits || !clean && project.Tasks.Length == 0 && project.HitTasks.Length > 0;
        var tasks = clean ? project.CleanTasks : hitOnly ? project.HitTasks : project.Tasks;
        if (tasks.Length == 0)
            continue;
        project.Prepare(clean ? 1 : hitOnly ? 2 : most + 1);
        var suffix = clean ? ".clean" : hitOnly ? ".hits" : "";
        var ready = Path.Combine(Pins.Work, "projects", $"{project.Name}{suffix}.ready");
        if (!File.Exists(ready))
        {
            Runner.Download(project, tasks);
            File.WriteAllText(ready, "");
        }
        foreach (var setup in setups)
        {
            var file = Path.Combine(target, $"{project.Name}{(clean ? ".clean" : "")}.{setup.ToString().ToLowerInvariant()}.tsv");
            var parts = Path.ChangeExtension(file, ".split.tsv");
            File.WriteAllText(file, Row.Header + "\n");
            File.WriteAllText(parts, "project\tsetup\tcase\tround\tstep\tpart\tclass\tseconds\n");
            for (var round = 1; round <= runs; round++)
                foreach (var row in clean ? Cases.Clean(new Runner(box, project, setup), project, round, parts) : hitOnly ? Cases.Hits(new Runner(box, project, setup), project, round, tasks) : Cases.Round(new Runner(box, project, setup), project, round, repeats, most, parts))
                {
                    File.AppendAllText(file, row + "\n");
                    Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {row}");
                }
            Box.Kill();
            if (!trial)
                Provenance.Write([file, parts], $"mise run gradle:measure -- {(clean ? "--clean " : hitOnly ? "--hits " : "")}--project {project.Name} --setup {setup.ToString().ToLowerInvariant()} --runs {runs} --repeats {repeats} --worktrees {most}", [(project.Name, project.Source)],
                    [("gradle", Pins.GradleVersion), ("jdk", (string)Pins.All["jdks"]![project.Jdk]!), ("tasks", string.Join(' ', tasks)), ("runs", $"{runs}"), ("repeats", $"{repeats}"), ("memory_limit_gb", $"{Box.LimitGb}"), ("box", Box.Kind)], code);
        }
    }
});

internal static class Cases
{
    private static int number = (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 1_000_000) * 1000;

    /// <summary>
    /// Круг: демонов нет, worktree 1 собран впервые (он сосед), полные попадания, затем новые worktree и правки.
    /// Каждая правка новая для машины, поэтому общий кэш сборки её не знает.
    /// </summary>
    public static IEnumerable<Row> Round(Runner runner, Project project, int round, int repeats, int most, string parts)
    {
        Box.Kill();
        for (var worktree = 1; worktree <= most + 1; worktree++)
            project.Clean(worktree);
        void Edit(int worktree) => project.Edit(worktree, ++number);

        // Прежние круги и правки ничего не подсказывают: скачано всё, собрано ничего.
        Runner.ForgetWork();
        yield return runner.Run("first", round, [1]);
        // Движок доказывает в простое, что настройку можно отдать соседям. Сколько это длится, тоже пишется.
        yield return runner.Settle(round);
        // Полное попадание: такая же сборка на этой машине уже была. Предел — 5 секунд на всю команду.
        foreach (var state in new[] { "warm", "restarted" })
        {
            void Restart()
            {
                if (state == "restarted")
                    Box.Kill();
            }
            Restart();
            yield return runner.Run($"hit-same-{state}", round, [1]);
            project.DeleteOutputs(1);
            Restart();
            yield return runner.Run($"hit-deleted-{state}", round, [1]);
            project.Clean(most + 1);
            Restart();
            yield return runner.Run($"hit-worktree-{state}", round, [most + 1]);
        }
        for (var i = 0; i < 2; i++)
        {
            Edit(1);
            yield return runner.Run("warming", round, [1]);
        }
        if (most > 1)
        {
            Edit(2);
            yield return runner.Run("new-edit", round, [2]);
        }
        for (var i = 0; i < repeats; i++)
        {
            Edit(1);
            yield return runner.Run("edit", round, [1]);
        }
        // Журнал операций меняет настройку и сам стоит времени, поэтому эти шаги в таблицу времени не идут.
        for (var i = 0; i <= repeats; i++)
        {
            Edit(1);
            runner.Split("edit", round, i, parts);
        }
        foreach (var count in new[] { 2, 4, 8 }.Where(n => n <= most))
        {
            var group = Enumerable.Range(1, count).ToArray();
            for (var i = 0; i < 3; i++)
            {
                foreach (var worktree in group)
                    Edit(worktree);
                // Первый раз группа заводит себе демонов, дальше они уже есть.
                yield return runner.Run(i == 0 ? "group-first" : "edit", round, group);
            }
        }
    }

    /// <summary>Полные попадания для большого проекта: первая сборка, укладка/доказательство и 6 случаев полного попадания.</summary>
    public static IEnumerable<Row> Hits(Runner runner, Project project, int round, string[] tasks)
    {
        Box.Kill();
        project.Clean(1);
        project.Clean(2);
        Runner.ForgetWork();
        yield return runner.Run("first", round, [1], tasks: tasks);
        yield return runner.Settle(round);
        foreach (var state in new[] { "warm", "restarted" })
        {
            void Restart()
            {
                if (state == "restarted")
                    Box.Kill();
            }
            Restart();
            yield return runner.Run($"hit-same-{state}", round, [1], tasks: tasks);
            project.DeleteOutputs(1);
            Restart();
            yield return runner.Run($"hit-deleted-{state}", round, [1], tasks: tasks);
            project.Clean(2);
            Restart();
            yield return runner.Run($"hit-worktree-{state}", round, [2], tasks: tasks);
        }
    }

    /// <summary>Весь проект с нуля: ни кэша сборки, ни настройки, ни демона. Скачанное остаётся, загрузка считается отдельно.</summary>
    public static IEnumerable<Row> Clean(Runner runner, Project project, int round, string parts)
    {
        Box.Kill();
        project.Clean(1);
        Runner.ForgetWork();
        yield return runner.Run("clean", round, [1], tasks: project.CleanTasks);
        Box.Kill();
        project.Clean(1);
        Runner.ForgetWork();
        runner.Split("clean", round, 0, parts, project.CleanTasks);
    }
}
