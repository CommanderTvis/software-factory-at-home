using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace Sfah.Worker.Engine;

/// <summary>
/// То, что читают в готовой сборке задачи SDK, кроме копирования: имя, версии, ссылки, атрибуты самой сборки и имена ресурсов.
/// Пока это прежнее, правка внутри кода на их результат не влияет.
/// </summary>
internal static class AssemblySignature
{
    /// <param name="root">Корень worktree. Пути в нём атрибуты вправе называть, и на другом корне сборка остаётся той же.</param>
    /// <param name="commit">Коммит, с которым она собрана. Его имя в атрибуте о версии задачи SDK не читают.</param>
    public static string Of(string path, string root, string commit)
    {
        using var file = File.OpenRead(path);
        using var image = new PEReader(file);
        var reader = image.GetMetadataReader();
        var text = new BinaryWriter(new MemoryStream());
        var assembly = reader.GetAssemblyDefinition();
        text.Write(reader.GetString(assembly.Name));
        text.Write(assembly.Version.ToString());
        text.Write(reader.GetString(assembly.Culture));
        text.Write(reader.GetBlobBytes(assembly.PublicKey));
        text.Write((int)assembly.Flags);
        text.Write((int)image.PEHeaders.CoffHeader.Machine);
        text.Write((int)image.PEHeaders.CorHeader!.Flags);
        text.Write(reader.MetadataVersion);
        text.Write(image.PEHeaders.CorHeader.EntryPointTokenOrRelativeVirtualAddress != 0);
        foreach (var reference in reader.AssemblyReferences.Select(reader.GetAssemblyReference)
            .Select(r => $"{reader.GetString(r.Name)},{r.Version},{reader.GetString(r.Culture)},{Convert.ToHexString(reader.GetBlobBytes(r.PublicKeyOrToken))},{r.Flags}").Order(StringComparer.Ordinal))
            text.Write(reference);
        foreach (var attribute in assembly.GetCustomAttributes().Select(reader.GetCustomAttribute).Select(a => $"{NameOf(reader, a.Constructor)} {ValueOf(reader, a, root, commit)}").Order(StringComparer.Ordinal))
            text.Write(attribute);
        foreach (var resource in reader.ManifestResources.Select(reader.GetManifestResource).Select(r => reader.GetString(r.Name)).Order(StringComparer.Ordinal))
            text.Write(resource);
        text.Flush();
        return Convert.ToHexStringLower(SHA256.HashData(((MemoryStream)text.BaseStream).ToArray()));
    }

    private static string ValueOf(MetadataReader reader, CustomAttribute attribute, string root, string commit)
    {
        if (NameOf(reader, attribute.Constructor) != "System.Reflection.AssemblyMetadataAttribute")
        {
            var bytes = reader.GetBlobBytes(attribute.Value);
            // Перед строкой записана её длина, а она у другого корня другая, поэтому сравниваются сами значения.
            if (bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(root + Path.DirectorySeparatorChar)) >= 0 && Values(attribute) is { } values)
                return Portable(values);
            Clear(bytes, commit);
            return Convert.ToHexString(bytes);
        }
        var value = reader.GetBlobReader(attribute.Value);
        value.ReadUInt16();
        return $"{value.ReadSerializedString()}={(value.ReadSerializedString() is { } text ? Portable(text) : "")}";

