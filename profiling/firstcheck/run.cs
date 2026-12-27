#!/usr/bin/env dotnet
// Сколько ждёт пользователь первую проверку и следующие за ней, рядом со стоковым компилятором за той же работой.
//
//   dotnet run --file profiling/firstcheck/run.cs -- prepare              скачать проекты, собрать варианты воркера и стоковую сторону
//   dotnet run --file profiling/firstcheck/run.cs -- measure              все таблицы, около двух часов на четырёх ядрах
//   dotnet run --file profiling/firstcheck/run.cs -- measure cold eshop   одна таблица и один проект; --runs N заходов вместо 5
//
// Нужны mise run build и Linux. Стороны чередуются внутри каждого захода. Данные с паспортом ложатся в profiling/results/firstcheck,
// документ по ним пересобирает profiling/firstcheck/report.cs.
#:property PublishAot=false
#:include ../../scripts/lib/Provenance.cs

using System.Diagnostics;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
return Provenance.Run(() =>
{
    var words = args.ToList();
    var runs = 5;
    if (words.IndexOf("--runs") is >= 0 and var at)
    {
        runs = int.Parse(words[at + 1]);
        words.RemoveRange(at, 2);
    }
    switch (words.FirstOrDefault())
    {
        case "prepare":
            Setup.Prepare();
            break;
        case "measure":
            Setup.RequireMachineCode();
            var tables = words.Skip(1).Where(Bench.Tables.ContainsKey).DefaultIfEmpty().SelectMany(name => name is null ? Bench.Tables.Keys.AsEnumerable() : [name]).ToArray();
            var isAll = words.Count == 1 + words.Count(Bench.Tables.ContainsKey);
            foreach (var table in tables)
                Bench.Measure(table, [.. Subject.Of(table).Where(subject => isAll || words.Contains(subject.Name))], runs, string.Join(' ', args));
            break;
        default:
            throw new Refusal("команды: prepare, measure [cold|warm|phases|cases|factors|calculated] [roslyn|eshop|orchard|nopcommerce|wasabi] [--runs N]");
    }
});

/// <param name="Body">Файл, в метод которого вносится правка, и место внутри метода.</param>
/// <param name="Api">Файл проекта, от которого зависят другие, и место внутри типа.</param>
internal sealed record Subject(string Name, string Target, string Source, (string File, string Place) Body, (string File, string Place) Wide, (string File, string Place) Api)
{
    public string Root => Path.Combine(Setup.Work, "subjects", Name);

    public static readonly Subject[] All =
    [
        new("roslyn", "Portable/Microsoft.CodeAnalysis.CSharp.csproj", "github.com/dotnet/dotnet src/roslyn 297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f",
            ("Portable/Binder/Semantics/OverloadResolution/OverloadResolutionResult.cs", @"internal void Clear\(\)\s*\{"),
            ("Portable/Binder/Binder_Lookup.cs", @"internal void LookupSymbolsSimpleName\([^)]*\)\s*\{"),
            ("Portable/Symbols/Symbol.cs", @"abstract partial class Symbol :[^{]*\{")),
        new("eshop", "eShop.Web.slnf", "github.com/dotnet/eShop f75cb1d7f56b6a65dbe0eb578a3e8317a542d6bd",
            ("src/EventBus/Extensions/GenericTypeExtensions.cs", @"string typeName;"),
            ("src/Catalog.API/Apis/CatalogApi.cs", @"public static IEndpointRouteBuilder MapCatalogApi\([^)]*\)\s*\{"),
            ("src/EventBus/Extensions/GenericTypeExtensions.cs", @"static class GenericTypeExtensions\s*\{")),
        new("orchard", "OrchardCore.slnx", "github.com/OrchardCMS/OrchardCore 61ed01683a5fa7d5ac9f9bc60cdba3acda0aef84",
            ("src/OrchardCore/OrchardCore.Abstractions/Modules/Extensions/StringExtensions.cs", @"ToByteArray\(this string hex\)\s*\{"),
            ("src/OrchardCore/OrchardCore.Abstractions/Shell/Scope/ShellScope.cs", @"public ShellScope\([^)]*\)\s*\{"),
            ("src/OrchardCore/OrchardCore.Abstractions/Modules/Extensions/StringExtensions.cs", @"static class StringExtensions\s*\{")),
    ];

    /// <summary>Только для таблицы phases: большие решения, где искать то же, что в OrchardCore. Правок в них нет.</summary>
    public static readonly Subject[] Large =
    [
        All[2],
        new("nopcommerce", "src/NopCommerce.sln", "github.com/nopSolutions/nopCommerce 3df67943621acec9ce23a6067a0e720c698cc566", default, default, default),
        new("wasabi", "WalletWasabi.slnx", "github.com/WalletWasabi/WalletWasabi b7840895ef1e001dacbba9f8adf5b21cbf12b7b7", default, default, default),
    ];

