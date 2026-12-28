#!/usr/bin/env dotnet
// Новый worktree, сосед уже собран, изменена одна строка: сколько ждать компиляции и одного теста. Рядом та же правка в тёплом worktree.
// Способы: stock — стоковый Gradle с лучшими настройками, engine — движок, check — «sfah check» (только проверка типов, без теста).
// Нужны Linux x64, 16 ГБ (cgroup v1 и root дают предел памяти и точный счёт процессора, без них см. Box.Loose), сеть при первом запуске, готовые движок, target/release/sfah и artifacts/workers/kotlin.
//
//   mise run gradle:kotlin:measure                                                      оба проекта, все способы
//   mise run gradle:kotlin:measure -- --project detekt --setup engine --out /tmp/x      короткая проба, паспорт не пишется
//
// На каждый проект и способ пишется results/<метка>.<проект>.<способ>.tsv с паспортом. Метка --label отличает заходы до и после правки кода.
#:include ../lib/Runner.cs
#:include ../../../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:kotlin:measure -- [--project имя]... [--setup stock|engine|check]... [--runs 2] [--edits 3] [--news 3] [--label now] [--out папка]",
        ["--project", "--setup", "--runs", "--edits", "--news", "--label", "--out"]);
    int Number(string name, int other) => options[name] is { } text ? int.Parse(text, CultureInfo.InvariantCulture) : other;
    var (runs, edits, news, label) = (Number("--runs", 2), Number("--edits", 3), Number("--news", 3), options["--label"] ?? "now");
    var projects = Project.All("gradle/engine/kotlin/projects.json").Where(p => options.All("--project") is not { Length: > 0 } names || names.Contains(p.Name)).ToArray();
    string[] setups = options.All("--setup") is { Length: > 0 } chosen ? chosen : ["stock", "engine", "check"];
    if (setups.Except(["stock", "engine", "check"]).FirstOrDefault() is { } unknown)
        throw new Refusal($"нет способа {unknown}");
    var trial = options["--out"] is not null;
    var target = Directory.CreateDirectory(options["--out"] ?? Host.At("gradle/engine/kotlin/results")).FullName;
    string[] code = ["gradle/engine/kotlin/measure.cs", "gradle/engine/kotlin/projects.json", "gradle/engine/lib", "gradle/engine/pins.json", "gradle/engine/patches", "gradle/engine/java", "gradle/engine/plugins",
        "gradle/engine/workers", "gradle/engine/build.cs", "gradle/engine/gradle", "src", "kotlin/worker", "kotlin/lib/Box.cs"];
    if (!trial && Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
        throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");
    Runner.PrepareHome();
    using var box = new Box();
    foreach (var project in projects)
    {
        project.Prepare(news + 1);
        foreach (var setup in setups)
        {
            var way = new Way(box, project, setup);
            way.Download();
            var file = Path.Combine(target, $"{label}.{project.Name}.{setup}.tsv");
            File.WriteAllText(file, Line.Header + "\n");
            for (var round = 1; round <= runs; round++)
                foreach (var row in way.Round(round, edits, news))
                {
                    File.AppendAllText(file, row + "\n");
                    Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {row}");
                }
            Box.Kill();
            if (!trial)
                Provenance.Write([file], $"mise run gradle:kotlin:measure -- --project {project.Name} --setup {setup} --runs {runs} --edits {edits} --news {news} --label {label}", [(project.Name, project.Source)],
                    [("gradle", setup == "check" ? "wrapper of the project" : Pins.GradleVersion), ("jdk", (string)Pins.All["jdks"]![project.Jdk]!), ("tasks", setup == "check" ? "sfah check" : string.Join(' ', project.Tasks)), ("memory_limit_gb", $"{Box.LimitGb}")], code);
        }
    }
});

internal sealed record Line(string Project, string Setup, int Round, string Case, int Number, double Seconds, double Cpu, double Pss)
{
    public const string Header = "project\tsetup\tround\tcase\tnumber\tseconds\tcpu_s\tpeak_pss_mb";

    public override string ToString() => string.Join('\t', new object[] { Project, Setup, Round, Case, Number, Seconds, Cpu, Pss }.Select(c => c is double n ? n.ToString(Math.Abs(n) < 10 ? "0.000" : "0.0", CultureInfo.InvariantCulture) : $"{c}"));
}

