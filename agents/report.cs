#!/usr/bin/env dotnet
// Строит docs/agent-builds.md и agents/results/tables.md по таблицам agents/results. Текст страницы в report/Page.cs.
//
//   mise run agents:report               пересоздать
//   mise run agents:report -- --check    сверить готовые документы, builds.tsv и паспорта с данными
//
// У builds.tsv паспорта нет: это не замер, а классы, которые правила lib/Classes.cs дают по events.tsv. Здесь они считаются заново.
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Common.cs
#:include lib/Classes.cs
#:include report/Numbers.cs
#:include report/Page.cs

using System.Globalization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
return Provenance.Run(() =>
{
    var results = Path.Combine(Study.Folder, "results");
    string At(string name) => Path.Combine(results, name);
    Provenance.Load(At("sessions.tsv"), At("events.tsv"));
    foreach (var name in new[] { "replay.tsv", "solved.tsv", "second.tsv" })
        Provenance.Load(At(name));
    Classed(results, args.Contains("--check"));
    var pages = new[] { (Path: At("tables.md"), Text: Facts.Tables(results)), (Path: Path.Combine(Provenance.Root, "docs/agent-builds.md"), Text: Page.Render(results)) };
    foreach (var page in pages)
        if (!args.Contains("--check"))
            File.WriteAllText(page.Path, page.Text);
        else if (!File.Exists(page.Path) || File.ReadAllText(page.Path) != page.Text)
            throw new Refusal($"{page.Path}: не соответствует данным, пересоздайте: mise run agents:report");
    Console.WriteLine(args.Contains("--check") ? "документы соответствуют данным" : string.Join('\n', pages.Select(p => p.Path)));
});

// Сверяет builds.tsv с классами по events.tsv или переписывает его.
static void Classed(string results, bool check)
{
    var file = Path.Combine(results, "builds.tsv");
    var rows = Classes.Rows([.. Table.Read(Path.Combine(results, "events.tsv")).Select(r => new Event(r)).Where(e => !e.Session.StartsWith("ts")).GroupBy(e => e.Session)]);
    var fresh = check ? Path.GetTempFileName() : file;
    Table.Write(fresh, Classes.Columns, rows);
    var same = !check || (File.Exists(file) && File.ReadAllText(file) == File.ReadAllText(fresh));
    if (check)
        File.Delete(fresh);
    if (!same)
        throw new Refusal($"{file}: не соответствует events.tsv, пересоздайте: mise run agents:report");
}

internal static class Facts
{
    private static readonly string[] Kinds = [Classes.Checking, Classes.Repeated, Classes.Doubtful, Classes.Needed];

