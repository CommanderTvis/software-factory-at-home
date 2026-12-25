using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

// Делает internal и private члены сборок публичными, чтобы воркер мог компилироваться против внутреннего API csc.
// Результат нужен только компилятору: во время работы загружаются исходные сборки, а доступ даёт
// IgnoresAccessChecksToAttribute. Меняются лишь флаги видимости, размеры таблиц остаются прежними.
if (args.Length < 2)
{
    Console.Error.WriteLine("publicize <папка результата> <сборка>...");
    return 2;
}

Directory.CreateDirectory(args[0]);
foreach (var path in args.Skip(1))
{
    var image = File.ReadAllBytes(path);
    Publicize(image);
    File.WriteAllBytes(Path.Combine(args[0], Path.GetFileName(path)), image);
}
return 0;

static void Publicize(byte[] image)
{
    using var pe = new PEReader(new MemoryStream(image));
    var reader = pe.GetMetadataReader();
    var start = pe.PEHeaders.MetadataStartOffset;

    foreach (var handle in reader.TypeDefinitions)
    {
        var flags = reader.GetTypeDefinition(handle).Attributes;
        var visibility = flags & TypeAttributes.VisibilityMask;
        var opened = visibility is TypeAttributes.NotPublic or TypeAttributes.Public
            ? TypeAttributes.Public
            : TypeAttributes.NestedPublic;
        var offset = RowOffset(TableIndex.TypeDef, MetadataTokens.GetRowNumber(handle));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), (uint)((flags & ~TypeAttributes.VisibilityMask) | opened));
    }

    foreach (var handle in reader.MethodDefinitions)
    {
        var flags = reader.GetMethodDefinition(handle).Attributes;
        var opened = (MethodAttributes)Open((int)(flags & MethodAttributes.MemberAccessMask));
        // Строка MethodDef: RVA (4), ImplFlags (2), Flags (2).
        var offset = RowOffset(TableIndex.MethodDef, MetadataTokens.GetRowNumber(handle)) + 6;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset), (ushort)((flags & ~MethodAttributes.MemberAccessMask) | opened));
    }

    foreach (var handle in reader.FieldDefinitions)
    {
        var field = reader.GetFieldDefinition(handle);
        // Поле события называется так же, как событие: открытое, оно сделало бы обращение неоднозначным.
        if ((field.Attributes & FieldAttributes.FieldAccessMask) == FieldAttributes.Private)
            continue;
        var opened = (FieldAttributes)Open((int)(field.Attributes & FieldAttributes.FieldAccessMask));
        var offset = RowOffset(TableIndex.Field, MetadataTokens.GetRowNumber(handle));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset), (ushort)((field.Attributes & ~FieldAttributes.FieldAccessMask) | opened));
    }

    int RowOffset(TableIndex table, int row) =>
        start + reader.GetTableMetadataOffset(table) + (row - 1) * reader.GetTableRowSize(table);
}

// Коды доступа у методов и полей совпадают: 1 private, 2 private protected, 3 internal, 4 protected, 5 protected internal, 6 public.
// Члены с protected остаются protected, чтобы их переопределения сохраняли исходную видимость.
static int Open(int access) => access switch
{
    1 or 3 => 6,
    2 => 4,
    _ => access,
};
