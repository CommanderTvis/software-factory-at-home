using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Sfah.Worker.Engine;

/// <summary>Содержимое папок с результатами и его сравнение.</summary>
internal static partial class Trees
{
    /// <summary>
    /// Файлы в obj, которые кроме самого MSBuild никто не читает или которые зависят от того, что происходило раньше, а не от исходников.
    /// Остальное в obj и всё в bin обязано совпасть.
    /// </summary>
    private static readonly string[] Private =
    [
        // Отметки и списки для следующей сборки MSBuild.
        ".FileListAbsolute.txt", ".CopyComplete", ".Up2Date", ".csproj.AssemblyReference.cache", ".csproj.CoreCompileInputs.cache", ".GenerateResource.cache", ".genpublishdir.cache",
        // Память задачи DefineStaticWebAssets о времени файлов, по которой она узнаёт прежние.
        ".dswa.cache.json", "staticwebassets.build.json.cache",
        // Хеш запроса и время восстановления: содержимое пакетов в project.assets.json сравнивается.
        "project.nuget.cache",
        // Запрос последнего восстановления для самого NuGet. Удалённый он не возвращает, пока восстанавливать нечего.
        ".nuget.dgspec.json",
        // Один хеш входов, в нём и пути. Содержимое — это runtimeconfig.json рядом.
        ".genruntimeconfig.cache",
    ];

    /// <summary>В начале памяти ResolvePackageAssets стоит хеш её входов вместе с путями: заголовок и 32 байта. Чужой хеш значит только новый расчёт.</summary>
    private const int AssetsKey = 40;

    /// <summary>
    /// То, что стоковая сборка каждый раз пишет заново: ключ горячей перезагрузки, от него отпечатки и хеши, время файлов.
    /// </summary>
    [GeneratedRegex(@"\b[a-z0-9]{10}\b|[A-Za-z0-9+/_-]{43}=|(?<=""Last-Modified"",""Value"":"")[^""]*|\\u0022[^""\\]*\\u0022|(?<=""(Hash|Integrity|LastWriteTime|FileLength|ContentLength)"":)[^,}]*|(?<=""Content-Length"",""Value"":"")\d+|\b0\.\d{6,}\b")]
    private static partial Regex Random();

    /// <summary>Файл, который меняется от сборки к сборке, сравнивается без случайных частей.</summary>
    private static string Mask(string text) => string.Join('\n', Random().Replace(text, "*").Split(',').Order(StringComparer.Ordinal));

    /// <summary>
    /// Имя файла без случайных частей. Свободнее сравнивается только тот самый файл, который повторные стоковые сборки дали разным:
    /// у соседнего фреймворка случайность надо увидеть отдельно.
    /// </summary>
    public static string MaskedName(string path) => Random().Replace(path, "*");

    /// <summary>В именах для [JSExport] и [JSImport] генератор .NET 8 и 9 пишет string.GetHashCode, а он в каждом процессе свой.</summary>
    [GeneratedRegex(@"(?<=\.__(Wrapper|signature)_\w+_)\d+$")]
    private static partial Regex Wrapper();

    /// <summary>Новый Guid в именах: его придумывают генераторы, например у YamlDotNet, и каждая стоковая сборка даёт другой.</summary>
    [GeneratedRegex(@"(?<![0-9a-fA-F])[0-9a-f]{32}(?![0-9a-fA-F])")]
    private static partial Regex Unique();

    public static bool IsOutput(string relative) => relative.Split(Path.DirectorySeparatorChar) is var parts && (parts.Contains("bin") || parts.Contains("obj") || parts.Contains("plugins") || parts.Contains("Plugins"));

