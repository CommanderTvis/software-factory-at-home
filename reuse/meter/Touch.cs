using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Sfah.Reuse.Meter;

/// <summary>
/// Следующая версия зависимости: у одного открытого метода меняется имя, меняется и идентификатор модуля.
/// Правка идёт прямо в куче строк, поэтому остальные таблицы прежние.
/// </summary>
internal static class Touch
{
    public static void Rename(string assembly, string typeName, string methodName, string result)
    {
        var image = File.ReadAllBytes(assembly);
        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        var type = reader.TypeDefinitions.Select(reader.GetTypeDefinition)
            .Single(t => reader.GetString(t.Namespace) + "." + reader.GetString(t.Name) == typeName);
        var name = type.GetMethods().Select(reader.GetMethodDefinition)
            .First(m => reader.GetString(m.Name) == methodName && (m.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public).Name;
        var start = pe.PEHeaders.MetadataStartOffset;
        var last = start + reader.GetHeapMetadataOffset(HeapIndex.String) + reader.GetHeapOffset(name) + Encoding.UTF8.GetByteCount(methodName) - 1;
        image[last] = image[last] == (byte)'Z' ? (byte)'Y' : (byte)'Z';
        image[start + reader.GetHeapMetadataOffset(HeapIndex.Guid)] ^= 0xFF;
        File.WriteAllBytes(result, image);
    }
}
