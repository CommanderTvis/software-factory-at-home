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

    /// <summary>
    /// Сколько миллисекунд процессора занял каждый процесс дерева (на Linux вместе с дождавшимися детьми).
    /// null: система этого не показывает или корневого процесса уже нет.
    /// </summary>
    public static Dictionary<int, long>? Tree(int root)
    {
        if (OperatingSystem.IsLinux())
        {
            var found = Linux(root);
            return found.Count > 0 ? found.ToDictionary(row => row.Id, row => row.Ticks * 10) : null;
        }
        if (!OperatingSystem.IsMacOS())
            return null;
        // Списка детей macOS не даёт без libproc, а ps есть всегда.
        var (output, code) = Run("ps", "-A", "-o", "pid=,ppid=,time=");
        if (code != 0)
            return null;
        var table = new List<(int Id, int Parent, long Milliseconds)>();
        foreach (var words in output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            if (words.Length == 3 && int.TryParse(words[0], out var id) && int.TryParse(words[1], out var parent) && Time(words[2]) is >= 0 and var milliseconds)
                table.Add((id, parent, milliseconds));
        var tree = Descendants(root, table.Select(row => (row.Id, row.Parent))).ToHashSet();
        var result = table.Where(row => tree.Contains(row.Id)).ToDictionary(row => row.Id, row => row.Milliseconds);
        return result.Count > 0 ? result : null;

        // [[дни-]часы:]минуты:секунды.доли
        static long Time(string text)
        {
            var days = 0L;
            if (text.IndexOf('-') is > 0 and var dash)
                (days, text) = (long.Parse(text[..dash]), text[(dash + 1)..]);
            var parts = text.Split(':');
            if (!double.TryParse(parts[^1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds))
                return -1;
            var minutes = parts.Length > 1 ? long.Parse(parts[^2]) : 0;
            var hours = parts.Length > 2 ? long.Parse(parts[^3]) : 0;
            return (((days * 24 + hours) * 60 + minutes) * 60_000) + (long)(seconds * 1000);
        }
    }

    /// <summary>Что делают процессы дерева: строка на процесс, на Linux с местами в ядре, где ждут его потоки. Для разбора зависания.</summary>
    public static string DescribeTree(int root)
    {
        var lines = new StringBuilder();
        if (!OperatingSystem.IsLinux())
        {
            var rows = new List<(int Id, int Parent, string Line)>();
            foreach (var line in Run("ps", "-A", "-o", "pid=,ppid=,state=,time=,command=").Output.Split('\n'))
                if (line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries) is [var a, var b, _] && int.TryParse(a, out var id) && int.TryParse(b, out var parent))
                    rows.Add((id, parent, line.Trim()));
            var tree = Descendants(root, rows.Select(row => (row.Id, row.Parent))).ToHashSet();
            foreach (var row in rows.Where(row => tree.Contains(row.Id)))
                lines.AppendLine(row.Line);
            return lines.ToString();
        }
        foreach (var (id, _) in Linux(root))
        {
            var tasks = $"/proc/{id}/task";
            var waits = Directory.Exists(tasks) ? Directory.GetDirectories(tasks).Select(task => Read(Path.Combine(task, "wchan")) ?? "?").GroupBy(wait => wait).Select(group => $"{group.Key}×{group.Count()}") : [];
            var command = (Read($"/proc/{id}/cmdline") ?? "").Replace('\0', ' ').Trim();
            lines.AppendLine($"{id} {(command.Length > 160 ? command[..160] : command)}: {string.Join(", ", waits)}");
        }
        return lines.ToString();
    }

    /// <summary>Процесс и его потомки на Linux: номер и время процессора в тиках (сто в секунду), своё и дождавшихся детей.</summary>
    private static List<(int Id, long Ticks)> Linux(int root)
    {
        var table = new List<(int Id, int Parent, long Ticks)>();
        foreach (var folder in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(folder), out var id) || Read(Path.Combine(folder, "stat")) is not { } stat)
                continue;
            // После имени программы в скобках: состояние, родитель, … utime, stime, cutime, cstime — поля 14–17 из man proc.
            if (stat.LastIndexOf(')') is not (>= 0 and var close) || close + 2 >= stat.Length)
                continue;
            var fields = stat[(close + 2)..].Split(' ');
            if (fields.Length > 14 && int.TryParse(fields[1], out var parent))
                table.Add((id, parent, long.Parse(fields[11]) + long.Parse(fields[12]) + long.Parse(fields[13]) + long.Parse(fields[14])));
        }
        var tree = Descendants(root, table.Select(row => (row.Id, row.Parent))).ToHashSet();
        return [.. table.Where(row => tree.Contains(row.Id)).Select(row => (row.Id, row.Ticks))];
    }

    private static IEnumerable<int> Descendants(int root, IEnumerable<(int Id, int Parent)> table)
    {
        var children = table.ToLookup(row => row.Parent, row => row.Id);
        var queue = new Queue<int>([root]);
        var seen = new HashSet<int> { root };
        while (queue.TryDequeue(out var id))
        {
            yield return id;
            foreach (var child in children[id])
                if (seen.Add(child))
                    queue.Enqueue(child);
        }
    }

    private static string? Read(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Процесс завершился, пока его читали.
            return null;
        }
    }

    private static (string Output, int Code) Run(string program, params string[] arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginErrorReadLine();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (output, process.ExitCode);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return ("", -1);
        }
    }

    [DllImport("libc")]
    private static extern unsafe int sysctl(int* name, uint count, byte* old, nuint* length, byte* next, nuint size);
}
