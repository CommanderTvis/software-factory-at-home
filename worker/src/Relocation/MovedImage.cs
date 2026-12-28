using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Sfah.Worker;

/// <summary>Чем сборка на новом месте отличается от прежней.</summary>
/// <param name="From">Прежнее место.</param>
/// <param name="To">Новое место.</param>
/// <param name="FileHashes">Хеш прежнего пути исходника по хешу, который он даёт на новом месте. Они входят в имена file-типов.</param>
/// <param name="Strings">Строковые константы, которые здесь другие: по прежней — новая.</param>
/// <param name="Bodies">Новые смещения от начала метода для методов, текст которых сдвинулся: по имени типа и имени метода.</param>
/// <param name="Key">Ключ подписи, если сборку подписывает компилятор.</param>
internal sealed record ImageChanges(Places From, Places To, Func<string, string?> FileHashes, PdbChanges Pdb,
    IReadOnlyDictionary<string, string> Strings, IReadOnlyDictionary<(string Type, string Method), Func<int, int>> Bodies, RSAParameters? Key);

/// <summary>
/// Переписывает сборку, которую записал <c>PeWriter</c>, для другого worktree. Меняются отладочная папка, имена file-типов, версия
/// с хешем коммита, MVID, отметка времени и подпись. Длина пути к PDB другая, поэтому всё, что лежит за ней, раскладывается заново
/// по правилам <c>ManagedTextSection</c> и <c>PEBuilder</c>.
/// </summary>
internal static partial class MovedImage
{
    private const int NameTableSize = 14;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Serialize")]
    private static extern void Serialize(DebugDirectoryBuilder directory, BlobBuilder builder, SectionLocation location, int offset);

    /// <param name="pdb">Прежний отдельный PDB или null.</param>
    /// <exception cref="NotMovableException">Точный результат получить нельзя.</exception>
    public static (byte[] Image, byte[]? Pdb) Move(byte[] image, byte[]? pdb, ImageChanges changes)
    {
        using var pe = new PEReader(AsImmutable(image));
        var headers = pe.PEHeaders;
        var reader = pe.GetMetadataReader();
        var optional = headers.PEHeader!;
        var cor = headers.CorHeader!;
        var textIndex = headers.GetContainingSectionIndex(cor.MetadataDirectory.RelativeVirtualAddress);
        var text = headers.SectionHeaders[textIndex];

        var debugOffset = optional.DebugTableDirectory.RelativeVirtualAddress - text.VirtualAddress;
        var entries = pe.ReadDebugDirectory();
        if (optional.DebugTableDirectory.Size == 0)
            throw new NotMovableException("в сборке нет отладочной папки");
        var debugEnd = debugOffset + optional.DebugTableDirectory.Size + entries.Sum(entry => entry.DataSize);
        var prefix = image.AsSpan(text.PointerToRawData, debugOffset).ToArray();
        MoveMetadata(prefix, reader, cor, text, changes);
        var growth = 0;
        if (changes.From != changes.To)
            (prefix, growth) = MoveStrings(prefix, pe, reader, text, changes);

        var (directory, movedPdb) = MoveDebugDirectory(pe, entries, reader, pdb, changes);
        var debug = new BlobBuilder();
        Serialize(directory, debug, new SectionLocation(text.VirtualAddress, text.PointerToRawData), debugOffset + growth);

        // Таблица импорта и заглушка запуска есть только у сборок для любой платформы и x86.
        var hasStub = optional.ImportTableDirectory.Size != 0;
        var is32Bit = optional.Magic == PEMagic.PE32;
        var tail = new MemoryStream();
        tail.Write(prefix);
        foreach (var blob in debug.GetBlobs())
            tail.Write(blob.GetBytes());
        var importOffset = (int)tail.Length;
        var shift = importOffset - debugEnd;
        var oldEnd = debugEnd;
        if (hasStub)
        {
            var importSize = optional.ImportTableDirectory.Size - 13 + NameTableSize;
            var table = image.AsSpan(text.PointerToRawData + debugEnd, importSize).ToArray();
            foreach (var offset in new[] { 0, 12, 40 })
                Add(table, offset, shift);
            tail.Write(table);
            var alignment = is32Bit ? 4 : 8;
            var stub = is32Bit ? 8 : 16;
            oldEnd = Align(debugEnd + importSize, alignment) + stub;
            Pad(tail, alignment);
            tail.Write(image.AsSpan(text.PointerToRawData + oldEnd - stub, stub));
        }
        var entryPoint = hasStub ? text.VirtualAddress + (int)tail.Length - (is32Bit ? 6 : 10) : 0;
        if (text.VirtualSize > oldEnd)
        {
            // Начальные значения полей лежат последними.
            var oldFields = Align(oldEnd, 8);
            Pad(tail, 8);
            MoveFieldAddresses(tail, reader, cor, text, (int)tail.Length - oldFields);
            tail.Write(image.AsSpan(text.PointerToRawData + oldFields, text.VirtualSize - oldFields));
        }
        var content = tail.ToArray();
        if (hasStub)
            Add(content, 0, shift);

        var result = Assemble(image, headers, textIndex, content, entryPoint, optional.DebugTableDirectory.RelativeVirtualAddress + growth, hasStub ? importOffset : null, changes);
        Identify(result, changes.Key);
        return (result, movedPdb);
    }

