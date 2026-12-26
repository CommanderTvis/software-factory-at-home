#!/usr/bin/env dotnet
// Замер: что дают воркеру TieredPGO и машинный код (crossgen2). Linux, все проекты и пакеты закреплены.
// Сборщик мусора во всех вариантах один: server, как у выпускаемого воркера, или workstation с --gc workstation.
//   mise run profile:startup                         всё, около трёх часов
//   mise run profile:startup -- --subjects eshop --scenarios cold --rounds 1 --out /tmp/try.tsv     короткая проба
//   --subjects quartz,eshop   --scenarios cold,edit,life,sizes   --variants il-on,il-off,r2r-on,r2r-off
//   --rounds N   --steps N    --append   дописать к прежним данным
//
// Сценарии: cold — новый демон без результатов в кэше; edit — новый демон, результаты в кэше, одна правка;
// life — одна жизнь демона, правки разных видов в трёх worktree; sizes — размер воркеров для каждой платформы.
// Варианты идут вперемешку, в каждом круге в обратном порядке. Строка таблицы — один sfah check.
// Отчёт строит startup-report.cs. Программу собирают до замера и запускают через dotnet exec:
// сервер компилятора и узлы MSBuild от dotnet run мешали бы.
#:property PublishAot=false
#:property UseSharedCompilation=false
#:include ../scripts/lib/Provenance.cs

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

const string Sdk = "11.0.100";
const int Trees = 3;
// Воркеры в IL, какими их оставляет сборка.
var Workers = Path.Combine(Provenance.Root, "artifacts/workers");
const string Columns = "subject\tscenario\tvariant\tround\tstep\tkind\ttree\texit\twall_s\tcpu_s\tmsbuild_cpu_s\tpeak_mb\tcached";

Subject[] subjects =
[
    // Веса задают, как часто правят проект. Первый — тот, от которого зависят остальные.
    new("quartz", "https://github.com/quartznet/quartznet", "12c8a2598aa9c7862061d31b4658cba970853526", "Quartz.slnx",
        [("src/Quartz", 5), ("src/Quartz.Tests.Unit", 4), ("src/Quartz.Plugins", 1), ("src/Quartz.Dashboard", 2), ("src/Quartz.HttpClient", 1), ("src/Quartz.Jobs", 1), ("src/Quartz.AspNetCore", 2)]),
    new("eshop", "https://github.com/dotnet/eShop", "f75cb1d7f56b6a65dbe0eb578a3e8317a542d6bd", "eShop.Web.slnf",
        [("src/EventBus", 2), ("src/Ordering.API", 3), ("src/Ordering.Domain", 2), ("src/Ordering.Infrastructure", 2), ("src/Catalog.API", 3), ("src/WebApp", 2), ("src/Basket.API", 2), ("src/eShop.ServiceDefaults", 1)]),
];
// crossgen2 с nuget.org: SDK, его рантайм, система этой машины, SHA-256.
(string Sdk, string Runtime, string Host, string Hash)[] crossgen =
[
    ("10.0.404", "10.0.15", "linux-x64", "6278f29e8977e8bfacdd86f69f23dba5fb1f1ec258888cb9456ef8148be31319"),
    ("10.0.404", "10.0.15", "linux-arm64", "118fff3c6d0cf1c0e9568f707dcfbb18ad154ed95a0a83b92903e3ff34ac8b4d"),
    ("11.0.100", "11.0.0", "linux-x64", "7baad4d1f4b43687ed6a8f8ef4a68a53190148e648523167ab36de6b64975c8a"),
    ("11.0.100", "11.0.0", "linux-arm64", "7b14fbd21af8d1a2f3f620b2c0a87af8cd847623d77f779f5bb0209c27751053"),
];
string[] assemblies = ["Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp", "sfah-worker-roslyn"];
string[] code = [.. Provenance.Code, "profiling/startup.cs", "scripts/lib/Provenance.cs"];

var work = Path.Combine(Provenance.Root, "artifacts/startup");
var tick = 100.0; // USER_HZ на Linux
var plain = new UTF8Encoding(false);