    public static IEnumerable<Subject> Of(string table) => table == "phases" ? Large : All;

    public void EditBody(int number) => Insert(Body, $" _ = {number};");

    public void EditWide(int number) => Insert(Wide, $" _ = {number};");

    public void EditApi(int number) => Insert(Api, $" public static int Probe{number}() => {number};");

    public void Break() => Insert(Body, " _ = missing;");

    /// <summary>Новая правка каждый раз начинается с исходного файла: иначе вставки копились бы.</summary>
    private void Insert((string File, string Place) at, string text)
    {
        Reset();
        var path = Path.Combine(Root, at.File);
        var content = File.ReadAllText(path);
        var match = Regex.Match(content, at.Place);
        if (!match.Success)
            throw new Refusal($"{path}: нет места {at.Place}");
        File.WriteAllText(path, content.Insert(match.Index + match.Length, text));
    }

    public void Reset() => Setup.Run("git", Root, "checkout", "-q", "--", ".");
}

internal static class Setup
{
    public static readonly string Work = Path.Combine(Provenance.Root, "artifacts/firstcheck");
    public static readonly string Dist = Path.Combine(Provenance.Root, "artifacts/dist");
    public const string Sdk = "11.0.100";
    // Последний коммит до этой работы: с ним сравнивается «было».
    private const string Before = "156a1d6";

