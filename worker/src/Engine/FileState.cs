using System.Runtime.InteropServices;

namespace Sfah.Worker.Engine;

/// <summary>Что система знает о файле, не открывая его. Время изменения записи (ctime) подделать нельзя, время записи — можно.</summary>
internal readonly record struct FileState(bool IsDirectory, long Length, long Written, long Changed, ulong Node)
{
    public static FileState? Of(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            Span<byte> buffer = stackalloc byte[256];
            // STATX_BASIC_STATS. По ссылке система переходит сама, как и читатели файла.
            if (statx(-100, path, 0, 0x7ff, ref MemoryMarshal.GetReference(buffer)) != 0)
                return null;
            var mode = MemoryMarshal.Read<ushort>(buffer[28..]);
            long Time(Span<byte> at) => MemoryMarshal.Read<long>(at) * 1_000_000_000 + MemoryMarshal.Read<uint>(at[8..]);
            return new FileState((mode & 0xF000) == 0x4000, MemoryMarshal.Read<long>(buffer[40..]), Time(buffer[112..]), Time(buffer[96..]), MemoryMarshal.Read<ulong>(buffer[32..]));
        }
        if (OperatingSystem.IsMacOS())
        {
            Span<byte> buffer = stackalloc byte[256];
            ref var into = ref MemoryMarshal.GetReference(buffer);
            // На Intel под старым именем живёт старая структура.
            if ((RuntimeInformation.ProcessArchitecture == Architecture.X64 ? stat64(path, ref into) : stat(path, ref into)) != 0)
                return null;
            var mode = MemoryMarshal.Read<ushort>(buffer[4..]);
            long Time(Span<byte> at) => MemoryMarshal.Read<long>(at) * 1_000_000_000 + MemoryMarshal.Read<long>(at[8..]);
            return new FileState((mode & 0xF000) == 0x4000, MemoryMarshal.Read<long>(buffer[96..]), Time(buffer[48..]), Time(buffer[64..]), MemoryMarshal.Read<ulong>(buffer[8..]));
        }
        FileSystemInfo info = new FileInfo(path);
        if (!info.Exists)
            info = new DirectoryInfo(path);
        if (!info.Exists)
            return null;
        var ticks = (info.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100;
        return new FileState(info is DirectoryInfo, info is FileInfo file ? file.Length : 0, ticks, ticks, 0);
    }

    /// <summary>
    /// То же время для файла, которого нет: время ближайшей папки над ним. Файл, который появился и исчез, иначе не оставил бы следа.
    /// </summary>
    public static long ChangedAround(string path)
    {
        for (var folder = Path.GetDirectoryName(path); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (Of(folder) is { } state)
                return state.Changed;
        }
        return 0;
    }

    public static long Now => (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) * 100;

    /// <summary>Часы файловой системы идут шагами: файл, изменённый в том же шаге ещё раз, выглядит прежним.</summary>
    public bool IsSettled(long observed) => observed - Changed > 50_000_000;

    [DllImport("libc")]
    private static extern int stat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref byte buffer);

    [DllImport("libc", EntryPoint = "stat$INODE64")]
    private static extern int stat64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref byte buffer);

    [DllImport("libc", SetLastError = false)]
    private static extern int statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, ref byte buffer);
}
