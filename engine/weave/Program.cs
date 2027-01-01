using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Mono.Cecil;

// Готовит MSBuild и задачи самого SDK к компиляции NativeAOT:
//   weave <папка SDK> <папка движка с IL> <Sfah.Native.dll> <папка результата>
// Код остаётся стоковым. Меняются только вызовы, на которые программе в машинном коде нечего ответить: вместо среды выполнения отвечает Sfah.Native.
var (sdk, engine, hooks, target) = (Path.GetFullPath(args[0]) + Path.DirectorySeparatorChar, Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3]));
var major = Path.GetFileName(Path.TrimEndingDirectorySeparator(sdk)).Split('.')[0];
var framework = $"net{major}.0";
string[] seeds =
[
    "Microsoft.Build.dll", "Microsoft.Build.Tasks.Core.dll", "Microsoft.Build.Utilities.Core.dll", "MSBuild.dll",
    "NuGet.Build.Tasks.dll", "NuGet.Build.Tasks.Pack.dll", "Microsoft.TestPlatform.Build.dll", "Roslyn/Microsoft.Build.Tasks.CodeAnalysis.dll",
    "Microsoft.Build.NuGetSdkResolver.dll", "Microsoft.DotNet.MSBuildSdkResolver.dll", "Microsoft.NET.Sdk.WorkloadMSBuildSdkResolver.dll",
    $"Sdks/Microsoft.NET.Sdk/tools/{framework}/Microsoft.NET.Build.Tasks.dll",
    $"Sdks/Microsoft.NET.Sdk.Razor/tasks/{framework}/Microsoft.NET.Sdk.Razor.Tasks.dll",
    $"Sdks/Microsoft.NET.Sdk.StaticWebAssets/tasks/{framework}/Microsoft.NET.Sdk.StaticWebAssets.Tasks.dll",
    $"Sdks/Microsoft.NET.Sdk.Web/tools/{framework}/Microsoft.NET.Sdk.Web.Tasks.dll",
    $"Sdks/Microsoft.NET.Sdk.Publish/tools/{framework}/Microsoft.NET.Sdk.Publish.Tasks.dll",
    "Sdks/Microsoft.Build.Tasks.Git/tools/net/Microsoft.Build.Tasks.Git.dll",
    "Sdks/Microsoft.SourceLink.Common/tools/net/Microsoft.SourceLink.Common.dll",
    "Sdks/Microsoft.SourceLink.GitHub/tools/net/Microsoft.SourceLink.GitHub.dll",
    "Sdks/Microsoft.SourceLink.GitLab/tools/net/Microsoft.SourceLink.GitLab.dll",
    "Sdks/Microsoft.SourceLink.AzureRepos.Git/tools/net/Microsoft.SourceLink.AzureRepos.Git.dll",
    "Sdks/Microsoft.SourceLink.Bitbucket.Git/tools/net/Microsoft.SourceLink.Bitbucket.Git.dll",
];
var runtime = Directory.GetDirectories(Path.GetFullPath(Path.Combine(sdk, "../../shared/Microsoft.NETCore.App"))).First(folder => Path.GetFileName(folder).StartsWith(major + ".", StringComparison.Ordinal));

if (Directory.Exists(target))
    Directory.Delete(target, recursive: true);
var output = Directory.CreateDirectory(Path.Combine(target, "assemblies")).FullName;

// Файл и имя, под которым он входит в программу. У SDK бывают две версии одной зависимости, и каждая задача получает свою, как у стокового MSBuild.
var names = new Dictionary<string, string>(StringComparer.Ordinal);
var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
var queue = new Queue<string>();
foreach (var seed in seeds)
{
    if (File.Exists(sdk + seed))
        Add(Path.GetFullPath(sdk + seed));
    else
        Console.WriteLine($"в SDK нет {seed}");
}
Add(Path.Combine(engine, "sfah-engine.dll"));