    public static string Roslyn { get; } = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Output("dotnet", "--list-sdks").Split('\n').First(line => line.StartsWith(Sdk, StringComparison.Ordinal)).Split('[')[1].TrimEnd(']', '\r')))!, "sdk", Sdk, "Roslyn/bincore");

    /// <summary>mise run release оставляет в artifacts/dist воркеры в IL: замер такого воркера выглядит обычным, а говорит о другом.</summary>
    public static void RequireMachineCode()
    {
        foreach (var file in Directory.GetFiles(Path.Combine(Dist, "libexec/sfah/workers"), "*.dll", SearchOption.AllDirectories)
                     .Where(file => Path.GetFileName(file) is "Microsoft.CodeAnalysis.dll" or "Microsoft.CodeAnalysis.CSharp.dll" or "sfah-worker-roslyn.dll"))
        {
            using var image = new PEReader(File.OpenRead(file));
            if (image.PEHeaders.CorHeader is not { ManagedNativeHeaderDirectory.Size: > 0 })
                throw new Refusal($"{file}: не в машинном коде, сначала mise run build");
        }
    }

    public static string Workers(string side) => side == "now" ? Path.Combine(Dist, "libexec/sfah/workers") : Path.Combine(Work, "w-" + side);

    public static void Prepare()
    {
        if (!Directory.Exists(Workers("now")))
            throw new Refusal("сначала mise run build");
        Directory.CreateDirectory(Path.Combine(Work, "subjects"));
        PrepareRoslyn();
        foreach (var subject in Subject.All.Union(Subject.Large).Skip(1))
        {
            if (Directory.Exists(subject.Root))
                continue;
            var (url, commit) = (subject.Source.Split(' ')[0], subject.Source.Split(' ')[^1]);
            Run("git", Work, "init", "-q", subject.Root);
            Run("git", subject.Root, "fetch", "-q", "--depth", "1", "https://" + url, commit);
            Run("git", subject.Root, "checkout", "-q", "FETCH_HEAD");
        }
        foreach (var subject in Subject.All.Union(Subject.Large))
            Run("dotnet", subject.Root, "restore", Path.Combine(subject.Root, subject.Target), "-v:q", "-p:LibraryRestore=false");

        // Те же исходники без перевода в машинный код и воркер, каким он был до этой работы.
        Copy(Path.Combine(Provenance.Root, "artifacts/workers"), Workers("il"));
        var tree = Path.Combine(Work, "before");
        if (!Directory.Exists(tree) && !HasCommit(Before))
            Console.WriteLine($"коммита {Before} здесь нет, таблицу cold измерить не получится");
        else
        {
            if (!Directory.Exists(tree))
                Run("git", Provenance.Root, "worktree", "add", "-q", "--detach", tree, Before);
            BuildWorker(tree, "before");
        }
        // Два вопроса, на которые переменной среды не ответить: стек потока и запись зависимостей для будущих корней.
        BuildVariant("stack", "CompilerHost.cs", "CompilerStackBytes = 64 * 1024 * 1024", "CompilerStackBytes = 1536 * 1024");
        BuildVariant("norecord", "RoslynCompiler.cs", "isRoot: _isPlain && Inputs is not null", "isRoot: false");
        // Тела для генераторов связываются только на их потоке, как у csc.
        BuildVariant("noahead", "ModelsAhead.cs", "if (_ahead == Ahead.Never ||", "if (true ||");

        var open = Path.Combine(Work, "public");
        Run("dotnet", Provenance.Root, "artifacts/publicize/publicize.dll", open, Path.Combine(Roslyn, "Microsoft.CodeAnalysis.dll"), Path.Combine(Roslyn, "Microsoft.CodeAnalysis.CSharp.dll"));
        Run("dotnet", Provenance.Root, "build", "-v:q", "-c", "Release", "profiling/firstcheck/stock", $"-p:PublicizedDir={open}",
            $"-p:BaseIntermediateOutputPath={Work}/obj/stock/", "-o", Path.Combine(Work, "stock"));
    }

    private static bool HasCommit(string commit)
    {
        using var process = Process.Start(new ProcessStartInfo("git", ["-C", Provenance.Root, "cat-file", "-e", commit + "^{commit}"]) { RedirectStandardError = true })!;
        process.WaitForExit();
        return process.ExitCode == 0;
    }

    /// <summary>
    /// Проект компилятора C# сам по себе: ссылки на соседей заменены готовой сборкой, генераторы убраны, их вывод уже лежит в исходниках.
    /// В двух комментариях слово include разорвано: с ним наш воркер не оставляет корня, это исправляет другая работа.
    /// </summary>
    private static void PrepareRoslyn()
    {
        var target = Subject.All[0].Root;
        if (Directory.Exists(target))
            return;
        var source = Path.Combine(Provenance.Root, ".roslyn", Sdk, "src/roslyn/src/Compilers/CSharp");
        var built = Path.Combine(Provenance.Root, "artifacts/obj", "roslyn-" + Sdk);
        foreach (var folder in new[] { "Portable", "CSharpAnalyzerDriver" })
            Copy(Path.Combine(source, folder), Path.Combine(target, folder));
        var references = Directory.CreateDirectory(Path.Combine(target, "refs")).FullName;
        foreach (var file in new[] { "CSharpResources.cs", "Microsoft.CodeAnalysis.CSharp.props", "Microsoft.CodeAnalysis.CSharp.snk" })
            File.Copy(Path.Combine(built, file), Path.Combine(references, file));
        File.Copy(Path.Combine(Provenance.Root, "artifacts/roslyn", Sdk, "Microsoft.CodeAnalysis.dll"), Path.Combine(references, "Microsoft.CodeAnalysis.dll"));
        File.WriteAllText(Path.Combine(target, "global.json"), $$"""{ "sdk": { "version": "{{Sdk}}" } }""");
        File.WriteAllText(Path.Combine(target, "Directory.Build.props"), "<Project />");
        File.WriteAllText(Path.Combine(target, "Directory.Build.targets"), "<Project />");
        File.WriteAllText(Path.Combine(target, ".gitignore"), "bin/\nobj/\n");
        Run("git", target, "init", "-q");
        Run("git", target, "apply", "-p2", Path.Combine(Provenance.Root, "profiling/firstcheck/roslyn.patch"));
        Run("git", target, "add", "-A", "-f", ".");
        Run("git", target, "-c", "user.name=bench", "-c", "user.email=bench@localhost", "commit", "-q", "-m", "subject");
    }

    /// <summary>Нынешний воркер с одной заменой в исходниках, в машинном коде.</summary>
    private static void BuildVariant(string side, string file, string from, string to)
    {
        var tree = Path.Combine(Work, "variants", side);
        if (Directory.Exists(tree))
            Directory.Delete(tree, recursive: true);
        Copy(Path.Combine(Provenance.Root, "worker"), Path.Combine(tree, "worker"));
        var path = Path.Combine(tree, "worker/src", file);
        var text = File.ReadAllText(path);
        if (!text.Contains(from, StringComparison.Ordinal))
            throw new Refusal($"{file}: нет «{from}»");
        File.WriteAllText(path, text.Replace(from, to, StringComparison.Ordinal));
        BuildWorker(tree, side);
        Run("dotnet", Provenance.Root, "run", "--file", "scripts/precompile.cs", "--", Workers(side));
    }

    private static void BuildWorker(string tree, string side) =>
        Run("dotnet", tree, "build", "-v:q", "-c", "Release", "worker/Sfah.Worker.Roslyn.csproj", "-p:WorkerFramework=net11.0",
            $"-p:PublicizedDir={Provenance.Root}/artifacts/publicized/{Sdk}", $"-p:BaseIntermediateOutputPath={Work}/obj/{side}/", "-o", Fill(side));

    private static string Fill(string side)
    {
        var folder = Path.Combine(Workers(side), "roslyn-" + Sdk);
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll" })
            File.Copy(Path.Combine(Provenance.Root, "artifacts/roslyn", Sdk, name), Path.Combine(folder, name), overwrite: true);
        return folder;
    }

    /// <param name="fresh">Без obj и bin, с чужим .git: так выглядит новый worktree.</param>
    public static void Copy(string from, string to, bool fresh = false)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        foreach (var folder in Directory.GetDirectories(from))
        {
            if (Path.GetFileName(folder) is var name && !(fresh && name is "obj" or "bin" or ".git" or "node_modules" or "artifacts"))
                Copy(folder, Path.Combine(to, name), fresh);
        }
        if (fresh && Directory.Exists(Path.Combine(from, ".git")))
            File.WriteAllText(Path.Combine(to, ".git"), $"gitdir: {from}/.git\n");
    }

    public static void Run(string program, string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo(program, arguments) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new Refusal($"{program} {string.Join(' ', arguments)}: код {process.ExitCode}\n{output}{errors.Result}");
    }

    private static string Output(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
        return process.StandardOutput.ReadToEnd();
    }
}

