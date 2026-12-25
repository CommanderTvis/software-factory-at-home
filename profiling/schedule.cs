#!/usr/bin/env dotnet
// Расписание проверки решения: сколько в ней работы, каков критический путь и сколько она заняла бы на другой машине.
//
// Вход — запись воркера с SFAH_TRACE, снятая с SFAH_PARALLEL=1: только тогда процессорное время стадии принадлежит ей одной.
// Файл .gz читается без распаковки.
//
//   dotnet run --file profiling/schedule.cs -- запись.tsv [--cores 4] [--slow 0.4] [--limit N] [--stages]
//
//   --cores    ядер у машины, где снята запись
//   --slow     скорость медленного ядра относительно быстрого
//   --limit    сколько проектов позволяет держать память
//   --stages   работа по стадиям и самые тяжёлые проекты
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Schedule.cs

using System.Globalization;
using System.Numerics;

return Provenance.Run(() =>
{
    var (path, cores, slow, limit, stages) = ("", 4, 0.4, (int?)null, false);
    for (var i = 0; i < args.Length; i++)
    {
        string Value() => i + 1 < args.Length ? args[++i] : throw new Refusal($"у {args[i]} нет значения");
        T Number<T>() where T : struct, INumberBase<T> => args[i] is var name && T.TryParse(Value(), NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
            ? number : throw new Refusal($"{name}: нужно число");
        switch (args[i])
        {
            case "--cores": cores = Number<int>(); break;
            case "--slow": slow = Number<double>(); break;
            case "--limit": limit = Number<int>(); break;
            case "--stages": stages = true; break;
            case var option when option.StartsWith('-') || path != "": throw new Refusal($"непонятный параметр {option}");
            case var file: path = file; break;
        }
    }
    if (path == "" || cores < 1)
        throw new Refusal("нужно: запись.tsv [--cores 4] [--slow 0.4] [--limit N] [--stages]");
    Console.Write(Schedule.Describe(Schedule.Load(path), cores, slow, limit, stages));
});
