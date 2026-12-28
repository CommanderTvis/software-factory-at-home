#!/usr/bin/env dotnet
// Исследование для движка сборки. Документ docs/build-engine.md строится по этим данным.
//   mise run engine:study -- survey [имя ...]   собрать репозитории из engine/study/repositories.txt и посчитать цели и задачи
//   mise run engine:study -- fetch [имя ...]    только скачать исходники
//   mise run engine:study -- clean [--runs 1] [имя ...]   сборка с нуля и с пустым хранилищем: время, процессор, память, размер проекта (Linux)
//   mise run engine:study -- measure [--runs 3] сток и движок на nopCommerce: время, процессор, память (Linux)
//   mise run engine:study -- hits [--runs 3]    OrchardCore: полное попадание в той же папке и в другом worktree, правка, сборка и один тест (Linux)
#:package Microsoft.Build@18.12.2
#:include ../scripts/lib/Options.cs
#:include ../scripts/lib/Host.cs
#:include ../profiling/lib/Shell.cs
#:include ../profiling/lib/Table.cs
#:include study/Log.cs
#:include study/Sources.cs
#:include study/Survey.cs
#:include study/Meter.cs
#:include study/Measure.cs
#:include study/CleanBuild.cs
#:include study/Hits.cs

return Host.Script(() =>
{
    var options = new Options(args, "survey [--again] [--logs: только собрать журналы] [имя ...], fetch [имя ...], clean [--runs 1] [имя ...], measure [--runs 3], hits [--runs 3]", ["--runs"], ["--again", "--logs"]);
    // measure идёт на одном nopCommerce.
    var sources = Source.Pick([.. options.Rest.Skip(1)]);
    switch (options.Rest.FirstOrDefault())
    {
        case "fetch":
            foreach (var source in sources)
                source.Fetch();
            break;
        case "survey":
            Survey.Collect(sources, options.Has("--again"));
            if (!options.Has("--logs"))
                Survey.Tabulate(sources, "mise run engine:study -- survey");
            break;
        case "clean":
            CleanBuild.Run(sources, int.Parse(options["--runs"] ?? "1"));
            break;
        case "measure":
            Measure.Run(int.Parse(options["--runs"] ?? "3"));
            break;
        case "hits":
            Hits.Run(int.Parse(options["--runs"] ?? "3"));
            break;
        default:
            throw new Refusal("команды: survey, fetch, clean, measure, hits");
    }
});
