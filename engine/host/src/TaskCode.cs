using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Sfah.Engine;

/// <summary>Что может сделать задача, судя по её коду.</summary>
/// <param name="Reads">Прочитать содержимое файла или спросить кого-то ещё.</param>
/// <param name="Hashes">Посчитать хеш.</param>
/// <param name="AsksGit">Узнать у git имя ветки: сама, библиотекой или программой.</param>
/// <param name="Leaves">Оставить что-то после себя: файл, выходной параметр, переменную окружения. Без этого и хешу попасть в результат некуда.</param>
internal readonly record struct TaskPowers(bool Reads, bool Hashes, bool AsksGit, bool Leaves)
{
    public static readonly TaskPowers All = new(true, true, true, true);
}

/// <summary>
/// Обходит код задачи от всех её методов по всему, что из них названо, и смотрит, какие члены чужих библиотек там встретились. Вызов через
/// интерфейс или базовый класс ведёт во все методы с таким именем. Чего в списке безобидного нет, то считается чтением: ошибка в эту сторону стоит
/// только времени.
/// </summary>
internal sealed class TaskCode
{
    private static readonly ConcurrentDictionary<(string Assembly, string Task), TaskPowers> Known = new();

    public static TaskPowers Of(string task, string assembly) => Known.GetOrAdd((assembly, task), static key =>
    {
        var code = new TaskCode();
        try
        {
            return code.Follow(key.Assembly, key.Task);
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or KeyNotFoundException or InvalidCastException or IndexOutOfRangeException)
        {
            return TaskPowers.All;
        }
        finally
        {
            foreach (var module in code._modules.Values)
                module?.Image.Dispose();
        }
    });

