// План решения после случайных операций с файлами против плана, который MSBuild делает заново.
// Компиляции здесь нет: проверяется только сам план, поэтому шагов за то же время получается гораздо больше.
//
//   plans --workers папка --sdk версия --solution путь --cache папка [--seed 1] [--steps 50] [--batch 3] [--no-verify]
//
// Папка решения должна быть отдельной копией: операции меняют её и в конце возвращают как было.

using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

string Option(string name, string? fallback = null) =>
    Array.IndexOf(args, "--" + name) is >= 0 and var at && at + 1 < args.Length ? args[at + 1] : fallback ?? throw new ArgumentException($"не задан --{name}");

var workers = Path.GetFullPath(Path.Combine(Option("workers"), "roslyn-" + Option("sdk")));
var solution = Path.GetFullPath(Option("solution"));
var root = Path.GetDirectoryName(solution)!;
var seed = int.Parse(Option("seed", "1"));
var steps = int.Parse(Option("steps", "50"));
var batch = int.Parse(Option("batch", "3"));
var verify = !args.Contains("--no-verify");
var dotnet = Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator).Select(p => Path.Combine(p, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")).First(File.Exists);

// Без этого dotnet взял бы самый новый SDK, а не тот, для которого собран воркер. Целей новее себя он не знает.
var pin = Path.Combine(root, "global.json");
var settings = File.Exists(pin) ? JsonNode.Parse(File.ReadAllText(pin))!.AsObject() : [];
settings["sdk"] = new JsonObject { ["version"] = Option("sdk"), ["rollForward"] = "disable" };
File.WriteAllText(pin, settings.ToJsonString());
var major = int.Parse(Option("sdk").Split('.')[0]);
foreach (var project in Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories))
{
    var text = File.ReadAllText(project);
    var known = Regex.Replace(text, @";net(\d+)\.0(?=[;<])", match => int.Parse(match.Groups[1].Value) > major ? "" : match.Value);
    if (known != text)
        File.WriteAllText(project, known);
}
if (verify)
    Environment.SetEnvironmentVariable("SFAH_VERIFY_INCREMENTAL", "1");
AssemblyLoadContext.Default.Resolving += (context, name) =>
    Path.Combine(workers, name.Name + ".dll") is var path && File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
var worker = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(workers, "sfah-worker-roslyn.dll"));
var hashes = Activator.CreateInstance(worker.GetType("Sfah.Worker.FileHashes")!, nonPublic: true)!;
// Компиляций здесь нет, поэтому памяти хватает всегда, а ядра целиком достаются узлам MSBuild.
var slots = Activator.CreateInstance(worker.GetType("Sfah.Worker.Slots")!, Environment.ProcessorCount, 0, (Func<int, int, bool>)((_, _) => true))!;
var plans = Activator.CreateInstance(worker.GetType("Sfah.Worker.ProjectPlans")!, Path.GetFullPath(Option("cache")), dotnet, Option("sdk"), hashes, slots)!;
var get = plans.GetType().GetMethod("Get")!;

(object? Plan, string Error, double Seconds) Get()
{
    var watch = Stopwatch.StartNew();
    var result = get.Invoke(plans, [solution, root, Option("configuration", "Debug"), false, CancellationToken.None])!;
    var plan = result.GetType().GetField("Item1")!.GetValue(result);
    return (plan, (string)result.GetType().GetField("Item2")!.GetValue(result)!, watch.Elapsed.TotalSeconds);
}

string[] Projects(object plan) => (string[])[.. ((object[])plan.GetType().GetProperty("Projects")!.GetValue(plan)!).Select(p => ((string)p.GetType().GetProperty("Project")!.GetValue(p)!).Replace("{sfah-root}", root))];
string Errors(object plan) => (string)plan.GetType().GetProperty("Errors")!.GetValue(plan)!;

var first = Get();
if (first.Plan is null || Errors(first.Plan).Length > 0)
{
    Console.WriteLine($"исходный план не получился: {first.Error}{(first.Plan is null ? "" : Errors(first.Plan))}");
    return 2;
}
var projects = Projects(first.Plan).Distinct().ToArray();
var changes = new Changes(root, projects, new Random(seed));
Console.WriteLine($"исходный план: {first.Seconds:0.0} с, проектов {projects.Length}, seed {seed}");