    private static ImmutableArray<byte> AsImmutable(byte[] image) => ImmutableCollectionsMarshal.AsImmutableArray(image);

    private static int Align(int position, int alignment) => (position + alignment - 1) & ~(alignment - 1);

    private static void Pad(MemoryStream stream, int alignment)
    {
        while (stream.Length % alignment != 0)
            stream.WriteByte(0);
    }

    private static int Read(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);

    private static void Write(Span<byte> bytes, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes[offset..], value);

    private static void Add(Span<byte> bytes, int offset, int shift) => Write(bytes, offset, Read(bytes, offset) + shift);

    /// <summary>Имена file-типов и хеш коммита. Длина у них постоянная, поэтому куч и таблиц замена не сдвигает.</summary>
    private static void MoveMetadata(byte[] section, MetadataReader reader, CorHeader cor, SectionHeader text, ImageChanges changes)
    {
        var metadata = cor.MetadataDirectory.RelativeVirtualAddress - text.VirtualAddress;
        Span<byte> Heap(HeapIndex index) => section.AsSpan(metadata + reader.GetHeapMetadataOffset(index), reader.GetHeapSize(index));

        if (changes.From.Commit != changes.To.Commit)
        {
            if (Heap(HeapIndex.UserString).IndexOf(Encoding.Unicode.GetBytes(changes.From.Commit)) >= 0 || Heap(HeapIndex.String).IndexOf(Encoding.UTF8.GetBytes(changes.From.Commit)) >= 0)
                throw new NotMovableException("хеш коммита попал в код");
            Replace(Heap(HeapIndex.Blob), Encoding.UTF8.GetBytes(changes.From.Commit), Encoding.UTF8.GetBytes(changes.To.Commit));
        }

        var strings = Heap(HeapIndex.String);
        var isRenamed = false;
        foreach (var hash in FindFileHashes(strings))
        {
            var moved = changes.FileHashes(hash) ?? throw new NotMovableException("file-тип из неизвестного файла");
            if (moved == hash)
                continue;
            isRenamed = true;
            Replace(strings, Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(moved));
            Replace(Heap(HeapIndex.Blob), Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(moved));
        }
        if (isRenamed)
            CheckOrder(strings);
    }

    /// <summary>Есть ли путь в коде и метаданных. Ресурсы не в счёт: они одинаковы, иначе и ключ был бы другим.</summary>
    public static bool HasPath(byte[] image, Places place) => MentionsAny(CodeOf(image), place);

    /// <summary>Есть ли там ещё и строка с хешем коммита. Версия с хешем есть всегда, но она в атрибуте, а строки атрибутов — в UTF-8.</summary>
    public static bool HasConstantPlace(byte[] image, Places place) =>
        CodeOf(image) is var code && (MentionsAny(code, place) || place.Commit.Length > 0 && code.IndexOf(Encoding.Unicode.GetBytes(place.Commit)) >= 0);

    /// <summary>Начало секции до конца метаданных.</summary>
    private static ReadOnlySpan<byte> CodeOf(byte[] image)
    {
        var headers = new PEHeaders(new MemoryStream(image));
        var metadata = headers.CorHeader!.MetadataDirectory;
        var text = headers.SectionHeaders[headers.GetContainingSectionIndex(metadata.RelativeVirtualAddress)];
        return image.AsSpan(text.PointerToRawData, metadata.RelativeVirtualAddress - text.VirtualAddress + metadata.Size);
    }

    private static bool MentionsAny(ReadOnlySpan<byte> bytes, Places place)
    {
        foreach (var folder in place.Folders)
        {
            if (Mentions(bytes, folder))
                return true;
        }
        return false;
    }

