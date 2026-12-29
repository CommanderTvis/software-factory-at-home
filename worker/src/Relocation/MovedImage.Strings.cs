using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;

namespace Sfah.Worker;

internal static partial class MovedImage
{
    /// <summary>
    /// Меняет строковые константы кода и атрибутов. Длина строки может стать другой, тогда сдвигаются остальные строки, номера в инструкциях
    /// <c>ldstr</c>, номера блобов в таблицах и всё, что лежит в сборке за этими кучами. Меняются только строки целиком: если путь
    /// остался где-то ещё, например внутри склеенной строки, перенос невозможен.
    /// </summary>
    /// <returns>Начало секции до отладочной папки и насколько оно выросло.</returns>
    private static (byte[] Section, int Growth) MoveStrings(byte[] section, PEReader pe, MetadataReader reader, SectionHeader text, ImageChanges image)
    {
        var changes = image.Strings;
        var cor = pe.PEHeaders.CorHeader!;
        var metadata = cor.MetadataDirectory.RelativeVirtualAddress - text.VirtualAddress;
        var folders = image.From.Folders.Except(image.To.Folders).ToList();
        var left = folders.Sum(folder => CountOf(section.AsSpan(0, metadata + cor.MetadataDirectory.Size), folder));
        if (changes.Count == 0 && left == 0)
            return (section, 0);
        CheckBlobs(section.AsSpan(metadata + reader.GetHeapMetadataOffset(HeapIndex.Blob), reader.GetHeapSize(HeapIndex.Blob)), changes);

        var heap = new BlobBuilder();
        heap.WriteByte(0);
        var tokens = new Dictionary<int, int>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        for (var handle = reader.GetNextHandle(default(UserStringHandle)); !handle.IsNil; handle = reader.GetNextHandle(handle))
        {
            var old = MetadataTokens.GetHeapOffset(handle);
            // Нулями куча дополнена до границы.
            if (section[metadata + reader.GetHeapMetadataOffset(HeapIndex.UserString) + old] == 0)
                break;
            var value = reader.GetUserString(handle);
            if (changes.TryGetValue(value, out var moved))
            {
                left -= folders.Sum(folder => CountOf(value, folder));
                value = moved;
            }
            else if (RazorIds.Mention().EnumerateMatches(value) is var mentions && mentions.MoveNext() && Mentioned(value, changes))
                throw new NotMovableException("номер тега Razor внутри другой строки");
            if (!known.Add(value))
                throw new NotMovableException("разные строки стали одинаковыми");
            tokens[old] = heap.Count;
            heap.WriteUserString(value);
        }
        if (heap.Count > 0xFFFFFF)
            throw new NotMovableException("слишком много строк");
        heap.Align(4);

        (section, var blobGrowth, var found) = MoveBlobs(section, metadata, reader, changes, folders);
        if (left != found)
            throw new NotMovableException("путь worktree попал в код");
        MoveTokens(section, pe, reader, text, tokens);
        var start = metadata + reader.GetHeapMetadataOffset(HeapIndex.UserString);
        var end = start + reader.GetHeapSize(HeapIndex.UserString);
        var growth = heap.Count - (end - start);
        byte[] result = [.. section.AsSpan(..start), .. heap.ToArray(), .. section.AsSpan(end..)];
        var header = pe.PEHeaders.CorHeaderStartOffset - text.PointerToRawData;
        var total = growth + blobGrowth;
        Add(result, header + 12, total);
        if (cor.ResourcesDirectory.Size != 0)
            Add(result, header + 24, total);
        if (cor.StrongNameSignatureDirectory.Size != 0)
            Add(result, header + 32, total);
        MoveStreams(result.AsSpan(metadata), reader.GetHeapMetadataOffset(HeapIndex.UserString), growth);
        return (result, total);
    }

    private static int CountOf(ReadOnlySpan<byte> bytes, string text) =>
        System.MemoryExtensions.Count(bytes, Encoding.UTF8.GetBytes(text)) + System.MemoryExtensions.Count(bytes, Encoding.Unicode.GetBytes(text));

    private static int CountOf(string value, string text) => value.AsSpan().Count(text);

