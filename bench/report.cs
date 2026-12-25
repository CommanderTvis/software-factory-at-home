#!/usr/bin/env dotnet
// Сводит bench/results/*.tsv в таблицы Markdown: медиана и размах, стоковый компилятор рядом с sfah.
// Числа с разных машин в одну таблицу не попадают: машину называет первая строка файла, версию sfah вторая.
//
//   mise run bench:report
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Results.cs

return Provenance.Run(() =>
{
    if (args.Length > 0)
        throw new Refusal("параметров нет");
    var rows = Results.Load(Results.Proven());
    foreach (var place in rows.GroupBy(row => (Repo: row["repo"], row.Machine)))
    {
        Console.Write($"## {place.Key.Repo}, {Results.English(place.Key.Machine)}\n\n");
        Console.Write("How long one agent waits, in seconds: median and range. Memory and CPU: median per step, all worktrees together.\n\n");
        Console.Write("| N | step | variant | time, s | CPU, s | peak memory, MB | after the step, MB | runs |\n");
        Console.Write("|--:|---|---|--:|--:|--:|--:|--:|\n");
        var groups = place.GroupBy(row => (N: int.Parse(row["n"]), Step: row["step"], Compiler: row["compiler"] == "sfah" ? $"Software Factory at Home {row.Version}," : row["compiler"], Variant: row["variant"]))
            .OrderBy(g => g.Key.N).ThenBy(g => Array.FindIndex(Results.Steps, s => s.Name == g.Key.Step)).ThenBy(g => g.Key.Compiler != "stock");
        foreach (var group in groups)
        {
            var good = group.Where(row => row.Ok).ToArray();
            var bad = group.Where(row => !row.Ok).Select(row => row["status"]).Distinct().Order(StringComparer.Ordinal).ToArray();
            string[] cells = good.Length == 0
                ? ["—", "—", "—", "—", "0"]
                : [Results.Spread([.. good.SelectMany(row => row.Walls)]),
                    .. new[] { "cpu_s", "mem_peak_mb", "mem_after_mb" }.Select(column => Results.Fixed(Results.Median(good.Select(row => row.Number(column))), 0)), $"{good.Length}"];
            if (bad.Length > 0)
                cells[0] += $" [{string.Join(", ", bad)}]";
            Console.Write($"| {group.Key.N} | {Results.Title(group.Key.Step)} | {group.Key.Compiler} {group.Key.Variant} | {string.Join(" | ", cells)} |\n");
        }
        Console.Write("\n");
        foreach (var compiler in place.Select(row => row["compiler"]).Distinct())
        {
            var disk = place.Where(row => row["compiler"] == compiler && row["disk_mb"] != "-" && row["variant"] != "project").Select(row => row.Number("disk_mb")).ToArray();
            if (disk.Length > 0)
                Console.Write($"Disk per worktree, {(compiler == "sfah" ? "Software Factory at Home" : compiler)}: {Results.Fixed(disk.Min(), 0)} to {Results.Fixed(disk.Max(), 0)} MB. ");
        }
        var steal = place.Select(row => row.Number("steal_pct")).ToArray();
        Console.Write($"CPU time stolen from the VM: median {Results.Fixed(Results.Median(steal), 1)}%, maximum {Results.Fixed(steal.Max(), 1)}%.\n\n");
    }
});
