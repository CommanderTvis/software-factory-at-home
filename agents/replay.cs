#!/usr/bin/env dotnet
// Повторяет отдельные сборки (dotnet build) на тех же состояниях кода: команда агента, две дешёвые проверки из SDK и sfah check.
// Идёт по одной, больше на машине ничего не работает. У каждого способа свой клон, пакеты уже восстановлены.
// Первое состояние сеанса проверяется ещё и во втором worktree, пока живы кэши и серверы первого.
//
//   dotnet run --file agents/replay.cs                    все сеансы без скилла, готовые не повторяет
//   dotnet run --file agents/replay.cs -- --only cs01
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Common.cs
#:include lib/Session.cs
#:include lib/Classes.cs

using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

string[] columns = ["session", "n", "position", "worktree", "way", "command", "code", "wall_s", "cpu_s", "peak_mb", "error_count", "errors", "warning_codes"];
return Provenance.Run(() =>
{
    var path = Path.Combine(Study.Folder, "results/replay.tsv");
    var only = Array.IndexOf(args, "--only") is >= 0 and var at ? args[at + 1].Split(',') : null;
    var rows = File.Exists(path) ? Table.Read(path).Select(r => columns.Select(c => (object?)r[c]).ToArray()).ToList() : [];
    var events = Table.Read(Path.Combine(Study.Folder, "results/events.tsv")).Select(r => new Event(r)).ToLookup(e => e.Session);
    foreach (var task in Study.Tasks().Where(t => t.Role == "counted" && (only is null || only.Contains(t.Id)) && rows.All(r => (string)r[0]! != t.Id) && events.Contains(t.Id)))
    {
        // Сборки в копии, которую агент сделал сам (git worktree во временной папке), не повторяются: её состояние не записано.
        var builds = Classes.Of([.. events[task.Id]], false).Where(b => b.Verb is "build" or "msbuild" && b.Call.Text.StartsWith("dotnet " + b.Verb) && b.Call.Tree != "" && !Path.IsPathRooted(b.Call.Folder)).ToArray();
        if (builds.Length == 0)
            continue;
        // Дешёвые команды SDK нужны только там, где агент проверял код: для остальных сборок сравнивается лишь ответ.
        var checks = builds.Any(b => b.Class is Classes.Checking or Classes.Repeated or Classes.Doubtful);
        foreach (var way in checks ? new[] { "build", "stock", "stock-compile", "sfah" } : ["build", "sfah"])
            rows.AddRange(Replay(task, builds, way));
        Table.Write(path, columns, rows);
        Console.WriteLine($"{task.Id}: {builds.Length} состояний");
    }
    Console.WriteLine(Provenance.Write([path], "dotnet run --file agents/replay.cs", Study.Repos.Take(3).Select(r => (r.Name, r.Url)),
        [("limits", "2 cores, 12 GB, nothing else running"), ("sfah", Shell.Try("/", Path.Combine(Study.Dist, "dist/bin/sfah"), ["--version"]).Text.Trim())],
        ["agents/replay.cs", "agents/shim.cs", "agents/lib", "agents/tasks", "src", "worker", "roslyn"]));
});

