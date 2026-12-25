using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Worker;

/// <summary>
/// Результаты успешных компиляций на диске, по хешу всех объявленных входов и версии компилятора.
/// Компиляции с ошибками сюда не попадают, поэтому ошибка всегда посчитана заново.
/// </summary>
internal sealed class ResultCache(string directory, string compilerVersion, FileHashes hashes)
{
    // Меняется вместе с форматом записи или составом ключа.
    private const string Format = "5";
    private const string RootMark = "{sfah-root}";
    private const string ObjectMark = "{sfah-object}";
    private const string AssemblyInfo = ".AssemblyInfo.cs";

    private long _hits, _misses;

    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);

    internal sealed record Entry(string Output, string[] Files, string? Reference);

    /// <summary>Ключ компиляции или null, если её результат зависит не только от объявленных входов.</summary>
    /// <param name="project">
    /// Ключ проекта без содержимого исходников и ссылочных сборок других проектов: у worktree с разными правками он один.
    /// </param>
    public string? GetKey(string[] args, CSharpCommandLineArguments parsed, Request request, bool project = false)
    {
        if (!parsed.Errors.IsEmpty || parsed.DisplayHelp || parsed.DisplayVersion || parsed.DisplayLangVersions
            || parsed.ErrorLogPath is not null || parsed.TouchedFilesPath is not null || parsed.AppConfigPath is not null
            || parsed.ReportAnalyzer || parsed.ReportInternalsVisibleToAttributes
            || !string.IsNullOrWhiteSpace(parsed.GeneratedFilesOutputDirectory)
            || parsed.SourceFiles.Any(f => f.IsInputRedirected || f.IsScript)
            || !request.Check && !parsed.CompilationOptions.Deterministic)
            return null;

        // Пути попадают в PDB и в саму сборку, поэтому собранный код переносится между worktree, только если
        // PathMap скрывает корень. Проверка от положения worktree не зависит.
        var portable = request.Check || parsed.PathMap.Any(pair => IsPrefix(pair.Key, request.Root));
        string Portable(string value) => portable && request.Root.Length > 0 ? value.Replace(request.Root, RootMark, StringComparison.Ordinal) : value;

        string WithoutObject(string arg) => ProjectPlans.IsReference(arg) && IsObject(ProjectPlans.ReferencePath(arg))
            ? arg.Replace(ProjectPlans.ReferencePath(arg), ObjectMark, StringComparison.Ordinal)
            : Portable(arg);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value)
        {
            hash.AppendData(BitConverter.GetBytes(value.Length));
            hash.AppendData(Encoding.UTF8.GetBytes(value));
        }

        Add(Format);
        Add(request.WantReference ? "reference" : "");
        Add(compilerVersion);
        Add(request.Check ? "check" : "emit");
        Add(Portable(request.Cwd));
        Add(request.LibDir ?? "");
        Add(System.Globalization.CultureInfo.CurrentUICulture.Name);
        foreach (var arg in args)
        {
            // Без PDB место, куда пишется сборка, на её содержимое не влияет.
            var isOutput = portable && !parsed.EmitPdb && arg.StartsWith("/out:", StringComparison.OrdinalIgnoreCase);
            // Корень в /pathmap заменяется меткой, как и во всех остальных аргументах.
            Add(isOutput ? "/out:" + Path.GetFileName(arg) : project ? WithoutObject(arg) : Portable(arg));
        }

        try
        {
            var sources = project ? parsed.SourceFiles.Length : 0;
            foreach (var path in Inputs(parsed, request.LibDir))
            {
                if (project && IsObject(path))
                {
                    Add(ObjectMark);
                    continue;
                }
                Add(Portable(path));
                if (sources-- > 0)
                    continue;
                if (request.Check && path.EndsWith(AssemblyInfo, StringComparison.Ordinal))
                {
                    Add(WithoutRevision(path, File.ReadAllText(path)));
                    continue;
                }
                if (IsConfig(path))
                {
                    // MSBuild записывает в конфигурацию анализаторов полный путь проекта.
                    Add(Portable(File.ReadAllText(path)));
                    continue;
                }
                var content = hashes.Get(path);
                if (content.HasInclude)
                    return null;
                Add(content.Hash);
            }
            // Путь ресурса Roslyn не хранит, но умеет открыть содержимое. Проверке ресурсы не нужны.
            foreach (var resource in request.Check ? [] : parsed.ManifestResources)
            {
                using var data = resource.DataProvider();
                Add(Convert.ToHexString(SHA256.HashData(data)));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    /// SDK дописывает в версию сборки хеш коммита. На проверку типов он не влияет, а без него worktree
    /// на разных коммитах получают один ключ.
    /// </summary>
    public static string WithoutRevision(string path, string content) =>
        path.EndsWith(AssemblyInfo, StringComparison.Ordinal)
            ? string.Join('\n', content.Split('\n').Where(line => !line.Contains("AssemblyInformationalVersion", StringComparison.Ordinal)))
            : content;

    public static bool IsAssemblyInfo(string path) => path.EndsWith(AssemblyInfo, StringComparison.Ordinal);

    private static bool IsPrefix(string prefix, string root) =>
        root.Length > 0 && (root + Path.DirectorySeparatorChar).StartsWith(prefix, StringComparison.Ordinal);

    private static bool IsConfig(string path) =>
        path.EndsWith("config", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Inputs(CSharpCommandLineArguments parsed, string? libDir)
    {
        string Absolute(string path) => Path.GetFullPath(path, parsed.BaseDirectory ?? "/");

        foreach (var file in parsed.SourceFiles)
            yield return file.Path;
        foreach (var file in parsed.EmbeddedFiles)
            yield return file.Path;
        foreach (var file in parsed.AdditionalFiles)
            yield return file.Path;
        foreach (var path in parsed.AnalyzerConfigPaths)
            yield return path;
        foreach (var reference in parsed.AnalyzerReferences)
            yield return Absolute(reference.FilePath);
        foreach (var reference in parsed.MetadataReferences)
        {
            // Относительную ссылку Roslyn ищет ещё и в /lib. Абсолютные пути, которые передаёт MSBuild, однозначны.
            var path = reference.Reference;
            yield return Path.IsPathRooted(path) ? path : parsed.ReferencePaths.Prepend(parsed.BaseDirectory ?? "/")
                .Select(directory => Path.Combine(directory, path)).FirstOrDefault(File.Exists)
                ?? throw new FileNotFoundException(path);
        }
        foreach (var path in new[]
                 {
                     parsed.RuleSetPath, parsed.SourceLink, parsed.Win32ResourceFile, parsed.Win32Icon, parsed.Win32Manifest,
                     parsed.CompilationOptions.CryptoKeyFile,
                 })
        {
            if (path is not null)
                yield return Absolute(path);
        }
    }

    public Response? TryRestore(string key, Request request, IReadOnlyList<string> outputs)
    {
        try
        {
            var path = EntryPath(key);
            if (!File.Exists(path))
            {
                Interlocked.Increment(ref _misses);
                return null;
            }
            var entry = JsonSerializer.Deserialize(File.ReadAllBytes(path), CacheJson.Default.Entry)!;
            var reference = entry.Reference is { } stored ? ObjectPath(stored) : null;
            if (entry.Files.Length != outputs.Count || reference is not null && !File.Exists(reference))
                return null;
            for (var i = 0; i < outputs.Count; i++)
            {
                File.Copy(ObjectPath(entry.Files[i]), outputs[i], overwrite: true);
                // Для MSBuild файл только что собран: старое время записи заставило бы собирать проект снова.
                File.SetLastWriteTimeUtc(outputs[i], DateTime.UtcNow);
            }
            File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
            Interlocked.Increment(ref _hits);
            return new Response { Output = entry.Output.Replace(RootMark, request.Root, StringComparison.Ordinal), FromCache = true, Reference = reference };
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Interlocked.Increment(ref _misses);
            return null;
        }
    }

    /// <summary>Кладёт содержимое в хранилище и возвращает его путь.</summary>
    public string StoreObject(ReadOnlySpan<byte> content)
    {
        var bytes = content.ToArray();
        var path = ObjectPath(Convert.ToHexStringLower(SHA256.HashData(bytes)));
        if (!File.Exists(path))
            Publish(path, partial => File.WriteAllBytes(partial, bytes));
        return path;
    }

    public void Store(string key, Request request, Response response, IReadOnlyList<string> outputs)
    {
        try
        {
            var files = new string[outputs.Count];
            for (var i = 0; i < files.Length; i++)
            {
                files[i] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(outputs[i])));
                if (!File.Exists(ObjectPath(files[i])))
                    Publish(ObjectPath(files[i]), partial => File.Copy(outputs[i], partial));
            }
            var output = response.Output;
            var portable = request.Root.Length > 0 ? output.Replace(request.Root, RootMark, StringComparison.Ordinal) : output;
            Publish(EntryPath(key), partial =>
                File.WriteAllBytes(partial, JsonSerializer.SerializeToUtf8Bytes(new Entry(portable, files, Path.GetFileName(response.Reference)), CacheJson.Default.Entry)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Кэш — ускорение: без записи следующая компиляция просто посчитает результат заново.
        }
    }

    private string EntryPath(string key) => Path.Combine(directory, "results", key[..2], key + ".json");

    /// <summary>Файл из хранилища: ссылочная сборка другого проекта из того же решения.</summary>
    public bool IsObject(string path) => path.StartsWith(Path.Combine(directory, "objects") + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private string ObjectPath(string hash) => Path.Combine(directory, "objects", hash[..2], hash);

    /// <summary>Файл появляется под своим именем сразу целиком, даже если в кэш пишут несколько воркеров.</summary>
    private static void Publish(string path, Action<string> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var partial = $"{path}.{Guid.NewGuid():N}";
        write(partial);
        File.Move(partial, path, overwrite: true);
    }
}

[JsonSerializable(typeof(ResultCache.Entry))]
internal sealed partial class CacheJson : JsonSerializerContext;