internal sealed class Way(Box box, Project project, string setup)
{
    private static int number = (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 1_000_000) * 100;
    private static string CheckHome => Path.Combine(Pins.Work, "check-home");
    private static string CheckGradle => Path.Combine(Pins.Work, "check-gradle");

    private readonly Runner runner = new(box, project, setup == "stock" ? Setup.Stock : Setup.Engine);

    /// <summary>Прокси этой машины нужен только при загрузке, внутри замера сети нет.</summary>
    private Command Check(int worktree) => new(Runner.Sfah, ["check"], project.At(worktree),
        [("GRADLE_USER_HOME", CheckGradle), ("JAVA_HOME", Pins.Jdk(project.Jdk)), ("SFAH_HOME", CheckHome), ("SFAH_WORKERS", Host.At("artifacts/workers"))]);

    public void Download()
    {
        var ready = Path.Combine(Pins.Work, "projects", $"{project.Name}.{(setup == "check" ? "check" : "build")}-ready");
        if (File.Exists(ready))
            return;
        project.Clean(1);
        if (setup == "check")
        {
            Directory.CreateDirectory(Path.Combine(CheckGradle, "init.d"));
            File.Copy(Host.At("gradle/engine/gradle/repositories.init.gradle"), Path.Combine(CheckGradle, "init.d", "repositories.init.gradle"), true);
            File.Copy(Path.Combine(Runner.UserHome, "gradle.properties"), Path.Combine(CheckGradle, "gradle.properties"), true);
            var check = Check(1);
            Host.Run(check.Program, check.Arguments, check.Environment, check.Directory);
            Host.Run(check.Program, ["stop"], check.Environment, check.Directory);
            Host.Delete(CheckHome);
            project.Clean(1);
        }
        else
            Runner.Download(project, project.Tasks);
        File.WriteAllText(ready, "");
    }

    /// <summary>Каждая правка новая для машины: готового ответа нет ни у кого.</summary>
    public IEnumerable<Line> Round(int round, int edits, int news)
    {
        Box.Kill();
        for (var worktree = 1; worktree <= news + 1; worktree++)
            project.Clean(worktree);
        Host.Delete(CheckHome);
        Runner.ForgetWork();
        yield return Run("first", 1, 1);
        if (setup == "engine")
            runner.Settle(round);
        for (var i = 1; i <= edits + 2; i++)
        {
            project.Edit(1, ++number);
            yield return Run(i <= 2 ? "warming" : "edit", i <= 2 ? i : i - 2, 1);
        }
        for (var i = 1; i <= news; i++)
        {
            // Агент думает дольше двух секунд, движок за это время успевает разложить итоги.
            Thread.Sleep(2000);
            project.Edit(i + 1, ++number);
            yield return Run("new-worktree", i, i + 1);
        }
        // Номер коммита записан в BuildConfig: он меняет код модуля, хотя ни один исходник не тронут.
        for (var i = 1; project.Kind == "android" && i <= 2; i++)
        {
            Thread.Sleep(2000);
            project.Clean(2);
            Host.Run("git", ["-C", project.At(2), "-c", "user.name=sfah", "-c", "user.email=sfah@localhost", "commit", "-q", "--allow-empty", "-m", $"{++number}"]);
            yield return Run("commit", i, 2);
        }
        Host.Run("git", ["-C", project.At(2), "checkout", "-q", "--detach", project.Commit]);
        // Те же файлы, что у первой сборки: всё уже сделано, остаётся раздать.
        for (var i = 1; i <= 2; i++)
        {
            Thread.Sleep(2000);
            project.Clean(2);
            yield return Run("hit", i, 2);
        }

        Line Run(string name, int number, int worktree)
        {
            if (setup != "check")
            {
                var row = runner.Run(name, round, [worktree]);
                return new(project.Name, setup, round, name, number, row.Seconds, row.Cpu, row.Pss);
            }
            var result = box.Run(Check(worktree));
            if (result.Codes[0] != 0)
                throw new Refusal($"{project.Name} sfah check {name}: код {result.Codes[0]}\n{result.Outputs[0]}");
            return new(project.Name, setup, round, name, number, result.Seconds, result.Cpu, result.Pss);
        }
    }
}