    private static bool Mentions(ReadOnlySpan<byte> bytes, string text) =>
        bytes.IndexOf(Encoding.UTF8.GetBytes(text)) >= 0 || bytes.IndexOf(Encoding.Unicode.GetBytes(text)) >= 0;

    private static void Replace(Span<byte> bytes, ReadOnlySpan<byte> from, ReadOnlySpan<byte> to)
    {
        for (int found; (found = bytes.IndexOf(from)) >= 0; bytes = bytes[(found + from.Length)..])
            to.CopyTo(bytes[found..]);
    }

    /// <summary>Хеши путей из имён file-типов: <c>&lt;Файл&gt;F&lt;64 цифры&gt;__Имя</c>.</summary>
    public static HashSet<string> FindFileHashes(ReadOnlySpan<byte> bytes)
    {
        const int Length = 64;
        var found = new HashSet<string>(StringComparer.Ordinal);
        for (int next; (next = bytes.IndexOf(">F"u8)) >= 0; bytes = bytes[(next + 2)..])
        {
            var rest = bytes[(next + 2)..];
            if (rest.Length > Length + 2 && rest[Length] == '_' && rest[Length + 1] == '_' && rest[..Length].IndexOfAnyExcept("0123456789ABCDEF"u8) < 0)
                found.Add(Encoding.ASCII.GetString(rest[..Length]));
        }
        return found;
    }

    /// <summary>Куча строк отсортирована с конца строки. Новые имена обязаны остаться на тех же местах.</summary>
    private static void CheckOrder(ReadOnlySpan<byte> heap)
    {
        string? previous = null;
        heap = heap[1..];
        for (int end; (end = heap.IndexOf((byte)0)) > 0; heap = heap[(end + 1)..])
        {
            var current = Encoding.UTF8.GetString(heap[..end]);
            if (previous is not null && !IsBefore(previous, current))
                throw new NotMovableException("порядок имён file-типов зависит от пути");
            previous = current;
        }

        static bool IsBefore(string x, string y)
        {
            for (int i = x.Length - 1, j = y.Length - 1; i >= 0 && j >= 0; i--, j--)
            {
                if (x[i] != y[j])
                    return x[i] < y[j];
            }
            // Одна строка — конец другой. Тогда они занимали бы одно место.
            return false;
        }
    }

    private static (DebugDirectoryBuilder Directory, byte[]? Pdb) MoveDebugDirectory(
        PEReader pe, ImmutableArray<DebugDirectoryEntry> entries, MetadataReader reader, byte[]? pdb, ImageChanges changes)
    {
        (BlobBuilder Content, BlobContentId Id, ImmutableArray<byte> Hash)? moved = null;
        var algorithm = new HashAlgorithmName(entries.Where(entry => entry.Type == DebugDirectoryEntryType.PdbChecksum)
            .Select(entry => pe.ReadPdbChecksumDebugDirectoryData(entry).AlgorithmName).FirstOrDefault("SHA256"));
        var embedded = entries.Where(entry => entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb).ToList();
        if (pdb is not null || embedded.Count > 0)
        {
            using var provider = pdb is not null ? MetadataReaderProvider.FromPortablePdbImage(AsImmutable(pdb)) : pe.ReadEmbeddedPortablePdbDebugDirectoryData(embedded[0]);
            var rows = Enumerable.Range(0, MetadataTokens.TableCount)
                .Select(table => table <= (int)TableIndex.GenericParamConstraint ? reader.GetTableRowCount((TableIndex)table) : 0).ToImmutableArray();
            var found = new HashSet<(string, string)>();
            moved = MovedPdb.Move(provider.GetMetadataReader(), changes.Pdb, method =>
            {
                if (changes.Bodies.Count == 0)
                    return null;
                var name = SourceOf(reader, method);
                if (!changes.Bodies.TryGetValue(name, out var offsets))
                    return null;
                found.Add(name);
                return offsets;
            }, rows, algorithm);
            if (found.Count != changes.Bodies.Count)
                throw new NotMovableException("сдвинувшийся метод не найден в сборке");
        }

        var directory = new DebugDirectoryBuilder();
        foreach (var entry in entries)
        {
            switch (entry.Type)
            {
                case DebugDirectoryEntryType.CodeView when moved is not null && entry.IsPortableCodeView:
                    directory.AddCodeViewEntry(changes.From.MoveTo(changes.To, pe.ReadCodeViewDebugDirectoryData(entry).Path), moved.Value.Id, entry.MajorVersion);
                    break;
                case DebugDirectoryEntryType.PdbChecksum when moved is not null:
                    directory.AddPdbChecksumEntry(algorithm.Name!, moved.Value.Hash);
                    break;
                case DebugDirectoryEntryType.Reproducible:
                    directory.AddReproducibleEntry();
                    break;
                case DebugDirectoryEntryType.EmbeddedPortablePdb:
                    // Сжатый результат зависит от того, какими частями подан PDB, поэтому подаётся он сам, а не его копия.
                    directory.AddEmbeddedPortablePdbEntry(moved!.Value.Content, entry.MajorVersion);
                    break;
                default:
                    throw new NotMovableException($"запись {entry.Type} в отладочной папке");
            }
        }
        return (directory, pdb is null ? null : moved?.Content.ToArray());
    }

