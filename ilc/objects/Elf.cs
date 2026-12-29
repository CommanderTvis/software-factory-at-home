// Читает объектные файлы, которые пишет ILC: группы COMDAT, их содержимое и ссылки. Только ELF x64.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

/// <summary>Одинаково названные группы компоновщик сливает в одну, не сравнивая. Здесь они сравниваются.</summary>
internal sealed unsafe class Elf : IDisposable
{
    private readonly record struct Section(uint Type, ulong Flags, long Offset, long Size, uint Link, uint Info, int Name);

    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte* _data;
    private readonly long _length;
    private readonly Section[] _sections;
    private readonly int[] _relocations;
    private readonly long _symbols, _strings, _sectionNames;

    public string Path { get; }

    public Elf(string path)
    {
        Path = path;
        _length = new FileInfo(path).Length;
        _file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        _view = _file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref _data);
        if (_length < 64 || !Bytes(0, 5).SequenceEqual("\u007fELF\u0002"u8))
            throw new InvalidDataException($"{path}: не объектный файл ELF на 64 бита");
        var table = (long)Read64(40);
        // Секций больше 65280: настоящее число записано в нулевой секции.
        long count = Read16(60);
        if (count == 0)
            count = (long)Read64(table + 32);
        long names = Read16(62);
        if (names == 0xFFFF)
            names = Read32(table + 40);
        _sections = new Section[count];
        _relocations = new int[count];
        for (var i = 0; i < count; i++)
        {
            var at = table + i * 64L;
            _sections[i] = new(Read32(at + 4), Read64(at + 8), (long)Read64(at + 24), (long)Read64(at + 32), Read32(at + 40), Read32(at + 44), (int)Read32(at));
            if (_sections[i].Type == 4)
                _relocations[_sections[i].Info] = i;
            if (_sections[i].Type == 2)
            {
                _symbols = _sections[i].Offset;
                _strings = -1 - _sections[i].Link;
            }
        }
        if (_strings < 0)
            _strings = _sections[-1 - _strings].Offset;
        _sectionNames = _sections[names].Offset;
        Unit = FindUnit();
    }

    /// <summary>Приставка в именах того, что у каждого файла своё.</summary>
    private string Unit { get; }

    private string FindUnit()
    {
        const string known = "__typemanager_indirection";
        var table = _sections.First(section => section.Type == 2);
        for (uint i = 1; i < table.Size / 24; i++)
        {
            if (SymbolName(i) is var name && name.EndsWith(known, StringComparison.Ordinal))
                return name[..^known.Length];
        }
        throw new InvalidDataException($"{Path}: нет {known}, файл собран не ILC");
    }

    /// <summary>Имя группы и хеш всего, что компоновщик возьмёт вместе с ней.</summary>
    public IEnumerable<(string Name, UInt128 Hash, long Size)> Groups()
    {
        for (var i = 0; i < _sections.Length; i++)
        {
            if (_sections[i].Type != 17)
                continue;
            var name = SymbolName(_sections[i].Info);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            foreach (var member in Members(i))
                size += Append(hash, member, name.StartsWith("__TypeThreadStaticIndex", StringComparison.Ordinal));
            yield return (name, MemoryMarshal.Read<UInt128>(hash.GetHashAndReset()), size);
        }
    }

    /// <summary>То же содержимое словами: для показа различия.</summary>
    public string Describe(string group)
    {
        var text = new StringBuilder();
        for (var i = 0; i < _sections.Length; i++)
        {
            if (_sections[i].Type != 17 || SymbolName(_sections[i].Info) != group)
                continue;
            foreach (var member in Members(i))
            {
                var section = _sections[member];
                text.Append($"  {CString(_sectionNames + section.Name)} {section.Size} байт");
                if (section.Type != 8)
                    text.Append(' ').Append(Convert.ToHexString(Bytes(section.Offset, (int)Math.Min(section.Size, 160))));
                text.AppendLine();
                foreach (var line in Relocations(member))
                    text.AppendLine($"    +{line.Offset} вид {line.Type} {line.Symbol} {line.Addend:+0;-0;0}");
            }
        }
        return text.ToString();
    }

    private List<int> Members(int group)
    {
        var members = new List<int>();
        for (long at = 4; at < _sections[group].Size; at += 4)
        {
            var index = (int)Read32(_sections[group].Offset + at);
            // Таблица ссылок читается вместе со своей секцией.
            if (_sections[index].Type != 4)
                members.Add(index);
        }
        return members;
    }

    private long Append(IncrementalHash hash, int index, bool threadStatic)
    {
        var section = _sections[index];
        hash.AppendData(MemoryMarshal.AsBytes([section.Type, (uint)section.Flags, (uint)section.Size]));
        // Менеджер типов и номер в его таблице полей потока: пара цельная, подходит из любого файла.
        if (section.Type != 8 && section.Size > 0 && !threadStatic)
            hash.AppendData(Bytes(section.Offset, (int)section.Size));
        foreach (var (offset, type, symbol, addend) in Relocations(index))
        {
            hash.AppendData(MemoryMarshal.AsBytes([offset, type, addend]));
            hash.AppendData(Encoding.UTF8.GetBytes(symbol));
        }
        return section.Size;
    }

    private IEnumerable<(long Offset, long Type, string Symbol, long Addend)> Relocations(int index)
    {
        if (_relocations[index] == 0)
            yield break;
        var section = _sections[_relocations[index]];
        for (long at = 0; at < section.Size; at += 24)
        {
            var info = Read64(section.Offset + at + 8);
            var symbol = SymbolName((uint)(info >> 32));
            // Единственное разрешённое различие: у каждого файла свой менеджер типов и свои ячейки вызова через интерфейс, подходят любые.
            if (symbol.StartsWith(Unit, StringComparison.Ordinal))
                symbol = symbol[Unit.Length..];
            yield return ((long)Read64(section.Offset + at), (long)(info & 0xFFFFFFFF), symbol, (long)Read64(section.Offset + at + 16));
        }
    }

    private string SymbolName(uint index)
    {
        var at = _symbols + index * 24L;
        if ((Read8(at + 4) & 15) != 3)
            return CString(_strings + Read32(at));
        return "секция " + CString(_sectionNames + _sections[Read16(at + 6)].Name);
    }

    private string CString(long at)
    {
        var end = at;
        while (_data[end] != 0)
            end++;
        return Encoding.UTF8.GetString(_data + at, (int)(end - at));
    }

    private ReadOnlySpan<byte> Bytes(long at, int length) => at + length <= _length ? new(_data + at, length) : throw new InvalidDataException($"{Path}: чтение за концом файла");
    private byte Read8(long at) => _data[at];
    private ushort Read16(long at) => BinaryPrimitives.ReadUInt16LittleEndian(Bytes(at, 2));
    private uint Read32(long at) => BinaryPrimitives.ReadUInt32LittleEndian(Bytes(at, 4));
    private ulong Read64(long at) => BinaryPrimitives.ReadUInt64LittleEndian(Bytes(at, 8));

    public void Dispose()
    {
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _file.Dispose();
    }

    public sealed record Comparison(int Files, int Groups, int Shared, IReadOnlyList<(string Name, string First, string Second)> Different);

    /// <summary>Сравнивает одноимённые группы всех файлов между собой.</summary>
    public static Comparison Compare(IReadOnlyList<string> files)
    {
        var seen = new ConcurrentDictionary<string, (UInt128 Hash, int File)>();
        var shared = new ConcurrentDictionary<string, byte>();
        var different = new ConcurrentDictionary<string, (string, string)>();
        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, index =>
        {
            using var elf = new Elf(files[index]);
            foreach (var (name, hash, _) in elf.Groups())
            {
                var first = seen.GetOrAdd(name, (hash, index));
                if (first.File == index)
                    continue;
                shared.TryAdd(name, 0);
                if (first.Hash != hash)
                    different.TryAdd(name, (files[first.File], files[index]));
            }
        });
        return new(files.Count, seen.Count, shared.Count, [.. different.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (pair.Key, pair.Value.Item1, pair.Value.Item2))]);
    }
}
