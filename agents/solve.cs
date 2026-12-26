#!/usr/bin/env dotnet
// Решена ли задача: файлы тестов настоящего коммита кладутся поверх последнего состояния сеанса, и запускаются классы тестов, которых он касался.
// Сначала то же на самом коммите: если эталон здесь не проходит, вердикта нет. Ещё собирается всё решение, как его оставил агент.
//
//   dotnet run --file agents/solve.cs        все сеансы на C#, готовые не повторяет
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Common.cs
#:include lib/Session.cs

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

string[] columns = ["session", "outcome", "passed", "failed", "solution_builds", "detail"];
return Provenance.Run(() =>
{
    var path = Path.Combine(Study.Folder, "results/solved.tsv");
    var rows = File.Exists(path) ? Table.Read(path) : [];
    // Две задачи сразу, у каждой свои два ядра и 6 ГБ, как было у сеансов.
    var slots = new System.Collections.Concurrent.ConcurrentBag<string>(["0,1", "2,3"]);
    Parallel.ForEach(Study.Tasks().Where(t => t.Role == "counted"), new ParallelOptions { MaxDegreeOfParallelism = 2 }, task =>
    {
        slots.TryTake(out var cores);
        foreach (var name in new[] { "reference-" + task.Id, task.Id, task.Id + "-skill" })
        {
            var meta = Path.Combine(Study.Raw, name, "meta.json");
            var reference = name.StartsWith("reference");
            lock (rows)
                if (rows.Any(r => r["session"] == name) || !reference && !File.Exists(meta))
                    continue;
            var tree = reference ? task.Commit + "^{tree}" : (string)JsonNode.Parse(File.ReadAllText(meta))!["last"]!;
            var (outcome, passed, failed, builds, detail) = Judge(task, tree, reference ? null : name, cores!);
            lock (rows)
            {
                rows.Add(columns.Zip([name, outcome, passed, failed, builds, detail]).ToDictionary(p => p.First, p => p.Second));
                Table.Write(path, columns, rows.OrderBy(r => r["session"], StringComparer.Ordinal).Select(r => columns.Select(c => (object?)r[c]).ToArray()));
            }
            Console.WriteLine($"{name}: {outcome} {passed}/{failed} {builds} {detail}");
        }
        slots.Add(cores!);
    });
    Console.WriteLine(Provenance.Write([path], "dotnet run --file agents/solve.cs", Study.Repos.Take(3).Select(r => (r.Name, r.Url)), [("limits", "two tasks at a time, 2 cores and 6 GB each")],
        ["agents/solve.cs", "agents/lib", "agents/tasks"], append: true));
});

static (string, string, string, string, string) Judge(StudyTask task, string tree, string? session, string cores)
{
    var repo = Study.RepoOf(task.Repo);
    var box = new Sandbox("solve-" + task.Id, repo, task.Parent, cores, 6, false);
    try
    {
        File.WriteAllText(Path.Combine(box.Clone, ".git/objects/info/alternates"), Path.Combine(Study.Mirror(repo), "objects") + "\n"
            + (session is null ? "" : Path.Combine(Study.Place(session), repo.Folder, ".git/objects") + "\n"));
        Shell.Git(box.Clone, "read-tree", "-u", "--reset", tree);
        var (code, text) = Dotnet(["build", "-v:q", "-tl:off", .. repo.Build[0].Skip(2)]);
        var builds = code == 0 ? "yes" : "no";
        var broken = code == 0 ? "" : Regex.Match(text, @"error [A-Z]+\d+").Value;

        var tests = Shell.Git(box.Clone, "diff-tree", "--no-commit-id", "--name-only", "--diff-filter=AM", "-r", "-z", task.Parent, task.Commit).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(f => Regex.IsMatch(f, @"(^|[/._-])tests?([/._-]|$)", RegexOptions.IgnoreCase)).ToArray();
        var classes = tests.Where(f => Regex.IsMatch(f, @"Tests?(\.\w+)?\.cs$")).ToArray();
        if (classes.Length == 0)
            return ("no tests in the commit", "", "", builds, broken);
        Shell.Git(box.Clone, ["checkout", task.Commit, "--", .. tests]);
        var (passed, failed, outcome, detail) = (0, 0, "passed", "");
        foreach (var project in classes.GroupBy(f => ProjectOf(box.Clone, f)))
        {
            var filter = string.Join('|', project.Select(f => "FullyQualifiedName~" + Path.GetFileName(f).Split('.')[0]).Distinct());
            var platform = File.ReadAllText(Path.Combine(box.Clone, "global.json")).Contains("Microsoft.Testing.Platform");
            string[] test = ["test", .. platform ? new[] { "--project" } : [], project.Key, "--filter", filter];
            (code, text) = Dotnet(test);
            // Проект рассчитан и на .NET, которого здесь нет: его запуск обрывается у любого кода. Судим по тому, который есть.
            if (text.Contains("You must install or update .NET"))
                (code, text) = Dotnet([.. test, "-f", "net10.0"]);
            passed += Count(text, @"(?:Passed:\s+|succeeded: )(\d+)");
            failed += Count(text, @"(?:Failed:\s+|failed: )(\d+)");
            if (Regex.Match(text, @"error (CS\d+): [^\[\n]*") is { Success: true } error)
                (outcome, detail) = ("does not compile", error.Value);
            else if (code != 0 && outcome == "passed")
                (outcome, detail) = ("failed", string.Join(' ', text.Split('\n').Where(l => Regex.IsMatch(l, @"^\s*(failed|Failed) \S|error ")).Take(2).Select(l => l.Trim())));
        }
        if (outcome == "passed" && passed == 0)
            (outcome, detail) = ("failed", "no test ran");
        return (outcome, $"{passed}", $"{failed}", builds, (broken + " " + detail.Replace(box.Clone, ".")).Trim());
    }
    finally
    {
        box.Close();
        Directory.Delete(box.Folder, true);
    }

    (int, string) Dotnet(string[] arguments) => Shell.Try(box.Clone, "taskset", ["-c", box.Cores, Path.Combine(box.Bin, "dotnet"), .. arguments], box.Environment, errors: true);
    static int Count(string text, string pattern) => Regex.Matches(text, pattern).Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Last();
}

static string ProjectOf(string clone, string file)
{
    for (var folder = Path.GetDirectoryName(file)!; folder != ""; folder = Path.GetDirectoryName(folder)!)
        if (Directory.GetFiles(Path.Combine(clone, folder), "*.csproj").FirstOrDefault() is { } project)
            return Path.GetRelativePath(clone, project);
    throw new Refusal($"{file}: нет проекта");
}