/// <param name="Later">Процессорное время вместе с работой после ответа.</param>
/// <param name="Idle">Память воркера, когда он затих, МБ.</param>
internal sealed record Sample(double Wall, double Cpu, double Later = 0, double Idle = 0, double Jit = 0, double Methods = 0, double Pause = 0);

/// <summary>sfah с одним из вариантов воркера. Процессорное время — воркера: у клиента и демона его сотые доли секунды.</summary>
internal sealed class Sfah(string side, string environment = "", string? cores = null)
{
    private static readonly string s_home = Path.Combine(Setup.Work, "bench-home");
    private static readonly string s_trace = Path.Combine(Setup.Work, "trace.tsv");

    public static string Trace => s_trace;

    private (int Code, string Output) Call(string directory, bool traced, params string[] arguments)
    {
        var program = Path.Combine(Setup.Dist, "bin/sfah");
        var start = cores is null ? new ProcessStartInfo(program, arguments) : new ProcessStartInfo("taskset", ["-c", cores, program, .. arguments]);
        (start.WorkingDirectory, start.RedirectStandardOutput, start.RedirectStandardError) = (directory, true, true);
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("SFAH_", StringComparison.Ordinal) || name.StartsWith("DOTNET_T", StringComparison.Ordinal)).ToArray())
            start.Environment.Remove(name);
        start.Environment["SFAH_HOME"] = s_home;
        start.Environment["SFAH_WORKERS"] = Setup.Workers(side);
        // Потолок памяти один на все замеры, как в docs/scheduling.md.
        start.Environment["SFAH_MEMORY_MB"] = "6000";
        Set(start, environment, traced);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + errors.Result);
    }

    public static void Set(ProcessStartInfo start, string environment, bool isTraced)
    {
        if (isTraced)
            start.Environment["SFAH_TRACE"] = s_trace;
        foreach (var pair in environment.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            start.Environment[pair.Split('=')[0]] = pair.Split('=')[1];
    }

    public void Stop() => Call(Setup.Work, false, "stop");

    /// <summary>Как будто этот код никто не проверял. Планы проектов остаются: MSBuild измеряется отдельно.</summary>
    public static void Forget(bool everything = false)
    {
        foreach (var name in everything ? ["cache"] : (string[])["cache/results", "cache/roots"])
        {
            if (Directory.Exists(Path.Combine(s_home, name)))
                Directory.Delete(Path.Combine(s_home, name), recursive: true);
        }
    }

    /// <summary>План проекта, чтобы его не пришлось строить внутри замера.</summary>
    public static string Plan(Subject subject)
    {
        var sfah = new Sfah("now");
        sfah.Check(subject.Root, subject.Target);
        return Directory.GetFiles(Path.Combine(s_home, "cache/plans"), "*.json").MaxBy(File.GetLastWriteTimeUtc)!;
    }

    public static string Cache => Path.Combine(s_home, "cache");

    /// <summary>Наибольшая память воркера за всю жизнь, МБ.</summary>
    public static double Peak() => Worker() is { } id
        ? double.Parse(File.ReadLines($"/proc/{id}/status").First(line => line.StartsWith("VmHWM:", StringComparison.Ordinal)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1]) / 1024 : 0;

    public Sample Check(string root, string target, bool isGreen = true, bool isTraced = false, bool isFull = false)
    {
        if (isTraced)
            File.Delete(s_trace);
        var before = Cpu();
        var watch = Stopwatch.StartNew();
        var (code, output) = Call(root, isTraced, isFull ? ["check", target, "--no-cache", "-v"] : ["check", target]);
        var wall = watch.Elapsed.TotalMilliseconds;
        var cpu = Cpu() - before;
        if (code != (isGreen ? 0 : 1))
            throw new Refusal($"{side} {root}: код {code}\n{output}");
        // Полная проверка каждый раз спрашивает план у MSBuild, а у стоковой стороны он уже есть.
        if (isFull)
            wall -= double.Parse(Regex.Match(output, @"(\d+) мс  план проектов").Groups[1].Value);
        var sample = new Sample(wall, cpu);
        if (isTraced)
        {
            var end = File.ReadLines(s_trace).Last(line => line.StartsWith("end\t", StringComparison.Ordinal)).Split('\t');
            sample = sample with { Pause = double.Parse(end[4]), Jit = end.Length > 7 ? double.Parse(end[7]) : 0, Methods = end.Length > 8 ? double.Parse(end[8]) : 0 };
        }
        return sample;
    }

    /// <summary>Ждёт, пока воркер закончит работу после ответа.</summary>
    public Sample Settle(Sample sample, double before = 0)
    {
        var last = Cpu();
        for (var quiet = 0; quiet < 4;)
        {
            Thread.Sleep(250);
            var now = Cpu();
            quiet = now - last < 15 ? quiet + 1 : 0;
            last = now;
        }
        return sample with { Later = last - before, Idle = Worker() is { } worker ? Memory(worker) : 0 };
    }

    public static double Cpu() => Worker() is { } id && Stat(id) is { } stat ? (double.Parse(stat[11]) + double.Parse(stat[12])) * 10 : 0;

    /// <summary>Поля /proc/PID/stat после имени процесса: в нём бывают пробелы.</summary>
    private static string[]? Stat(int id)
    {
        try
        {
            var text = File.ReadAllText($"/proc/{id}/stat");
            return text[(text.LastIndexOf(')') + 2)..].Split(' ');
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static double Memory(int id) =>
        double.Parse(File.ReadLines($"/proc/{id}/smaps_rollup").First(line => line.StartsWith("Pss:", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) / 1024;

    private static int? Worker()
    {
        foreach (var process in Process.GetProcessesByName("dotnet").Concat(Process.GetProcessesByName(".NET TP Worker")))
        {
            using (process)
            {
                try
                {
                    var line = File.ReadAllText($"/proc/{process.Id}/cmdline");
                    if (line.Contains("sfah-worker-roslyn.dll", StringComparison.Ordinal) && line.Contains(s_home, StringComparison.Ordinal))
                        return process.Id;
                }
                catch (IOException)
                {
                    // Процесс завершился, пока его искали.
                }
            }
        }
        return null;
    }
}

internal static class Stock
{
    /// <summary>Повторы в одном процессе: первый холодный, вместе с запуском, остальные прогретые.</summary>
    public static Sample[] Check(Subject subject, string plan, int parallel, int repeats, bool isGreen = true, string environment = "", bool isTraced = false)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(Setup.Work, "stock/stockcheck.dll"), Setup.Roslyn, Sfah.Cache, plan, subject.Root, parallel.ToString(), repeats.ToString()])
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        Sfah.Set(start, environment, isTraced);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != (isGreen ? 0 : 1))
            throw new Refusal($"stock {subject.Name}: код {process.ExitCode}\n{output}{errors.Result}");
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t')).Select(parts => new Sample(double.Parse(parts[0]), double.Parse(parts[1])))];
    }
}