        string Portable(string text) => text.Replace(root + Path.DirectorySeparatorChar, "\0/", StringComparison.Ordinal).Replace(commit.Length > 0 ? commit : "\0", "\0", StringComparison.Ordinal);
    }

    /// <summary>Аргументы атрибута с их типами. null: среди них есть перечисление, а его размер отсюда не виден.</summary>
    private static string? Values(CustomAttribute attribute)
    {
        try
        {
            var value = attribute.DecodeValue(TypeNames.Instance);
            return string.Join('\n', value.FixedArguments.Select(argument => Text(argument.Type, argument.Value)).Concat(value.NamedArguments.Select(argument => $"{argument.Kind} {argument.Name} {Text(argument.Type, argument.Value)}")));
        }
        catch (BadImageFormatException)
        {
            return null;
        }

        static string Text(string type, object? value) => value switch
        {
            null => $"{type} null",
            System.Collections.Immutable.ImmutableArray<CustomAttributeTypedArgument<string>> items => $"{type} {items.Length} [{string.Join('\n', items.Select(item => Text(item.Type, item.Value)))}]",
            string text => $"{type} \"{text}\"",
            _ => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{type} {value}"),
        };
    }

    private sealed class TypeNames : ICustomAttributeTypeProvider<string>
    {
        public static readonly TypeNames Instance = new();

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSystemType() => "System.Type";
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => reader.GetString(reader.GetTypeDefinition(handle).Name);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => reader.GetTypeReference(handle) is var type && reader.GetString(type.Namespace) == "System" && reader.GetString(type.Name) == "Type" ? "System.Type" : reader.GetString(type.Name);
        public string GetTypeFromSerializedName(string name) => name;
        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => throw new BadImageFormatException(type);
        public bool IsSystemType(string type) => type == "System.Type";
    }

    private static bool Clear(Span<byte> content, string commit)
    {
        var isFound = false;
        var name = Encoding.UTF8.GetBytes(commit);
        for (; name.Length > 0 && content.IndexOf(name) is >= 0 and var at; isFound = true)
            content.Slice(at, name.Length).Clear();
        return isFound;
    }

    public static Guid Mvid(string path)
    {
        using var file = File.OpenRead(path);
        using var image = new PEReader(file);
        var reader = image.GetMetadataReader();
        return reader.GetGuid(reader.GetModuleDefinition().Mvid);
    }

    /// <summary>
    /// Одинаковы ли для зависимых проектов две ссылочные сборки из разных worktree. Имя типа с модификатором file содержит хеш пути исходника,
    /// но назвать такой тип другая сборка не может, а коммит стоит только в атрибутах. Всё остальное в метаданных, кроме номера модуля, должно
    /// совпасть, то есть здесь одинаково.
    /// </summary>
    public static string Surface(string path, string commit) => Convert.ToHexStringLower(SHA256.HashData(Masked(path, commit)));

    /// <summary>Есть ли в именах хеш пути исходника или, если он меняется, коммит. Тогда у каждого worktree свой номер модуля, а его записывают в отладочные данные зависимых.</summary>
    public static bool DependsOnPlace(string path, string commit)
    {
        using var file = File.OpenRead(path);
        using var image = new PEReader(file);
        var reader = image.GetMetadataReader();
        var names = image.GetMetadata().GetContent().AsSpan().Slice(reader.GetHeapMetadataOffset(HeapIndex.String), reader.GetHeapSize(HeapIndex.String)).ToArray();
        return MaskPaths(names) || Clear(image.GetMetadata().GetContent().ToArray(), commit);
    }

    private static byte[] Masked(string path, string commit)
    {
        using var file = File.OpenRead(path);
        using var image = new PEReader(file);
        var bytes = image.GetMetadata().GetContent().ToArray();
        var reader = image.GetMetadataReader();
        var guids = reader.GetHeapMetadataOffset(HeapIndex.Guid);
        bytes.AsSpan(guids + (reader.GetHeapOffset(reader.GetModuleDefinition().Mvid) - 1) * 16, 16).Clear();
        MaskPaths(bytes.AsSpan(reader.GetHeapMetadataOffset(HeapIndex.String), reader.GetHeapSize(HeapIndex.String)));
        Clear(bytes, commit);
        return bytes;
    }

    private static bool MaskPaths(Span<byte> names)
    {
        var isFound = false;
        ReadOnlySpan<byte> mark = ">F"u8;
        for (var at = 0; names[at..].IndexOf(mark) is >= 0 and var found;)
        {
            at += found + mark.Length;
            if (at + 66 <= names.Length && names.Slice(at + 64, 2).SequenceEqual("__"u8) && !names.Slice(at, 64).ContainsAnyExcept("0123456789ABCDEF"u8))
            {
                names.Slice(at, 64).Clear();
                isFound = true;
            }
        }
        return isFound;
    }

    private static string NameOf(MetadataReader reader, EntityHandle constructor)
    {
        var type = constructor.Kind == HandleKind.MemberReference
            ? reader.GetMemberReference((MemberReferenceHandle)constructor).Parent
            : reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType();
        return type.Kind switch
        {
            HandleKind.TypeReference => reader.GetTypeReference((TypeReferenceHandle)type) is var r ? $"{reader.GetString(r.Namespace)}.{reader.GetString(r.Name)}" : "",
            HandleKind.TypeDefinition => reader.GetTypeDefinition((TypeDefinitionHandle)type) is var d ? $"{reader.GetString(d.Namespace)}.{reader.GetString(d.Name)}" : "",
            _ => "",
        };
    }
}
