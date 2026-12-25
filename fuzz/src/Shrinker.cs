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

    public string Hash => State.Digest([Start.Hash, .. Rounds.SelectMany(r => r.Select(s => $"{s.Tree} {s.Commit} {s.RaceMs} {s.Build} {string.Join('\0', s.Writes.Select(w => w.Key + "\0" + (w.Value ?? "\0")))}").Append("|"))]);
}

/// <summary>
/// Уменьшает последовательность: сначала шаги, потом проекты, файлы, члены и операторы. Каждый кандидат выполняется
/// с нуля, с новым демоном и пустым кэшем, и принимается, только если расхождение осталось того же вида.
/// </summary>
internal sealed class Shrinker(Settings settings, IReadOnlyDictionary<string, byte[]> binary, Difference wanted, string directory, Oracle full, StockBuild stock, TimeSpan limit, int jobs, Action<string> log)
{
    private readonly ConcurrentDictionary<string, Difference?> known = [];
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private int trials, folder;
    private readonly Sketch sketch = new(settings.Sdk);
    private bool reusePlans = true;
    private Func<Scenario, bool> probe = null!;

    public int Trials => trials;

    public bool TimedOut => watch.Elapsed > limit;

    public Difference? Result { get; private set; }

    public (Scenario Scenario, bool Reproduced) Shrink(Scenario scenario)
    {
        // Гонка может не повториться с первого раза, поэтому попыток несколько. Они идут с пустым кэшем.
        reusePlans = false;
        var reproduced = false;
        for (var attempt = 0; attempt < 3 && !reproduced; attempt++)
        {
            known.Clear();
            reproduced = Fails(scenario);
        }
        if (!reproduced)
            return (scenario, false);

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
                var expected = full.Check(scenario.Final, binary);
                if (wanted.Missing.Length > 0 && wanted.Extra.Length == 0 && wanted.Ids.Length > 0 && !wanted.Ids.Any(id => expected.Lines.Any(line => line.Contains(id, StringComparison.Ordinal))))
                    return null;
                Outcome ours = null!;
                using (var arena = new Arena(settings, Path.Combine(directory, "try" + Interlocked.Increment(ref folder)), scenario.Start, binary, scenario.Steps.Select(s => s.Tree), reusePlans ? Path.Combine(directory, "plans") : null))
                {
                    foreach (var round in scenario.Rounds)
                        ours = arena.Run(round)[^1];
                }
                difference = Difference.Between(ours, expected, Difference.FullCheck);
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
        var wantedViews = Views(scenario).ToArray();
        probe = candidate =>
        {
            var views = Views(candidate).ToArray();
            // Каждое состояние по-прежнему без новых ошибок, а искомые диагностики есть там же, где были.
            for (var i = 0; i < views.Length; i++)
            {
                if (!views[i].Errors.IsSubsetOf(wantedViews[i].Errors) || wanted.Ids.Any(id => views[i].Ids.Contains(id) != wantedViews[i].Ids.Contains(id)))
                    return false;
            }
            // Черновик не видит кода от генераторов: пока он нужен, генератор остаётся.
            return views[0].Errors.Count == 0 || candidate.Start.Projects.All.Where(IsGenerator(candidate)).Count() == initial.Start.Projects.All.Where(IsGenerator(initial)).Count();
        };
        var guess = scenario;
        for (var before = ""; before != guess.Hash && !TimedOut;)
        {
            before = guess.Hash;
            guess = ShrinkFiles(ShrinkCode(guess));
        }
        probe = Fails;
        Accept(ref scenario, guess, "по черновой компиляции");

        static Func<string, bool> IsGenerator(Scenario scenario) => project =>
            scenario.Start.Files.Any(f => f.Key.EndsWith(".csproj", StringComparison.Ordinal) && f.Value.Contains("OutputItemType=\"Analyzer\"", StringComparison.Ordinal)
                && f.Value.Contains(Path.GetFileName(project), StringComparison.Ordinal));
    }

    /// <summary>Состояния worktree, в котором нашлось расхождение, после каждого его шага.</summary>
    private IEnumerable<Sketch.View> Views(Scenario scenario)
    {
        var state = scenario.Start;
        yield return sketch.Of(state);
        foreach (var step in scenario.Steps.Where(s => s.Tree == scenario.Last.Tree))
            yield return sketch.Of(state = state.With(step.Writes));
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
