#!/usr/bin/env dotnet
// Запускает сеансы Claude Code на задачах из tasks/tasks.json, по два сразу, каждый на своих двух ядрах. Готовые не повторяет.
//
//   dotnet run --file agents/run.cs -- all          всё исследование целиком, от зеркал репозиториев до страницы; многие часы
//   dotnet run --file agents/run.cs -- pilot        две пробные задачи
//   dotnet run --file agents/run.cs -- counted      двадцать задач на C# без скилла
//   dotnet run --file agents/run.cs -- skill N      первые N задач со скиллом и sfah в PATH
//   dotnet run --file agents/run.cs -- control      восемь задач на TypeScript
//   dotnet run --file agents/run.cs -- counted --only cs01,cs02
//
// Сырой журнал сеанса (поток событий, вызовы, загрузка CPU) ложится в рабочую папку вне репозитория. Дальше: agents/reduce.cs.
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Common.cs
#:include lib/Session.cs

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

return Provenance.Run(() =>
{
    var group = args.FirstOrDefault() ?? throw new Refusal("нужно: all, pilot, counted, skill N или control");
    if (group == "all")
    {
        All();
        return;
    }
    var skill = group == "skill";
    var role = skill ? "counted" : group;
    var tasks = Study.Tasks().Where(t => t.Role == role).ToArray();
    if (skill)
        tasks = tasks[..int.Parse(args[1])];
    if (Array.IndexOf(args, "--only") is >= 0 and var at)
        tasks = [.. tasks.Where(t => args[at + 1].Split(',').Contains(t.Id))];
    var shim = Path.Combine(Study.Dist, "agents-shim");
    if (!File.Exists(Path.Combine(shim, "shim")))
    {
        var (code, text) = Shell.Try(Study.Folder, "dotnet", ["publish", "shim.cs", "-o", shim], errors: true);
        if (code != 0)
            throw new Refusal(text);
    }
    var queue = new ConcurrentQueue<StudyTask>(tasks.Where(t => !File.Exists(Path.Combine(Study.Raw, Name(t), "meta.json"))));
    Console.WriteLine($"сеансов: {queue.Count}");
    var stop = "";
    Task.WaitAll([.. new[] { "0,1", "2,3" }.Select(cores => Task.Run(() =>
    {
        while (stop == "" && queue.TryDequeue(out var task))
            if (Run(task, cores) is { Length: > 0 } reason)
                stop = reason;
    }))]);
    if (stop != "")
        throw new Refusal($"остановлено: {stop}");

    string Name(StudyTask task) => task.Id + (skill ? "-skill" : "");

    string Run(StudyTask task, string cores)
    {
        var name = Name(task);
        var box = new Sandbox(name, Study.RepoOf(task.Repo), task.Parent, cores, 6, skill);
        if (skill)
        {
            var target = Path.Combine(box.Clone, ".claude/skills/software-factory-at-home");
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(Path.Combine(Provenance.Root, "skills/software-factory-at-home")))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            File.AppendAllText(Path.Combine(box.Clone, ".git/info/exclude"), "/.claude/skills/software-factory-at-home/\n");
        }
        var first = box.Tree();
        var start = new ProcessStartInfo("taskset", ["-c", cores, "claude", "-p", "--model", Study.Model, "--effort", Study.Effort, "--permission-mode", "auto", "--permission-prompts", "none",
            "--setting-sources", "project", "--strict-mcp-config", "--output-format", "stream-json", "--verbose", "--session-id", Guid.NewGuid().ToString()])
        {
            WorkingDirectory = box.Clone, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment.Clear();
        foreach (var (key, value) in box.Environment)
            start.Environment[key] = value;
        var began = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        box.Join(process.Id);
        process.StandardInput.Write(task.Text.Trim());
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync();
        string? last = null;
        var reader = Task.Run(() =>
        {
            using var file = new StreamWriter(Path.Combine(box.Raw, "stream.jsonl"));
            // Состояние исходников после каждой команды: агент правит файлы и через Bash. Модель отвечает дольше, чем git считает хеш.
            using var states = new StreamWriter(Path.Combine(box.Raw, "states.tsv"));
            while (process.StandardOutput.ReadLine() is { } line)
            {
                file.WriteLine($"{DateTime.UtcNow:O}\t{line}");
                if (line.Contains("\"type\":\"tool_result\""))
                    states.WriteLine($"{JsonNode.Parse(line)!["message"]!["content"]![0]!["tool_use_id"]}\t{box.Tree()}");
                if (line.StartsWith("{", StringComparison.Ordinal) && line.Contains("\"type\":\"result\""))
                    last = line;
            }
        });
        // Загрузка по секундам: CPU вызова, который убили раньше, чем обёртка записала конец, берётся отсюда.
        using (var load = new StreamWriter(Path.Combine(box.Raw, "cpu.tsv")))
            while (!process.WaitForExit(1000))
            {
                load.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:O}\t{box.Cpu():0.000}"));
                if (clock.Elapsed > TimeSpan.FromMinutes(45))
                    process.Kill(entireProcessTree: true);
            }
        reader.Wait(TimeSpan.FromSeconds(20));
        var cpu = box.Cpu();
        var tree = box.Tree();
        box.Close();
        var result = last is null ? null : JsonNode.Parse(last);
        File.WriteAllText(Path.Combine(box.Raw, "stderr.txt"), errors.IsCompleted ? errors.Result : "");
        var fault = result is null && clock.Elapsed < TimeSpan.FromMinutes(45) ? "нет итога" : (bool?)result?["is_error"] == true ? (string?)result["result"] ?? (string?)result["subtype"] ?? "ошибка" : "";
        Console.WriteLine($"{name}: {clock.Elapsed.TotalMinutes:0.0} мин, CPU сборок {cpu:0} с {fault}");
        if (fault != "")
        {
            File.WriteAllText(Path.Combine(box.Raw, "fault.txt"), fault);
            return $"{name}: {fault}";
        }
        File.WriteAllText(Path.Combine(box.Raw, "meta.json"), new JsonObject
        {
            ["session"] = name, ["task"] = task.Id, ["skill"] = skill, ["repo"] = task.Repo, ["commit"] = task.Commit, ["parent"] = task.Parent, ["began"] = began.ToString("O"),
            ["wall"] = clock.Elapsed.TotalSeconds, ["cpu"] = cpu, ["first"] = first, ["last"] = tree, ["clone"] = box.Clone, ["timeout"] = result is null,
        }.ToJsonString(Study.Json) + "\n");
        // Клон нужен дальше только как набор состояний в .git: собранное занимает гигабайты.
        Shell.Try(box.Clone, "git", ["clean", "-xfdq"]);
        return "";
    }
});

static void All()
{
    // Готовые строки replay и solve не повторяют, а относились бы они к прежним сеансам.
    foreach (var old in new[] { "replay.tsv", "solved.tsv" })
        if (File.Exists(Path.Combine(Study.Folder, "results", old)))
            throw new Refusal($"agents/results/{old} от прежнего исследования: уберите его и папку {Study.Work}, чтобы измерить заново");
    if (!File.Exists(Path.Combine(Study.Dist, "dist/bin/sfah")))
        throw new Refusal("сначала соберите sfah: mise run build");
    // second.tsv остаётся: второй проход делает отдельный агент, его задание печатает classify.cs -- second ПАПКА.
    foreach (var step in new[] { "draw", "draw tasks", "run counted", "run skill 10", "run control", "reduce", "classify", "replay", "solve", "report" })
    {
        var words = step.Split(' ');
        Console.WriteLine($"== {step}");
        using var process = Process.Start(new ProcessStartInfo("dotnet", ["run", "--file", Path.Combine(Study.Folder, words[0] + ".cs"), "--", .. words[1..]]) { WorkingDirectory = Provenance.Root })!;
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new Refusal($"{step}: код {process.ExitCode}");
    }
}
