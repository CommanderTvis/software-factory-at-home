// Сводит прогоны в таблицы: ход памяти из прогона без помех, состав живой кучи из снимков.
// Снимок переносится по фазе и доле фазы, между снимками состав меняется линейно. Подгонки нет: чего не хватает до измеренной
// памяти, то и есть мусор, а его размер сверяется с кучей в самих снимках.

/// <summary>Состав памяти в байтах: живое по областям, из него то, что держит корень, анонимная память вне кучи и мусор.</summary>
internal sealed record State(double[] Live, double[] Held, double Outside, double Garbage)
{
    /// <summary>Метаданные ссылок лежат в обычной памяти, поэтому переходят из runtime в metadata.</summary>
    public static State Of(Shot shot)
    {
        double[] live = [.. Study.Heap.Select(area => (double)shot.Values[$"live.{area}"])];
        double[] held = [.. Study.Heap.Select(area => (double)shot.Values[$"shared.{area}"])];
        var metadata = Array.IndexOf(Study.Heap, "metadata");
        live[metadata] += shot.Values["native.metadata"];
        held[metadata] += shot.Values["native.shared"];
        return new State(live, held, shot.Outside - shot.Values["native.metadata"], shot.Heap - shot.Live);
    }

    public static State Mix(State a, State b, double share)
    {
        double Between(double x, double y) => x + (y - x) * share;
        return new State([.. a.Live.Zip(b.Live, Between)], [.. a.Held.Zip(b.Held, Between)], Between(a.Outside, b.Outside), Between(a.Garbage, b.Garbage));
    }
}

/// <summary>Состав кучи как функция времени прогона без помех.</summary>
internal sealed class Track
{
    private readonly (double At, State State)[] _points;

    public State First => _points[0].State;

    public Track(Scenario shots, Scenario plain)
    {
        var (phases, end) = plain.Boundaries();
        var begins = phases.ToDictionary(p => p.Phase, p => p.At);
        var (source, sourceEnd) = shots.Boundaries();
        var common = source.Where(p => begins.ContainsKey(p.Phase)).ToArray();
        var points = new List<(double At, State State)>();
        if (shots.Idle is { } idle)
            points.Add((0, State.Of(idle)));
        else
            points.Add((plain.Rows.First(row => row[1] + row[2] + row[3] > 0)[0] - plain.Started, new State(new double[Study.Heap.Length], new double[Study.Heap.Length], 0, 0)));
        foreach (var shot in shots.Shots)
        {
            var at = shots.Active(shot.At);
            var index = Math.Max(0, common.Count(p => p.At <= at) - 1);
            var (phase, start) = common[index];
            var stop = index + 1 < common.Length ? common[index + 1].At : sourceEnd;
            var left = begins[phase];
            var right = index + 1 < common.Length ? begins[common[index + 1].Phase] : end;
            var share = Math.Min(1.0, (at - start) / Math.Max(stop - start, 1e-6));
            points.Add((left + share * (right - left), State.Of(shot)));
        }
        _points = [.. points.OrderBy(p => p.At)];
    }

    public State At(double time)
    {
        var index = _points.Count(p => p.At <= time);
        if (index == 0)
            return _points[0].State;
        if (index == _points.Length)
            return _points[^1].State;
        var ((t0, a), (t1, b)) = (_points[index - 1], _points[index]);
        return State.Mix(a, b, (time - t0) / Math.Max(t1 - t0, 1e-9));
    }
}

internal static class Join
{
    private const int MaxMoments = 400;

    /// <summary>Что проверка worktree берёт у корня в каждой фазе и что у прошлой сборки берёт сборка через подмену.</summary>
    private static readonly Dictionary<string, Dictionary<string, string>> s_fromRoot = new()
    {
        ["sfah-worktree"] = new()
        {
            ["start"] = "plan", ["parse"] = "trees", ["refs"] = "metadata", ["generators"] = "generator state", ["declare"] = "symbols",
            ["bodies"] = "unchanged files", ["analyze"] = "diagnostics", ["emit"] = "reference assembly",
        },
        ["sfah-build-worktree"] = new() { ["parse"] = "green trees", ["refs"] = "metadata" },
    };

    /// <summary>Память процесса в момент опроса, разложенная по областям.</summary>
    public static double[] Split(double anonymous, double file, double shared, State state)
    {
        double[] areas = [file + shared + state.Outside, .. state.Live];
        return [.. areas, anonymous + file + shared - areas.Sum()];
    }

    /// <summary>Между снимками состав может оказаться больше измеренной памяти. Тогда мусора нет, а куча ужимается до измеренного.</summary>
    public static double[] Fit(double[] now, double measured)
    {
        if (now[^1] >= 0)
            return now;
        var live = now[1..^1].Sum();
        var room = Math.Max(0, measured - now[0]);
        return [Math.Min(now[0], measured), .. now[1..^1].Select(value => value * room / live), 0];
    }

