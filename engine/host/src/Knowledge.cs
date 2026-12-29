using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Build.Execution;

namespace Sfah.Engine;

/// <summary>
/// Что известно о задачах и целях SDK. Незнакомое имя безопасно: файл, который ему передали, считается прочитанным, и его правка
/// выполняет цели заново. При выходе нового SDK этот список сверяется с его исходниками.
/// </summary>
internal static partial class Knowledge
{
    /// <summary>Задачам важны имена файлов. У сборок некоторые из них читают ещё имя, версии и ссылки: их сверяет движок.</summary>
    private static readonly FrozenSet<string> NameOnly = new[]
    {
        "AssignCulture", "AssignTargetPath", "CallTarget", "CheckForDuplicateItems", "CheckForDuplicateFrameworkReferences", "CheckForUnsupportedWinMDReferences",
        "CombineTargetFrameworkInfoProperties", "ConvertToAbsolutePath", "CreateAppHost", "CreateItem", "Csc", "Error", "FindAppConfigFile", "FindAssembliesWithReferencesTo", "FindUnderPath",
        "GenerateDepsFile", "GenerateMSBuildEditorConfig", "GetAssemblyAttributes", "GetUntrackedFiles", "Hash", "JoinItems", "MakeDir", "Message", "MSBuild",
        "RemoveDuplicates", "ResolveAssemblyReference", "ApplyCssScopes", "ApplyJsModules", "DiscoverDefaultScopedCssItems", "EncodeRazorInputItem", "ResolveAllScopedCssAssets", "Telemetry", "Warning", "WriteLinesToFile",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Цели SDK, чьи входы учтены иначе: компиляция и копирование известны движку, а остальные пишут одно и то же,
    /// пока у сборки прежние имя, версии и ссылки.
    /// </summary>
    private static readonly FrozenSet<string> CoveredTargets = new[]
    {
        "CoreCompile", "_CopyOutOfDateSourceItemsToOutputDirectory", "_CreateAppHost", "GenerateBuildDependencyFile", "_GenerateCompileInputsCache",
        "_CopyAppConfigFile", "CopyFilesToOutputDirectory", "CoreGenerateSatelliteAssemblies",
    }.ToFrozenSet(StringComparer.Ordinal);

    public static bool ReadsContent(string task, bool isStock, string path, string project)
    {
        if (!isStock)
            return true;
        var name = task[(task.LastIndexOf('.') + 1)..];
        return !NameOnly.Contains(name) && !(name == "DefineStaticWebAssets" && IsRejectedAsset(path, Path.GetDirectoryName(project)!));
    }

    /// <summary>
    /// DefineStaticWebAssets получает всё содержимое проекта, а читает то, что раздаёт сервер: образцы SDK — wwwroot/**, *.razor.js, *.cshtml.js,
    /// остальное он собирает из obj и пакетов сам.
    /// </summary>
    private static bool IsRejectedAsset(string path, string directory) =>
        path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal) && Path.GetRelativePath(directory, path) is var inside
        && !inside.StartsWith("wwwroot", StringComparison.OrdinalIgnoreCase) && !inside.StartsWith("obj", StringComparison.OrdinalIgnoreCase)
        && Path.GetExtension(path).ToLowerInvariant() is not (".js" or ".css" or ".html" or ".htm" or ".ts" or ".mjs");

    private static readonly ConcurrentDictionary<string, bool> Isolated = new(StringComparer.Ordinal);

    /// <summary>
    /// Задачу без отметки MSBuildMultiThreadableTask наша сборка выполняет в отдельном процессе (TaskRouter в MSBuild). Отметка ищется
    /// во всей сборке: лишняя найденная значит только, что задача считается незнакомой, как и прежде.
    /// </summary>
    public static bool IsIsolated(string assembly) => assembly.Length > 0 && Isolated.GetOrAdd(assembly, static path => File.Exists(path) && File.ReadAllBytes(path).AsSpan().IndexOf("MSBuildMultiThreadableTask"u8) < 0);

    /// <summary>Сборку из этого параметра задача открывает, только чтобы найти тип по имени: важны открытые члены, а не содержимое.</summary>
    public static bool ReadsTypesOnly(string task, string parameter) => task == "GenerateResource" && parameter == "References";

    private const string WeaveTask = "WeaveAssemblyTask";

