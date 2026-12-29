using System.Buffers.Binary;
using System.Text;

namespace Sfah.Worker.Engine;

/// <summary>
/// Память задачи ResolvePackageAssets, <c>*.assets.cache</c>. Если папка пакетов лежит внутри worktree, в ней записаны полные пути, а строки
/// стоят с длиной впереди, поэтому простой заменой их не сменить. Хеш входов в заголовке остаётся прежним: чужому задача не поверит и посчитает
/// заново, как после любого изменения настроек.
/// </summary>
internal static class PackageAssets
{
    private const int Signature = 1095191376, Version = 12;
    /// <summary>Подпись, версия и хеш входов. За ними место, где начинаются строки метаданных.</summary>
    private const int Header = 4 + 4 + 32;

    public static bool Is(string path) => path.EndsWith(".assets.cache", StringComparison.Ordinal);

    /// <returns>null: файл записан незнакомо.</returns>
    public static byte[]? Move(byte[] content, Relocation move)
    {
        // Имена файлов MSBuild записывает со своим экранированием, и корень с такими знаками выглядел бы там иначе.
        if ((move.From + move.To).AsSpan().ContainsAny("%*?@$();'"))
            return null;
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        using var reader = new BinaryReader(new MemoryStream(content), encoding);
        var result = new MemoryStream(content.Length + 256);
        using var writer = new BinaryWriter(result, encoding);
        int Number()
        {
            var number = reader.ReadInt32();
            writer.Write(number);
            return number;
        }
        void Line() => writer.Write(move.Text(reader.ReadString()));
        try
        {
            if (Number() != Signature || Number() != Version)
                return null;
            writer.Write(reader.ReadBytes(Header - 8));
            var strings = Number();
            while (reader.BaseStream.Position < strings)
                for (var items = Number(); items > 0; items--)
                {
                    Line();
                    for (var pairs = Number(); pairs > 0; pairs--)
                    {
                        Number();
                        Number();
                    }
                }
            if (reader.BaseStream.Position != strings)
                return null;
            var place = (int)result.Position;
            for (var lines = Number(); lines > 0; lines--)
                Line();
            if (reader.BaseStream.Position != content.Length)
                return null;
            var moved = result.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(moved.AsSpan(Header), place);
            return moved;
        }
        catch (Exception e) when (e is EndOfStreamException or FormatException or DecoderFallbackException or IOException)
        {
            return null;
        }
    }
}
