using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfah.Fuzz;

/// <summary>Начальное состояние и раунды правок. Расхождение видно на последнем шаге последнего раунда.</summary>
internal sealed record Scenario(State Start, ImmutableList<Step[]> Rounds)
{
    public IEnumerable<Step> Steps => Rounds.SelectMany(r => r);

    public Step Last => Rounds[^1][^1];

    /// <summary>Содержимое worktree последнего шага к моменту сравнения.</summary>
    public State Final => Steps.Where(s => s.Tree == Last.Tree).Aggregate(Start, (state, step) => state.With(step.Writes));

    public string Hash => State.Digest([Start.Hash, .. Rounds.SelectMany(r => r.Select(s => $"{s.Tree} {s.Commit} {s.RaceMs} {s.Build} {s.RestartMs} {string.Join('\0', s.Writes.Select(w => w.Key + "\0" + (w.Value ?? "\0")))}").Append("|"))]);
}

/// <summary>
/// Уменьшает последовательность: сначала шаги, потом проекты, файлы, члены и операторы. Каждый кандидат выполняется
/// с нуля, с новым демоном и пустым кэшем, и принимается, только если расхождение осталось того же вида.
/// </summary>
internal sealed class Shrinker(Settings settings, IReadOnlyDictionary<string, byte[]> binary, Difference wanted, string directory, Oracle full, StockBuild stock, TimeSpan limit, int jobs, Action<string> log)
{
    private readonly ConcurrentDictionary<string, Difference?> known = [];
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private int trials, folder, sketches;
    private readonly Sketch sketch = new(settings.Sdk);
    private bool reusePlans = true;
    private Func<Scenario, bool> probe = null!;

    public int Trials => trials;

    public bool TimedOut => watch.Elapsed > limit;

    public Difference? Result { get; private set; }

    public (Scenario Scenario, bool Reproduced) Shrink(Scenario scenario)
    {
        // Повтор сотен шагов идёт минутами, а ошибке почти всегда хватает последних. С них и начинается.
        // Общий кэш планов ускоряет поиск, но сам бывает причиной. Если найденное не повторилось без него, поиск идёт заново от полной истории.
        probe = Fails;
        var whole = scenario;
        var reproduced = false;
        foreach (var reuse in new[] { true, false })
        {
            (scenario, reusePlans) = (whole, reuse);
            known.Clear();
            if (whole.Steps.Count() > 40 && !FindPair(ref scenario))
                FindSuffix(ref scenario);
            // Гонка может не повториться с первого раза, поэтому попыток несколько. Они идут с пустым кэшем.
            reusePlans = false;
            for (var attempt = 0; attempt < 3 && !reproduced; attempt++)
            {
                known.Clear();
                reproduced = Fails(scenario);
            }
            if (reproduced || scenario.Hash == whole.Hash)
                break;
        }
        if (!reproduced)
            return (whole, false);

        var original = scenario;
        reusePlans = true;
        scenario = Minimize(scenario);
        // Итог проверяется честно. Если ошибка была в самих планах, сжатие повторяется без них.
        reusePlans = false;
        known.Clear();
        if (!Fails(scenario))
        {
            scenario = Minimize(original);
            Fails(scenario);
        }
        Result = known.GetValueOrDefault(scenario.Hash);
        return Result is null ? (original, true) : (scenario, true);
    }

    private Scenario Minimize(Scenario scenario)
    {
        probe = Fails;

        if (scenario.Steps.Count() > 2 && !FindPair(ref scenario))
            FindSuffix(ref scenario);
        // Без одновременности случай проще: шаги по одному в том порядке, в котором они записаны.
        Accept(ref scenario, scenario with { Rounds = [.. scenario.Steps.Select(s => new[] { s })] }, "шаги по одному");
        for (var before = ""; before != scenario.Hash && !TimedOut;)
        {
            before = scenario.Hash;
            scenario = ShrinkSteps(scenario);
            Guess(ref scenario);
            scenario = ShrinkFiles(scenario);
            scenario = ShrinkCode(scenario);
        }
        return Renumber(scenario);
    }

