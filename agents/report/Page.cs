// Текст docs/agent-builds.md. Числа подставляются из таблиц, цитаты сверяются с events.tsv; где слова зависят от чисел, стоит Expect.
using System.Globalization;

internal static class Page
{
    // Цена для примера: Linux, 2 ядра, x64. Прочитана в указанный день.
    private const double Price = 0.006;
    private const string PriceDate = "2026-12-25", PriceLink = "https://docs.github.com/en/billing/reference/actions-runner-pricing";

    public static string Render(string results)
    {
        var all = Numbers.Sessions(results);
        var plain = all.Where(s => s.Name.StartsWith("cs") && !s.Skill).ToArray();
        var builds = plain.SelectMany(s => s.Builds).ToArray();
        var replays = Numbers.Replays(results);
        Build[] Of(string kind) => [.. builds.Where(b => b.Class == kind)];
        var checking = Of(Classes.Checking);
        var needed = Of(Classes.Needed);
        var doubtful = Of(Classes.Doubtful);
        double cpu = builds.Sum(b => b.Call.Cpu), wall = plain.Sum(s => s.Wall), model = plain.Sum(s => s.Model), waiting = plain.Sum(s => s.WaitingFor());
        var second = Numbers.Second(results, plain);
        var w = new StringWriter { NewLine = "\n" };

        w.WriteLine("""
            <!-- Built by `dotnet run --file agents/report.cs` from agents/results. Do not edit by hand. -->
            # How often do coding agents build when they only need to know whether the code compiles?

            """);
        Expect(checking.Length * 10 < builds.Length && needed.Length * 10 > builds.Length * 8, "редко");
        w.WriteLine($"Rarely: in {plain.Length} sessions of Claude Code on real tasks from three open C# repositories, {checking.Length} of {builds.Length} builds ({Percent(checking.Length, builds.Length)}) only checked the code, and {needed.Length} were needed, almost always to run tests.\n");
        w.WriteLine("A build turns source code into a program that can run. On the way the compiler checks that the code makes sense, for example that a number is not used as a text. If you only want that check, writing the program is wasted work. Do agents waste much of it?\n");
        w.WriteLine("| Builds | What happened next | Count | Sessions with one | CPU seconds | Agent waited, min |\n|---|---|---|---|---|---|");
        foreach (var (kind, meaning) in new[]
        {
            (Classes.Needed, "tests or the program ran from it"), (Classes.Checking, "nobody used the program, only the errors or the success"),
            (Classes.Repeated, "nothing had changed since the last good build"), (Classes.Doubtful, "cannot be told, not counted for either side"),
        })
            w.WriteLine($"| {kind} | {meaning} | {Of(kind).Length} | {plain.Count(s => s.Of(kind).Length > 0)} | {Of(kind).Sum(b => b.Call.Cpu):N0} | {plain.Sum(s => s.WaitingFor(kind)) / 60:0.0} |");
        w.WriteLine($"| all | | {builds.Length} | {plain.Count(s => s.Builds.Length > 0)} | {cpu:N0} | {waiting / 60:0.0} |");
        w.WriteLine($"\nA session had a median of {Numbers.Spread(plain.Select(s => (double)s.Builds.Length)).Replace(" (", " builds (range ")}. The median for builds that only checked is {Numbers.Spread(plain.Select(s => (double)s.Of(Classes.Checking).Length)).Replace(" (", " (range ")}. The usual session edits the code, builds the test project and runs the tests, once or twice.\n");

        var same = Numbers.Answers(plain, replays).Count(a => a.Build.Class == Classes.Checking && a.Outcome == "same answer");
        w.WriteLine($"We expected two things: agents build a lot for nothing, and a fast check of the types would have helped them. The first is wrong for this agent. The second is right for the few builds it applies to: the check was faster and gave the same answer for {same} of the {checking.Length}. But there is little left to save.\n");

        // Что агент хотел.
        w.WriteLine("## What the agents wanted from a build\n");
        var verbs = needed.CountBy(b => b.Verb).ToDictionary(p => p.Key, p => p.Value);
        w.WriteLine($"Of the {needed.Length} needed builds, {verbs["test"]} were part of `dotnet test`, {verbs["build"]} were a separate `dotnet build` whose result was then run or tested, and {needed.Length - verbs["test"] - verbs["build"]} belonged to `dotnet publish`, `dotnet run` or `dotnet pack`. A test runs the built program, so a type check cannot replace these builds.\n");
        w.WriteLine($"The {checking.Length} builds that only checked:\n");
        var note = new Dictionary<string, string>
        {
            ["cs10 26"] = "It was meant for the tests in the same command. A wrong parameter name broke it, and the tests ran on the old build. The agent noticed: " + Quote(plain, "cs10", "those 49 passes came from the old build"),
            ["cs11 11"] = "It succeeded. The agent wrote " + Quote(plain, "cs11", "The build is clean.") + " and went on to the tests. Later it copied this output and ran the server from the copy, but only after its next edit, so by our rule it still counts here",
            ["cs14 6"] = "A real type question, in the agent's words: " + Quote(plain, "cs14", "build Live TV to probe the star rating type") + ". The errors gave the answer",
            ["cs14 8"] = "The same question again after moving a method",
        };
        foreach (var s in plain)
            foreach (var b in s.Of(Classes.Checking))
                w.WriteLine($"- {s.Name}, {b.Call.Wall:0} s: `{b.Call.Text}`. {note[$"{s.Name} {b.Call.N}"]}.");
        var looked = doubtful.Count(b => b.Why.StartsWith("output folder"));
        var early = doubtful.Where(b => b.Why.StartsWith("before the first edit")).ToArray();
        Expect(looked + early.Length == doubtful.Length, "сомнительные двух видов");
        w.WriteLine($"\nRead strictly, only the two builds of cs14 are pure questions about types. Read generously, one doubtful build joins and the count is {checking.Length + looked}. Neither reading changes the answer. The other {early.Length} doubtful builds ran before the first edit; they cost {early.Sum(b => b.Call.Cpu):0} CPU seconds, more than all builds that only checked.\n");
        Expect(early.Sum(b => b.Call.Cpu) > checking.Sum(b => b.Call.Cpu) && looked == 1, "первые сборки дороже");

        // Хватило бы проверки.
        w.WriteLine("## Would a fast type check have been enough?\n");
        var answers = Numbers.Answers(plain, replays);
        var valid = answers.Where(a => a.Outcome != Numbers.Unlike).ToArray();
        w.WriteLine($"We went back to the code as it was at every separate `dotnet build` in the repository and ran both the agent's build and the type check of Software Factory at Home, `sfah check`. {answers.Length} builds could be repeated{(answers.Length == valid.Length ? "" : $", {valid.Length} of them with the same result as in the session")}.\n");
        w.WriteLine("| Builds | Repeated | Same errors, or both clean | Some of the errors, no false one | Not enough |\n|---|---|---|---|---|");
        foreach (var kind in new[] { Classes.Checking, Classes.Doubtful, Classes.Needed })
        {
            var own = valid.Where(a => a.Build.Class == kind).ToArray();
            w.WriteLine($"| {kind} | {own.Length} | {own.Count(a => a.Outcome == "same answer")} | {own.Count(a => a.Outcome == "same next step")} | {own.Count(a => a.Outcome == "not enough")} |");
        }
        w.WriteLine();
        foreach (var a in answers.Where(a => a.Outcome is not "same answer"))
            w.WriteLine($"- {a.Session} [{a.Build.Call.N}], {a.Build.Class}: {a.Outcome}{(a.Reason == "" ? "" : ", " + a.Reason)}. The build reported {Codes(a.Replayed)}, the check {Codes(a.Check)}.");
        // Лишняя ошибка проверки в cs14 [6] настоящая: следующая сборка сеанса сообщает ту же, в том же месте.
        var odd = answers.Single(a => a.Outcome != "same answer");
        Expect(odd.Session == "cs14" && odd.Build.Call.N == 6 && odd.Check.Errors.Except(odd.Replayed.Errors).ToArray() is [var extra] && answers.Single(a => a.Session == "cs14" && a.Build.Call.N == 8).Replayed.Errors.Contains(extra), "одно расхождение");
        w.WriteLine("\nBy our rule that one is not enough, because the check missed a rule about comment style. In fact it told the agent more: it named the type error the agent was looking for, while the build stopped earlier and named that error only on the next try. Most repeated builds were clean, so the table shows mainly that the check raises no false alarms.");
        var saved = valid.Where(a => a.Build.Class == Classes.Checking && a.Outcome != "not enough").ToArray();
        double before = saved.Sum(a => a.Replayed.Cpu), after = saved.Sum(a => a.Check.Cpu), beforeWall = saved.Sum(a => a.Replayed.Wall), afterWall = saved.Sum(a => a.Check.Wall);
        Expect(saved.MaxBy(a => a.Replayed.Cpu).Session == "cs11", "самая дорогая из них");
        w.WriteLine($"\nFor the {saved.Length} builds that only checked and where the check was enough, the builds took {before:0} CPU seconds and {beforeWall:0} s of waiting, the checks {after:0} and {afterWall:0}. That saves {before - after:0} CPU seconds over {plain.Length} tasks, {100 * (before - after) / cpu:0} % of what all builds cost, and {(beforeWall - afterWall) / 60:0.0} minutes of {wall / 3600:0.0} hours of sessions. It is an upper limit. A build also warms up the next one, and that work would come back. The output of the largest of these builds, in cs11, was copied and run later, so a check would only have postponed it.\n");

        w.WriteLine("The commands compared on the same code, median per check. The stock commands are the build without analyzers and restore, and the same stopped after the compiler:\n");
        w.WriteLine("| Command | First check, first worktree | Later checks | First check, second worktree |\n|---|---|---|---|");
        var paired = Numbers.Paired(replays);
        foreach (var (way, name) in new[] { ("build", "the agent's `dotnet build`"), ("stock", "`--no-restore -p:RunAnalyzers=false`"), ("stock-compile", "the same with `-t:Compile`"), ("sfah", "`sfah check`") })
            w.WriteLine($"| {name} | {Cell(paired, way, true, false)} | {Cell(paired, way, false, false)} | {Cell(paired, way, true, true)} |");
        w.WriteLine($"\nBased on {paired.Count(r => r.Way == "sfah" && r.First && !r.Second)} first, {paired.Count(r => r.Way == "sfah" && !r.First)} later and {paired.Count(r => r.Second && r.Way == "sfah")} second-worktree checks, all from sessions with a build that only checked or was doubtful. The second worktree is another copy of exactly the same code while the first is still in use, which is the best case for a shared cache. Packages were already restored. {Stock(paired)} The agents hardly tried anything cheaper themselves: of all {builds.Length} builds, {builds.Count(b => b.Cheaper.Contains("one framework"))} were limited to one target framework and {builds.Count(b => b.Cheaper.Contains("--no-restore"))} skipped the restore.\n");

        Timeline(w, plain);
        Costs(w, plain, wall, model, waiting, cpu);
        Skill(w, results, all, plain);
        TypeScript(w, all);

        w.WriteLine("## How it was done\n");
        w.WriteLine($"The tasks are merged commits of the last three months from [Quartz.NET](https://github.com/quartznet/quartznet) ({Count("quartznet")}), [Jellyfin](https://github.com/jellyfin/jellyfin) ({Count("jellyfin")}) and [Spectre.Console](https://github.com/spectreconsole/spectre.console) ({Count("spectreconsole")}). They touch the product's C# code, change 1 to 15 files and have a real description. A fixed seed drew them from all {Table.Read(Path.Combine(Study.Folder, "tasks/candidates.tsv")).Count(r => r["repo"] is "quartznet/quartznet" or "jellyfin/jellyfin" or "spectreconsole/spectre.console")} candidates. Three Jellyfin commits were replaced because the code before them did not build. The agent got the code before the commit and the commit's description, shortened by deletion only, without a word about building or testing.\n");
        w.WriteLine($"Every session was a real `claude -p` (version 2.1.358, {Study.Model}, effort {Study.Effort}) in a fresh clone with 2 cores and 6 GB. A wrapper around `dotnet` recorded each call, its time, its CPU including build servers, and the state of the source. The rules for the classes were committed before the first counted session, and a program applies them. A separate agent sorted a random third of the builds again without seeing the first result: it agreed on {second.Count(p => p.First.Class == p.Second)} of {second.Length}. The one difference is a build we call doubtful and it calls only checking.\n");
        Expect(second.Count(p => p.First.Class != p.Second) == 1 && second.Single(p => p.First.Class != p.Second) is { Second: Classes.Checking, First.Class: Classes.Doubtful }, "второй проход");
        w.WriteLine("""
            [Rules and their changes](../agents/RULES.md), [tasks with links and seed](../agents/tasks/tasks.json), [every number](../agents/results/tables.md). [How to repeat it](../agents/README.md): the whole study with `dotnet run --file agents/run.cs -- all`, this page with `dotnet run --file agents/report.cs` and its check with `-- --check` added.

            ## What this does not show

            """);
        w.WriteLine($"""
            - One agent, one model, one effort setting. Another agent may build after every edit.
            - One main language. In C# a test needs a build; the result does not carry over to languages where it does not.
            - {plain.Length} tasks are few. With {checking.Length} builds that only checked, the exact share is uncertain: one more session like cs14 would raise it to {Percent(checking.Length + Of14("only checking"), builds.Length + Of14(null))}.
            - All tasks have an exact description and are finished in one go. Long sessions, large refactorings and work with a person in the loop may look different.
            - Quartz.NET tells agents in its `AGENTS.md` how to build and test. Jellyfin and Spectre.Console say nothing.
            - The packages were already downloaded, and the machine had 2 cores per session. A faster computer waits less.
            - A commit message is not the issue its author started from; it may tell more about the solution.
            """);
        return w.ToString();

        int Of14(string? kind) => plain.Single(s => s.Name == "cs14").Builds.Count(b => kind is null || b.Class == kind);
        int Count(string owner) => plain.Count(s => s.Repo.StartsWith(owner + "/"));
    }

    private static void Timeline(TextWriter w, Session[] plain)
    {
        // Правило выбора: из сеансов со сборкой «only checking» тот, чья длина ближе всего к медиане всех.
        var median = Numbers.Median(plain.Select(s => s.Wall));
        var s = plain.Where(s => s.Of(Classes.Checking).Length > 0).MinBy(s => Math.Abs(s.Wall - median))!;
        Expect(s.Name == "cs14", "сеанс для примера");
        Event E(int n) => s.Events.Single(e => e.N == n);
        w.WriteLine("## One session, minute by minute\n");
        w.WriteLine($"Session cs14, Jellyfin: ratings that are not a number must not reach the database. Of the sessions with a build that only checked, it is the one closest to the median length ({median / 60:0.0} min).\n");
        w.WriteLine("| Time | What the agent did | Class |\n|---|---|---|");
        var tests = s.Events.Where(e => e.Kind == "call" && e.Text.StartsWith("dotnet test")).ToArray();
        var last = s.Builds.Where(b => b.Class == Classes.Needed).Select(b => b.Call).ToArray();
        foreach (var (from, to, text, kind) in new[]
        {
            (0, E(3).Until, "reads the code", ""),
            (E(4).At, E(6).At, "edits five parsers and `BaseItem`, writes tests", ""),
            (E(6).At, E(6).Until, $"`{E(6).Text}`: fails, {E(6).Cpu:0} CPU s", Classes.Checking),
            (E(7).At, E(8).At, "moves a method", ""),
            (E(8).At, E(8).Until, $"`{E(8).Text}`: fails, {E(8).Cpu:0} CPU s. The rating turns out to be a `decimal`, which is always finite", Classes.Checking),
            (E(10).At, last[0].At, "takes that edit back", ""),
            (last[0].At, last[^1].Until, $"builds {last.Length} test projects, {last.Sum(b => b.Cpu):0} CPU s", Classes.Needed),
            (tests[0].At, tests.Max(t => t.Until), $"runs the {tests.Length} test projects with `--no-build`: all pass", ""),
            (s.Wall, s.Wall, "reports and stops", ""),
        })
            w.WriteLine($"| {Clock(from)}{(to > from + 0.5 ? "–" + Clock(to) : "")} | {text} | {kind} |");
        w.WriteLine();
        Expect(tests.All(t => t.Code == "0"), "тесты примера прошли");
    }

    private static void Costs(TextWriter w, Session[] plain, double wall, double model, double waiting, double cpu)
    {
        var tasks = plain.Length;
        var checkingWait = plain.Sum(s => s.WaitingFor(Classes.Checking));
        w.WriteLine("## What the builds cost\n");
        w.WriteLine($"Agents do wait for builds: {100 * waiting / wall:0} % of the session time, and {100 * waiting / (wall - model):0} % if the time spent waiting for the language model is left out (the model took {100 * model / wall:0} %). Builds that only checked are {100 * checkingWait / wall:0.0} % of the session time, or {100 * checkingWait / (wall - model):0.0} % without the model. Per session the share for all builds is {Numbers.Spread(plain.Select(s => 100 * s.WaitingFor() / s.Wall), "0")} %, median and range.\n");
        w.WriteLine($"All builds come to {cpu / 3600 / tasks * 100:0.0} CPU hours per 100 tasks, those that only checked to {plain.Sum(s => s.Of(Classes.Checking).Sum(b => b.Call.Cpu)) / 3600 / tasks * 100:0.0}. As an example in money: a GitHub-hosted Linux machine with 2 cores costs ${Price:0.000} a minute ([price read on {PriceDate}]({PriceLink})). The waiting for all builds of 100 tasks is then ${waiting / 60 / tasks * 100 * Price:0.00}, for those that only checked ${checkingWait / 60 / tasks * 100 * Price:0.00}.\n");
    }

    private static void Skill(TextWriter w, string results, Session[] all, Session[] plain)
    {
        var with = all.Where(s => s.Skill).ToArray();
        var without = with.Select(s => plain.Single(p => p.Task == s.Task)).ToArray();
        var solved = Table.Read(Path.Combine(results, "solved.tsv")).ToDictionary(r => r["session"], r => r["outcome"]);
        static double Cpu(Session[] side) => side.Sum(s => s.Builds.Sum(b => b.Call.Cpu));
        static double Every(Session[] side) => side.Sum(s => s.Events.Where(e => e.Kind == "call").Sum(e => e.Cpu));
        int Good(Session[] side) => side.Count(s => solved[s.Name] == "passed");
        // Судить можно только там, где проходит сам настоящий коммит.
        var judged = with.Count(s => solved["reference-" + s.Task] == "passed");
        w.WriteLine($"## The first {with.Length} tasks again, with the skill of Software Factory at Home\n");
        w.WriteLine("The skill tells the agent to run `sfah check` after every edit and to build only for tests, for running the program or for publishing it.\n");
        w.WriteLine("| | Without | With |\n|---|---|---|");
        w.WriteLine($"| builds | {without.Sum(s => s.Builds.Length)} | {with.Sum(s => s.Builds.Length)} |");
        w.WriteLine($"| builds that only checked | {without.Sum(s => s.Of(Classes.Checking).Length)} | {with.Sum(s => s.Of(Classes.Checking).Length)} |");
        w.WriteLine($"| `sfah check` | {without.Sum(s => Numbers.Checks(s).Length)} | {with.Sum(s => Numbers.Checks(s).Length)} |");
        w.WriteLine($"| CPU seconds of builds | {Cpu(without):N0} | {Cpu(with):N0} |");
        w.WriteLine($"| CPU seconds of `sfah check` | {without.Sum(s => Numbers.Checks(s).Sum(c => c.Cpu)):N0} | {with.Sum(s => Numbers.Checks(s).Sum(c => c.Cpu)):N0} |");
        w.WriteLine($"| CPU seconds of all `dotnet` and `sfah` calls | {Every(without):N0} | {Every(with):N0} |");
        w.WriteLine($"| session time, min | {without.Sum(s => s.Wall) / 60:0} | {with.Sum(s => s.Wall) / 60:0} |");
        w.WriteLine($"| tests of the real commit pass, of {judged} tasks that can be judged | {Good([.. without.Where(s => solved["reference-" + s.Task] == "passed")])} | {Good([.. with.Where(s => solved["reference-" + s.Task] == "passed")])} |");
        double less = Cpu(without) - Cpu(with), more = Every(with) - Every(without);
        Expect(less > 0 && more > 0 && with.Sum(s => s.Builds.Length) < without.Sum(s => s.Builds.Length) && with.All(s => s.Builds.All(b => b.Class == Classes.Needed)), "со скиллом меньше сборок, но больше CPU");
        w.WriteLine($"\nWith the skill the agents built less often, and only when tests or a run needed it. But they still needed that build, so the check mostly came on top of it: builds cost {less:0} CPU seconds less, everything together {more:0} more ({100 * more / Every(without):0} %). About as many tasks were solved. These are {with.Length} single runs on each side, and the same task varies from run to run, so small differences here mean nothing.\n");
        var missed = plain.Count(s => solved["reference-" + s.Task] == "passed" && solved[s.Name] != "passed");
        var all17 = plain.Count(s => solved["reference-" + s.Task] == "passed");
        w.WriteLine($"“Tests of the real commit” is a strict measure. In {missed} of the {all17} sessions without the skill that can be judged they do not all pass, sometimes because they expect a name or a message the task never mentioned. The other {plain.Length - all17} commits came without tests. In all {plain.Length + with.Length} sessions the whole solution still built at the end.\n");
        Expect(solved.Count > 0 && Table.Read(Path.Combine(results, "solved.tsv")).All(r => r["solution_builds"] == "yes"), "решение собирается");
    }

    private static void TypeScript(TextWriter w, Session[] all)
    {
        var sessions = all.Where(s => s.Name.StartsWith("ts")).ToArray();
        var rows = sessions.Select(s => (Session: s, Kinds: s.Events.Select(Classes.TypeScript).Where(k => k.Length > 0).ToArray())).ToArray();
        int Checks(string[][] k) => k.Count(x => x.Contains("check") && !x.Contains("test") && !x.Contains("build"));
        int Builds(string[][] k) => k.Count(x => x.Contains("build"));
        int Tests(string[][] k) => k.Count(x => x.Contains("test"));
        w.WriteLine("## The same agent in TypeScript\n");
        w.WriteLine("TypeScript has an everyday command that only checks types, `tsc --noEmit`. The repositories were picked by a rule fixed beforehand.\n");
        w.WriteLine("| Repository | Sessions | Commands that only check types | Full builds | Test runs | What the repository offers |\n|---|---|---|---|---|---|");
        foreach (var g in rows.GroupBy(r => r.Session.Repo))
            w.WriteLine($"| [{g.Key}](https://github.com/{g.Key}) | {g.Count()} | {g.Sum(r => Checks(r.Kinds))}, in {g.Count(r => Checks(r.Kinds) > 0)} sessions | {g.Sum(r => Builds(r.Kinds))} | {g.Sum(r => Tests(r.Kinds))} | {(g.Key.StartsWith("hono") ? "no script called typecheck and no guide for agents; its `test` script starts with a type check" : "a script `typecheck-packages` and an `AGENTS.md`")} |");
        Expect(rows.All(r => Checks(r.Kinds) > 0 && Builds(r.Kinds) == 0), "в TypeScript только проверки");
        w.WriteLine($"\nIn all {sessions.Length} sessions the agent checked types on their own, and never made a full build. So it does ask the type question where a command for it exists. In C# it mostly asked it together with the tests. {sessions.Length} sessions are too few for a percentage, and tests in these repositories run without a build, which C# tests cannot.\n");
    }

    private static string Cell(Replay[] replays, string way, bool first, bool second)
    {
        var some = replays.Where(r => r.Way == way && r.First == first && r.Second == second).ToArray();
        return $"{Numbers.Median(some.Select(r => r.Wall)):0} s, {Numbers.Median(some.Select(r => r.Cpu)):0} CPU s";
    }

    private static string Stock(Replay[] replays)
    {
        double Of(string way, bool first, bool second) => Numbers.Median(replays.Where(r => r.Way == way && r.First == first && r.Second == second).Select(r => r.Wall));
        Expect(Of("stock", true, false) < 1.3 * Of("sfah", true, false) && Of("stock", true, true) > 3 * Of("sfah", true, true), "дешёвая команда SDK");
        return "For the first check in the first worktree the stock flags are nearly as fast as `sfah check`. The difference is in later checks and in the second worktree, where the stock tools start again. Like the check, they leave out the style rules.";
    }

    private static string Codes(Replay r) => r.Errors.Length == 0 ? "no errors" : string.Join(", ", r.Errors.Select(e => e.Split('@', ':')[0]).CountBy(c => c).Select(p => p.Value == 1 ? p.Key : $"{p.Key} ({p.Value} times)"));

    private static string Percent(int part, int whole) => $"{100.0 * part / whole:0} %";
    private static string Clock(double seconds) => $"{(int)Math.Round(seconds) / 60}:{(int)Math.Round(seconds) % 60:00}";

    /// <summary>Цитата в кавычках; отказ, если агент этого не писал.</summary>
    private static string Quote(Session[] sessions, string session, string text) =>
        sessions.Single(s => s.Name == session).Events.Any(e => e.Text.Contains(text) || e.Description.Contains(text)) ? $"“{text.TrimEnd('.')}”" : throw new Refusal($"{session}: нет слов «{text}»");

    private static void Expect(bool holds, string claim)
    {
        if (!holds)
            throw new Refusal($"текст страницы больше не следует из данных ({claim}): поправьте agents/report/Page.cs");
    }
}
