#!/usr/bin/env dotnet
// Проверка долгой жизни одного демона: не меньше 50 сборок подряд в одном процессе с правками кода и повторной конфигурацией.
//
//   mise run gradle:native:soak -- --project boot --builds 60 --setup image
//   mise run gradle:native:soak -- --project java --builds 50 --setup image --out /tmp/soak
//
// Если демон умер, перезапустился или утекает память, проверка падает.
#:include lib/Runner.cs
#:include ../../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:native:soak -- [--project boot] [--setup image|stock] [--builds 60] [--reconfigure 5] [--out папка]", ["--project", "--setup", "--builds", "--reconfigure", "--out"]);
    var projectName = options["--project"] ?? "boot";
    var setupName = options["--setup"] ?? "image";
    var builds = int.Parse(options["--builds"] ?? "60", CultureInfo.InvariantCulture);
    var reconfigureEvery = int.Parse(options["--reconfigure"] ?? "5", CultureInfo.InvariantCulture);
    if (builds < 50 && options["--out"] is null)
        throw new Refusal($"для официального прогона нужно не меньше 50 сборок, задано {builds}");
    var trial = options["--out"] is not null;
    var target = Directory.CreateDirectory(options["--out"] ?? Host.At("gradle/native/results")).FullName;
    var project = Project.All().GetValueOrDefault(projectName) ?? throw new Refusal($"нет такого проекта: {projectName}");
    if (project.File is null)
        throw new Refusal($"{projectName}: нужен проект с исходниками для правок");
    var setup = Setup.All.FirstOrDefault(s => s.Name == setupName) ?? throw new Refusal($"нет такого способа: {setupName}");
    string[] code = ["gradle/native/soak.cs", "gradle/native/lib", "gradle/native/pins.json", "gradle/native/projects.json", "gradle/native/patches", "gradle/native/java", "gradle/native/build", "kotlin/gradle", "kotlin/subjects.json"];
    if (!trial && Host.Output("git", ["-C", Host.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
        throw new Refusal($"прогон на незакоммиченном коде не повторить:\n{changed}");

    Runner.PrepareHome(Runner.UserHome);
    project.Prepare(1);
    Runner.Ready(project);
    using var box = new Box();
    Box.Kill();
    project.Clean(1);

    var runner = new Runner(box, project, setup);
    var file = Path.Combine(target, $"soak.{project.Name}.{setup.Name}.tsv");
    var header = "project\tsetup\tbuild\tkind\tpid\tseconds\tdaemon_pss_mb\ttotal_pss_mb\tmappings";
    File.WriteAllText(file, header + "\n");

    int? daemonPid = null;
    var pssHistory = new List<double>();
    var mapHistory = new List<int>();

    for (var i = 1; i <= builds; i++)
    {
        var reconfigure = i == 1 || (reconfigureEvery > 0 && i % reconfigureEvery == 0);
        var kind = i == 1 ? "cold" : reconfigure ? "reconfigure" : "edit";
        if (reconfigure && i > 1)
            Host.Delete(Path.Combine(project.At(1), ".gradle", "configuration-cache"));
        project.Edit(1, i);
        // Без трассировки операций, чтобы сам замер не накапливал лишние файлы на диске за 60 сборок.
        var command = runner.Command(1, project.Tasks, [], trace: false);
        var result = box.Run(command);
        if (result.Codes[0] != 0)
            throw new Refusal($"{project.Name} {setup.Name} build {i} ({kind}): код {result.Codes[0]}\n{string.Join('\n', result.Outputs[0].Split('\n').TakeLast(30))}");

        var daemons = LiveDaemons();
        if (daemons.Length != 1)
            throw new Refusal($"после сборки {i} ожидался ровно 1 демон, найдено {daemons.Length}: [{string.Join(", ", daemons)}]");
        var pid = daemons[0];
        if (daemonPid is null)
            daemonPid = pid;
        else if (pid != daemonPid)
            throw new Refusal($"демон сменил PID на сборке {i}: был {daemonPid}, стал {pid} (упал или перезапустился)");

        var daemonPss = ReadPssMb(pid);
        var totalPss = Box.Pss();
        var mappings = ReadMappings(pid);
        pssHistory.Add(daemonPss);
        mapHistory.Add(mappings);

        var line = string.Join('\t',
            project.Name,
            setup.Name,
            i,
            kind,
            pid,
            result.Seconds.ToString("0.000", CultureInfo.InvariantCulture),
            daemonPss.ToString("0.0", CultureInfo.InvariantCulture),
            totalPss.ToString("0.0", CultureInfo.InvariantCulture),
            mappings);
        File.AppendAllText(file, line + "\n");
        Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {line}");
    }

    Box.Kill();
    project.Clean(1);

    if (!trial)
        Provenance.Write([file], $"mise run gradle:native:soak -- --project {project.Name} --setup {setup.Name} --builds {builds} --reconfigure {reconfigureEvery}",
            [(project.Name, project.Source)],
            [("gradle", Pins.GradleVersion), ("jdk", (string)Pins.All["jdks"]![setup.Jdk]!), ("builds", $"{builds}"), ("reconfigure_every", $"{reconfigureEvery}")],
            code);

    var earlyPss = Median(pssHistory.Skip(Math.Min(10, builds / 4)).Take(10));
    var latePss = Median(pssHistory.TakeLast(10));
    var maxMappings = mapHistory.Max();
    Console.WriteLine($"Итого: {builds} сборок в одном демоне (PID {daemonPid}), PSS рано {earlyPss:0} МБ -> поздно {latePss:0} МБ, пик {pssHistory.Max():0} МБ, max mappings {maxMappings}");
    if (maxMappings > 30000)
        throw new Refusal($"слишком много отображений памяти в демоне: {maxMappings}");
    if (builds >= 50 && latePss > earlyPss * 1.6 + 100)
        throw new Refusal($"память демона продолжает расти: рано {earlyPss:0} МБ, поздно {latePss:0} МБ");
});

static int[] LiveDaemons() => [.. Box.Pids().Where(pid =>
{
    try
    {
        return File.ReadAllText($"/proc/{pid}/cmdline").Contains("GradleDaemon", StringComparison.Ordinal);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
        return false;
    }
})];

static double ReadPssMb(int pid)
{
    try
    {
        foreach (var line in File.ReadLines($"/proc/{pid}/smaps_rollup"))
            if (line.StartsWith("Pss:", StringComparison.Ordinal))
                return long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024.0;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
    }
    return 0;
}

static int ReadMappings(int pid)
{
    try
    {
        return File.ReadLines($"/proc/{pid}/maps").Count();
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
        return 0;
    }
}

static double Median(IEnumerable<double> values)
{
    double[] sorted = [.. values.Order()];
    return sorted.Length == 0 ? 0 : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
}
