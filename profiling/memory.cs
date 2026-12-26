#!/usr/bin/env dotnet
// Повторяет профиль памяти одной компиляции: mise run profile:memory [-- шаг ...]. Без шагов выполняются все, это больше часа.
//
//   capture build profile measure variants chart    Linux, root, cgroup v1 (пик памяти), 16 ГБ памяти, около 25 ГБ диска
//   check                                           сверить docs/memory-profile.md с данными, ничего не измеряя
//
// PROFILE_RUNS — число запусков на вариант. Данные и паспорта кладутся в profiling/results, дампы и трассы остаются в artifacts/profiling.
#:property PublishAot=false
#:property InvariantGlobalization=true
#:include ../scripts/lib/Provenance.cs
#:include lib/Shell.cs
#:include lib/Table.cs
#:include lib/Toolchain.cs
#:include memory/Claims.cs

string work = Toolchain.Work, results = Path.Combine(Toolchain.Repo, "profiling/results"), dumps = Path.Combine(work, "dumps/run"), temporary = Path.Combine(work, "tmp");
string document = Path.Combine(Toolchain.Repo, "docs/memory-profile.md"), drawing = Path.ChangeExtension(document, ".svg");
string[] code = ["roslyn", "profiling/memory.cs", "profiling/lib", "profiling/tool", "profiling/patches", "profiling/capture-csc.cs"];
var runs = Environment.GetEnvironmentVariable("PROFILE_RUNS") ?? "3";
(string Name, string Case)[] subjects = [("roslyn", "Microsoft.CodeAnalysis.CSharp"), ("mudblazor", "MudBlazor")];
string[] small = ["DOTNET_gcServer=0", "DOTNET_gcConcurrent=0", "DOTNET_GCgen0size=0x1000000"];
string[] patches = [.. Directory.GetFiles(Path.Combine(Toolchain.Repo, "profiling/patches"), "0*.patch").Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];
string[] Patches(params int[] numbers) => [.. numbers.Select(n => patches[n - 1])];

return Provenance.Run(() =>
{
    if (args is ["check"])
    {
        Claims.Check(document, results);
        return;
    }
    Dictionary<string, Action> steps = new() { ["capture"] = Capture, ["build"] = Build, ["profile"] = Profile, ["measure"] = Measure, ["variants"] = Variants, ["chart"] = Chart };
    if (args.FirstOrDefault(step => !steps.ContainsKey(step)) is { } unknown)
        throw new Refusal($"нет шага {unknown}, есть {string.Join(", ", steps.Keys)} и check");
    Directory.CreateDirectory(temporary);
    Toolchain.BuildTool();
    foreach (var step in args.Length > 0 ? args : [.. steps.Keys])
        steps[step]();
});

string Case(string name, string project) => Path.Combine(work, "cases", name, project);

void Tool(IEnumerable<string> arguments, params string[] environment) => Shell.Run("dotnet", [Toolchain.Tool, .. arguments], env: environment.Select(pair => (pair.Split('=', 2)[0], pair.Split('=', 2)[1])));

// Отчёт инструмента, который он печатает.
void Report(string file, IEnumerable<string> arguments) => File.WriteAllText(Path.Combine(results, file), Shell.Output("dotnet", [Toolchain.Tool, .. arguments]));

// Паспорт пишется рядом с каждым файлом данных.
void Passport(string step, params string[] files)
{
    foreach (var file in files)
    {
        Provenance.Write([Path.Combine(results, file)], $"PROFILE_RUNS={runs} mise run profile:memory -- {step}",
            [("roslyn", $"https://github.com/dotnet/dotnet@{Toolchain.RoslynCommit}"), .. new[] { "mudblazor", "orchard" }.Select(name => (name, Toolchain.Subject(name) is var (url, commit, _, _) ? $"{url}@{commit}" : ""))],
            [("sdk", Toolchain.Sdk), ("runs", runs)], code);
    }
}

