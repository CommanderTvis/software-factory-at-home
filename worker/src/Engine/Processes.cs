using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Sfah.Worker.Engine;

/// <summary>Чужие процессы этой машины.</summary>
internal static class Processes
{
    public static bool IsAlive(int id)
    {
        if (OperatingSystem.IsLinux())
            return Directory.Exists($"/proc/{id}");
        try
        {
            using var process = Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Команда и окружение процесса. Чего система не показывает, того в ответе нет.</summary>
    public static unsafe string Describe(int id)
    {
        if (OperatingSystem.IsLinux())
            return File.ReadAllText($"/proc/{id}/cmdline") + File.ReadAllText($"/proc/{id}/environ");
        if (!OperatingSystem.IsMacOS())
            return "";
        // CTL_KERN, KERN_PROCARGS2: число слов, путь программы, слова и окружение. Больше мегабайта система не держит.
        var name = stackalloc int[] { 1, 49, id };
        var buffer = new byte[1 << 20];
        var length = (nuint)buffer.Length;
        fixed (byte* into = buffer)
            return sysctl(name, 3, into, &length, null, 0) == 0 ? Encoding.UTF8.GetString(buffer, 0, (int)length) : "";
    }

    [DllImport("libc")]
    private static extern unsafe int sysctl(int* name, uint count, byte* old, nuint* length, byte* next, nuint size);
}
