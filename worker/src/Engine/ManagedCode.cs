using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Sfah.Worker.Engine;

/// <summary>Что статический обход сборок .NET доказал о программе, запущенной под средой выполнения.</summary>
internal enum ManagedPurity : byte
{
    /// <summary>Программа пользуется только детерминированными вызовами и не может спросить время, случайные числа или окружение.</summary>
    Pure,

    /// <summary>В коде найден прямой вызов часов.</summary>
    AsksTime,

    /// <summary>Код использует отражение, внешние вызовы, сеть, случайные числа, окружение или незнакомую библиотеку.</summary>
    Impure,
}

/// <summary>
/// Проверяет метаданные и IL всех неуправляемых рамками .NET сборок, которые открыл процесс среды выполнения.
/// Всё, чего нет в узком списке безопасных типов BCL, считается нечистым: ошибка в эту сторону стоит лишь повторного запуска цели.
/// </summary>
internal static class ManagedCode
{
    private sealed record Summary(ManagedPurity Purity, string[] External);

    private static readonly ConcurrentDictionary<(string Path, FileState State), Summary> Cache = new();
    private static readonly OpCode?[] Short = new OpCode?[256], Long = new OpCode?[256];

    static ManagedCode()
    {
        foreach (var field in typeof(OpCodes).GetFields())
            if (field.GetValue(null) is OpCode code)
                (code.Size == 1 ? Short : Long)[(byte)code.Value] = code;
    }

    /// <summary>Проверяет все сборки процесса и все несистемные сборки, на которые они ссылаются.</summary>
    public static ManagedPurity Inspect(IEnumerable<string> assemblies)
    {
        var queue = new Queue<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in assemblies)
        {
            if (seen.Add(path))
                queue.Enqueue(path);
            byName.TryAdd(Path.GetFileNameWithoutExtension(path), path);
        }
        if (queue.Count == 0)
            return ManagedPurity.Impure;

