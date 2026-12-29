using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

// Готовит анализаторы и генераторы самого SDK к компиляции вместе с воркером:
//   known <папка SDK> <папка воркера> <папка результата>
// Кладёт в неё сборки, корни для ILC (типы, которые Roslyn создаёт по имени) и Known.cs: какие файлы скомпилированы.
var (sdk, worker, target) = (Path.GetFullPath(args[0]), args[1], Path.GetFullPath(args[2]));
var packs = Path.GetFullPath(Path.Combine(sdk, "..", "..", "packs"));
var folders = new List<string>
{
    Path.Combine(sdk, "Sdks/Microsoft.NET.Sdk/analyzers"),
    Path.Combine(sdk, "Sdks/Microsoft.NET.Sdk/codestyle/cs"),
    Path.Combine(sdk, "Sdks/Microsoft.NET.Sdk.Razor/source-generators"),
    Path.Combine(sdk, "Sdks/Microsoft.NET.Sdk.Web/analyzers/cs"),
};
// Версию пакета со ссылочными сборками называет сам SDK. Рядом могут лежать пакеты других SDK.
var bundled = XDocument.Load(Path.Combine(sdk, "Microsoft.NETCoreSdk.BundledVersions.props"));
var framework = "net" + Path.GetFileName(sdk).Split('.')[0] + ".0";
foreach (var pack in new[] { "Microsoft.NETCore.App", "Microsoft.AspNetCore.App" })
{
    var version = bundled.Descendants("KnownFrameworkReference")
        .First(item => (string?)item.Attribute("Include") == pack && (string?)item.Attribute("TargetFramework") == framework).Attribute("TargetingPackVersion")!.Value;
    folders.Add(Path.Combine(packs, pack + ".Ref", version, "analyzers/dotnet/cs"));
}

if (Directory.Exists(target))
    Directory.Delete(target, recursive: true);
var assemblies = Directory.CreateDirectory(Path.Combine(target, "assemblies")).FullName;
var known = new StringBuilder();
var roots = new XElement("linker");
var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
// Слова из строк всех анализаторов: среди них имена членов, которые они ищут через отражение.
var words = new HashSet<string>(StringComparer.Ordinal);
foreach (var file in folders.Where(Directory.Exists).SelectMany(folder => Directory.GetFiles(folder, "*.dll")).Order(StringComparer.Ordinal))
{
    using var pe = new PEReader(File.OpenRead(file));
    var reader = pe.GetMetadataReader();
    var name = reader.GetString(reader.GetAssemblyDefinition().Name);
    // Типы Visual Basic и исправления для редактора компилятору C# не нужны, а последние к тому же ссылаются на Workspaces.
    if (name.Contains("VisualBasic", StringComparison.Ordinal) || Fixes().IsMatch(name))
        continue;
    if (!names.TryAdd(name, file))
        throw new InvalidOperationException($"сборка {name} встречается дважды: {names[name]} и {file}");
    var types = reader.TypeDefinitions.Select(reader.GetTypeDefinition).Where(IsCreatedByName).Select(type => FullName(reader, type)).ToArray();
    File.Copy(file, Path.Combine(assemblies, name + ".dll"));
    known.AppendLine($"        [\"{Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)))}\"] = \"{name}\",");
    var kept = types.Select(type => Keep(type, new XElement("method", new XAttribute("name", ".ctor")))).ToList();
    foreach (var type in reader.TypeDefinitions.Select(reader.GetTypeDefinition))
    {
        // Какие методы правило форматирования переопределило, Roslyn выясняет отражением. Без них правило молча выпало бы из цепочки.
        if (IsRule(type))
            kept.Add(new XElement("type", new XAttribute("fullname", FullName(reader, type)), new XAttribute("preserve", "methods")));
        // Настройки в комментариях // lang=...,имя — это имена значений перечисления.
        // Строки сборки ILC оставляет, только если скомпилирован этот метод, а анализаторы берут их из ResourceManager сами.
        else if (FullName(reader, type) == "System.SR" && type.GetMethods().Any(method => reader.GetString(reader.GetMethodDefinition(method).Name) == "GetResourceString"))
            kept.Add(Keep("System.SR", new XElement("method", new XAttribute("name", "GetResourceString"))));
        else if (BaseOf(type) == "System.Enum" && reader.GetString(type.Name).EndsWith("Options", StringComparison.Ordinal))
            kept.Add(new XElement("type", new XAttribute("fullname", FullName(reader, type)), new XAttribute("preserve", "fields")));
    }
    if (kept.Count > 0)
        roots.Add(new XElement("assembly", new XAttribute("fullname", name), kept));
    for (var handle = reader.GetNextHandle(MetadataTokens.UserStringHandle(0)); !handle.IsNil; handle = reader.GetNextHandle(handle))
        words.Add(reader.GetUserString(handle));

    string? BaseOf(TypeDefinition type) => type.BaseType.Kind switch
    {
        HandleKind.TypeReference when reader.GetTypeReference((TypeReferenceHandle)type.BaseType) is var parent => reader.GetString(parent.Namespace) + "." + reader.GetString(parent.Name),
        HandleKind.TypeDefinition when !type.BaseType.IsNil => FullName(reader, reader.GetTypeDefinition((TypeDefinitionHandle)type.BaseType)),
        _ => null,
    };

    bool IsRule(TypeDefinition type)
    {
        const string Rule = "Microsoft.CodeAnalysis.Formatting.Rules.AbstractFormattingRule";
        while (true)
        {
            if (FullName(reader, type) == Rule || BaseOf(type) is { } parent && parent.EndsWith("FormattingRule", StringComparison.Ordinal))
                return true;
            if (type.BaseType.Kind != HandleKind.TypeDefinition || type.BaseType.IsNil)
                return false;
            type = reader.GetTypeDefinition((TypeDefinitionHandle)type.BaseType);
        }
    }

    bool IsCreatedByName(TypeDefinition type) => type.GetCustomAttributes().Any(handle => reader.GetCustomAttribute(handle).Constructor is { Kind: HandleKind.MemberReference } constructor
        && reader.GetMemberReference((MemberReferenceHandle)constructor).Parent is { Kind: HandleKind.TypeReference } parent
        && reader.GetString(reader.GetTypeReference((TypeReferenceHandle)parent).Name) is "DiagnosticAnalyzerAttribute" or "GeneratorAttribute");
}

