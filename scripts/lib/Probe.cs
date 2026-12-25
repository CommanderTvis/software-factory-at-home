// Общее для проверок готового sfah: запуск с пределом времени, распаковка архива, копия примера из tests/sample.
#:include Host.cs

using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

/// <summary>Чем кончилась команда. Код -1 — не запустилась или не уложилась в срок.</summary>
internal sealed record Answer(string Command, int Code, string Text, double Seconds)
{
    /// <summary>Отказ с выводом программы, если код не нулевой.</summary>
    public string Require() => Code == 0 ? Text : throw new Refusal($"{Command}: код {Code}\n{Text}");
}

internal static class Probe
{
    /// <summary>
    /// Запускает программу и читает оба её вывода из каналов до конца. Если их держит кто-то после её завершения, например демон,
    /// это ошибка: так же зависла бы сборка, вывод которой читает другая программа.
    /// </summary>
    /// <param name="environment">Пустое значение убирает переменную.</param>
    public static Answer Run(string program, IEnumerable<string> arguments, string? directory = null,
        IEnumerable<(string Name, string? Value)>? environment = null, int seconds = 600)
    {
        var start = new ProcessStartInfo(program, arguments)
        {
            WorkingDirectory = directory ?? Host.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var (name, value) in environment ?? [])
        {
            if (value is null)
                start.Environment.Remove(name);
            else
                start.Environment[name] = value;
        }
        var command = $"{Path.GetFileName(program)} {string.Join(' ', start.ArgumentList)}";
        var watch = Stopwatch.StartNew();
        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (Win32Exception error)
        {
            return new Answer(command, -1, $"не запустился {program}: {error.Message}", 0);
        }
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(seconds)))
            {
                process.Kill(entireProcessTree: true);
                return new Answer(command, -1, $"не завершилась за {seconds} с", watch.Elapsed.TotalSeconds);
            }
            var time = watch.Elapsed.TotalSeconds;
            return Task.WaitAll([output, errors], TimeSpan.FromSeconds(10))
                ? new Answer(command, process.ExitCode, output.Result + errors.Result, time)
                : new Answer(command, -1, "программа завершилась, но её вывод держит открытым другой процесс", time);
        }
    }

    /// <summary>Распаковывает архив релиза, zip или tar.gz, и возвращает папку с bin и libexec.</summary>
    public static string Unpack(string archive, string directory)
    {
        if (!File.Exists(archive))
            throw new Refusal($"нет файла {archive}");
        Directory.CreateDirectory(directory);
        if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(archive, directory);
        }
        else
        {
            using var gzip = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
            TarFile.ExtractToDirectory(gzip, directory, overwriteFiles: false);
        }
        return Directory.GetDirectories(directory) is [var only] ? only : throw new Refusal($"в {archive} должна быть одна папка");
    }

    /// <summary>Копия решения из трёх проектов под нужный SDK. Для sfah это отдельный worktree.</summary>
    public static string Worktree(string sample, string target, string sdk)
    {
        Host.Copy(sample, target, "bin", "obj");
        File.WriteAllText(Path.Combine(target, ".git"), "gitdir: elsewhere\n");
        File.WriteAllText(Path.Combine(target, "global.json"), $$$"""{"sdk":{"version":"{{{sdk}}}","rollForward":"disable"}}""");
        File.WriteAllText(Path.Combine(target, "Directory.Build.props"),
            $"<Project><PropertyGroup><TargetFramework>net{sdk.Split('.')[0]}.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>");
        return target;
    }
}