static IEnumerable<object?[]> Replay(StudyTask task, Build[] builds, string way)
{
    var repo = Study.RepoOf(task.Repo);
    var box = new Sandbox($"replay-{task.Id}-{way}", repo, task.Parent, "0,1", 12, way == "sfah");
    var second = Path.Combine(box.Folder, "second", repo.Folder);
    var objects = Path.Combine(Study.Place(task.Id), repo.Folder, ".git/objects");
    var rows = new List<object?[]>();
    try
    {
        Prepare(box.Clone, builds[0], restore: true);
        for (var i = 0; i < builds.Length; i++)
        {
            if (i > 0)
                Shell.Git(box.Clone, "read-tree", "-u", "--reset", builds[i].Call.Tree);
            rows.Add(One(builds[i], box.Clone, "first", i));
        }
        Study.Clone(repo, task.Parent, second);
        Prepare(second, builds[0], restore: true);
        rows.Add(One(builds[0], second, "second", 0));
    }
    finally
    {
        box.Close();
        Directory.Delete(box.Folder, true);
    }
    return rows;

    void Prepare(string clone, Build build, bool restore)
    {
        File.WriteAllText(Path.Combine(clone, ".git/objects/info/alternates"), objects + "\n");
        Shell.Git(clone, "read-tree", "-u", "--reset", build.Call.Tree);
        var project = Project(build);
        Run(clone, build, "dotnet", project is null ? ["restore"] : ["restore", project]);
    }

    object?[] One(Build build, string clone, string worktree, int position)
    {
        var words = Words(build.Call.Text).Skip(1).ToList();
        string[] arguments = way switch
        {
            "build" => [.. words],
            "sfah" => Project(build) is { } project ? ["check", project, "--limit", "0"] : ["check", "--limit", "0"],
            _ => [.. words.Append("-p:RunAnalyzers=false").Concat(words.Contains("--no-restore") ? [] : ["--no-restore"]).Concat(way == "stock-compile" ? ["-t:Compile"] : [])],
        };
        // Цвет и сокращённый вывод мешают прочитать ошибки, на работу компилятора они не влияют.
        if (way != "sfah")
            arguments = [.. arguments.Where(a => !Regex.IsMatch(a, "^(-v|--verbosity)([:=].*)?$") && a is not ("q" or "quiet" or "minimal")), "-v:minimal", "-tl:off"];
        var tool = way == "sfah" ? "sfah" : "dotnet";
        var (end, text) = Run(clone, build, tool, arguments);
        var folder = Path.GetFullPath(build.Call.Folder == "" ? "." : build.Call.Folder, clone);
        var errors = Regex.Matches(text, @"^\s*(?:\d+>)?(?<file>[^\s(][^(\n]*?)?(?:\((?<line>\d+)[^)]*\))?\s*:\s*error (?<code>[A-Z]+\d+)", RegexOptions.Multiline)
            .Select(m => $"{m.Groups["code"].Value}@{Relative(m.Groups["file"].Value.Trim())}:{m.Groups["line"].Value}").Distinct().Order(StringComparer.Ordinal).ToArray();
        var warnings = Regex.Matches(text, @": warning ([A-Z]+\d+)").Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal);
        if (way == "sfah" && (int)end["code"]! == 2)
            errors = [.. errors, "exit2:" + text.Trim().ReplaceLineEndings(" ")[..Math.Min(300, text.Trim().Length)]];
        return [task.Id, build.Call.N, position == 0 ? "first" : "later", worktree, way, $"{tool} {string.Join(' ', arguments)}".Replace(clone, "."), (int)end["code"]!, (double)end["wall"]!, (double)end["cpu"]!, (long)end["peak_mb"]!, errors.Length, string.Join(" | ", errors), string.Join(' ', warnings)];

        string Relative(string file) => file is "" or "CSC" or "MSBUILD" ? file : Path.GetRelativePath(clone, Path.GetFullPath(file, folder));
    }

    (JsonNode End, string Text) Run(string clone, Build build, string tool, string[] arguments)
    {
        var folder = Path.GetFullPath(build.Call.Folder == "" ? "." : build.Call.Folder, clone);
        var (_, text) = Shell.Try(folder, "taskset", ["-c", box.Cores, Path.Combine(box.Bin, tool), .. arguments], box.Environment, errors: true);
        return (File.ReadLines(Path.Combine(box.Raw, "calls.jsonl")).Select(l => JsonNode.Parse(l)!).Last(c => (string)c["ev"]! == "end"), text);
    }
}

static string? Project(Build build) => Words(build.Call.Text).Skip(1).FirstOrDefault(w => Regex.IsMatch(w, @"\.(csproj|slnx?|slnf)$") || w.Contains('/') && !w.StartsWith('-') && !w.StartsWith('/'));

static List<string> Words(string text) => [.. Regex.Matches(text, @"'([^']*)'|\S+").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Value)];
