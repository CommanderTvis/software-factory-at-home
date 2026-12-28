// Кому принадлежит время сборки, по журналу операций Gradle.

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

internal static partial class Owners
{
    private sealed class Operation
    {
        public required string Name, Type;
        public JsonNode? Details;
        public Operation? Parent;
        public double Start, End;
        public int Running;
        public string? Owner;
    }

    public static bool IsOurs(string owner) => owner.StartsWith("Gradle: ", StringComparison.Ordinal);

    /// <summary>Секунды каждого владельца. Сумма равна времени команды.</summary>
    public static Dictionary<string, double> Read(string file, double total)
    {
        var all = new Dictionary<long, Operation>();
        // Скрипт или плагин регистрирует обработчики под своим номером, а вызывает их потом Gradle.
        var applications = new Dictionary<long, Operation>();
        foreach (var line in File.ReadLines(file))
        {
            if (!line.Contains("\"startTime\"", StringComparison.Ordinal) && !line.Contains("\"endTime\"", StringComparison.Ordinal))
                continue;
            var node = JsonNode.Parse(line)!;
            var id = (long)node["id"]!;
            if (node["startTime"] is { } start)
            {
                var operation = all[id] = new()
                {
                    Name = (string)node["displayName"]!, Type = (string?)node["detailsClassName"] ?? "", Details = node["details"], Start = (double)start, End = double.NaN,
                    Parent = (long?)node["parentId"] is { } parent ? all.GetValueOrDefault(parent) : null,
                };
                if ((operation.Name.StartsWith("Apply ", StringComparison.Ordinal)) && (long?)(operation.Details as JsonObject)?["applicationId"] is { } application)
                    applications[application] = operation;
            }
            else if (all.TryGetValue(id, out var ended))
                ended.End = (double)node["endTime"]!;
        }
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        void Add(string owner, double seconds) => result[owner] = result.GetValueOrDefault(owner) + seconds;
        foreach (var operation in all.Values)
            operation.Owner = Of(operation, applications);

        // Идём по времени: между двумя событиями список самых глубоких операций не меняется.
        var events = all.Values.Where(o => !double.IsNaN(o.End)).SelectMany(o => new[] { (Time: o.Start, Begins: true, Operation: o), (Time: o.End, Begins: false, Operation: o) })
            .OrderBy(e => e.Time).ThenBy(e => e.Begins).ToArray();
        var leaves = new HashSet<Operation>();
        var active = new HashSet<Operation>();
        double? last = null;
        var covered = 0.0;
        foreach (var (time, begins, operation) in events)
        {
            if (last is { } from && time > from && leaves.Count > 0)
            {
                foreach (var leaf in leaves)
                    Add(leaf.Owner!, (time - from) / 1000 / leaves.Count);
                covered += (time - from) / 1000;
            }
            last = time;
            var parent = operation.Parent is { } p && active.Contains(p) ? p : null;
            if (begins)
            {
                active.Add(operation);
                leaves.Add(operation);
                if (parent is not null && parent.Running++ == 0)
                    leaves.Remove(parent);
            }
            else
            {
                active.Remove(operation);
                leaves.Remove(operation);
                if (parent is not null && --parent.Running == 0)
                    leaves.Add(parent);
            }
        }
        Add("Gradle: starting and stopping", Math.Max(0, total - covered));
        return result;
    }

    private static string Of(Operation leaf, Dictionary<long, Operation> applications)
    {
        // Работа самого Gradle, даже если её попросил плагин.
        if (leaf.Name.StartsWith("Resolve", StringComparison.Ordinal) || leaf.Name.Contains("transform", StringComparison.OrdinalIgnoreCase) || leaf.Name.Contains("TRANSFORM", StringComparison.Ordinal) || leaf.Name.StartsWith("Download", StringComparison.Ordinal))
            return "Gradle: dependencies";
        if (leaf.Name.StartsWith("Compile", StringComparison.Ordinal) && leaf.Name.Contains("script", StringComparison.OrdinalIgnoreCase) || leaf.Type.Contains("CompileScript", StringComparison.Ordinal) || leaf.Name.Contains("accessors", StringComparison.OrdinalIgnoreCase))
            return "Gradle: compiling build scripts";
        if (leaf.Name.StartsWith("Snapshot", StringComparison.Ordinal) || leaf.Name.StartsWith("Fingerprint", StringComparison.Ordinal))
            return "Gradle: snapshots of files";
        if (leaf.Name.Contains("onfiguration cache", StringComparison.Ordinal) || leaf.Name.StartsWith("Loading configuration", StringComparison.Ordinal))
            return "Gradle: configuration cache";
        if (leaf.Name.Contains("build cache", StringComparison.OrdinalIgnoreCase))
            return "Gradle: build cache";
        for (var operation = leaf; operation is not null; operation = operation.Parent)
        {
            if (operation.Name.StartsWith("Task ", StringComparison.Ordinal) && (string?)operation.Details?["taskClass"] is { } task)
            {
                // Код задачи — только внутри её действия; остальное вокруг него делает Gradle.
                if (!Inside(leaf, operation, "ExecuteTaskAction"))
                    return "Gradle: running tasks";
                return Compilers().IsMatch(task) ? "Gradle: compilers" : task.StartsWith("org.gradle.", StringComparison.Ordinal) ? "Gradle: its own tasks" : $"task {task}";
            }
            if (operation.Name.StartsWith("Apply plugin ", StringComparison.Ordinal))
                return Plugin(operation);
            if (operation.Name.StartsWith("Apply ", StringComparison.Ordinal) && operation.Type.Contains("ScriptPlugin", StringComparison.Ordinal))
                return Script(operation);
            if ((long?)(operation.Details as JsonObject)?["applicationId"] is { } id && applications.GetValueOrDefault(id) is { } applied && applied != operation)
                return applied.Name.StartsWith("Apply plugin ", StringComparison.Ordinal) ? Plugin(applied) : Script(applied);
        }
        return "Gradle: everything else";
    }

    private static bool Inside(Operation leaf, Operation task, string type)
    {
        for (var operation = leaf; operation is not null && operation != task; operation = operation.Parent)
            if (operation.Type.Contains(type, StringComparison.Ordinal))
                return true;
        return false;
    }

    private static string Plugin(Operation operation)
    {
        var name = PluginName().Match(operation.Name).Groups[1].Value;
        // Свои плагины Gradle: java, base, jvm-ecosystem.
        return (string?)operation.Details?["pluginClass"] is { } type && type.StartsWith("org.gradle.api.", StringComparison.Ordinal) || name.StartsWith("org.gradle.", StringComparison.Ordinal) && !name.StartsWith("org.gradle.kotlin.", StringComparison.Ordinal)
            ? "Gradle: its own plugins" : $"plugin {name}";
    }

    private static string Script(Operation operation)
    {
        var file = (string?)operation.Details?["file"] ?? (string?)operation.Details?["uri"] ?? operation.Name;
        // Скрипт зеркал подключает сам замер.
        return file.EndsWith("repositories.init.gradle", StringComparison.Ordinal) ? "Gradle: the script of this measurement" : $"script {(file.Contains("/projects/", StringComparison.Ordinal) ? string.Join('/', file.Split("/projects/")[^1].Split('/').Skip(1)) : file)}";
    }

    [GeneratedRegex("^Apply plugin (.+?) to ")]
    private static partial Regex PluginName();

    // Компиляторы — наши по условию, чья бы задача их ни запускала.
    [GeneratedRegex("(Compile|Compilation|KotlinJvmCompile|Ksp\\w*Task|Kapt\\w*Task)(\\w*)$")]
    private static partial Regex Compilers();
}
