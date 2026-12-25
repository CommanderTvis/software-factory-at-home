// Процессы одной проверки: поиск по дереву, расход памяти и процессора, остановка. Для scripts/machine-check.cs.
#:include Probe.cs

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

/// <summary>Процессы, у которых в командной строке есть временная папка проверки, дети этой программы и все их потомки.</summary>
internal sealed class Processes(string work, string sfah)
{
    public List<int> Ours()
    {
        var all = OperatingSystem.IsWindows() ? Snapshot.Windows() : Unix();
        var parents = all.ToDictionary(p => p.Id, p => p.Parent);
        var ours = all.Where(p => p.Parent == Environment.ProcessId || p.Command.Contains(work, StringComparison.OrdinalIgnoreCase)).Select(p => p.Id).ToHashSet();
        while (parents.Where(p => ours.Contains(p.Value)).Count(p => ours.Add(p.Key)) > 0)
        {
        }
        ours.Remove(Environment.ProcessId);
        return [.. ours];
    }

    private static List<(int Id, int Parent, string Command)> Unix() =>
        [.. Probe.Run("ps", ["-axo", "pid=,ppid=,command="], "/", seconds: 30).Text.Split('\n')
            .Select(line => line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries)).Where(parts => parts.Length == 3)
            .Select(parts => (int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture), parts[2]))];

    /// <summary>Сначала просьба, через секунду — принуждение. На Windows просьбы нет.</summary>
    public void Stop()
    {
        if (Ours() is { Count: > 0 } asked && !OperatingSystem.IsWindows())
        {
            Probe.Run("kill", ["-TERM", .. asked.Select(id => id.ToString(CultureInfo.InvariantCulture))], "/", seconds: 30);
            Thread.Sleep(1000);
        }
        Kill();
    }

    public void Kill()
    {
        foreach (var id in Ours())
        {
            try
            {
                using var process = Process.GetProcessById(id);
                process.Kill();
                process.WaitForExit(5000);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Уже завершился сам.
            }
        }
    }

    /// <summary>
    /// Сумма поля по процессам, как его печатает sfah machine. Память — footprint, как в Мониторинге системы.
    /// На Windows sfah о процессах ничего не говорит: память и время даёт .NET, остального там нет.
    /// </summary>
    public long Sum(string field, IReadOnlyCollection<int> ids)
    {
        if (ids.Count == 0)
            return 0;
        if (OperatingSystem.IsWindows())
            return ids.Sum(id => OnWindows(field, id));
        var answer = Probe.Run(sfah, ["machine", .. ids.Select(id => id.ToString(CultureInfo.InvariantCulture))], "/", seconds: 30);
        return answer.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(word => word.StartsWith(field + "=", StringComparison.Ordinal))
            .Sum(word => long.Parse(word.AsSpan(field.Length + 1), CultureInfo.InvariantCulture));
    }

    private static long OnWindows(string field, int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return field switch
            {
                "footprint_mb" => process.PagedMemorySize64 >> 20, // выделенная процессу память, вместе с ушедшей в файл подкачки
                "cpu_ms" => (long)process.TotalProcessorTime.TotalMilliseconds,
                _ => 0,
            };
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return 0;
        }
    }
}

/// <summary>Список процессов Windows с родителями: .NET родителя не показывает. Вместо командной строки — путь программы.</summary>
internal static class Snapshot
{
    public static List<(int Id, int Parent, string Command)> Windows()
    {
        var processes = new List<(int, int, string)>();
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        var entry = new Entry { Size = (uint)Marshal.SizeOf<Entry>() };
        for (var found = Process32FirstW(snapshot, ref entry); found; found = Process32NextW(snapshot, ref entry))
            processes.Add(((int)entry.Id, (int)entry.Parent, PathOf((int)entry.Id)));
        CloseHandle(snapshot);
        return processes;
    }

    private static string PathOf(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.MainModule?.FileName ?? "";
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "";
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Entry
    {
        public uint Size, Usage, Id;
        public nuint Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string File;
    }

    [DllImport("kernel32")]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint process);

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(nint snapshot, ref Entry entry);

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(nint snapshot, ref Entry entry);

    [DllImport("kernel32")]
    private static extern bool CloseHandle(nint handle);
}