internal static class Bench
{
    private const string Header = "subject\tcase\tside\trun\twall_ms\tcpu_ms\tcpu_with_later_ms\tidle_mb\tjit_ms\tjit_methods\tgc_pause_ms";
    private static readonly int s_cores = Environment.ProcessorCount;

    public static readonly Dictionary<string, Action<Subject, int, Action<string, string, int, Sample>>> Tables = new()
    {
        ["cold"] = Cold, ["warm"] = Warm, ["phases"] = Phases, ["cases"] = Cases, ["factors"] = Factors, ["calculated"] = Calculated,
    };

    // Одно изменение за раз относительно того, что поставляется. Числа в DOTNET_ шестнадцатеричные.
    private static readonly (string Name, string Side, string Environment, string? Cores)[] s_factors =
    [
        ("shipped", "now", "", null),
        ("IL instead of machine code", "il", "", null),
        ("early tiering: no delay, 30 calls", "now", "DOTNET_TC_CallCountingDelayMs=0", null),
        ("early tiering: no delay, 3000 calls", "now", "DOTNET_TC_CallCountingDelayMs=0 DOTNET_TC_CallCountThreshold=BB8", null),
        ("dynamic PGO on", "now", "DOTNET_TieredPGO=1", null),
        ("tiered compilation off", "now", "DOTNET_TieredCompilation=0", null),
        ("quick JIT for loops off", "now", "DOTNET_TC_QuickJitForLoops=0", null),
        ("workstation GC", "now", "DOTNET_gcServer=0", null),
        ("non-concurrent GC", "now", "DOTNET_gcConcurrent=0", null),
        ("thread stacks of 1.5 MB", "stack", "", null),
        ("nothing recorded for reuse", "norecord", "", null),
        ("2 cores", "now", "", "0,1"),
        ("1 core", "now", "", "0"),
    ];