var failed = 0;
try
{
    for (var step = 1; step <= steps; step++)
    {
        var done = Enumerable.Range(0, changes.Random.Next(1, batch + 1)).Select(_ => changes.Next()).ToArray();
        // Метка времени у файлов, записанных только что, ненадёжна, и воркер каждый раз читает их заново. Это нормальный путь.
        var (plan, error, seconds) = Get();
        var ok = plan is not null && Errors(plan).Length == 0;
        // Красный план верен, если MSBuild с этим согласен: воркер сверил их сам. Плана может не быть совсем, если
        // от всего решения отказался MSBuild, например из-за ссылок по кругу. Дальше идём от исправного решения.
        var agreed = plan is not null || error.StartsWith("MSBuild не смог подготовить проекты", StringComparison.Ordinal);
        Console.WriteLine($"{step,4} {(ok ? "  " : agreed ? "кр" : "!!")} {seconds,6:0.00} с  {(plan is null ? "" : plan.GetType().GetProperty("Origin")!.GetValue(plan))} | {string.Join("; ", done)}");
        if (!agreed)
        {
            failed++;
            Console.WriteLine(error);
        }
        if (!ok)
            changes.Undo();
    }
}
finally
{
    changes.Undo();
}
Console.WriteLine(failed == 0 ? $"расхождений нет, шагов {steps}" : $"расхождений {failed} из {steps}, seed {seed}");
return failed == 0 ? 0 : 1;

/// <summary>Случайные операции. Прежнее содержимое запоминается, чтобы вернуть папку как была.</summary>
internal sealed class Changes(string root, string[] projects, Random random)
{
    private readonly Dictionary<string, byte[]?> _before = new(StringComparer.Ordinal);
    private int _count;

    public Random Random => random;

    public string Next()
    {
        var project = projects[random.Next(projects.Length)];
        var directory = Path.GetDirectoryName(project)!;
        for (;;)
        {
            var text = random.Next(100) switch
            {
                < 22 => Add(Path.Combine(Folder(directory), Name() + ".cs"), Code()),
                < 30 => Add(Path.Combine(directory, "New" + ++_count, "Deep", Name() + ".cs"), Code()),
                < 44 => Delete(Pick(directory, "*.cs")),
                < 58 => Move(Pick(directory, "*.cs"), Path.Combine(Folder(directory), Name() + ".cs")),
                // Переезд в другой проект.
                < 64 => Move(Pick(directory, "*.cs"), Path.Combine(Path.GetDirectoryName(projects[random.Next(projects.Length)])!, Name() + ".cs")),
                // Папки с особым смыслом: точка в начале, bin и obj, вложенные папки с такими же именами, wwwroot.
                < 70 => Add(Path.Combine(directory, new[] { "bin", "obj", ".hidden", "Inner/bin", "Inner/obj", "wwwroot", "artifacts", "TestResults", "Inner/node_modules", "Properties" }[random.Next(10)], Name() + ".cs"), Code()),
                < 73 => Add(Path.Combine(directory, Name() + new[] { ".CS", ".csx", ".g.cs", ".razor.cs", " space.cs", "[1].cs", "%20.cs", ".cs.bak" }[random.Next(8)]), Code()),
                < 78 => Add(Path.Combine(Folder(directory), Name() + new[] { ".json", ".md", ".txt", ".resx", ".config", ".js" }[random.Next(6)]), "{}"),
                < 81 => Add(Path.Combine(Folder(directory), Name() + new[] { ".cshtml", ".razor", ".cshtml.css" }[random.Next(3)]), "text"),
                < 85 => Add(Path.Combine(Folder(directory), ".editorconfig"), "[*.cs]\nindent_size = 4\n"),
                < 87 => Delete(Pick(directory, "*.*")),
                < 92 => Property(project),
                < 94 => Item(project),
                < 96 => Reference(project),
                < 97 => Add(Path.Combine(directory, new[] { "Directory.Build.props", "Directory.Build.targets" }[random.Next(2)]), "<Project><PropertyGroup><NoWarn>$(NoWarn);CS0168</NoWarn></PropertyGroup></Project>"),
                < 98 => Add(Path.Combine(directory, "Unrelated.props"), "<Project />"),
                < 99 => Add(Path.Combine(root, Name() + ".cs"), Code()),
                _ => Revert(),
            };
            if (text is not null)
                return text;
        }
    }

    public void Undo()
    {
        foreach (var path in _before.Keys.ToArray())
            Restore(path);
    }

    private string Name() => "Random" + ++_count;

    private string Code() => $"namespace Random.Files; internal static class C{++_count} {{ }}\n";

    private string Folder(string directory)
    {
        var all = Tracked(directory, "*").Select(file => Path.GetDirectoryName(file)!).Distinct().ToArray();
        return all.Length == 0 ? directory : all[random.Next(all.Length)];
    }

    private static IEnumerable<string> Tracked(string directory, string pattern) => !Directory.Exists(directory) ? [] :
        new DirectoryInfo(directory).EnumerateFiles(pattern, SearchOption.AllDirectories).Select(file => file.FullName)
            .Where(file => !Path.GetRelativePath(directory, file).Split(Path.DirectorySeparatorChar).SkipLast(1).Any(part => part is "bin" or "obj" or "node_modules" || part.StartsWith('.')))
            .Order(StringComparer.Ordinal);

