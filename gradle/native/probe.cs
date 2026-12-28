#!/usr/bin/env dotnet
// Из чего состоит разница холодной и тёплой сборки, и что могут остальные дешёвые средства. Условия те же, что у measure.cs, он должен пройти раньше.
//
//   mise run gradle:native:probe -- split     счётчики HotSpot холодного демона рядом с тёплым повтором той же работы
//   mise run gradle:native:probe -- rivals    берут ли динамический CDS-архив и CRaC демон Gradle, с дословным ответом JVM
#:include lib/Runner.cs
#:include ../../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:native:probe -- split|rivals [--runs 3]", ["--runs"]);
    var runs = int.Parse(options["--runs"] ?? "3", CultureInfo.InvariantCulture);
    var step = options.Rest.FirstOrDefault();
    Runner.PrepareHome(Runner.UserHome);
    using var box = new Box();
    var target = Host.At($"gradle/native/results/probe.{step}.tsv");
    Project[] projects = [.. (step == "split" ? new[] { "empty", "java", "service" } : ["empty"]).Select(name => Project.All()[name])];
    var rows = step switch
    {
        "split" => Probe.Split(box, projects, runs),
        "rivals" => Probe.Rivals(box, projects[0]),
        _ => throw new Refusal("нужен шаг: split или rivals"),
    };
    File.WriteAllLines(target, rows.Select(r =>
    {
        Console.WriteLine(r);
        return r;
    }));
    Provenance.Write([target], $"mise run gradle:native:probe -- {step} --runs {runs}", projects.Select(p => (p.Name, p.Source)),
        [("gradle", Pins.GradleVersion), ("jdk", (string)Pins.All["jdks"]!["25"]!), ("crac_jdk", Probe.CracUrl), ("runs", $"{runs}")],
        ["gradle/native/probe.cs", "gradle/native/lib", "gradle/native/pins.json", "gradle/native/projects.json", "gradle/native/samples", "kotlin/subjects.json"]);
});

internal static class Probe
{
    public const string CracUrl = "https://cdn.azul.com/zulu/bin/zulu25.38.203-ca-crac-jdk25.0.5.1.1-linux_x64.tar.gz";
    private const string CracSum = "0ba3798577c1de5a54853174bfb48846c0b2f1679c06a91c6ed144085e69bb44";

