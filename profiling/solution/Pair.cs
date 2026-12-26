// Два разных решения в одном демоне: складывается ли память. Каждое решение проверяется одно, потом оба сразу, каждый раз с нового
// демона без кэша. Шаг first — первое рабочее дерево каждого решения, second — второе дерево, где отличается одна строка.
using System.Text.Json;

internal static class Pair
{
    private sealed record Part(string Name, string Solution, string[] Trees, int Projects);

    private sealed record Row(string Step, double Seconds, double Peak, double Cpu, double Alive, int Workers, double Worker);

    public static string Measure(string[] names, int runs)
    {
        Part[] parts = [.. names.Select(name =>
        {
            Shop.Use(name);
            if (!Directory.Exists(Shop.Cases))
                throw new Refusal($"{name}: сначала mise run profile:solution -- --project {name} subject");
            Shop.Clean();
            return new Part(name, Shop.Project.Solution, Shop.Trees, Shop.Projects());
        })];
        (string Name, Part[] Parts)[] setups = [(names[0], [parts[0]]), (names[1], [parts[1]]), ("together", parts)];
        var measured = new List<(string Setup, int Run, Row Row)>();
        for (var run = 1; run <= runs; run++)
        {
            foreach (var (name, chosen) in setups)
                measured.AddRange(Series(name, chosen).Select(row => (name, run, row)));
        }

        var folder = Path.Combine(Toolchain.Repo, "profiling/results/solution");
        string[] files = [Path.Combine(folder, $"{names[0]}+{names[1]}.tsv"), Path.Combine(folder, $"{names[0]}+{names[1]}.summary.tsv")];
        Table.Write(files[0], ["setup", "step", "run", "seconds", "peak_mb", "cpu_s", "alive_mb", "workers", "worker_mb"],
            measured.Select(m => (object[])[m.Setup, m.Row.Step, m.Run, m.Row.Seconds, m.Row.Peak, m.Row.Cpu, m.Row.Alive, m.Row.Workers, m.Row.Worker]));
        (string Name, Func<Row, double> Of)[] columns = [("seconds", r => r.Seconds), ("peak_mb", r => r.Peak), ("cpu_s", r => r.Cpu), ("alive_mb", r => r.Alive), ("worker_mb", r => r.Worker)];
        // calculated — сумма медиан двух решений поодиночке, together — медиана замера вдвоём.
        Table.Write(files[1], ["step", "value", names[0], names[1], "calculated", "together", "together_min", "together_max"], measured.Select(m => m.Row.Step).Distinct().SelectMany(step => columns.Select(column =>
        {
            double[] Of(string setup) => [.. measured.Where(m => m.Setup == setup && m.Row.Step == step).Select(m => column.Of(m.Row))];
            var (one, two, both) = (Numbers.Median(Of(names[0])), Numbers.Median(Of(names[1])), Of("together"));
            return (object[])[step, column.Name, one, two, one + two, Numbers.Median(both), both.Min(), both.Max()];
        })));
        Console.Write(File.ReadAllText(files[1]));
        return Provenance.Write(files, $"mise run profile:solution -- --pair {string.Join(',', names)} --runs {runs}", names.Select(Project.Find).Select(p => (p.Name, $"{p.Url}@{p.Commit}")),
            [("sdk", string.Join(", ", names.Select(n => $"{n} {Project.Find(n).Sdk}"))), ("runs", $"{runs}")], Rounds.Code);
    }

    private static List<Row> Series(string name, Part[] parts)
    {
        Rounds.Quiet();
        Shell.Delete(Rounds.Home);
        var rows = new List<Row>();
        using var side = new Side();
        foreach (var (step, tree) in new[] { ("first", 0), ("second", 1) })
        {
            Thread.Sleep(1500);
            var (cpu, start) = (side.Cpu, Clock.Now);
            Task.WhenAll(parts.Select(part => Task.Factory.StartNew(() =>
            {
                var answer = JsonDocument.Parse(Shell.Output("sh", side.Inside(Rounds.Sfah, "check", part.Solution, "--json"), part.Trees[tree], Rounds.Settings)).RootElement;
                if (answer.GetProperty("errors").GetInt32() > 0 || answer.GetProperty("projects").GetInt32() != part.Projects)
                    throw new Refusal($"{part.Name}: sfah проверил не всё");
            }, TaskCreationOptions.LongRunning))).GetAwaiter().GetResult();
            var (end, spent) = (Clock.Now, side.Cpu - cpu);
            Thread.Sleep(1500);
            var alive = side.Between(end, Clock.Now)[^1];
            var workers = alive.Kinds.SingleOrDefault(k => k.Name == "worker") ?? throw new Refusal("воркер не работает");
            var row = new Row(step, end - start, side.Between(start, end).Max(s => s.Total) / Study.Mb, spent, alive.Total / Study.Mb, workers.Count, workers.Bytes / Study.Mb);
            rows.Add(row);
            Console.WriteLine($"{name} {step}: {Numbers.Two(row.Seconds)} с, пик {row.Peak:F0} МБ, осталось {row.Alive:F0} МБ, воркеров {row.Workers}");
        }
        Shell.Capture(Rounds.Sfah, ["stop"], env: Rounds.Settings);
        return rows;
    }
}
