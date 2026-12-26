// Все числа отчёта: считаются только из таблиц agents/results.
using System.Globalization;

internal sealed record Session(string Name, string Task, string Repo, bool Skill, double Wall, double Model, double Tools, Event[] Events, Build[] Builds, bool Timeout)
{
    /// <summary>Сколько секунд агент ждал этих вызовов: их время, пока команда, которая их запустила, не вернула ответ. Одновременные не складываются.</summary>
    public double Waiting(IEnumerable<Event> calls)
    {
        var spans = calls.Select(call => (call, command: Events.Where(e => e.Kind == "command" && e.At <= call.At && e.Until >= call.At && !e.Background).OrderByDescending(e => e.Until).FirstOrDefault()))
            .Where(p => p.command is not null).Select(p => (From: p.call.At, To: Math.Min(p.call.Until, p.command!.Until))).OrderBy(s => s.From);
        double total = 0, reached = 0;
        foreach (var (from, to) in spans)
        {
            total += Math.Max(0, to - Math.Max(from, reached));
            reached = Math.Max(reached, to);
        }
        return total;
    }

    public Build[] Of(string kind) => [.. Builds.Where(b => b.Class == kind)];
    public double WaitingFor(string? kind = null) => Waiting(Builds.Where(b => kind is null || b.Class == kind).Select(b => b.Call));
}

internal sealed record Replay(string Session, int N, bool First, bool Second, string Way, int Code, double Wall, double Cpu, string[] Errors);

internal static class Numbers
{
    public static Session[] Sessions(string results)
    {
        var events = Table.Read(Path.Combine(results, "events.tsv")).Select(r => new Event(r)).ToLookup(e => e.Session);
        return [.. Table.Read(Path.Combine(results, "sessions.tsv")).Where(r => !r["session"].StartsWith("pilot")).Select(r =>
        {
            var own = events[r["session"]].ToArray();
            return new Session(r["session"], r["task"], r["repo"], r["skill"] == "yes", Event.Number(r["wall_s"]), Event.Number(r["model_s"]), Event.Number(r["tools_s"]), own,
                r["session"].StartsWith("ts") ? [] : [.. Classes.Of(own, false)], r["timeout"] == "yes");
        })];
    }

    public static Replay[] Replays(string results) => File.Exists(Path.Combine(results, "replay.tsv")) ? [.. Table.Read(Path.Combine(results, "replay.tsv")).Select(r => new Replay(r["session"], int.Parse(r["n"], CultureInfo.InvariantCulture), r["position"] == "first",
        r["worktree"] == "second", r["way"], int.Parse(r["code"], CultureInfo.InvariantCulture), Event.Number(r["wall_s"]), Event.Number(r["cpu_s"]), r["errors"].Split(" | ", StringSplitOptions.RemoveEmptyEntries)))] : [];

    public static (Build First, string Session, string Second, string Why)[] Second(string results, Session[] sessions) => [.. Table.Read(Path.Combine(results, "second.tsv")).Select(r =>
        (sessions.Single(s => s.Name == r["session"]).Builds.Single(b => b.Call.N == int.Parse(r["n"], CultureInfo.InvariantCulture)), r["session"], r["class"], r["why"]))];

    /// <summary>Проверка внутри сеанса со скиллом.</summary>
    public static Event[] Checks(Session s) => [.. s.Events.Where(e => e.Kind == "call" && e.Tool == "sfah" && e.Text.StartsWith("sfah check"))];

    public static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    /// <summary>Медиана и размах: «2 (0–5)».</summary>
    public static string Spread(IEnumerable<double> values, string format = "0.#")
    {
        var all = values.ToArray();
        string F(double v) => v.ToString(format, CultureInfo.InvariantCulture);
        return $"{F(Median(all))} ({F(all.Min())}–{F(all.Max())})";
    }

    public const string Unlike = "other result than in the session";

    /// <summary>Каждая повторённая сборка против sfah check на том же коде, в первом worktree.</summary>
    public static (string Session, Build Build, Replay Replayed, Replay Check, string Outcome, string Reason)[] Answers(Session[] sessions, Replay[] replays) =>
        [.. from s in sessions
            from b in s.Builds
            let own = replays.Where(r => r.Session == s.Name && r.N == b.Call.N && !r.Second).ToArray()
            where own.Length > 0
            let build = own.Single(r => r.Way == "build")
            let check = own.Single(r => r.Way == "sfah")
            let answer = (build.Code == 0) == (b.Call.Code == "0") ? Compare(build, check) : (Outcome: Unlike, Reason: "")
            select (s.Name, b, build, check, answer.Outcome, answer.Reason)];

    /// <summary>Замеры, где запустились все четыре способа. Способ с --no-restore не запускается, если этот проект ещё не восстанавливали.</summary>
    public static Replay[] Paired(Replay[] replays) => [.. replays.GroupBy(r => (r.Session, r.N, r.Second)).Where(g => g.Count() == 4 && !g.Any(r => r.Errors.Any(e => e.StartsWith("NETSDK1004")))).SelectMany(g => g)];

    /// <summary>Ответ проверки против ответа сборки на том же коде.</summary>
    public static (string Outcome, string Reason) Compare(Replay build, Replay check)
    {
        if (check.Code == 2)
            return ("not enough", "the check could not run");
        if (build.Code == 0 && check.Code == 0 || build.Code != 0 && check.Code != 0 && build.Errors.ToHashSet().SetEquals(check.Errors))
            return ("same answer", "");
        if (build.Code == 0)
            return ("not enough", "a false error of the check");
        if (check.Errors.Length > 0 && check.Errors.All(build.Errors.Contains))
            return ("same next step", "");
        var missed = build.Errors.Except(check.Errors).Select(e => e.Split('@')[0]).Distinct().ToArray();
        return ("not enough", missed.All(c => c.StartsWith("MSB") || c.StartsWith("NU")) ? $"a custom build step or restore ({string.Join(", ", missed)})"
            : missed.All(c => !c.StartsWith("CS")) ? $"analyzer or style rules ({string.Join(", ", missed)})" : $"other errors ({string.Join(", ", missed)})");
    }
}
