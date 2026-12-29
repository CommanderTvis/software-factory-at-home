#!/usr/bin/env dotnet
// Большая программа, 135 проектов: время ILC и компоновки после правок для macOS и сверка с чистой сборкой. На Mac работает так же, как на Linux.
//   mise run ilc:mac-large                 все правки: время, сверка с чистой сборкой и с объектными файлами, запуск
//   mise run ilc:mac-large -- --edit имя   одна правка
//   mise run ilc:mac-large -- --measure    только время: каждая правка --runs раз, пишет ilc/results/mac-large-times.tsv
//   mise run ilc:mac-large -- --create     только создать программу
#:property ConcurrentGarbageCollection=false
#:property TieredPGO=false
#:include lib/Ilc.cs
#:include warm/Edits.cs
#:include objects/Separate.cs
#:include mac/Cross.cs
#:include mac/Large.cs
#:include mac/Image.cs
#:include ../scripts/lib/Options.cs

using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run ilc:mac-large -- [--edit имя] [--measure [--runs 5]] [--save] [--create]", ["--edit", "--runs"], ["--measure", "--save", "--create"]);
    Ilc.Build();
    if (OperatingSystem.IsMacOS())
        Separate.Props = Host.At("ilc/mac/Separate.props");
    else
        MacTarget.Use();
    var project = Large.Create("large-mac");
    if (options.Has("--create"))
        return;
    var cache = Host.At("artifacts/ilc/mac-cache");
    var edits = Large.Edits.Where(edit => options["--edit"] is not { } only || edit.Name == only).ToArray();
    List<string> rows = [], wrong = [];
    Dictionary<string, string> originals = [];
    Separate.ForgetOwn(cache);
    var first = Separate.Publish(project, Large.Subject, cache);
    Tell("first", first);
    if (first.Fallback.Length > 0)
        throw new Refusal($"собрана целиком: {first.Fallback}");

    if (options.Has("--measure"))
    {
        rows.Add("edit\trun\tilc_ms\tlink_ms\tcompiled\tphase\tphase_ms\tprogram_mb");
        var runs = int.Parse(options["--runs"] ?? "5", CultureInfo.InvariantCulture);
        foreach (var edit in edits.Where(edit => edit.From.Length > 0))
        {
            // Число в правке делает каждую сборку новой, иначе она нашлась бы в кеше.
            for (var run = 1; run <= runs; run++)
            {
                edit.Apply(project, originals);
                Number(Path.GetFullPath(Path.Combine(project, edit.File)), run);
                var built = Separate.Publish(project, Large.Subject, cache);
                Tell($"{edit.Name} {run}", built);
                foreach (var line in built.Log.Where(line => line.EndsWith(" ms", StringComparison.Ordinal)))
                    rows.Add(string.Create(CultureInfo.InvariantCulture, $"{edit.Name}\t{run}\t{built.Ilc * 1000:0}\t{built.Link * 1000:0}\t{built.Compiled.Length}\t{line[..line[..^3].LastIndexOf(' ')]}\t{line[..^3].Split(' ')[^1]}\t{new FileInfo(built.Program).Length >> 20}"));
            }
        }
        if (options.Has("--save"))
            Save("mac-large-times", rows, options["--runs"] is { } chosen ? $"--measure --runs {chosen} --save" : "--measure --save");
        return;
    }

    rows.Add("subject\tedit\tsame\tcorrect\tbehaves\tcompiled\tfallback\trelocations\tmethods");
    string map = Host.At("artifacts/ilc/mac.map"), copies = Host.At("artifacts/ilc/mac-copy"), clean = Host.At("artifacts/ilc/mac-cache-clean");
    Directory.CreateDirectory(copies);
    var jit = Jit(project);
    foreach (var edit in edits)
    {
        edit.Apply(project, originals);
        var built = Separate.Publish(project, Large.Subject, cache, environment: [("ILC_OBJECTS_MAP", map)]);
        Tell(edit.Name, built);
        string program = Path.Combine(copies, "large"), script = program + ".o";
        File.Copy(built.Program, program, overwrite: true);
        File.Copy(Path.Combine(Ilc.Native(project), "large.o"), script, overwrite: true);
        var (errors, summary) = Image.Check(program, script, map);
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        if (OperatingSystem.IsMacOS() && Probe.Run("codesign", ["--verify", "--strict", program]) is { Code: not 0 } sign)
            errors.Add($"codesign: {sign.Text.Trim()}");
        Separate.ForgetOwn(clean);
        Host.Delete(Path.Combine(clean, "bases"));
        var fresh = Separate.Publish(project, Large.Subject, clean, again: true);
        string output = Run(program), expected = Jit(project, jit);
        bool same = built.Hash == fresh.Hash, runs = output == expected && output.StartsWith("0\n", StringComparison.Ordinal);
        var fallback = built.Fallback + fresh.Fallback;
        if (!same || errors.Count > 0 || !runs || fallback.Length > 0)
            wrong.Add(edit.Name);
        var numbers = summary.Split(", ").Select(part => part.Split(' ')).ToDictionary(part => part[1], part => part[0]);
        rows.Add(string.Join('\t', "large", edit.Name, same ? 1 : 0, errors.Count == 0 ? 1 : 0, runs ? 1 : 0, built.Compiled.Length, fallback, numbers["relocations"], numbers["methods"]));
        Console.WriteLine($"{(same ? "same" : "DIFFERENT")}\t{(errors.Count == 0 ? "correct" : "WRONG")}\t{(runs ? "runs" : "DOES NOT RUN")}\t{rows[^1]}");
        foreach (var error in errors)
            Console.WriteLine($"    {error}");
        if (!runs)
            Console.WriteLine($"--- JIT\n{expected}\n--- separate\n{output}");
    }
    if (options.Has("--save"))
        Save("mac-cross-large", rows, "--save");
    if (wrong.Count > 0)
        throw new Refusal($"разошлось: {string.Join("; ", wrong)}");
});