var hooked = ModuleDefinition.ReadModule(hooks).GetType("Sfah.Native.Compiled").Methods.ToDictionary(method => method.Name);
var replaced = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["System.Reflection.Assembly::get_Location()"] = "Location",
    ["System.Reflection.Module::get_FullyQualifiedName()"] = "ModuleFile",
    ["System.Reflection.Assembly::LoadFrom(System.String)"] = "LoadFrom",
    ["System.Reflection.Assembly::LoadFile(System.String)"] = "LoadFrom",
    ["System.Reflection.Assembly::UnsafeLoadFrom(System.String)"] = "LoadFrom",
    // Загрузчик MSBuild сначала создал бы контекст со списком зависимостей, а его в машинном коде нет.
    ["Microsoft.Build.Shared.CoreClrAssemblyLoader::LoadFromPath(System.String)"] = "LoadFromContext",
    ["System.Runtime.Loader.AssemblyLoadContext::LoadFromAssemblyPath(System.String)"] = "LoadFromContext",
    ["Microsoft.Build.Shared.TypeLoader/LogWarningDelegate::Invoke(System.String,System.Object[])"] = "Warn",
    ["System.AppContext::get_BaseDirectory()"] = "BaseDirectory",
    ["System.Environment::get_ProcessPath()"] = "ProcessPath",
    ["System.Runtime.Loader.AssemblyLoadContext::GetAssemblyName(System.String)"] = "NameOf",
    ["System.Reflection.AssemblyName::GetAssemblyName(System.String)"] = "NameOf",
    ["System.Runtime.InteropServices.RuntimeEnvironment::GetRuntimeDirectory()"] = "RuntimeDirectory",
    ["System.Runtime.CompilerServices.RuntimeFeature::get_IsDynamicCodeSupported()"] = "IsDynamicCodeSupported",
};
var nativeCode = ModuleDefinition.ReadModule(Path.Combine(engine, "sfah-engine.dll")).GetType("Sfah.Engine.NativeCode").Methods.ToDictionary(method => method.Name);
var known = new StringBuilder();
var paths = new StringBuilder();
var changes = 0;
var guesses = 0;
var inlineHooks = 0;
while (queue.TryDequeue(out var file))
{
    using var assembly = AssemblyDefinition.ReadAssembly(file, new ReaderParameters { InMemory = true, AssemblyResolver = new Files(name => names.FirstOrDefault(pair => pair.Value == name).Key ?? Resolve(Path.GetDirectoryName(file)!, name) ?? Path.Combine(runtime, name + ".dll")) });
    var module = assembly.MainModule;
    var changed = names[file] != assembly.Name.Name;
    foreach (var reference in module.AssemblyReferences.ToArray())
    {
        if (Resolve(Path.GetDirectoryName(file)!, reference.Name) is not { } found)
            continue;
        Add(found);
        if (names[found] != reference.Name)
            (reference.Name, changed) = (names[found], true);
    }
    var isOurs = file.StartsWith(engine, StringComparison.Ordinal);
    foreach (var method in isOurs ? [] : module.GetTypes().SelectMany(type => type.Methods).Where(method => method.HasBody))
        foreach (var instruction in method.Body.Instructions)
        {
            // Не загрузив сборку с задачей, MSBuild гадает по TargetFramework, и всё, кроме .NET Core, считает задачей .NET Framework. На среде выполнения
            // задача для netstandard просто загрузилась бы, поэтому и здесь она для .NET. Настоящая задача .NET Framework упадёт, и сборка повторится целиком.
            if (instruction.OpCode == Mono.Cecil.Cil.OpCodes.Ldstr && instruction.Operand is "CLR4" && method.Name.Contains("SetRuntime", StringComparison.Ordinal))
            {
                instruction.Operand = "NET";
                changed = true;
                guesses++;
            }
            if (instruction.Operand is not MethodReference called)
                continue;
            if (method.DeclaringType.Name == "TaskHostTask" && called.Name == "AcquireAndSetUpHost")
            {
                // Какому процессу отдать задачу, решает движок. Подпись у его метода та же, только процессы переданы первым параметром.
                (instruction.OpCode, instruction.Operand) = (Mono.Cecil.Cil.OpCodes.Call, module.ImportReference(nativeCode["Acquire"]));
                changed = true;
                changes++;
                continue;
            }
            var calledKey = Key(called);
            // Встроенные задачи RoslynCodeTaskFactory в машинном коде нельзя загрузить через Assembly.Load(byte[]): читаем метаданные
            // через MetadataLoadContext и отправляем выполнение в узел на среде выполнения.
            var nativeHook = calledKey switch
            {
                "Microsoft.Build.Shared.TaskFactoryUtilities::ShouldCompileForOutOfProcess(Microsoft.Build.Framework.IBuildEngine)" => "ShouldCompileForOutOfProcess",
                "Microsoft.Build.Shared.TaskFactoryUtilities::LoadTaskAssembly(System.String)" => "LoadTaskAssembly",
                "System.Activator::CreateInstance(System.Type)" when method.DeclaringType.FullName.StartsWith("Microsoft.Build.Tasks.RoslynCodeTaskFactory", StringComparison.Ordinal) => "CreateTaskInstance",
                "System.Reflection.PropertyInfo::get_PropertyType()" when method.DeclaringType.FullName.StartsWith("Microsoft.Build.Tasks.RoslynCodeTaskFactory", StringComparison.Ordinal) => "TaskPropertyType",
                "System.Object::GetType()" when method.DeclaringType.Name == "TaskExecutionHost" && method.Name == "CreateTaskHostTaskForOutOfProcFactory" => "TaskTypeOf",
                _ => called is GenericInstanceMethod { Name: "GetCustomAttribute", DeclaringType.FullName: "System.Reflection.CustomAttributeExtensions" } gim
                    && method.DeclaringType.FullName.StartsWith("Microsoft.Build.Tasks.RoslynCodeTaskFactory", StringComparison.Ordinal)
                    && gim.GenericArguments.Count == 1
                    ? gim.GenericArguments[0].FullName switch
                    {
                        "Microsoft.Build.Framework.OutputAttribute" => "GetOutputAttribute",
                        "Microsoft.Build.Framework.RequiredAttribute" => "GetRequiredAttribute",
                        _ => null,
                    }
                    : instruction.OpCode == Mono.Cecil.Cil.OpCodes.Newobj
                        && method.DeclaringType.Name == "TaskExecutionHost" && method.Name == "CreateTaskHostTaskForOutOfProcFactory"
                        && called.DeclaringType.FullName == "Microsoft.Build.Shared.LoadedType" && called.Name == ".ctor" && called.Parameters.Count == 7
                        ? "LoadOutOfProcType"
                        : null,
            };
            if (nativeHook is not null)
            {
                (instruction.OpCode, instruction.Operand) = (Mono.Cecil.Cil.OpCodes.Call, module.ImportReference(nativeCode[nativeHook]));
                changed = true;
                changes++;
                inlineHooks++;
                continue;
            }
            var name = method.DeclaringType.Name == "Handshake" && calledKey == "System.Environment::GetEnvironmentVariable(System.String)" ? "Greeting" : replaced.GetValueOrDefault(calledKey);
            if (name is not null)
            {
                if (name == "LoadFromContext" && method.DeclaringType.Name == "TypeLoader")
                    name = "LoadTasks";
                (instruction.OpCode, instruction.Operand) = (Mono.Cecil.Cil.OpCodes.Call, module.ImportReference(hooked[name]));
                changed = true;
                changes++;
            }
        }
    if (!isOurs)
    {
        known.AppendLine($"        [\"{Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)))}\"] = \"{names[file]}\",");
        // Обратная черта Windows в строке C# начала бы управляющую последовательность.
        paths.AppendLine($"        [\"{names[file]}\"] = \"{Path.GetRelativePath(sdk, file).Replace('\\', '/')}\",");
    }
    assembly.Name.Name = names[file];
    var result = Path.Combine(output, names[file] + ".dll");
    // Вместе с IL в файле SDK лежит машинный код для JIT. В переписанной сборке он уже неверен, и Cecil его не пишет.
    module.Attributes |= ModuleAttributes.ILOnly;
    if (changed)
        assembly.Write(result);
    else
        File.Copy(file, result);
}
if (guesses == 0)
    throw new InvalidOperationException("в MSBuild не нашлось места, где он решает, для какой среды собрана задача");