    /// <summary>
    /// Ошибке кэша обычно хватает двух состояний: одно проверено раньше, второе отвечает неверно. Перебор пар стоит дешевле,
    /// чем сжатие длинной истории, где каждая попытка повторяет десятки шагов.
    /// </summary>
    private bool FindPair(ref Scenario scenario)
    {
        const int Limit = 36;
        var origin = scenario;
        var final = scenario.Final;
        var last = scenario.Last;
        var states = scenario.Steps.Select(s => s.Tree).Distinct().ToDictionary(tree => tree, _ => origin.Start);
        var seen = new List<(int Tree, State State)>();
        foreach (var step in scenario.Steps.SkipLast(1))
            seen.Add((step.Tree, states[step.Tree] = states[step.Tree].With(step.Writes)));
        var built = scenario.Steps.Any(s => s.Build && s.Tree == last.Tree);
        // Сначала последние состояния своего worktree, потом чужие.
        var candidates = Enumerable.Reverse(seen).Where(s => s.State.Hash != final.Hash || built).DistinctBy(s => (s.Tree == last.Tree, s.State.Hash)).OrderBy(s => s.Tree == last.Tree ? 0 : 1).Take(Limit)
            .Select(s => s.Tree == last.Tree
                ? new Scenario(s.State, [[new Step(s.Tree, "прежнее состояние", "", new(StringComparer.Ordinal), Build: built)], [last with { Writes = s.State.Difference(final) }]])
                : new Scenario(origin.Start, [[new Step(s.Tree, "соседний worktree", "", origin.Start.Difference(s.State))], [last with { Writes = origin.Start.Difference(final) }]]));
        foreach (var batch in candidates.Chunk(jobs))
        {
            if (TimedOut)
                return false;
            var results = new bool[batch.Length];
            Arena.OnThreads(batch.Length, i => results[i] = Fails(batch[i]));
            if (Array.IndexOf(results, true) is var found and >= 0)
            {
                return Accept(ref scenario, batch[found], "хватает двух состояний");
            }
        }
        return false;
    }

    /// <summary>
    /// Длинная история: первые шаги каждого worktree сливаются в один, который сразу приводит его в нужное состояние,
    /// а по одному идут только последние. Повтор сотен шагов стоил бы минуты на каждого кандидата.
    /// </summary>
    private void FindSuffix(ref Scenario scenario)
    {
        var origin = scenario;
        for (var kept = 4; kept < origin.Steps.Count() && !TimedOut; kept *= 4)
        {
            var steps = origin.Steps.ToList();
            var rounds = steps.SkipLast(kept).GroupBy(s => s.Tree)
                .Select(own => new[] { new Step(own.Key, "прежнее состояние", $"шагов {own.Count()}", origin.Start.Difference(own.Aggregate(origin.Start, (state, step) => state.With(step.Writes))), Build: own.Any(s => s.Build)) });
            if (Accept(ref scenario, new Scenario(origin.Start, [.. rounds, .. steps.TakeLast(kept).Select(s => new[] { s })]), "хватает последних шагов"))
                return;
        }
    }

    private bool Accept(ref Scenario current, Scenario candidate, string what)
    {
        if (candidate.Hash == current.Hash || !probe(candidate))
            return false;
        current = candidate;
        if (probe == Fails)
            log($"  {watch.Elapsed.TotalSeconds,4:0} с  {what}: шагов {current.Steps.Count()}, файлов {current.Start.Files.Count}, строк {current.Start.Files.Values.Sum(t => t.Count(ch => ch == '\n'))}");
        return true;
    }

    private bool Fails(Scenario scenario) => known.GetOrAdd(scenario.Hash, _ => Try(scenario)) is not null;

