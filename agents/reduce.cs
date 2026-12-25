#!/usr/bin/env dotnet
// Сводит сырые журналы сеансов к таблицам results/sessions.tsv и results/events.tsv. Из них считаются классы и все числа отчёта.
//
//   dotnet run --file agents/reduce.cs              все готовые сеансы
//   dotnet run --file agents/reduce.cs -- --out ПАПКА
//
// В events.tsv одна строка на действие: say (что агент сказал), edit, command (Bash), call (вызов обёртки), look (чтение и прочее).
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Common.cs

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

return Provenance.Run(() =>
{
    var target = Array.IndexOf(args, "--out") is >= 0 and var at ? args[at + 1] : Path.Combine(Study.Folder, "results");
    var tasks = Study.Tasks();
    var sessions = new List<object?[]>();
    var events = new List<object?[]>();
    var order = Directory.GetDirectories(Study.Raw).Where(d => File.Exists(Path.Combine(d, "meta.json"))).Select(d => Path.GetFileName(d)!)
        .OrderBy(n => n.StartsWith("pilot") ? 0 : n.StartsWith("cs") ? n.EndsWith("-skill") ? 2 : 1 : 3).ThenBy(n => n, StringComparer.Ordinal);
    foreach (var name in order)
        Reduce(name, sessions, events);
    var session = Path.Combine(target, "sessions.tsv");
    var log = Path.Combine(target, "events.tsv");
    Table.Write(session, ["session", "task", "repo", "skill", "model", "version", "effort", "began", "wall_s", "model_s", "tools_s", "turns", "output_tokens", "server_cpu_s", "group_cpu_s", "timeout", "changed", "denied", "skills"], sessions);
    Table.Write(log, ["session", "n", "at_s", "until_s", "kind", "tool", "background", "text", "description", "folder", "code", "wall_s", "cpu_s", "peak_mb", "state", "state_after", "tree", "cut", "overlap", "nested", "errors", "codes"], events);
    Console.WriteLine($"сеансов: {sessions.Count}, событий: {events.Count}");
    if (target != Path.Combine(Study.Folder, "results"))
        return;
    var first = JsonNode.Parse(File.ReadAllText(Path.Combine(Study.Raw, "pilot01/meta.json")))!;
    Console.WriteLine(Provenance.Write([session, log], "dotnet run --file agents/run.cs -- counted; dotnet run --file agents/reduce.cs",
        Study.Repos.Select(r => (r.Name, r.Url)),
        [("model", Study.Model), ("effort", Study.Effort), ("claude_code", (string)sessions[0][5]!), ("sdk", "10.0.404 and 11.0.100 as global.json of each task asks"), ("sessions", sessions.Count.ToString()), ("limits", "2 cores and 6 GB per session, two sessions at a time, 45 minutes")],
        ["agents/shim.cs", "agents/run.cs", "agents/reduce.cs", "agents/lib", "agents/tasks", "src", "worker", "roslyn"]));
});

