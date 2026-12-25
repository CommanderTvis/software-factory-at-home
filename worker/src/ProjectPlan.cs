using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sfah.Worker;

/// <summary>Одна компиляция: проект в одном target framework. Пути внутри worktree записаны через метку корня.</summary>
internal sealed record PlannedProject
{
    public required string Project { get; init; }
    public required string Framework { get; init; }
    public required string[] Args { get; init; }

    /// <summary>Пути, по которым на результат проекта ссылаются другие проекты.</summary>
    public required string[] Outputs { get; init; }

    /// <summary>Файлы из obj, которые создал MSBuild. В новом worktree их ещё нет, поэтому содержимое хранится в плане.</summary>
    public required Dictionary<string, string> Generated { get; init; }

    /// <summary>
    /// Хеши файлов проекта, если часть кода создали не стандартные цели SDK, а генератор вроде protobuf:
    /// его результат зависит от содержимого файлов, которых нет в аргументах csc.
    /// </summary>
    public required Dictionary<string, string> CodegenInputs { get; init; }
}

internal sealed record ProjectPlan
{
    public required PlannedProject[] Projects { get; init; }

    /// <summary>Ошибки MSBuild в проектах, которых поэтому нет в плане.</summary>
    public string Errors { get; init; } = "";
}

[JsonSerializable(typeof(ProjectPlan))]
internal sealed partial class PlanJson : JsonSerializerContext;

/// <summary>
/// Аргументы csc для всех проектов решения. Их сообщает сам MSBuild. Ответ хранится, пока не изменились
/// проектные файлы или набор файлов, и подходит любому worktree с тем же содержимым.
/// </summary>
internal sealed class ProjectPlans(string directory, string dotnet, string sdkVersion, FileHashes hashes, int parallelism)
{
    private const string Format = "5";
    private const string RootMark = "{sfah-root}";

    private static readonly HashSet<string> SkippedDirectories =
        new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", "artifacts", "TestResults" };

    private readonly Lock _guard = new();
    // Семафоры, а не блокировки: отменённый запрос не должен дожидаться чужого MSBuild.
    private readonly SemaphoreSlim _msbuild = new(1);
    private readonly Dictionary<string, SemaphoreSlim> _captures = [];

    public (ProjectPlan? Plan, string Error) Get(string target, string root, string configuration, bool refresh, CancellationToken cancellationToken)
    {
        var key = GetKey(target, root, configuration);
        var path = Path.Combine(directory, "plans", key + ".json");
        SemaphoreSlim capture;
        lock (_guard)
        {
            if (!_captures.TryGetValue(key, out capture!))
                _captures[key] = capture = new SemaphoreSlim(1);
        }

        // Тридцать новых worktree спрашивают об одном и том же решении: MSBuild запускается один раз.
        capture.Wait(cancellationToken);
        try
        {
            if (!refresh && TryLoad(path, root) is { } known)
                return (known, "");
            ProjectPlan? plan;
            string error;
            // Разные решения тоже ждут друг друга: память процессов MSBuild в бюджет воркера не входит.
            _msbuild.Wait(cancellationToken);
            try
            {
                (plan, error) = Capture(target, root, configuration, cancellationToken);
            }
            finally
            {
                _msbuild.Release();
            }
            if (plan is null)
                return (null, error);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var partial = $"{path}.{Guid.NewGuid():N}";
            File.WriteAllBytes(partial, JsonSerializer.SerializeToUtf8Bytes(plan, PlanJson.Default.ProjectPlan));
            File.Move(partial, path, overwrite: true);
            return (plan, "");
        }
        finally
        {
            capture.Release();
        }
    }

    public static string Expand(string value, string root) => value.Replace(RootMark, root, StringComparison.Ordinal);

    private ProjectPlan? TryLoad(string path, string root)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var plan = JsonSerializer.Deserialize(File.ReadAllBytes(path), PlanJson.Default.ProjectPlan)!;
            var fresh = plan.Projects.SelectMany(p => p.CodegenInputs).All(input =>
                Expand(input.Key, root) is var file && File.Exists(file) && hashes.Get(file).Hash == input.Value);
            return fresh ? plan : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string GetKey(string target, string root, string configuration)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\n"));