    public static string Tables(string results)
    {
        var w = new StringWriter { NewLine = "\n" };
        var all = Numbers.Sessions(results);
        var plain = all.Where(s => s.Name.StartsWith("cs") && !s.Skill).ToArray();
        var replays = Numbers.Replays(results);
        w.WriteLine($"## Builds of {plain.Length} sessions without the skill\n");
        Classed(w, plain);
        w.WriteLine("\nWhy a build is doubtful:\n");
        foreach (var why in plain.SelectMany(s => s.Of(Classes.Doubtful)).GroupBy(b => b.Why.Split(':')[0]).OrderByDescending(g => g.Count()))
            w.WriteLine($"- {why.Key}: {why.Count()}, {why.Sum(b => b.Call.Cpu):0} CPU s");
        var builds = plain.SelectMany(s => s.Builds).ToArray();
        w.WriteLine($"\nNeeded builds by verb: {string.Join(", ", builds.Where(b => b.Class == Classes.Needed).GroupBy(b => b.Verb).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}"))}.");
        w.WriteLine($"Needed although no source had changed: {builds.Count(b => b.Class == Classes.Needed && b.Unchanged)}. Test or run calls that ended in compiler or analyzer errors: {builds.Count(b => b.Class == Classes.Needed && b.Verb != "build" && b.CompileFailed)}.");
        w.WriteLine($"Overlapping calls share the CPU: {plain.Sum(s => s.Builds.Count(b => b.Call.Overlap))} builds.");
        w.WriteLine($"Options for a cheaper check: {string.Join(", ", builds.SelectMany(b => b.Cheaper).GroupBy(c => c).Select(g => $"{g.Key} {g.Count()}"))}.");
        double wall = plain.Sum(s => s.Wall), model = plain.Sum(s => s.Model), waiting = plain.Sum(s => s.WaitingFor());
        w.WriteLine($"\nSession time {wall / 3600:0.0} h, model {100 * model / wall:0} %, waiting for builds {100 * waiting / wall:0} % of it and {100 * waiting / (wall - model):0} % without the model. Builds took {builds.Sum(b => b.Call.Cpu) / 3600 / plain.Length * 100:0.0} CPU hours per 100 tasks.");
        w.WriteLine("\n## Per session\n");
        w.WriteLine("| Session | Repository | Minutes | Model, min | Waiting for builds, min | " + string.Join(" | ", Kinds) + " | CPU s of builds |");
        w.WriteLine("|---|---|---|---|---|" + string.Concat(Kinds.Select(_ => "---|")) + "---|");
        foreach (var s in all.Where(s => s.Name.StartsWith("cs")))
            w.WriteLine($"| {s.Name} | {s.Repo.Split('/')[1]} | {s.Wall / 60:0.0} | {s.Model / 60:0.0} | {s.WaitingFor() / 60:0.0} | {string.Join(" | ", Kinds.Select(k => s.Of(k).Length))} | {s.Builds.Sum(b => b.Call.Cpu):0} |");
        w.WriteLine("\n## Every build that only checked or repeated\n");
        foreach (var s in all.Where(s => s.Name.StartsWith("cs")))
            foreach (var b in s.Builds.Where(b => b.Class is Classes.Checking or Classes.Repeated))
                w.WriteLine($"- {s.Name} [{b.Call.N}] {b.Class}, exit {b.Call.Code}, {b.Call.Wall:0} s, {b.Call.Cpu:0} CPU s: `{Classes.Cut(b.Call.Text, 140)}`\n  - said: {b.Said} // {b.Command?.Description}\n  - next: {b.Next}");
        if (replays.Length > 0)
            Replayed(w, plain, replays);
        var pairs = all.Where(s => s.Skill).Select(s => (With: s, Without: plain.Single(p => p.Task == s.Task))).ToArray();
        if (pairs.Length > 0)
        {
            w.WriteLine($"\n## The first {pairs.Length} tasks without and with the skill\n\n### Without\n");
            Classed(w, [.. pairs.Select(p => p.Without)]);
            w.WriteLine("\n### With\n");
            Classed(w, [.. pairs.Select(p => p.With)]);
            foreach (var (name, side) in new[] { ("without", pairs.Select(p => p.Without).ToArray()), ("with", pairs.Select(p => p.With).ToArray()) })
                w.WriteLine($"\n{name}: `sfah check` {side.Sum(s => Numbers.Checks(s).Length)} calls, {side.Sum(s => Numbers.Checks(s).Sum(c => c.Cpu)):0} CPU s; session time {side.Sum(s => s.Wall) / 60:0} min; all calls {side.Sum(s => s.Events.Where(e => e.Kind == "call").Sum(e => e.Cpu)):0} CPU s");
        }
        w.WriteLine("\n## Second pass\n");
        var second = Numbers.Second(results, plain);
        w.WriteLine($"{second.Count(p => p.First.Class == p.Second)} of {second.Length} builds got the same class.\n");
        foreach (var (build, name, other, why) in second.Where(p => p.First.Class != p.Second))
            w.WriteLine($"- {name} [{build.Call.N}]: first {build.Class} ({build.Why}), second {other} ({why})");
        if (File.Exists(Path.Combine(results, "solved.tsv")))
        {
            w.WriteLine("\n## Solved\n");
            foreach (var row in Table.Read(Path.Combine(results, "solved.tsv")))
                w.WriteLine($"- {row["session"]}: {row["outcome"]} {row["passed"]}/{row["failed"]} builds={row["solution_builds"]} {Classes.Cut(row["detail"], 160)}");
        }
        w.WriteLine("\n## TypeScript\n\n| Session | Repository | Type check only | Full build | Tests | Tests with a type check inside |\n|---|---|---|---|---|---|");
        foreach (var s in all.Where(s => s.Name.StartsWith("ts")))
        {
            var kinds = s.Events.Select(Classes.TypeScript).Where(k => k.Length > 0).ToArray();
            w.WriteLine($"| {s.Name} | {s.Repo.Split('/')[1]} | {kinds.Count(k => k.Contains("check") && !k.Contains("test") && !k.Contains("build"))} | {kinds.Count(k => k.Contains("build"))} | {kinds.Count(k => k.Contains("test"))} | {kinds.Count(k => k.Contains("test") && k.Contains("check"))} |");
        }
        return w.ToString();
    }

    private static void Classed(TextWriter w, Session[] sessions)
    {
        var cpu = sessions.Sum(s => s.Builds.Sum(b => b.Call.Cpu));
        var count = sessions.Sum(s => s.Builds.Length);
        w.WriteLine("| Class | Builds | Share | Sessions with one | Per session, median (range) | CPU s | Share of CPU | Waiting, min | Waiting, % of session time |");
        w.WriteLine("|---|---|---|---|---|---|---|---|---|");
        foreach (var kind in Kinds)
        {
            var own = sessions.SelectMany(s => s.Of(kind)).ToArray();
            w.WriteLine($"| {kind} | {own.Length} | {100.0 * own.Length / count:0} % | {sessions.Count(s => s.Of(kind).Length > 0)} | {Numbers.Spread(sessions.Select(s => (double)s.Of(kind).Length))} | {own.Sum(b => b.Call.Cpu):0} | {100 * own.Sum(b => b.Call.Cpu) / cpu:0} % | {sessions.Sum(s => s.WaitingFor(kind)) / 60:0.0} | {100 * sessions.Sum(s => s.WaitingFor(kind)) / sessions.Sum(s => s.Wall):0.0} % |");
        }
        w.WriteLine($"| all | {count} | | {sessions.Count(s => s.Builds.Length > 0)} | {Numbers.Spread(sessions.Select(s => (double)s.Builds.Length))} | {cpu:0} | | {sessions.Sum(s => s.WaitingFor()) / 60:0.0} | {100 * sessions.Sum(s => s.WaitingFor()) / sessions.Sum(s => s.Wall):0.0} % |");
    }

    private static void Replayed(TextWriter w, Session[] plain, Replay[] replays)
    {
        w.WriteLine("\n## Would a check have given the same answer\n\n| Class of the build | Builds | Same answer | Same next step | Not enough |\n|---|---|---|---|---|");
        var answers = Numbers.Answers(plain, replays);
        foreach (var kind in Kinds)
        {
            var own = answers.Where(a => a.Build.Class == kind && a.Outcome != Numbers.Unlike).ToArray();
            w.WriteLine($"| {kind} | {own.Length} | {own.Count(o => o.Outcome == "same answer")} | {own.Count(o => o.Outcome == "same next step")} | {own.Count(o => o.Outcome == "not enough")} |");
        }
        w.WriteLine();
        foreach (var a in answers.Where(a => a.Outcome != "same answer"))
            w.WriteLine($"- {a.Session} [{a.Build.Call.N}] {a.Build.Class}: {a.Outcome} {a.Reason}\n  - build, exit {a.Replayed.Code}: {string.Join(", ", a.Replayed.Errors)}\n  - check, exit {a.Check.Code}: {string.Join(", ", a.Check.Errors)}");
        var paired = Numbers.Paired(replays);
        w.WriteLine($"\n{replays.Where(r => r.Way.StartsWith("stock")).Select(r => (r.Session, r.N, r.Second)).Distinct().Count() - paired.Select(r => (r.Session, r.N, r.Second)).Distinct().Count()} states are left out of the next table: their project had never been restored, so `--no-restore` could not run.");
        w.WriteLine("\n| Way | First check in the first worktree | Later checks | First check in the second worktree |\n|---|---|---|---|");
        foreach (var way in new[] { "build", "stock", "stock-compile", "sfah" })
        {
            string Cell(Func<Replay, bool> which) => paired.Where(r => r.Way == way && which(r)).ToArray() is { Length: > 0 } some ? $"{Numbers.Median(some.Select(r => r.Wall)):0.0} s, {Numbers.Median(some.Select(r => r.Cpu)):0.0} CPU s ({some.Length})" : "";
            w.WriteLine($"| {way} | {Cell(r => r.First && !r.Second)} | {Cell(r => !r.First && !r.Second)} | {Cell(r => r.Second)} |");
        }
    }
}
