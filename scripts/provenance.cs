#!/usr/bin/env dotnet
// Паспорт замера из командной строки, для скриптов на bash. Устройство описано в lib/Provenance.cs.
//
//   dotnet run --file scripts/provenance.cs -- write --command 'mise run ...' [--source имя=адрес@коммит] [--code папка] [--set ключ=значение] [--append] данные.tsv [ещё.tsv]
//   dotnet run --file scripts/provenance.cs -- check данные.tsv ...
#:property PublishAot=false
#:include lib/Provenance.cs

return Provenance.Run(() =>
{
    var options = new List<(string Name, string Value)>();
    var files = new List<string>();
    for (var i = 1; i < args.Length; i++)
    {
        if (args[i] == "--append")
            options.Add((args[i], ""));
        else if (args[i].StartsWith("--", StringComparison.Ordinal))
            options.Add(i + 1 < args.Length ? (args[i], args[++i]) : throw new Refusal($"у {args[i]} нет значения"));
        else
            files.Add(args[i]);
    }
    string[] Values(string name) => [.. options.Where(o => o.Name == name).Select(o => o.Value)];
    (string, string)[] Pairs(string name) => [.. Values(name).Select(v => v.Split('=', 2)).Select(p => p.Length == 2 ? (p[0], p[1]) : throw new Refusal($"{name}: нужно имя=значение"))];
    if (options.FirstOrDefault(o => o.Name is not ("--command" or "--source" or "--code" or "--set" or "--append")).Name is { } unknown)
        throw new Refusal($"неизвестный параметр {unknown}");

    switch (args.FirstOrDefault())
    {
        case "write" when files.Count > 0 && Values("--command") is [var command]:
            Console.WriteLine(Provenance.Write(files, command, Pairs("--source"), Pairs("--set"), Values("--code") is { Length: > 0 } code ? code : null, Values("--append").Length > 0));
            break;
        case "check" when files.Count > 0:
            foreach (var file in files)
                Console.WriteLine($"{file}: данные те же" + (Provenance.Outdated(Provenance.Load(file)) is { Length: > 0 } changed ? $", но с тех пор изменились {string.Join(", ", changed)}" : ", код тот же"));
            break;
        default:
            throw new Refusal("нужно: write --command КОМАНДА ФАЙЛ... или check ФАЙЛ...");
    }
});
