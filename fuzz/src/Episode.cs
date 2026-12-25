using System.Diagnostics;

namespace Sfah.Fuzz;

/// <summary>Найденное расхождение вместе с историей, которая к нему привела.</summary>
internal sealed record Finding(int Seed, Settings Settings, State Start, IReadOnlyDictionary<string, byte[]> Binary, List<Step[]> Rounds, Difference Difference, bool Stable);

/// <summary>Счётчики для итога. По ним видно, проверяло ли что-нибудь это время.</summary>
internal sealed class Totals
{
    public int Steps, Green, FullChecks, StockChecks, Builds, RootEdits, DirectChanged, TransitiveChanged;

    /// <summary>Правки кода, сколько из них хоть в одном проекте проверены как правка, и сколько проектов ответили каждым путём.</summary>
    public int Edits, IncrementalEdits, Cached, Incremental, Whole;

    /// <summary>
    /// Шаги, ответ которых сверен с полной проверкой: отдельной или той, что делает сам воркер. С --self-check остальные ответы
    /// (из кэша или сразу полные) ни с чем не сверяются.
    /// </summary>
    public int Compared;

    /// <summary>Шаги, на которых проверка не состоялась и в эталоне тоже, по причинам.</summary>
    public SortedDictionary<string, int> Refusals { get; } = new(StringComparer.Ordinal);

    /// <summary>Доля проверок проектов, которые прошли путём правки. Ответы из кэша не в счёт: там проверять было нечего.</summary>
    public double IncrementalShare => Incremental + Whole == 0 ? 0 : (double)Incremental / (Incremental + Whole);

    public SortedDictionary<string, (int All, int Green, int Changed)> Kinds { get; } = new(StringComparer.Ordinal);
}

/// <summary>Одна длинная последовательность: несколько worktree, один демон, после каждого шага сравнение с эталоном.</summary>
internal sealed class Episode(Settings settings, State start, IReadOnlyDictionary<string, byte[]> binary, string directory, int seed, int trees, double stockRate, double builds, double restarts, double fullRate, Totals totals, Action<string> log)
{
    /// <summary>Идёт, пока не кончатся раунды или время, и останавливается на первом расхождении.</summary>
    public Finding? Run(int rounds, Func<bool> expired, Oracle full, StockBuild stock)
    {
        var built = totals.Builds;
        using var arena = new Arena(settings, Path.Combine(directory, "arena"), start, binary, Enumerable.Range(0, trees));
        var players = Enumerable.Range(0, trees).Select(tree => new Player(tree, new Random(HashCode(seed, tree)), start, builds)).ToArray();
        var stockChoice = new Random(HashCode(seed, -1));
        var restartChoice = new Random(HashCode(seed, -3));
        var branches = new SortedDictionary<string, State>(StringComparer.Ordinal) { ["main"] = start };
        var history = new List<Step[]>();
        var previous = new Outcome?[trees];
        var fullChoice = new Random(HashCode(seed, -2));
        var compared = false;

        for (var number = 0; number <= rounds && (number == 0 || !expired()); number++)
        {
            var before = players.Select(p => p.State).ToArray();
            Step[] round = number == 0
                ? [.. players.Select((_, tree) => new Step(tree, "начало", "первая проверка", new(StringComparer.Ordinal)))]
                : [.. players.Select((player, tree) => player.Next([.. before.Where((_, other) => other != tree)], branches,
                    // Даже короткий прогон хотя бы раз собирает решение.
                    build: builds > 0 && totals.Builds == built && tree == 0 && number == rounds / 3))];
            totals.Builds += round.Count(s => s.Build);
            if (number > 0 && restartChoice.NextDouble() < restarts)
                round[0] = round[0] with { RestartMs = restartChoice.NextDouble() < 0.5 ? restartChoice.Next(600) : 3000 };
            history.Add(round);

            var ours = arena.Run(round);
            var states = players.Select(p => p.State).ToArray();
            var expected = new Outcome[trees];
            // Когда воркер сверяет себя сам, внешний эталон нужен изредка: он видит то, что случается до компиляции.
            var external = !settings.SelfCheck || fullChoice.NextDouble() < fullRate;
            Arena.OnThreads(trees, tree => expected[tree] = external || ours[tree].ExitCode == Outcome.NotChecked
                ? full.Check(states[tree], binary) : ours[tree] with { Problem = null });

            totals.Compared += ours.Count(answer => external || answer.ExitCode == Outcome.NotChecked || answer.Served.Incremental > 0);
            for (var tree = 0; tree < trees; tree++)
            {
                Count(round[tree], before[tree], previous[tree], expected[tree], ours[tree], number == 0);
                previous[tree] = expected[tree];
                players[tree].Learn(expected[tree]);
                log($"  {number,4} worktree {tree} {(expected[tree].Green ? "зелёный" : "красный"),-7} {round[tree].Kind}: {round[tree].Note.ReplaceLineEndings(" ")}");
            }

            for (var tree = 0; tree < trees; tree++)
            {
                var against = ours[tree].Problem == Outcome.Unconfirmed ? settings.Against : Difference.FullCheck;
                if (Difference.Between(ours[tree], expected[tree], against) is not { } difference)
                    continue;
                if (against == Difference.Worker)
                    return new Finding(seed, settings, start, binary, Until(history, tree), difference, Stable: true);
                // Эталон пересчитывается: если он сам отвечает по-разному, виноват не кэш, и находка помечается.
                var again = full.Repeat(states[tree], binary);
                var stable = Difference.Between(again, expected[tree], Difference.FullCheck) is null;
                return new Finding(seed, settings with { SelfCheck = false }, start, binary, Until(history, tree), difference, stable);
            }

            for (var tree = 0; tree < trees; tree++)
            {
                // Даже короткий прогон хотя бы раз сверяется со стоковым csc.
                var forced = number == rounds && tree == trees - 1 && !compared && stockRate > 0;
                if (stockChoice.NextDouble() >= stockRate && !forced)
                    continue;
                compared = true;
                totals.StockChecks++;
                if (StockBuild.Compare(expected[tree], stock.Check(states[tree], binary), states[tree]) is { } difference)
                {
                    // Кэш здесь ни при чём: хватает одного состояния, без истории.
                    var only = new Step(0, "состояние", "полная проверка", new(StringComparer.Ordinal));
                    return new Finding(seed, settings with { SelfCheck = false }, states[tree], binary, [[only]], difference, Stable: true);
                }
            }
        }
        return null;
    }

