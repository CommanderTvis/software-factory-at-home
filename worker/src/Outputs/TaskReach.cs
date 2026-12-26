using System.Collections.Concurrent;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Sfah.Worker;

/// <summary>
/// Может ли чужая задача MSBuild узнать коммит в обход своих входов. Для этого ей нужен другой процесс, чужой машинный код, код, загруженный по
/// имени, или папка .git, а всё это видно в её IL. Просматриваются все типы, до которых дотягивается класс задачи, вместе с соседними сборками.
/// Чего прочитать не удалось, то считается опасным.
/// </summary>
internal static class TaskReach
{
    private static readonly ConcurrentDictionary<(string Assembly, long Time, string Type), bool> s_known = new();
    private static readonly Dictionary<ushort, OpCode> s_codes = typeof(OpCodes).GetFields().Select(field => (OpCode)field.GetValue(null)!).ToDictionary(code => (ushort)code.Value);

    // Через эти типы код получает то, чего в его IL не видно.
    private static readonly HashSet<string> s_dangerous = new(StringComparer.Ordinal)
    {
        "System.Diagnostics.Process", "System.Diagnostics.ProcessStartInfo", "Microsoft.Build.Utilities.ToolTask", "Microsoft.Build.Tasks.Exec", "System.Net.Http.HttpClient",
        "System.Net.Sockets.Socket", "System.Net.WebRequest", "System.Net.WebClient", "System.Reflection.Assembly", "System.Runtime.Loader.AssemblyLoadContext", "System.Activator",
        "System.Runtime.InteropServices.NativeLibrary", "System.AppDomain", "System.Reflection.Emit.AssemblyBuilder",
    };

    public static bool MayReadGit(string assembly, string task)
    {
        try
        {
            return s_known.GetOrAdd((assembly, File.GetLastWriteTimeUtc(assembly).Ticks, task), key => new Walk().Reaches(key.Assembly, key.Type));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException or ArgumentException)
        {
            return true;
        }
    }

    private static bool NamesGit(string text)
    {
        for (var at = text.IndexOf("git", StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf("git", at + 1, StringComparison.OrdinalIgnoreCase))
        {
            if ((at == 0 || !char.IsAsciiLetter(text[at - 1])) && (at + 3 == text.Length || !char.IsAsciiLetter(text[at + 3])))
                return true;
        }
        return false;
    }

    private sealed class Walk
    {
        private readonly Dictionary<string, MetadataReader> _readers = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<MetadataReader, PEReader> _images = [];
        private readonly HashSet<(MetadataReader, TypeDefinitionHandle)> _seen = [];
        private readonly Queue<(MetadataReader Reader, TypeDefinitionHandle Type)> _pending = [];
        private string _folder = "";

        public bool Reaches(string assembly, string task)
        {
            _folder = Path.GetDirectoryName(assembly)!;
            try
            {
                var reader = Open(assembly)!;
                // В журнале имя задачи бывает и без пространства имён.
                var found = reader.TypeDefinitions.Where(handle => FullName(reader, handle) is var name && (name == task || name.EndsWith("." + task, StringComparison.Ordinal))).ToArray();
                if (found.Length != 1)
                    return true;
                Add(reader, found[0]);
                while (_pending.TryDequeue(out var next))
                {
                    if (IsDangerous(next.Reader, next.Type))
                        return true;
                }
                return false;
            }
            finally
            {
                foreach (var image in _images.Values)
                    image.Dispose();
            }
        }

        private MetadataReader? Open(string path)
        {
            if (_readers.TryGetValue(path, out var known))
                return known;
            if (!File.Exists(path))
                return null;
            var image = new PEReader(new MemoryStream(File.ReadAllBytes(path)));
            var reader = image.GetMetadataReader();
            _images[reader] = image;
            return _readers[path] = reader;
        }

        private void Add(MetadataReader reader, TypeDefinitionHandle type)
        {
            if (!type.IsNil && _seen.Add((reader, type)))
                _pending.Enqueue((reader, type));
        }

        private static string FullName(MetadataReader reader, TypeDefinitionHandle handle)
        {
            var type = reader.GetTypeDefinition(handle);
            return reader.GetString(type.Namespace) is { Length: > 0 } space ? $"{space}.{reader.GetString(type.Name)}" : reader.GetString(type.Name);
        }

        private bool IsDangerous(MetadataReader reader, TypeDefinitionHandle handle)
        {
            var type = reader.GetTypeDefinition(handle);
            if (Touches(reader, type.BaseType) || type.GetInterfaceImplementations().Any(item => Touches(reader, reader.GetInterfaceImplementation(item).Interface)))
                return true;
            foreach (var nested in type.GetNestedTypes())
                Add(reader, nested);
            foreach (var field in type.GetFields())
            {
                if (reader.GetFieldDefinition(field).GetDefaultValue() is { IsNil: false } value && reader.GetConstant(value) is { TypeCode: ConstantTypeCode.String } constant
                    && NamesGit((string)reader.GetBlobReader(constant.Value).ReadConstant(ConstantTypeCode.String)!))
                    return true;
            }
            foreach (var method in type.GetMethods().Select(reader.GetMethodDefinition))
            {
                if ((method.Attributes & System.Reflection.MethodAttributes.PinvokeImpl) != 0)
                    return true;
                if (method.RelativeVirtualAddress != 0 && IsDangerousBody(reader, _images[reader].GetMethodBody(method.RelativeVirtualAddress).GetILReader()))
                    return true;
            }
            return false;
        }

        private bool IsDangerousBody(MetadataReader reader, BlobReader il)
        {
            while (il.RemainingBytes > 0)
            {
                ushort value = il.ReadByte();
                if (value == 0xfe)
                    value = (ushort)(value << 8 | il.ReadByte());
                switch (s_codes[value].OperandType)
                {
                    case OperandType.InlineString:
                        if (NamesGit(reader.GetUserString(MetadataTokens.UserStringHandle(il.ReadInt32() & 0xffffff))))
                            return true;
                        break;
                    case OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineTok or OperandType.InlineType:
                        if (Touches(reader, MetadataTokens.EntityHandle(il.ReadInt32())))
                            return true;
                        break;
                    case OperandType.InlineSwitch:
                        il.Offset += 4 * il.ReadInt32();
                        break;
                    case OperandType.InlineI8 or OperandType.InlineR:
                        il.Offset += 8;
                        break;
                    case OperandType.InlineVar:
                        il.Offset += 2;
                        break;
                    case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                        il.Offset += 1;
                        break;
                    case OperandType.InlineNone:
                        break;
                    default:
                        il.Offset += 4;
                        break;
                }
            }
            return false;
        }

        /// <summary>Ставит в очередь то, на что указывает токен. Возвращает, опасен ли он сам.</summary>
        private bool Touches(MetadataReader reader, EntityHandle handle)
        {
            if (handle.IsNil)
                return false;
            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    Add(reader, (TypeDefinitionHandle)handle);
                    return false;
                case HandleKind.MethodDefinition:
                    Add(reader, reader.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType());
                    return false;
                case HandleKind.FieldDefinition:
                    Add(reader, reader.GetFieldDefinition((FieldDefinitionHandle)handle).GetDeclaringType());
                    return false;
                case HandleKind.MemberReference:
                    return Touches(reader, reader.GetMemberReference((MemberReferenceHandle)handle).Parent);
                case HandleKind.MethodSpecification:
                    var specification = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                    return Touches(reader, specification.Method) || TouchesAll(reader, reader.GetBlobReader(specification.Signature));
                case HandleKind.TypeSpecification:
                    return TouchesAll(reader, reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature));
                case HandleKind.TypeReference:
                    return TouchesReference(reader, (TypeReferenceHandle)handle);
                default:
                    // Вызов по указателю и прочее, чего задачам не нужно.
                    return handle.Kind != HandleKind.StandaloneSignature;
            }
        }

