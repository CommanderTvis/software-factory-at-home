using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Worker;

/// <summary>
/// Результаты успешных компиляций на диске, по хешу всех объявленных входов и версии компилятора.
/// Компиляции с ошибками сюда не попадают, поэтому ошибка всегда посчитана заново.
/// </summary>
internal sealed partial class ResultCache(string directory, string compilerVersion, FileHashes hashes, IncludedFiles included, PlaceFinder places)
{
    // Меняется вместе с форматом записи или составом ключа.
    private const string Format = "15";
    public const string RootMark = "{sfah-root}";

    private long _hits, _misses;

    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);

    internal sealed record Entry(string Output, string[] Files, string? Reference);

    /// <param name="Times">
    /// Время изменения входов. Файл, который изменили и вернули во время компиляции, содержимым не отличается, но прочитать она могла другое.
    /// </param>
    /// <param name="Local">Ключ вместе с корнем этого worktree или null, если корень есть уже в <paramref name="Value"/>. Под ним лежит результат, который от корня всё же зависит.</param>
    /// <param name="Movable">Тот же ключ с метками вместо worktree и коммита: по нему результат другого worktree переносится сюда.</param>
    /// <param name="Place">Это место, если ключ переносимый.</param>
    internal sealed record Key(string Value, string? Local, string Times, string? Movable, Places? Place)
    {
        // Переносимый ключ зависит ещё и от того, что воркер уже знает о сборках-ссылках, а входы при этом те же.
        public bool Equals(Key? other) => other is not null && Value == other.Value && Times == other.Times;

        /// <summary>Под чем лежит результат: зависящий от корня виден только своему worktree.</summary>
        public string EntryFor(bool dependsOnRoot) => dependsOnRoot && Local is not null ? Local : Value;

        public override int GetHashCode() => Value.GetHashCode(StringComparison.Ordinal);
    }

    /// <summary>Ключ компиляции или null, если её результат зависит не только от объявленных входов.</summary>
    public Key? GetKey(string[] args, CSharpCommandLineArguments parsed, Request request) => GetKey(args, parsed, request, kindred: null);

    /// <summary>
    /// Второй ключ проверки, где ссылочные сборки с путём worktree в атрибуте заменены тем, что у них общего. Под ним лежат только
    /// ответы, на которые этот атрибут повлиять не мог. null, если таких ссылок нет.
    /// </summary>
    /// <param name="paths">Эти ссылки.</param>
    public Key? GetPortableKey(string[] args, CSharpCommandLineArguments parsed, Request request, out IReadOnlySet<string> paths)
    {
        var kindred = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var reference in parsed.MetadataReferences)
        {
            if (FindPortable(reference.Reference) is { } common)
                kindred[reference.Reference] = common;
        }
        paths = kindred.Keys.ToHashSet(StringComparer.Ordinal);
        return kindred.Count == 0 ? null : GetKey(args, parsed, request, kindred);
    }

    /// <summary>Ключ всего, от чего зависят анализаторы, кроме самих исходников: их сравнивает тот, кто повторяет только изменённое.</summary>
    /// <param name="paths">Ссылки с путём worktree в атрибуте. Ответ годится другому worktree, только если атрибут никто не спросил.</param>
    public Key? GetAnalysisKey(string[] args, CSharpCommandLineArguments parsed, Request request, out IReadOnlySet<string> paths)
    {
        var kindred = parsed.MetadataReferences.Select(reference => (reference.Reference, Common: FindPortable(reference.Reference))).Where(pair => pair.Common is not null)
            .DistinctBy(pair => pair.Reference).ToDictionary(pair => pair.Reference, pair => pair.Common!, StringComparer.Ordinal);
        paths = kindred.Keys.ToHashSet(StringComparer.Ordinal);
        return GetKey(args, parsed, request with { Check = true, WantReference = false }, kindred, forAnalyzers: true);
    }

    /// <param name="kindred">Ссылки с путём worktree в атрибуте и то, что у них общего с такими же из других worktree.</param>
    private Key? GetKey(string[] args, CSharpCommandLineArguments parsed, Request request, Dictionary<string, string>? kindred, bool forAnalyzers = false)
    {
        if (!parsed.Errors.IsEmpty || parsed.DisplayHelp || parsed.DisplayVersion || parsed.DisplayLangVersions
            || parsed.ErrorLogPath is not null || parsed.TouchedFilesPath is not null || parsed.AppConfigPath is not null
            || parsed.ReportAnalyzer || parsed.ReportInternalsVisibleToAttributes
            || parsed.SourceFiles.Any(f => f.IsInputRedirected || f.IsScript)
            || !request.Check && !parsed.CompilationOptions.Deterministic)
            return null;

        // Пути попадают в PDB и в саму сборку, поэтому собранный код переносится между worktree, только если
        // PathMap скрывает корень. Замена папки над ним оставила бы в путях имя самого worktree. Проверка от положения worktree не зависит.
        var portable = request.Check || request.Root.Length > 0 && parsed.PathMap.Any(pair => pair.Key == request.Root + Path.DirectorySeparatorChar);
        // Метка, которую написал автор, значила бы то же, что путь. С таким текстом ключ годится только этому корню.
        string Portable(string value) => !portable || request.Root.Length == 0 ? value
            : value.Contains(RootMark, StringComparison.Ordinal) ? $"\0{request.Root}\0{value}" : value.Replace(request.Root, RootMark, StringComparison.Ordinal);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var times = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var movable = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var place = portable ? null : places.Find(parsed, request);
        if (place is { Commit.Length: 0 })
            place = place with { Commit = Engine.CommitName.Of(parsed, hashes, request.Root) };
        static void Append(IncrementalHash target, string value)
        {
            target.AppendData(BitConverter.GetBytes(value.Length));
            target.AppendData(Encoding.UTF8.GetBytes(value));
        }
        void AddBoth(string value, Func<Places, string> move)
        {
            Append(hash, value);
            if (place is null)
                return;
            try
            {
                Append(movable, move(place));
            }
            catch (NotMovableException)
            {
                place = null;
            }
        }
        // Замены в переносимом ключе не зависят от того, скрывает ли корень PathMap.
        void Add(string value) => AddBoth(value, place => place.ToPortable(value));

        // Путь в хранилище содержит хеш самой сборки.
        string Common(string arg) => kindred is null || !ProjectPlans.IsReference(arg)
            ? arg : kindred.Aggregate(arg, (text, pair) => text.Replace(pair.Key, "{portable}" + pair.Value, StringComparison.Ordinal));

        Add(Format);
        if (kindred is not null)
            Add("portable");
        Add(request.WantReference ? "reference" : "");
        Add(compilerVersion);
        Add(forAnalyzers ? "analyzers" : request.Check ? "check" : "emit");
        Add(Portable(request.Cwd));
        Add(request.LibDir ?? "");
        Add(System.Globalization.CultureInfo.CurrentUICulture.Name);
        foreach (var arg in args)
        {
            // Без PDB место, куда пишется сборка, на её содержимое не влияет.
            var isOutput = portable && !parsed.EmitPdb && arg.StartsWith("/out:", StringComparison.OrdinalIgnoreCase);
            // Корень в /pathmap заменяется меткой, как и во всех остальных аргументах.
            var given = isOutput ? "/out:" + Path.GetFileName(arg) : Portable(Common(arg));
            AddBoth(given, place => place.ToPortable(Unquoted(given)));
        }

        // PathMap заменит и тот путь, который написал автор, но только в том worktree, который он назвал.
        var namesRoot = false;
        var sourceLink = parsed.SourceLink is { } link ? Path.GetFullPath(link, parsed.BaseDirectory ?? "/") : null;
        try
        {
            // Вместе с исходником компилятор вкладывает в PDB и файлы из его #line, а в аргументах их нет.
            if (!request.Check && parsed.EmbeddedFiles.Any(file => hashes.Get(file.Path).MayNameFiles))
                return null;
            foreach (var path in Inputs(parsed, request.LibDir, withSources: !forAnalyzers))
            {
                if (kindred?.GetValueOrDefault(path) is { } common)
                {
                    Add(common);
                    continue;
                }
                Add(Portable(path));
                // Вложенный в PDB файл попадает туда как есть, со своими путями.
                if (IsConfig(path) && (request.Check || !parsed.EmbeddedFiles.Any(file => file.Path == path)))
                {
                    var (text, changed) = request.Files?.GetText(path) ?? CheckedFiles.ReadText(path);
                    // MSBuild записывает в конфигурацию анализаторов полный путь проекта.
                    Add(Portable(text));
                    times.AppendData(BitConverter.GetBytes(changed));
                    continue;
                }
                var content = request.Files?.Get(path) ?? hashes.Get(path);
                // Без /keyfile ключ подписи называет сам исходник, и в аргументах этого файла нет.
                if (content.MayNameKey && string.IsNullOrEmpty(parsed.CompilationOptions.CryptoKeyFile))
                    return null;
                // Генераторы кода при сборке пишут в исходники полные пути. На проверку типов они не влияют.
                AddBoth(
                    request.Check && IsIntermediate(path, request.Root) ? hashes.GetPortable(path, content.Hash, Portable) : content.Hash,
                    place => places.GetIdentity(path, content.Hash, IsIntermediate(path, request.Root) || path == sourceLink, place));
                times.AppendData(BitConverter.GetBytes(content.Changed));
                if (!request.Check && portable && !namesRoot && !IsIntermediate(path, request.Root) && !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    namesRoot = hashes.NamesRoot(path, content.Hash, request.Root);
            }
            // Файл, который появится раньше найденного, компилятор взял бы вместо него.
            foreach (var path in parsed.MetadataReferences.SelectMany(reference => Candidates(parsed, reference.Reference).TakeWhile(path => !File.Exists(path))))
                times.AppendData(BitConverter.GetBytes(Engine.FileState.ChangedAround(path)));
            foreach (var file in included.Get(parsed, request.Files).Files.Concat(parsed.RuleSetPath is { } ruleSet ? included.GetRuleSets(Path.GetFullPath(ruleSet, parsed.BaseDirectory ?? "/")) : []))
            {
                Add(Portable(file.Path));
                Add(file.Hash ?? "");
                times.AppendData(BitConverter.GetBytes(file.Changed));
            }
            // Путь ресурса Roslyn не хранит, но умеет открыть содержимое. Проверке ресурсы не нужны.
            foreach (var resource in request.Check ? [] : parsed.ManifestResources)
            {
                using var data = resource.DataProvider();
                // Время берётся раньше содержимого, как и у остальных входов.
                if (data is FileStream { Name: var path })
                    times.AppendData(BitConverter.GetBytes(Engine.FileState.Of(path)?.Changed ?? 0));
                Add(Convert.ToHexString(SHA256.HashData(data)));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
        if (namesRoot)
        {
            portable = false;
            Append(hash, request.Root);
        }
        var value = Convert.ToHexStringLower(hash.GetHashAndReset());
        return new Key(
            value, portable && request.Root.Length > 0 ? PlaceFinder.Digest(value + "\n" + request.Root) : null, Convert.ToHexStringLower(times.GetHashAndReset()),
            place is null ? null : Convert.ToHexStringLower(movable.GetHashAndReset()), place);
    }

    /// <summary>
    /// Аргумент без кавычек. Путь с пробелом или не латиницей MSBuild берёт в кавычки, а такой же путь другого worktree — нет.
    /// Кавычки вокруг разделителей что-то значат и остаются.
    /// </summary>
    private static string Unquoted(string arg) => Quoted().Match(arg) is { Success: true } match ? match.Groups[1].Value + match.Groups[2].Value : arg;

    [GeneratedRegex("""^(/[A-Za-z]+:)?"([^",;=|*?]*)"$""")]
    private static partial Regex Quoted();

    /// <summary>
    /// Записал ли компилятор файлы генераторов на диск. Кэш их не хранит, поэтому такой результат в него не попадает. Лишний файл прошлой
    /// сборки тоже запрещает: чей он, неизвестно.
    /// </summary>
    public static bool HasGeneratedFiles(CSharpCommandLineArguments parsed) =>
        parsed.GeneratedFilesOutputDirectory is { Length: > 0 } folder && Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any();

    /// <summary>Записал ли исходник MSBuild. Сам worktree тоже может лежать в папке obj, поэтому она ищется только под его корнем.</summary>
    public static bool IsIntermediate(string path, string root) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && IsInIntermediate(path, root);

    /// <summary>То же о любом файле: настройки анализаторов со свойствами проекта пишет туда же MSBuild.</summary>
    public static bool IsInIntermediate(string path, string root) =>
        path.IndexOf($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? root.Length : 0, StringComparison.Ordinal) >= 0;

    public static bool IsConfig(string path) =>
        path.EndsWith("config", StringComparison.OrdinalIgnoreCase);

    /// <summary>Относительную ссылку Roslyn ищет ещё и в /lib. Абсолютные пути, которые передаёт MSBuild, однозначны.</summary>
    private static IEnumerable<string> Candidates(CSharpCommandLineArguments parsed, string reference) => Path.IsPathRooted(reference) ? []
        : parsed.ReferencePaths.Prepend(parsed.BaseDirectory ?? "/").Select(directory => Path.Combine(directory, reference));

    private static IEnumerable<string> Inputs(CSharpCommandLineArguments parsed, string? libDir, bool withSources)
    {
        string Absolute(string path) => Path.GetFullPath(path, parsed.BaseDirectory ?? "/");

        foreach (var file in withSources ? parsed.SourceFiles : [])
            yield return file.Path;
        foreach (var file in withSources ? parsed.EmbeddedFiles : [])
            yield return file.Path;
        foreach (var file in parsed.AdditionalFiles)
            yield return file.Path;
        foreach (var path in parsed.AnalyzerConfigPaths)
            yield return path;
        foreach (var reference in parsed.AnalyzerReferences)
            yield return Absolute(reference.FilePath);
        foreach (var reference in parsed.MetadataReferences)
        {
            var path = reference.Reference;
            yield return Path.IsPathRooted(path) ? path : Candidates(parsed, path).FirstOrDefault(File.Exists) ?? throw new FileNotFoundException(path);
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

    public Response? TryRestore(Key key, Request request, IReadOnlyList<string> outputs)
    {
        try
        {
            var path = EntryPath(key.Value);
            if (!File.Exists(path) && key.Local is not null)
                path = EntryPath(key.Local);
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

    /// <summary>Кладёт в хранилище ссылочную сборку, а рядом запоминает, что у неё общего с такими же из других worktree.</summary>
    /// <param name="portable">Она же без пути worktree в атрибуте или null, если этого пути там нет.</param>
    public string StoreReference(byte[] image, byte[]? portable)
    {
        var path = StoreObject(image);
        if (portable is not null && !File.Exists(PortablePath(path)))
            Publish(PortablePath(path), partial => File.WriteAllText(partial, Convert.ToHexStringLower(SHA256.HashData(portable))));
        return path;
    }

    private string PortablePath(string reference) => Path.Combine(directory, "portable", Path.GetFileName(reference)[..2], Path.GetFileName(reference));

    private string? FindPortable(string reference)
    {
        if (!reference.StartsWith(Path.Combine(directory, "objects") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return null;
        try
        {
            return File.Exists(PortablePath(reference)) && File.ReadAllText(PortablePath(reference)) is { Length: 64 } common ? common : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool Has(Key key) => File.Exists(EntryPath(key.Value)) || key.Local is not null && File.Exists(EntryPath(key.Local));

    /// <param name="dependsOnRoot">Корень worktree попал в результат, хотя ключ этого не обещал: другому worktree он не годится.</param>
    /// <returns>Хеши записанных файлов или null, если запись не удалась.</returns>
    public string[]? Store(Key key, bool dependsOnRoot, Request request, Response response, IReadOnlyList<string> outputs)
    {
        // При чтении каждая метка станет путём, и та, что написал автор, тоже.
        if (response.Output.Contains(RootMark, StringComparison.Ordinal))
            return null;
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
            Publish(EntryPath(key.EntryFor(dependsOnRoot)), partial =>
                File.WriteAllBytes(partial, JsonSerializer.SerializeToUtf8Bytes(new Entry(portable, files, Path.GetFileName(response.Reference)), CacheJson.Default.Entry)));
            return files;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Кэш — ускорение: без записи следующая компиляция просто посчитает результат заново.
            return null;
        }
    }

    /// <summary>
    /// Написал ли автор в исходнике путь, который дошёл до сообщения, например в <c>#warning</c> или <c>#line</c>. Такой путь везде один и тот же
    /// или ведёт мимо worktree, а в готовом ответе корень заменяется корнем того, кто спросил. Исходники читаются, только если путь стоит не
    /// в начале строки или в начале стоит файл, которого в аргументах нет. То, что записал MSBuild, в ключе уже без корня.
    /// </summary>
    public static bool HasAuthoredRoot(string output, string root, CSharpCommandLineArguments parsed)
    {
        if (!MayNameRoot(output, root, parsed))
            return false;
        try
        {
            return parsed.SourceFiles.Where(file => !IsIntermediate(file.Path, root)).Any(file =>
                IsAuthored(File.ReadAllText(file.Path), file.Path, root));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Стоит ли путь worktree где-нибудь, кроме начала строки, где он называет файл сообщения.</summary>
    public static bool NamesRoot(string output, string root) =>
        root.Length > 0 && output.Split('\n').Any(line => line.LastIndexOf(root, StringComparison.Ordinal) > 0);

    /// <summary>Мог ли в сообщения попасть путь, который назвал автор. Точно это знают только исходники, см. <see cref="IsAuthored"/>.</summary>
    public static bool MayNameRoot(string output, string root, CSharpCommandLineArguments parsed) => root.Length > 0 && (NamesRoot(output, root) || NamesOther(output, parsed));

    /// <summary>Назван ли в исходнике worktree или то, что лежит за его пределами.</summary>
    public static bool IsAuthored(string text, string path, string root) => text.Contains(root, StringComparison.Ordinal) || PlaceFinder.LeavesRoot(text, path, root);

    /// <summary>Начинается ли какое-нибудь сообщение с файла, которого нет среди исходников и дополнительных файлов: его назвала директива.</summary>
    private static bool NamesOther(string output, CSharpCommandLineArguments parsed)
    {
        HashSet<string>? known = null;
        foreach (var line in output.Split('\n'))
        {
            if (line.IndexOf('(') is not (> 0 and var end) || !Path.IsPathRooted(line))
                continue;
            known ??= parsed.SourceFiles.Select(file => file.Path).Concat(parsed.AdditionalFiles.Select(file => file.Path)).ToHashSet(StringComparer.Ordinal);
            if (!known.Contains(line[..end]))
                return true;
        }
        return false;
    }

    private string EntryPath(string key) => Path.Combine(directory, "results", key[..2], key + ".json");

    public string ObjectPath(string hash) => Path.Combine(directory, "objects", hash[..2], hash);

    /// <summary>Файл появляется под своим именем сразу целиком, даже если в кэш пишут несколько воркеров.</summary>
    public static void Publish(string path, Action<string> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var partial = $"{path}.{Guid.NewGuid():N}";
        write(partial);
        File.Move(partial, path, overwrite: true);
    }
}

[JsonSerializable(typeof(ResultCache.Entry))]
internal sealed partial class CacheJson : JsonSerializerContext;
