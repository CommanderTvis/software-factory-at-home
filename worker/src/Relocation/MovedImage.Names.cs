using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Sfah.Worker;

internal static partial class MovedImage
{
    /// <summary>
    /// Раскладывает кучу имён заново. Она отсортирована с конца имени, поэтому новый хеш в имени file-типа или в пространстве имён точки
    /// входа xunit меняет порядок, а с ним и номера во всех таблицах. На прежнем месте получаются те же байты: этим способ и проверяется.
    /// </summary>
    /// <param name="growth">Насколько секция уже выросла: всё, что выросло, лежит за кучей имён.</param>
    private static (byte[] Section, int Growth) MoveNames(byte[] section, PEReader pe, MetadataReader reader, SectionHeader text, ImageChanges changes, int growth)
    {
        var cor = pe.PEHeaders.CorHeader!;
        var metadata = cor.MetadataDirectory.RelativeVirtualAddress - text.VirtualAddress;
        if (changes.From.EntryPoint.Length > 0 && CountOf(section, changes.From.EntryPoint) != 1)
            throw new NotMovableException("пространство имён точки входа стоит не только в имени типа");
        (var result, var grown) = SortNames(section, metadata, reader, changes.From.EntryPoint, changes.To.EntryPoint);
        var header = pe.PEHeaders.CorHeaderStartOffset - text.PointerToRawData;
        Add(result, header + 12, grown);
        if (cor.ResourcesDirectory.Size != 0)
            Add(result, header + 24, grown);
        if (cor.StrongNameSignatureDirectory.Size != 0)
            Add(result, header + 32, grown);
        return (result, growth + grown);
    }

    /// <param name="metadata">Где в <paramref name="section"/> начинаются метаданные. Хеши file-типов в них уже новые, а порядок прежний.</param>
    /// <param name="old">Имя, которое нужно заменить, или пустая строка.</param>
    /// <returns>Новое содержимое и насколько оно выросло.</returns>
    private static (byte[] Section, int Growth) SortNames(byte[] section, int metadata, MetadataReader reader, string old, string moved)
    {
        // Другая длина сдвинула бы колонки в PDB.
        if (moved.Length != old.Length)
            throw new NotMovableException("пространство имён точки входа другой длины");
        var start = metadata + reader.GetHeapMetadataOffset(HeapIndex.String);
        var size = reader.GetHeapSize(HeapIndex.String);
        var end = start + Align(size, 4);
        if (end != metadata + reader.GetHeapMetadataOffset(HeapIndex.UserString))
            throw new NotMovableException("за кучей имён не строки");
        // Как в MetadataBuilder: имя, которым кончается предыдущее, указывает в середину того.
        var names = new Dictionary<int, string>();
        VisitNames(section, metadata, reader, offset =>
        {
            if (offset != 0 && !names.ContainsKey(offset))
            {
                var name = section.AsSpan(start + offset, size - offset);
                names[offset] = name.IndexOf((byte)0) is >= 0 and var length ? Encoding.UTF8.GetString(name[..length]) : Encoding.UTF8.GetString(name);
            }
            return offset;
        });
        var offsets = new Dictionary<int, int>(names.Count) { [0] = 0 };
        var heap = new MemoryStream();
        heap.WriteByte(0);
        var isFound = old.Length == 0;
        var (previous, previousEnd) = ("", 0);
        foreach (var (offset, name) in names.Select(pair => (pair.Key, Name: old.Length > 0 && pair.Value == old ? moved : pair.Value)).Order(Comparer<(int, string Name)>.Create((x, y) => CompareEnds(x.Name, y.Name))))
        {
            isFound |= name == moved;
            if (previous.EndsWith(name, StringComparison.Ordinal))
            {
                offsets[offset] = previousEnd - Encoding.UTF8.GetByteCount(name);
                continue;
            }
            offsets[offset] = (int)heap.Length;
            heap.Write(Encoding.UTF8.GetBytes(name));
            (previous, previousEnd) = (name, (int)heap.Length);
            heap.WriteByte(0);
        }
        if (!isFound || offsets.Count != names.Values.Distinct(StringComparer.Ordinal).Count() + 1)
            throw new NotMovableException("куча имён устроена незнакомо");
        Pad(heap, 4);
        if (Align(size, 4) > ushort.MaxValue != heap.Length > ushort.MaxValue)
            throw new NotMovableException("номера имён стали другого размера");

        section = section.ToArray();
        VisitNames(section, metadata, reader, offset => offsets[offset]);
        var grown = (int)heap.Length - (end - start);
        MoveStreams(section.AsSpan(metadata), start - metadata, grown);
        return ([.. section.AsSpan(..start), .. heap.ToArray(), .. section.AsSpan(end..)], grown);
    }

    /// <summary>Порядок имён в куче: знаки сравниваются с конца, а из имени и его конца первым идёт имя.</summary>
    private static int CompareEnds(string x, string y)
    {
        for (int i = x.Length - 1, j = y.Length - 1; i >= 0 && j >= 0; i--, j--)
        {
            if (x[i] != y[j])
                return x[i].CompareTo(y[j]);
        }
        return y.Length.CompareTo(x.Length);
    }

    /// <summary>Все столбцы с номерами имён, ECMA-335 II.22.</summary>
    /// <param name="move">Новый номер по прежнему.</param>
    private static void VisitNames(byte[] section, int metadata, MetadataReader reader, Func<int, int> move)
    {
        var name = reader.GetHeapSize(HeapIndex.String) > ushort.MaxValue ? 4 : 2;
        var blob = reader.GetHeapSize(HeapIndex.Blob) > ushort.MaxValue ? 4 : 2;
        int Row(TableIndex table) => reader.GetTableRowSize(table);
        Move(TableIndex.Module, 2);
        Move(TableIndex.TypeRef, Row(TableIndex.TypeRef) - 2 * name, Row(TableIndex.TypeRef) - name);
        Move(TableIndex.TypeDef, 4, 4 + name);
        Move(TableIndex.Field, 2);
        Move(TableIndex.MethodDef, 8);
        Move(TableIndex.Param, 4);
        Move(TableIndex.MemberRef, Row(TableIndex.MemberRef) - blob - name);
        Move(TableIndex.Event, 2);
        Move(TableIndex.Property, 2);
        Move(TableIndex.ModuleRef, 0);
        Move(TableIndex.ImplMap, Row(TableIndex.ImplMap) - (reader.GetTableRowCount(TableIndex.ModuleRef) > ushort.MaxValue ? 4 : 2) - name);
        Move(TableIndex.Assembly, 16 + blob, 16 + blob + name);
        Move(TableIndex.AssemblyRef, 12 + blob, 12 + blob + name);
        Move(TableIndex.File, 4);
        Move(TableIndex.ExportedType, 8, 8 + name);
        Move(TableIndex.ManifestResource, 8);
        Move(TableIndex.GenericParam, Row(TableIndex.GenericParam) - name);

        void Move(TableIndex table, params ReadOnlySpan<int> columns)
        {
            for (var row = 0; row < reader.GetTableRowCount(table); row++)
            {
                foreach (var column in columns)
                {
                    var position = metadata + reader.GetTableMetadataOffset(table) + row * reader.GetTableRowSize(table) + column;
                    if (name == 2)
                        BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(position), (ushort)move(BinaryPrimitives.ReadUInt16LittleEndian(section.AsSpan(position))));
                    else
                        Write(section, position, move(Read(section, position)));
                }
            }
        }
    }
}