    /// <summary>Строки в значениях атрибутов: перед каждой стоит её длина.</summary>
    /// <returns>Начало секции, насколько оно выросло и сколько путей заменено.</returns>
    private static (byte[] Section, int Growth, int Found) MoveBlobs(
        byte[] section, int metadata, MetadataReader reader, IReadOnlyDictionary<string, string> changes, List<string> folders)
    {
        var start = metadata + reader.GetHeapMetadataOffset(HeapIndex.Blob);
        var size = reader.GetHeapSize(HeapIndex.Blob);
        if (folders.All(folder => CountOf(section.AsSpan(start, size), folder) == 0))
            return (section, 0, 0);

        // Длинные строки идут первыми: короткая может оказаться частью длинной.
        var strings = changes.Where(change => folders.Any(folder => change.Key.Contains(folder, StringComparison.Ordinal)))
            .OrderByDescending(change => change.Key.Length).Select(change => (Old: Serialized(change.Key), New: Serialized(change.Value), change.Key)).ToList();
        var attributes = reader.CustomAttributes.Select(handle => reader.GetCustomAttribute(handle).Value).ToHashSet();
        var heap = new BlobBuilder();
        heap.WriteByte(0);
        var moved = new Dictionary<int, int> { [0] = 0 };
        var known = new HashSet<string>(StringComparer.Ordinal);
        var found = 0;
        for (var handle = reader.GetNextHandle(default(BlobHandle)); !handle.IsNil; handle = reader.GetNextHandle(handle))
        {
            // Содержимое берётся из секции: хеш коммита в ней уже заменён.
            var length = reader.GetBlobReader(handle).Length;
            if (length == 0)
                break;
            var offset = MetadataTokens.GetHeapOffset(handle);
            var content = section.AsSpan(start + offset + (length < 0x80 ? 1 : length < 0x4000 ? 2 : 4), length).ToArray();
            if (attributes.Contains(handle))
            {
                content = Replace(content, strings, out var at);
                found += at.Sum(index => folders.Sum(folder => CountOf(strings[index].Key, folder)));
            }
            // Одинаковые значения компилятор записал бы один раз.
            if (!known.Add(Encoding.Latin1.GetString(content)))
                throw new NotMovableException("разные значения стали одинаковыми");
            moved[offset] = heap.Count;
            heap.WriteCompressedInteger(content.Length);
            heap.WriteBytes(content);
        }
        heap.Align(4);
        if (size > ushort.MaxValue != heap.Count > ushort.MaxValue)
            throw new NotMovableException("номера блобов стали другого размера");

        section = section.ToArray();
        MoveBlobColumns(section, metadata, reader, moved, size > ushort.MaxValue ? 4 : 2);
        var growth = heap.Count - size;
        MoveStreams(section.AsSpan(metadata), reader.GetHeapMetadataOffset(HeapIndex.Blob), growth);
        return ([.. section.AsSpan(..start), .. heap.ToArray(), .. section.AsSpan(start + size)], growth, found);

        static byte[] Serialized(string value)
        {
            var builder = new BlobBuilder();
            builder.WriteSerializedString(value);
            return builder.ToArray();
        }
    }

    /// <summary>
    /// Читает слева направо и на каждом месте ставит первую подходящую замену. Написанное не перечитывается: путь нового worktree может
    /// содержать прежний целиком. То же делает доказанная <c>replace</c> из verified/reuse.
    /// </summary>
    /// <param name="used">Номера замен в том порядке, в котором они сделаны.</param>
    private static byte[] Replace(byte[] content, List<(byte[] Old, byte[] New, string Key)> strings, out List<int> used)
    {
        used = [];
        var result = new List<byte>(content.Length);
        for (var at = 0; ;)
        {
            var (next, which) = (int.MaxValue, -1);
            for (var index = 0; index < strings.Count; index++)
            {
                if (content.AsSpan(at).IndexOf(strings[index].Old) is >= 0 and var found && found < next)
                    (next, which) = (found, index);
            }
            if (which < 0)
                return used.Count == 0 ? content : [.. result, .. content.AsSpan(at)];
            result.AddRange(content.AsSpan(at, next));
            result.AddRange(strings[which].New);
            used.Add(which);
            at += next + strings[which].Old.Length;
        }
    }

