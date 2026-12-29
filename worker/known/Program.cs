using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

// Готовит анализаторы и генераторы к компиляции вместе с воркером:
//   known <папка SDK> <папка воркера> <папка результата> [--package <папка пакета>]... [сборка.dll]...
// Кроме анализаторов самого SDK берёт их версии для прежних .NET из распакованных пакетов (--package) и любые названные сборки с их зависимостями.
// Кладёт в папку сборки вместе с Roslyn и воркером, корни для ILC (типы, которые Roslyn создаёт по имени) и Known.cs: какие файлы скомпилированы.
var (sdk, worker, target) = (Path.GetFullPath(args[0]), Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
var (packages, extras) = (new List<string>(), new List<string>());
for (var i = 3; i < args.Length; i++)
{
    if (args[i] == "--package")
        packages.Add(Path.GetFullPath(args[++i]));
    else
        extras.Add(Path.GetFullPath(args[i]));
}
var dotnet = Path.GetFullPath(Path.Combine(sdk, "..", ".."));
var major = Path.GetFileName(sdk).Split('.')[0];
var folders = new List<string>
{
    Path.Combine(sdk, "Sdks/Microsoft.NET.Sdk/analyzers"),
    Path.Combine(sdk, "Sdks/Microsoft.NET.Sdk/codestyle/cs"),
    Path.Combine(sdk, "Sdks/Microsoft.NET.Sdk.Razor/source-generators"),
    Path.Combine(sdk, "Sdks/Microsoft.NET.Sdk.Web/analyzers/cs"),
};
// Версию пакета со ссылочными сборками называет сам SDK. Рядом могут лежать пакеты других SDK.
var bundled = XDocument.Load(Path.Combine(sdk, "Microsoft.NETCoreSdk.BundledVersions.props"));
foreach (var pack in new[] { "Microsoft.NETCore.App", "Microsoft.AspNetCore.App" })
{
    var version = bundled.Descendants("KnownFrameworkReference")
        .First(item => (string?)item.Attribute("Include") == pack && (string?)item.Attribute("TargetFramework") == $"net{major}.0").Attribute("TargetingPackVersion")!.Value;
    folders.Add(Path.Combine(dotnet, "packs", pack + ".Ref", version, "analyzers/dotnet/cs"));
}

// Эти имена в программе уже заняты. Roslyn и среда выполнения достаются анализатору и у стокового csc: сначала он ищет зависимости у себя.
var framework = Directory.GetDirectories(Path.Combine(dotnet, "shared", "Microsoft.NETCore.App"), major + ".*").MaxBy(folder => Version.TryParse(Path.GetFileName(folder), out var version) ? version : new Version())
    ?? throw new InvalidOperationException($"рядом с SDK {sdk} нет среды выполнения .NET {major}");
var occupied = new[] { framework, worker, sdk }.SelectMany(folder => Directory.GetFiles(folder, "*.dll")).Select(file => Path.GetFileNameWithoutExtension(file)).ToHashSet(StringComparer.OrdinalIgnoreCase);
var provided = new Dictionary<string, Version?>(StringComparer.OrdinalIgnoreCase);

// Одинаковые имена бывают у версий одной сборки. Первая остаётся под своим, у остальных к имени внутри программы добавлен хеш.
var inputs = new List<Input>();
var own = folders.Where(Directory.Exists).SelectMany(folder => Directory.GetFiles(folder, "*.dll")).Order(StringComparer.Ordinal)
    .Concat(packages.SelectMany(package => Directory.GetFiles(Path.Combine(package, "analyzers", "dotnet"), "*.dll", SearchOption.AllDirectories)
        .Where(file => Path.GetFileName(Path.GetDirectoryName(file)) == "cs").Order(StringComparer.Ordinal))).Select(file => (file, isExtra: false));
foreach (var (file, isExtra) in own.Concat(extras.Select(file => (file, isExtra: true))))
{
    var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
    if (inputs.Any(input => input.Hash == hash))
        continue;
    using var pe = new PEReader(File.OpenRead(file));
    var reader = pe.GetMetadataReader();
    var definition = reader.GetAssemblyDefinition();
    var name = reader.GetString(definition.Name);
    // Типы Visual Basic и исправления для редактора компилятору C# не нужны, а последние к тому же ссылаются на Workspaces.
    if (isExtra ? IsProvided(name, definition.Version) : name.Contains("VisualBasic", StringComparison.Ordinal) || Fixes().IsMatch(name))
        continue;
    var isTaken = occupied.Contains(name) || inputs.Any(input => input.Unique.Equals(name, StringComparison.OrdinalIgnoreCase));
    inputs.Add(new Input(file, name, isTaken ? $"{name}.{hash[..8]}" : name, definition.Version, hash, isExtra));
}
var isRenaming = inputs.Any(input => input.Name != input.Unique);

if (Directory.Exists(target))
    Directory.Delete(target, recursive: true);
var assemblies = Directory.CreateDirectory(Path.Combine(target, "assemblies")).FullName;
var known = new StringBuilder();
var roots = new XElement("linker");
var originals = new StringBuilder();
var needs = new StringBuilder();
var hooks = isRenaming ? new Hooks(Path.Combine(worker, "sfah-worker-roslyn.dll")) : null;
// Слова из строк всех анализаторов: среди них имена членов, которые они ищут через отражение.
var words = new HashSet<string>(StringComparer.Ordinal);
foreach (var input in inputs)
{
    using var pe = new PEReader(File.OpenRead(input.File));
    var reader = pe.GetMetadataReader();
    var types = reader.TypeDefinitions.Select(reader.GetTypeDefinition).Where(IsCreatedByName).Select(type => FullName(reader, type)).ToArray();
    var used = Write(input);
    known.AppendLine($"        [\"{input.Hash}\"] = \"{input.Unique}\",");
    if (input.Name != input.Unique)
        originals.AppendLine($"        [\"{input.Unique}\"] = \"{input.Name}\",");
    if (used.Length > 0)
        needs.AppendLine($"        [\"{input.Hash}\"] = [{string.Join(", ", used.Select(one => $"\"{one.Hash}\""))}],");
    for (var handle = reader.GetNextHandle(MetadataTokens.UserStringHandle(0)); !handle.IsNil; handle = reader.GetNextHandle(handle))
        words.Add(reader.GetUserString(handle));
    if (input.IsExtra)
    {
        roots.Add(new XElement("assembly", new XAttribute("fullname", input.Unique), new XAttribute("preserve", "all")));
        continue;
    }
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
        roots.Add(new XElement("assembly", new XAttribute("fullname", input.Unique), kept));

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
// поэтому остаются все типы, свойства, методы и поля, чьи имена у них названы. Имя метода With... бывает составлено из имени свойства.
foreach (var name in new[] { "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp" })
{
    using var pe = new PEReader(File.OpenRead(Path.Combine(worker, name + ".dll")));
    var reader = pe.GetMetadataReader();
    var kept = new List<XElement>();
    foreach (var type in reader.TypeDefinitions.Select(reader.GetTypeDefinition))
    {
        var members = type.GetProperties().Select(reader.GetPropertyDefinition).Where(property => (IsPublic(type) || IsProvider(type)) && words.Contains(reader.GetString(property.Name)))
            .Select(property => new XElement("property", new XAttribute("name", reader.GetString(property.Name))))
            .Concat(type.GetMethods().Select(reader.GetMethodDefinition).Where(method => IsPublic(type) && (method.Attributes & (MethodAttributes.MemberAccessMask | MethodAttributes.SpecialName)) == MethodAttributes.Public)
                .Select(method => reader.GetString(method.Name)).Where(name => words.Contains(name) || name.StartsWith("With", StringComparison.Ordinal) && words.Contains(name[4..])).Distinct()
                .Select(name => new XElement("method", new XAttribute("name", name))))
            .Concat(type.GetFields().Select(reader.GetFieldDefinition).Where(field => IsProvider(type) && words.Contains(reader.GetString(field.Name)))
                .Select(field => new XElement("field", new XAttribute("name", reader.GetString(field.Name))))).ToArray();
        var fullName = FullName(reader, type);
        if (members.Length > 0 || words.Contains(fullName.Replace('/', '+')))
            kept.Add(Keep(fullName, members));
    }
    roots.Add(new XElement("assembly", new XAttribute("fullname", name), kept));

    static bool IsPublic(TypeDefinition type) => (type.Attributes & TypeAttributes.VisibilityMask) is TypeAttributes.Public or TypeAttributes.NestedPublic;

    // У настроек анализаторы читают закрытые поля, чтобы не разбирать одни и те же настройки для каждого файла.
    bool IsProvider(TypeDefinition type) => reader.GetString(type.Name).Contains("AnalyzerConfigOptions", StringComparison.Ordinal);
}