    private Difference? Try(Scenario scenario)
    {
        Interlocked.Increment(ref trials);
        try
        {
            Difference? difference;
            if (wanted.Against == Difference.Stock)
            {
                difference = StockBuild.Compare(full.Check(scenario.Final, binary), stock.Check(scenario.Final, binary), scenario.Final);
            }
            else
            {
                // Эталон дешевле запуска с нуля. Если в нём пропала сама искомая ошибка, запускать нечего.
                // Воркер сверяет себя сам, и второй эталон не нужен.
                var expected = settings.SelfCheck ? null : full.Check(scenario.Final, binary);
                if (expected is not null && wanted.Missing.Length > 0 && wanted.Extra.Length == 0 && wanted.Ids.Length > 0 && !wanted.Ids.Any(id => expected.Lines.Any(line => line.Contains(id, StringComparison.Ordinal))))
                    return null;
                Outcome ours = null!;
                using (var arena = new Arena(settings, Path.Combine(directory, "try" + Interlocked.Increment(ref folder)), scenario.Start, binary, scenario.Steps.Select(s => s.Tree), reusePlans ? Path.Combine(directory, "plans") : null))
                {
                    foreach (var round in scenario.Rounds)
                        ours = arena.Run(round)[^1];
                }
                difference = Difference.Between(ours, expected ?? ours with { Problem = null }, settings.Against);
            }
            return difference is not null && wanted.IsSame(difference) ? difference : null;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            log($"  кандидат не выполнен: {e.Message.Split('\n')[0]}");
            return null;
        }
    }

    /// <summary>
    /// ddmin: пробует выбросить куски всё меньшего размера. Несколько кандидатов считаются одновременно,
    /// принимается первый по порядку, поэтому результат не зависит от того, кто закончил раньше.
    /// </summary>
    private Scenario Reduce<T>(Scenario scenario, IReadOnlyList<T> items, Func<Scenario, IReadOnlyList<T>, IReadOnlyList<T>, Scenario> build, string what)
    {
        var origin = scenario;
        var kept = items.ToList();
        for (var size = Math.Max(1, (kept.Count + 1) / 2); size >= 1 && kept.Count > 0; size = size == 1 ? 0 : (size + 1) / 2)
        {
            for (var start = 0; start < kept.Count && !TimedOut;)
            {
                var candidates = new List<(List<T> Kept, Scenario Scenario)>();
                for (var at = start; at < kept.Count && candidates.Count < jobs; at += size)
                {
                    List<T> rest = [.. kept.Take(at), .. kept.Skip(at + size)];
                    candidates.Add((rest, build(origin, rest, items)));
                }
                var results = new bool[candidates.Count];
                Arena.OnThreads(candidates.Count, i => results[i] = probe(candidates[i].Scenario));
                var found = Array.IndexOf(results, true);
                if (found < 0)
                {
                    start += size * candidates.Count;
                    continue;
                }
                kept = candidates[found].Kept;
                Accept(ref scenario, candidates[found].Scenario, what);
                start += size * found;
            }
        }
        return scenario;
    }

