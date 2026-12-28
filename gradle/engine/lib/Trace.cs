// Время частей сборки по журналу операций самого Gradle (-Dorg.gradle.internal.operations.trace).
using System.Text.Json.Nodes;

/// <summary>Операция журнала. <paramref name="Type"/> — класс подробностей, по нему видно, чем занят Gradle.</summary>
internal sealed record Operation(long Id, long? Parent, string Name, string Type, double Start, double End, JsonNode? Details, JsonNode? Result)
{
    public double Seconds => (End - Start) / 1000;
}

internal static class Trace
{
    public static List<Operation> Read(string file)
    {
        var open = new Dictionary<long, JsonNode>();
        var all = new List<Operation>();
        foreach (var line in File.ReadLines(file))
        {
            if (line.Length == 0 || JsonNode.Parse(line) is not JsonObject node || node["id"] is null)
                continue;
            var id = (long)node["id"]!;
            if (node["startTime"] is not null)
                open[id] = node;
            else if (node["endTime"] is { } end && open.Remove(id, out var start))
                all.Add(new(id, (long?)start["parentId"], (string)start["displayName"]!, ((string?)start["detailsClassName"] ?? "").Split('.')[^1], (double)start["startTime"]!, (double)end, start["details"], node["result"]));
        }
        return all;
    }
}

/// <summary>На что ушло время одной команды. Части не пересекаются и в сумме дают всё время.</summary>
internal static class Split
{
    /// <summary>
    /// Пока идут задачи, каждый миг делится между ними поровну. Задача тестов делится ещё: запуск JVM, поиск тестов и сами тесты.
    /// </summary>
    /// <returns>Часть, класс задачи и секунды.</returns>
    public static List<(string Part, string Class, double Seconds)> Of(string file, double wall)
    {
        var all = Trace.Read(file);
        var root = all.Where(o => o.Parent is null).MaxBy(o => o.End - o.Start)!;
        var tasks = all.Where(o => o.Type.StartsWith("ExecuteTaskBuildOperationDetails", StringComparison.Ordinal)).ToArray();
        var children = all.Where(o => o.Parent is not null).ToLookup(o => o.Parent!.Value);
        IEnumerable<Operation> Inside(Operation operation) => children[operation.Id].SelectMany(o => Inside(o).Prepend(o));
        List<(double Start, double End, string Part, string Class)> spans = [];
        foreach (var task in tasks)
        {
            var type = (string?)task.Details?["taskClass"] ?? "";
            var executor = Inside(task).Where(o => o.Name.StartsWith("Gradle Test Executor", StringComparison.Ordinal)).MinBy(o => o.Start);
            if (executor is null)
            {
                spans.Add((task.Start, task.End, task.Name.Split(' ')[^1], type));
                continue;
            }
            var classes = children[executor.Id].ToArray();
            var first = classes.Length == 0 ? executor.End : classes.Min(o => o.Start);
            var last = classes.Length == 0 ? executor.End : classes.Max(o => o.End);
            spans.Add((task.Start, executor.Start, "start of the test JVM", type));
            spans.Add((executor.Start, first, "search for tests", type));
            spans.Add((first, last, "the tests themselves", type));
            spans.Add((last, task.End, "end of the test JVM and reports", type));
        }
        var parts = new Dictionary<(string, string), double>();
        void Add(string part, string type, double milliseconds) => parts[(part, type)] = parts.GetValueOrDefault((part, type)) + milliseconds / 1000;
        var start = tasks.Length == 0 ? root.End : tasks.Min(t => t.Start);
        var end = tasks.Length == 0 ? root.End : tasks.Max(t => t.End);
        Add("client and connection", "", wall * 1000 - (root.End - root.Start));
        Add("configuration", "", start - root.Start);
        Add("end of the build", "", root.End - end);
        var times = spans.SelectMany(s => new[] { s.Start, s.End }).Distinct().Order().ToArray();
        for (var i = 1; i < times.Length; i++)
        {
            var now = spans.Where(s => s.Start <= times[i - 1] && s.End >= times[i] && s.End > s.Start).ToArray();
            foreach (var span in now)
                Add(span.Part, span.Class, (times[i] - times[i - 1]) / now.Length);
            if (now.Length == 0)
                Add("between tasks", "", times[i] - times[i - 1]);
        }
        return [.. parts.Select(p => (p.Key.Item1, p.Key.Item2, p.Value)).OrderByDescending(p => p.Value)];
    }
}
