using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    /// <summary>Десятизначный отпечаток статического файла между разделителями (не обычное слово из 10 букв).</summary>
    [GeneratedRegex(@"(?<=[-.=])[a-z0-9]{10}(?=[-.}])")]
    private static partial Regex Fingerprint();

    /// <summary>Публичный ключ горячей перезагрузки в BrowserTools.Config.js: меняется при каждой чистой сборке.</summary>
    [GeneratedRegex(@"(?<=publicKey: ')[A-Za-z0-9+/=]+(?=')")]
    private static partial Regex PublicKey();

    /// <summary>Запасная маска для не-JSON текста: только даты и 43-символьные SHA-256 base64.</summary>
    [GeneratedRegex(@"[A-Za-z0-9+/_-]{43}=|(?<=""Last-Modified"",""Value"":"")[^""]*|(?<=""LastWriteTime"":)[^,}]*")]
    private static partial Regex FallbackRandom();

    /// <summary>
    /// Статические файлы, которые менялись между повторными стоковыми сборками: отпечатки, хеши и длины в JSON-манифестах
    /// маскируются только у записей этих файлов и у BrowserTools.Config.js со случайным RSA-ключом.
    /// </summary>
    private sealed class VolatileAssets
    {
        public static readonly VolatileAssets Empty = new(null);
        private readonly HashSet<string> _paths = new(StringComparer.Ordinal);
        private readonly HashSet<string> _webPaths = new(StringComparer.Ordinal);

        public VolatileAssets(IReadOnlySet<string>? unstable)
        {
            if (unstable is null)
                return;
            const string Wwwroot = "/wwwroot/";
            const string Framework = "/_framework/";
            const string Webcil = "/webcil/";
            foreach (var raw in unstable)
            {
                var path = raw.Replace('\\', '/');
                _paths.Add(path);
                if (path.IndexOf(Wwwroot, StringComparison.Ordinal) is >= 0 and var idx)
                    _webPaths.Add(path[(idx + Wwwroot.Length)..]);
                else if (path.IndexOf(Framework, StringComparison.Ordinal) is >= 0 and var fx)
                    _webPaths.Add("_framework/" + path[(fx + Framework.Length)..]);
                else if (path.IndexOf(Webcil, StringComparison.Ordinal) is >= 0 and var wc)
                    _webPaths.Add("_framework/" + path[(wc + Webcil.Length)..]);
            }
        }

        public bool MatchesPath(string path)
        {
            if (_paths.Count == 0 || path.Length == 0)
                return false;
            var normalized = MaskedName(path.Replace('\\', '/'));
            if (_paths.Contains(normalized))
                return true;
            for (var i = 0; (i = normalized.IndexOf('/', i)) >= 0; i++)
                if (_paths.Contains(normalized[(i + 1)..]))
                    return true;
            return false;
        }

        public bool MatchesWebPath(string assetFile)
        {
            if (_webPaths.Count == 0 || assetFile.Length == 0)
                return false;
            var normalized = MaskedName(assetFile.Replace('\\', '/')).TrimStart('/');
            if (_webPaths.Contains(normalized))
                return true;
            var basePath = normalized.EndsWith(".gz", StringComparison.Ordinal) || normalized.EndsWith(".br", StringComparison.Ordinal)
                ? normalized[..^3]
                : normalized;
            return _webPaths.Contains(basePath)
                || basePath.Contains(".*.", StringComparison.Ordinal) && _webPaths.Contains(basePath.Replace(".*.", ".", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// Структурное сравнение JSON: времена (LastWriteTime, Last-Modified) и верхний Hash манифеста (проверяется отдельно через AssetManifest)
    /// маскируются всегда, а отпечатки, Integrity, длины и Quality — только у записей BrowserTools.Config.js и активов, чьи файлы
    /// на диске менялись между стоковыми сборками.
    /// </summary>
    private static string Mask(string text, VolatileAssets volatileAssets)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(text); }
        catch (JsonException) { return FallbackRandom().Replace(text, "*"); }
        if (root is null)
            return "";
        string[] contentRoots = root is JsonObject rootObj && rootObj["ContentRoots"] is JsonArray rootsArr
            ? [.. rootsArr.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : "")]
            : [];
        return CanonicalJson(root, isVolatile: false, key: null, contentRoots, volatileAssets);
    }

    private static bool IsHotReloadName(string s) => s.Contains("BrowserTools.Config", StringComparison.Ordinal);

    private static bool IsVolatileAssetNode(JsonNode? node, string[] contentRoots, VolatileAssets volatileAssets)
    {
        if (node is not JsonObject obj)
            return false;
        var asset = obj["Asset"] as JsonObject ?? obj;
        if (asset["ContentRootIndex"] is not JsonValue iv || !iv.TryGetValue<int>(out var idx) || idx < 0 || idx >= contentRoots.Length)
            return false;
        if (asset["SubPath"] is not JsonValue sv || !sv.TryGetValue<string>(out var sub))
            return false;
        var full = $"{contentRoots[idx].TrimEnd('/', '\\')}/{sub.TrimStart('/', '\\')}";
        return IsHotReloadName(full) || volatileAssets.MatchesPath(full);
    }

    private static bool IsVolatileEntry(JsonObject obj, string[] contentRoots, VolatileAssets volatileAssets)
    {
        foreach (var field in new[] { "AssetFile", "Route", "Identity", "OriginalItemSpec", "RelativePath", "SubPath", "RelatedAsset" })
            if (obj[field] is JsonValue v && v.TryGetValue<string>(out var s) && IsHotReloadName(s))
                return true;
        foreach (var field in new[] { "Identity", "RelatedAsset", "OriginalItemSpec", "AssetFile" })
            if (obj[field] is JsonValue v && v.TryGetValue<string>(out var s) && volatileAssets.MatchesPath(s))
                return true;
        if (obj["AssetFile"] is JsonValue af && af.TryGetValue<string>(out var assetFile) && volatileAssets.MatchesWebPath(assetFile))
            return true;
        return IsVolatileAssetNode(obj, contentRoots, volatileAssets);
    }

    private static string CanonicalJson(JsonNode node, bool isVolatile, string? key, string[] contentRoots, VolatileAssets volatileAssets)
    {
        if (node is JsonObject obj)
        {
            var vol = isVolatile || IsVolatileEntry(obj, contentRoots, volatileAssets);
            var headerName = obj["Name"] is JsonValue nv && nv.TryGetValue<string>(out var ns) ? ns : null;
            var sb = new StringBuilder("{");
            var first = true;
            foreach (var (k, v, keyText, childVol) in obj.Select(p =>
            {
                var c = vol || IsHotReloadName(p.Key) || IsVolatileAssetNode(p.Value, contentRoots, volatileAssets);
                return (p.Key, p.Value, KeyText: c ? Fingerprint().Replace(p.Key, "*") : p.Key, ChildVol: c);
            }).OrderBy(p => p.KeyText, StringComparer.Ordinal))
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(JsonValue.Create(keyText).ToJsonString()).Append(':');
                if (v is null)
                    sb.Append("null");
                else if (k == "LastWriteTime" || (k == "Hash" && key is null) || (k == "Value" && headerName == "Last-Modified"))
                    sb.Append("\"*\"");
                else if (childVol && (k is "Fingerprint" or "Integrity" or "FileLength" or "ContentLength" or "Quality"
                    || (k == "Value" && headerName is "ETag" or "Content-Length" or "fingerprint" or "integrity" or "original-resource")))
                    sb.Append("\"*\"");
                else if (childVol && k is "AssetFile" or "Route" or "Identity" or "SubPath" or "RelativePath" or "RelatedAsset" or "OriginalItemSpec" && v is JsonValue sv && sv.TryGetValue<string>(out var str))
                    sb.Append(JsonValue.Create(Fingerprint().Replace(str, "*")).ToJsonString());
                else
                    sb.Append(CanonicalJson(v, childVol, k, contentRoots, volatileAssets));
            }
            return sb.Append('}').ToString();
        }
        if (node is JsonArray arr)
        {
            var items = arr.Select(x => x is null ? "null" : CanonicalJson(x, isVolatile, key, contentRoots, volatileAssets)).ToList();
            if (key is "Assets" or "Endpoints")
                items.Sort(StringComparer.Ordinal);
            return "[" + string.Join(',', items) + "]";
        }
        return node.ToJsonString();
    }

    /// <summary>
    /// Имя файла без случайного отпечатка (вида -xxxxxxxxxx- или .xxxxxxxxxx.) и без 32-значного GUID (например у TUnit).
    /// Свободнее сравнивается только тот самый файл, который повторные стоковые сборки дали разным: у соседнего фреймворка случайность надо увидеть отдельно.
    /// </summary>
    public static string MaskedName(string path) => Unique().Replace(Fingerprint().Replace(path, "*"), "*");

    /// <summary>В именах для [JSExport] и [JSImport] генератор .NET 8 и 9 пишет string.GetHashCode, а он в каждом процессе свой.</summary>
    [GeneratedRegex(@"(?<=(?:^|\.)__(Wrapper|signature)_\w+_)\d+$")]
    private static partial Regex Wrapper();

    /// <summary>Тот же process-local signatureHash, который [JSExport] в .NET 8 и 9 передаёт в JSFunctionBinding.BindManagedFunction внутри __GeneratedInitializer.__Register_.</summary>
    [GeneratedRegex(@"(?<=;ldstr S:[^;]+;ldc\.i4 )-?\d+(?=;)")]
    private static partial Regex BindHash();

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
            if (relative.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !IsOutput(relative))
                return;
            if (relative.Split(Path.DirectorySeparatorChar).Contains("obj") && Private.Any(name => relative.EndsWith(name, StringComparison.Ordinal)))
                return;
            using var stream = File.OpenRead(path);
            if (relative.EndsWith(".assets.cache", StringComparison.Ordinal))
                stream.Position = AssetsKey;
            found[relative] = Convert.ToHexStringLower(SHA256.HashData(stream));
        });
        return new(found, StringComparer.Ordinal);
    }

    /// <summary>То, что можно сравнить в файле, который меняется и у стоковой сборки: текст, канонический XML-документ или, у сборки, её типы, члены, IL и ссылки. null: ничего.</summary>
    public static string? Text(string path)
    {
        var info = new FileInfo(path);
        if (Path.GetExtension(path) is ".dll")
            return info.Length < 1 << 26 ? Names(path) : null;
        if (Path.GetExtension(path) is ".xml")
            return CanonicalXml(path);
        if (info.Length > 1 << 17)
            return Path.GetExtension(path) is ".json" or ".cs" ? File.ReadAllText(path) : null;
        var bytes = File.ReadAllBytes(path);
        return bytes.AsSpan().IndexOf((byte)0) >= 0 ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>
    /// Канонический XML для непостоянных файлов: в XML-документации сборки (doc/members) сортирует member (генераторы вроде PolySharp
    /// выдают типы в разном порядке), в модели DacFx (DataSchemaModel) убирает случайные Disambiguator и сортирует элементы в Model
    /// и Relationship. Прочие и повреждённые .xml — хеш сырых байтов.
    /// </summary>
    private static string CanonicalXml(string path)
    {
        try
        {
            if (new FileInfo(path).Length < 1 << 26)
            {
                var doc = System.Xml.Linq.XDocument.Load(path, System.Xml.Linq.LoadOptions.PreserveWhitespace);
                if (doc.Root?.Name.LocalName == "doc" && doc.Root.Element("members") is { } members)
                {
                    static bool Meaningful(System.Xml.Linq.XNode node) => node is not System.Xml.Linq.XText text || !string.IsNullOrWhiteSpace(text.Value);
                    var assembly = doc.Root.Element("assembly")?.ToString(System.Xml.Linq.SaveOptions.DisableFormatting) ?? "";
                    var items = members.Nodes().Where(Meaningful).Select(n => n.ToString(System.Xml.Linq.SaveOptions.DisableFormatting)).OrderBy(s => s, StringComparer.Ordinal);
                    var other = doc.Root.Nodes().Where(n => n is not System.Xml.Linq.XElement { Name.LocalName: "assembly" or "members" } && Meaningful(n)).Select(n => n.ToString(System.Xml.Linq.SaveOptions.DisableFormatting)).OrderBy(s => s, StringComparer.Ordinal);
                    var canonical = assembly + "\n" + string.Join('\n', items) + "\n" + string.Join('\n', other);
                    return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
                }
                if (doc.Root?.Name.LocalName == "DataSchemaModel" && doc.Root.Name.NamespaceName.StartsWith("http://schemas.microsoft.com/sqlserver/dac/", StringComparison.Ordinal))
                {
                    static string CanonicalDac(System.Xml.Linq.XElement el)
                    {
                        var attrs = el.Attributes().Where(a => a.Name.LocalName != "Disambiguator").OrderBy(a => a.Name.ToString(), StringComparer.Ordinal).Select(a => $"{a.Name.LocalName}=\"{a.Value}\"");
                        var children = el.Elements().Select(CanonicalDac).ToList();
                        if (el.Name.LocalName is "Model" or "Relationship")
                            children.Sort(StringComparer.Ordinal);
                        var text = el.HasElements ? "" : el.Value;
                        return $"<{el.Name.LocalName}{(attrs.Any() ? " " + string.Join(' ', attrs) : "")}>{text}{string.Concat(children)}</{el.Name.LocalName}>";
                    }
                    return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalDac(doc.Root))));
                }
            }
        }
        catch (Exception e) when (e is System.Xml.XmlException or IOException)
        {
        }
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <param name="unstable">Файлы, которые меняются и у стоковой сборки, с именами без случайных частей.</param>
    public static Dictionary<string, string> Read(string root, IReadOnlySet<string> unstable) => Without(Read(root), unstable, path => Text(Path.Combine(root, path)) ?? "");

    public static Dictionary<string, string> Without(IReadOnlyDictionary<string, string> files, IReadOnlySet<string> unstable, Func<string, string> text)
    {
        var found = new Dictionary<string, string>(files, StringComparer.Ordinal);
        var volatileAssets = new VolatileAssets(unstable);
        foreach (var path in files.Keys)
        {
            var name = MaskedName(path);
            if (!unstable.Contains(name))
                continue;
            found.Remove(path);
            found[name] = Loose(path, text, volatileAssets);
        }
        return found;
    }

    /// <summary>Как сравнивается файл, который меняется и у стоковой сборки.</summary>
    public static string LooseKind(string path) =>
        Path.GetExtension(path) is ".dll" ? "metadata, IL and references"
        : Path.GetExtension(path) is ".xml" ? "XML doc with sorted members"
        : Path.GetExtension(path) is ".json" && !path.Contains("browser-tools-key", StringComparison.Ordinal) ? "JSON without times and unstable asset hashes"
        : Path.GetExtension(path) is ".cs" ? "C# without GUIDs"
        : path.EndsWith("BrowserTools.Config.js", StringComparison.Ordinal) ? "JS without publicKey"
        : "presence only";

    /// <summary>То, что остаётся от такого файла для сравнения.</summary>
    public static string Loose(string path, Func<string, string> text, IReadOnlySet<string>? unstable = null) =>
        Loose(path, text, unstable is null ? VolatileAssets.Empty : new VolatileAssets(unstable));

    private static string Loose(string path, Func<string, string> text, VolatileAssets volatileAssets) =>
        // Сжатая копия ключа и сам ключ случайны целиком. У сборки постоянны метаданные, IL и ссылки, у .xml — состав member, у .cs — код без GUID.
        Path.GetExtension(path) is ".dll" or ".xml" ? text(path)
        : Path.GetExtension(path) is ".json" && !path.Contains("browser-tools-key", StringComparison.Ordinal) ? Mask(text(path), volatileAssets) + Manifest(text(path))
        : Path.GetExtension(path) is ".cs" ? Unique().Replace(text(path), "*")
        : path.EndsWith("BrowserTools.Config.js", StringComparison.Ordinal) ? PublicKey().Replace(text(path), "*")
        : "";

    /// <summary>Хеш в списке файлов для сервера маска скрывает, но он обязан быть хешем самого списка.</summary>
    private static string Manifest(string text) => Encoding.UTF8.GetBytes(text) is var content && AssetManifest.Is(content) && AssetManifest.Compute(content) != AssetManifest.HashOf(content) ? "\nthe hash inside is not its own" : "";

    private static readonly (OpCode[] Single, OpCode[] Multi) s_opcodes = BuildOpcodes();

    private static (OpCode[], OpCode[]) BuildOpcodes()
    {
        var single = new OpCode[256];
        var multi = new OpCode[256];
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            if (field.GetValue(null) is OpCode op)
            {
                var v = (ushort)op.Value;
                if (v < 256) single[v] = op;
                else if ((v >> 8) == 0xFE) multi[v & 0xFF] = op;
            }
        return (single, multi);
    }

    private static string Norm(string value) => Unique().Replace(Wrapper().Replace(value, ""), "*");

    /// <summary>Декодер сигнатур TypeSpecification/MethodSpecification по именам типов, без сырых индексов строк таблиц метаданных.</summary>
    private sealed class SignatureNames : ISignatureTypeProvider<string, object?>
    {
        public static readonly SignatureNames Instance = new();

        public static string TypeDef(MetadataReader reader, TypeDefinitionHandle handle)
        {
            var td = reader.GetTypeDefinition(handle);
            var name = Norm(reader.GetString(td.Name));
            var decl = td.GetDeclaringType();
            return decl.IsNil ? Norm(reader.GetString(td.Namespace)) + "." + name : TypeDef(reader, decl) + "+" + name;
        }

        public static string TypeRef(MetadataReader reader, TypeReferenceHandle handle)
        {
            var tr = reader.GetTypeReference(handle);
            var name = Norm(reader.GetString(tr.Name));
            return tr.ResolutionScope.Kind == HandleKind.TypeReference
                ? TypeRef(reader, (TypeReferenceHandle)tr.ResolutionScope) + "+" + name
                : Norm(reader.GetString(tr.Namespace)) + "." + name;
        }

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => TypeDef(reader, handle);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => TypeRef(reader, handle);
        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[{shape.Rank}]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPinnedType(string elementType) => "pinned " + elementType;
        public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments) => $"{genericType}<{string.Join(',', typeArguments)}>";
        public string GetGenericTypeParameter(object? genericContext, int index) => $"!{index}";
        public string GetGenericMethodParameter(object? genericContext, int index) => $"!!{index}";
        public string GetFunctionPointerType(MethodSignature<string> signature) => $"fnptr({string.Join(',', signature.ParameterTypes)})->{signature.ReturnType}";
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => $"{unmodifiedType} {(isRequired ? "modreq" : "modopt")}({modifier})";
    }

    private static string Names(string path) =>
        AssemblyLines(path) is { } lines ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines)))) : "";

    /// <summary>Типы, члены, IL и ссылки сборки в каноническом порядке, чтобы показать, чем расходятся два .dll. null, если метаданных нет.</summary>
    public static string[]? AssemblyLines(string path)
    {
        using var image = new PEReader(File.OpenRead(path));
        try
        {
            if (!image.HasMetadata)
                return null;
        }
        catch (BadImageFormatException)
        {
            // Среди образцов для тестов бывают и файлы, которые только называются сборками.
            return null;
        }
        var reader = image.GetMetadataReader();
        string TypeName(EntityHandle handle) => handle.IsNil ? "" : handle.Kind switch
        {
            HandleKind.TypeDefinition => SignatureNames.TypeDef(reader, (TypeDefinitionHandle)handle),
            HandleKind.TypeReference => SignatureNames.TypeRef(reader, (TypeReferenceHandle)handle),
            HandleKind.TypeSpecification => "TS:" + reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(SignatureNames.Instance, null),
            _ => handle.Kind.ToString(),
        };
        string Token(int tok)
        {
            if ((tok >> 24) == 0x70)
                return "S:" + Norm(reader.GetUserString(MetadataTokens.UserStringHandle(tok & 0x00FFFFFF)));
            var h = MetadataTokens.EntityHandle(tok);
            return h.IsNil ? "nil" : h.Kind switch
            {
                HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification => TypeName(h),
                HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)h) is var md ? $"{TypeName(md.GetDeclaringType())}.{Norm(reader.GetString(md.Name))}" : "",
                HandleKind.FieldDefinition => reader.GetFieldDefinition((FieldDefinitionHandle)h) is var fd ? $"{TypeName(fd.GetDeclaringType())}.{Norm(reader.GetString(fd.Name))}" : "",
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)h) is var mr ? $"{TypeName(mr.Parent)}.{Norm(reader.GetString(mr.Name))}" : "",
                HandleKind.MethodSpecification => reader.GetMethodSpecification((MethodSpecificationHandle)h) is var ms ? $"MS:{Token(MetadataTokens.GetToken(ms.Method))}<{string.Join(',', ms.DecodeSignature(SignatureNames.Instance, null))}>" : "",
                HandleKind.StandaloneSignature => "SIG",
                _ => h.Kind.ToString(),
            };
        }
        string Disasm(byte[] il, bool unordered = false)
        {
            var ops = unordered ? new List<string>() : null;
            var sb = new StringBuilder();
            var i = 0;
            while (i < il.Length)
            {
                OpCode op;
                if (il[i] == 0xFE && i + 1 < il.Length) { op = s_opcodes.Multi[il[i + 1]]; i += 2; }
                else { op = s_opcodes.Single[il[i]]; i += 1; }
                if (unordered) sb.Clear();
                var name = op.Name ?? "";
                if (unordered && op.OperandType is OperandType.ShortInlineBrTarget or OperandType.InlineBrTarget && name.EndsWith(".s", StringComparison.Ordinal))
                    name = name[..^2];
                sb.Append(name);
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget:
                        if (!unordered) sb.Append(' ').Append(il[i]);
                        i += 1; break;
                    case OperandType.ShortInlineI or OperandType.ShortInlineVar:
                        sb.Append(' ').Append(il[i]); i += 1; break;
                    case OperandType.InlineVar:
                        sb.Append(' ').Append(BinaryPrimitives.ReadUInt16LittleEndian(il.AsSpan(i))); i += 2; break;
                    case OperandType.InlineBrTarget:
                        if (!unordered) sb.Append(' ').Append(BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(i)));
                        i += 4; break;
                    case OperandType.InlineI or OperandType.ShortInlineR:
                        sb.Append(' ').Append(BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(i))); i += 4; break;
                    case OperandType.InlineI8 or OperandType.InlineR:
                        sb.Append(' ').Append(BinaryPrimitives.ReadInt64LittleEndian(il.AsSpan(i))); i += 8; break;
                    case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok or OperandType.InlineSig or OperandType.InlineString:
                        sb.Append(' ').Append(Token(BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(i)))); i += 4; break;
                    case OperandType.InlineSwitch:
                        var n = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(i)); i += 4;
                        sb.Append(' ').Append(n);
                        for (var k = 0; k < n; k++) { sb.Append(',').Append(BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(i))); i += 4; }
                        break;
                }
                if (unordered) ops!.Add(sb.ToString());
                else sb.Append(';');
            }
            if (unordered)
            {
                ops!.Sort(StringComparer.Ordinal);
                return string.Join(';', ops);
            }
            return sb.ToString();
        }
        var lines = new List<string>();
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            // CsWinRT оставляет один класс из одинаковых, и какой именно, решает порядок хешей в процессе.
            var ns = reader.GetString(type.Namespace);
            if (ns.EndsWith("VtableClasses", StringComparison.Ordinal))
                continue;
            var fullType = SignatureNames.TypeDef(reader, handle);
            // Имена с угловой скобкой придумывает компилятор, и в них стоят номера.
            if (fullType.Contains('<'))
                continue;
            lines.Add($"T {fullType} : {TypeName(type.BaseType)}");
            foreach (var fh in type.GetFields())
            {
                var field = reader.GetFieldDefinition(fh);
                var fn = Norm(reader.GetString(field.Name));
                if (!fn.Contains('<'))
                    lines.Add($"F {fullType}.{fn} {field.Attributes}");
            }
            // В GlobalVtableLookup генератор CsWinRT выводит ветки if (typeName == ...) в порядке хешей процесса.
            var isVtableLookup = ns.StartsWith("WinRT.", StringComparison.Ordinal) && ns.EndsWith("GenericHelpers", StringComparison.Ordinal) && reader.GetString(type.Name) == "GlobalVtableLookup";
            var isJsExportInit = ns == "System.Runtime.InteropServices.JavaScript" && reader.GetString(type.Name) == "__GeneratedInitializer";
            foreach (var mh in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(mh);
                var mn = Norm(reader.GetString(method.Name));
                if (mn.Contains('<'))
                    continue;
                var unordered = isVtableLookup && mn is "LookupVtableEntries" or "LookupRuntimeClassName";
                var il = method.RelativeVirtualAddress != 0 ? Disasm(image.GetMethodBody(method.RelativeVirtualAddress).GetILBytes() ?? [], unordered) : "";
                if (isJsExportInit && mn == "__Register_")
                    il = BindHash().Replace(il, "*");
                lines.Add($"M {fullType}.{mn} {method.Attributes} [{il}]");
            }
        }
        foreach (var handle in reader.AssemblyReferences)
        {
            var reference = reader.GetAssemblyReference(handle);
            lines.Add($"R {reader.GetString(reference.Name)} {reference.Version}");
        }
        foreach (var handle in reader.ManifestResources)
            lines.Add($"RES {reader.GetString(reader.GetManifestResource(handle).Name)}");
        lines.Sort(StringComparer.Ordinal);
        return [.. lines];
    }

    /// <summary>Заголовок строки метода (до тела IL в квадратных скобках), либо вся строка для типов, полей и ссылок.</summary>
    public static string LineHead(string line) =>
        line.StartsWith("M ", StringComparison.Ordinal) && line.IndexOf('[') is >= 0 and var idx ? line[..idx].TrimEnd() : line;

    private static bool IsControlFlowOp(string op) =>
        op.StartsWith("br", StringComparison.Ordinal)
        || op.StartsWith("beq", StringComparison.Ordinal)
        || op.StartsWith("bne", StringComparison.Ordinal)
        || op.StartsWith("bge", StringComparison.Ordinal)
        || op.StartsWith("bgt", StringComparison.Ordinal)
        || op.StartsWith("ble", StringComparison.Ordinal)
        || op.StartsWith("blt", StringComparison.Ordinal)
        || op.StartsWith("switch", StringComparison.Ordinal)
        || op.StartsWith("ret", StringComparison.Ordinal)
        || op.StartsWith("throw", StringComparison.Ordinal)
        || op.StartsWith("leave", StringComparison.Ordinal)
        || op.StartsWith("endfinally", StringComparison.Ordinal);

    private static string? MatchingLdloc(string stloc) => stloc switch
    {
        "stloc.0" => "ldloc.0",
        "stloc.1" => "ldloc.1",
        "stloc.2" => "ldloc.2",
        "stloc.3" => "ldloc.3",
        _ when stloc.StartsWith("stloc.s ", StringComparison.Ordinal) => "ldloc.s " + stloc["stloc.s ".Length..],
        _ when stloc.StartsWith("stloc ", StringComparison.Ordinal) => "ldloc " + stloc["stloc ".Length..],
        _ => null,
    };

    /// <summary>
    /// Упорядочивает только подряд идущие записи инициализатора Dictionary&lt;K,V&gt; (после newobj Dictionary`2..ctor:
    /// dup или stloc/ldloc + вычисление ключа и значения + callvirt set_Item/Add). Каждая пара (ключ, значение)
    /// остаётся неделимой, а код вне инициализатора словаря не переставляется.
    /// </summary>
    public static string CanonicalizeDictionaryInitializers(string line)
    {
        if (!line.StartsWith("M ", StringComparison.Ordinal))
            return line;
        var bStart = line.IndexOf('[');
        if (bStart < 0 || !line.EndsWith(']'))
            return line;
        var body = line[(bStart + 1)..^1];
        if (!body.Contains("newobj TS:System.Collections.Generic.Dictionary`2<", StringComparison.Ordinal))
            return line;
        var ops = body.Split(';');
        var canonical = CanonicalizeDictOps(ops);
        return line[..(bStart + 1)] + string.Join(';', canonical) + "]";
    }

    private static List<string> CanonicalizeDictOps(ReadOnlySpan<string> ops)
    {
        var result = new List<string>(ops.Length);
        var i = 0;
        while (i < ops.Length)
        {
            var op = ops[i];
            result.Add(op);
            if (op.StartsWith("newobj TS:System.Collections.Generic.Dictionary`2<", StringComparison.Ordinal)
                && op.EndsWith(">..ctor", StringComparison.Ordinal))
            {
                var dictType = op["newobj ".Length..^"..ctor".Length];
                var setItem = $"callvirt {dictType}.set_Item";
                var addItem = $"callvirt {dictType}.Add";
                string entryStart;
                if (i + 1 < ops.Length && MatchingLdloc(ops[i + 1]) is { } ldloc)
                {
                    result.Add(ops[i + 1]);
                    entryStart = ldloc;
                    i += 2;
                }
                else
                {
                    entryStart = "dup";
                    i += 1;
                }
                var entries = new List<string>();
                while (i < ops.Length && ops[i] == entryStart)
                {
                    var j = i + 1;
                    var found = -1;
                    while (j < ops.Length)
                    {
                        if (ops[j] == setItem || ops[j] == addItem)
                        {
                            found = j;
                            break;
                        }
                        if (ops[j] == op || IsControlFlowOp(ops[j]))
                            break;
                        j++;
                    }
                    if (found < 0)
                        break;
                    var end = found + 1;
                    var hasNop = end < ops.Length && ops[end] == "nop";
                    if (hasNop)
                        end++;
                    var inner = CanonicalizeDictOps(ops[(i + 1)..found]);
                    var entry = entryStart + ";" + string.Join(';', inner) + ";" + ops[found] + (hasNop ? ";nop" : "");
                    entries.Add(entry);
                    i = end;
                }
                if (entries.Count > 1)
                    entries.Sort(StringComparer.Ordinal);
                foreach (var entry in entries)
                    result.Add(entry);
                continue;
            }
            i++;
        }
        return result;
    }

    private const string ComputeSpanHashCall = "call .<PrivateImplementationDetails>.ComputeSpanHash";
    private const string ComputeReadOnlySpanHashCall = "call .<PrivateImplementationDetails>.ComputeReadOnlySpanHash";

    /// <summary>Отличается ли пара тел одного метода наличием вызова Roslyn ComputeSpanHash/ComputeReadOnlySpanHash (гонка в DecisionDagRewriter).</summary>
    public static bool IsSpanHashRace(string lineA, string lineB)
    {
        static (bool Span, bool RoSpan) Has(string line) =>
            (line.Contains(ComputeSpanHashCall, StringComparison.Ordinal),
             line.Contains(ComputeReadOnlySpanHashCall, StringComparison.Ordinal));
        var a = Has(lineA);
        var b = Has(lineB);
        return a != b;
    }

    /// <summary>Разбор отличий двух сборок одного и того же .dll по AssemblyLines.</summary>
    public sealed record AssemblyDiff(
        List<string> DictOrderMethods,
        List<(string Head, string[] LinesA, string[] LinesB)> SpanHashRaceMethods,
        List<(string Head, string[] LinesA, string[] LinesB)> OtherDifferences)
    {
        public bool IsRawBytesOnly => DictOrderMethods.Count == 0 && SpanHashRaceMethods.Count == 0 && OtherDifferences.Count == 0;
    }

    /// <summary>Классифицирует отличия двух вариантов одного .dll: только сырые байты PE, порядок записей словаря, гонка ComputeSpanHash или прочее.</summary>
    public static AssemblyDiff AnalyzeAssemblyPair(string[] linesA, string[] linesB)
    {
        var (onlyA, onlyB) = MultisetDiff(linesA, linesB);
        var dictOrder = new List<string>();
        var spanHash = new List<(string, string[], string[])>();
        var other = new List<(string, string[], string[])>();
        if (onlyA.Count == 0 && onlyB.Count == 0)
            return new(dictOrder, spanHash, other);
        var byHeadA = onlyA.GroupBy(LineHead, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var byHeadB = onlyB.GroupBy(LineHead, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        foreach (var head in byHeadA.Keys.Union(byHeadB.Keys, StringComparer.Ordinal).OrderBy(h => h, StringComparer.Ordinal))
        {
            var a = byHeadA.GetValueOrDefault(head, []);
            var b = byHeadB.GetValueOrDefault(head, []);
            if (head.StartsWith("M ", StringComparison.Ordinal) && a.Length == b.Length)
            {
                var canonA = a.Select(CanonicalizeDictionaryInitializers).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                var canonB = b.Select(CanonicalizeDictionaryInitializers).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                if (canonA.SequenceEqual(canonB, StringComparer.Ordinal))
                {
                    dictOrder.Add(head);
                    continue;
                }
                if (canonA.Length == 1 && IsSpanHashRace(canonA[0], canonB[0]))
                {
                    spanHash.Add((head, canonA, canonB));
                    continue;
                }
                other.Add((head, canonA, canonB));
            }
            else
            {
                other.Add((head, a, b));
            }
        }
        return new(dictOrder, spanHash, other);
    }

    private static (List<string> OnlyA, List<string> OnlyB) MultisetDiff(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var x in a)
            counts[x] = counts.GetValueOrDefault(x) + 1;
        var onlyB = new List<string>();
        foreach (var x in b)
        {
            if (counts.TryGetValue(x, out var c) && c > 0)
                counts[x] = c - 1;
            else
                onlyB.Add(x);
        }
        var onlyA = new List<string>();
        foreach (var (x, c) in counts)
            for (var k = 0; k < c; k++)
                onlyA.Add(x);
        return (onlyA, onlyB);
    }

    /// <summary>
    /// Зафиксированная на повторных стоковых сборках нестабильность файлов: какие именно отличия показал сам сток.
    /// Сравнение с движком принимает только те виды отличий, которые доказаны на этом самом файле в повторных стоковых сборках.
    /// </summary>
    public sealed class StockVariance
    {
        public HashSet<string> Files { get; } = new(StringComparer.Ordinal);
        public HashSet<string> RawOnlyDlls { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>> DictOrderMethods { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, HashSet<string>>> SpanHashVariants { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>> UnexplainedDllMethods { get; } = new(StringComparer.Ordinal);

        public bool HasDictOrder(string maskedPath) => DictOrderMethods.ContainsKey(maskedPath);

        public void RecordDllPair(string maskedPath, string[]? linesA, string[]? linesB)
        {
            Files.Add(maskedPath);
            if (linesA is null || linesB is null)
                return;
            var diff = AnalyzeAssemblyPair(linesA, linesB);
            if (diff.IsRawBytesOnly)
            {
                if (!DictOrderMethods.ContainsKey(maskedPath) && !SpanHashVariants.ContainsKey(maskedPath) && !UnexplainedDllMethods.ContainsKey(maskedPath))
                    RawOnlyDlls.Add(maskedPath);
                return;
            }
            RawOnlyDlls.Remove(maskedPath);
            if (diff.DictOrderMethods.Count > 0)
            {
                if (!DictOrderMethods.TryGetValue(maskedPath, out var set))
                    DictOrderMethods[maskedPath] = set = new(StringComparer.Ordinal);
                set.UnionWith(diff.DictOrderMethods);
            }
            foreach (var (head, ca, cb) in diff.SpanHashRaceMethods)
            {
                if (!SpanHashVariants.TryGetValue(maskedPath, out var byMethod))
                    SpanHashVariants[maskedPath] = byMethod = new(StringComparer.Ordinal);
                if (!byMethod.TryGetValue(head, out var variants))
                    byMethod[head] = variants = new(StringComparer.Ordinal);
                variants.UnionWith(ca);
                variants.UnionWith(cb);
            }
            if (diff.OtherDifferences.Count > 0)
            {
                if (!UnexplainedDllMethods.TryGetValue(maskedPath, out var set))
                    UnexplainedDllMethods[maskedPath] = set = new(StringComparer.Ordinal);
                foreach (var (head, _, _) in diff.OtherDifferences)
                    set.Add(head);
            }
        }

        /// <summary>Описание способа сравнения конкретного .dll по доказанным стоковым отличиям.</summary>
        public string DllKind(string maskedPath)
        {
            var hasDict = DictOrderMethods.ContainsKey(maskedPath);
            var hasSpan = SpanHashVariants.ContainsKey(maskedPath);
            return (hasDict, hasSpan) switch
            {
                (true, true) => "metadata, IL (canonical dict inits + stock span-hash variants) and references",
                (true, false) => "metadata, IL (canonical dict inits) and references",
                (false, true) => "metadata, IL (stock span-hash variants) and references",
                _ => "metadata, IL and references",
            };
        }

        /// <summary>
        /// Сверяет AssemblyLines движка со стоком, принимая только доказанные стоковые отличия для этого файла:
        /// канонический порядок записей Dictionary — если сток сам его менял, и конкретные варианты IL гонки
        /// Compute[ReadOnly]SpanHash — только если оба варианта (стоковый и движковый) зафиксированы в повторных стоковых сборках.
        /// Возвращает оставшиеся непринятые строки отличий (пустой список = равны).
        /// </summary>
        public List<string> CompareDll(string maskedPath, string[] expectedLines, string[] actualLines)
        {
            var canon = HasDictOrder(maskedPath);
            var exp = canon ? expectedLines.Select(CanonicalizeDictionaryInitializers).OrderBy(x => x, StringComparer.Ordinal).ToArray() : expectedLines;
            var act = canon ? actualLines.Select(CanonicalizeDictionaryInitializers).OrderBy(x => x, StringComparer.Ordinal).ToArray() : actualLines;
            var (onlyExp, onlyAct) = MultisetDiff(exp, act);
            if (onlyExp.Count == 0 && onlyAct.Count == 0)
                return [];
            var byHeadExp = onlyExp.GroupBy(LineHead, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            var byHeadAct = onlyAct.GroupBy(LineHead, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            SpanHashVariants.TryGetValue(maskedPath, out var knownSpan);
            var rejected = new List<string>();
            foreach (var head in byHeadExp.Keys.Union(byHeadAct.Keys, StringComparer.Ordinal).OrderBy(h => h, StringComparer.Ordinal))
            {
                var e = byHeadExp.GetValueOrDefault(head, []);
                var a = byHeadAct.GetValueOrDefault(head, []);
                if (knownSpan is not null
                    && knownSpan.TryGetValue(head, out var variants)
                    && variants.Count >= 2
                    && e.Length == a.Length
                    && e.All(variants.Contains)
                    && a.All(variants.Contains))
                    continue;
                foreach (var line in a)
                    rejected.Add("engine: " + line);
                foreach (var line in e)
                    rejected.Add("stock:  " + line);
            }
            return rejected;
        }

        /// <summary>Краткий отчёт о том, какие именно отличия показали повторные стоковые сборки.</summary>
        public List<string> FormatSummary(string name)
        {
            if (Files.Count == 0)
                return [$"{name}: repeated stock builds were identical byte for byte"];
            var lines = new List<string> { $"{name}: repeated stock builds differed in {Files.Count} file(s):" };
            if (DictOrderMethods.Count > 0)
            {
                var methods = DictOrderMethods.Values.SelectMany(s => s).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                var sample = string.Join(", ", methods.Take(5).Select(ShortMethod));
                var more = methods.Length > 5 ? $" (+{methods.Length - 5} more)" : "";
                lines.Add($"  - dictionary initializer order: {DictOrderMethods.Count} .dll file(s), {methods.Length} method(s) ({sample}{more})");
            }
            if (SpanHashVariants.Count > 0)
            {
                var methods = SpanHashVariants.Values.SelectMany(d => d.Keys).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                lines.Add($"  - Roslyn span-hash switch race (exact stock IL variants recorded): {SpanHashVariants.Count} .dll file(s), {methods.Length} method(s) ({string.Join(", ", methods.Select(ShortMethod))})");
            }
            if (RawOnlyDlls.Count > 0)
                lines.Add($"  - raw PE bytes/MVID only (identical metadata, IL and references): {RawOnlyDlls.Count} .dll file(s)");
            if (UnexplainedDllMethods.Count > 0)
            {
                var methods = UnexplainedDllMethods.Values.SelectMany(s => s).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                lines.Add($"  - unexplained .dll IL/metadata variance (NOT excused): {UnexplainedDllMethods.Count} .dll file(s), {methods.Length} item(s) ({string.Join(", ", methods.Take(5).Select(ShortMethod))})");
            }
            var nonDlls = Files.Where(f => !f.EndsWith(".dll", StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal).ToArray();
            if (nonDlls.Length > 0)
            {
                foreach (var group in nonDlls.GroupBy(LooseKind, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
                {
                    var sample = string.Join(", ", group.Take(4));
                    var more = group.Count() > 4 ? $" (+{group.Count() - 4} more)" : "";
                    lines.Add($"  - {group.Key}: {group.Count()} file(s) ({sample}{more})");
                }
            }
            return lines;

            static string ShortMethod(string head)
            {
                if (!head.StartsWith("M ", StringComparison.Ordinal))
                    return head;
                var rest = head[2..];
                var space = rest.IndexOf(' ');
                return space > 0 ? rest[..space] : rest;
            }
        }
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