void Capture()
{
    Toolchain.PrepareRoslyn();
    foreach (var name in new[] { "roslyn", "mudblazor", "orchard" })
    {
        var capture = Path.Combine(work, "capture", name);
        if (name == "roslyn")
        {
            // PDB и ссылочная сборка включены, как в обычном проекте. Промежуточные файлы отдельно от основной сборки.
            Toolchain.BuildAndCapture(capture, Path.Combine(Toolchain.RoslynSource, "src/roslyn/src/Compilers/CSharp/Portable"), "Microsoft.CodeAnalysis.CSharp.csproj", capture + ".log",
                ["-m:1", "-noAutoResponse", .. Toolchain.RoslynProperties, $"-p:CompilerObj={work}/obj/roslyn", "-p:DebugType=portable", "-p:ProduceReferenceAssembly=true", "-o", $"{work}/out/roslyn-build"]);
        }
        else
        {
            var (url, commit, project, options) = Toolchain.Subject(name);
            var folder = Path.Combine(work, "subjects", name);
            Toolchain.Checkout(folder, url, commit);
            Toolchain.BuildAndCapture(capture, folder, project, capture + ".log", ["-m:3", .. options]);
        }
        Tool(["prepare", capture, Path.Combine(work, "cases", name), Path.Combine(work, "out", name)]);
    }
}

void Build()
{
    Toolchain.BuildVariant("stock");
    Toolchain.BuildVariant("patched", Patches(1, 2, 3, 4, 5, 6));
    Toolchain.BuildVariant("trace-stock", "trace.patch");
    Toolchain.BuildVariant("trace-patched", ["trace.patch", .. Patches(1, 2, 3, 4, 5, 6)]);
}

// Куда уходит память: ход по фазам, живое на границах, куча после тел методов, нечитанное и места выделения.
void Profile()
{
    Shell.Run("sysctl", ["-qw", "vm.max_map_count=1000000"]);
    foreach (var (name, project) in subjects)
    {
        foreach (var variant in new[] { "stock", "patched" })
        {
            var label = Path.Combine(results, $"{name}-{variant}");
            string[] compile = ["compile", "--roslyn", $"{work}/roslyn/trace-{variant}", Case(name, project)];
            Tool([.. compile, "--timeline", $"{label}-timeline.tsv", "--interval", "50"], "DOTNET_gcServer=1");
            Tool([.. compile, "--live", $"{label}-live.tsv"]);
            Shell.Delete(dumps);
            Tool([.. compile, "--touch", "methods", "--touch-out", $"{temporary}/touched", "--dump-dir", dumps],
                "DOTNET_gcServer=0", "DOTNET_gcConcurrent=0", "DOTNET_GCgen0size=0x100000000", $"LD_PRELOAD={work}/tool/libtouch.so");
            Report($"{name}-{variant}-heap-methods.txt", ["heap", $"{dumps}/methods.dmp", "--touched", $"{temporary}/touched", "--top", "25"]);
            Passport("profile", $"{name}-{variant}-timeline.tsv", $"{name}-{variant}-timeline.steps.tsv", $"{name}-{variant}-live.tsv", $"{name}-{variant}-heap-methods.txt");
        }
    }
    Shell.Delete(dumps);
    var roslyn = Case(subjects[0].Name, subjects[0].Case);
    // Три раза подряд в одном процессе: что даёт прогретый процесс без всякого кэша, и что в нём остаётся.
    Tool(["compile", "--roslyn", $"{work}/roslyn/trace-stock", "--timeline", $"{results}/roslyn-stock-repeat-timeline.tsv", "--interval", "50", "--dump", "end", "--dump-dir", dumps, roslyn, roslyn, roslyn]);
    Report("roslyn-stock-heap-end.txt", ["heap", $"{dumps}/end.dmp", "--top", "25"]);
    Shell.Delete(dumps);
    // Решение целиком в одном процессе: что остаётся после работы и сколько из этого возвращается ОС.
    Tool(["compile", "--roslyn", $"{work}/roslyn/stock", "--parallel", "4", "--live", $"{results}/orchard-stock-end-live.tsv", .. Directory.GetDirectories($"{work}/cases/orchard").Order(StringComparer.Ordinal)], "DOTNET_gcServer=1");
    Tool(["compile", "--roslyn", $"{work}/roslyn/trace-stock", roslyn, "--no-gc", "4000", "--dump-inside", "docs+usings=0", "--dump-dir", dumps],
        "DOTNET_gcServer=0", "DOTNET_gcConcurrent=0", "DOTNET_EnableEventPipe=1", $"DOTNET_EventPipeOutputPath={temporary}/run.nettrace", "DOTNET_EventPipeOutputStreaming=1", "DOTNET_EventPipeConfig=Microsoft-Windows-DotNETRuntime:0x19:5");
    Report("roslyn-stock-allocations.txt", ["alloc", $"{temporary}/run.nettrace", "--dump", $"{dumps}/docs-usings-0.dmp", "--top", "25"]);
    Shell.Delete(dumps);
    foreach (var trace in Directory.GetFiles(temporary, "run.nettrace*"))
        File.Delete(trace);
    Passport("profile", "roslyn-stock-repeat-timeline.tsv", "roslyn-stock-repeat-timeline.steps.tsv", "roslyn-stock-heap-end.txt", "orchard-stock-end-live.tsv", "roslyn-stock-allocations.txt");
}