// Roslyn называет папку созданных файлов по сборке генератора, а воркер узнаёт по ней анализаторы.
foreach (var name in new[] { "Microsoft.CodeAnalysis", "sfah-worker-roslyn" })
    Rewrite(Path.Combine(worker, name + ".dll"), name, _ => null);

File.WriteAllText(Path.Combine(target, "roots.xml"), roots.ToString());
File.WriteAllText(Path.Combine(target, "Known.cs"), $$"""
    // <auto-generated/>
    /// <summary>Сборки, скомпилированные вместе с воркером: SHA-256 файла и имя.</summary>
    internal static class Known
    {
        public static readonly System.Collections.Generic.Dictionary<string, string> Assemblies = new()
        {
    {{known}}    };

        /// <summary>Имя сборки внутри программы и её настоящее имя, если они разные.</summary>
        public static readonly System.Collections.Generic.Dictionary<string, string> Originals = new()
        {
    {{originals}}    };

        /// <summary>С какими сборками из этого же списка скомпилирована сборка: SHA-256 файлов.</summary>
        public static readonly System.Collections.Generic.Dictionary<string, string[]> Needs = new()
        {
    {{needs}}    };
    }
    """);
Console.WriteLine($"анализаторы: {inputs.Count} сборок, под другим именем {inputs.Count(input => input.Name != input.Unique)}, переведено вызовов {hooks?.Count ?? 0}");

