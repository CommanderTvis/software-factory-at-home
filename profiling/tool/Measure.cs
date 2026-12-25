using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

namespace MemProfile;

/// <summary>
/// Запускает команду несколько раз, каждый раз в новой cgroup, и записывает пик памяти и время.
/// Пик cgroup включает страницы ядра и файлов, поэтому рядом пишется пик анонимной памяти процесса: его уже не отнять без свопа.
/// </summary>
internal static class Measure
{
    private const string Root = "/sys/fs/cgroup/memory/memprofile";

    public static int Run(Options options)
    {
        var label = options.Get("--label")!;
        var runs = options.Int("--runs", 5);
        var limit = long.Parse(options.Get("--limit") ?? "12000000000", CultureInfo.InvariantCulture);
        var rows = new List<(double Peak, double Anonymous, double Seconds, double Cpu)>();
        for (var i = 0; i < runs; i++)
        {
            if (options.Get("--check") is { } old && Directory.Exists(old))
                Directory.Delete(old, recursive: true);
            rows.Add(Once(options, $"{Root}-{Environment.ProcessId}-{i}", limit));
            if (options.Get("--check") is { } folder)
                Check(folder, options.Get("--sums")!, label, options.All("--random").ToArray());
        }

        var line = string.Join('\t', label, runs, Stat(rows.Select(r => r.Peak)), Stat(rows.Select(r => r.Anonymous)), Stat(rows.Select(r => r.Seconds)), Stat(rows.Select(r => r.Cpu)));
        var path = options.Get("--out")!;
        if (!File.Exists(path))
            File.WriteAllText(path, "вариант\tзапусков\tпик cgroup, МБ\tмин\tмакс\tпик anon, МБ\tмин\tмакс\tвремя, с\tмин\tмакс\tCPU, с\tмин\tмакс\n");
        File.AppendAllText(path, line + "\n");
        Console.WriteLine(line);
        return 0;
    }

    private static string Stat(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        var median = sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
        return string.Join('\t', new[] { median, sorted[0], sorted[^1] }.Select(v => v.ToString(v < 100 ? "F2" : "F0", CultureInfo.InvariantCulture)));
    }

    private static (double, double, double, double) Once(Options options, string group, long limit)
    {
        var cpuGroup = group.Replace("/memory/", "/cpuacct/");
        Directory.CreateDirectory(group);
        Directory.CreateDirectory(cpuGroup);
        try
        {
            File.WriteAllText(Path.Combine(group, "memory.limit_in_bytes"), limit.ToString(CultureInfo.InvariantCulture));
            // Процесс входит в группу до запуска команды, поэтому учитывается вся его память.
            var start = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add($"echo $$ > {group}/cgroup.procs; echo $$ > {cpuGroup}/cgroup.procs; exec \"$@\"");
            start.ArgumentList.Add("sh");
            foreach (var argument in options.Command)
                start.ArgumentList.Add(argument);
            foreach (var pair in options.All("--env"))
                start.Environment[pair[..pair.IndexOf('=')]] = pair[(pair.IndexOf('=') + 1)..];

            var watch = Stopwatch.StartNew();
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            long anonymous = 0;
            var stat = Path.Combine(group, "memory.stat");
            while (!process.WaitForExit(5))
            {
                foreach (var line in File.ReadLines(stat))
                {
                    if (line.StartsWith("total_rss ", StringComparison.Ordinal))
                    {
                        anonymous = Math.Max(anonymous, long.Parse(line.AsSpan(10)));
                        break;
                    }
                }
            }
            var elapsed = watch.Elapsed.TotalSeconds;
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"код {process.ExitCode}: {output.Result}{errors.Result}");
            var peak = long.Parse(File.ReadAllText(Path.Combine(group, "memory.max_usage_in_bytes")));
            var cpu = long.Parse(File.ReadAllText(Path.Combine(cpuGroup, "cpuacct.usage"))) / 1e9;
            return (peak / 1048576.0, anonymous / 1048576.0, elapsed, cpu);
        }
        finally
        {
            for (var attempt = 0; ; attempt++)
            {
                try { Directory.Delete(group); Directory.Delete(cpuGroup); break; }
                catch (Exception e) when (attempt < 50 && e is IOException) { Thread.Sleep(100); }
            }
        }
    }

    /// <summary>
    /// Первый запуск записывает суммы файлов, остальные с ними сверяются.
    /// У проектов из <c>--random</c> генератор даёт случайные имена, и сборки не повторяются даже у стокового компилятора: там сверяются только диагностики.
    /// </summary>
    private static void Check(string folder, string sums, string label, string[] random)
    {
        var current = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Where(f => f.EndsWith("diagnostics.txt", StringComparison.Ordinal) || !random.Any(r => f.StartsWith(Path.Combine(folder, r) + "/", StringComparison.Ordinal)))
            .Select(f => $"{Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(f)))}  {Path.GetRelativePath(folder, f)}").ToArray();
        if (current.Length == 0)
            throw new InvalidOperationException($"{label}: компиляция ничего не записала в {folder}");
        if (!File.Exists(sums))
        {
            File.WriteAllLines(sums, current);
            return;
        }
        var different = current.Except(File.ReadAllLines(sums)).Concat(File.ReadAllLines(sums).Except(current)).ToArray();
        if (different.Length > 0)
            throw new InvalidOperationException($"{label}: результат отличается от стокового:\n{string.Join('\n', different.Take(10))}");
    }
}
