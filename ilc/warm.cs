#!/usr/bin/env dotnet
// Тёплый ILC против опубликованного после правки одного тела метода: время компилятора, память и совпадение файлов.
//   mise run ilc:warm -- [--runs 5] [--subject имя]
// Каждый повтор начинает с нового процесса. SourceGit повторяется не больше трёх раз. Данные с паспортом: ilc/results/warm.tsv.
#:include lib/Ilc.cs
#:include lib/Sampler.cs
#:include warm/Edits.cs
#:include warm/Pair.cs
#:include ../scripts/lib/Options.cs

using System.Diagnostics;
using System.Globalization;

return Host.Script(() =>
{
    var options = new Options(args, "mise run ilc:warm -- [--runs 5] [--subject имя]", ["--runs", "--subject"]);
    var runs = int.Parse(options["--runs"] ?? "5", CultureInfo.InvariantCulture);
    var subjects = options["--subject"] is { } name ? [Subject.Find(name)] : Subject.All;
    Ilc.Build();
    List<string> rows = ["subject\trun\tstock_s\tstock_mb\tfirst_s\tfirst_same\twarm_s\twarm_same\toutcome\tkept_mb\tpeak_mb"];
    foreach (var subject in subjects)
    {
        var edits = Lab.Edits(subject);
        for (var run = 1; run <= (subject.Url is null ? runs : Math.Min(runs, 3)); run++)
        {
            using var pair = new WarmPair(subject, Ilc.Tools);
            pair.Apply(edits[0]);
            var before = pair.Clean();
            var first = pair.Warm();
            pair.Apply(edits[1]);
            Compiled clean;
            long memory;
            using (var sampler = new Sampler())
            {
                clean = pair.Clean();
                sampler.Dispose();
                memory = sampler.Peak("ilc");
            }
            var warm = pair.Warm();
            using var server = pair.Server() ?? throw new Refusal($"{subject.Name}: тёплого процесса нет: {warm.Outcome}");
            // Сервер собирает мусор сразу после ответа.
            Thread.Sleep(3000);
            server.Refresh();
            rows.Add(string.Join('\t', subject.Name, run, Ilc.Number(clean.Seconds), memory, Ilc.Number(first.Seconds), Same(before, first), Ilc.Number(warm.Seconds), Same(clean, warm),
                warm.Outcome.Split(' ')[0], server.WorkingSet64 >> 20, server.PeakWorkingSet64 >> 20));
            Console.WriteLine(rows[^1]);
        }
    }
    var data = Host.At("ilc/results/warm.tsv");
    File.WriteAllLines(data, rows);
    Provenance.Write([data], $"mise run ilc:warm -- --runs {runs}", subjects.Where(s => s.Url is not null).Select(s => (s.Name, $"{s.Url} {s.Commit}")),
        [("sdk", Ilc.Sdk), ("ilc", Ilc.Version)], [.. Ilc.Code, "ilc/warm.cs", "ilc/warm"]);
    Console.WriteLine(data);
});

static int Same(Compiled clean, Compiled warm) => clean.Code == 0 && clean.Hash.Length > 0 && clean.Hash == warm.Hash && clean.Text == warm.Text ? 1 : 0;