    public static IEnumerable<string> Split(Box box, Project[] projects, int runs)
    {
        yield return "project\tround\tsetup\tcold_s\twarm_s\tvm_start_s\tclass_loading_s\tclasses\tclasses_from_cache\tcompile_s\tcompiled_methods";
        foreach (var project in projects)
            foreach (var setup in Setup.All.Where(s => s.Name is "stock" or "aot25"))
            {
                var runner = new Runner(box, project, setup);
                runner.Train();
                project.Prepare(1);
                var number = 7000;
                Row Once(int round)
                {
                    if (project.File is null)
                        return runner.Run("split", round, [1], ["help"], ["--no-configuration-cache"]);
                    project.Edit(1, ++number);
                    return runner.Run("split", round, [1]);
                }
                // Первая правка после чистой сборки компилирует больше обычного: она не входит в замер.
                Once(0);
                Once(0);
                for (var round = 1; round <= runs; round++)
                {
                    Box.Kill();
                    var cold = Once(round);
                    var pid = Box.Pids().Single(p => File.ReadAllText($"/proc/{p}/cmdline").Contains("GradleDaemon", StringComparison.Ordinal));
                    var counters = Host.Output(Path.Combine(Pins.Jdk(setup.Jdk), "bin", "jcmd"), $"{pid}", "PerfCounter.print").Split('\n')
                        .Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1].Trim());
                    double Of(string name) => double.Parse(counters[name], CultureInfo.InvariantCulture);
                    // Только собственное время каждой стадии, без вложенных: загрузка, проверка и связывание. Инициализация классов — уже код.
                    var classes = (Of("sun.cls.sysClassLoadTime") + Of("sun.cls.appClassLoadTime.self") + Of("sun.cls.defineAppClassTime.self") + Of("sun.cls.classVerifyTime.self") + Of("sun.cls.classLinkedTime.self"))
                        / Of("sun.os.hrt.frequency");
                    for (var i = 0; i < 4; i++)
                        Once(round);
                    var warm = Once(round);
                    yield return string.Join('\t', new object[]
                    {
                        project.Name, round, setup.Name, cold.Seconds, warm.Seconds, (Of("sun.rt.createVmEndTime") - Of("sun.rt.createVmBeginTime")) / 1000, classes,
                        Of("java.cls.loadedClasses") + Of("java.cls.sharedLoadedClasses"), Of("java.cls.sharedLoadedClasses"), Of("java.ci.totalTime") / Of("sun.os.hrt.frequency"), Of("sun.ci.totalCompiles"),
                    }.Select(c => c is double d ? d.ToString("0.###", CultureInfo.InvariantCulture) : $"{c}"));
                }
            }
    }

    public static IEnumerable<string> Rivals(Box box, Project project)
    {
        yield return "rival\tworks\tanswer";
        project.Prepare(1);
        var archive = Path.Combine(Pins.Work, "aot", "probe.jsa");
        File.Delete(archive);
        var stock = new Runner(box, project, Setup.All.Single(s => s.Name == "stock"));
        Command With(string jvm, string java)
        {
            var command = stock.Command(1, ["help"], [$"-Dorg.gradle.jvmargs=-Xmx512m {jvm}"], trace: false);
            return command with { Environment = [.. command.Environment.Where(e => e.Name != "JAVA_HOME"), ("JAVA_HOME", java)] };
        }
        int Daemon() => Box.Pids().Single(p => File.ReadAllText($"/proc/{p}/cmdline").Contains("GradleDaemon", StringComparison.Ordinal));

        // Архив CDS пишется при выходе JVM, её ответ остаётся в журнале демона.
        var answer = box.Run(With($"-XX:ArchiveClassesAtExit={archive}", Pins.Jdk("25")));
        var text = string.Join(' ', answer.Outputs);
        if (answer.Codes[0] == 0)
        {
            var pid = Daemon();
            Host.Run("kill", ["-TERM", $"{pid}"]);
            for (var i = 0; i < 600 && Box.Pids().Length > 0; i++)
                Thread.Sleep(100);
            text = string.Join(' ', File.ReadLines(Directory.EnumerateFiles(Path.Combine(Runner.UserHome, "daemon", Pins.GradleVersion), $"daemon-{pid}.out.log").First()).TakeLast(20));
        }
        yield return $"cds\t{File.Exists(archive)}\t{Tidy(text, "Must enable", "Error occurred", "dumping")}";
        Box.Kill();

        // CRaC: снимок прогретого демона, который ждёт следующую сборку.
        var home = Crac();
        var image = Path.Combine(Pins.Work, "aot", "probe-crac");
        Host.Delete(image);
        box.Run(With($"-XX:CRaCCheckpointTo={image}", home));
        using var jcmd = Process.Start(new ProcessStartInfo(Path.Combine(home, "bin", "jcmd"), [$"{Daemon()}", "JDK.checkpoint"]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        text = jcmd.StandardOutput.ReadToEnd() + jcmd.StandardError.ReadToEnd();
        jcmd.WaitForExit();
        yield return $"crac\t{Directory.Exists(image) && Directory.EnumerateFiles(image).Any()}\t{Tidy(text, "OpenFileException", "OpenSocketException")}";
    }

    /// <summary>Строки ответа, в которых есть одно из слов, без путей этой машины.</summary>
    private static string Tidy(string text, params string[] words)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => words.Any(w => l.Contains(w, StringComparison.OrdinalIgnoreCase)) && !l.StartsWith("Process command line", StringComparison.Ordinal)).Distinct().Take(12);
        return string.Join(" | ", lines).Replace(Pins.Work, "").Replace('\t', ' ');
    }

    private static string Crac()
    {
        var folder = Path.Combine(Pins.Work, "jdk-crac");
        if (!Directory.Exists(folder))
        {
            var archive = Path.Combine(Pins.Work, "dl", Path.GetFileName(CracUrl));
            if (!File.Exists(archive))
                Host.Run("curl", ["-fsSL", "--retry", "3", "-o", archive, CracUrl]);
            using (var stream = File.OpenRead(archive))
                if (Convert.ToHexStringLower(SHA256.HashData(stream)) is var sum && sum != CracSum)
                    throw new Refusal($"{archive}: сумма {sum}, а закреплена {CracSum}");
            Directory.CreateDirectory(folder);
            Host.Run("tar", ["xzf", archive, "-C", folder]);
        }
        return Directory.EnumerateDirectories(folder).Single();
    }
}