    private Scenario ShrinkSteps(Scenario scenario)
    {
        var trees = scenario.Steps.Select(s => s.Tree).Distinct().Where(t => t != scenario.Last.Tree).ToList();
        scenario = Reduce(scenario, trees, (s, kept, all) => WithSteps(s, step => step.Tree == s.Last.Tree || kept.Contains(step.Tree)), "без лишних worktree");

        var steps = scenario.Steps.SkipLast(1).ToList();
        scenario = Reduce(scenario, steps, (s, kept, all) =>
        {
            var set = kept.ToHashSet<object>(ReferenceEqualityComparer.Instance);
            return WithSteps(s, step => ReferenceEquals(step, s.Last) || set.Contains(step));
        }, "без лишних шагов");

        // Шаг, правки которого нужны, может обойтись без собственной проверки: правки переходят к следующему.
        for (var at = 0; at < scenario.Rounds.Count - 1 && !TimedOut;)
        {
            if (scenario.Rounds[at] is not [var step] || scenario.Rounds.Skip(at + 1).FirstOrDefault(r => r is [var next] && next.Tree == step.Tree) is not [var following])
            {
                at++;
                continue;
            }
            var writes = new SortedDictionary<string, string?>(step.Writes, StringComparer.Ordinal);
            foreach (var (path, text) in following.Writes)
                writes[path] = text;
            var merged = scenario with
            {
                Rounds = [.. scenario.Rounds.Select(r => r is [var only] && ReferenceEquals(only, following) ? [following with { Writes = writes, Commit = following.Commit || step.Commit, Build = following.Build }] : r).Where((_, i) => i != at)],
            };
            if (!Accept(ref scenario, merged, "шаги слиты"))
                at++;
        }

        for (var i = 0; i < scenario.Steps.Count(); i++)
        {
            var step = scenario.Steps.ElementAt(i);
            if (step.RestartMs is not null)
                Accept(ref scenario, Map(scenario, s => ReferenceEquals(s, step) ? s with { RestartMs = null } : s), "без перезапуска");
            step = scenario.Steps.ElementAt(i);
            if (step.Commit || step.RaceMs > 0)
                Accept(ref scenario, Map(scenario, s => ReferenceEquals(s, step) ? s with { Commit = false, RaceMs = 0 } : s), "обычная правка");
            step = scenario.Steps.ElementAt(i);
            if (step.Build)
                Accept(ref scenario, Map(scenario, s => ReferenceEquals(s, step) ? s with { Build = false } : s), "без сборки");
        }

        var writesOf = scenario.Steps.SelectMany((step, index) => step.Writes.Keys.Select(path => (index, path))).ToList();
        return Reduce(scenario, writesOf, (s, kept, all) =>
        {
            var set = kept.ToHashSet();
            var index = -1;
            return Map(s, step =>
            {
                index++;
                return step with { Writes = new(step.Writes.Where(w => set.Contains((index, w.Key))).ToDictionary(), StringComparer.Ordinal) };
            });
        }, "без лишних записей");
    }

    private static Scenario Map(Scenario scenario, Func<Step, Step> change) =>
        scenario with { Rounds = [.. scenario.Rounds.Select(r => r.Select(change).ToArray())] };

    private static Scenario WithSteps(Scenario scenario, Func<Step, bool> keep) =>
        scenario with { Rounds = [.. scenario.Rounds.Select(r => r.Where(keep).ToArray()).Where(r => r.Length > 0)] };

    private Scenario ShrinkFiles(Scenario scenario)
    {
        var projects = scenario.Start.Projects.All;
        scenario = Reduce(scenario, projects, (s, kept, all) => WithoutProjects(s, [.. all.Except(kept)]), "без лишних проектов");
        var paths = scenario.Steps.SelectMany(s => s.Writes.Keys).Concat(scenario.Start.Files.Keys).Distinct().Where(p => p != settings.Target && p != "global.json").Order(StringComparer.Ordinal).ToList();
        return Reduce(scenario, paths, (s, kept, all) =>
        {
            var set = all.Except(kept).ToHashSet(StringComparer.Ordinal);
            return Texts(s, (path, text) => set.Contains(path) ? null : text);
        }, "без лишних файлов");
    }