    /// <summary>
    /// BenchmarkDotNet запрещает встраивать методы с замерами и для этого переписывает сборку. Он читает её саму, ключ подписи и в ссылках ищет
    /// предков атрибутов. Путь он никуда не пишет. Прежние версии, без списка ссылок, могли искать их сами.
    /// </summary>
    public static bool IsStep(string task, string assembly) => task[(task.LastIndexOf('.') + 1)..] == WeaveTask && assembly.Contains("/benchmarkdotnet.annotations/", StringComparison.OrdinalIgnoreCase)
        && Weavers.GetOrAdd(assembly, static path => File.Exists(path) && File.ReadAllBytes(path).AsSpan().IndexOf("set_ReferencePaths"u8) >= 0);

    private static readonly ConcurrentDictionary<string, bool> Weavers = new(StringComparer.Ordinal);

    /// <summary>Цель, которая вызывает такую задачу. Свежую сборку она пропускает.</summary>
    public const string StepTarget = "BenchmarkDotNetWeaveAssemblies";

    /// <summary>
    /// Эти задачи смотрят только на имя, версии и ссылки сборок: одна из одинаковых файлов двух пакетов выбирает новейший, другая ищет
    /// среди ссылок netstandard.
    /// </summary>
    public static bool ReadsVersionsOnly(string task) => task is "ResolvePackageFileConflicts" or "GetDependsOnNETStandard";

    /// <summary>Те же задачи Source Link, что лежат в SDK, но из пакета: на него ссылаются старые проекты.</summary>
    private static bool IsCopyOfStock(string file) => file.Contains("/microsoft.build.tasks.git/", StringComparison.OrdinalIgnoreCase) || file.Contains("/microsoft.sourcelink.", StringComparison.OrdinalIgnoreCase);

    /// <summary>Лежит ли сборка задачи в самом dotnet.</summary>
    public static bool IsStock(string sdk, string? file) =>
        file is not null && (file.StartsWith(Path.GetFullPath(Path.Combine(sdk, "..", "..")) + Path.DirectorySeparatorChar, StringComparison.Ordinal) || IsCopyOfStock(file));

    // Хеш пути

    /// <summary>
    /// Что может незнакомая задача. Точка входа xUnit хеширует путь известным нам образом, а Nerdbank.GitVersioning считает только отпечаток ключа подписи.
    /// Две задачи из пакетов самого SDK открывают сборку, чтобы узнать, управляемый ли в ней код и какой она культуры: правка этого не меняет.
    /// </summary>
    public static TaskPowers PowersOf(string task, string assembly)
    {
        var name = task[(task.LastIndexOf('.') + 1)..];
        if (IsStep(task, assembly))
            return default;
        if (name is "ComputeManagedAssemblies" or "ComputeManagedAssembliesToCompileToNative"
            && (assembly.Contains("/microsoft.net.illink.tasks/", StringComparison.OrdinalIgnoreCase) || assembly.Contains("/microsoft.dotnet.ilcompiler/", StringComparison.OrdinalIgnoreCase)))
            return default;
        var powers = TaskCode.Of(task, assembly);
        // Эти ищут программу aspire по PATH и в домашней папке. Файлов проекта они не читают.
        if (name is "ResolveAspireCliBundle" or "ResolveAspireCliInvocation" && assembly.Contains("/aspire.hosting.apphost/", StringComparison.OrdinalIgnoreCase))
            return powers with { Reads = false };
        // Выписывает пути ссылок по спискам и project.assets.json. Сами сборки не открывает и ничего не хеширует, а кодом NuGet пользуется из SDK.
        if (name == "CollectDeclaredReferencesTask" && IsTrimmer(assembly))
            return default;
        // Эти читают только свои списки .protodep, а за protoc следят отдельно. Хешируют они папку файла .proto, см. HidesPath.
        if (IsProtobuf(assembly))
            return default;
        return name == "XunitGenerateEntryPoint" || assembly.EndsWith("/Nerdbank.GitVersioning.Tasks.dll", StringComparison.OrdinalIgnoreCase) ? powers with { Hashes = false } : powers;
    }

    private static bool IsTrimmer(string file) => file.Contains("/referencetrimmer/3.5.7/", StringComparison.OrdinalIgnoreCase);

    private static bool IsProtobuf(string assembly) => assembly.Contains("/grpc.tools/", StringComparison.OrdinalIgnoreCase) && assembly.EndsWith("/Protobuf.MSBuild.dll", StringComparison.Ordinal);

    /// <summary>Попадёт ли в имена результатов хеш полного пути: grpc.tools хеширует папку файла так, как он записан в проекте.</summary>
    public static bool HidesPath(string assembly, string parameter, string value) => IsProtobuf(assembly) && parameter == "Protobuf" && Path.IsPathRooted(value);

