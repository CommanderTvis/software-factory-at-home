// Расчёт расписания по записи стадий воркера. Подключается через #:include в schedule.cs и scheduling.cs.
//
// Стадия описана двумя числами: работа и та её часть, которая идёт на одном потоке. Вторая выводится из времени стадии
// на машине, где снята запись. Расчёт не знает про мусорщик, кэши процессора, частоту и диск, поэтому сначала
// его сверяют с настоящими прогонами.
using System.Globalization;
using System.IO.Compression;
using System.Text;

/// <summary>Часть стадии на одном потоке и часть, которую делят все ядра, в секундах процессорного времени.</summary>
internal readonly record struct Part(double Serial, double Parallel);

internal sealed class TracedProject
{
    public string[] Dependencies = [];
    public bool IsAnalyzer;
    public bool IsCached = true;

    /// <summary>Стадия: процессорное время и время по часам, секунды.</summary>
    public readonly OrderedDictionary<string, (double Cpu, double Wall)> Stages = [];
}

/// <param name="Slots">Постоянное число мест. Без него проект начинается, когда есть свободное ядро.</param>
/// <param name="Limit">Сколько проектов может быть начато сразу, если мест не задано.</param>
/// <param name="ByRank">Первым идёт начало самого длинного пути.</param>
/// <param name="BodiesLater">Тела ждут, пока есть проекты, которые можно начать.</param>
internal sealed record Policy(string Title, bool Pipeline, Func<int, int>? Slots = null, int? Limit = null, bool ByRank = true, bool BodiesLater = false);

internal static class Schedule
{
    private const double Nothing = 1e-9;
    private static readonly string[] s_held = ["read", "generate", "declare", "bodies", "rest", "reference"];
    private static readonly string[] s_early = ["read", "generate", "declare", "reference"];
    private static readonly string[] s_late = ["bodies", "rest"];

    /// <summary>Запросы записи: каждый — проекты по именам.</summary>
    public static List<OrderedDictionary<string, TracedProject>> Load(string path)
    {
        var requests = new List<OrderedDictionary<string, TracedProject>>();
        OrderedDictionary<string, TracedProject>? projects = null;
        foreach (var line in ReadLines(path))
        {
            var values = line.Split('\t');
            if (values[0] == "begin")
                projects = [];
            else if (projects is null)
                throw new Refusal($"{path}: запись начинается не с запроса");
            else if (values[0] == "node")
            {
                var node = Known(projects, values[1]);
                node.IsAnalyzer = values[2] == "analyzer";
                node.Dependencies = values[3].Split('|', StringSplitOptions.RemoveEmptyEntries);
            }
            else if (values[0] == "stage")
            {
                var node = Known(projects, values[1]);
                if (values[2] == "wait")
                    continue;
                node.IsCached &= values[2] is "key" or "cached" or "early";
                var (cpu, wall) = node.Stages.GetValueOrDefault(values[2]);
                node.Stages[values[2]] = (cpu + Number(values[5]) / 1000, wall + (Number(values[4]) - Number(values[3])) / 1000);
            }
            else if (values[0] == "end")
                requests.Add(projects);
        }
        return requests;

        static TracedProject Known(OrderedDictionary<string, TracedProject> projects, string name)
        {
            if (!projects.TryGetValue(name, out var project))
                projects.Add(name, project = new());
            return project;
        }

        static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
    }

    private static List<string> ReadLines(string path)
    {
        if (!File.Exists(path))
            throw new Refusal($"нет файла {path}");
        using var file = File.OpenRead(path);
        using var reader = new StreamReader(path.EndsWith(".gz", StringComparison.Ordinal) ? new GZipStream(file, CompressionMode.Decompress) : file);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return lines;
    }

    /// <summary>Работа стадии на одном потоке и на всех: время = последовательная + параллельная / ядра.</summary>
    private static Part Split((double Cpu, double Wall) stage, int cores)
    {
        if (cores == 1)
            return new(stage.Cpu, 0);
        var serial = Math.Max(0.0, Math.Min((stage.Wall - stage.Cpu / cores) / (1 - 1.0 / cores), Math.Max(stage.Cpu, 0.0)));
        return new(serial, Math.Max(stage.Cpu - serial, 0.0));
    }

    /// <summary>Что проект делает до места в очереди, до публикации ссылочной сборки и после неё.</summary>
    private static Part[][] Phases(TracedProject project, int cores, bool pipeline)
    {
        Part[] Take(params string[] names) => [.. names.Where(project.Stages.ContainsKey).Select(name => Split(project.Stages[name], cores))];
        var before = Take("key", "cached");
        if (project.IsCached)
            return [before, [], []];
        return pipeline && !project.IsAnalyzer ? [before, Take(s_early), Take(s_late)] : [before, Take(s_held), []];
    }