    /// <summary>
    /// Сжимает код по черновой компиляции: сотни кандидатов вместо десятков запусков. Настоящий запуск нужен один,
    /// для итога. Если итог не подтвердился, код сжимается обычным путём.
    /// </summary>
    private void Guess(ref Scenario scenario)
    {
        var initial = scenario;
        var before = Views(scenario).ToArray();
        probe = candidate =>
        {
            var after = Views(candidate).ToArray();
            for (var i = 0; i < after.Length; i++)
            {
                // Новых ошибок нет, а искомые диагностики есть там же, где были.
                if (!after[i].View.Errors.IsSubsetOf(before[i].View.Errors) || wanted.Ids.Any(id => after[i].View.Ids.Contains(id) != before[i].View.Ids.Contains(id)))
                    return false;
                // Шаг, который менял код или сдвигал искомую диагностику, делает это и теперь.
                if (i > 0 && (Changes(after, i) != Changes(before, i) || Moves(after, i) != Moves(before, i)))
                    return false;
            }
            // Черновик не видит кода от генераторов: пока он нужен, генератор остаётся.
            return after[0].View.Errors.Count == 0 || candidate.Start.Projects.All.Where(IsGenerator(candidate)).Count() == initial.Start.Projects.All.Where(IsGenerator(initial)).Count();
        };
        var parallel = jobs;
        jobs = Math.Max(jobs, Environment.ProcessorCount);
        var guess = ShrinkFiles(scenario);
        for (var pass = 0; pass < 2 && !TimedOut; pass++)
            guess = ShrinkFiles(ShrinkCode(guess));
        jobs = parallel;
        probe = Fails;
        log($"  {watch.Elapsed.TotalSeconds,4:0} с  черновая компиляция закончена, кандидатов {sketches}");
        if (!Accept(ref scenario, guess, "по черновой компиляции"))
            log("        черновик не подтвердился, дальше только настоящие запуски");

        bool Changes((Sketch.View View, string Hash)[] views, int i) => views[i].Hash != views[i - 1].Hash;

        bool Moves((Sketch.View View, string Hash)[] views, int i) =>
            !Wanted(views[i].View).SetEquals(Wanted(views[i - 1].View));

        HashSet<string> Wanted(Sketch.View view) => [.. view.Places.Where(place => wanted.Ids.Contains(place.Split(' ')[0]))];

        static Func<string, bool> IsGenerator(Scenario scenario) => project =>
            scenario.Start.Files.Any(f => f.Key.EndsWith(".csproj", StringComparison.Ordinal) && f.Value.Contains("OutputItemType=\"Analyzer\"", StringComparison.Ordinal)
                && f.Value.Contains(Path.GetFileName(project), StringComparison.Ordinal));
    }

    /// <summary>Состояния worktree, в котором нашлось расхождение, после каждого его шага.</summary>
    private IEnumerable<(Sketch.View View, string Hash)> Views(Scenario scenario)
    {
        Interlocked.Increment(ref sketches);
        var state = scenario.Start;
        yield return (sketch.Of(state), state.Hash);
        foreach (var step in scenario.Steps.Where(s => s.Tree == scenario.Last.Tree))
            {
            state = state.With(step.Writes);
            yield return (sketch.Of(state), state.Hash);
        }
    }

    private static bool IsMember(SyntaxNode node) =>
        node is MemberDeclarationSyntax and not (BaseNamespaceDeclarationSyntax or GlobalStatementSyntax or EnumMemberDeclarationSyntax);

    private static Scenario Without(Scenario scenario, HashSet<string> removed, Func<SyntaxNode, bool> matches, string replacement) =>
        Texts(scenario, (path, text) => !State.IsSource(path) ? text
            : Cut(text, [.. Nodes(path, text, matches).Where(n => removed.Contains(n.Key)).Select(n => replacement.Length > 0 ? (n.Node.SpanStart, n.Node.Span.End) : (n.Node.FullSpan.Start, n.Node.FullSpan.End))], replacement));

    private static IEnumerable<(string Path, string Text)> AllTexts(Scenario scenario) =>
        scenario.Start.Files.Select(f => (f.Key, f.Value)).Concat(scenario.Steps.SelectMany(s => s.Writes).Where(w => w.Value is not null).Select(w => (w.Key, w.Value!))).Where(f => State.IsSource(f.Key)).Distinct();

    /// <summary>Меняет все версии файлов сразу: и начальные, и записанные шагами. null убирает файл из истории.</summary>
    private static Scenario Texts(Scenario scenario, Func<string, string, string?> change)
    {
        var start = new State(scenario.Start.Files.Select(f => KeyValuePair.Create(f.Key, change(f.Key, f.Value))).Where(f => f.Value is not null)
            .ToImmutableSortedDictionary(f => f.Key, f => f.Value!, StringComparer.Ordinal));
        return Map(scenario, step => step with
        {
            Writes = new(step.Writes.Select(w => (w.Key, Old: w.Value, New: w.Value is null ? null : change(w.Key, w.Value)))
                .Where(w => (w.Old is null) == (w.New is null)).ToDictionary(w => w.Key, w => w.New), StringComparer.Ordinal),
        }) with { Start = start };
    }

