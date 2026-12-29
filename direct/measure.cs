#!/usr/bin/env dotnet
// Сколько идёт сборка от IL до запускаемой программы: штатная публикация NativeAOT и прямой компилятор на одних программах.
//   mise run direct:measure -- [--runs 7] [--subject имя] [--busy]
// Стороны чередуются. Данные с паспортом: direct/results/build.tsv. С --busy мерит и на занятой машине, но не записывает.
#:property PublishAot=false
#:include lib/Direct.cs
#:include ../ilc/lib/Ilc.cs
#:include ../ilc/lib/Sampler.cs
#:include bench/lib/Machine.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run direct:measure -- [--runs 7] [--subject имя] [--busy]", ["--runs", "--subject"], ["--busy"]);
    var runs = int.Parse(options["--runs"] ?? "7", CultureInfo.InvariantCulture);
    var subjects = options["--subject"] is { } name ? [Subject.Find(name)] : Subject.All;
    string[] code = [.. Direct.Code, "ilc/lib", "ilc/subjects"];
    if (!options.Has("--busy"))
    {
        Provenance.Require(code);
        Machine.RequireIdle();
    }
    Direct.Build(dev: false);
    var load = Machine.LoadAverage();
    List<string> rows = ["subject\tside\trun\tpublish_s\tilc_s\tlink_s\tcpu_s\tilc_mb\tbytes"];
    foreach (var subject in subjects)
    {
        var project = Ilc.Prepare(subject);
        Ilc.Restore(project, subject);
        // Первая публикация каждой стороны наполняет кэши диска и разобранных библиотек, она не считается.
        for (var run = 0; run <= (subject.Url is null ? runs : Math.Min(runs, 3)); run++)
        {
            foreach (var side in run % 2 == 0 ? new[] { "stock", "direct" } : ["direct", "stock"])
            {
                var row = $"{subject.Name}\t{side}\t{run}\t{Publish(subject, project, side)}";
                Console.WriteLine(row);
                if (run > 0)
                    rows.Add(row);
            }
        }
    }
    if (options.Has("--busy"))
        return;
    var data = Host.At("direct/results/build.tsv");
    var replaced = subjects.Select(s => s.Name).ToHashSet();
    string[] kept = File.Exists(data) ? [.. File.ReadLines(data).Skip(1).Where(line => !replaced.Contains(line.Split('\t')[0]))] : [];
    File.WriteAllLines(data, [rows[0], .. kept, .. rows.Skip(1)]);
    Provenance.Write([data], $"mise run direct:measure -- --runs {runs}{(options["--subject"] is { } only ? $" --subject {only}" : "")}", subjects.Where(s => s.Url is not null).Select(s => (s.Name, $"{s.Url} {s.Commit}")),
        [("sdk", Direct.Sdk), ("ilc", Direct.Version), ("load", $"{load} в начале, {Machine.LoadAverage()} в конце")], code, append: kept.Length > 0);
    Console.WriteLine(data);
});

static string Publish(Subject subject, string project, string side)
{
    Host.Delete(Path.Combine(project, "bin"));
    Host.Delete(Path.Combine(project, "obj/Release"));
    string[] more = side == "stock" ? [] : [$"-p:AfterMicrosoftNETSdkTargets={Host.At("direct/build/DirectLink.targets")}"];
    var cpu = Cpu();
    Answer answer;
    long memory;
    using (var sampler = new Sampler())
    {
        answer = Probe.Run("dotnet", Ilc.Publish(project, subject, ["-clp:PerformanceSummary", .. more]), project, Ilc.Quiet, 1800);
        sampler.Dispose();
        memory = sampler.Peak("ilc");
    }
    answer.Require();
    double Target(string name) => Regex.Match(answer.Text, $@"(\d+) ms\s+{name}\s") is { Success: true } match ? double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) / 1000 : 0;
    var binary = Path.Combine(project, "bin/Release/net11.0/linux-x64/publish", subject.Assembly);
    return string.Join('\t', Direct.Number(answer.Seconds), Direct.Number(Target("IlcCompile")), Direct.Number(Target("LinkNative")), Direct.Number(Cpu() - cpu), memory, new FileInfo(binary).Length);
}

// Процессорное время завершённых потомков этой программы, секунды. Счётчик ядра идёт по 10 мс.
static double Cpu()
{
    var stat = File.ReadAllText("/proc/self/stat");
    var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
    return (double.Parse(fields[13], CultureInfo.InvariantCulture) + double.Parse(fields[14], CultureInfo.InvariantCulture)) / 100;
}