    public static void Measure(string table, Subject[] subjects, int runs, string command)
    {
        var file = Path.Combine(Provenance.Root, "profiling/results/firstcheck", table + ".tsv");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var rows = File.Exists(file) ? File.ReadAllLines(file).Skip(1).Where(row => subjects.All(subject => !row.StartsWith(subject.Name + "\t", StringComparison.Ordinal))).ToList() : [];
        foreach (var subject in subjects)
        {
            subject.Reset();
            Tables[table](subject, runs, (name, side, run, sample) =>
            {
                var row = string.Join('\t', [subject.Name, name, side, run.ToString(), .. new[] { sample.Wall, sample.Cpu, sample.Later, sample.Idle, sample.Jit, sample.Methods, sample.Pause }.Select(value => value.ToString("0"))]);
                Console.WriteLine(row);
                rows.Add(row);
            });
            subject.Reset();
        }
        new Sfah("now").Stop();
        File.WriteAllText(file, string.Join('\n', [Header, .. rows]) + "\n");
        Provenance.Write([file], "dotnet run --file profiling/firstcheck/run.cs -- " + command, subjects.Select(subject => (subject.Name, subject.Source)),
            [("sdk", Setup.Sdk), ("runs", runs.ToString()), ("memory_budget_mb", "6000")], ["src", "worker", "roslyn", "scripts/precompile.cs", "scripts/lib/Precompile.cs", "profiling/firstcheck"], append: rows.Count > 0 && File.Exists(Provenance.PathOf(file)));
    }

    /// <summary>Первая проверка новым процессом. План проектов известен обеим сторонам.</summary>
    private static void Cold(Subject subject, int runs, Action<string, string, int, Sample> add)
    {
        var plan = Sfah.Plan(subject);
        for (var run = 1; run <= runs; run++)
        {
            foreach (var isGreen in new[] { true, false })
            {
                if (isGreen)
                    subject.Reset();
                else
                    subject.Break();
                var name = isGreen ? "green" : "one error";
                foreach (var side in run % 2 == 0 ? (string[])["stock", "before", "now"] : ["now", "before", "stock"])
                {
                    if (side == "stock")
                    {
                        add(name, side, run, Stock.Check(subject, plan, s_cores, 1, isGreen)[0]);
                        continue;
                    }
                    var sfah = new Sfah(side);
                    sfah.Stop();
                    Sfah.Forget();
                    add(name, side, run, sfah.Settle(sfah.Check(subject.Root, subject.Target, isGreen)));
                    sfah.Stop();
                }
            }
        }
    }

    /// <summary>
    /// Первая проверка кода в прогретом процессе. Нашего воркера греет sfah check --no-cache: он не оставляет ни ответов, ни корней,
    /// ни общих метаданных, поэтому следующая обычная проверка действительно первая. Стоковая сторона повторяет одно и то же
    /// и метаданные держит общими, как сервер компиляции, но перед последним повтором забывает их.
    /// </summary>
    private static void Warm(Subject subject, int runs, Action<string, string, int, Sample> add)
    {
        const int Repeats = 5;
        var plan = Sfah.Plan(subject);
        for (var run = 1; run <= (subject.Name == "orchard" ? Math.Min(runs, 3) : runs); run++)
        {
            if (run % 2 == 1)
                RunStock(run);
            // Стоковый компилятор работает с динамическим PGO, а у нас оно выключено ради холодной проверки. Здесь видна цена.
            foreach (var (side, environment) in new[] { ("now", ""), ("pgo", "DOTNET_TieredPGO=1") })
            {
                var sfah = new Sfah(side == "pgo" ? "now" : side, environment);
                sfah.Stop();
                Sfah.Forget();
                for (var i = 1; i < Repeats; i++)
                    add("full check without the cache, " + (i == 1 ? "cold" : "warm"), side, run, sfah.Check(subject.Root, subject.Target, isFull: true));
                add("first check, warm process", side, run, sfah.Check(subject.Root, subject.Target));
                sfah.Stop();
            }
            if (run % 2 == 0)
                RunStock(run);
        }

        void RunStock(int run)
        {
            var samples = Stock.Check(subject, plan, s_cores, Repeats);
            for (var i = 0; i < Repeats; i++)
                add(i == Repeats - 1 ? "first check, warm process" : "full check without the cache, " + (i == 0 ? "cold" : "warm"), "stock", run, samples[i]);
        }
    }

