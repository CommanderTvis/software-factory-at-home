#!/usr/bin/env dotnet
// Память процесса агента: запускается самим агентом и минуту смотрит на своего предка. Пишет bench/results/agent.tsv.
//
//   mise run bench:agent [-- --name claude] [--seconds 60]
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Results.cs

using System.Diagnostics;
using System.Globalization;

return Provenance.Run(() =>
{
    var given = args.Chunk(2).ToDictionary(pair => pair[0], pair => pair.Length == 2 ? pair[1] : throw new Refusal($"у {pair[0]} нет значения"));
    if (given.Keys.Except(["--name", "--seconds"]).FirstOrDefault() is { } unknown)
        throw new Refusal($"не понят параметр {unknown}, есть --name и --seconds");
    var name = given.GetValueOrDefault("--name", "claude");

    // Предок, а не любой процесс с таким именем: рядом могут работать чужие.
    var pid = Environment.ProcessId;
    while (File.ReadAllText($"/proc/{pid}/comm").Trim() != name)
        pid = Status(pid, "PPid") is > 1 and var parent ? (int)parent : throw new Refusal($"среди предков нет процесса {name}: команду запускает сам агент");

    var started = Process.GetProcessById(pid).StartTime;
    var rows = new List<string> { string.Join('\t', "time", "process", "age_s", "pss_mb", "rss_mb", "peak_rss_mb") };
    for (var left = int.Parse(given.GetValueOrDefault("--seconds", "60"), CultureInfo.InvariantCulture); left > 0; left -= 5)
    {
        var pss = File.ReadLines($"/proc/{pid}/smaps_rollup").First(line => line.StartsWith("Pss:", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
        rows.Add(string.Join('\t', DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), name, $"{(long)(DateTime.Now - started).TotalSeconds}",
            Mb(long.Parse(pss, CultureInfo.InvariantCulture)), Mb(Status(pid, "VmRSS")), Mb(Status(pid, "VmHWM"))));
        Console.WriteLine(rows[^1]);
        Thread.Sleep(5000);
    }
    var path = Path.Combine(Results.Folder, "agent.tsv");
    File.WriteAllText(path, string.Join('\n', rows) + "\n");
    Provenance.Write([path], "mise run bench:agent" + (args.Length > 0 ? " -- " + string.Join(' ', args) : ""), [], [("runs", $"{rows.Count - 1}")], ["bench/agent.cs"]);

    static string Mb(long kb) => Results.Fixed(kb / 1024.0, 0);

    static long Status(int pid, string field) =>
        long.Parse(File.ReadLines($"/proc/{pid}/status").First(line => line.StartsWith(field + ":", StringComparison.Ordinal)).Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture);
});
