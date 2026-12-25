using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Sfah.Worker;

/// <summary>Сколько памяти система числит за процессом и как вернуть ей свободное.</summary>
internal static partial class SystemMemory
{
    /// <summary>
    /// На macOS это footprint, столбец «Память» в Мониторинге системы. Резидентный размер там обманывает в обе стороны:
    /// сжатые страницы из него пропадают, а чужие общие в него входят.
    /// </summary>
    public static long Footprint()
    {
        if (OperatingSystem.IsMacOS())
        {
            Span<ulong> info = stackalloc ulong[RusageWords];
            if (ProcessUsage(Environment.ProcessId, RusageVersion, ref info[0]) == 0)
                return (long)info[FootprintWord];
        }
        using var process = Process.GetCurrentProcess();
        return process.WorkingSet64;
    }

    /// <summary>
    /// Собирает мусор и отдаёт системе всё свободное. Кучу .NET возвращает сам: после такой сборки GC отображает
    /// пустые регионы заново, и на macOS они уходят из footprint сразу. Память malloc возвращают отдельные вызовы.
    /// </summary>
    public static void Release()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        try
        {
            if (OperatingSystem.IsLinux())
                TrimGlibc(0);
            else if (OperatingSystem.IsMacOS())
                RelieveZones(0, 0);
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            // В musl такой функции нет.
        }
    }

    // struct rusage_info_v4 из sys/resource.h: 16 байт uuid и 35 чисел по 8 байт. Footprint — восьмое из них.
    private const int RusageVersion = 4;
    private const int RusageWords = 2 + 35;
    private const int FootprintWord = 2 + 7;

    [LibraryImport("libproc", EntryPoint = "proc_pid_rusage")]
    private static partial int ProcessUsage(int pid, int flavor, ref ulong info);

    /// <summary>glibc сам не возвращает системе память, освобождённую внутри его арен.</summary>
    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    private static partial int TrimGlibc(nint keep);

    /// <summary>То же для malloc в macOS: нулевая зона означает все зоны, нулевая цель — сколько получится.</summary>
    [LibraryImport("libc", EntryPoint = "malloc_zone_pressure_relief")]
    private static partial nuint RelieveZones(nint zone, nuint goal);
}