    /// <summary>
    /// Первая проверка в прогретом процессе по стадиям и проектам: сток, наш воркер и он же без связывания тел впрок. У обеих сторон
    /// показано и другое значение PGO: код, собранный с ним, быстрее. Прогрев тот же, что в таблице warm.
    /// </summary>
    private static void Phases(Subject subject, int runs, Action<string, string, int, Sample> add)
    {
        const int Repeats = 4;
        var plan = Sfah.Plan(subject);
        (string Side, Func<Sample> Check)[] sides =
        [
            ("stock", () => Stock("")), ("now", () => Ours("now", "")), ("one thread", () => Ours("noahead", "")),
            ("pgo", () => Ours("now", "DOTNET_TieredPGO=1")), ("stock without PGO", () => Stock("DOTNET_TieredPGO=0")),
        ];
        for (var run = 1; run <= runs; run++)
        {
            foreach (var (side, check) in run % 2 == 1 ? sides : sides.Reverse())
            {
                File.Delete(Sfah.Trace);
                add("whole", side, run, check());
                var lines = File.ReadLines(Sfah.Trace).Select(line => line.Split('\t')).ToList();
                var last = lines[lines.FindLastIndex(parts => parts[0] == "begin")..];
                var stages = last.Where(parts => parts[0] == "stage" && parts[2] is "read" or "generate" or "declare" or "bodies" or "reference")
                    .Select(parts => (Project: Path.GetFileNameWithoutExtension(parts[1]), Stage: parts[2], Wall: double.Parse(parts[4]) - double.Parse(parts[3]))).ToList();
                foreach (var stage in stages.GroupBy(stage => stage.Stage))
                    add("all projects: " + stage.Key, side, run, new Sample(stage.Sum(part => part.Wall), 0));
                // Мелких проектов сотни, на время они не влияют.
                foreach (var part in stages.Where(stage => stage.Wall >= 1000))
                    add($"{part.Project}: {part.Stage}", side, run, new Sample(part.Wall, 0));
                foreach (var generator in last.Where(parts => parts[0] == "generator").GroupBy(parts => parts[2].Split('.')[^1]).Where(group => group.Sum(parts => double.Parse(parts[3])) >= 100))
                    add("generator " + generator.Key, side, run, new Sample(generator.Sum(parts => double.Parse(parts[3])), 0));
            }
        }

        Sample Stock(string environment) => global::Stock.Check(subject, plan, s_cores, Repeats, environment: environment, isTraced: true)[^1];

        Sample Ours(string side, string environment)
        {
            var sfah = new Sfah(side, environment);
            sfah.Stop();
            Sfah.Forget();
            for (var i = 1; i < Repeats; i++)
                sfah.Check(subject.Root, subject.Target, isFull: true, isTraced: true);
            var sample = sfah.Check(subject.Root, subject.Target, isTraced: true) with { Idle = Sfah.Peak() };
            sfah.Stop();
            return sample;
        }
    }