    /// <summary>Не больше MaxMoments опросов: равномерно, но с пиком и границами фаз.</summary>
    private static IEnumerable<double[]> Pick(List<double[]> rows, IEnumerable<double> keep)
    {
        double Sum(int i) => rows[i][1] + rows[i][2] + rows[i][3];
        var wanted = new SortedSet<int> { 0, rows.Count - 1, Enumerable.Range(0, rows.Count).MaxBy(Sum) };
        foreach (var at in keep)
            wanted.Add(Math.Min(rows.Count(row => row[0] < at), rows.Count - 1));
        var step = Math.Max(1.0, rows.Count / (double)(MaxMoments - wanted.Count));
        for (var i = 0; i < (int)(rows.Count / step); i++)
            wanted.Add((int)(i * step));
        return wanted.Take(MaxMoments).Select(i => rows[i]);
    }

    private sealed record Tables(List<object[]> Moments, List<object[]> Summary, List<object[]> Runs, List<object[]> Shots, List<object[]> Error);

    private static void Add(Tables tables, Series series, string group, string name)
    {
        var (plain, runs) = series.Measured(group, name);
        var shots = Session.Load(series.Folder(group, "shots"))[name];
        var track = new Track(shots, plain);
        var (phases, _) = plain.Boundaries();
        var rows = shots.Idle is null ? plain.Rows.Where(row => row[1] + row[2] + row[3] > 0).ToList() : plain.Rows;
        double[]? begin = null, first = null;
        if (shots.Idle is not null)
            begin = Split(rows[0][1], rows[0][2], rows[0][3], track.At(rows[0][0] - plain.Started));
        if (shots.First is not null)
            first = Split(plain.Held![0], plain.Held[1], plain.Held[2], State.Of(shots.First));

        var used = name != "sfah-worktree" || (plain.Status ?? "").Contains("\"rootChecks\":1") ? s_fromRoot.GetValueOrDefault(name) : null;
        var garbage = new List<(double Joined, double Shot)>();
        foreach (var row in Pick(rows, phases.Select(p => plain.Started + p.At)))
        {
            var time = row[0] - plain.Started;
            var state = track.At(time);
            var measured = row[1] + row[2] + row[3];
            var now = Split(row[1], row[2], row[3], state);
            var phase = phases[Math.Max(0, phases.Count(p => p.At <= time) - 1)].Phase;
            var label = used?.GetValueOrDefault(phase) is { } taken ? $"{phase} [root: {taken}]" : phase;
            garbage.Add((now[^1], state.Garbage));
            now = Fit(now, measured);
            for (var i = 0; i < Study.Areas.Length; i++)
            {
                double value = now[i], shared = 0;
                if (first is not null)
                {
                    shared = first[i];
                    value += shared;
                    if (i == 0)
                    {
                        // Файлы компилятора и рантайма у двух серверов одни и те же, их страницы в памяти одни.
                        value -= Math.Min(row[2], plain.Held![1]);
                        shared = Math.Min(shared, value);
                    }
                }
                else if (name == "sfah-worktree" && i > 0 && i <= Study.Heap.Length)
                {
                    // До остального, что жило до начала проверки, корень не достаёт: это статические данные компилятора.
                    shared = Math.Min(value, state.Held[i - 1] + Math.Max(0, track.First.Live[i - 1] - track.First.Held[i - 1]));
                }
                else if (begin is not null)
                {
                    shared = Math.Max(0, Math.Min(value, begin[i]));
                }
                tables.Moments.Add([name, (long)Math.Round(time * 1000), label, Study.Areas[i], value / Study.Mb, shared / Study.Mb]);
            }
        }

        double Peak(Scenario run) => first is null ? run.Rows.Max(row => row[1] + row[2] + row[3])
            : run.Rows.Max(row => row[1] + row[2] + row[3] - Math.Min(row[2], run.Held![1])) + run.Held!.Sum();
        var idle = Session.Load(series.Folder(group, "idle"))[name];
        double[] seconds = [.. runs.Select(run => run.Ended - run.Started)];
        tables.Summary.Add([name, Numbers.Median(seconds), seconds.Min(), seconds.Max(), runs.Length, Numbers.Median(runs.Select(Peak)) / Study.Mb, idle.Retained!.Value, Numbers.Median(runs.Select(run => run.Cpu))]);
        for (var i = 0; i < runs.Length; i++)
            tables.Runs.Add([name, i + 1, seconds[i], Peak(runs[i]) / Study.Mb, runs[i].Cpu, runs[i].Steal]);
        double[] difference = [.. garbage.Select(g => Math.Abs(g.Joined - g.Shot))];
        tables.Error.Add([name, shots.Shots.Count, Math.Max(0, garbage.Max(g => -g.Joined)) / Study.Mb, garbage.Count(g => g.Joined < 0), Numbers.Median(difference) / Study.Mb, difference.Max() / Study.Mb, shots.Boundaries().End]);
        AddShots(tables, name, shots);
    }