    private static readonly ConcurrentDictionary<(string Path, long Written), bool> HashingFiles = new();

    /// <summary>Хеширует ли что-нибудь файл проекта. ILCompiler берёт хеш имени сборки, а не пути.</summary>
    public static bool HashesInEvaluation(string file) => File.Exists(file) && !file.Contains("/microsoft.dotnet.ilcompiler/", StringComparison.OrdinalIgnoreCase) && HashingFiles.GetOrAdd((file, File.GetLastWriteTimeUtc(file).Ticks),
        static key => File.ReadAllText(key.Path) is var text && (text.Contains("StableStringHash", StringComparison.OrdinalIgnoreCase) || text.Contains("GetHashCode(", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Файл пакета xUnit v3, который создаёт точку входа с хешем пути проекта в имени.</summary>
    public static bool IsXunitEntryPoint(string file) => Path.GetFileName(file) is var name && name.StartsWith("xunit.v3.core", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".targets", StringComparison.OrdinalIgnoreCase);

    public static string XunitSpace(string project) =>
        "Xunit.AutoGenerated._" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(project)))[..9].Replace('+', 'à').Replace('/', 'á').Replace('=', 'â');

    [GeneratedRegex("[0-9a-f]{40}")]
    private static partial Regex Commit();

    public static bool HasCommit(string text) => text.Length >= 40 && Commit().IsMatch(text);

    /// <summary>Считает сама задача MSBuild: движок по этому значению проверяет, что умеет так же.</summary>
    public static string Hash(string[] items, bool ignoresCase)
    {
        var task = new Microsoft.Build.Tasks.Hash { ItemsToHash = [.. items.Select(item => new RawItem(item))], IgnoreCase = ignoresCase };
        return task.Execute() ? task.HashResult ?? "" : "";
    }

    /// <summary>То же для папки исходников из пакета: считает код самого SDK. Пусто, если он теперь устроен иначе.</summary>
    public static string ContentHash(string[] values)
    {
        var type = AppDomain.CurrentDomain.GetAssemblies().Where(assembly => assembly.GetName().Name == "Microsoft.NET.Build.Tasks").Select(assembly => assembly.GetType("Microsoft.NET.Build.Tasks.NugetContentAssetPreprocessor")).FirstOrDefault(type => type is not null);
        var method = type?.GetMethod("BuildPreprocessedContentHash", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        return method?.Invoke(null, [values.Chunk(2).ToDictionary(pair => pair[0], pair => pair[1])]) as string ?? "";
    }

    /// <summary>Строка как есть: TaskItem раскрыл бы в ней %XX.</summary>
    private sealed class RawItem(string text) : Microsoft.Build.Framework.ITaskItem
    {
        public string ItemSpec { get => text; set => throw new NotSupportedException(); }
        public System.Collections.ICollection MetadataNames => Array.Empty<string>();
        public int MetadataCount => 0;
        public System.Collections.IDictionary CloneCustomMetadata() => new Dictionary<string, string>();
        public void CopyMetadataTo(Microsoft.Build.Framework.ITaskItem destinationItem) { }
        public string GetMetadata(string metadataName) => "";
        public void RemoveMetadata(string metadataName) { }
        public void SetMetadata(string metadataName, string metadataValue) { }
    }

    public static bool IsCovered(string target, string file, bool isStock) => isStock && CoveredTargets.Contains(target)
        // Сборки стоят в Inputs, но выписывает она только их пути, см. PowersOf.
        || target == "CollectDeclaredReferences" && IsTrimmer(file);

    [GeneratedRegex(@"%\((?:(?<type>[\w-]+)\.)?(?<name>[\w-]+)\)")]
    private static partial Regex Batch();

    [GeneratedRegex(@"@\(\s*(?<type>[\w-]+)")]
    private static partial Regex List();

    /// <summary>
    /// Файлы из Inputs цели для всех её пачек сразу. Метаданные без типа относятся ко всем спискам, которые названы в Inputs и Outputs.
    /// null: перечислить их нельзя.
    /// </summary>
    public static string[]? Inputs(ProjectInstance project, ProjectTargetInstance target) => List(project, target, target.Inputs);

    /// <summary>То же про Outputs.</summary>
    public static string[]? Outputs(ProjectInstance project, ProjectTargetInstance target) => List(project, target, target.Outputs);

    private static string[]? List(ProjectInstance project, ProjectTargetInstance target, string list)
    {
        // Внутри преобразования @(A->'%(B)') метаданные к пачке не относятся.
        var transforms = new List<string>();
        var text = Transform().Replace(list, match =>
        {
            transforms.Add(match.Value);
            return $"\u0001{transforms.Count - 1}\u0001";
        });
        var types = List().Matches(target.Inputs + ";" + target.Outputs).Select(match => match.Groups["type"].Value)
            .Concat(Batch().Matches(Transform().Replace(target.Inputs + ";" + target.Outputs, "")).Select(match => match.Groups["type"].Value).Where(type => type.Length > 0)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var parts = new List<string>();
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var batches = Batch().Matches(part);
            if (batches.Count == 0)
            {
                parts.Add(part);
                continue;
            }
            // Пачка вместе со списком или с другой пачкой: какие сочетания бывают, отсюда не видно.
            var type = batches[0].Groups["type"].Value;
            if (part.Contains("@(", StringComparison.Ordinal) || part.Contains('\u0001') || part.Contains('\'') || batches.Any(batch => batch.Groups["type"].Value != type) || type.Length == 0 && types.Length == 0)
                return null;
            var inside = Batch().Replace(part, match => $"%({match.Groups["name"].Value})");
            parts.AddRange((type.Length > 0 ? [type] : types).Select(one => $"@({one}->'{inside}')"));
        }
        text = Regex.Replace(string.Join(';', parts), "\u0001(\\d+)\u0001", match => transforms[int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)]);
        return project.ExpandString(text).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    [GeneratedRegex(@"@\([^@]*?->.*?'\s*(,\s*'[^']*')?\)")]
    private static partial Regex Transform();

    // Время файла проект узнаёт из метаданных элемента, и такого чтения слежка от прочих не отличает.
    [GeneratedRegex(@"%\((\w+\.)?(ModifiedTime|CreatedTime|AccessedTime)\)")]
    private static partial Regex Time();

    // Аргумент — всё до кавычки или до скобки, которая закрывает вызов.
    [GeneratedRegex(@"\]::(?:Read|Open)\w*\(\s*(?:'(?<path>[^']*)'|""(?<path>[^""]*)""|&quot;(?<path>.*?)&quot;|(?<path>(?:[^()]|\((?<open>)|\)(?<-open>))*))", RegexOptions.IgnoreCase)]
    private static partial Regex Reading();

    private static readonly ConcurrentDictionary<(string Path, long Written), bool> Branches = new();

    /// <summary>Упоминает ли файл проекта свойства, в которые SDK кладёт имя ветки.</summary>
    public static bool MentionsBranch(string file) => File.Exists(file) && Branches.GetOrAdd((file, File.GetLastWriteTimeUtc(file).Ticks),
        static key => File.ReadAllText(key.Path) is var text && (text.Contains("SourceBranchName", StringComparison.OrdinalIgnoreCase) || text.Contains("RepositoryBranch", StringComparison.OrdinalIgnoreCase)
            || text.Contains(".git/HEAD", StringComparison.Ordinal) || text.Contains(@".git\HEAD", StringComparison.Ordinal)
            // Свойство от Nerdbank.GitVersioning.
            || text.Contains("BuildingRef", StringComparison.OrdinalIgnoreCase) && !key.Path.Contains("/nerdbank.gitversioning/", StringComparison.OrdinalIgnoreCase)));

    private static readonly ConcurrentDictionary<(string Path, long Written), string[]> Scanned = new();

    private static string[] Scan(string text) => [.. Reading().Matches(text).Select(match => match.Groups["path"].Value), .. Time().Matches(text).Select(match => match.Value)];

    /// <summary>
    /// Файлы, которые читают функции свойств в этом файле проекта. null среди них: путь зависит от того, что известно только во время сборки.
    /// </summary>
    public static IEnumerable<string?> ReadsInEvaluation(ProjectInstance project, string file)
    {
        if (!File.Exists(file))
            return [];
        var folder = Path.GetDirectoryName(file) + Path.DirectorySeparatorChar;
        return Scanned.GetOrAdd((file, File.GetLastWriteTimeUtc(file).Ticks), static key => Scan(File.ReadAllText(key.Path)))
            .Select(argument =>
            {
                var path = argument.Replace("$(MSBuildThisFileDirectory)", folder, StringComparison.OrdinalIgnoreCase);
                if (path.Contains("%(", StringComparison.Ordinal) || path.Contains("@(", StringComparison.Ordinal) || path.Contains("$(MSBuildThisFile", StringComparison.OrdinalIgnoreCase))
                    return null;
                path = project.ExpandString(path);
                return path.Contains("$(", StringComparison.Ordinal) || path.Contains("::", StringComparison.Ordinal) ? null : path;
            });
    }
}
