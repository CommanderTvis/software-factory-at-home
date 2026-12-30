#!/usr/bin/env dotnet
// Доказательство движка сборки: его результат против стоковой сборки с нуля, байт в байт, по тому же пути.
//   mise run engine:proof                     две короткие серии случайных правок, простая и трудная
//   mise run engine:proof -- all [--seeds 10] [--steps 30]   серии и нарочные ошибки на всех SDK, пишет engine/data/series.tsv и faults.tsv
//   mise run engine:proof -- edits --seed 7 --steps 40 [--hard] [--sdk версия] [--each 1]
//   mise run engine:proof -- faults           нарочные ошибки движка, каждую обязано найти то же сравнение
#:include ../scripts/lib/Options.cs
#:include ../scripts/lib/Probe.cs
#:include ../scripts/lib/Build.cs
#:include ../profiling/lib/Shell.cs
#:include ../profiling/lib/Table.cs
#:include study/Sources.cs
#:include proof/Repositories.cs
#:include proof/Evaluation.cs
#:include proof/Zoo.cs
#:include proof/Edits.cs
#:include proof/Engine.cs
#:include proof/Trees.cs
#:include ../worker/src/Engine/AssetManifest.cs
#:include proof/Reference.cs
#:include proof/Series.cs
#:include proof/Randomness.cs

//   mise run engine:proof -- repositories [--list файл] [имя ...]   настоящие репозитории; без имён и --list пишет engine/data/coverage.tsv, --resume продолжает прерванный прогон,
//                                                                   --strict завершается ошибкой, если движок отказал, упал или разошёлся со стоком (так проверяет CI на macOS)
//   mise run engine:proof -- evaluation [имя ...]     свойства, элементы и пакеты всех проектов против MSBuild и NuGet
//   mise run engine:proof -- stock [--list файл] [--runs 4] имя ...  случайна ли сама стоковая сборка: повторные сборки с нуля, пишет engine/data/stock.tsv
return Host.Script(() =>
{
    var options = new Options(args, "all [--seeds 10] [--steps 30], edits [--seed 1] [--steps 10] [--each 1] [--hard] [--sdk версия], faults [--sdk версия], repositories [--list файл] [--resume] [--strict] [имя ...], evaluation [имя ...], stock [--list файл] [--runs 4] имя ...", ["--seed", "--seeds", "--steps", "--each", "--sdk", "--runs", "--list"], ["--hard", "--resume", "--strict"]);
    var sdk = options["--sdk"] ?? Build.Versions()[^1].Version;
    var seed = int.Parse(options["--seed"] ?? "1");
    var steps = int.Parse(options["--steps"] ?? "8");
    var each = int.Parse(options["--each"] ?? "1");
    var list = options["--list"];
    switch (options.Rest.FirstOrDefault())
    {
        case null:
            Series.Run(sdk, seed, steps, each, isHard: false);
            Series.Run(sdk, seed, steps, each, isHard: true);
            break;
        case "all":
            Series.All(["10.0.404", "11.0.100"], int.Parse(options["--seeds"] ?? "10"), int.Parse(options["--steps"] ?? "30"));
            break;
        case "edits":
            Series.Run(sdk, seed, steps, each, options.Has("--hard"));
            break;
        case "repositories":
            // Все имена в любом порядке — тоже полный прогон: так важные репозитории идут первыми.
            var picked = Source.Pick([.. options.Rest.Skip(1)], list);
            Repositories.Run(picked, list is null && picked.Select(source => source.Name).ToHashSet().SetEquals(Source.All.Select(source => source.Name)), options.Has("--resume"), options.Has("--strict"), list);
            break;
        case "evaluation":
            Evaluation.Run([.. options.Rest.Skip(1)]);
            break;
        case "stock":
            Randomness.Run(Source.Pick([.. options.Rest.Skip(1)], list), int.Parse(options["--runs"] ?? "4"));
            break;
        case "faults":
            Series.Faults(sdk);
            break;
        case var other:
            throw new Refusal($"неизвестная команда {other}");
    }
});
