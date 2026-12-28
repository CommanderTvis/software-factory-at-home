#!/usr/bin/env dotnet
// Куда уходит время Gradle и сколько его возвращают дешёвые средства. Нужны Linux x64 с cgroup v1, root, 16 ГБ, сеть при первом запуске.
//
//   mise run gradle:native:measure                                                  все проекты и способы, часы
//   mise run gradle:native:measure -- --project java --setup stock --runs 1 --out /tmp/try    короткая проба, паспорт не пишется
//
// Для каждого проекта и способа пишется results/<проект>.<способ>.tsv с паспортом, поэтому замер можно продолжить по частям.
#:include lib/Runner.cs
#:include ../../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:native:measure -- [--project имя]... [--setup имя]... [--runs 3] [--warm 5] [--subdir папка] [--out папка]", ["--project", "--setup", "--runs", "--warm", "--subdir", "--out"]);
    T[] Chosen<T>(string option, IEnumerable<T> all, Func<T, string> name) => options.All(option) is { Length: > 0 } names
        ? [.. names.Select(n => all.FirstOrDefault(x => name(x) == n) ?? throw new Refusal($"нет такого: {n}"))] : [.. all];
    var projects = Chosen("--project", Project.All().Values, p => p.Name);
    var setups = Chosen("--setup", Setup.All, s => s.Name);
    var runs = int.Parse(options["--runs"] ?? "3", CultureInfo.InvariantCulture);
    var warm = int.Parse(options["--warm"] ?? "5", CultureInfo.InvariantCulture);
    var subdir = options["--subdir"];
    var trial = options["--out"] is not null;
    var target = Directory.CreateDirectory(options["--out"] ?? (subdir is null ? Host.At("gradle/native/results") : Host.At($"gradle/native/results/{subdir}"))).FullName;
    string[] code = ["gradle/native/measure.cs", "gradle/native/lib", "gradle/native/pins.json", "gradle/native/projects.json", "gradle/native/samples", "gradle/native/patches", "gradle/native/java", "gradle/native/build", "kotlin/gradle", "kotlin/subjects.json"];
    if (!trial && Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
        throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");
    Runner.PrepareHome(Runner.UserHome);
    using var box = new Box();
    foreach (var project in projects)
    {
        project.Prepare(2);
        Runner.Ready(project);
        // Способы чередуются внутри круга: медленная минута машины достаётся всем, а не одному.
        var runners = setups.Select(s => new Runner(box, project, s)).ToArray();
        string FileOf(Setup setup) => Path.Combine(target, $"{project.Name}.{setup.Name}.tsv");
        foreach (var runner in runners)
        {
            runner.Train();
            File.WriteAllText(FileOf(runner.Setup), Row.Header + "\n");
        }
        for (var round = 1; round <= runs; round++)
            foreach (var runner in runners)
                foreach (var row in Cases.Round(runner, project, round, warm, runner.Setup.Name is "stock" or "image"))
                {
                    File.AppendAllText(FileOf(runner.Setup), row + "\n");
                    Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {row}");
                }
        Box.Kill();
        if (!trial)
        {
            var setupFlags = options.All("--setup") is { Length: > 0 } selected ? " " + string.Join(' ', selected.Select(s => $"--setup {s}")) : "";
            var subFlag = subdir is null ? "" : $" --subdir {subdir}";
            foreach (var runner in runners)
                Provenance.Write([FileOf(runner.Setup)], $"mise run gradle:native:measure --{subFlag} --project {project.Name}{setupFlags} --runs {runs} --warm {warm}", [(project.Name, project.Source)],
                    [("gradle", Pins.GradleVersion), ("jdk", (string)Pins.All["jdks"]![runner.Setup.Jdk]!), ("runs", $"{runs}"), ("warm_repeats", $"{warm}"), ("memory_limit_gb", $"{Box.LimitGb}"),
                        ("aot_cache_mb", runner.CacheSize.ToString("0", CultureInfo.InvariantCulture))], code);
        }
    }
});

internal static class Cases
{
    /// <summary>
    /// Случаи одного круга. «cold» — живых процессов Gradle и Kotlin нет, но диск уже прочитан: измеряется холодный код, а не диск.
    /// «warm» — то же состояние файлов и та же работа, но демон сделал её уже несколько раз. Разница и есть цена запуска и холодного кода.
    /// </summary>
    /// <param name="all">Сток и образ. Для дешёвых соперников хватает холодных случаев и первого повтора.</param>
    public static IEnumerable<Row> Round(Runner runner, Project project, int round, int warm, bool all)
    {
        var number = round * 1000;
        var works = project.File is not null;
        void Fresh(int worktree)
        {
            project.Clean(worktree);
            if (works)
                project.Edit(worktree, ++number);
        }

        // Самая первая сборка на машине: нет ни демона, ни домашней папки Gradle. Только для проекта без зависимостей: остальное решала бы сеть.
        if (project.Url is null)
        {
            var home = Path.Combine(Pins.Work, "virgin-home");
            Host.Delete(home);
            Runner.PrepareHome(home);
            Box.Kill();
            project.Clean(1);
            yield return runner.Run("virgin", round, [1], home: home);
        }

        Box.Kill();
        project.Clean(1);
        yield return runner.Run("help-cold", round, [1], ["help"], ["--no-configuration-cache"]);
        for (var i = 1; i <= (all ? warm : 1); i++)
            yield return runner.Run($"help-{i}", round, [1], ["help"], ["--no-configuration-cache"]);

        if (works)
        {
            Box.Kill();
            Fresh(1);
            yield return runner.Run("clean-cold", round, [1]);
            // Демон сделал одну сборку, и в нём меняют одну строку: обычная вторая команда.
            project.Edit(1, ++number);
            yield return runner.Run("edit-once", round, [1]);
            if (all)
            {
                for (var i = 1; i <= warm; i++)
                {
                    Fresh(1);
                    yield return runner.Run($"clean-{i}", round, [1]);
                }
                for (var i = 1; i <= warm; i++)
                {
                    project.Edit(1, ++number);
                    yield return runner.Run($"edit-{i}", round, [1]);
                }
                // Промах configuration cache при готовых классах: чистая цена конфигурации.
                Host.Delete(Path.Combine(project.At(1), ".gradle", "configuration-cache"));
                yield return runner.Run("miss-warm", round, [1]);
                yield return runner.Run("hit-warm", round, [1]);
            }
            Thread.Sleep(5000);
            yield return new(project.Name, round, runner.Setup.Name, "idle", 5, 0, Box.Pss(), null);

            // После перезапуска машины: сборка готова, configuration cache записан, меняют одну строку.
            Box.Kill();
            project.Edit(1, ++number);
            yield return runner.Run("edit-cold", round, [1]);
            if (all)
            {
                Box.Kill();
                project.Edit(1, ++number);
                yield return runner.Run("edit-nodaemon", round, [1], flags: ["--no-daemon"]);
                // Два агента: у каждого готовый worktree и своя правка, сначала без демонов, потом с ними.
                Fresh(2);
                runner.Run("prepare", round, [2]);
                Box.Kill();
                foreach (var name in new[] { "pair-cold", "pair-again" })
                {
                    project.Edit(1, ++number);
                    project.Edit(2, ++number);
                    yield return runner.Run(name, round, [1, 2]);
                }
            }
        }
    }
}
