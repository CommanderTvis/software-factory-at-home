#!/usr/bin/env dotnet
// Доказывает, что патчи из roslyn/patches не меняют поведение компилятора: README.md.
//
//   mise run compat                      всё: часы работы, прерванный запуск продолжается
//   mise run compat -- --runs 60         пробный прогон: столько сравнений на SDK, compat/results не меняется
//   mise run compat -- replay ПАПКА      повторить сохранённое расхождение на каждом варианте
#:property NoWarn=$(NoWarn);CS2002
#:include ../scripts/lib/Build.cs
#:include ../scripts/lib/Probe.cs
#:include ../scripts/lib/Options.cs
#:include src/Rows.cs
#:include src/Part.cs
#:include src/Variants.cs
#:include src/Projects.cs
#:include src/CscCommand.cs
#:include src/Compiler.cs
#:include src/Mutator.cs
#:include src/Differ.cs
#:include src/PublicApi.cs
#:include src/Depth.cs
#:include src/Perf.cs
#:include src/Suites.cs
#:include src/Replay.cs
using System.Globalization;
using System.Runtime.InteropServices;

const int Runs = 1600;

return Host.Script(() =>
{
    // .NET 10 по SIGTERM завершает процесс сразу, а запущенные серверы компиляции должны закрыться вместе с ним.
    using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => Environment.Exit(143));
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, _ => Environment.Exit(130));
    if (args is ["replay", var kept])
    {
        Replay.Run(kept);
        return;
    }
    var runs = int.Parse(new Options(args, "mise run compat -- [--runs 1600] или replay ПАПКА", ["--runs"])["--runs"] ?? $"{Runs}", CultureInfo.InvariantCulture);
    var versions = Build.Versions();
    string[] sdks = [.. versions.Select(v => v.Version)];
    string[] compiler = ["compat/src/Compiler.cs", "compat/src/CscCommand.cs", "compat/src/Projects.cs", "compat/projects.txt", "compat/capture.targets", "compat/analyzers"];
    string[] differ = [.. compiler, "compat/src/Differ.cs", "compat/src/Mutator.cs"];
    var api = new Part("api", PublicApi.Header, "compat/src/PublicApi.cs");
    var depth = new Part("depth", Depth.Header, "compat/src/Depth.cs");
    var diff = new Part("diff", Differ.Header, differ) { Runs = runs };
    var perf = new Part("perf", Perf.Header, [.. compiler, "compat/src/Perf.cs"]);
    var planted = new Part("planted", "sdk\tbug\truns\tproject\tcommand\tedit\tdetail\tok", differ) { Runs = runs };
    var suites = new Part("suites", Suites.Header, "compat/src/Suites.cs", "compat/suites.proj");

    var failed = new List<string>();
    // Отказ одной части не мешает остальным: каждая говорит о своём.
    void Step(Action step)
    {
        try
        {
            step();
        }
        catch (Refusal refusal)
        {
            Console.Error.WriteLine(refusal.Message);
            failed.Add(refusal.Message);
        }
    }

    Variants.Prepare(sdks);
    foreach (var (sdk, commit) in versions)
    {
        Step(() => api.Run(sdk, rows => PublicApi.Compare(sdk, rows)));
        Step(() => depth.Run(sdk, rows => Depth.Compare(sdk, rows)));
        // Проекты и исходники с тестами вместе на диск не помещаются.
        Step(() => suites.Run(sdk, rows => Suites.Run(sdk, commit, suites.FileOf(sdk) + ".reports", rows)));
        if (suites.IsDone(sdk))
            Host.Delete(Work.At("src", sdk));
        Part[] onProjects = [diff, planted, perf];
        if (!onProjects.All(part => part.IsDone(sdk)))
            Projects.Prepare(sdk);
        Step(() => diff.Run(sdk, rows => new Differ(sdk, ["patched", "traced"]).Run(runs, diff.Known(sdk), rows)));
        Step(() => planted.Run(sdk, rows =>
        {
            foreach (var bug in Variants.Planted.Except(planted.Known(sdk).Select(row => row["bug"])))
                new Differ(sdk, [bug]).Find(runs, rows);
        }));
        Step(() => perf.Run(sdk, rows => Perf.Measure(sdk, perf.Known(sdk), rows)));
        // Пока есть что разбирать, проекты остаются.
        if (failed.Count == 0 && runs == Runs)
            Projects.Delete(sdk);
    }
    if (failed.Count > 0)
        throw new Refusal($"не прошло:\n{string.Join('\n', failed)}");
    if (runs != Runs)
        return;
    foreach (var part in new[] { api, depth, suites })
        part.Save(sdks, versions.Select(v => ($"dotnet {v.Version}", $"https://github.com/dotnet/dotnet@{v.Commit}")));
    foreach (var part in new[] { diff, planted, perf })
        part.Save(sdks, Projects.Sources(), ("runs", $"{runs}"));
    Console.WriteLine("готово, документ строит mise run compat:report");
});