    /// <summary>Сами снимки в МБ: сколько в куче живого, сколько всех объектов и сколько памяти кучи занято.</summary>
    private static void AddShots(Tables tables, string name, Scenario shots)
    {
        var (phases, _) = shots.Boundaries();
        foreach (var (shot, at) in shots.Shots.Select(s => (s, s.At)).Prepend((shots.Idle!, shots.Started)).Where(p => p.Item1 is not null))
        {
            var time = shots.Active(at);
            tables.Shots.Add([name, (long)Math.Round(time * 1000), phases[Math.Max(0, phases.Count(p => p.At <= time) - 1)].Phase, .. State.Of(shot).Live.Select(v => (object)(v / Study.Mb)),
                shot.Live / Study.Mb, shot.Values["heap.objects"] / Study.Mb, shot.Heap / Study.Mb, shot.Memory.Sum() / Study.Mb]);
        }
    }

    /// <summary>
    /// Сверка снимков с независимым измерением. Стоковый компилятор с метками фаз (trace.patch) на каждой границе сам делает полную сборку
    /// мусора и сообщает, сколько живо. Рядом живое по снимкам stock-root на той же границе.
    /// </summary>
    private static IEnumerable<object[]> Live(Series series)
    {
        var shots = Session.Load(series.Folder("stock", "shots"))["stock-root"];
        (double At, double Live)[] points = [(0, shots.Idle!.Live), .. shots.Shots.Select(shot => (shots.Active(shot.At), shot.Live))];
        var starts = shots.Boundaries().Phases.ToDictionary(p => p.Phase, p => p.At);
        foreach (var row in Table.Read(series.LiveLog))
        {
            // Метка ставится в конце фазы. Своя фаза начинается там же, где кончилась названная в журнале.
            var phase = row["фаза"] switch { "parse" => "refs", "references" => "generators", "generators" => "declare", "declarations" => "bodies", "methods" => "analyze", "docs+usings" => "emit", _ => "" };
            if (!starts.TryGetValue(phase, out var at))
                continue;
            var next = Math.Clamp(points.Count(p => p.At < at), 1, points.Length - 1);
            var (a, b) = (points[next - 1], points[next]);
            var joined = a.Live + (b.Live - a.Live) * Math.Clamp((at - a.At) / Math.Max(b.At - a.At, 1e-9), 0, 1);
            yield return [phase, Numbers.Parse(row["живое"]) / Study.Mb, joined / Study.Mb];
        }
    }

    /// <summary>Пишет таблицы ряда и возвращает их пути. Первой идёт таблица, по которой назван паспорт.</summary>
    public static string[] Write(Series series)
    {
        Directory.CreateDirectory(Study.Results);
        var tables = new Tables([], [], [], [], []);
        var measured = series.Groups.SelectMany(group => Study.Scenarios[group]).ToHashSet();
        foreach (var group in series.Groups)
        {
            foreach (var name in Study.Scenarios[group].Where(name => !name.EndsWith('~')))
                Add(tables, series, group, name);
        }
        Write(series.Table(".tsv"), ["scenario", "ms", "phase", "area", "mb", "shared_mb"], tables.Moments);
        Write(series.Table(".summary.tsv"), ["scenario", "seconds", "min", "max", "runs", "peak_mb", "retained_mb", "cpu_s"], tables.Summary);
        Write(series.Table(".runs.tsv"), ["scenario", "run", "seconds", "peak_mb", "cpu_s", "steal_pct"], tables.Runs);
        Write(series.Table(".shots.tsv"), ["scenario", "ms", "phase", .. Study.Heap, "heap_live", "heap_objects", "heap_memory", "process"], tables.Shots);
        Write(series.Table(".error.tsv"), ["scenario", "shots", "over_mb", "over_moments", "garbage_median_diff", "garbage_max_diff", "shot_seconds"], tables.Error);

        // Ряд дополняют по группам: строки сценариев, которых в этом замере не было, остаются.
        void Write(string path, string[] header, List<object[]> rows)
        {
            var kept = File.Exists(path) ? File.ReadLines(path).Skip(1).Select(line => line.Split('\t')).Where(f => !measured.Contains(f[0])).Select(f => (object[])f) : [];
            string[] order = [.. Study.Scenarios.Values.SelectMany(names => names)];
            Table.Write(path, header, kept.Concat(rows).OrderBy(row => Array.IndexOf(order, (string)row[0])).ToArray());
        }
        Console.Write(File.ReadAllText(series.Table(".summary.tsv")) + File.ReadAllText(series.Table(".error.tsv")));
        var written = new List<string> { ".tsv", ".summary.tsv", ".runs.tsv", ".shots.tsv", ".error.tsv" };
        if (series.Groups.Contains("stock") && File.Exists(series.LiveLog))
        {
            Table.Write(series.Table(".live.tsv"), ["phase_start", "live_after_gc_mb", "live_in_shots_mb"], Live(series));
        }
        if (File.Exists(series.Table(".live.tsv")))
            written.Add(".live.tsv");
        return [.. written.Select(series.Table)];
    }
}