        /// <summary>Подпись хранит типы сжатыми токенами после меток CLASS и VALUETYPE. Лишнее совпадение только добавит работы.</summary>
        private bool TouchesAll(MetadataReader reader, BlobReader signature)
        {
            while (signature.RemainingBytes > 0)
            {
                if (signature.ReadByte() is not (0x11 or 0x12))
                    continue;
                var at = signature.Offset;
                if (signature.TryReadCompressedInteger(out var coded))
                {
                    var row = coded >> 2;
                    var isDanger = (coded & 3) switch
                    {
                        0 when row > 0 && row <= reader.TypeDefinitions.Count => Touches(reader, MetadataTokens.TypeDefinitionHandle(row)),
                        1 when row > 0 && row <= reader.TypeReferences.Count => Touches(reader, MetadataTokens.TypeReferenceHandle(row)),
                        _ => false,
                    };
                    if (isDanger)
                        return true;
                }
                signature.Offset = at;
            }
            return false;
        }

        private bool TouchesReference(MetadataReader reader, TypeReferenceHandle handle)
        {
            var type = reader.GetTypeReference(handle);
            var name = reader.GetString(type.Namespace) is { Length: > 0 } space ? $"{space}.{reader.GetString(type.Name)}" : reader.GetString(type.Name);
            if (s_dangerous.Contains(name))
                return true;
            if (type.ResolutionScope is { Kind: HandleKind.TypeReference } outer)
                return TouchesReference(reader, (TypeReferenceHandle)outer);
            if (type.ResolutionScope.Kind != HandleKind.AssemblyReference)
                return type.ResolutionScope.Kind == HandleKind.ModuleReference;
            // Рамку и MSBuild задача получает от процесса, а всё остальное лежит рядом с ней.
            var assembly = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name);
            if (Open(Path.Combine(_folder, assembly + ".dll")) is not { } other)
                return !(assembly is "mscorlib" or "netstandard" or "Microsoft.CSharp" || assembly == "System" || assembly.StartsWith("System.", StringComparison.Ordinal)
                    || assembly.StartsWith("Microsoft.Build", StringComparison.Ordinal));
            var found = other.TypeDefinitions.FirstOrDefault(definition => FullName(other, definition) == name);
            // Тип перенаправлен в другую сборку. Ссылочная сборка рамки рядом с задачей так и выглядит.
            if (found.IsNil)
                return !assembly.StartsWith("System", StringComparison.Ordinal) && assembly is not ("netstandard" or "mscorlib");
            Add(other, found);
            return false;
        }
    }
}