// Пик и время обычного csc. Каждый запуск сверяет суммы файлов с первым, стоковым.
void Once(string label, string name, string file, string variant, string count, string[] environment, params string[] extra)
{
    var settings = environment.SelectMany(pair => new[] { "--env", pair });
    string[] measure = ["measure", "--label", label, "--runs", count, "--out", Path.Combine(results, file), "--sums", $"{temporary}/run-{name}.sums", "--roslyn", $"{work}/roslyn/{variant}", .. settings, .. extra];
    // Генератор ArgumentsFromInterceptor в OrchardCore называет классы случайными GUID.
    Tool(name == "orchard"
        ? [.. measure, "--check", $"{work}/out/orchard", "--server", $"{work}/cases/orchard", "--parallel", "4",
           "--random", "OrchardCore.Navigation", "--random", "OrchardCore.Navigation.Core", "--random", "OrchardCore.Taxonomies"]
        : [.. measure, "--check", $"{work}/out/{name}/{subjects.First(s => s.Name == name).Case}", "--case", Case(name, subjects.First(s => s.Name == name).Case)]);
}

void Fresh(params string[] files)
{
    foreach (var file in files)
        File.Delete(Path.Combine(results, file));
    foreach (var sums in Directory.GetFiles(temporary, "run-*.sums"))
        File.Delete(sums);
}

void Measure()
{
    Fresh("peak.tsv");
    foreach (var name in new[] { "roslyn", "mudblazor", "orchard" })
    {
        foreach (var variant in new[] { "stock", "patched" })
        {
            Once($"{name} {variant}", name, "peak.tsv", variant, runs, []);
            Once($"{name} {variant}, малое поколение 0", name, "peak.tsv", variant, runs, small);
        }
    }
    Once("orchard stock", "orchard", "../../artifacts/profiling/tmp/idle.tsv", "stock", "1", [], "--idle", "45", "--idle-log", Path.Combine(results, "orchard-stock-idle.txt"));
    Passport("measure", "peak.tsv", "orchard-stock-idle.txt");
}

