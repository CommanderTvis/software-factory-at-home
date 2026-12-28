#!/usr/bin/env dotnet
// Принять данные замера с другой ВМ: папка с results/ и calibration/, которую отдала та ВМ. Ничего не запускает.
//
//   mise run perf:merge -- <папка>        проверить паспорта и скопировать в perf/results и perf/calibration
//
// Каждый файл проверяется паспортом (scripts/lib/Provenance.cs): изменённый после замера файл не принимается.
// Машина, которой нет в perf/calibration, не принимается: без эталона не понять, базовая ли она.
// Данные существующей машины не перезаписываются: идентификатор ВМ уникален, совпадение — ошибка.
#:package Tomlyn@0.19.0
#:include ../scripts/lib/Host.cs
#:include lib/Stats.cs
#:include lib/Machine.cs
#:include lib/Guarantees.cs
#:include lib/Calibration.cs
#:include lib/Records.cs

using System.Text.Json.Nodes;

return Host.Script(() =>
{
    if (args is not [var source])
        throw new Refusal("нужна папка с данными: mise run perf:merge -- <папка>");
    var from = Path.GetFullPath(source);
    if (!Directory.Exists(from))
        throw new Refusal($"нет папки {source}");
    var results = Host.At("perf/results");
    var calibration = Host.At("perf/calibration");
    Directory.CreateDirectory(results);
    Directory.CreateDirectory(calibration);

    var taken = 0;
    foreach (var folder in Directory.Exists(Path.Combine(from, "results")) ? Directory.GetDirectories(Path.Combine(from, "results")) : [])
    {
        var id = Path.GetFileName(folder);
        var runs = Path.Combine(folder, "runs.tsv");
        var reference = Path.Combine(calibration, $"{id}.tsv");
        if (!File.Exists(reference) && !File.Exists(Path.Combine(from, "calibration", $"{id}.tsv")))
            throw new Refusal($"{id}: нет эталона perf/calibration/{id}.tsv, без него машина не проверена как базовая");
        if (Directory.Exists(Path.Combine(results, id)))
            throw new Refusal($"{id}: такие данные уже есть, идентификатор ВМ не повторяется");
        var passport = Provenance.Load(runs, Path.Combine(folder, "calibration-runs.tsv"));
        var last = passport["sessions"]!.AsArray()[^1]!.AsObject();
        Console.WriteLine($"{id}: {last["date"]}, базовая: {last["baseline"]?.GetValue<string>() ?? "?"}");
        Copy(folder, Path.Combine(results, id));
        taken++;
    }
    foreach (var file in Directory.Exists(Path.Combine(from, "calibration")) ? Directory.GetFiles(Path.Combine(from, "calibration")) : [])
    {
        var name = Path.GetFileName(file);
        if (!name.EndsWith(".tsv", StringComparison.Ordinal))
            continue;
        Provenance.Load(file);
        if (!File.Exists(Path.Combine(calibration, name)))
            File.Copy(file, Path.Combine(calibration, name));
        var passportFile = Path.ChangeExtension(file, ".run.json");
        if (File.Exists(passportFile))
            File.Copy(passportFile, Path.Combine(calibration, Path.GetFileName(passportFile)), overwrite: true);
    }
    Console.WriteLine($"принято машин: {taken}. Дальше: mise run perf:report");
});

/// <summary>Копия папки, файлы как есть, с паспортами.</summary>
static void Copy(string from, string to)
{
    Directory.CreateDirectory(to);
    foreach (var file in Directory.GetFiles(from))
        File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
}
