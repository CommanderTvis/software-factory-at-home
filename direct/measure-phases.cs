#!/usr/bin/env dotnet
// На что компилятор тратит время: фазы одна за другой, сколько ядер занято в каждой, и чем заняты ядра.
//   mise run direct:measure-phases -- [--runs 7] [--subject имя] [--busy]
// Данные с паспортом: direct/results/phases.tsv (часы и процессорное время фаз) и direct/results/profile.tsv (выборки perf одного запуска).
// С --busy мерит и на занятой машине, но не записывает.
#:property PublishAot=false
#:include lib/Direct.cs
#:include ../ilc/lib/Ilc.cs
#:include bench/lib/Machine.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run direct:measure-phases -- [--runs 7] [--subject имя] [--busy]", ["--runs", "--subject"], ["--busy"]);
    var runs = int.Parse(options["--runs"] ?? "7", CultureInfo.InvariantCulture);
    var subjects = options["--subject"] is { } name ? [Subject.Find(name)] : new[] { Subject.Find("api"), Subject.Find("sourcegit") };
    string[] code = [.. Direct.Code, "ilc/lib", "ilc/subjects"];
    var perf = Samples.Perf;
    if (!options.Has("--busy"))
    {
        Provenance.Require(code);
        Machine.RequireIdle();
    }
    Direct.Build(dev: false);
    var load = Machine.LoadAverage();
    List<string> phases = ["subject\trun\tphase\twall_s\tcpu_s"], profile = ["subject\tkind\tname\tseconds\tshare"];
    foreach (var subject in subjects)
    {
        var project = Ilc.Prepare(subject);
        Ilc.Restore(project, subject);
        Host.Delete(Path.Combine(project, "bin"));
        Host.Delete(Path.Combine(project, "obj/Release"));
        Probe.Run("dotnet", Ilc.Publish(project, subject, $"-p:AfterMicrosoftNETSdkTargets={Host.At("direct/build/DirectLink.targets")}"), project, Ilc.Quiet, 1800).Require();
        // Дальше запускается сам компилятор, с теми же аргументами и переменными, что в публикации. Первый запуск не считается.
        var native = Path.Combine(project, "obj/Release/net11.0/linux-x64/native");
        var response = "@" + Path.Combine(native, subject.Assembly + ".ilc.rsp");
        var times = Path.Combine(native, "phases.txt");
        (string, string?)[] environment = [("SFAH_DIRECT_JIT", "1"), ("ILC_DIRECT_GRAPH", "1"), ("ILC_DIRECT_GC", "1"), ("SFAH_DIRECT_LINK", Path.Combine(native, subject.Assembly + ".direct.args"))];
        for (var run = 0; run <= runs; run++)
        {
            File.Delete(times);
            Probe.Run(Path.Combine(Direct.Tools, "ilc"), [response], project, [.. environment, ("ILC_PHASES", times)]).Require();
            var values = File.ReadLines(times).Select(line => line.Split('\t')).ToDictionary(p => p[0], p => p[1]);
            foreach (var phase in (string[])["start", "scan", "prepare", "compile", "order", "link", "finish"])
            {
                var row = $"{subject.Name}\t{run}\t{phase}\t{values["phase." + phase]}\t{values[$"phase.{phase}.cpu"]}";
                Console.WriteLine(row);
                if (run > 0)
                    phases.Add(row);
            }
        }
        var data = Path.Combine(native, "perf.data");
        Probe.Run(perf, ["record", "-q", "-F", "997", "-e", "cpu-clock", "-g", "--call-graph", "fp", "-o", data, "--", Path.Combine(Direct.Tools, "ilc"), response], project, environment).Require();
        foreach (var row in Samples.Rows(subject.Name, data))
        {
            Console.WriteLine(row);
            profile.Add(row);
        }
        File.Delete(data);
    }
    if (options.Has("--busy"))
        return;
    var command = $"mise run direct:measure-phases -- --runs {runs}{(options["--subject"] is { } only ? $" --subject {only}" : "")}";
    foreach (var (file, rows) in new[] { ("phases", phases), ("profile", profile) })
    {
        var path = Host.At($"direct/results/{file}.tsv");
        File.WriteAllLines(path, rows);
        Provenance.Write([path], command, subjects.Where(s => s.Url is not null).Select(s => (s.Name, $"{s.Url} {s.Commit}")),
            [("sdk", Direct.Sdk), ("ilc", Direct.Version), ("load", $"{load} в начале, {Machine.LoadAverage()} в конце")], code);
        Console.WriteLine(path);
    }
});