    /// <summary>Последним в последнем раунде остаётся шаг, на котором нашлось расхождение.</summary>
    private static List<Step[]> Until(List<Step[]> history, int tree)
    {
        var last = history[^1];
        return [.. history.SkipLast(1), [.. last.Where(s => s.Tree != tree), last.First(s => s.Tree == tree)]];
    }

    private void Count(Step step, State before, Outcome? old, Outcome expected, Outcome ours, bool first)
    {
        totals.Steps++;
        if (!first)
        {
            totals.Edits += step.Writes.Count > 0 ? 1 : 0;
            totals.IncrementalEdits += step.Writes.Count > 0 && ours.Served.Incremental > 0 ? 1 : 0;
            totals.Cached += ours.Served.Cached;
            totals.Incremental += ours.Served.Incremental;
            totals.Whole += ours.Served.Whole;
        }
        if (ours.ExitCode == Outcome.NotChecked && expected.ExitCode == Outcome.NotChecked)
        {
            var reason = (ours.Refusal ?? ours.Lines.FirstOrDefault() ?? "без объяснения").Split('\n')[0];
            totals.Refusals[reason] = totals.Refusals.GetValueOrDefault(reason) + 1;
        }
        if (expected.Green)
            totals.Green++;
        var changed = old is not null ? old.Lines.Except(expected.Lines).Concat(expected.Lines.Except(old.Lines)).ToArray() : [];
        var (all, green, different) = totals.Kinds.GetValueOrDefault(step.Kind);
        totals.Kinds[step.Kind] = (all + 1, green + (expected.Green ? 1 : 0), different + (changed.Length > 0 ? 1 : 0));

        // Дошла ли правка одного проекта до диагностик тех, кто от него зависит. Строки «пропущен» не в счёт: кода там не проверяли.
        var projects = before.Projects;
        var edited = step.Writes.Keys.Select(projects.Owner).Distinct().ToArray();
        if (edited is not [{ } project] || projects.Dependents[project].Length == 0)
            return;
        totals.RootEdits++;
        var reached = changed.Where(line => line.StartsWith(Outcome.Root, StringComparison.Ordinal) && line.Contains("): ", StringComparison.Ordinal)).Select(line => projects.Owner(line[(Outcome.Root.Length + 1)..]))
            .Where(owner => owner is not null && projects.Dependents[project].Contains(owner)).Distinct().ToArray();
        if (reached.Any(owner => projects.IsDirect(owner!, project)))
            totals.DirectChanged++;
        if (reached.Any(owner => !projects.IsDirect(owner!, project)))
            totals.TransitiveChanged++;
    }

    /// <summary>Стандартный HashCode меняется от запуска к запуску, а seed должен повторять последовательность.</summary>
    private static int HashCode(int seed, int stream) => unchecked((int)((uint)seed * 2654435761u ^ (uint)(stream + 1) * 40503u));
}