// Вклад каждого патча и настроек сборщика мусора, затем чередование вариантов: оно показывает, что даёт сама машина.
void Variants()
{
    var builds = new Dictionary<string, int[]>
    {
        ["p1"] = [1], ["p12"] = [1, 2], ["p3"] = [3], ["p4"] = [4], ["p5"] = [5], ["p6"] = [6], ["p7"] = [7],
        ["p123"] = [1, 2, 3], ["p124"] = [1, 2, 4], ["p125"] = [1, 2, 5], ["p12345"] = [1, 2, 3, 4, 5], ["all8"] = [1, 2, 3, 4, 5, 6, 8],
    };
    foreach (var (name, numbers) in builds)
        Toolchain.BuildVariant(name, Patches(numbers));
    Fresh("roslyn-gc-stock.tsv", "roslyn-patches.tsv", "mudblazor-patches.tsv", "mudblazor-interleaved.tsv", "orchard-interleaved.tsv");
    string[] workstation = ["DOTNET_gcServer=0"], single = ["DOTNET_gcServer=0", "DOTNET_gcConcurrent=0"], server = ["DOTNET_gcServer=1"];
    string[] Processors(int count) => [$"DOTNET_PROCESSOR_COUNT={count}"];

    foreach (var (label, environment) in new (string, string[])[] { ("server", server), ("wks", workstation), ("wks-nonconc", single), ("server-conserve5", [.. server, "DOTNET_GCConserveMemory=5"]),
        ("wks-nonconc-conserve7", [.. single, "DOTNET_GCConserveMemory=7"]), ("server-2heaps", [.. server, "DOTNET_GCHeapCount=2"]), ("server-1heap", [.. server, "DOTNET_GCHeapCount=1"]),
        ("server-nodatas", [.. server, "DOTNET_GCDynamicAdaptationMode=0"]), ("wks-nonconc-gen0-16m", small), ("wks-nonconc-gen0-64m", [.. single, "DOTNET_GCgen0size=0x4000000"]) })
        Once(label, "roslyn", "roslyn-gc-stock.tsv", "stock", runs, environment);

    foreach (var name in new[] { "p1", "p12", "p3", "p4", "p5", "p7" })
        Once(name, "roslyn", "roslyn-patches.tsv", name, runs, []);
    Once("all", "roslyn", "roslyn-patches.tsv", "patched", runs, []);
    foreach (var name in new[] { "p12", "p123", "p124", "p125" })
        Once($"{name}-5", "roslyn", "roslyn-patches.tsv", name, "5", []);
    foreach (var (label, variant, environment) in new (string, string, string[])[] { ("all-wks", "patched", workstation), ("all-wks-nonconc-gen0-16m", "patched", small), ("all-wks-nonconc", "patched", single),
        ("all-server-conserve5", "patched", [.. server, "DOTNET_GCConserveMemory=5"]), ("stock-cpu1", "stock", Processors(1)), ("all-cpu1", "patched", Processors(1)), ("stock-cpu2", "stock", Processors(2)), ("all-cpu2", "patched", Processors(2)) })
        Once(label, "roslyn", "roslyn-patches.tsv", variant, runs, environment);

    foreach (var (label, variant, environment) in new (string, string, string[])[] { ("stock", "stock", []), ("p6", "p6", []), ("p3", "p3", []), ("p5", "p5", []), ("p7", "p7", []), ("all", "patched", []), ("all8", "all8", []),
        ("all-wks-nonconc-gen0-16m", "patched", small), ("all8-wks-nonconc-gen0-16m", "all8", small), ("stock-wks-nonconc-gen0-16m", "stock", small) })
        Once(label, "mudblazor", "mudblazor-patches.tsv", variant, runs, environment);

    for (var round = 0; round < 4; round++)
    {
        foreach (var variant in new[] { "stock", "patched", "p12345" })
            Once(variant, "mudblazor", "mudblazor-interleaved.tsv", variant, "1", []);
    }
    for (var round = 0; round < 3; round++)
    {
        foreach (var variant in new[] { "stock", "patched" })
            Once(variant, "orchard", "orchard-interleaved.tsv", variant, "1", []);
    }
    Passport("variants", "roslyn-gc-stock.tsv", "roslyn-patches.tsv", "mudblazor-patches.tsv", "mudblazor-interleaved.tsv", "orchard-interleaved.tsv");
}

void Chart() => Tool(["chart", drawing,
    "Stock compiler: Microsoft.CodeAnalysis.CSharp", $"{results}/roslyn-stock-timeline.tsv", $"{results}/roslyn-stock-live.tsv",
    "With patches 01–06", $"{results}/roslyn-patched-timeline.tsv", $"{results}/roslyn-patched-live.tsv"]);