    private sealed record Module(string Path, PEReader Image, MetadataReader Reader)
    {
        public ILookup<string, TypeDefinitionHandle> Types { get; } = Reader.TypeDefinitions.ToLookup(handle => Reader.GetString(Reader.GetTypeDefinition(handle).Name), StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<string, Module?> _modules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<(Module, MethodDefinitionHandle)> _queue = new();
    private readonly HashSet<(Module, EntityHandle)> _seen = [];
    /// <summary>Имена, по которым звали через таблицу виртуальных методов, и методы увиденных классов, которые так можно позвать.</summary>
    private readonly HashSet<string> _called = new(StringComparer.Ordinal);
    private readonly List<(string Name, Module Module, MethodDefinitionHandle Method)> _waiting = [];
    /// <summary>Имена методов, объявленных в интерфейсах и классах самой задачи. Остальные виртуальные методы может позвать чужая библиотека.</summary>
    private readonly HashSet<string> _own = new(StringComparer.Ordinal);
    private bool _reads, _hashes, _asksGit, _leaves;

    private TaskPowers Follow(string assembly, string task)
    {
        if (assembly.Length == 0 || Load(assembly) is not { } module)
            return TaskPowers.All;
        var name = task[(task.LastIndexOf('.') + 1)..];
        if (module.Types[name].ToArray() is not { Length: > 0 } roots)
            return TaskPowers.All;
        foreach (var root in roots)
            for (var type = root; !type.IsNil;)
            {
                Touch(module, type);
                var definition = module.Reader.GetTypeDefinition(type);
                foreach (var method in definition.GetMethods())
                    Add(module, method);
                _leaves |= definition.GetProperties().Any(property => module.Reader.GetPropertyDefinition(property).GetCustomAttributes().Any(attribute => IsOutput(module.Reader, attribute)));
                if (definition.BaseType is { IsNil: false, Kind: HandleKind.TypeDefinition })
                {
                    type = (TypeDefinitionHandle)definition.BaseType;
                    continue;
                }
                // Чужой базовый класс может прочитать что угодно до и после задачи.
                if (!definition.BaseType.IsNil && (definition.BaseType.Kind != HandleKind.TypeReference || NameOf(module.Reader, (TypeReferenceHandle)definition.BaseType) is not ("Microsoft.Build.Utilities.Task" or "System.Object")))
                {
                    if (definition.BaseType.Kind != HandleKind.TypeReference || !Enter(module, (TypeReferenceHandle)definition.BaseType, null))
                        return TaskPowers.All;
                }
                break;
            }
        while (_queue.TryDequeue(out var next))
            Read(next.Item1, next.Item2);
        return new TaskPowers(_reads, _hashes, _asksGit, _leaves);
    }

    private static bool IsOutput(MetadataReader reader, CustomAttributeHandle handle) => reader.GetCustomAttribute(handle).Constructor is { Kind: HandleKind.MemberReference } constructor
        ? reader.GetMemberReference((MemberReferenceHandle)constructor).Parent is not { Kind: HandleKind.TypeReference } type || NameOf(reader, (TypeReferenceHandle)type) == "Microsoft.Build.Framework.OutputAttribute" : false;

    private Module? Load(string path)
    {
        if (_modules.TryGetValue(path, out var known))
            return known;
        if (!File.Exists(path))
            return _modules[path] = null;
        var image = new PEReader(new MemoryStream(File.ReadAllBytes(path)));
        if (!image.HasMetadata)
        {
            image.Dispose();
            return _modules[path] = null;
        }
        var module = new Module(path, image, image.GetMetadataReader());
        foreach (var type in module.Reader.TypeDefinitions.Select(module.Reader.GetTypeDefinition))
            foreach (var method in type.GetMethods().Select(module.Reader.GetMethodDefinition))
                if ((method.Attributes & System.Reflection.MethodAttributes.Virtual) != 0 && (method.Attributes & System.Reflection.MethodAttributes.NewSlot) != 0
                    && ((type.Attributes & System.Reflection.TypeAttributes.Interface) != 0 || type.GetInterfaceImplementations().Count == 0))
                    _own.Add(module.Reader.GetString(method.Name));
        return _modules[path] = module;
    }

    private void Add(Module module, MethodDefinitionHandle method)
    {
        if (!_seen.Add((module, method)))
            return;
        _queue.Enqueue((module, method));
        Touch(module, module.Reader.GetMethodDefinition(method).GetDeclaringType());
    }

    /// <summary>Класс создан или назван: у него выполнится статический конструктор, а его виртуальные методы может позвать кто угодно.</summary>
    private void Touch(Module module, TypeDefinitionHandle type)
    {
        if (!_seen.Add((module, type)))
            return;
        var definition = module.Reader.GetTypeDefinition(type);
        foreach (var handle in definition.GetMethods())
        {
            var method = module.Reader.GetMethodDefinition(handle);
            var name = module.Reader.GetString(method.Name);
            if (name == ".cctor")
                Add(module, handle);
            if ((method.Attributes & System.Reflection.MethodAttributes.Virtual) == 0)
                continue;
            name = name[(name.LastIndexOf('.') + 1)..];
            if (!_own.Contains(name) || _called.Contains(name))
                Add(module, handle);
            else
                _waiting.Add((name, module, handle));
        }
        if (definition.BaseType is { IsNil: false, Kind: HandleKind.TypeDefinition })
            Touch(module, (TypeDefinitionHandle)definition.BaseType);
        else if (definition.BaseType.Kind == HandleKind.TypeReference && NameOf(module.Reader, (TypeReferenceHandle)definition.BaseType) is not "Microsoft.Build.Utilities.Task")
            Member(module, (TypeReferenceHandle)definition.BaseType, null);
    }

    private void Call(string name)
    {
        if (!_called.Add(name))
            return;
        foreach (var (_, module, method) in _waiting.Where(one => one.Name == name).ToArray())
            Add(module, method);
    }

    private static readonly OpCode?[] Short = new OpCode?[256], Long = new OpCode?[256];

    static TaskCode()
    {
        foreach (var field in typeof(OpCodes).GetFields())
            if (field.GetValue(null) is OpCode code)
                (code.Size == 1 ? Short : Long)[(byte)code.Value] = code;
    }

    private void Read(Module module, MethodDefinitionHandle handle)
    {
        var reader = module.Reader;
        var method = reader.GetMethodDefinition(handle);
        if ((method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0)
        {
            (_reads, _asksGit, _leaves) = (true, true, true);
            return;
        }
        if (method.RelativeVirtualAddress == 0)
        {
            var name = reader.GetString(method.Name);
            Call(name[(name.LastIndexOf('.') + 1)..]);
            return;
        }
        var code = module.Image.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
        while (code.RemainingBytes > 0)
        {
            var first = code.ReadByte();
            var operation = (first == 0xFE ? Long[code.ReadByte()] : Short[first]) ?? throw new BadImageFormatException();
            switch (operation.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                    code.Offset++;
                    break;
                case OperandType.InlineVar:
                    code.Offset += 2;
                    break;
                case OperandType.InlineI8 or OperandType.InlineR:
                    code.Offset += 8;
                    break;
                case OperandType.InlineSwitch:
                    var branches = code.ReadInt32();
                    code.Offset += 4 * branches;
                    break;
                case OperandType.InlineString:
                    Text(reader.GetUserString(MetadataTokens.UserStringHandle(code.ReadInt32() & 0xFFFFFF)));
                    break;
                case OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineTok or OperandType.InlineType:
                    Entity(module, MetadataTokens.EntityHandle(code.ReadInt32()));
                    break;
                case OperandType.InlineSig:
                    // Вызов по указателю: куда он ведёт, не видно.
                    (_reads, _hashes, _asksGit, _leaves) = (true, true, true, true);
                    code.Offset += 4;
                    break;
                default:
                    code.Offset += 4;
                    break;
            }
        }
    }

    private void Text(string text)
    {
        _asksGit |= text.Contains(".git", StringComparison.Ordinal) || text == "HEAD";
        // Время файла задача может спросить и у самого элемента.
        _reads |= text is "ModifiedTime" or "CreatedTime" or "AccessedTime";
    }

    private void Entity(Module module, EntityHandle handle)
    {
        var reader = module.Reader;
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
                var method = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                if ((method.Attributes & System.Reflection.MethodAttributes.Virtual) != 0)
                    Call(reader.GetString(method.Name));
                Add(module, (MethodDefinitionHandle)handle);
                break;
            case HandleKind.FieldDefinition:
                Touch(module, reader.GetFieldDefinition((FieldDefinitionHandle)handle).GetDeclaringType());
                break;
            case HandleKind.TypeDefinition:
                Touch(module, (TypeDefinitionHandle)handle);
                break;
            case HandleKind.TypeReference:
                if (!Enter(module, (TypeReferenceHandle)handle, null))
                    Member(module, (TypeReferenceHandle)handle, null);
                break;
            case HandleKind.TypeSpecification:
                foreach (var part in reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(Parts.Instance, null))
                    Entity(module, part);
                break;
            case HandleKind.MethodSpecification:
                var specification = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                foreach (var part in specification.DecodeSignature(Parts.Instance, null).SelectMany(parts => parts))
                    Entity(module, part);
                Entity(module, specification.Method);
                break;
            case HandleKind.MemberReference:
                var member = reader.GetMemberReference((MemberReferenceHandle)handle);
                var name = reader.GetString(member.Name);
                if (member.Parent.Kind == HandleKind.TypeReference)
                {
                    if (!Enter(module, (TypeReferenceHandle)member.Parent, name))
                        Member(module, (TypeReferenceHandle)member.Parent, name);
                    break;
                }
                if (member.Parent.Kind != HandleKind.TypeSpecification)
                {
                    Entity(module, member.Parent);
                    break;
                }
                var parents = reader.GetTypeSpecification((TypeSpecificationHandle)member.Parent).DecodeSignature(Parts.Instance, null);
                foreach (var parent in parents)
                    Entity(module, parent);
                if (parents is [var owner, ..])
                {
                    if (owner.Kind == HandleKind.TypeDefinition)
                        Named(module, (TypeDefinitionHandle)owner, name);
                    else if (owner.Kind == HandleKind.TypeReference && !Enter(module, (TypeReferenceHandle)owner, name))
                        Member(module, (TypeReferenceHandle)owner, name);
                }
                break;
            default:
                (_reads, _hashes, _asksGit, _leaves) = (true, true, true, true);
                break;
        }
    }

    private void Named(Module module, TypeDefinitionHandle type, string? name)
    {
        Touch(module, type);
        if (name is null)
            return;
        Call(name);
        for (var at = type; ;)
        {
            var definition = module.Reader.GetTypeDefinition(at);
            foreach (var method in definition.GetMethods().Where(method => module.Reader.StringComparer.Equals(module.Reader.GetMethodDefinition(method).Name, name)))
                Add(module, method);
            if (definition.BaseType is not { IsNil: false, Kind: HandleKind.TypeDefinition })
                break;
            at = (TypeDefinitionHandle)definition.BaseType;
        }
    }

    /// <summary>Переходит в библиотеку, которая лежит рядом с задачей. Библиотеки .NET и MSBuild судит список.</summary>
    private bool Enter(Module module, TypeReferenceHandle handle, string? member)
    {
        var reader = module.Reader;
        var top = handle;
        var path = new List<string>();
        for (; ; top = (TypeReferenceHandle)reader.GetTypeReference(top).ResolutionScope)
        {
            path.Add(reader.GetString(reader.GetTypeReference(top).Name));
            if (reader.GetTypeReference(top).ResolutionScope.Kind != HandleKind.TypeReference)
                break;
        }
        if (reader.GetTypeReference(top).ResolutionScope is not { Kind: HandleKind.AssemblyReference } scope)
            return false;
        var name = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name);
        if (name is "netstandard" or "mscorlib" || name.StartsWith("System", StringComparison.Ordinal) || name.StartsWith("Microsoft.Build", StringComparison.Ordinal) && !File.Exists(Path.Combine(Path.GetDirectoryName(module.Path)!, name + ".dll"))
            || name is "Microsoft.Build.Framework" or "Microsoft.Build.Utilities.Core" or "Microsoft.Build.Utilities.v4.0" || Load(Path.Combine(Path.GetDirectoryName(module.Path)!, name + ".dll")) is not { } next)
            return false;
        var space = reader.GetString(reader.GetTypeReference(top).Namespace);
        var found = next.Types[path[^1]].Where(type => next.Reader.StringComparer.Equals(next.Reader.GetTypeDefinition(type).Namespace, space)).ToArray();
        for (var i = path.Count - 2; i >= 0; i--)
            found = [.. found.SelectMany(type => next.Reader.GetTypeDefinition(type).GetNestedTypes()).Where(type => next.Reader.StringComparer.Equals(next.Reader.GetTypeDefinition(type).Name, path[i]))];
        // Тип переехал в третью сборку.
        if (found.Length == 0)
            return false;
        foreach (var type in found)
            Named(next, type, member);
        return true;
    }