    private static void MoveFieldAddresses(MemoryStream section, MetadataReader reader, CorHeader cor, SectionHeader text, int shift)
    {
        var table = cor.MetadataDirectory.RelativeVirtualAddress - text.VirtualAddress + reader.GetTableMetadataOffset(TableIndex.FieldRva);
        for (var row = 0; row < reader.GetTableRowCount(TableIndex.FieldRva); row++)
            Add(section.GetBuffer(), table + row * reader.GetTableRowSize(TableIndex.FieldRva), shift);
    }

    /// <summary>Заголовки и секции с новыми адресами. Порядок секций: .mvid у ссылочной сборки, .text, .rsrc, .reloc.</summary>
    private static byte[] Assemble(
        byte[] image, PEHeaders headers, int textIndex, byte[] text, int entryPoint, int debugTable, int? importOffset, ImageChanges changes)
    {
        var optional = headers.PEHeader!;
        var result = new MemoryStream();
        result.Write(image, 0, optional.SizeOfHeaders);
        var header = headers.PEHeaderStartOffset;
        var directories = header + (optional.Magic == PEMagic.PE32 ? 96 : 112);
        var (nextAddress, nextPointer) = (headers.SectionHeaders[0].VirtualAddress, headers.SectionHeaders[0].PointerToRawData);
        var (code, data, firstData) = (0, 0, 0);
        for (var index = 0; index < headers.SectionHeaders.Length; index++)
        {
            var old = headers.SectionHeaders[index];
            var section = index == textIndex ? text : image.AsSpan(old.PointerToRawData, old.VirtualSize).ToArray();
            if (old.Name == ".rsrc")
            {
                // Описание версии повторяет строки атрибутов, и перед каждой стоит её длина. Собрать его заново умеет только компилятор.
                if (changes.From.Folders.Except(changes.To.Folders).Any(folder => CountOf(section, folder) > 0))
                    throw new NotMovableException("путь worktree в описании версии");
                if (changes.From.Commit != changes.To.Commit)
                    Replace(section, Encoding.Unicode.GetBytes(changes.From.Commit), Encoding.Unicode.GetBytes(changes.To.Commit));
                MoveResources(section, 0, nextAddress - old.VirtualAddress);
                Write(result.GetBuffer(), directories + 16, nextAddress);
            }
            else if (old.Name == ".reloc")
            {
                Write(section, 0, (entryPoint + 2) / 0x1000 * 0x1000);
                BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(8), (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(section.AsSpan(8)) & 0xF000 | (entryPoint + 2) % 0x1000));
                Write(result.GetBuffer(), directories + 40, nextAddress);
            }
            else if (index != textIndex && old.Name != ".mvid")
            {
                throw new NotMovableException($"секция {old.Name}");
            }

            var size = Align(section.Length, optional.FileAlignment);
            var row = headers.PEHeaderStartOffset + headers.CoffHeader.SizeOfOptionalHeader + index * 40;
            foreach (var (offset, value) in new[] { (8, section.Length), (12, nextAddress), (16, size), (20, nextPointer) })
                Write(result.GetBuffer(), row + offset, value);
            if ((old.SectionCharacteristics & SectionCharacteristics.ContainsCode) != 0)
                code += size;
            if ((old.SectionCharacteristics & SectionCharacteristics.ContainsInitializedData) != 0)
            {
                data += size;
                firstData = firstData == 0 ? nextAddress : firstData;
            }
            result.Position = nextPointer;
            result.Write(section);
            Pad(result, optional.FileAlignment);
            nextAddress = Align(nextAddress + section.Length, optional.SectionAlignment);
            nextPointer += size;
        }

