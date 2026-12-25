#!/usr/bin/env dotnet
// Первый проход: классы сборок по events.tsv, правила в lib/Classes.cs. Пишет results/builds.tsv.
//
//   dotnet run --file agents/classify.cs                          все сеансы на C#
//   dotnet run --file agents/classify.cs -- --events ФАЙЛ         напечатать классы для другого файла
//   dotnet run --file agents/classify.cs -- second ПАПКА          случайная треть для второго прохода: ход сеанса без классов
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Common.cs
#:include lib/Classes.cs

using System.Security.Cryptography;
using System.Text;

return Provenance.Run(() =>
{
    var other = Array.IndexOf(args, "--events") is >= 0 and var at ? args[at + 1] : null;
    var results = Path.Combine(Study.Folder, "results");
    var sessions = Table.Read(other ?? Path.Combine(results, "events.tsv")).Select(r => new Event(r)).Where(e => !e.Session.StartsWith("ts")).GroupBy(e => e.Session).ToArray();
    if (args.FirstOrDefault() == "second")
    {
        Second(args[1], sessions);
        return;
    }
    var rows = sessions.SelectMany(s => Classes.Of([.. s], false).Select(b => (object?[])[s.Key, b.Call.N, b.Verb, b.Class, b.Why, b.Unchanged, b.CompileFailed, b.Call.Code, b.Call.Wall, b.Call.Cpu, b.Call.Peak, string.Join(", ", b.Cheaper), b.Said, b.Command?.Description, b.Next, Classes.Cut(b.Call.Text, 200)])).ToArray();
    if (other is not null)
        foreach (var row in rows)
            Console.WriteLine(string.Join(" | ", row));
    else
        Table.Write(Path.Combine(results, "builds.tsv"), ["session", "n", "verb", "class", "why", "unchanged", "compile_failed", "code", "wall_s", "cpu_s", "peak_mb", "cheaper", "said", "described", "next", "command"], rows);
    Console.WriteLine(string.Join(", ", rows.GroupBy(r => r[3]).Select(g => $"{g.Key} {g.Count()}")));
});

static void Second(string folder, IGrouping<string, Event>[] sessions)
{
    Directory.CreateDirectory(folder);
    var builds = sessions.Where(s => s.Key.StartsWith("cs") && !s.Key.EndsWith("-skill")).SelectMany(s => Classes.Of([.. s], false).Select(b => (Session: s.Key, b.Call.N)))
        .OrderBy(b => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Study.Seed}/{b.Session}/{b.N}")))).ToArray();
    var third = builds.Take((builds.Length + 2) / 3).ToArray();
    Table.Write(Path.Combine(folder, "to-classify.tsv"), ["session", "n"], third.Select(b => new object?[] { b.Session, b.N }));
    foreach (var session in sessions.Where(s => third.Any(b => b.Session == s.Key)))
        File.WriteAllLines(Path.Combine(folder, session.Key + ".txt"), session.Where(e => e.Kind != "look").Select(e =>
            $"[{e.N}] {e.At:0}–{e.Until:0} s {e.Kind}{(e.Background ? " (background)" : "")}: {e.Text}{(e.Description != "" ? $"  // {e.Description}" : "")}"
            + (e.Kind == "call" ? $"  folder={e.Folder} exit={e.Code} cut={e.Cut} source_before={e.State} source_after={e.After}" + (e.Nested != "" ? $" inner={e.Nested}" : "") : e.After != "" ? $"  source_after={e.After}" : "")
            + (e.Codes != "" ? $"  errors shown: {e.Codes}" : "")));
    Console.WriteLine($"сборок {builds.Length}, во второй проход {third.Length}");
}