    private static string NameOf(MetadataReader reader, TypeReferenceHandle handle)
    {
        var type = reader.GetTypeReference(handle);
        var name = reader.GetString(type.Name);
        return type.ResolutionScope.Kind == HandleKind.TypeReference ? $"{NameOf(reader, (TypeReferenceHandle)type.ResolutionScope)}/{name}" : $"{reader.GetString(type.Namespace)}.{name}";
    }

    private void Member(Module module, TypeReferenceHandle handle, string? member)
    {
        var name = NameOf(module.Reader, handle);
        var space = name[..name.LastIndexOf('.', name.IndexOf('/') is >= 0 and var slash ? slash : name.Length - 1)];
        _hashes |= space is "System.Security.Cryptography" or "System.IO.Hashing" || name == "System.HashCode" || member == "GetHashCode" && name is "System.String" or "System.StringComparer";
        _asksGit |= name is "System.Diagnostics.Process" or "Microsoft.Build.Utilities.ToolTask" || space.StartsWith("LibGit2Sharp", StringComparison.Ordinal);
        _leaves |= !IsSilent(name, space, member);
        if (IsHarmless(name, space, member))
            return;
        _reads = true;
        // Чужая библиотека может всё: в её код обход не заходил.
        if (!space.StartsWith("System", StringComparison.Ordinal) && !space.StartsWith("Microsoft.Build", StringComparison.Ordinal) || space.StartsWith("System.Reflection", StringComparison.Ordinal) || name is "System.Activator" or "System.AppDomain")
            (_hashes, _asksGit) = (true, true);
    }