return Provenance.Run(() =>
{
    if (!OperatingSystem.IsLinux())
        throw new Refusal("замер читает /proc, нужен Linux");
    string[] chosen = [.. subjects.Select(s => s.Name)], scenarios = ["cold", "edit", "life", "sizes"], variants = [];
    int rounds = 0, steps = 160;
    var results = Path.Combine(Provenance.Root, "profiling/results");
    var output = Path.Combine(results, "startup.tsv");
    var append = false;
    var gc = "server";
    for (var i = 0; i < args.Length; i++)
    {
        string Value() => i + 1 < args.Length ? args[++i] : throw new Refusal($"у {args[i]} нет значения");
        string[] List(string[] known)
        {
            var list = Value().Split(',');
            return list.Except(known).FirstOrDefault() is { } unknown ? throw new Refusal($"нет «{unknown}», есть {string.Join(", ", known)}") : list;
        }
        switch (args[i])
        {
            case "--subjects": chosen = List(chosen); break;
            case "--scenarios": scenarios = List(scenarios); break;
            case "--variants": variants = List(["il-on", "il-off", "r2r-on", "r2r-off"]); break;
            case "--rounds": rounds = int.Parse(Value(), CultureInfo.InvariantCulture); break;
            case "--steps": steps = int.Parse(Value(), CultureInfo.InvariantCulture); break;
            case "--out": output = Path.GetFullPath(Value()); break;
            case "--gc": gc = List(["server", "workstation"]).Single(); break;
            case "--append": append = true; break;
            default: throw new Refusal($"неизвестный параметр {args[i]}");
        }
    }
    var command = string.Join(' ', ["mise run profile:startup", .. args.Length > 0 ? ["--", .. args] : Array.Empty<string>()]).Replace(Provenance.Root + "/", "");
    // Отказ до замера, а не после трёх часов работы.
    if (Output("git", ["-C", Provenance.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } dirty)
        throw new Refusal($"сначала закоммитьте:\n{dirty}");
    var dist = Path.Combine(Provenance.Root, "artifacts/dist");
    if (!File.Exists(Path.Combine(dist, "bin/sfah")))
        throw new Refusal("нет artifacts/dist, сначала mise run build");
    Directory.CreateDirectory(work);

    if (scenarios.Contains("sizes"))
        Sizes(Path.Combine(Path.GetDirectoryName(output)!, Path.GetFileNameWithoutExtension(output) + "-sizes.tsv"), command);
    string[] series = [.. scenarios.Where(s => s != "sizes")];
    if (series.Length == 0)
        return;

    foreach (var variant in new[] { "il-on", "il-off", "r2r-on", "r2r-off" })
        Prepare(dist, variant, gc == "server");
    StopServers();
    var measured = new List<(string, string)>();
    var details = new List<(string, string)> { ("sdk", Sdk), ("gc", gc), ("steps", steps.ToString(CultureInfo.InvariantCulture)) };
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    using (var table = new StreamWriter(output, append, plain) { NewLine = "\n", AutoFlush = true })
    {
        if (!append)
            table.WriteLine(Columns);
        foreach (var subject in subjects.Where(s => chosen.Contains(s.Name)))
        {
            Clone(subject);
            Seed(subject);
            measured.Add((subject.Name, $"{subject.Url}@{subject.Commit}"));
            var plan = Plan(subject, steps);
            details.Add(($"edits_{subject.Name}", Convert.ToHexStringLower(SHA256.HashData(plain.GetBytes(string.Concat(plan.Select(s => $"{s.Tree}\t{s.Kind}\t{s.File}\t{s.Text}\0")))))));
            foreach (var scenario in series)
            {
                // Машинный код сравнивается только на коротких сценариях, если не попросили иначе.
                string[] order = variants.Length > 0 ? variants : scenario == "life" ? ["il-on", "il-off"] : ["il-on", "il-off", "r2r-on", "r2r-off"];
                var count = rounds > 0 ? rounds : scenario == "edit" ? 5 : 4;
                details.Add(($"rounds_{subject.Name}_{scenario}", count.ToString(CultureInfo.InvariantCulture)));
                for (var round = 0; round < count; round++)
                    foreach (var variant in round % 2 == 0 ? order : order.Reverse())
                    {
                        Measure(subject, scenario, variant, round, plan, table);
                        Console.WriteLine($"{DateTime.Now:HH:mm:ss} {subject.Name} {scenario} круг {round + 1}/{count} {variant}");
                    }
            }
        }
    }
    Console.WriteLine(Provenance.Write([output], command, measured, details, code, append));
});

string Tree(Subject subject, int number) => Path.Combine(work, "subjects", number == 0 ? subject.Name : $"{subject.Name}-{number}");
string Home(Subject subject) => Path.Combine(work, "homes", subject.Name);
string SeedOf(Subject subject) => Path.Combine(work, "seeds", subject.Name);
string Dist(string variant) => Path.Combine(work, "dist", variant);

ProcessStartInfo Command(string program, IEnumerable<string> arguments, string? directory = null)
{
    var info = new ProcessStartInfo(program, arguments) { WorkingDirectory = directory ?? Provenance.Root };
    foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(name =>
                 name.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase) || name.StartsWith("SFAH_", StringComparison.Ordinal)
                 || name.StartsWith("DOTNET_Tiered", StringComparison.OrdinalIgnoreCase) || name.StartsWith("DOTNET_TC_", StringComparison.OrdinalIgnoreCase)
                 || name is "DOTNET_HOST_PATH" or "DOTNET_ReadyToRun"))
        info.Environment.Remove(name);
    return info;
}

