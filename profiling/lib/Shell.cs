// Запуск программ и пути, общие для скриптов profiling/*.cs.
using System.Diagnostics;
using System.Globalization;
using System.Text;

internal static class Shell
{
    /// <summary>Запускает программу. Вывод идёт на экран, а с <paramref name="log"/> в файл. Ненулевой код — отказ.</summary>
    public static void Run(string program, IEnumerable<string> arguments, string? cwd = null, IEnumerable<(string, string)>? env = null, string? log = null)
    {
        if (log is null)
        {
            using var process = Process.Start(Info(program, arguments, cwd, env))!;
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new Refusal($"{Path.GetFileName(program)}: код {process.ExitCode}");
            return;
        }
        var (code, output, errors) = Capture(program, arguments, cwd, env);
        File.WriteAllText(log, output + errors);
        if (code != 0)
            throw new Refusal($"{Path.GetFileName(program)}: код {code}, вывод в {log}\n{Tail(output + errors)}");
    }

    /// <summary>Вывод программы. Ненулевой код — отказ.</summary>
    public static string Output(string program, IEnumerable<string> arguments, string? cwd = null, IEnumerable<(string, string)>? env = null)
    {
        var (code, output, errors) = Capture(program, arguments, cwd, env);
        return code == 0 ? output : throw new Refusal($"{Path.GetFileName(program)}: код {code}\n{Tail(output + errors)}");
    }

    public static (int Code, string Output, string Errors) Capture(string program, IEnumerable<string> arguments, string? cwd = null, IEnumerable<(string, string)>? env = null)
    {
        var info = Info(program, arguments, cwd, env);
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, errors.Result);
    }

    /// <summary>Пустое значение переменной убирает её.</summary>
    public static ProcessStartInfo Info(string program, IEnumerable<string> arguments, string? cwd = null, IEnumerable<(string Name, string Value)>? env = null)
    {
        var info = new ProcessStartInfo(program, arguments) { WorkingDirectory = cwd ?? "" };
        foreach (var (name, value) in env ?? [])
        {
            if (value.Length == 0)
                info.Environment.Remove(name);
            else
                info.Environment[name] = value;
        }
        return info;
    }

    public static string Tail(string text) => text.Length > 3000 ? text[^3000..] : text;

    public static void Delete(string folder)
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }

    public static void Copy(string from, string to, bool follow = false)
    {
        Directory.CreateDirectory(to);
        foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos())
        {
            var target = Path.Combine(to, entry.Name);
            if (entry.LinkTarget is { } link && !follow)
                File.CreateSymbolicLink(target, link);
            else if (entry is DirectoryInfo)
                Copy(entry.FullName, target, follow);
            else
            {
                File.Copy(entry.FullName, target, overwrite: true);
                File.SetLastWriteTimeUtc(target, entry.LastWriteTimeUtc);
            }
        }
    }
}

/// <summary>Числа в таблицах.</summary>
internal static class Numbers
{
    /// <summary>Два знака после точки. Ровная половина округляется к чётному, а «F2» округлил бы её от нуля.</summary>
    public static string Two(double value) =>
        (value * 8 % 2 is 1 or -1 ? Math.Round(value, 2, MidpointRounding.ToEven) : value).ToString("F2", CultureInfo.InvariantCulture);

    public static double Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    public static double Parse(string text) => double.Parse(text, CultureInfo.InvariantCulture);
}