        var bytes = result.ToArray();
        Write(bytes, header + 4, code);
        Write(bytes, header + 8, data);
        Write(bytes, header + 16, entryPoint);
        if (optional.Magic == PEMagic.PE32)
            Write(bytes, header + 24, firstData);
        Write(bytes, header + 56, nextAddress);
        if (importOffset is { } import)
            Write(bytes, directories + 8, headers.SectionHeaders[textIndex].VirtualAddress + import);
        Write(bytes, directories + 48, debugTable);
        return bytes;
    }

    /// <summary>Листья дерева ресурсов хранят адреса в образе.</summary>
    private static void MoveResources(byte[] section, int directory, int shift)
    {
        if (shift == 0)
            return;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(section.AsSpan(directory + 12)) + BinaryPrimitives.ReadUInt16LittleEndian(section.AsSpan(directory + 14));
        for (var index = 0; index < count; index++)
        {
            var child = Read(section, directory + 16 + index * 8 + 4);
            if (child < 0)
                MoveResources(section, child & int.MaxValue, shift);
            else
                Add(section, child, shift);
        }
    }

    /// <summary>MVID и отметка времени — хеш всего остального, подпись и контрольная сумма считаются после них.</summary>
    private static void Identify(byte[] image, RSAParameters? key)
    {
        using var pe = new PEReader(AsImmutable(image));
        var (headers, reader) = (pe.PEHeaders, pe.GetMetadataReader());
        var cor = headers.CorHeader!;
        var text = headers.SectionHeaders[headers.GetContainingSectionIndex(cor.MetadataDirectory.RelativeVirtualAddress)];
        var checksum = headers.PEHeaderStartOffset + 64;
        var stamp = headers.CoffHeaderStartOffset + 4;
        var metadata = text.PointerToRawData + cor.MetadataDirectory.RelativeVirtualAddress - text.VirtualAddress;
        var mvids = new List<int> { metadata + reader.GetHeapMetadataOffset(HeapIndex.Guid) + (MetadataTokens.GetHeapOffset(reader.GetModuleDefinition().Mvid) - 1) * 16 };
        if (headers.SectionHeaders.FirstOrDefault(section => section.Name == ".mvid") is { PointerToRawData: > 0 } section)
            mvids.Add(section.PointerToRawData);
        var signature = cor.StrongNameSignatureDirectory;
        var signed = signature.Size == 0 ? default : new Range(text.PointerToRawData + signature.RelativeVirtualAddress - text.VirtualAddress, text.PointerToRawData + signature.RelativeVirtualAddress - text.VirtualAddress + signature.Size);

        Write(image, checksum, 0);
        Write(image, stamp, 0);
        image.AsSpan(signed).Clear();
        foreach (var mvid in mvids)
            image.AsSpan(mvid, 16).Clear();
        var id = BlobContentId.FromHash(SHA256.HashData(image));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(stamp), id.Stamp);
        foreach (var mvid in mvids)
            id.Guid.TryWriteBytes(image.AsSpan(mvid));

        if (signature.Size == 0 || (cor.Flags & CorFlags.StrongNameSigned) == 0 || key is not { } parameters)
            return;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(image.AsSpan(0, headers.PEHeaderStartOffset + headers.CoffHeader.SizeOfOptionalHeader + headers.SectionHeaders.Length * 40));
        hash.AppendData(image.AsSpan(headers.PEHeader!.SizeOfHeaders..signed.Start.Value));
        hash.AppendData(image.AsSpan(signed.End.Value..));
        using var rsa = RSA.Create();
        rsa.ImportParameters(parameters);
        var value = rsa.SignHash(hash.GetHashAndReset(), HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
        Array.Reverse(value);
        value.CopyTo(image.AsSpan(signed));
        Write(image, checksum, Checksum(image));
    }

    /// <summary>Контрольная сумма образа, пока её собственное поле равно нулю.</summary>
    private static int Checksum(ReadOnlySpan<byte> image)
    {
        uint sum = 0;
        for (var position = 0; position < image.Length; position += 2)
        {
            sum += position + 1 < image.Length ? BinaryPrimitives.ReadUInt16LittleEndian(image[position..]) : image[position];
            sum = (sum >> 16) + (ushort)sum;
        }
        return (int)(sum + (uint)image.Length);
    }

    public static ReferenceStamp GetStamp(string path)
    {
        using var pe = new PEReader(File.OpenRead(path));
        var reader = pe.GetMetadataReader();
        return new ReferenceStamp(pe.PEHeaders.CoffHeader.TimeDateStamp, pe.PEHeaders.PEHeader!.SizeOfImage, reader.GetGuid(reader.GetModuleDefinition().Mvid));
    }

    /// <summary>
    /// Стоит ли путь worktree только в атрибутах самой сборки. Зависимый проект их не читает, а вот константу он подставит в свой код, атрибут
    /// члена может попасть в его предупреждение, а генератор с путём в теле метода выполнится.
    /// </summary>
    public static bool HidesPath(byte[] image, Places place)
    {
        using var pe = new PEReader(AsImmutable(image));
        var reader = pe.GetMetadataReader();
        var content = pe.GetMetadata().GetContent().AsSpan();
        int Count(ReadOnlySpan<byte> bytes)
        {
            var count = 0;
            foreach (var folder in place.Folders)
                count += CountOf(bytes, folder);
            return count;
        }
        var all = Count(content);
        if (all == 0)
            return false;
        var others = reader.CustomAttributes.Select(reader.GetCustomAttribute).Where(attribute => attribute.Parent.Kind != HandleKind.AssemblyDefinition).Select(attribute => attribute.Value).ToHashSet();
        return all == reader.GetAssemblyDefinition().GetCustomAttributes().Select(handle => reader.GetCustomAttribute(handle).Value).Distinct().Where(value => !others.Contains(value))
            .Sum(value => Count(reader.GetBlobBytes(value)));
    }

    /// <summary>
    /// Хеш сборки без того, что зависит от места: MVID, отметки времени, отладочной папки, подписи, имён file-типов и хеша коммита.
    /// У сборок с равным хешем зависимый проект видит одно и то же.
    /// </summary>
    /// <param name="fileHashes">Общее для всех мест имя вместо хеша пути.</param>
    public static string GetIdentity(byte[] image, Places place, Func<string, string?> fileHashes)
    {
        using var pe = new PEReader(AsImmutable(image));
        var (headers, reader) = (pe.PEHeaders, pe.GetMetadataReader());
        var cor = headers.CorHeader!;
        var text = headers.SectionHeaders[headers.GetContainingSectionIndex(cor.MetadataDirectory.RelativeVirtualAddress)];
        var metadata = text.PointerToRawData + cor.MetadataDirectory.RelativeVirtualAddress - text.VirtualAddress;
        var content = image.AsSpan(metadata, cor.MetadataDirectory.Size).ToArray();
        content.AsSpan(reader.GetHeapMetadataOffset(HeapIndex.Guid) + (MetadataTokens.GetHeapOffset(reader.GetModuleDefinition().Mvid) - 1) * 16, 16).Clear();
        for (var row = 0; row < reader.GetTableRowCount(TableIndex.FieldRva); row++)
            content.AsSpan(reader.GetTableMetadataOffset(TableIndex.FieldRva) + row * reader.GetTableRowSize(TableIndex.FieldRva), 4).Clear();
        if (place.Commit.Length > 0)
            Replace(content, Encoding.UTF8.GetBytes(place.Commit), new byte[place.Commit.Length]);
        foreach (var found in FindFileHashes(content))
        {
            if (fileHashes(found) is { } common)
                Replace(content, Encoding.ASCII.GetBytes(found), Encoding.ASCII.GetBytes(common));
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(BitConverter.GetBytes((int)headers.CoffHeader.Machine));
        hash.AppendData(BitConverter.GetBytes((int)headers.CoffHeader.Characteristics));
        // Код лежит между заголовком .NET и метаданными, ресурсы — сразу за ними.
        hash.AppendData(image.AsSpan((headers.CorHeaderStartOffset + 72)..metadata));
        hash.AppendData(content);
        hash.AppendData(BitConverter.GetBytes((int)cor.Flags));
        hash.AppendData(pe.GetSectionData(cor.ResourcesDirectory.Size == 0 ? text.VirtualAddress : cor.ResourcesDirectory.RelativeVirtualAddress).GetContent(0, cor.ResourcesDirectory.Size).AsSpan());
        // Начальные значения полей лежат в конце секции подряд, поэтому хватает самого раннего адреса.
        var fields = Enumerable.Range(0, reader.GetTableRowCount(TableIndex.FieldRva))
            .Select(row => Read(image, metadata + reader.GetTableMetadataOffset(TableIndex.FieldRva) + row * reader.GetTableRowSize(TableIndex.FieldRva))).ToList();
        if (fields.Count > 0)
            hash.AppendData(image.AsSpan((text.PointerToRawData + fields.Min() - text.VirtualAddress)..(text.PointerToRawData + text.VirtualSize)));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