    private static Dictionary<string, Part[][]> Plan(OrderedDictionary<string, TracedProject> projects, int cores, bool pipeline) =>
        projects.ToDictionary(p => p.Key, p => Phases(p.Value, cores, pipeline));

    /// <summary>Самый длинный путь от начала проекта до конца проверки, если ядер хватает всем.</summary>
    private static (Dictionary<string, double> Ranks, Dictionary<string, List<string>> Dependents) Rank(
        OrderedDictionary<string, TracedProject> projects, Dictionary<string, Part[][]> plan)
    {
        const int Wide = 64;
        var dependents = projects.ToDictionary(p => p.Key, _ => new List<string>());
        foreach (var (name, project) in projects)
        {
            foreach (var dependency in project.Dependencies)
                dependents[dependency].Add(name);
        }
        var known = new Dictionary<string, double>();
        foreach (var name in projects.Keys)
            Visit(name);
        return (known, dependents);

        double Visit(string name)
        {
            if (known.TryGetValue(name, out var rank))
                return rank;
            var phases = plan[name].Select(part => Sum(part.Select(p => p.Serial + p.Parallel / Wide))).ToArray();
            return known[name] = phases[0] + phases[1] + dependents[name].Select(Visit).Aggregate(phases[2], Math.Max);
        }
    }

    public static double CriticalPath(OrderedDictionary<string, TracedProject> projects, int traced, bool pipeline) =>
        Rank(projects, Plan(projects, traced, pipeline)).Ranks.Values.DefaultIfEmpty(0).Max();

    /// <summary>Время проверки и среднее число занятых ядер.</summary>
    /// <param name="traced">Ядра машины, где снята запись.</param>
    /// <param name="speeds">Скорости ядер, быстрые первыми.</param>
    public static (double Seconds, double Busy) Simulate(OrderedDictionary<string, TracedProject> projects, int traced, double[] speeds, Policy policy)
    {
        var plan = Plan(projects, traced, policy.Pipeline);
        var (rank, dependents) = Rank(projects, plan);
        var cores = speeds.Length;
        var slots = policy.Slots?.Invoke(cores);
        var waits = projects.ToDictionary(p => p.Key, p => p.Value.Dependencies.Length);
        var queue = new List<string>();
        var bodies = new List<string>();
        // Очередь работ начатого проекта: оставшиеся части текущей фазы.
        var running = new OrderedDictionary<string, (int Stage, List<Part> Work)>();
        var (clock, used) = (0.0, 0.0);

        foreach (var name in projects.Keys.Where(name => waits[name] == 0))
            Start(name, 0);
        while (running.Count > 0 || queue.Count > 0 || bodies.Count > 0)
        {
            while (Move())
            {
            }
            if (running.Count == 0)
                break;
            var serial = running.Values.Select(r => r.Work).Where(w => w[0].Serial > Nothing).ToList();
            var parallel = running.Values.Select(r => r.Work).Where(w => w[0].Serial <= Nothing).ToList();
            var threads = serial.Count + (parallel.Count > 0 ? cores : 0);
            var busy = Math.Min(threads, cores);
            var rate = Sum(speeds.Take(busy)) / threads;
            var pool = parallel.Count > 0 ? rate * cores / parallel.Count : 0.0;
            var step = serial.Select(w => w[0].Serial / rate).Concat(parallel.Select(w => w[0].Parallel / pool)).Min();
            clock += step;
            used += step * busy;
            foreach (var w in serial)
                w[0] = w[0] with { Serial = w[0].Serial - step * rate };
            foreach (var w in parallel)
                w[0] = w[0] with { Parallel = w[0].Parallel - step * pool };
            foreach (var w in serial.Concat(parallel))
            {
                if (w[0] is { Serial: <= Nothing, Parallel: <= Nothing })
                    w.RemoveAt(0);
            }
        }
        return (clock, clock > 0 ? used / clock : 0.0);

        void Start(string name, int stage) => running.Add(name, (stage, [.. plan[name][stage].Where(part => part.Serial + part.Parallel > Nothing)]));

        void Release(string name)
        {
            foreach (var dependent in dependents[name])
            {
                if (--waits[dependent] == 0)
                    Start(dependent, 0);
            }
        }

        // Всё, что происходит, не занимая времени: закончившиеся фазы и новые проекты на свободные ядра.
        bool Move()
        {
            var moved = false;
            foreach (var (name, (stage, work)) in running.ToArray())
            {
                if (work.Count > 0)
                    continue;
                running.Remove(name);
                moved = true;
                if (stage == 0 && plan[name][1].Length > 0)
                    queue.Add(name);
                else if (stage == 1)
                {
                    Release(name);
                    if (plan[name][2].Length > 0 && policy.BodiesLater)
                        bodies.Add(name);
                    else if (plan[name][2].Length > 0)
                        Start(name, 2);
                }
                else if (stage == 0)
                    Release(name);
            }
            var alive = running.Values.Count(r => r.Stage > 0) + bodies.Count;
            var demand = running.Values.Where(r => r.Work.Count > 0).Sum(r => r.Work[0].Serial > Nothing ? 1 : cores);
            while (queue.Count > 0 && (slots is { } places ? alive < places : alive == 0 || demand < cores && (policy.Limit is null or 0 || alive < policy.Limit)))
            {
                var name = policy.ByRank ? queue.MaxBy(n => rank[n])! : queue[0];
                queue.Remove(name);
                Start(name, 1);
                alive++;
                demand++;
                moved = true;
            }
            while (bodies.Count > 0 && demand < cores)
            {
                Start(bodies[0], 2);
                bodies.RemoveAt(0);
                demand += cores;
                moved = true;
            }
            return moved;
        }
    }