    /// <summary>Ничего не оставляет ни на диске, ни в процессе. Чего здесь нет, то считается следом.</summary>
    private static bool IsSilent(string name, string space, string? member) => member is null || space switch
    {
        "System" => name is not ("System.Activator" or "System.AppDomain") && !(name == "System.Environment" && member == "SetEnvironmentVariable") && IsHarmless(name, space, member),
        "System.IO" => name switch
        {
            "System.IO.Path" or "System.IO.StringReader" or "System.IO.StringWriter" or "System.IO.TextWriter" or "System.IO.TextReader" or "System.IO.StreamReader" or "System.IO.MemoryStream" => true,
            // Поток в файл открывают через то, чего в этом списке нет.
            "System.IO.Stream" => true,
            "System.IO.File" => member is "Exists" or "ReadAllText" or "ReadAllLines" or "ReadAllBytes" or "ReadLines" or "OpenRead" or "OpenText",
            "System.IO.Directory" => member is "Exists" or "GetFiles" or "EnumerateFiles" or "GetDirectories" or "GetParent" or "GetCurrentDirectory",
            "System.IO.FileInfo" or "System.IO.DirectoryInfo" or "System.IO.FileSystemInfo" => member == ".ctor" || member.StartsWith("get_", StringComparison.Ordinal),
            _ => name.EndsWith("Exception", StringComparison.Ordinal),
        },
        "Microsoft.Build.Framework" => !member.Contains("TaskObject", StringComparison.Ordinal) && !member.Contains("Yield", StringComparison.Ordinal) && !member.StartsWith("BuildProjectFile", StringComparison.Ordinal),
        "System.Xml.Linq" or "System.Runtime.Serialization" or "System.Runtime.Serialization.Json" => false,
        "System.Buffers" or "System.Buffers.Text" or "System.Buffers.Binary" or "System.Numerics" or "System.Text.Json" => true,
        _ => IsHarmless(name, space, member),
    };

