#!/usr/bin/env dotnet
// Куда уходит время чистой публикации с пустым хранилищем и как оно растёт с размером программы. Обычный dotnet, один прогон на размер.
//   mise run publish:clean [-- 40 70 101]    число библиотек в открытой замене; 101 — она сама
// Результат в publish/results/clean.tsv с паспортом.
#:include lib/Subjects.cs
#:include ../scripts/lib/Probe.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run publish:clean [-- число библиотек ...]");
    string[] code = ["src", "publish/src", "publish/standin", "publish/lib"];
    Provenance.Require(code);
    int[] sizes = options.Rest.Count > 0 ? [.. options.Rest.Select(int.Parse)] : [40, 70, 101];
    var file = Host.At("publish/results/clean.tsv");
    List<string> rows = ["libraries\tprojects\tcsharp_lines\tstep\tseconds"];
    foreach (var size in sizes)
    {
        var folder = Host.At("artifacts/publish/clean/app");
        Standin.Create(folder, size);
        var projects = Host.Sources(folder).Count(name => name.EndsWith(".csproj", StringComparison.Ordinal));
        var lines = Host.Sources(folder).Where(name => name.EndsWith(".cs", StringComparison.Ordinal)).Sum(name => File.ReadLines(name).Count());
        void Add(string step, double seconds)
        {
            rows.Add(string.Create(CultureInfo.InvariantCulture, $"{size}\t{projects}\t{lines}\t{step}\t{seconds:0.0}"));
            Console.WriteLine($"{size,4} {step,-20}{seconds,8:0.0}");
        }
        var environment = new (string, string?)[] { ("SFAH_PUBLISH", "off") };
        var restore = Probe.Run("dotnet", ["restore", "App.slnx", "-p:SelfContained=true", "-p:PublishReadyToRun=true"], folder, environment);
        restore.Require();
        Add("restore", restore.Seconds);
        using var stop = new CancellationTokenSource();
        var peak = Task.Run(() => Peak(stop.Token));
        var publish = Probe.Run("dotnet", ["publish", "src/App", "-c", "Release", "-r", "linux-x64", "--no-restore", "-p:IlcInstructionSet=native", "-p:OptimizationPreference=Speed",
            "-p:VersionStamp=2026-01-01+0123456789ab", "-o", Path.Combine(folder, "out"), "-clp:PerformanceSummary"], folder, environment, 1800);
        stop.Cancel();
        var text = publish.Require();
        double Target(string name) => Regex.Matches(text, $@"^\s*(\d+) ms\s+{name}\s", RegexOptions.Multiline).Sum(match => double.Parse(match.Groups[1].Value)) / 1000;
        var (ilc, link) = (Target("IlcCompile"), Target("LinkNative"));
        Add("publish", publish.Seconds);
        Add("ilc", ilc);
        Add("link", link);
        // Проекты компилируются одновременно, поэтому время задач больше прошедшего.
        Add("csc.tasks", Target("Csc"));
        Add("xaml.tasks", Target("CompileAvaloniaXamlTask"));
        Add("ilc.processor", peak.Result.Processor);
        Add("ilc.memory.gb", peak.Result.Memory);
    }
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    File.WriteAllText(file, string.Join("\n", rows) + "\n");
    Provenance.Write([file], $"mise run publish:clean -- {string.Join(' ', sizes)}", [("stand-in", "publish/standin.cs")], [("sdk", Host.Output("dotnet", "--version").Trim())], code);
    Console.WriteLine(file);
});

// Наибольшая память ILC и его процессорное время.
static async Task<(double Memory, double Processor)> Peak(CancellationToken stop)
{
    var (memory, processor) = (0.0, 0.0);
    while (!stop.IsCancellationRequested)
    {
        foreach (var process in Process.GetProcessesByName("ilc"))
        {
            using (process)
            {
                try
                {
                    memory = Math.Max(memory, process.PeakWorkingSet64 / (double)(1 << 30));
                    processor = Math.Max(processor, process.TotalProcessorTime.TotalSeconds);
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Процесс уже завершился.
                }
            }
        }
        await Task.Delay(200, CancellationToken.None);
    }
    return (memory, processor);
}
