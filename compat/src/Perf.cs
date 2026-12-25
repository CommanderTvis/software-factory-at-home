using System.Diagnostics;
using System.Globalization;

namespace Sfah.Compat;

/// <summary>
/// Цена патчей на обычной компиляции: время и пиковая память отдельного процесса csc и время в прогретом сервере.
/// clean и patched собраны одним скриптом и различаются только патчами. stock — то, с чем сравнит пользователь.
/// </summary>
internal sealed class Perf(string work, string sdk, Options options)
{
    // Маленький, средний и большой проект, которые есть у каждой версии SDK.
    private const string DefaultCommands = "Dapper/net8.0,Newtonsoft.Json/net8.0,EFCore/net10.0";

    private readonly string[] variants = options.Get("variants", "stock,clean,patched,traced").Split(',');

    public int Run()
    {
        var repeat = options.Get("repeat", 7);
        var wanted = options.Get("commands", DefaultCommands).Split(',', StringSplitOptions.RemoveEmptyEntries);
        var commands = CscCommand.Load(work, sdk).Where(c => wanted.Contains(c.Name.Replace(' ', '/'))).DistinctBy(c => c.Name).ToList();
        var output = Path.Combine(work, "run", "perf", "out");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        Console.WriteLine($"{sdk}: медианы {repeat} замеров; отдельный процесс: секунды, секунды процессора, МБ; прогретый сервер: секунды");

        foreach (var command in commands)
        {
            var args = command.WriteTo(output);
            var cold = variants.ToDictionary(v => v, _ => new List<double[]>());
            var warm = variants.ToDictionary(v => v, _ => new List<double>());
            var compilers = variants.ToDictionary(v => v, v => new Compiler(work, sdk, v, server: false));
            // Варианты чередуются, чтобы помехи машины доставались всем поровну.
            for (var i = 0; i < repeat; i++)
            {
                foreach (var variant in variants.Skip(i % variants.Length).Concat(variants.Take(i % variants.Length)))
                    cold[variant].Add(Measure(compilers[variant], command, args, output));
            }
            var servers = variants.ToDictionary(v => v, v => new Compiler(work, sdk, v, server: true));
            for (var i = 0; i < repeat * 2 + 8; i++)
            {
                foreach (var variant in variants.Skip(i % variants.Length).Concat(variants.Take(i % variants.Length)))
                {
                    var result = servers[variant].Run(command, args, output);
                    if (result.ExitCode != 0)
                        throw new InvalidOperationException($"{command.Name}: csc завершился с кодом {result.ExitCode}, мерить нечего");
                    // Первые компиляции прогревают JIT.
                    if (i >= 8)
                        warm[variant].Add(result.Seconds);
                }
            }
            foreach (var server in servers.Values)
                server.Dispose();

            Console.WriteLine($"{command.Project} {command.Name}, файлов {command.Sources().Count()}");
            foreach (var variant in variants)
            {
                double Cold(int column) => Median(cold[variant].Select(m => m[column]));
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {variant,-8} {Cold(0),6:0.00} с {Cold(1),6:0.00} с CPU {Cold(2) / 1024,6:0} МБ | {Median(warm[variant]),6:0.000} с (мин {warm[variant].Min():0.000})"));
            }
        }
        return commands.Count == wanted.Length ? 0 : 1;
    }

    /// <summary>Память и время процессора опрашиваются, пока процесс жив: после завершения ядро их уже не сообщает.</summary>
    private static double[] Measure(Compiler compiler, CscCommand command, string[] args, string output)
    {
        Directory.CreateDirectory(Path.Combine(output, "ref"));
        File.WriteAllLines(output + ".rsp", args);
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(compiler.Start(command, output + ".rsp"))!;
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        long peak = 0;
        var cpu = 0.0;
        while (!process.WaitForExit(5))
        {
            process.Refresh();
            try
            {
                peak = Math.Max(peak, process.PeakWorkingSet64);
                cpu = Math.Max(cpu, process.TotalProcessorTime.TotalSeconds);
            }
            catch (InvalidOperationException)
            {
                // Процесс завершился между проверкой и чтением.
            }
        }
        var seconds = watch.Elapsed.TotalSeconds;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{command.Name}: csc завершился с кодом {process.ExitCode}, мерить нечего");
        return [seconds, cpu, peak / 1024.0];
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }
}
