// Архивы, зависящие только от имён и содержимого файлов: порядок, время и права заданы явно.
using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;

internal static class Archive
{
    private const UnixFileMode Read = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode Execute = Read | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    /// <summary>Запускаются программы из bin и файлы ELF и Mach-O без расширения: воркер и движок в машинном коде.</summary>
    private static UnixFileMode Mode(string name, byte[] data) => name.StartsWith("bin/", StringComparison.Ordinal)
        || Path.GetExtension(name).Length == 0 && (data.AsSpan().StartsWith("\u007fELF"u8) || data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xCF, 0xFA, 0xED, 0xFE])) ? Execute : Read;

    public static void Zip(string path, string prefix, IReadOnlyDictionary<string, byte[]> files, DateTimeOffset time)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, data) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var entry = archive.CreateEntry($"{prefix}/{name}", CompressionLevel.SmallestSize);
            // Раньше 1980 года zip дат не знает.
            entry.LastWriteTime = time.Year < 1980 ? new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero) : time;
            entry.ExternalAttributes = (0x8000 | (int)Mode(name, data)) << 16;
            using var stream = entry.Open();
            stream.Write(data);
        }
    }

    public static void TarGz(string path, string prefix, IReadOnlyDictionary<string, byte[]> files, DateTimeOffset time)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Gnu))
        {
            foreach (var (name, data) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
                tar.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, $"{prefix}/{name}") { Mode = Mode(name, data), ModificationTime = time, DataStream = new MemoryStream(data) });
        }
        // В заголовке gzip — время коммита и «система неизвестна»: сам .NET записал бы ту, на которой собирают.
        var bytes = packed.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)time.ToUnixTimeSeconds());
        bytes[9] = 255;
        File.WriteAllBytes(path, bytes);
    }
}