if (inlineHooks == 0)
    throw new InvalidOperationException("в MSBuild не нашлись вызовы встроенных задач RoslynCodeTaskFactory");
File.Copy(hooks, Path.Combine(output, Path.GetFileName(hooks)));

// Задачи, их параметры и функции свойств MSBuild находит отражением, поэтому сборки SDK остаются целиком, а из среды выполнения — типы, доступные проектам.
string[] visible =
[
    "System.Boolean", "System.Byte", "System.Char", "System.Convert", "System.DateTime", "System.DateTimeOffset", "System.Decimal", "System.Double", "System.Enum", "System.Guid",
    "System.Int16", "System.Int32", "System.Int64", "System.Math", "System.UInt16", "System.UInt32", "System.UInt64", "System.SByte", "System.Single", "System.String", "System.StringComparer",
    "System.StringComparison", "System.TimeSpan", "System.Version", "System.UriBuilder", "System.Uri", "System.Environment", "System.Environment/SpecialFolder", "System.Array", "System.Object",
    "System.OperatingSystem", "System.StringSplitOptions", "System.DateTimeKind", "System.DayOfWeek", "System.IO.Path", "System.IO.File", "System.IO.Directory", "System.IO.DirectoryInfo", "System.IO.FileInfo",
    "System.IO.FileSystemInfo", "System.IO.FileAttributes", "System.IO.SearchOption", "System.Globalization.CultureInfo", "System.Globalization.TextInfo", "System.Globalization.CompareInfo", "System.Text.StringBuilder", "System.Text.Encoding",
    "System.Text.NormalizationForm", "System.Text.RegularExpressions.Regex", "System.Text.RegularExpressions.Match", "System.Text.RegularExpressions.Group", "System.Text.RegularExpressions.Capture",
    "System.Text.RegularExpressions.GroupCollection", "System.Text.RegularExpressions.CaptureCollection", "System.Text.RegularExpressions.MatchCollection", "System.Text.RegularExpressions.RegexOptions",
    "System.Runtime.InteropServices.RuntimeInformation", "System.Runtime.InteropServices.OSPlatform", "System.Runtime.InteropServices.Architecture",
];
var owners = Directory.GetFiles(runtime, "System*.dll").Select(file =>
{
    try
    {
        return ModuleDefinition.ReadModule(file);
    }
    catch (BadImageFormatException)
    {
        return null;
    }
}).OfType<ModuleDefinition>().ToArray();
// Тип параметра атрибута сборки, который проект не назвал, WriteCodeFragment узнаёт из конструкторов самого атрибута, а ищет его в System.Private.CoreLib.
var attributes = owners.Single(module => module.Assembly.Name.Name == "System.Private.CoreLib").Types.Where(IsAttribute).ToArray();
visible =
[
    .. visible.Union(attributes.Select(type => type.FullName))
        .Union(attributes.SelectMany(type => type.Methods).Where(method => method.IsPublic && (method.IsConstructor || method.IsSetter)).SelectMany(method => method.Parameters)
            .Select(parameter => parameter.ParameterType).Where(type => type.Namespace.StartsWith("System", StringComparison.Ordinal) && !type.IsGenericInstance && !type.IsArray).Select(type => type.FullName)),
];
var roots = new XElement("linker", names.Values.Select(name => new XElement("assembly", new XAttribute("fullname", name), new XAttribute("preserve", "all"))),
    visible.Select(type => (type, owner: owners.FirstOrDefault(module => module.GetType(type) is not null))).GroupBy(pair => pair.owner?.Assembly.Name.Name ?? throw new InvalidOperationException($"нет типа {pair.type}"))
        .Select(group => new XElement("assembly", new XAttribute("fullname", group.Key), group.Select(pair => new XElement("type", new XAttribute("fullname", pair.type), new XAttribute("preserve", "all"))))));