(int Exit, string Text) Capture(ProcessStartInfo info)
{
    info.RedirectStandardOutput = info.RedirectStandardError = true;
    using var process = Process.Start(info)!;
    var errors = process.StandardError.ReadToEndAsync();
    var text = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return (process.ExitCode, text + errors.Result);
}

string Output(string program, IEnumerable<string> arguments, string? directory = null)
{
    var (exit, text) = Capture(Command(program, arguments, directory));
    return exit == 0 ? text.Trim() : throw new Refusal($"{program}: код {exit}\n{text}");
}

void Remove(string path)
{
    if (Directory.Exists(path))
        Directory.Delete(path, recursive: true);
}

void Copy(string from, string to)
{
    Directory.CreateDirectory(to);
    foreach (var folder in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
        Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, folder)));
    foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), overwrite: true);
}

// Серверы сборки, оставшиеся от сборки самого sfah и этой программы, отнимали бы процессор и память.
void StopServers()
{
    Capture(Command("dotnet", ["build-server", "shutdown"]));
    for (var i = 0; i < 40; i++, Thread.Sleep(500))
        if (!Directory.GetDirectories("/proc").Any(folder =>
            {
                try
                {
                    var line = File.ReadAllText(Path.Combine(folder, "cmdline"));
                    return line.Contains("VBCSCompiler") || line.Contains("nodemode:") || line.Contains("sfah-worker-roslyn");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }))
            return;
    throw new Refusal("работает сервер компилятора, узел MSBuild или воркер sfah: замер был бы нечестным");
}

string Crossgen(string sdk, out string runtime)
{
    var host = $"linux-{(System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64")}";
    var package = crossgen.Single(p => p.Sdk == sdk && p.Host == host);
    runtime = package.Runtime;
    var folder = Path.Combine(work, "crossgen", $"{host}-{runtime}");
    var program = Path.Combine(folder, "tools/crossgen2");
    if (File.Exists(program))
        return program;
    var name = $"microsoft.netcore.app.crossgen2.{host}";
    using var client = new HttpClient();
    var data = client.GetByteArrayAsync($"https://api.nuget.org/v3-flatcontainer/{name}/{runtime}/{name}.{runtime}.nupkg").Result;
    if (Convert.ToHexStringLower(SHA256.HashData(data)) != package.Hash)
        throw new Refusal($"сумма {name} {runtime} не совпала с записанной");
    ZipFile.ExtractToDirectory(new MemoryStream(data), folder, overwriteFiles: true);
    File.SetUnixFileMode(program, (UnixFileMode)0b111_101_101);
    return program;
}

// Машинный код для трёх сборок воркера. Ссылки на рантайм этой машины годятся для любой платформы:
// чужой код в сборку не попадает, а совпадение типов рантайм проверяет при загрузке.
void Precompile(string from, string to, string sdk, string system, string arch)
{
    var program = Crossgen(sdk, out var runtime);
    var framework = Path.Combine(Regex.Match(Output("dotnet", ["--list-runtimes"]),
        $@"^Microsoft\.NETCore\.App {Regex.Escape(runtime)} \[(.*)\]\s*$", RegexOptions.Multiline) is { Success: true } match
        ? match.Groups[1].Value : throw new Refusal($"нет рантайма {runtime}"), runtime);
    var msbuild = Path.Combine(framework, "../../../sdk", sdk);
    Directory.CreateDirectory(to);
    foreach (var name in assemblies)
        Output(program, [Path.Combine(from, name + ".dll"), "-o", Path.Combine(to, name + ".dll"), "--targetos", system, "--targetarch", arch, "-O",
            "-r", $"{framework}/*.dll", "-r", $"{from}/*.dll", "-r", $"{Path.GetFullPath(msbuild)}/Microsoft.Build*.dll"]);
}

