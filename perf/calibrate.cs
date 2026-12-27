#!/usr/bin/env dotnet
// Машина: совпадает ли она с базовой, и эталоны калибровки. Без --write данные не пишутся.
//
//   dotnet run --file perf/calibrate.cs                   описание машины и калибровка, один заход
//   dotnet run --file perf/calibrate.cs -- --sets 10 --write   десять заходов в perf/calibration/<идентификатор>.tsv с паспортом
//
// Эталоны в perf/baseline.toml берутся медианой заходов с тихой базовой машины, до первого замера гарантий.
#:package Tomlyn@0.19.0
#:include ../scripts/lib/Host.cs
#:include lib/Stats.cs
#:include lib/Machine.cs
#:include lib/Guarantees.cs
#:include lib/Calibration.cs
#:include lib/Records.cs

using System.Globalization;

return Host.Script(() =>
{
    string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var at && at + 1 < args.Length ? args[at + 1] : null;
    var sets = Option("--sets") is { } count ? int.Parse(count, CultureInfo.InvariantCulture) : 1;
    var baseline = Baseline.Load(Host.At("perf/baseline.toml"));
    var work = Path.Combine(Environment.GetEnvironmentVariable("HOME") ?? "/root", ".cache", "sfah-perf");
    var machine = Fingerprint.Read(work);
    var id = machine.Identifier(MachineNonce.Get(work));
    Console.WriteLine($"ядра: {machine.Cores}, модели: {string.Join("; ", machine.CpuModels)}");
    Console.WriteLine($"память {machine.MemoryGiB} ГиБ, своп {machine.SwapGiB} ГиБ, ядро {machine.Kernel}, файловая система {machine.Filesystem}, гипервизор {machine.Hypervisor}, квота {machine.CpuQuota}");
    var reasons = baseline.Mismatches(machine);
    Console.WriteLine(reasons.Count == 0 ? "базовая машина: да" : $"базовая машина: нет ({string.Join("; ", reasons)})");
    Console.WriteLine($"чужих процессов с заметной работой {Noise.OtherBusy()}, свободно на диске {Noise.FreeBytes(work) / (1 << 30)} ГиБ");

    var all = new List<Workload>();
    var lines = new List<string> { CalibrationLog.Header };
    for (var set = 1; set <= sets; set++)
    {
        var window = new Noise();
        window.Begin();
        var measured = Calibration.Measure(baseline, Path.Combine(work, "calibration"));
        all.AddRange(measured);
        lines.AddRange(measured.Select(w => CalibrationLog.Line("reference", set, w)));
        Console.WriteLine($"заход {set}: " + string.Join(", ", measured.Select(w => $"{w.Name} {w.Seconds:0.000} с")) + $", украдено {(window.Since() is var (s, c) && c > 0 ? s / c : 0):P2}");
    }
    Console.WriteLine("медиана по заходам (эталон для perf/baseline.toml):");
    foreach (var name in all.Select(w => w.Name).Distinct())
    {
        var values = all.Where(w => w.Name == name).Select(w => w.Seconds).OrderBy(v => v).ToList();
        var median = values[values.Count / 2];
        Console.WriteLine($"  {name} = {median.ToString("0.000", CultureInfo.InvariantCulture)} с, разброс {values[0]:0.000}–{values[^1]:0.000}");
    }
    if (args.Contains("--write"))
    {
        var dir = Host.At("perf/calibration");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"{id}.tsv");
        File.WriteAllLines(file, lines);
        Console.WriteLine(Provenance.Write([file], $"mise run perf:calibrate -- --sets {sets} --write", [], [("machine", id), ("sets", sets.ToString(CultureInfo.InvariantCulture))]));
    }
});