    private string? Pick(string directory, string pattern)
    {
        var files = Tracked(directory, pattern).Where(file => !file.EndsWith("proj", StringComparison.Ordinal)).ToArray();
        return files.Length == 0 ? null : files[random.Next(files.Length)];
    }

    private void Remember(string path) => _before.TryAdd(path, File.Exists(path) ? File.ReadAllBytes(path) : null);

    private string? Add(string path, string content)
    {
        if (File.Exists(path))
            return null;
        Remember(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return "+" + Path.GetRelativePath(root, path);
    }

    private string? Delete(string? path)
    {
        if (path is null)
            return null;
        Remember(path);
        File.Delete(path);
        return "-" + Path.GetRelativePath(root, path);
    }

    private string? Move(string? from, string to)
    {
        if (from is null || File.Exists(to))
            return null;
        Remember(from);
        Remember(to);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to);
        return $"{Path.GetRelativePath(root, from)} → {Path.GetRelativePath(root, to)}";
    }

    private string? Insert(string project, string text)
    {
        var content = File.ReadAllText(project);
        var end = content.LastIndexOf("</Project>", StringComparison.Ordinal);
        if (end < 0)
            return null;
        Remember(project);
        File.WriteAllText(project, content[..end] + text + "\n" + content[end..]);
        return $"{Path.GetFileName(project)}: {text}";
    }

    private string? Property(string project) => Insert(project, random.Next(5) switch
    {
        0 => $"<PropertyGroup><DefineConstants>$(DefineConstants);R{++_count}</DefineConstants></PropertyGroup>",
        1 => $"<PropertyGroup><NoWarn>$(NoWarn);CS{random.Next(1000, 9999)}</NoWarn></PropertyGroup>",
        2 => "<PropertyGroup><LangVersion>preview</LangVersion></PropertyGroup>",
        3 => $"<PropertyGroup><AssemblyName>Renamed{++_count}</AssemblyName></PropertyGroup>",
        _ => $"<!-- {++_count} -->",
    });

    private string? Item(string project)
    {
        var directory = Path.GetDirectoryName(project)!;
        var other = Path.GetRelativePath(directory, Path.GetDirectoryName(projects[random.Next(projects.Length)])!);
        var file = Pick(directory, "*.cs") is { } picked ? Path.GetRelativePath(directory, picked) : "Missing.cs";
        return Insert(project, "<ItemGroup>" + random.Next(6) switch
        {
            0 => $"<Compile Remove=\"{file}\" />",
            1 => "<Compile Remove=\"New*/**\" />",
            2 => $"<Compile Include=\"{other}\\Random*.cs\" Link=\"Linked\\%(Filename).cs\" />",
            3 => "<Compile Include=\"$(MSBuildThisFileDirectory)..\\Shared\\**\\*.cs\" Exclude=\"..\\Shared\\Inner\\**\" />",
            4 => "<Special Include=\"Random*.cs\" /><Compile Remove=\"@(Special)\" />",
            _ => "<Compile Include=\"Late.cs\" Condition=\"Exists('Late.cs') and '$(EnableDefaultCompileItems)' == 'false'\" />",
        } + "</ItemGroup>");
    }

    private string? Reference(string project)
    {
        var other = projects[random.Next(projects.Length)];
        var text = File.ReadAllText(project);
        // Ссылка наугад часто даёт цикл или несовместимый target framework: красный план тоже нужно сверить.
        return random.Next(2) == 0 && text.IndexOf("<ProjectReference ", StringComparison.Ordinal) is >= 0 and var at && text.IndexOf("/>", at, StringComparison.Ordinal) is > 0 and var end
            ? Replace(project, text[..at] + text[(end + 2)..], text[at..(end + 2)])
            : other == project ? null : Insert(project, $"<ItemGroup><ProjectReference Include=\"{Path.GetRelativePath(Path.GetDirectoryName(project)!, other)}\" /></ItemGroup>");
    }

    private string Replace(string project, string content, string removed)
    {
        Remember(project);
        File.WriteAllText(project, content);
        return $"{Path.GetFileName(project)}: без {removed}";
    }

    private string? Revert()
    {
        if (_before.Count == 0)
            return null;
        var path = _before.Keys.Order(StringComparer.Ordinal).ElementAt(random.Next(_before.Count));
        Restore(path);
        return "как было: " + Path.GetRelativePath(root, path);
    }

    private void Restore(string path)
    {
        if (_before[path] is { } content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
        }
        else
        {
            File.Delete(path);
            // Пустые папки тоже видны условиям Exists.
            for (var directory = Path.GetDirectoryName(path)!; directory.Length > root.Length && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any(); directory = Path.GetDirectoryName(directory)!)
                Directory.Delete(directory);
        }
        _before.Remove(path);
    }
}