void Prepare(string dist, string variant, bool serverGc)
{
    var target = Dist(variant);
    Remove(target);
    Copy(dist, target);
    File.SetUnixFileMode(Path.Combine(target, "bin/sfah"), (UnixFileMode)0b111_101_101);
    var worker = Path.Combine(target, "libexec/sfah/workers/roslyn-" + Sdk);
    // В artifacts/dist воркеры уже в машинном коде, а сравнивать его надо с IL.
    var il = Path.Combine(Workers, "roslyn-" + Sdk);
    foreach (var name in assemblies)
        File.Copy(Path.Combine(il, name + ".dll"), Path.Combine(worker, name + ".dll"), overwrite: true);
    var config = Path.Combine(worker, "sfah-worker-roslyn.runtimeconfig.json");
    // Что бы ни стояло в проекте воркера, вариант задаёт оба значения сам. Остальные настройки как у выпускаемого.
    var settings = JsonNode.Parse(File.ReadAllText(config))!;
    var properties = settings["runtimeOptions"]!["configProperties"]!;
    properties["System.Runtime.TieredPGO"] = variant.EndsWith("-on", StringComparison.Ordinal);
    properties["System.GC.Server"] = serverGc;
    File.WriteAllText(config, settings.ToJsonString(), plain);
    if (variant.StartsWith("r2r", StringComparison.Ordinal))
        Precompile(il, worker, Sdk, "linux",
            System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64");
}

// Сколько места занимают воркеры всех SDK после gzip, без отладочных файлов.
void Sizes(string output, string command)
{
    static long Packed(string file)
    {
        var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(File.ReadAllBytes(file));
        return buffer.Length;
    }

    var rows = new StringBuilder("platform\tsdk\til_gzip_bytes\tprecompiled_gzip_bytes\n");
    foreach (var worker in Directory.GetDirectories(Workers).Order(StringComparer.Ordinal))
    {
        var sdk = Path.GetFileName(worker)["roslyn-".Length..];
        var others = Directory.GetFiles(worker).Where(f => Path.GetExtension(f) is not (".pdb" or ".dll")).Sum(Packed);
        var il = others + assemblies.Sum(name => Packed(Path.Combine(worker, name + ".dll")));
        foreach (var (platform, system, arch) in new[]
                 {
                     ("linux-x64", "linux", "x64"), ("linux-arm64", "linux", "arm64"), ("macos-arm64", "osx", "arm64"),
                     ("windows-x64", "windows", "x64"), ("windows-arm64", "windows", "arm64"),
                 })
        {
            var target = Path.Combine(work, "sizes", platform, sdk);
            Precompile(worker, target, sdk, system, arch);
            rows.Append(CultureInfo.InvariantCulture, $"{platform}\t{sdk}\t{il}\t{others + assemblies.Sum(name => Packed(Path.Combine(target, name + ".dll")))}\n");
        }
    }
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    File.WriteAllText(output, rows.ToString(), plain);
    Console.WriteLine(Provenance.Write([output], command, [], [("crossgen2", string.Join(", ", crossgen.Select(p => p.Runtime).Distinct()))], code));
}

void Clone(Subject subject)
{
    var main = Tree(subject, 0);
    if (!Directory.Exists(Path.Combine(main, ".git")))
    {
        Directory.CreateDirectory(main);
        Output("git", ["init", "-q"], main);
        Output("git", ["remote", "add", "origin", subject.Url], main);
        Output("git", ["fetch", "-q", "--depth", "1", "origin", subject.Commit], main);
        Output("git", ["checkout", "-q", "FETCH_HEAD"], main);
    }
    if (Output("git", ["rev-parse", "HEAD"], main) != subject.Commit)
        throw new Refusal($"{main}: не тот коммит");
    for (var i = 1; i < Trees; i++)
        if (!Directory.Exists(Tree(subject, i)))
            Output("git", ["worktree", "add", "-q", "--detach", Tree(subject, i)], main);
    Clean(subject);
}

void Clean(Subject subject)
{
    for (var i = 0; i < Trees; i++)
    {
        Output("git", ["checkout", "-q", "--", "."], Tree(subject, i));
        foreach (var (folder, _) in subject.Pools)
            foreach (var probe in Directory.GetFiles(Path.Combine(Tree(subject, i), folder), "Probe*.cs"))
                File.Delete(probe);
    }
}

(int Exit, string Text) Sfah(Subject subject, string variant, int tree, params string[] arguments)
{
    var info = Command(Path.Combine(Dist(variant), "bin/sfah"), arguments, Tree(subject, tree));
    info.Environment["SFAH_HOME"] = Home(subject);
    return Capture(info);
}

// Кэш, с которого начинается каждый прогон: планы и результаты нетронутых worktree.
// В ключах есть путь к папке кэша, поэтому она всегда одна и та же.
void Seed(Subject subject)
{
    if (Directory.Exists(SeedOf(subject)))
        Remove(SeedOf(subject));
    Remove(Home(subject));
    Directory.CreateDirectory(Home(subject));
    for (var tree = 0; tree < Trees; tree++)
    {
        var (exit, text) = Sfah(subject, "il-off", tree, "check", subject.Solution);
        if (exit != 0)
            throw new Refusal($"{subject.Name}: нетронутый проект не проходит проверку\n{text}");
    }
    Sfah(subject, "il-off", 0, "stop");
    Copy(Path.Combine(Home(subject), "cache"), SeedOf(subject));
}

void Measure(Subject subject, string scenario, string variant, int round, List<Step> plan, StreamWriter table)
{
    Clean(subject);
    Remove(Home(subject));
    Copy(SeedOf(subject), Path.Combine(Home(subject), "cache"));
    if (scenario == "cold")
        foreach (var folder in new[] { "results", "objects", "built" })
            Remove(Path.Combine(Home(subject), "cache", folder));
    var workers = new Dictionary<string, (double Own, double Children)>();
    long peak = 0;
    var steps = scenario switch { "cold" => [new Step(0, "none", "", null)], "edit" => [plan.First(s => s is { Kind: "body" } && s.File.StartsWith(subject.Pools[0].Folder + "/", StringComparison.Ordinal)) with { Tree = 0 }], _ => plan };
    for (var i = 0; i < steps.Count; i++)
    {
        var step = steps[i];
        if (step.File.Length > 0)
        {
            var path = Path.Combine(Tree(subject, step.Tree), step.File);
            if (step.Text is null)
                File.Delete(path);
            else
                File.WriteAllText(path, step.Text, plain);
        }
        var clock = Stopwatch.StartNew();
        var (exit, text) = Sfah(subject, variant, step.Tree, "check", subject.Solution);
        var wall = clock.Elapsed.TotalSeconds;
        if (exit != (step.Kind == "error" ? 1 : 0))
            throw new Refusal($"{subject.Name} {variant}, шаг {i} ({step.Kind} {step.File}): код {exit}\n{text}");
        var pid = Regex.Match(Sfah(subject, variant, step.Tree, "status").Text, @"roslyn-\S+ pid (\d+)").Groups[1].Value;
        var fields = File.ReadAllText($"/proc/{pid}/stat").Split(')')[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        double Seconds(int index) => (long.Parse(fields[index], CultureInfo.InvariantCulture) + long.Parse(fields[index + 1], CultureInfo.InvariantCulture)) / tick;
        // Воркер мог смениться посреди жизни: время прежних складывается.
        workers[pid] = (Seconds(11), Seconds(13));
        peak = Math.Max(peak, long.Parse(Regex.Match(File.ReadAllText($"/proc/{pid}/status"), @"VmHWM:\s+(\d+)").Groups[1].Value, CultureInfo.InvariantCulture) / 1024);
        var cached = Regex.Match(text, @"from cache (\d+)").Groups[1].Value;
        table.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{subject.Name}\t{scenario}\t{variant}\t{round}\t{i}\t{step.Kind}\t{step.Tree}\t{exit}\t{wall:F2}\t{workers.Values.Sum(w => w.Own):F2}\t{workers.Values.Sum(w => w.Children):F2}\t{peak}\t{cached}"));
        if (steps.Count > 1)
            Thread.Sleep(1000); // агент думает
    }
    Sfah(subject, variant, 0, "stop");
    Clean(subject);
}

// Правки одной жизни демона: один и тот же список для каждого прогона и каждой машины.
List<Step> Plan(Subject subject, int count)
{
    var random = new Generator(20261225);
    var state = Enumerable.Range(0, Trees).Select(_ => new Dictionary<string, string?>()).ToArray();
    var history = Enumerable.Range(0, Trees).Select(_ => new Stack<(string File, string? Text)>()).ToArray();
    var steps = new List<Step>();
    var pools = subject.Pools.Select(pool => (pool.Folder, pool.Weight, Files: Output("git", ["ls-files", pool.Folder], Tree(subject, 0))
        .Split('\n').Where(f => f.EndsWith(".cs", StringComparison.Ordinal)).ToArray())).ToArray();
    (string Kind, int Weight)[] kinds = [("body", 50), ("api", 12), ("error", 8), ("comment", 5), ("add", 6), ("delete", 4), ("undo", 10)];

    string? Current(int tree, string file) => state[tree].TryGetValue(file, out var text) ? text
        : File.Exists(Path.Combine(Tree(subject, tree), file)) ? File.ReadAllText(Path.Combine(Tree(subject, tree), file)) : null;
    void Put(int tree, string kind, string file, string? text)
    {
        history[tree].Push((file, Current(tree, file)));
        state[tree][file] = text;
        steps.Add(new(tree, kind, file, text));
    }
    void Back(int tree, string kind)
    {
        var (file, text) = history[tree].Pop();
        state[tree][file] = text;
        steps.Add(new(tree, kind, file, text));
    }

    for (var n = 1; steps.Count < count; n++)
    {
        if (steps is [.., { Kind: "error" } broken])
        {
            Back(broken.Tree, "fix");
            continue;
        }
        var tree = random.Next(Trees);
        var kind = kinds[random.Weighted([.. kinds.Select(k => k.Weight)])].Kind;
        var pool = pools[random.Weighted([.. pools.Select(p => p.Weight)])];
        var file = pool.Files[random.Next(pool.Files.Length)];
        switch (kind)
        {
            case "body" or "error":
                if (Current(tree, file) is { } method && InBody(method, random, kind == "body" ? $"int probe{n} = {n}; _ = probe{n};" : $"int probe{n} = \"x\";") is { } edited)
                    Put(tree, kind, file, edited);
                break;
            case "api":
                var type = Regex.Match(Current(tree, file) ?? "", @"^( *)public (?:static |sealed |abstract |partial )*class [^\n]*(?:\n[^\n{]*)*?\n\1\{\r?\n", RegexOptions.Multiline);
                if (type.Success)
                    Put(tree, kind, file, Current(tree, file)!.Insert(type.Index + type.Length, $"    /// <summary>Probe.</summary>\n    public static int Probe{n}() => {n};\n"));
                break;
            case "comment" when Current(tree, file) is { } text:
                Put(tree, kind, file, $"{text}\n// probe {n}\n");
                break;
            case "add":
                Put(tree, kind, $"{pool.Folder}/Probe{n}.cs", $"internal static class ProbeFile{n}\n{{\n    internal static int Value => {n};\n}}\n");
                break;
            case "delete":
                string[] added = [.. state[tree].Where(p => p.Value is not null && Path.GetFileName(p.Key).StartsWith("Probe", StringComparison.Ordinal)).Select(p => p.Key).Order(StringComparer.Ordinal)];
                if (added.Length > 0)
                    Put(tree, kind, added[random.Next(added.Length)], null);
                break;
            case "undo" when history[tree].Count > 0:
                Back(tree, kind);
                break;
        }
    }
    return steps;
}

// Оператор перед return. Место годится, только если предыдущая строка закончила оператор или открыла блок.
static string? InBody(string text, Generator random, string statement)
{
    var lines = text.Split('\n');
    int[] places = [.. Enumerable.Range(1, Math.Max(0, lines.Length - 1)).Where(i => Regex.IsMatch(lines[i], @"^\s{8,16}return\b.*;\s*$")
        && Regex.IsMatch(lines[i - 1], @"[;{]\s*$") && !lines[i - 1].Contains("=>") && !lines[i - 1].Contains("case"))];
    if (places.Length == 0)
        return null;
    var place = places[random.Next(places.Length)];
    return string.Join('\n', [.. lines[..place], $"        {statement}", .. lines[place..]]);
}

internal sealed record Subject(string Name, string Url, string Commit, string Solution, (string Folder, int Weight)[] Pools);

/// <param name="Text">Новое содержимое файла, null — файл удаляется.</param>
internal sealed record Step(int Tree, string Kind, string File, string? Text);

/// <summary>splitmix64: список правок не должен зависеть от версии .NET.</summary>
internal sealed class Generator(ulong seed)
{
    private ulong _state = seed;

    public int Next(int below)
    {
        var z = _state += 0x9E3779B97F4A7C15;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return (int)((z ^ (z >> 31)) % (ulong)below);
    }

    public int Weighted(int[] weights)
    {
        var left = Next(weights.Sum());
        for (var i = 0; ; i++)
            if ((left -= weights[i]) < 0)
                return i;
    }
}
