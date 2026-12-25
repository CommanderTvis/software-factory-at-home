#!/usr/bin/env dotnet
// Замеры ядер и памяти воркера и таблицы docs/scheduling.md по ним. Нужны Linux с cgroup v1, root, git, сеть при подготовке
// и собранный artifacts/dist.
//
//   dotnet run --file profiling/scheduling.cs -- prepare                 скачать проекты, создать worktree и планы MSBuild
//   dotnet run --file profiling/scheduling.cs -- measure                 все замеры подряд, несколько часов
//   dotnet run --file profiling/scheduling.cs -- measure memory --configs server,workstation --cores 4 --budgets 4000 --runs 1
//   dotnet run --file profiling/scheduling.cs -- report [--check]        вписать таблицы в docs/scheduling.md или только сверить
//
// Замеры: memory (память по стадиям), headline (главные числа), wakeups (простой с настоящими сроками), real (время на 1, 2 и 4 ядрах),
// trace (записи для расчёта). --config 'имя:ПЕРЕМЕННАЯ=значение,...' добавляет свои настройки рантайма, --data папка пишет не в проект.
// Рабочая папка ~/.cache/sfah-scheduling, другую задаёт SCHEDULING_WORK.
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Schedule.cs
#:include lib/Bench.cs
#:include lib/Tables.cs

using System.Globalization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
return Provenance.Run(() =>
{
    var words = new List<string>();
    var options = new Dictionary<string, string>();
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i] == "--check")
            options["--check"] = "";
        else if (args[i] is "--configs" or "--config" or "--cores" or "--budgets" or "--runs" or "--data")
            options[args[i]] = i + 1 < args.Length ? args[i + 1] : throw new Refusal($"у {args[i]} нет значения");
        else if (args[i].StartsWith('-'))
            throw new Refusal($"неизвестный параметр {args[i]}");
        else
            words.Add(args[i]);
        if (args[i].StartsWith("--", StringComparison.Ordinal) && args[i] != "--check")
            i++;
    }
    var data = options.GetValueOrDefault("--data") ?? Path.Combine(Provenance.Root, "profiling/results/scheduling");
    switch (words)
    {
        case ["prepare"]:
            Bench.Prepare();
            break;
        case ["measure", .. var what]:
            Bench.Measure(what is [] ? Bench.All : [.. what], options, data, string.Join(' ', args));
            break;
        case ["report"]:
            Tables.Write(data, Path.Combine(Provenance.Root, "docs/scheduling.md"), options.ContainsKey("--check"));
            break;
        default:
            throw new Refusal("нужно: prepare, measure [замер ...] или report [--check], подробности в начале profiling/scheduling.cs");
    }
});