    public static Dictionary<string, string> Read(string root)
    {
        var found = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        Parallel.ForEach(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories), path =>
        {
            var relative = Path.GetRelativePath(root, path);
            if (relative.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !IsOutput(relative) || Private.Any(name => relative.EndsWith(name, StringComparison.Ordinal)))
                return;
            using var stream = File.OpenRead(path);
            if (relative.EndsWith(".assets.cache", StringComparison.Ordinal))
                stream.Position = AssetsKey;
            found[relative] = Convert.ToHexStringLower(SHA256.HashData(stream));
        });
        return new(found, StringComparer.Ordinal);
    }

    /// <summary>То, что можно сравнить в файле, который меняется и у стоковой сборки: текст или, у сборки, её имена и ссылки. null: ничего.</summary>
    public static string? Text(string path)
    {
        var info = new FileInfo(path);
        if (Path.GetExtension(path) is ".dll")
            return info.Length < 1 << 26 ? Names(path) : null;
        if (info.Length > 1 << 17)
            return Path.GetExtension(path) is ".json" ? File.ReadAllText(path) : null;
        var bytes = File.ReadAllBytes(path);
        return bytes.AsSpan().IndexOf((byte)0) >= 0 ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <param name="unstable">Файлы, которые меняются и у стоковой сборки, с именами без случайных частей.</param>
    public static Dictionary<string, string> Read(string root, IReadOnlySet<string> unstable) => Without(Read(root), unstable, path => Text(Path.Combine(root, path)) ?? "");

    public static Dictionary<string, string> Without(IReadOnlyDictionary<string, string> files, IReadOnlySet<string> unstable, Func<string, string> text)
    {
        var found = new Dictionary<string, string>(files, StringComparer.Ordinal);
        foreach (var path in files.Keys)
        {
            var name = MaskedName(path);
            if (!unstable.Contains(name))
                continue;
            found.Remove(path);
            found[name] = Loose(path, text);
        }
        return found;
    }

    /// <summary>Как сравнивается файл, который меняется и у стоковой сборки.</summary>
    public static string LooseKind(string path) =>
        Path.GetExtension(path) is ".dll" ? "names and references" : Path.GetExtension(path) is ".json" && !path.Contains("browser-tools-key", StringComparison.Ordinal) ? "JSON without hashes and times" : "presence only";

    /// <summary>То, что остаётся от такого файла для сравнения.</summary>
    public static string Loose(string path, Func<string, string> text) =>
        // Сжатая копия ключа и сам ключ случайны целиком. У сборки постоянны имена и ссылки.
        Path.GetExtension(path) is ".dll" ? text(path) : Path.GetExtension(path) is ".json" && !path.Contains("browser-tools-key", StringComparison.Ordinal) ? Mask(text(path)) + Manifest(text(path)) : "";

    /// <summary>Хеш в списке файлов для сервера маска скрывает, но он обязан быть хешем самого списка.</summary>
    private static string Manifest(string text) => Encoding.UTF8.GetBytes(text) is var content && AssetManifest.Is(content) && AssetManifest.Compute(content) != AssetManifest.HashOf(content) ? "\nthe hash inside is not its own" : "";

    private static string Names(string path)
    {
        using var image = new PEReader(File.OpenRead(path));
        try
        {
            if (!image.HasMetadata)
                return "";
        }
        catch (BadImageFormatException)
        {
            // Среди образцов для тестов бывают и файлы, которые только называются сборками.
            return "";
        }
        var reader = image.GetMetadataReader();
        var names = reader.TypeDefinitions.Select(handle => reader.GetTypeDefinition(handle))
            // CsWinRT оставляет один класс из одинаковых, и какой именно, решает порядок хешей в процессе.
            .Where(type => !reader.GetString(type.Namespace).EndsWith("VtableClasses", StringComparison.Ordinal)).SelectMany(type => type.GetMethods().Select(method => reader.GetString(reader.GetMethodDefinition(method).Name))
            .Concat(type.GetFields().Select(field => reader.GetString(reader.GetFieldDefinition(field).Name))).Select(member => Unique().Replace(Wrapper().Replace(reader.GetString(type.Name) + "." + member, ""), "*")))
            .Concat(reader.AssemblyReferences.Select(handle => reader.GetAssemblyReference(handle)).Select(reference => $"{reader.GetString(reference.Name)} {reference.Version}"));
        // Имена с угловой скобкой придумывает компилятор, и в них стоят номера.
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', names.Where(name => !name.Contains('<')).Order(StringComparer.Ordinal)))));
    }

    public static List<string> Differences(Dictionary<string, string> expected, Dictionary<string, string> actual)
    {
        var found = new List<string>();
        foreach (var (path, hash) in expected)
        {
            if (!actual.TryGetValue(path, out var other))
                found.Add($"missing {path}");
            else if (other != hash)
                found.Add($"differs {path}{(hash.Length > 64 ? ": " + string.Join(" | ", hash.Split('\n').Except(other.Split('\n')).Concat(other.Split('\n').Except(hash.Split('\n')).Select(line => "+" + line)).Take(6)) : "")}");
        }
        found.AddRange(actual.Keys.Where(path => !expected.ContainsKey(path)).Select(path => $"extra {path}"));
        found.Sort(StringComparer.Ordinal);
        return found;
    }
}