    /// <param name="member">null: назван сам тип.</param>
    private static bool IsHarmless(string name, string space, string? member) => space switch
    {
        "System" => name switch
        {
            "System.Activator" or "System.AppDomain" or "System.Console" => member is null,
            "System.Type" => member is not ("GetType" or "InvokeMember" or "GetMethod" or "GetMethods" or "GetConstructor" or "GetConstructors" or "GetProperty" or "GetProperties"),
            _ => true,
        },
        "System.IO" => name switch
        {
            "System.IO.Path" or "System.IO.StringReader" or "System.IO.StringWriter" or "System.IO.TextWriter" or "System.IO.MemoryStream" or "System.IO.StreamWriter" => true,
            // Есть ли файл, от его содержимого не зависит.
            "System.IO.File" => member is null or "Exists" or "Delete" or "WriteAllText" or "WriteAllLines" or "WriteAllBytes" or "CreateText" or "Create",
            "System.IO.Directory" => member is null or "Exists" or "CreateDirectory",
            // Читать из потока можно, только открыв файл, а это видно отдельно.
            "System.IO.Stream" or "System.IO.FileStream" => member is null or "Write" or "WriteByte" or "Flush" or "Close" or "Dispose",
            _ => name.EndsWith("Exception", StringComparison.Ordinal),
        },
        "System.Xml.Linq" => member is not ("Load" or "LoadAsync" or "ReadFrom" or "CreateReader"),
        "System.Runtime.Serialization" or "System.Runtime.Serialization.Json" => member is null or ".ctor" or "WriteObject" or "CreateJsonWriter" || member.StartsWith("set_", StringComparison.Ordinal),
        "System.Runtime.InteropServices" => name is "System.Runtime.InteropServices.OSPlatform" or "System.Runtime.InteropServices.RuntimeInformation" or "System.Runtime.InteropServices.Architecture",
        "System.Security" => name == "System.Security.SecurityException",
        "System.Diagnostics" => name is "System.Diagnostics.Debug" or "System.Diagnostics.Debugger" or "System.Diagnostics.Stopwatch" || name.EndsWith("Attribute", StringComparison.Ordinal),
        "System.Reflection" => name is "System.Reflection.MemberInfo" && member is null or "get_Name",
        "System.Resources" => name is "System.Resources.ResourceManager" or "System.Resources.NeutralResourcesLanguageAttribute",
        "System.Collections" or "System.Collections.Generic" or "System.Collections.Concurrent" or "System.Collections.Immutable" or "System.Collections.ObjectModel" or "System.Collections.Specialized" or "System.Linq"
            or "System.Text" or "System.Text.RegularExpressions" or "System.Globalization" or "System.Threading" or "System.Threading.Tasks" or "System.Runtime.CompilerServices" or "System.Diagnostics.CodeAnalysis" or "System.Security.Cryptography" => true,
        "Microsoft.Build.Framework" => true,
        "Microsoft.Build.Utilities" => name is "Microsoft.Build.Utilities.Task" or "Microsoft.Build.Utilities.TaskItem" or "Microsoft.Build.Utilities.CommandLineBuilder"
            || name == "Microsoft.Build.Utilities.TaskLoggingHelper" && member is not ("LogMessagesFromFile" or "LogMessagesFromStream"),
        _ => false,
    };

