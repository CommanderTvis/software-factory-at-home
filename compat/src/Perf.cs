using System.Diagnostics;
using System.Globalization;

namespace Sfah.Compat;

/// <summary>
/// Цена патчей на обычной компиляции: время и пиковая память отдельного процесса csc и время в прогретом сервере.
/// clean и patched собраны одним скриптом и различаются только патчами. stock — то, с чем сравнит пользователь.
/// </summary>
internal sealed class Perf(string work, string sdk, Options options)
{
    private static readonly string[] Variants = ["stock", "clean", "patched", "traced"];

    public int Run()
    {
        var repeat = options.Get("repeat", 7);
        var wanted = options.Get("commands", "").Split(',', StringSplitOptions.RemoveEmptyEntries);
        var commands = CscCommand.Load(work, sdk).Where(c => wanted.Contains(c.Name.Replace(' ', '/'))).DistinctBy(c => c.Name).ToList();
        var output = Path.Combine(work, "run", "perf", "out");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        Console.WriteLine($"{sdk}: медианы {repeat} замеров; отдельный процесс: секунды, секунды процессора, МБ; прогретый сервер: секунды");

        foreach (var command in commands)
        {
            var args = command.WriteTo(output);
            var cold = Variants.ToDictionary(v => v, _ => new List<double[]>());
            var warm = Variants.ToDictionary(v => v, _ => new List<double>());
            var compilers = Variants.ToDictionary(v => v, v => new Compiler(work, sdk, v, server: false));
            // Варианты чередуются, чтобы помехи машины доставались всем поровну.
            for (var i = 0; i < repeat; i++)
            {
                foreach (var variant in Variants.Skip(i % 4).Concat(Variants.Take(i % 4)))
                    cold[variant].Add(Measure(compilers[variant], command, args, output));
            }
            var servers = Variants.ToDictionary(v => v, v => new Compiler(work, sdk, v, server: true));
            for (var i = 0; i < repeat * 2 + 8; i++)
            {
                foreach (var variant in Variants.Skip(i % 4).Concat(Variants.Take(i % 4)))
                {
                    var seconds = servers[variant].Run(command, args, output).Seconds;
                    // Первые компиляции прогревают JIT.
                    if (i >= 8)
                        warm[variant].Add(seconds);
                }
            }
            foreach (var server in servers.Values)
                server.Dispose();

            Console.WriteLine($"{command.Project} {command.Name}, файлов {command.Sources().Count()}");
            foreach (var variant in Variants)
            {
                double Cold(int column) => Median(cold[variant].Select(m => m[column]));
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {variant,-8} {Cold(0),6:0.00} с {Cold(1),6:0.00} с CPU {Cold(2) / 1024,6:0} МБ | {Median(warm[variant]),6:0.000} с (мин {warm[variant].Min():0.000})"));
            }
        }
        return commands.Count == 0 ? 1 : 0;
    }

    /// <summary>Пик памяти опрашивается, пока процесс жив: после завершения ядро его уже не сообщает.</summary>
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
        while (!process.WaitForExit(5))
        {
            process.Refresh();
            try
            {
                peak = Math.Max(peak, process.PeakWorkingSet64);
            }
            catch (InvalidOperationException)
            {
                // Процесс завершился между проверкой и чтением.
            }
        }
        return [watch.Elapsed.TotalSeconds, process.TotalProcessorTime.TotalSeconds, peak / 1024.0];
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }
}
