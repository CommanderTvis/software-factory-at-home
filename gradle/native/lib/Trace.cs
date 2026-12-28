// Время частей сборки по журналу операций самого Gradle (-Dorg.gradle.internal.operations.trace): этот журнал пишет и сток, и образ.

using System.Text.Json.Nodes;

/// <summary>Подряд идущие части одной сборки, с. Сумма равна времени команды.</summary>
/// <param name="Client">От запуска команды до появления процесса демона, а при живом демоне — до начала сборки.</param>
/// <param name="Daemon">От появления процесса демона до начала сборки, при живом демоне 0.</param>
/// <param name="Settings">До начала конфигурации: init-скрипты, settings, включённые сборки. При попадании в configuration cache — его загрузка.</param>
/// <param name="Graph">Граф задач, а при промахе и запись configuration cache.</param>
/// <param name="Finish">После последней задачи до выхода клиента.</param>
internal sealed record Parts(double Client, double Daemon, double Settings, double Configuration, double Graph, double Tasks, double Finish)
{
    public object[] Cells => [Client, Daemon, Settings, Configuration, Graph, Tasks, Finish];
}

internal static class Trace
{
    /// <param name="started">Когда запущена команда, мс от 1970 года.</param>
    /// <param name="daemon">Когда появился процесс демона, если он появился в этой команде.</param>
    public static Parts Read(string file, double started, double? daemon, double ended)
    {
        double? run = null, configure = null, configured = null, tasks = null, done = null;
        var names = new Dictionary<long, string>();
        foreach (var line in File.ReadLines(file))
        {
            // Строки с подробностями бывают в мегабайты, а нужны только имена и время нескольких операций.
            if (!line.Contains("\"startTime\"", StringComparison.Ordinal) && !line.Contains("\"endTime\"", StringComparison.Ordinal))
                continue;
            var node = JsonNode.Parse(line)!;
            var id = (long)node["id"]!;
            if (node["startTime"] is { } start)
            {
                var name = (string)node["displayName"]!;
                switch (name)
                {
                    case "Run build": run ??= (double)start; break;
                    case "Configure build": configure ??= (double)start; break;
                    case "Run main tasks": tasks ??= (double)start; break;
                    default: continue;
                }
                names[id] = name;
            }
            else if (names.TryGetValue(id, out var name))
                switch (name)
                {
                    case "Configure build": configured ??= (double)node["endTime"]!; break;
                    case "Run main tasks": done ??= (double)node["endTime"]!; break;
                }
        }
        if (run is null || tasks is null || done is null)
            throw new Refusal($"{file}: в журнале нет начала сборки или задач");
        var before = daemon ?? run.Value;
        // При попадании в configuration cache конфигурации нет: всё до задач — загрузка кэша.
        var from = configure ?? tasks.Value;
        var to = configured ?? from;
        return new((before - started) / 1000, (run.Value - before) / 1000, (from - run.Value) / 1000, (to - from) / 1000, (tasks.Value - to) / 1000, (done.Value - tasks.Value) / 1000, (ended - done.Value) / 1000);
    }

    /// <summary>Когда запущен процесс, мс от 1970 года, с точностью 10 мс.</summary>
    public static double StartOf(int pid)
    {
        var stat = File.ReadAllText($"/proc/{pid}/stat");
        var ticks = double.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[19]);
        var uptime = double.Parse(File.ReadAllText("/proc/uptime").Split(' ')[0]);
        return (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).TotalMilliseconds - uptime * 1000 + ticks * 10;
    }
}
