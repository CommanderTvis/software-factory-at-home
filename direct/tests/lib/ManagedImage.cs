// Управляемый код готового исполняемого файла NativeAOT: для каждого тела — адреса, LSDA и команды раскрутки.
// Всё берётся из .eh_frame, поэтому подходит любой файл, даже без символов.

using System.Buffers.Binary;
using System.Text;

namespace Sfah.Direct.Tests;

/// <summary>Одно тело: метод или его funclet.</summary>
internal sealed record Body(ulong Start, int Length, ulong Lsda, ulong Cfi, int CfiLength, ulong CieCfi, int CieCfiLength)
{
    /// <summary>0 — сам метод, 1 — обработчик, 2 — фильтр.</summary>
    public int Kind;
    /// <summary>Биты UBF_* из LSDA.</summary>
    public byte Flags;
    /// <summary>Адрес GC info; у funclet — 0.</summary>
    public ulong GcInfo;
}

internal sealed class ManagedImage
{
    private readonly byte[] _file;
    private readonly List<(ulong Address, ulong Offset, ulong Size)> _segments = [];
    public readonly List<Body> Bodies = [];

    public ManagedImage(string path)
    {
        _file = File.ReadAllBytes(path);
        if (_file.Length < 64 || BinaryPrimitives.ReadUInt32BigEndian(_file) != 0x7F454C46)
            throw new InvalidDataException($"{path}: не ELF");
        ulong headers = U64(32), sections = U64(40);
        for (int i = 0; i < U16(56); i++)
        {
            ulong at = headers + (ulong)(i * U16(54));
            if (U32(at) == 1)
                _segments.Add((U64(at + 16), U64(at + 8), U64(at + 32)));
        }
        ulong names = U64(sections + (ulong)(U16(62) * 64) + 24);
        (ulong Address, ulong Size) Section(string name)
        {
            for (int i = 0; i < U16(60); i++)
            {
                ulong at = sections + (ulong)(i * 64);
                ulong text = names + U32(at);
                if (Encoding.ASCII.GetString(_file, (int)text, name.Length) == name && _file[(int)text + name.Length] == 0)
                    return (U64(at + 16), U64(at + 32));
            }
            throw new InvalidDataException($"{path}: нет раздела {name}");
        }

        var code = Section("__managedcode");
        var hdr = Section(".eh_frame_hdr");
        ReadOnlySpan<byte> table = At(hdr.Address, (int)hdr.Size);
        if (table[1] != 0x1B || table[2] != 0x03 || table[3] != 0x3B)
            throw new InvalidDataException("неожиданный вид .eh_frame_hdr");
        int count = BinaryPrimitives.ReadInt32LittleEndian(table[8..]);
        for (int i = 0; i < count; i++)
        {
            ulong start = hdr.Address + (ulong)BinaryPrimitives.ReadInt32LittleEndian(table[(12 + i * 8)..]);
            if (start < code.Address || start >= code.Address + code.Size)
                continue;
            ulong fde = hdr.Address + (ulong)BinaryPrimitives.ReadInt32LittleEndian(table[(16 + i * 8)..]);
            Bodies.Add(ReadFde(fde));
        }
    }

    private Body ReadFde(ulong fde)
    {
        int length = I32(fde);
        ulong cie = fde + 4 - (ulong)I32(fde + 4);
        // CIE: версия, строка дополнений, множители, регистр возврата, длина дополнений
        int cieLength = I32(cie);
        ulong at = cie + 9;
        string augmentation = "";
        for (byte c; (c = Byte(at++)) != 0;)
            augmentation += (char)c;
        if (Leb(ref at) != 1 || Leb(ref at) != 0x78 || Leb(ref at) != 16)
            throw new InvalidDataException("неожиданные множители CIE");
        bool lsda = false;
        ulong cieData = Leb(ref at);
        ulong cieCfi = at + cieData;
        foreach (char c in augmentation)
        {
            if (c == 'P')
            {
                byte kind = Byte(at++);
                at += (kind & 0x0F) is 3 or 11 ? 4u : 8u;
            }
            else if (c is 'L' or 'R')
            {
                if ((Byte(at++) & 0x7F) != 0x1B)
                    throw new InvalidDataException("неожиданный вид адреса в CIE");
                lsda |= c == 'L';
            }
        }

        ulong start = fde + 8 + (ulong)(long)I32(fde + 8);
        int size = I32(fde + 12);
        at = fde + 16;
        ulong data = Leb(ref at);
        ulong lsdaAddress = lsda ? at + (ulong)(long)I32(at) : 0;
        at += data;
        var body = new Body(start, size, lsdaAddress, at, (int)(fde + 4 + (ulong)length - at),
            cieCfi, (int)(cie + 4 + (ulong)cieLength - cieCfi));
        if (lsdaAddress != 0)
        {
            body.Flags = Byte(lsdaAddress);
            body.Kind = body.Flags & 3;
            if (body.Kind == 0)
                body.GcInfo = lsdaAddress + 1 + ((body.Flags & 0x10) != 0 ? 4u : 0) + ((body.Flags & 4) != 0 ? 4u : 0);
        }
        return body;
    }

    /// <summary>До length байтов с адреса; у конца сегмента может быть меньше.</summary>
    public ReadOnlySpan<byte> At(ulong address, int length)
    {
        foreach (var (start, offset, size) in _segments)
        {
            if (address >= start && address < start + size)
                return _file.AsSpan((int)(address - start + offset), (int)Math.Min((ulong)length, start + size - address));
        }
        throw new InvalidDataException($"адрес {address:x} вне файла");
    }

    public ulong Leb(ref ulong at)
    {
        ulong value = 0;
        for (int shift = 0; ; shift += 7)
        {
            byte part = Byte(at++);
            value |= (ulong)(part & 0x7F) << shift;
            if (part < 0x80)
                return value;
        }
    }

    public byte Byte(ulong address) => At(address, 1)[0];
    public int I32(ulong address) => BinaryPrimitives.ReadInt32LittleEndian(At(address, 4));

    private ushort U16(ulong at) => BinaryPrimitives.ReadUInt16LittleEndian(_file.AsSpan((int)at));
    private uint U32(ulong at) => BinaryPrimitives.ReadUInt32LittleEndian(_file.AsSpan((int)at));
    private ulong U64(ulong at) => BinaryPrimitives.ReadUInt64LittleEndian(_file.AsSpan((int)at));
}
