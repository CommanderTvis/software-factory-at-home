// Сравнение двух файлов побайтно и знание о том, что в машинной программе служит только её удостоверением. Подключается через #:include.
using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

internal readonly record struct Span(int Start, int Length);

internal static class Twins
{
    /// <summary>Отрезки различий, <c>null</c> — длины разные. Различия ближе восьми байт сливаются в один отрезок.</summary>
    public static List<Span>? Differences(byte[] left, byte[] right)
    {
        if (left.Length != right.Length)
            return null;
        var result = new List<Span>();
        for (var at = 0; at < left.Length;)
        {
            at += left.AsSpan(at).CommonPrefixLength(right.AsSpan(at));
            if (at == left.Length)
                break;
            var last = at;
            for (var next = at + 1; next < left.Length && next <= last + 8; next++)
                if (left[next] != right[next])
                    last = next;
            result.Add(new Span(at, last - at + 1));
            at = last + 1;
        }
        return result;
    }

    /// <summary>
    /// Лежит ли отрезок целиком в удостоверении сборки: build-id, сумма файла .dbg или MVID главной сборки. Их обычная сборка считает от
    /// содержимого вместе со штампом (MVID записан в метаданных программы), а готовая программа с новым штампом сохраняет прежние: по ним находят её отладочные сведения.
    /// </summary>
    public static bool IsIdentity(byte[] program, Span span, Guid mvid) =>
        program.AsSpan().StartsWith("\u007fELF"u8) && Identities(program, mvid).Any(known => span.Start >= known.Start && span.Start + span.Length <= known.Start + known.Length);

    private static IEnumerable<Span> Identities(byte[] program, Guid mvid)
    {
        foreach (var (name, start, length) in Sections(program))
        {
            // Заметка: три числа, имя GNU и сам идентификатор.
            if (name == ".note.gnu.build-id")
                yield return new Span(start + 16, length - 16);
            else if (name == ".gnu_debuglink")
                yield return new Span(start + length - 4, 4);
        }
        for (int from = 0, at; (at = program.AsSpan(from).IndexOf(mvid.ToByteArray())) >= 0; from += at + 16)
            yield return new Span(from + at, 16);
    }

    /// <summary>MVID управляемой сборки.</summary>
    public static Guid Mvid(string assembly)
    {
        using var reader = new PEReader(File.OpenRead(assembly));
        var metadata = reader.GetMetadataReader();
        return metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
    }

    public static List<(string Name, int Start, int Length)> Sections(byte[] program)
    {
        long Number(long at, int size) => size == 8 ? BinaryPrimitives.ReadInt64LittleEndian(program.AsSpan((int)at)) : size == 4
            ? BinaryPrimitives.ReadInt32LittleEndian(program.AsSpan((int)at)) : BinaryPrimitives.ReadUInt16LittleEndian(program.AsSpan((int)at));
        var (table, size, count, names) = (Number(0x28, 8), Number(0x3a, 2), Number(0x3c, 2), Number(0x3e, 2));
        var strings = Number(table + names * size + 24, 8);
        var result = new List<(string, int, int)>();
        for (var index = 0; index < count; index++)
        {
            var header = table + index * size;
            var name = program.AsSpan((int)(strings + Number(header, 4)));
            result.Add((Encoding.ASCII.GetString(name[..name.IndexOf((byte)0)]), (int)Number(header + 24, 8), (int)Number(header + 32, 8)));
        }
        return result;
    }
}