    private static Scenario WithoutProjects(Scenario scenario, string[] removed) => Texts(scenario, (path, text) =>
    {
        if (removed.Any(project => path.StartsWith(Projects.Folder(project), StringComparison.Ordinal)))
            return null;
        var extension = Path.GetExtension(path);
        if (extension is not (".csproj" or ".slnx" or ".sln"))
            return text;
        foreach (var name in removed.Select(project => Regex.Escape(Path.GetFileName(project))))
        {
            text = extension == ".sln"
                ? Regex.Replace(text, $@"^Project\([^\n]*{name}""[^\n]*\n(?:[^\n]*\n)*?EndProject\r?\n", "", RegexOptions.Multiline)
                : Regex.Replace(text, $"""\s*<(ProjectReference|Project)\s[^>]*[/\\"]{name}"[^>]*/>""", "");
        }
        return text;
    });

    private Scenario ShrinkCode(Scenario scenario)
    {
        scenario = ShrinkNodes(scenario, IsMember, "без лишних членов");
        scenario = ShrinkNodes(scenario, node => node is UsingDirectiveSyntax or AttributeListSyntax or GlobalStatementSyntax || node is StatementSyntax and not BlockSyntax && node.Parent is BlockSyntax, "без лишних строк");
        // Значение, от которого ничего не зависит, заменяется пустым: с ним уходит и всё, что в нём упомянуто.
        return ShrinkNodes(scenario, node => node is ExpressionSyntax and not LiteralExpressionSyntax && node.ToString() != "default!"
            && node.Parent is ReturnStatementSyntax or ArrowExpressionClauseSyntax or EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax }, "без лишних выражений", "default!");
    }

    private Scenario ShrinkNodes(Scenario scenario, Func<SyntaxNode, bool> matches, string what, string replacement = "")
    {
        var keys = AllTexts(scenario).SelectMany(f => Nodes(f.Path, f.Text, matches)).Select(n => n.Key).Distinct().ToList();
        return Reduce(scenario, keys, (s, kept, all) => Without(s, all.Except(kept).ToHashSet(StringComparer.Ordinal), matches, replacement), what);
    }

    /// <summary>Один и тот же член в разных версиях файла получает один ключ, даже если его тело изменилось.</summary>
    private static IEnumerable<(string Key, SyntaxNode Node)> Nodes(string path, string text, Func<SyntaxNode, bool> matches)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in EditContext.Parse(text).DescendantNodes().Where(n => n.Span.Length > 0 && matches(n)))
        {
            var place = string.Join('.', node.Ancestors().OfType<MemberDeclarationSyntax>().Select(Edits.NameOf).Reverse());
            var name = node is MemberDeclarationSyntax and not GlobalStatementSyntax
                ? $"{node.Kind()} {Edits.IdentifierOf(node).ValueText} {node.ChildNodes().OfType<ParameterListSyntax>().FirstOrDefault()}" : node.ToString();
            var key = $"{path}|{place}|{name}";
            seen[key] = seen.GetValueOrDefault(key) + 1;
            yield return ($"{key}|{seen[key]}", node);
        }
    }

    private static string Cut(string text, List<(int Start, int End)> spans, string replacement)
    {
        var result = new System.Text.StringBuilder();
        var position = 0;
        foreach (var (start, end) in spans.Order())
        {
            // Вложенный кусок уже ушёл вместе с внешним.
            if (start < position)
                continue;
            result.Append(text, position, start - position).Append(replacement);
            position = end;
        }
        return result.Append(text, position, text.Length - position).ToString();
    }

    private static Scenario Renumber(Scenario scenario)
    {
        var trees = scenario.Steps.Select(s => s.Tree).Distinct().ToList();
        return Map(scenario, step => step with { Tree = trees.IndexOf(step.Tree) });
    }
}