    /// <summary>Типы, из которых составлена запись типа: первым идёт сам обобщённый, за ним аргументы.</summary>
    private sealed class Parts : ISignatureTypeProvider<ImmutableArray<EntityHandle>, object?>
    {
        public static readonly Parts Instance = new();

        public ImmutableArray<EntityHandle> GetArrayType(ImmutableArray<EntityHandle> element, ArrayShape shape) => element;
        public ImmutableArray<EntityHandle> GetByReferenceType(ImmutableArray<EntityHandle> element) => element;
        public ImmutableArray<EntityHandle> GetFunctionPointerType(MethodSignature<ImmutableArray<EntityHandle>> signature) => [];
        public ImmutableArray<EntityHandle> GetGenericInstantiation(ImmutableArray<EntityHandle> type, ImmutableArray<ImmutableArray<EntityHandle>> arguments) => [.. type, .. arguments.SelectMany(argument => argument)];
        public ImmutableArray<EntityHandle> GetGenericMethodParameter(object? context, int index) => [];
        public ImmutableArray<EntityHandle> GetGenericTypeParameter(object? context, int index) => [];
        public ImmutableArray<EntityHandle> GetModifiedType(ImmutableArray<EntityHandle> modifier, ImmutableArray<EntityHandle> type, bool isRequired) => type;
        public ImmutableArray<EntityHandle> GetPinnedType(ImmutableArray<EntityHandle> element) => element;
        public ImmutableArray<EntityHandle> GetPointerType(ImmutableArray<EntityHandle> element) => element;
        public ImmutableArray<EntityHandle> GetPrimitiveType(PrimitiveTypeCode code) => [];
        public ImmutableArray<EntityHandle> GetSZArrayType(ImmutableArray<EntityHandle> element) => element;
        public ImmutableArray<EntityHandle> GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte kind) => [handle];
        public ImmutableArray<EntityHandle> GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte kind) => [handle];
        public ImmutableArray<EntityHandle> GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte kind) => reader.GetTypeSpecification(handle).DecodeSignature(this, context);
    }
}