static void Reduce(string name, List<object?[]> sessions, List<object?[]> events)
{
    var raw = Path.Combine(Study.Raw, name);
    var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(raw, "meta.json")))!;
    var clone = (string)meta["clone"]!;
    var began = Time((string)meta["began"]!);
    double At(DateTime time) => Math.Round((time - began).TotalSeconds, 2);
    var states = new Dictionary<string, string>();
    // Состояние исходников: хеш списка файлов без .md и .txt.
    string State(string tree)
    {
        if (tree.Length == 0)
            return "";
        if (states.TryGetValue(tree, out var known))
            return known;
        var (code, list) = Shell.Try(clone, "git", ["ls-tree", "-r", tree]);
        var source = string.Join('\n', list.Split('\n').Where(l => !Regex.IsMatch(l, @"\.(md|txt)$", RegexOptions.IgnoreCase)));
        return states[tree] = code == 0 ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..10] : "";
    }

    // Пути машины агенту и читателю не нужны: клон становится точкой, рабочая папка сеанса — ~.
    string Short(string? text, int limit)
    {
        var line = Regex.Replace((text ?? "").Replace(clone + "/", "").Replace(clone, ".").Replace(Path.GetDirectoryName(clone)!, "~").Replace("/opt/toolchains/" + Path.GetFileName(Path.GetDirectoryName(clone)!), "$TOOLS"), @"\s+", " ").Trim();
        line = Regex.Replace(line, @"/tmp/claude-0/\S*?/scratchpad", "$TMP");
        // У длинной команды нужен и конец: сборка часто стоит после текста правки.
        return line.Length <= limit ? line : limit > 400 ? line[..(limit / 4)] + " … " + line[^(limit * 3 / 4)..] : line[..limit] + "…";
    }

    var rows = new List<(double At, int Order, object?[] Row)>();
    void Add(double at, double until, string kind, string tool = "", bool background = false, string text = "", string description = "", string folder = "", object? code = null,
        object? wall = null, object? cpu = null, object? peak = null, string state = "", string after = "", string tree = "", string cut = "", bool overlap = false, string nested = "", object? errors = null, string codes = "") =>
        rows.Add((at, rows.Count, [name, 0, at, until, kind, tool, background, text, description, folder, code, wall, cpu, peak, state, after, tree, cut, overlap, nested, errors, codes]));

    var results = new Dictionary<string, (DateTime Time, string Text)>();
    var uses = new List<(DateTime Time, string Id, string Tool, JsonObject Input)>();
    JsonNode? init = null, result = null;
    foreach (var line in File.ReadLines(Path.Combine(raw, "stream.jsonl")))
    {
        var tab = line.IndexOf('\t');
        JsonNode? message;
        try { message = JsonNode.Parse(line[(tab + 1)..]); }
        catch (System.Text.Json.JsonException) { continue; }
        var time = Time(line[..tab]);
        switch ((string?)message!["type"])
        {
            case "system" when (string?)message["subtype"] == "init": init ??= message; break;
            case "result": result = message; break;
            case "assistant":
                foreach (var part in message["message"]!["content"]!.AsArray())
                    if ((string?)part!["type"] == "text")
                        Add(At(time), At(time), "say", text: Short((string?)part["text"], 400));
                    else if ((string?)part["type"] == "tool_use")
                        uses.Add((time, (string)part["id"]!, (string)part["name"]!, part["input"]!.AsObject()));
                break;
            case "user" when message["message"]!["content"] is JsonArray content:
                foreach (var part in content)
                    if ((string?)part!["type"] == "tool_result")
                        results[(string)part["tool_use_id"]!] = (time, part["content"] is JsonArray blocks ? string.Join('\n', blocks.Select(b => (string?)b!["text"])) : part["content"]?.ToString() ?? "");
                break;
        }
    }

    var ended = began.AddSeconds((double)meta["wall"]!);
    var trees = File.ReadLines(Path.Combine(raw, "states.tsv")).Select(l => l.Split('\t')).GroupBy(c => c[0]).ToDictionary(g => g.Key, g => g.Last()[1]);
    var busy = new List<(double From, double To)>();
    foreach (var use in uses)
    {
        var (finished, output) = results.GetValueOrDefault(use.Id, (ended, ""));
        busy.Add((At(use.Time), At(finished)));
        string? Input(string key) => use.Input[key]?.ToString();
        var found = Regex.Matches(output, @"\berror ([A-Z]{2,}\d+)\b").Select(m => m.Groups[1].Value).ToArray();
        if (use.Tool is "Edit" or "Write" or "NotebookEdit")
            Add(At(use.Time), At(finished), "edit", use.Tool, text: Short(Input("file_path"), 200), after: State(trees.GetValueOrDefault(use.Id, "")));
        else if (use.Tool == "Bash")
            Add(At(use.Time), At(finished), "command", "Bash", Input("run_in_background") == "true", Short(Input("command"), 1200), Short(Input("description"), 200), after: State(trees.GetValueOrDefault(use.Id, "")), errors: found.Length, codes: string.Join(' ', found.Distinct().Order()));
        else
            Add(At(use.Time), At(finished), "look", use.Tool, text: Short(Input("file_path") ?? Input("pattern") ?? Input("description") ?? Input("skill") ?? "", 200));
    }

    double calls = 0;
    var callLog = Path.Combine(raw, "calls.jsonl");
    if (File.Exists(callLog))
    {
        // В первых сеансах на TypeScript обёртка теряла строки одновременных внутренних вызовов: испорченные пропускаются, см. RULES.md.
        var all = File.ReadLines(callLog).Select(Parse).OfType<JsonNode>().ToArray();
        var ends = all.Where(c => (string)c["ev"]! == "end").ToDictionary(c => (string)c["id"]!);
        var nested = all.Where(c => (string)c["ev"]! == "nested").ToLookup(c => (string)c["outer"]!);
        var load = File.ReadLines(Path.Combine(raw, "cpu.tsv")).Select(l => l.Split('\t')).Select(c => (Time: Time(c[0]), Cpu: double.Parse(c[1], CultureInfo.InvariantCulture))).ToArray();
        var starts = all.Where(c => (string)c["ev"]! == "start").ToArray();
        // Запущенная агентом программа (dotnet run --no-build) живёт рядом со сборками и почти ничего не считает: в дележе CPU не участвует.
        var spans = starts.Select(c => (Id: (string)c["id"]!, From: Time((string)c["at"]!), To: ends.TryGetValue((string)c["id"]!, out var e) ? Time((string)e["ended"]!) : ended,
            Server: c["args"]!.AsArray().Select(a => (string)a!).ToArray() is ["run", ..] and var words && words.Contains("--no-build"))).ToArray();
        // CPU одновременных вызовов общий для группы: каждая секунда журнала делится поровну между теми, кто работал.
        double Shared((string Id, DateTime From, DateTime To, bool Server) own) => load.Zip(load.Skip(1)).Where(p => p.Second.Time > own.From && p.First.Time < own.To)
            .Sum(p => (p.Second.Cpu - p.First.Cpu) / Math.Max(1, spans.Count(s => !s.Server && s.From < p.Second.Time && s.To > p.First.Time)));
        foreach (var call in starts)
        {
            var time = Time((string)call["at"]!);
            var own = spans.Single(s => s.Id == (string)call["id"]!);
            var overlap = !own.Server && spans.Any(s => s.Id != own.Id && !s.Server && s.From < own.To && s.To > own.From);
            string Line(JsonNode c) => (string)c["tool"]! + " " + string.Join(' ', c["args"]!.AsArray().Select(a => (string)a! is var s && s.Contains(' ') ? $"'{s}'" : s));
            var end = ends.GetValueOrDefault((string)call["id"]!);
            var stop = end is null ? ended : Time((string)end["ended"]!);
            // Вызов убили без записи конца: CPU берётся из посекундного журнала до следующей ровной полки.
            var cpu = own.Server ? 0 : overlap ? Shared(own) : end is not null ? (double)end["cpu"]! : load.LastOrDefault(l => l.Time <= time.AddMinutes(10)).Cpu - load.LastOrDefault(l => l.Time <= time).Cpu;
            calls += cpu;
            var before = (string)call["tree"]!;
            Add(At(time), At(stop), "call", (string)call["tool"]!, text: Short(Line(call), 700), folder: Short((string)call["cwd"]!, 200), code: end?["code"]?.ToString(), wall: end is null ? (stop - time).TotalSeconds : (double)end["wall"]!, cpu: cpu,
                peak: end?["peak_mb"]?.ToString(), state: State(before), after: State((string?)end?["tree"] ?? ""), tree: before, cut: end is null ? "killed" : (string)end["cut"]!, overlap: overlap,
                nested: Short(string.Join(" ; ", nested[(string)call["id"]!].Select(Line).Where(l => !l.StartsWith("node ") || Regex.IsMatch(l, @"/(tsc|tsgo|tsdown|vp|vite|vitest|turbo|eslint|oxlint)\b")).Distinct().Take(12)), 900));
        }
    }

    var number = 0;
    foreach (var (_, _, row) in rows.OrderBy(r => r.At).ThenBy(r => r.Order))
    {
        row[1] = ++number;
        events.Add(row);
    }
    var tools = Union(busy);
    var wall = (double)meta["wall"]!;
    sessions.Add([name, (string)meta["task"]!, (string)meta["repo"]!, (bool)meta["skill"]!, (string?)init?["model"], (string?)init?["claude_code_version"], Study.Effort, began.ToString("yyyy-MM-dd'T'HH:mm'Z'"), wall, wall - tools, tools,
        result?["num_turns"]?.ToString(), result?["usage"]?["output_tokens"]?.ToString(), (double)meta["cpu"]! - calls, (double)meta["cpu"]!, (bool)meta["timeout"]!, State((string)meta["first"]!) != State((string)meta["last"]!),
        result?["permission_denials"]?.AsArray().Count, string.Join(' ', init?["skills"]?.AsArray().Select(s => (string)s!) ?? [])]);
}

static JsonNode? Parse(string line)
{
    try { return JsonNode.Parse(line); }
    catch (System.Text.Json.JsonException) { return null; }
}

static double Union(IEnumerable<(double From, double To)> spans)
{
    double total = 0, reached = double.MinValue;
    foreach (var (from, to) in spans.OrderBy(s => s.From))
    {
        total += Math.Max(0, to - Math.Max(from, reached));
        reached = Math.Max(reached, to);
    }
    return total;
}

static DateTime Time(string text) => DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