File.WriteAllText(Path.Combine(target, "roots.xml"), roots.ToString());
File.WriteAllText(Path.Combine(target, "Known.cs"), $$"""
    // <auto-generated/>
    using System.Collections.Generic;

    internal static class Known
    {
        /// <summary>SHA-256 файла SDK и имя сборки внутри программы.</summary>
        public static readonly Dictionary<string, string> Names = new()
        {
    {{known}}    };

        /// <summary>Имя сборки внутри программы и её файл от папки SDK.</summary>
        public static readonly Dictionary<string, string> Paths = new()
        {
    {{paths}}    };
    }
    """);
Console.WriteLine($"MSBuild и задачи SDK: {names.Count} сборок, переведено вызовов {changes}");

void Add(string file)
{
    if (names.ContainsKey(file))
        return;
    using var module = ModuleDefinition.ReadModule(file);
    var name = module.Assembly.Name.Name;
    var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)))[..8];
    // Одинаковые файлы в разных папках — одна сборка.
    if (taken.TryGetValue(name + " " + hash, out var same))
    {
        names[file] = same;
        return;
    }
    var chosen = taken.TryAdd(name, hash) ? name : $"{name}.{hash}";
    taken[name + " " + hash] = chosen;
    names[file] = chosen;
    queue.Enqueue(file);
}

// Проверка пакетов нужна редко, а тянет за собой весь Roslyn. Её задачи выполняет среда выполнения.
string? Resolve(string folder, string name)
{
    if (name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) || name.StartsWith("Microsoft.DotNet.ApiCompat", StringComparison.Ordinal))
        return null;
    foreach (var candidate in new[] { Path.Combine(folder, name + ".dll"), sdk + name + ".dll" })
        if (File.Exists(candidate) && !File.Exists(Path.Combine(runtime, name + ".dll")))
            return candidate;
    return null;
}

static bool IsAttribute(TypeDefinition type)
{
    if (!type.IsPublic || type.IsAbstract || type.HasGenericParameters)
        return false;
    for (var above = type.BaseType; above is not null; above = (above as TypeDefinition)?.BaseType)
        if (above.FullName == "System.Attribute")
            return true;
    return false;
}

static string Key(MethodReference method) => $"{method.DeclaringType.FullName}::{method.Name}({string.Join(",", method.Parameters.Select(parameter => parameter.ParameterType.FullName))})";

/// <summary>Сборки, которые Cecil открывает сам: по константам-перечислениям в подписях.</summary>
internal sealed class Files(Func<string, string> find) : IAssemblyResolver
{
    private readonly Dictionary<string, AssemblyDefinition> _open = new(StringComparer.Ordinal);

    public AssemblyDefinition Resolve(AssemblyNameReference name) => Resolve(name, new ReaderParameters());

    public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
    {
        parameters.AssemblyResolver = this;
        return _open.TryGetValue(name.Name, out var assembly) ? assembly : _open[name.Name] = AssemblyDefinition.ReadAssembly(find(name.Name), parameters);
    }

    public void Dispose()
    {
        foreach (var assembly in _open.Values)
            assembly.Dispose();
    }
}
