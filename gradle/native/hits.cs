#!/usr/bin/env dotnet
// Полное попадание в кэш: ни код, ни зависимости не менялись с прошлой сборки на этой машине. Предел — 5 с на всю команду.
//
//   mise run gradle:native:hits                                                      все проекты, сток и образ
//   mise run gradle:native:hits -- --project service --setup image --runs 1 --out /tmp/try    проба, паспорт не пишется
//
// Собирается assemble с --build-cache и configuration cache. Три случая, каждый при живом демоне и после перезапуска машины (-cold):
//   same      тот же worktree, ничего не менялось
//   deleted   результаты сборки удалены
//   worktree  другой worktree на другом коммите с тем же содержимым, в нём ещё не собирали
// Условия как у measure.cs: Linux x64 с cgroup v1, root, 16 ГБ, сеть при первом запуске.
#:include lib/Runner.cs
#:include ../../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:native:hits -- [--project имя]... [--setup имя]... [--runs 3] [--out папка]", ["--project", "--setup", "--runs", "--out"]);
    T[] Chosen<T>(string option, IEnumerable<T> all, Func<T, string> name) => options.All(option) is { Length: > 0 } names
        ? [.. names.Select(n => all.FirstOrDefault(x => name(x) == n) ?? throw new Refusal($"нет такого: {n}"))] : [.. all];
    var projects = Chosen("--project", Project.All().Values, p => p.Name).Where(p => p.File is not null);
    var setups = Chosen("--setup", Setup.All.Where(s => s.Name is "stock" or "image"), s => s.Name);
    var runs = int.Parse(options["--runs"] ?? "3", CultureInfo.InvariantCulture);
    var trial = options["--out"] is not null;
    var target = Directory.CreateDirectory(options["--out"] ?? Host.At("gradle/native/results")).FullName;
    string[] code = ["gradle/native/hits.cs", "gradle/native/lib", "gradle/native/pins.json", "gradle/native/projects.json", "gradle/native/samples", "gradle/native/patches", "gradle/native/java", "gradle/native/build", "kotlin/gradle", "kotlin/subjects.json"];
    if (!trial && Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
        throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");
    Runner.PrepareHome(Runner.UserHome);
    using var box = new Box();
    foreach (var project in projects)
    {
        project.Prepare(2);
        project.OtherBranch(2);
        var ready = Path.Combine(Pins.Work, "projects", $"{project.Name}.assemble.ready");
        if (!File.Exists(ready))
        {
            Runner.Download(project, project.Assemble);
            File.WriteAllText(ready, "");
        }
        string FileOf(Setup setup) => Path.Combine(target, $"hits.{project.Name}.{setup.Name}.tsv");
        var runners = setups.Select(s => new Runner(box, project, s)).ToArray();
        foreach (var setup in setups)
            File.WriteAllText(FileOf(setup), Row.Header + "\n");
        for (var round = 1; round <= runs; round++)
            foreach (var runner in runners)
                foreach (var row in Round(runner, project, round))
                {
                    File.AppendAllText(FileOf(runner.Setup), row + "\n");
                    Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {row}");
                }
        Box.Kill();
        if (!trial)
            foreach (var setup in setups)
                Provenance.Write([FileOf(setup)], $"mise run gradle:native:hits -- --project {project.Name} --runs {runs}", [(project.Name, project.Source)],
                    [("gradle", Pins.GradleVersion), ("jdk", (string)Pins.All["jdks"]![setup.Jdk]!), ("runs", $"{runs}"), ("memory_limit_gb", $"{Box.LimitGb}")], code);
    }
});

static IEnumerable<Row> Round(Runner runner, Project project, int round)
{
    Row Build(string name, int worktree) => runner.Run(name, round, [worktree], project.Assemble, ["--build-cache"]);
    Box.Kill();
    project.Clean(1);
    // Прошлая сборка на этой машине. Вторая нужна, чтобы configuration cache был записан при готовом состоянии проекта.
    Build("before", 1);
    Build("before", 1);
    foreach (var cold in new[] { false, true })
    {
        var end = cold ? "-cold" : "";
        void Restart()
        {
            if (cold)
                Box.Kill();
        }
        Restart();
        yield return Build("same" + end, 1);
        project.DeleteOutputs(1);
        Restart();
        yield return Build("deleted" + end, 1);
        project.Clean(2);
        Restart();
        yield return Build("worktree" + end, 2);
    }
}
