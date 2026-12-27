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
    /// Лежит ли отрезок целиком в удостоверении сборки: build-id, сумма файла .dbg или MVID своей сборки. Их обычная сборка считает от
    /// содержимого вместе со штампом (MVID записан в метаданных программы), а готовая программа с новым штампом сохраняет прежние: по ним находят её отладочные сведения.
    /// </summary>
    public static bool IsIdentity(byte[] program, Span span, Guid[] mvids) =>
        (program.AsSpan().StartsWith("MZ"u8) ? Resources(program) : program.AsSpan().StartsWith("\u007fELF"u8) ? Identities(program, mvids) : []).Any(known => span.Start >= known.Start && span.Start + span.Length <= known.Start + known.Length);

    /// <summary>
    /// Удостоверение сборки с переводами: время в заголовке и MVID, а с ними сумма и подпись. Подпись обязана быть верной: см. IsSigned.
    /// </summary>
    private static IEnumerable<Span> Resources(byte[] assembly)
    {
        using var reader = new PEReader(new MemoryStream(assembly));
        var headers = reader.PEHeaders;
        yield return new Span(headers.CoffHeaderStartOffset + 4, 4);
        yield return new Span(headers.PEHeaderStartOffset + 64, 4);
        yield return Signature(headers);
        var metadata = reader.GetMetadataReader();
        yield return new Span(assembly.AsSpan().IndexOf(metadata.GetGuid(metadata.GetModuleDefinition().Mvid).ToByteArray()), 16);
    }

    private static Span Signature(PEHeaders headers)
    {
        var place = headers.CorHeader!.StrongNameSignatureDirectory;
        return place.Size > 0 && headers.TryGetDirectoryOffset(place, out var at) ? new Span(at, place.Size) : default;
    }

    /// <summary>Верна ли подпись строгого имени: открытый ключ лежит в самой сборке.</summary>
    public static bool IsSigned(byte[] assembly)
    {
        using var reader = new PEReader(new MemoryStream(assembly));
        var headers = reader.PEHeaders;
        var signature = Signature(headers);
        if (signature.Length == 0)
            return true;
        var metadata = reader.GetMetadataReader();
        var key = metadata.GetBlobBytes(metadata.GetAssemblyDefinition().PublicKey).AsSpan(12);
        using var rsa = new System.Security.Cryptography.RSACryptoServiceProvider();
        rsa.ImportCspBlob(key.ToArray());
        var data = (byte[])assembly.Clone();
        data.AsSpan(headers.PEHeaderStartOffset + 64, 4).Clear();
        var table = headers.PEHeaderStartOffset + headers.CoffHeader.SizeOfOptionalHeader;
        var first = headers.SectionHeaders.Min(section => section.PointerToRawData);
        var end = signature.Start + signature.Length;
        byte[] signed = [.. data.AsSpan(0, table + 40 * headers.SectionHeaders.Length), .. data.AsSpan(first, signature.Start - first), .. data.AsSpan(end)];
        var sign = data.AsSpan(signature.Start, signature.Length).ToArray();
        Array.Reverse(sign);
        return rsa.VerifyData(signed, sign, System.Security.Cryptography.HashAlgorithmName.SHA1, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
    }

    private static IEnumerable<Span> Identities(byte[] program, Guid[] mvids)
    {
        foreach (var (name, start, length) in Sections(program))
        {
            // Заметка: три числа, имя GNU и сам идентификатор.
            if (name == ".note.gnu.build-id")
                yield return new Span(start + 16, length - 16);
            else if (name == ".gnu_debuglink")
                yield return new Span(start + length - 4, 4);
        }
        foreach (var mvid in mvids)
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
