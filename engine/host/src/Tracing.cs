using System.Runtime.InteropServices;

namespace Sfah.Engine;

/// <summary>Слежка этого процесса (<c>engine/trace</c>). Без подключённой библиотеки ничего не делает.</summary>
internal static unsafe class Tracing
{
    private static readonly delegate* unmanaged<byte*, int> Rotation =
        NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "sfah_trace_rotate", out var address) ? (delegate* unmanaged<byte*, int>)address : null;

    /// <summary>
    /// Относительный путь в функции свойства считается от папки проекта, а не от общей папки процесса. MSBuild 10 учитывает это
    /// почти нигде, поэтому на вопрос о текущей папке поток получает свою.
    /// </summary>
    /// <returns>false: слежки нет, и собирать проекты одновременно в одном процессе нельзя.</returns>
    public static bool FollowThreads()
    {
        if (!NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "sfah_trace_directory", out var address))
            return false;
        ((delegate* unmanaged<delegate* unmanaged<byte*, nuint, int>, void>)address)(&WriteDirectory);
        return true;
    }

    [UnmanagedCallersOnly]
    private static int WriteDirectory(byte* into, nuint size)
    {
        if (Microsoft.Build.Framework.FileUtilities.CurrentThreadWorkingDirectory is not { Length: > 0 } directory)
            return 0;
        var target = new Span<byte>(into, (int)size);
        if (System.Text.Encoding.UTF8.GetByteCount(directory) >= target.Length)
            return 0;
        var length = System.Text.Encoding.UTF8.GetBytes(directory, target);
        target[length] = 0;
        return length;
    }

    /// <summary>Дальше записи этого процесса и его новых потомков идут в эту папку.</summary>
    public static void Rotate(string directory)
    {
        // Потомкам папку передаёт окружение, а сам процесс прочитал его при запуске.
        Environment.SetEnvironmentVariable("SFAH_TRACE_DIR", directory);
        if (Rotation == null)
            return;
        var path = Marshal.StringToCoTaskMemUTF8(directory);
        try
        {
            if (Rotation((byte*)path) != 0)
                throw new IOException($"слежка не пишет в {directory}");
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
        }
    }
}
