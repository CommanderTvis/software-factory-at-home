using System.Diagnostics;

/// <summary>
/// Цена патчей на обычной компиляции: время и пиковая память отдельного процесса csc и прогретого сервера.
/// clean и patched собраны одной программой и различаются только патчами. stock — то, с чем сравнит пользователь.
/// </summary>
internal static class Perf
{
    public const string Header = "sdk\tproject\tfiles\tmode\tvariant\tround\tseconds\tcpu_s\tpeak_mb";
    public const int Rounds = 15;

    // Маленький, средний и большой проект, которые есть у каждой версии SDK.
    private static readonly string[] Wanted = ["Dapper net8.0", "Newtonsoft.Json net8.0", "EFCore net10.0"];

    private static readonly string[] Compared = ["stock", "clean", "patched", "traced"];

    public static void Measure(string sdk, Row[] known, StreamWriter rows)
    {
        var output = Path.Combine(Directory.CreateDirectory(Work.At("run", "perf")).FullName, "out");
        foreach (var name in Wanted.Where(name => known.All(row => row["project"] != name)))
        {
            var command = CscCommand.Load(sdk).FirstOrDefault(c => c.Name == name) ?? throw new Refusal($"{sdk}: нет команды {name}, мерить нечего");
            var args = command.WriteTo(output);
            var lines = new List<string>();
            void Add(string mode, string variant, int round, double seconds, double cpu, double peak) =>
                lines.Add(Row.Join(sdk, name, command.Sources().Count(), mode, variant, round, Math.Round(seconds, 3), Math.Round(cpu, 2), Math.Round(peak, 1)));

            // Варианты чередуются, чтобы помехи машины доставались всем поровну.
            for (var round = 0; round < Rounds; round++)
            {
                foreach (var variant in Turn(round))
                {
                    var (seconds, cpu, peak) = Cold(new Compiler(sdk, variant, server: false), command, args, output);
                    Add("process", variant, round, seconds, cpu, peak);
                }
            }
            var servers = Compared.ToDictionary(v => v, v => new Compiler(sdk, v, server: true));
            // Первые компиляции прогревают JIT.
            for (var round = -8; round < Rounds; round++)
            {
                foreach (var variant in Turn(round + 8))
                {
                    var result = servers[variant].Run(command, args, output);
                    if (result.ExitCode != 0)
                        throw new Refusal($"{name}: csc завершился с кодом {result.ExitCode}, мерить нечего");
                    if (round >= 0)
                        Add("server", variant, round, result.Seconds, 0, servers[variant].PeakMemory);
                }
            }
            foreach (var server in servers.Values)
                server.Dispose();
            // Проект записывается целиком: по нему прерванный запуск видит, что готово.
            rows.WriteLine(string.Join('\n', lines));
            Console.WriteLine($"{sdk} {name}: замерен");
        }
    }

    private static IEnumerable<string> Turn(int round) => Compared.Skip(round % Compared.Length).Concat(Compared.Take(round % Compared.Length));

    /// <summary>Память и время процессора опрашиваются, пока процесс жив: после завершения ядро их уже не сообщает.</summary>
    private static (double Seconds, double Cpu, double Peak) Cold(Compiler compiler, CscCommand command, string[] args, string output)
    {
        Directory.CreateDirectory(Path.Combine(output, "ref"));
        File.WriteAllLines(output + ".rsp", args);
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(compiler.Start(command, output + ".rsp"))!;
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        var (cpu, peak) = (0.0, 0L);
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
        return process.ExitCode == 0 ? (seconds, cpu, peak / 1048576.0) : throw new Refusal($"{command.Name}: csc завершился с кодом {process.ExitCode}, мерить нечего");
    }
}