// Анализаторы спрашивают у Roslyn по имени то, чего нет в версии, с которой они собраны. Не найдя члена, они молча идут другим путём,
// поэтому остаются все свойства и поля, чьи имена у них названы.
foreach (var name in new[] { "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp" })
{
    using var pe = new PEReader(File.OpenRead(Path.Combine(worker, name + ".dll")));
    var reader = pe.GetMetadataReader();
    var kept = new List<XElement>();
    foreach (var type in reader.TypeDefinitions.Select(reader.GetTypeDefinition))
    {
        var members = type.GetProperties().Select(reader.GetPropertyDefinition).Where(property => (IsPublic(type) || IsProvider(type)) && words.Contains(reader.GetString(property.Name)))
            .Select(property => new XElement("property", new XAttribute("name", reader.GetString(property.Name))))
            .Concat(type.GetFields().Select(reader.GetFieldDefinition).Where(field => IsProvider(type) && words.Contains(reader.GetString(field.Name)))
                .Select(field => new XElement("field", new XAttribute("name", reader.GetString(field.Name))))).ToArray();
        if (members.Length > 0)
            kept.Add(Keep(FullName(reader, type), members));
    }
    roots.Add(new XElement("assembly", new XAttribute("fullname", name), kept));

    static bool IsPublic(TypeDefinition type) => (type.Attributes & TypeAttributes.VisibilityMask) is TypeAttributes.Public or TypeAttributes.NestedPublic;

    // У настроек анализаторы читают закрытые поля, чтобы не разбирать одни и те же настройки для каждого файла.
    bool IsProvider(TypeDefinition type) => reader.GetString(type.Name).Contains("AnalyzerConfigOptions", StringComparison.Ordinal);
}

File.WriteAllText(Path.Combine(target, "roots.xml"), roots.ToString());
File.WriteAllText(Path.Combine(target, "Known.cs"), $$"""
    // <auto-generated/>
    /// <summary>Сборки, скомпилированные вместе с воркером: SHA-256 файла и имя.</summary>
    internal static class Known
    {
        public static readonly System.Collections.Generic.Dictionary<string, string> Assemblies = new()
        {
    {{known}}    };
    }
    """);
Console.WriteLine($"анализаторы SDK: {names.Count} сборок");

partial class Program
{
    private static XElement Keep(string type, params XElement[] members) => new("type", new XAttribute("fullname", type), new XAttribute("preserve", "nothing"), members);

    // Вложенный тип в описании корней пишется через косую черту.
    private static string FullName(MetadataReader reader, TypeDefinition type) => type.GetDeclaringType() is { IsNil: false } outer
        ? FullName(reader, reader.GetTypeDefinition(outer)) + "/" + reader.GetString(type.Name)
        : type.Namespace.IsNil ? reader.GetString(type.Name) : reader.GetString(type.Namespace) + "." + reader.GetString(type.Name);

    [GeneratedRegex(@"(CodeFixes|\.Fixes)$")]
    private static partial Regex Fixes();
}