    public static Policy[] Policies(int? limit) =>
    [
        new("ядра/3 мест", Pipeline: false, Slots: n => Math.Max(2, n / 3), ByRank: false),
        new("то же и конвейер", Pipeline: true, Slots: n => Math.Max(2, n / 3), ByRank: false),
        new("конвейер, свободные ядра", Pipeline: true, Limit: limit, ByRank: false),
        new("и длинный путь первым", Pipeline: true, Limit: limit),
        new("и тела позже объявлений", Pipeline: true, Limit: limit, BodiesLater: true),
    ];

    public static double[] Speeds(int fast, int slow = 0, double speed = 0) => [.. Enumerable.Repeat(1.0, fast), .. Enumerable.Repeat(speed, slow)];

    public static string Describe(List<OrderedDictionary<string, TracedProject>> requests, int cores, double slow, int? limit, bool stages)
    {
        var text = new StringBuilder();
        (string Name, double[] Speeds)[] machines =
            [("1", Speeds(1)), ("2", Speeds(2)), ("4", Speeds(4)), ("8", Speeds(8)), ("12", Speeds(12)), ("8+4", Speeds(8, 4, slow))];
        foreach (var (index, projects) in requests.Index())
        {
            var live = projects.Where(p => !p.Value.IsCached).ToList();
            text.Append($"\nзапрос {index + 1}: проектов {projects.Count}, проверено {live.Count}, работа {Tenths(Work(projects))} с\n");
            if (stages)
            {
                var total = new OrderedDictionary<string, double>();
                foreach (var (name, stage) in projects.Values.SelectMany(p => p.Stages))
                    total[name] = total.GetValueOrDefault(name) + stage.Cpu;
                text.Append("  по стадиям: ").AppendJoin(", ", total.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {Tenths(p.Value)}")).Append('\n');
                foreach (var (name, project) in live.OrderByDescending(p => Work(p.Value)).Take(8))
                    text.Append($"  {Tenths(Work(project)),6} с  {Path.GetFileName(name)}\n");
            }
            foreach (var (title, pipeline) in new[] { ("тела до зависимых", false), ("конвейер", true) })
                text.Append($"  критический путь, {title}: {Tenths(CriticalPath(projects, cores, pipeline))} с\n");
            text.Append($"  {"время, с (занято ядер)",-28}").AppendJoin("", machines.Select(m => $"{m.Name,14}")).Append('\n');
            foreach (var policy in Policies(limit))
            {
                text.Append($"  {policy.Title,-28}");
                foreach (var (_, speeds) in machines)
                {
                    var (seconds, busy) = Simulate(projects, cores, speeds, policy);
                    text.Append($"{$"{Tenths(seconds)} ({Tenths(busy)})",14}");
                }
                text.Append('\n');
            }
        }
        return text.ToString();
    }

    public static double Work(OrderedDictionary<string, TracedProject> projects) => Sum(projects.Values.SelectMany(p => p.Stages.Values).Select(s => s.Cpu));

    private static double Work(TracedProject project) => Sum(project.Stages.Values.Select(s => s.Cpu));

    /// <summary>
    /// Одна цифра после запятой. Точная середина округляется к чётной, как в прежней версии на Python: .NET увёл бы её от нуля.
    /// Точно представима только середина вида x,25 и x,75, а вторую оба округляют одинаково.
    /// </summary>
    private static string Tenths(double value) =>
        (value * 4 % 4 == 1 ? value - 0.05 : value).ToString("F1", CultureInfo.InvariantCulture);

    /// <summary>Сумма с поправкой Ноймайера, как <c>sum</c> в Python 3.12: ошибка округления не копится на сотнях проектов.</summary>
    private static double Sum(IEnumerable<double> values)
    {
        var (sum, lost) = (0.0, 0.0);
        foreach (var value in values)
        {
            var next = sum + value;
            lost += Math.Abs(sum) >= Math.Abs(value) ? sum - next + value : value - next + sum;
            sum = next;
        }
        return sum + lost;
    }
}