// Выпускную сборку этой программы ld64.lld не связывает, поэтому образец поведения другой: те же сборки .NET под JIT.
static string Jit(string project, string? folder = null)
{
    var target = Host.At("artifacts/ilc/work/large-jit");
    if (folder is null)
    {
        Host.Delete(target);
        Host.Copy(Path.GetDirectoryName(project)!, target, "bin", "obj");
        Probe.Run("dotnet", ["build", Path.Combine(target, "App/large.csproj"), "-c", "Release", "-p:PublishAot=false", "-nodeReuse:false", "-v", "q"], target, Ilc.Quiet).Require();
        return Path.Combine(target, "App/bin/Release/net11.0");
    }
    // Сама программа собрана под Mac, а библиотеки годятся всюду.
    foreach (var file in Directory.GetFiles(project, "*.cs"))
        File.Copy(file, Path.Combine(target, "App", Path.GetFileName(file)), overwrite: true);
    Probe.Run("dotnet", ["build", Path.Combine(target, "App/large.csproj"), "-c", "Release", "-p:PublishAot=false", "--no-dependencies", "--no-restore", "-nodeReuse:false", "-v", "q"], target, Ilc.Quiet).Require();
    foreach (var file in Directory.GetFiles(Path.Combine(project, $"bin/Release/net11.0/{Ilc.Target}"), "Lib*.dll"))
        File.Copy(file, Path.Combine(folder, Path.GetFileName(file)), overwrite: true);
    return Probe.Run("dotnet", [Path.Combine(folder, "large.dll"), "--probe"], seconds: 120) is var answer ? $"{answer.Code}\n{Clean(answer.Text)}" : "";
}

// Порт у сервера каждый раз свой, а строки журнала пишет другой поток.
static string Clean(string text) => string.Join('\n', text.Split('\n').Where(line => line.StartsWith("window ", StringComparison.Ordinal) || line.StartsWith("the window ", StringComparison.Ordinal) || line.StartsWith("Lib", StringComparison.Ordinal) || line.Contains("xception", StringComparison.Ordinal) || line.StartsWith("   at ", StringComparison.Ordinal)));

static string Run(string program) => Probe.Run(Separate.Launcher.Append(program).First(), [.. Separate.Launcher.Append(program).Skip(1), "--probe"], seconds: 120) is var answer ? $"{answer.Code}\n{Clean(answer.Text)}" : "";

static void Number(string file, int run)
{
    var text = File.ReadAllText(file);
    File.WriteAllText(file, text.Replace("total * 33", $"total * {33 + run}", StringComparison.Ordinal).Replace("value * 3;", $"value * {3 + run};", StringComparison.Ordinal)
        .Replace("Count { get; set; }", $"Count{run} {{ get; set; }}", StringComparison.Ordinal).Replace("item.Id >= 0)", $"item.Id >= -{run})", StringComparison.Ordinal)
        .Replace("\"the window \"", $"\"the window {run} \"", StringComparison.Ordinal).Replace("int Extra { get; set; }", $"int Extra{run} {{ get; set; }}", StringComparison.Ordinal));
}

static void Tell(string name, Published built) => Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{name}: ILC {built.Ilc * 1000:0} ms, link {built.Link * 1000:0} ms, {built.Compiled.Length} units, {new FileInfo(built.Program).Length >> 20} MB{(built.Fallback.Length > 0 ? ", " + built.Fallback : "")}"));

static void Save(string name, List<string> rows, string arguments)
{
    var data = Host.At($"ilc/results/{name}.tsv");
    File.WriteAllLines(data, rows);
    Console.WriteLine(Provenance.Write([data], $"mise run ilc:mac-large -- {arguments}", [], [("sdk", Ilc.Sdk), ("ilc", Ilc.Version)], [.. Separate.Code, "ilc/mac", "ilc/mac-large.cs"]));
}