/// <summary>Выборки perf: какой части компилятора принадлежит каждая и какие функции самые горячие сами по себе.</summary>
internal static class Samples
{
    private const double Period = 1 / 997.0;

    public static string Perf { get; } = Environment.GetEnvironmentVariable("PERF") is { Length: > 0 } given ? given
        : (Directory.Exists("/usr/lib") ? Directory.GetDirectories("/usr/lib", "linux*tools*").Select(d => Path.Combine(d, "perf")).FirstOrDefault(File.Exists) : null)
        ?? throw new Refusal("нет perf: поставьте linux-tools или назовите программу в переменной PERF");

    // Выборка относится к части, чей кадр ближе всего к вершине стека.
    private static readonly (string Part, Regex Frame)[] s_parts =
    [
        ("memory", new("HeapFeeder|gc_heap|GCHeap")),
        ("code generator", new("Sfah_Direct_")),
        ("RyuJIT, refused methods", new("JitCompileMethod|^Compiler::|libclrjit")),
        ("types and methods for the generator", new("CorInfoImpl")),
        ("reading IL in the scan", new("IL_ILImporter|ILScanner__CompileSingleMethod")),
        ("link", new("DirectLink|ObjectDataInterner|MethodBodyDeduplicator|MetadataWriter")),
        ("dependency graph", new("ParallelDependencyAnalyzer|DependencyAnalysis")),
    ];

    public static IEnumerable<string> Rows(string subject, string data)
    {
        var parts = new Dictionary<string, int>();
        var functions = new Dictionary<string, int>();
        var count = 0;
        // Ошибки perf script не нужны: он предупреждает, что нет символов ядра.
        foreach (var sample in Host.Output("/bin/sh", "-c", $"'{Perf}' script -i '{data}' -F comm,ip,sym 2>/dev/null").Split("\n\n"))
        {
            string[] frames = [.. sample.Trim('\n').Split('\n').Skip(1).Select(line => line.Trim().Split(' ', 2)).Where(p => p.Length == 2).Select(p => p[1])];
            if (frames.Length == 0)
                continue;
            count++;
            functions[Short(frames[0])] = functions.GetValueOrDefault(Short(frames[0])) + 1;
            var part = frames.Select(frame => s_parts.FirstOrDefault(p => p.Frame.IsMatch(frame)).Part).FirstOrDefault(p => p is not null) ?? "other";
            parts[part] = parts.GetValueOrDefault(part) + 1;
        }
        if (count == 0)
            throw new Refusal("perf не собрал ни одной выборки");
        return [.. Table("part", parts, parts.Count), .. Table("function", functions, 15)];

        IEnumerable<string> Table(string kind, Dictionary<string, int> found, int limit) => found.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Take(limit)
            .Select(p => $"{subject}\t{kind}\t{p.Key}\t{Direct.Number(p.Value * Period)}\t{Direct.Number((double)p.Value / count)}");
    }

    // Имя без пространств имён и общих параметров: Optimizer.RemoveDead.
    private static string Short(string symbol)
    {
        var name = Regex.Replace(symbol, "<.*>", "");
        var split = name.LastIndexOf("__", StringComparison.Ordinal);
        return split <= 0 ? name : name[..split].Split('_', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(p => !p.All(char.IsDigit)) + "." + name[(split + 2)..];
    }
}
