#!/usr/bin/env dotnet
// Чьё время в холодной сборке: наше (Gradle, запуск, компиляторы, зависимости, холодный код) или плагинов и скриптов проекта.
//
//   mise run gradle:native:split                                                  все проекты, сток и образ
//   mise run gradle:native:split -- --project service --setup image --out /tmp/try    проба, паспорт не пишется
//
// Правило. Каждый миг команды делится поровну между самыми глубокими операциями Gradle, которые в этот миг идут. Если такая операция —
// выполнение кода плагина, скрипта или их задачи, миг записан на этого владельца. Разрешение зависимостей, снимки файлов, компиляция
// скриптов и всё остальное, что Gradle делает по просьбе плагина, — наше. Код плагина на холодном Gradle идёт дольше, чем он стоит,
// поэтому «их» время — не больше, чем та же работа занимает у прогретого стокового демона, а излишек — наш.
#:include lib/Runner.cs
#:include lib/Owners.cs
#:include ../../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:native:split -- [--project имя]... [--setup имя]... [--out папка]", ["--project", "--setup", "--out"]);
    T[] Chosen<T>(string option, IEnumerable<T> all, Func<T, string> name) => options.All(option) is { Length: > 0 } names
        ? [.. names.Select(n => all.FirstOrDefault(x => name(x) == n) ?? throw new Refusal($"нет такого: {n}"))] : [.. all];
    var projects = Chosen("--project", Project.All().Values, p => p.Name).Where(p => p.File is not null);
    var setups = Chosen("--setup", Setup.All.Where(s => s.Name is "stock" or "image"), s => s.Name);
    var trial = options["--out"] is not null;
    var target = Directory.CreateDirectory(options["--out"] ?? Host.At("gradle/native/results")).FullName;
    string[] code = ["gradle/native/split.cs", "gradle/native/lib", "gradle/native/pins.json", "gradle/native/projects.json", "gradle/native/samples", "gradle/native/patches", "gradle/native/java", "gradle/native/build", "kotlin/gradle", "kotlin/subjects.json"];
    if (!trial && Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
        throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");
    Runner.PrepareHome(Runner.UserHome);
    using var box = new Box();
    foreach (var project in projects)
    {
        project.Prepare(1);
        Runner.Ready(project);
        var number = 5000;
        // configure: configuration cache не подходит, как после правки скрипта. edit: он загружается, меняется одна строка.
        Dictionary<string, double> Once(Runner runner, string work)
        {
            project.Edit(1, ++number);
            if (work == "configure")
                foreach (var folder in Directory.EnumerateDirectories(project.At(1), "configuration-cache", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).ToArray())
                    Host.Delete(folder);
            var row = runner.Run(work, 1, [1]);
            return Owners.Read($"{project.At(1)}.trace-log.txt", row.Seconds);
        }
        // Мера чужого кода — прогретый стоковый демон, медиана трёх сборок после пяти.
        var stock = new Runner(box, project, Setup.All.Single(s => s.Name == "stock"));
        var hot = new Dictionary<string, Dictionary<string, double>[]>();
        project.Clean(1);
        foreach (var work in new[] { "configure", "edit" })
        {
            for (var i = 0; i < 5; i++)
                Once(stock, work);
            hot[work] = [Once(stock, work), Once(stock, work), Once(stock, work)];
        }
        foreach (var setup in setups)
        {
            var runner = new Runner(box, project, setup);
            List<string> rows = ["project\tsetup\twork\towner\tseconds\ttheirs_s\tours_s"];
            Box.Kill();
            project.Clean(1);
            Once(runner, "configure");
            foreach (var work in new[] { "configure", "edit" })
            {
                Box.Kill();
                foreach (var (owner, seconds) in Once(runner, work).OrderByDescending(o => o.Value))
                {
                    // Сборка без этого владельца в прогретом демоне значит, что повторять его работу было незачем: она вся наша.
                    var theirs = Owners.IsOurs(owner) ? 0 : Math.Min(seconds, hot[work].Select(h => h.GetValueOrDefault(owner)).Order().ElementAt(1));
                    rows.Add(string.Join('\t', new object[] { project.Name, setup.Name, work, owner, seconds, theirs, seconds - theirs }.Select(c => c is double d ? d.ToString("0.000", CultureInfo.InvariantCulture) : $"{c}")));
                }
            }
            var file = Path.Combine(target, $"split.{project.Name}.{setup.Name}.tsv");
            File.WriteAllLines(file, rows);
            foreach (var row in rows.Take(25))
                Console.WriteLine(row);
            if (!trial)
                Provenance.Write([file], $"mise run gradle:native:split -- --project {project.Name}", [(project.Name, project.Source)],
                    [("gradle", Pins.GradleVersion), ("jdk", (string)Pins.All["jdks"]![setup.Jdk]!), ("memory_limit_gb", $"{Box.LimitGb}")], code);
        }
        Box.Kill();
    }
});