        Add(Format);
        Add(sdkVersion);
        Add(Path.GetRelativePath(root, target));
        Add(configuration);
        foreach (var file in Files(root).Order(StringComparer.Ordinal))
        {
            Add(Path.GetRelativePath(root, file));
            if (IsProjectFile(file))
                Add(hashes.Get(file).Hash);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..40];
    }

    private static bool IsProjectFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".props" or ".targets" or ".proj" or ".projitems" or ".sln" or ".slnx" or ".slnf" or ".rsp"
        || Path.GetFileName(path).ToLowerInvariant() is "global.json" or "nuget.config" or "packages.lock.json";

    private static IEnumerable<string> Files(string start)
    {
        var pending = new Stack<string>([start]);
        while (pending.TryPop(out var current))
        {
            foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos())
            {
                // В основном репозитории .git — папка, в worktree — файл. Содержимое проекта от этого не меняется.
                if (entry is FileInfo)
                {
                    if (entry.Name != ".git")
                        yield return entry.FullName;
                }
                else if (!entry.Name.StartsWith('.') && !SkippedDirectories.Contains(entry.Name) && entry.LinkTarget is null)
                    pending.Push(entry.FullName);
            }
        }
    }

    private (ProjectPlan? Plan, string Error) Capture(string target, string root, string configuration, CancellationToken cancellationToken)
    {
        var output = Directory.CreateTempSubdirectory("sfah-capture-").FullName;
        try
        {
            var targets = Path.Combine(AppContext.BaseDirectory, "sfah-capture.targets");
            var start = CompilerHost.Tool(dotnet, Path.GetDirectoryName(target)!);
            foreach (var argument in new[]
                     {
                         "msbuild", target, "-restore", "-target:SfahCapture", "-maxCpuCount:" + parallelism, "-nodeReuse:false", "-nologo", "-verbosity:quiet",
                         "-property:Configuration=" + configuration,
                         "-property:SfahCaptureDir=" + output,
                         "-property:SfahDisabled=true",
                         "-property:CustomAfterMicrosoftCommonTargets=" + targets,
                         "-property:CustomAfterMicrosoftCommonCrossTargetingTargets=" + Path.ChangeExtension(targets, null) + "-cross.targets",
                         "-property:DesignTimeBuild=true", "-property:BuildProjectReferences=false",
                         "-property:SkipCompilerExecution=true", "-property:ProvideCommandLineArgs=true",
                     })
                start.ArgumentList.Add(argument);

            var (exitCode, log, errors) = CompilerHost.Execute(start, cancellationToken);
            var files = Directory.GetFiles(output, "*.txt");
            if (files.Length == 0)
                return (null, $"MSBuild не смог подготовить проекты (код {exitCode})\n{log}{errors}".TrimEnd() + "\n");

            var projects = files.Select(file => ParseCapture(File.ReadAllLines(file), root))
                .Where(project => project is not null)
                // Проект, на который ссылаются с разными глобальными свойствами, MSBuild может обойти несколько раз.
                .DistinctBy(project => (project!.Project, project.Framework))
                .OrderBy(project => project!.Project, StringComparer.Ordinal).ThenBy(project => project!.Framework, StringComparer.Ordinal);
            var problems = exitCode == 0 ? "" : string.Concat(log.Split('\n')
                .Where(line => line.Contains("error", StringComparison.OrdinalIgnoreCase)).Select(line => line.Trim()).Distinct()
                .Select(line => line.Replace(root, RootMark, StringComparison.Ordinal) + "\n"));
            if (exitCode != 0 && problems.Length == 0)
                problems = $"MSBuild завершился с кодом {exitCode}\n";
            return (new ProjectPlan { Projects = [.. projects!], Errors = problems }, "");
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    private PlannedProject? ParseCapture(string[] lines, string root)
    {
        var values = lines.Select(line => line.Split('\t')).Where(parts => parts.Length >= 2)
            .ToLookup(parts => parts[0], parts => parts[1..]);
        var args = values["arg"].Select(parts => string.Join('\t', parts)).ToList();
        if (args.Count == 0)
            return null;

        var project = values["project"].First()[0];
        var directory = Path.GetDirectoryName(project)!;
        // Ссылку на проект, который ещё не собран, MSBuild из аргументов убирает. Она возвращается: воркер подставит свою сборку.
        var known = args.Where(IsReference).Select(arg => ReferencePath(arg)).ToHashSet(StringComparer.Ordinal);
        foreach (var reference in values["reference"])
        {
            // Компилятор получает ссылочную сборку, если проект её создаёт.
            var path = Path.GetFullPath(reference.ElementAtOrDefault(1) is { Length: > 0 } assembly ? assembly : reference[0], directory);
            if (known.Contains(path) || !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                continue;
            var aliases = reference.ElementAtOrDefault(2) is { Length: > 0 } names && names != "global" ? names + "=" : "";
            args.Add($"/reference:{aliases}{path}");
        }

        string Portable(string value) => value.Replace(root, RootMark, StringComparison.Ordinal);
        var intermediate = values["intermediate"].First()[0];
        var generated = new Dictionary<string, string>();
        var custom = false;
        foreach (var path in args.Select(arg => InputPath(arg, directory)).OfType<string>().Distinct())
        {
            if (!path.StartsWith(intermediate, StringComparison.Ordinal) || !File.Exists(path))
                continue;
            generated[Portable(path)] = Portable(File.ReadAllText(path));
            custom |= path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !IsStandardGenerated(Path.GetFileName(path));
        }

        return new PlannedProject
        {
            Project = Portable(project),
            Framework = values["framework"].FirstOrDefault()?[0] ?? "",
            Args = [.. args.Select(Portable)],
            Outputs = [.. values["output"].Select(parts => Portable(Path.GetFullPath(parts[0], directory))).Distinct()],
            Generated = generated,
            CodegenInputs = custom
                ? Files(directory).Where(file => Path.GetExtension(file).ToLowerInvariant() is not (".cs" or ".md"))
                    .ToDictionary(Portable, file => hashes.Get(file).Hash)
                : [],
        };
    }

    private static bool IsStandardGenerated(string name) =>
        name.EndsWith(".AssemblyInfo.cs", StringComparison.Ordinal) || name.EndsWith(".AssemblyAttributes.cs", StringComparison.Ordinal)
        || name.EndsWith(".GlobalUsings.g.cs", StringComparison.Ordinal) || name.EndsWith("ApplicationPartsAssemblyInfo.cs", StringComparison.Ordinal);

    public static bool IsReference(string arg) =>
        arg.StartsWith("/reference:", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("/link:", StringComparison.OrdinalIgnoreCase);

    public static bool IsAnalyzer(string arg) => arg.StartsWith("/analyzer:", StringComparison.OrdinalIgnoreCase);

    /// <summary>Путь из <c>/reference:путь</c> или <c>/reference:псевдоним=путь</c>.</summary>
    public static string ReferencePath(string arg)
    {
        var value = arg[(arg.IndexOf(':') + 1)..];
        var equals = value.IndexOf('=');
        if (equals > 0 && value.AsSpan(0, equals).IndexOfAny('/', '\\') < 0)
            value = value[(equals + 1)..];
        return value.Trim('"');
    }

    private static string? InputPath(string arg, string directory)
    {
        if (!arg.StartsWith('/') || Path.IsPathRooted(arg) && File.Exists(arg))
            return Path.GetFullPath(arg.Trim('"'), directory);
        return arg.StartsWith("/analyzerconfig:", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("/additionalfile:", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFullPath(arg[(arg.IndexOf(':') + 1)..].Trim('"'), directory)
            : null;
    }
}