        var isImpure = false;
        var asksTime = false;
        while (queue.TryDequeue(out var path))
        {
            if (FileState.Of(path) is not { IsDirectory: false } state)
                return ManagedPurity.Impure;
            var summary = Cache.GetOrAdd((path, state), static key => Analyze(key.Path));
            if (summary.Purity == ManagedPurity.AsksTime)
                asksTime = true;
            else if (summary.Purity == ManagedPurity.Impure)
                isImpure = true;
            foreach (var name in summary.External)
            {
                var beside = Path.GetDirectoryName(path) is { } folder ? Path.Combine(folder, name + ".dll") : "";
                var next = beside.Length > 0 && File.Exists(beside) ? beside : byName.GetValueOrDefault(name);
                if (next is null)
                    isImpure = true;
                else if (seen.Add(next))
                    queue.Enqueue(next);
            }
        }
        // Прямое обращение к часам важнее неизвестности: команда сразу помечается как зависящая от времени.
        return asksTime ? ManagedPurity.AsksTime : isImpure ? ManagedPurity.Impure : ManagedPurity.Pure;
    }

    private static Summary Analyze(string path)
    {
        try
        {
            using var image = new PEReader(new MemoryStream(File.ReadAllBytes(path)));
            if (!image.HasMetadata)
                return new(ManagedPurity.Impure, []);
            var reader = image.GetMetadataReader();
            var external = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var isImpure = false;
            var asksTime = false;

            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(typeHandle);
                if (!type.BaseType.IsNil && type.BaseType.Kind == HandleKind.TypeReference)
                    CheckType(reader, (TypeReferenceHandle)type.BaseType, null, external, ref isImpure, ref asksTime);
            }

            foreach (var handle in reader.MethodDefinitions)
            {
                var method = reader.GetMethodDefinition(handle);
                if ((method.Attributes & MethodAttributes.PinvokeImpl) != 0
                    || (method.ImplAttributes & (MethodImplAttributes.InternalCall | MethodImplAttributes.Unmanaged | MethodImplAttributes.Native)) != 0)
                {
                    isImpure = true;
                    continue;
                }
                if (method.RelativeVirtualAddress == 0)
                {
                    if ((method.Attributes & MethodAttributes.Abstract) == 0 && !IsDelegateMethod(reader, method))
                        isImpure = true;
                    continue;
                }
                var code = image.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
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
                            code.Offset += 4 * code.ReadInt32();
                            break;
                        case OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineTok or OperandType.InlineType:
                            CheckEntity(reader, MetadataTokens.EntityHandle(code.ReadInt32()), external, ref isImpure, ref asksTime);
                            break;
                        case OperandType.InlineSig:
                            isImpure = true;
                            code.Offset += 4;
                            break;
                        default:
                            code.Offset += 4;
                            break;
                    }
                }
            }
            return new(asksTime ? ManagedPurity.AsksTime : isImpure ? ManagedPurity.Impure : ManagedPurity.Pure, [.. external]);
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or KeyNotFoundException or InvalidCastException or IndexOutOfRangeException)
        {
            return new(ManagedPurity.Impure, []);
        }
    }

    private static bool IsDelegateMethod(MetadataReader reader, MethodDefinition method)
    {
        if ((method.ImplAttributes & MethodImplAttributes.Runtime) == 0)
            return false;
        var owner = reader.GetTypeDefinition(method.GetDeclaringType());
        return owner.BaseType.Kind == HandleKind.TypeReference
            && FullName(reader, (TypeReferenceHandle)owner.BaseType) is "System.MulticastDelegate" or "System.Delegate";
    }

    private static void CheckEntity(MetadataReader reader, EntityHandle handle, HashSet<string> external, ref bool isImpure, ref bool asksTime)
    {
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition or HandleKind.FieldDefinition or HandleKind.TypeDefinition:
                break;
            case HandleKind.TypeReference:
                CheckType(reader, (TypeReferenceHandle)handle, null, external, ref isImpure, ref asksTime);
                break;
            case HandleKind.TypeSpecification:
                foreach (var part in reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(Parts.Instance, null))
                    CheckEntity(reader, part, external, ref isImpure, ref asksTime);
                break;
            case HandleKind.MethodSpecification:
                var spec = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                foreach (var part in spec.DecodeSignature(Parts.Instance, null).SelectMany(parts => parts))
                    CheckEntity(reader, part, external, ref isImpure, ref asksTime);
                CheckEntity(reader, spec.Method, external, ref isImpure, ref asksTime);
                break;
            case HandleKind.MemberReference:
                var member = reader.GetMemberReference((MemberReferenceHandle)handle);
                var name = reader.GetString(member.Name);
                if (member.Parent.Kind == HandleKind.TypeReference)
                {
                    CheckType(reader, (TypeReferenceHandle)member.Parent, name, external, ref isImpure, ref asksTime);
                }
                else if (member.Parent.Kind == HandleKind.TypeSpecification)
                {
                    var parts = reader.GetTypeSpecification((TypeSpecificationHandle)member.Parent).DecodeSignature(Parts.Instance, null);
                    foreach (var part in parts)
                        CheckEntity(reader, part, external, ref isImpure, ref asksTime);
                    if (parts is [{ Kind: HandleKind.TypeReference } owner, ..])
                        CheckType(reader, (TypeReferenceHandle)owner, name, external, ref isImpure, ref asksTime);
                    else if (parts is not [{ Kind: HandleKind.TypeDefinition }, ..])
                        isImpure = true;
                }
                else if (member.Parent.Kind != HandleKind.MethodDefinition && member.Parent.Kind != HandleKind.TypeDefinition)
                {
                    isImpure = true;
                }
                break;
            default:
                isImpure = true;
                break;
        }
    }

    private static void CheckType(MetadataReader reader, TypeReferenceHandle handle, string? member, HashSet<string> external, ref bool isImpure, ref bool asksTime)
    {
        var assembly = AssemblyOf(reader, handle);
        if (assembly is null)
        {
            isImpure = true;
            return;
        }
        if (!IsFrameworkAssembly(assembly))
        {
            external.Add(assembly);
            return;
        }
        var fullName = FullName(reader, handle);
        if (IsTimeType(fullName, member))
        {
            asksTime = true;
            return;
        }
        if (!IsAllowed(fullName, member))
            isImpure = true;
    }

    private static string? AssemblyOf(MetadataReader reader, TypeReferenceHandle handle)
    {
        var top = handle;
        while (reader.GetTypeReference(top).ResolutionScope.Kind == HandleKind.TypeReference)
            top = (TypeReferenceHandle)reader.GetTypeReference(top).ResolutionScope;
        return reader.GetTypeReference(top).ResolutionScope is { Kind: HandleKind.AssemblyReference } scope
            ? reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name)
            : null;
    }

    private static bool IsFrameworkAssembly(string name) =>
        name is "mscorlib" or "netstandard" or "System" || name.StartsWith("System.", StringComparison.Ordinal);

    private static string FullName(MetadataReader reader, TypeReferenceHandle handle)
    {
        var type = reader.GetTypeReference(handle);
        var name = reader.GetString(type.Name);
        if (type.ResolutionScope.Kind == HandleKind.TypeReference)
            return $"{FullName(reader, (TypeReferenceHandle)type.ResolutionScope)}/{name}";
        var ns = reader.GetString(type.Namespace);
        return ns.Length == 0 ? name : $"{ns}.{name}";
    }

    /// <summary>Типы и члены BCL, которые спрашивают системные часы.</summary>
    private static bool IsTimeType(string type, string? member) =>
        type is "System.DateTime" or "System.DateTimeOffset" or "System.TimeProvider" or "System.TimeZoneInfo" or "System.TimeZone"
            or "System.DateOnly" or "System.TimeOnly" or "System.Diagnostics.Stopwatch"
        || type == "System.Environment" && member is "get_TickCount" or "get_TickCount64";

    /// <summary>Узкий список детерминированных типов и членов BCL.</summary>
    private static bool IsAllowed(string type, string? member)
    {
        var slash = type.IndexOf('/');
        var outer = slash >= 0 ? type[..slash] : type;
        var dot = outer.LastIndexOf('.');
        if (dot <= 0)
            return false;
        var space = outer[..dot];
        var simple = outer[(dot + 1)..];
        var backtick = simple.IndexOf('`');
        var baseName = backtick >= 0 ? simple[..backtick] : simple;

        if (baseName.EndsWith("Exception", StringComparison.Ordinal))
            return true;

        return space switch
        {
            "System" => baseName switch
            {
                "Object" or "ValueType" or "Enum" or "Void" or "MulticastDelegate" or "Delegate"
                    or "String" or "Char" or "Boolean" or "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64"
                    or "IntPtr" or "UIntPtr" or "Single" or "Double" or "Decimal" or "Half"
                    or "Span" or "ReadOnlySpan" or "Memory" or "ReadOnlyMemory" or "Array" or "ArraySegment"
                    or "Index" or "Range" or "Tuple" or "ValueTuple" or "Nullable"
                    or "Action" or "Func" or "Predicate" or "Comparison" or "Converter"
                    or "StringComparison" or "StringSplitOptions" or "StringComparer"
                    or "Math" or "MathF" or "Convert" or "BitConverter" or "Buffer" or "MemoryExtensions"
                    or "IDisposable" or "IAsyncDisposable" or "IEquatable" or "IComparable" or "IFormattable" or "ISpanFormattable" or "IConvertible"
                    or "Uri" or "Version" => true,
                "Console" => member is null or "Write" or "WriteLine" or "get_Out" or "get_Error",
                "Environment" => member is null or "get_NewLine" or "Exit" or "get_ExitCode" or "set_ExitCode" or "GetCommandLineArgs" or "get_CommandLine" or "get_CurrentDirectory",
                _ => false,
            },
            "System.IO" => baseName switch
            {
                "Path" => member is not ("GetRandomFileName" or "GetTempFileName" or "GetTempPath"),
                "File" or "Directory" or "FileInfo" or "DirectoryInfo" or "FileSystemInfo" =>
                    member is null || !member.Contains("Time", StringComparison.Ordinal),
                "FileStream" or "Stream" or "StreamReader" or "StreamWriter" or "TextReader" or "TextWriter"
                    or "StringReader" or "StringWriter" or "MemoryStream" or "BinaryReader" or "BinaryWriter" or "BufferedStream"
                    or "SearchOption" or "EnumerationOptions" or "FileMode" or "FileAccess" or "FileShare" or "FileOptions"
                    or "FileAttributes" or "UnixFileMode" or "MatchCasing" or "MatchType" or "SeekOrigin" => true,
                _ => false,
            },
            "System.Collections" or "System.Collections.Generic" or "System.Collections.Concurrent"
                or "System.Collections.Immutable" or "System.Collections.ObjectModel" or "System.Collections.Specialized"
                or "System.Linq" or "System.Text" or "System.Text.RegularExpressions" or "System.Text.Unicode"
                or "System.Buffers" or "System.Buffers.Text" or "System.Buffers.Binary" or "System.Numerics"
                or "System.Diagnostics.CodeAnalysis" => true,
            "System.Globalization" => baseName is "CultureInfo" && member is null or "get_InvariantCulture"
                || baseName is "NumberStyles" or "CompareOptions" or "UnicodeCategory" or "CharUnicodeInfo",
            "System.Runtime.CompilerServices" => baseName switch
            {
                "RuntimeHelpers" => member is null or "InitializeArray" or "CreateSpan" or "GetSubArray" or "IsReferenceOrContainsReferences",
                _ => !baseName.Contains("Dynamic", StringComparison.Ordinal),
            },
            "System.Diagnostics" => baseName is "Debug" or "Debugger" || baseName.EndsWith("Attribute", StringComparison.Ordinal),
            "System.Runtime.InteropServices" => baseName is "OSPlatform" or "RuntimeInformation" or "Architecture" or "CollectionsMarshal" or "MemoryMarshal",
            "System.Threading" => baseName is "CancellationToken" or "Interlocked" or "Lock" or "Monitor" or "Volatile",
            "System.Threading.Tasks" => baseName is "Task" or "ValueTask" or "Parallel" && member is not "Delay",
            _ => false,
        };
    }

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