// Стоковый csc берёт зависимость анализатора у себя, если его версия не старше нужной.
bool IsProvided(string name, Version version)
{
    if (!provided.TryGetValue(name, out var found))
        provided[name] = found = new[] { worker, framework }.Select(folder => Path.Combine(folder, name + ".dll")).Where(File.Exists).Select(file => AssemblyName.GetAssemblyName(file).Version).FirstOrDefault();
    return found >= version;
}

// Та же сборка, что нашёл бы загрузчик Roslyn: из своей папки, потом той же версии, потом самая новая.
Input? Resolve(Input input, string name, Version version) => IsProvided(name, version) ? null
    : inputs.Where(one => one.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        .OrderByDescending(one => Path.GetDirectoryName(one.File) == Path.GetDirectoryName(input.File)).ThenByDescending(one => one.Version == version).ThenByDescending(one => one.Version).FirstOrDefault();

Input[] Write(Input input)
{
    var used = new List<Input>();
    Rewrite(input.File, input.Unique, reference =>
    {
        if (Resolve(input, reference.Name, reference.Version) is not { } found)
            return null;
        used.Add(found);
        return found.Unique;
    });
    return [.. used];
}

// Кладёт сборку в программу под именем unique. Чего менять не пришлось, копируется как есть.
void Rewrite(string file, string unique, Func<Mono.Cecil.AssemblyNameReference, string?> rename)
{
    var result = Path.Combine(assemblies, unique + ".dll");
    using var assembly = Mono.Cecil.AssemblyDefinition.ReadAssembly(file, new Mono.Cecil.ReaderParameters { InMemory = true, AssemblyResolver = new Files([Path.GetDirectoryName(file)!, worker, framework]) });
    var module = assembly.MainModule;
    var isChanged = unique != assembly.Name.Name;
    foreach (var reference in module.AssemblyReferences.ToArray())
        if (rename(reference) is { } other && other != reference.Name)
            (reference.Name, isChanged) = (other, true);
    isChanged |= hooks?.Apply(module) == true;
    if (!isChanged)
    {
        File.Copy(file, result);
        return;
    }
    assembly.Name.Name = unique;
    // Вместе с IL в файле бывает машинный код для JIT. В переписанной сборке он уже неверен, и Cecil его не пишет.
    module.Attributes |= Mono.Cecil.ModuleAttributes.ILOnly;
    assembly.Write(result);
}

partial class Program
{
    private static XElement Keep(string type, params XElement[] members) => new("type", new XAttribute("fullname", type), new XAttribute("preserve", "nothing"), members);

    // Вложенный тип в описании корней пишется через косую черту.
    private static string FullName(MetadataReader reader, TypeDefinition type) => type.GetDeclaringType() is { IsNil: false } outer
        ? FullName(reader, reader.GetTypeDefinition(outer)) + "/" + reader.GetString(type.Name)
        : type.Namespace.IsNil ? reader.GetString(type.Name) : reader.GetString(type.Namespace) + "." + reader.GetString(type.Name);

    [GeneratedRegex(@"(CodeFixes|CodeFixProvider|\.Fixes)$")]
    private static partial Regex Fixes();
}

/// <param name="File">Файл сборки.</param>
/// <param name="Name">Её имя.</param>
/// <param name="Unique">Имя внутри программы.</param>
/// <param name="IsExtra">Названа в командной строке. Что в ней нужно, неизвестно, поэтому она остаётся целиком.</param>
internal sealed record Input(string File, string Name, string Unique, Version Version, string Hash, bool IsExtra);

/// <summary>Переводит вопросы об имени сборки на NativeCode воркера: он отвечает настоящим именем, а не тем, под которым сборка лежит в программе.</summary>
internal sealed class Hooks(string worker)
{
    private readonly Mono.Cecil.TypeDefinition _owner = Mono.Cecil.ModuleDefinition.ReadModule(worker).GetType("Sfah.Worker.NativeCode") ?? throw new InvalidOperationException($"в {worker} нет NativeCode");

    private static readonly Dictionary<string, string> s_replaced = new(StringComparer.Ordinal)
    {
        ["System.Reflection.AssemblyName System.Reflection.Assembly::GetName()"] = "NameOf",
        ["System.String System.Reflection.Assembly::get_FullName()"] = "FullNameOf",
        ["System.String System.Type::get_AssemblyQualifiedName()"] = "QualifiedNameOf",
    };

    public int Count { get; private set; }

    public bool Apply(Mono.Cecil.ModuleDefinition module)
    {
        var before = Count;
        foreach (var method in module.GetTypes().Where(type => type.FullName != _owner.FullName).SelectMany(type => type.Methods).Where(method => method.HasBody))
            foreach (var instruction in method.Body.Instructions)
            {
                if (instruction.Operand is not Mono.Cecil.MethodReference called || !s_replaced.TryGetValue(called.FullName, out var name))
                    continue;
                (instruction.OpCode, instruction.Operand) = (Mono.Cecil.Cil.OpCodes.Call, module.ImportReference(_owner.Methods.Single(one => one.Name == name)));
                Count++;
            }
        return Count > before;
    }
}

/// <summary>Сборки, которые Cecil открывает сам: по константам-перечислениям в подписях.</summary>
internal sealed class Files(string[] folders) : Mono.Cecil.IAssemblyResolver
{
    private readonly Dictionary<string, Mono.Cecil.AssemblyDefinition> _open = new(StringComparer.Ordinal);

    public Mono.Cecil.AssemblyDefinition Resolve(Mono.Cecil.AssemblyNameReference name) => Resolve(name, new Mono.Cecil.ReaderParameters());

    public Mono.Cecil.AssemblyDefinition Resolve(Mono.Cecil.AssemblyNameReference name, Mono.Cecil.ReaderParameters parameters)
    {
        parameters.AssemblyResolver = this;
        if (_open.TryGetValue(name.Name, out var assembly))
            return assembly;
        var file = folders.Select(folder => Path.Combine(folder, name.Name + ".dll")).FirstOrDefault(File.Exists) ?? throw new Mono.Cecil.AssemblyResolutionException(name);
        return _open[name.Name] = Mono.Cecil.AssemblyDefinition.ReadAssembly(file, parameters);
    }

    public void Dispose()
    {
        foreach (var assembly in _open.Values)
            assembly.Dispose();
    }
}