    /// <summary>Каждый случай, в котором агент ждёт ответа.</summary>
    private static void Cases(Subject subject, int runs, Action<string, string, int, Sample> add)
    {
        var sfah = new Sfah("now");
        var fresh = subject.Root + "-fresh";
        for (var run = 1; run <= runs; run++)
        {
            Sample Check(string root) => sfah.Check(root, subject.Target);
            void Settled(string name, Sample sample) => add(name, "now", run, sfah.Settle(sample));

            subject.Reset();
            sfah.Stop();
            Sfah.Forget(everything: true);
            Settled("first ever, with MSBuild", Check(subject.Root));
            sfah.Stop();
            Settled("restart, unchanged", Check(subject.Root));
            foreach (var (name, edit) in new (string, Action<int>)[] { ("body edit", subject.EditBody), ("body edit in a big type", subject.EditWide), ("API edit in a base project", subject.EditApi) })
            {
                sfah.Stop();
                edit(run * 10);
                Settled("restart, " + name, Check(subject.Root));
                subject.Reset();
                Check(subject.Root);
                sfah.Settle(new Sample(0, 0));
                edit(run * 10 + 1);
                Settled(name, Check(subject.Root));
                subject.Reset();
                Check(subject.Root);
            }

            if (Directory.Exists(fresh))
                Directory.Delete(fresh, recursive: true);
            Setup.Copy(subject.Root, fresh, fresh: true);
            Settled("new worktree", Check(fresh));
            var elsewhere = subject with { Name = subject.Name + "-fresh" };
            subject.EditBody(run * 10 + 2);
            File.Copy(Path.Combine(subject.Root, subject.Body.File), Path.Combine(elsewhere.Root, subject.Body.File), overwrite: true);
            subject.Reset();
            Settled("new worktree, body edit", Check(fresh));
            Directory.Delete(fresh, recursive: true);

            // Ветка с правкой объявления и правками тел в других файлах.
            subject.EditApi(run * 10 + 3);
            var api = File.ReadAllText(Path.Combine(subject.Root, subject.Api.File));
            subject.EditWide(run * 10 + 3);
            File.WriteAllText(Path.Combine(subject.Root, subject.Api.File), api);
            Settled("branch switch", Check(subject.Root));
            subject.Reset();
            Settled("branch switch back", Check(subject.Root));
        }
        sfah.Stop();
    }

    private static void Factors(Subject subject, int runs, Action<string, string, int, Sample> add)
    {
        if (subject.Name == "orchard")
            return;
        Sfah.Plan(subject);
        for (var run = 1; run <= runs; run++)
        {
            foreach (var (name, side, environment, cores) in run % 2 == 0 ? s_factors.Reverse() : s_factors)
            {
                var sfah = new Sfah(side, environment, cores);
                sfah.Stop();
                Sfah.Forget();
                add(name, side, run, sfah.Check(subject.Root, subject.Target, isTraced: true));
                sfah.Stop();
            }
        }
    }

    /// <summary>Расчёт для других машин по записи, где проекты шли по одному. Считает profiling/schedule.cs.</summary>
    private static void Calculated(Subject subject, int runs, Action<string, string, int, Sample> add)
    {
        var sfah = new Sfah("now", "SFAH_PARALLEL=1");
        var cases = new (string Name, Action Edit)[] { ("first check", () => Sfah.Forget()), ("restart, body edit in a big type", () => subject.EditWide(7)), ("restart, API edit in a base project", () => subject.EditApi(7)) };
        Sfah.Plan(subject);
        foreach (var (name, edit) in cases)
        {
            subject.Reset();
            sfah.Check(subject.Root, subject.Target);
            sfah.Settle(new Sample(0, 0));
            sfah.Stop();
            edit();
            var watch = sfah.Check(subject.Root, subject.Target, isTraced: true);
            sfah.Stop();
            using var process = Process.Start(new ProcessStartInfo("dotnet", ["run", "--file", Path.Combine(Provenance.Root, "profiling/schedule.cs"), "--", Sfah.Trace, "--cores", s_cores.ToString()]) { RedirectStandardOutput = true })!;
            var row = process.StandardOutput.ReadToEnd().Split('\n').Last(line => line.Contains("тела позже объявлений", StringComparison.Ordinal));
            process.WaitForExit();
            var seconds = Regex.Matches(row, @"(\d+\.\d) \(").Select(match => double.Parse(match.Groups[1].Value)).ToArray();
            foreach (var (cores, value) in new[] { "1", "2", "4", "8", "12", "8+4" }.Zip(seconds))
                add(name, cores + " cores", 1, new Sample(value * 1000, watch.Cpu));
            // Проекты шли по одному, поэтому процессорное время стадии действительно её.
            var stages = File.ReadLines(Sfah.Trace).Select(line => line.Split('\t')).Where(parts => parts[0] == "stage" && parts[2] != "wait")
                .Select(parts => (Project: Path.GetFileNameWithoutExtension(parts[1]), Stage: parts[2], Wall: double.Parse(parts[4]) - double.Parse(parts[3]), Cpu: double.Parse(parts[5]))).ToArray();
            foreach (var stage in stages.GroupBy(stage => stage.Stage))
                add(name, "stage " + stage.Key, 1, new Sample(stage.Sum(part => part.Wall), stage.Sum(part => part.Cpu)));
            var longest = stages.Where(stage => stage.Stage == "generate").GroupBy(stage => stage.Project).MaxBy(group => group.Sum(part => part.Wall))!;
            add(name, $"generators of {longest.Key}, {longest.Count()} runs", 1, new Sample(longest.Sum(part => part.Wall), longest.Sum(part => part.Cpu)));
        }
    }
}