    /// <summary>Столбцы с номерами блобов. Почти во всех таблицах такой столбец последний.</summary>
    private static void MoveBlobColumns(byte[] section, int metadata, MetadataReader reader, Dictionary<int, int> moved, int size)
    {
        var name = reader.GetHeapSize(HeapIndex.String) > ushort.MaxValue ? 4 : 2;
        foreach (var table in new[]
                 {
                     TableIndex.Field, TableIndex.MemberRef, TableIndex.Constant, TableIndex.CustomAttribute, TableIndex.FieldMarshal, TableIndex.DeclSecurity,
                     TableIndex.StandAloneSig, TableIndex.Property, TableIndex.TypeSpec, TableIndex.MethodSpec, TableIndex.File, TableIndex.AssemblyRef,
                 })
            Move(table, reader.GetTableRowSize(table) - size);
        Move(TableIndex.AssemblyRef, 12);
        Move(TableIndex.Assembly, 16);
        Move(TableIndex.MethodDef, 8 + name);

        void Move(TableIndex table, int column)
        {
            for (var row = 0; row < reader.GetTableRowCount(table); row++)
            {
                var position = metadata + reader.GetTableMetadataOffset(table) + row * reader.GetTableRowSize(table) + column;
                var old = size == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(section.AsSpan(position)) : Read(section, position);
                if (size == 2)
                    BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(position), (ushort)moved[old]);
                else
                    Write(section, position, moved[old]);
            }
        }
    }

    private static bool Mentioned(string text, IReadOnlyDictionary<string, string> changes) =>
        RazorIds.Mention().Matches(text).Any(match => changes.ContainsKey(match.Value));

    /// <summary>В атрибутах и константах полей таких строк быть не должно: генератор передаёт их только в вызов.</summary>
    private static void CheckBlobs(ReadOnlySpan<byte> heap, IReadOnlyDictionary<string, string> changes)
    {
        var bytes = heap.ToArray();
        if (Mentioned(Encoding.Latin1.GetString(bytes), changes)
            || Mentioned(Encoding.Unicode.GetString(bytes), changes) || Mentioned(Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1), changes))
            throw new NotMovableException("номер тега Razor в атрибуте или константе");
    }

    /// <summary>Заголовок метаданных перечисляет потоки: смещение, размер и имя, дополненное нулями до четырёх байтов.</summary>
    private static void MoveStreams(Span<byte> metadata, int changed, int growth)
    {
        var position = 16 + Read(metadata, 12);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(metadata[(position + 2)..]);
        position += 4;
        for (var index = 0; index < count; index++)
        {
            var offset = Read(metadata, position);
            if (offset == changed)
                Add(metadata, position + 4, growth);
            else if (offset > changed)
                Add(metadata, position, growth);
            position += 8 + Align(metadata[(position + 8)..].IndexOf((byte)0) + 1, 4);
        }
    }

    private static void MoveTokens(byte[] section, PEReader pe, MetadataReader reader, SectionHeader text, Dictionary<int, int> tokens)
    {
        foreach (var method in reader.MethodDefinitions)
        {
            var address = reader.GetMethodDefinition(method).RelativeVirtualAddress;
            if (address == 0)
                continue;
            var start = address - text.VirtualAddress;
            // Короткий заголовок занимает байт, а длина кода стоит в нём же. В длинном их двенадцать.
            var isTiny = (section[start] & 3) == 2;
            var position = start + (isTiny ? 1 : 12);
            var end = position + (isTiny ? section[start] >> 2 : Read(section, start + 4));
            while (position < end)
            {
                var code = section[position] == 0xFE ? s_long[section[position + 1]] : s_short[section[position]];
                position += section[position] == 0xFE ? 2 : 1;
                switch (code)
                {
                    case OperandType.InlineString:
                        // Старший байт — вид номера, остальные — смещение в куче.
                        var token = Read(section, position);
                        Write(section, position, token & ~0xFFFFFF | tokens[token & 0xFFFFFF]);
                        position += 4;
                        break;
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                        position += 1;
                        break;
                    case OperandType.InlineVar:
                        position += 2;
                        break;
                    case OperandType.InlineI8 or OperandType.InlineR:
                        position += 8;
                        break;
                    case OperandType.InlineSwitch:
                        position += 4 + 4 * Read(section, position);
                        break;
                    case null:
                        throw new NotMovableException("неизвестная инструкция");
                    default:
                        position += 4;
                        break;
                }
            }
        }
    }

    private static readonly OperandType?[] s_short = OperandsOf(isLong: false), s_long = OperandsOf(isLong: true);

    private static OperandType?[] OperandsOf(bool isLong)
    {
        var operands = new OperandType?[256];
        foreach (var code in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(field => (OpCode)field.GetValue(null)!))
        {
            if (code.Size == (isLong ? 2 : 1))
                operands[code.Value & 0xFF] = code.OperandType;
        }
        return operands;
    }

    /// <summary>
    /// Метод автора, к которому относится код: лямбды, замыкания и автоматы компилятор называет <c>&lt;Метод&gt;…</c> и кладёт
    /// во вложенные типы с такими же именами.
    /// </summary>
    private static (string Type, string Method) SourceOf(MetadataReader reader, MethodDefinitionHandle handle)
    {
        var method = reader.GetMethodDefinition(handle);
        var name = reader.GetString(method.Name);
        var owner = Owner(name);
        var type = reader.GetTypeDefinition(method.GetDeclaringType());
        var isNested = false;
        while (reader.GetString(type.Name) is ['<', ..] created && !type.GetDeclaringType().IsNil)
        {
            isNested = true;
            owner ??= Owner(created);
            type = reader.GetTypeDefinition(type.GetDeclaringType());
        }
        return (NameOf(type), owner ?? (isNested ? "" : name));

        static string? Owner(string name) => CreatedName().Match(name) is { Success: true } match ? match.Groups[1].Value : null;

        string NameOf(TypeDefinition definition)
        {
            var own = reader.GetString(definition.Name);
            if (!definition.GetDeclaringType().IsNil)
                return NameOf(reader.GetTypeDefinition(definition.GetDeclaringType())) + "+" + own;
            return definition.Namespace.IsNil ? own : reader.GetString(definition.Namespace) + "." + own;
        }
    }

    [GeneratedRegex("^<+([^<>]+)>")]
    private static partial Regex CreatedName();
}
