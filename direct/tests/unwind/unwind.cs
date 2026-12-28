#!/usr/bin/env dotnet
// Проверка описания прологов: читаем пролог каждого тела готового файла NativeAOT, описываем его
// своим UnwindEncoder, переводим в DWARF по правилам ILC и сверяем с тем, что записано в .eh_frame.
//   dotnet run --file direct/tests/unwind/unwind.cs -- <файлы>
#:property LangVersion=preview
#:property PublishAot=false
#:property Nullable=disable
#:property NoWarn=CS0649
#:property AllowUnsafeBlocks=true
#:include ../../compiler/Jit/Asm/Operands.cs
#:include ../../compiler/Jit/Unwind/UnwindEncoder.cs
#:include ../lib/ManagedImage.cs

using System.Buffers.Binary;

using Sfah.Direct;
using Sfah.Direct.Tests;

if (args.Length == 0)
{
    Console.WriteLine("unwind: нужен хотя бы один файл NativeAOT");
    return 2;
}
int bad = 0;
foreach (string path in args)
    bad += Check(path);
Console.WriteLine(bad == 0 ? "unwind: всё сходится" : $"unwind: расхождений {bad}");
return bad == 0 ? 0 : 1;

static int Check(string path)
{
    var image = new ManagedImage(path);
    var encoder = new UnwindEncoder();
    int bad = 0, methods = 0, funclets = 0, framed = 0, probed = 0, empty = 0, foreign = 0;
    foreach (Body body in image.Bodies)
    {
        // Без LSDA — ассемблерные заглушки среды, их прологи не наши
        if (body.Lsda == 0)
        {
            foreign++;
            continue;
        }
        var cie = image.At(body.CieCfi, body.CieCfiLength).TrimEnd((byte)0);
        var expected = image.At(body.Cfi, body.CfiLength).TrimEnd((byte)0);
        string problem = null;
        if (!cie.SequenceEqual(new byte[] { 0x0C, 7, 8, 0x90, 1 }))
            problem = "другое начальное состояние: " + Convert.ToHexString(cie);
        encoder.Reset();
        try
        {
            int end = Last(expected);
            var code = image.At(body.Start, Math.Min(end + 16, body.Length));
            Walk(code, end, encoder, ref framed, ref probed);
            byte[] actual = ToDwarf(encoder.Finish());
            if (!expected.SequenceEqual(((ReadOnlySpan<byte>)actual).TrimEnd((byte)0)))
                problem ??= $"ждали {Convert.ToHexString(expected)}, получили {Convert.ToHexString(actual)}; код {Convert.ToHexString(code)}";
        }
        catch (Exception e)
        {
            problem ??= e.Message;
        }
        if (body.Kind == 0) methods++; else funclets++;
        if (expected.Length == 0) empty++;
        if (problem != null && ++bad <= 10)
            Console.WriteLine($"{body.Start:x}: {problem}");
    }
    Console.WriteLine($"{Path.GetFileName(path)}: методов {methods}, funclet {funclets}, расхождений {bad}; с регистром кадра {framed}, "
        + $"с проверкой стека {probed}, без кадра {empty}, чужих тел {foreign}");
    return bad;
}

// Смещение последней описанной инструкции
static int Last(ReadOnlySpan<byte> cfi)
{
    int offset = 0;
    for (int i = 0; i < cfi.Length;)
    {
        byte op = cfi[i++];
        if (op >> 6 == 1) offset += op & 0x3F;
        else if (op == 2) offset += cfi[i++];
        else if (op >> 6 == 2 || op is 0x0D or 0x0E) while (cfi[i++] >= 0x80) { }
        else throw new InvalidDataException($"команда DWARF {op:x2}");
    }
    return offset;
}

// Разбор пролога RyuJIT до смещения end
static void Walk(ReadOnlySpan<byte> code, int end, UnwindEncoder to, ref int framed, ref int probed)
{
    int probe = 0;
    for (int at = 0; at < end;)
    {
        var c = code[at..];
        if (c[0] is >= 0x50 and <= 0x57)
            to.Push(at += 1, (Reg)(c[0] - 0x50));
        else if (c[0] == 0x41 && c[1] is >= 0x50 and <= 0x57)
            to.Push(at += 2, (Reg)(c[1] - 0x48));
        else if (c[0] == 0x48 && c[1] == 0x83 && c[2] == 0xEC)
            to.Alloc(at += 4, c[3]);
        else if (c[0] == 0x48 && c[1] == 0x81 && c[2] == 0xEC)
            to.Alloc(at += 7, BinaryPrimitives.ReadInt32LittleEndian(c[3..]));
        else if (c[0] == 0x4C && c[1] == 0x8D && c[2] == 0x9C && c[3] == 0x24)
        {
            // lea r11, [rsp-size]; call RhpStackProbe; mov rsp, r11
            probe = -BinaryPrimitives.ReadInt32LittleEndian(c[4..]);
            at += 8;
        }
        else if (c[0] == 0xE8 && probe != 0)
            at += 5;
        else if (c[0] is 0x49 or 0x4C && c[1] is 0x8B or 0x89 && c[2] is 0xE3 or 0xDC && probe != 0)
        {
            to.Alloc(at += 3, probe);
            probed++;
        }
        else if (c[0] == 0x48 && c[1] == 0x8D && c[2] == 0x6C && c[3] == 0x24)
        {
            to.SetFrame(at += 5, Reg.RBP, c[4]);
            framed++;
        }
        else if (c[0] == 0x48 && c[1] == 0x8D && c[2] == 0xAC && c[3] == 0x24)
        {
            to.SetFrame(at += 8, Reg.RBP, BinaryPrimitives.ReadInt32LittleEndian(c[4..]));
            framed++;
        }
        else
            throw new InvalidDataException($"незнакомая инструкция пролога на {at}: {Convert.ToHexString(c[..Math.Min(16, c.Length)])}");
    }
}

// То же, что CfiCodeToInstructions в ILC: CFA вначале rsp+8, множитель данных -8
static byte[] ToDwarf(ReadOnlySpan<byte> blob)
{
    var to = new List<byte>();
    void Leb(uint value)
    {
        for (; value >= 0x80; value >>= 7)
            to.Add((byte)(value | 0x80));
        to.Add((byte)value);
    }
    int cfa = 8, last = 0;
    for (int i = 0; i < blob.Length; i += 8)
    {
        int offset = blob[i], register = BinaryPrimitives.ReadInt16LittleEndian(blob[(i + 2)..]);
        int value = BinaryPrimitives.ReadInt32LittleEndian(blob[(i + 4)..]);
        if (offset != last)
        {
            if (offset - last > 0x3F)
            {
                to.Add(2);
                to.Add((byte)(offset - last));
            }
            else
                to.Add((byte)(0x40 | offset - last));
            last = offset;
        }
        switch (blob[i + 1])
        {
            case 0:
                to.Add(0x0E);
                Leb((uint)(cfa += value));
                break;
            case 1:
                to.Add(0x0D);
                to.Add((byte)register);
                break;
            case 2:
                to.Add((byte)(0x80 | register));
                Leb((uint)((value - cfa) / -8));
                break;
            default:
                throw new InvalidDataException("код CFI");
        }
    }
    return to.ToArray();
}
