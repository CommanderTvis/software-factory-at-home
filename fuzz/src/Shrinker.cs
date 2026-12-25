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

    public string Hash => State.Digest([Start.Hash, .. Rounds.SelectMany(r => r.Select(s => $"{s.Tree} {s.Commit} {s.RaceMs} {string.Join('\0', s.Writes.Select(w => w.Key + "\0" + (w.Value ?? "\0")))}").Append("|"))]);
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

    public int Trials => trials;

    public bool TimedOut => watch.Elapsed > limit;

    public Difference? Result { get; private set; }

    public (Scenario Scenario, bool Reproduced) Shrink(Scenario scenario)
    {
        // Гонка может не повториться с первого раза, поэтому попыток несколько.
        var reproduced = false;
        for (var attempt = 0; attempt < 3 && !reproduced; attempt++)
        {
            known.Clear();
            reproduced = Fails(scenario);
        }
        if (!reproduced)
            return (scenario, false);

        // Без одновременности случай проще: шаги по одному в том порядке, в котором они записаны.
        Accept(ref scenario, scenario with { Rounds = [.. scenario.Steps.Select(s => new[] { s })] }, "шаги по одному");
        for (var before = ""; before != scenario.Hash && !TimedOut;)
        {
            before = scenario.Hash;
            scenario = ShrinkSteps(scenario);
            scenario = ShrinkFiles(scenario);
            scenario = ShrinkCode(scenario);
        }
        scenario = Renumber(scenario);
        Fails(scenario);
        if (known.GetValueOrDefault(scenario.Hash) is { } result)
            Result = result;
        return (scenario, true);
    }

    private bool Accept(ref Scenario current, Scenario candidate, string what)
    {
        if (candidate.Hash == current.Hash || !Fails(candidate))
            return false;
        current = candidate;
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
                Outcome ours = null!;
                using (var arena = new Arena(settings, Path.Combine(directory, "try" + Interlocked.Increment(ref folder)), scenario.Start, binary, scenario.Steps.Select(s => s.Tree)))
                {
                    foreach (var round in scenario.Rounds)
                        ours = arena.Run(round)[^1];
                }
                difference = Difference.Between(ours, full.Check(scenario.Final, binary), Difference.FullCheck);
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
        for (var size = Math.Max(1, kept.Count); size >= 1 && kept.Count > 0; size = size == 1 ? 0 : (size + 1) / 2)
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
                Arena.OnThreads(candidates.Count, i => results[i] = Fails(candidates[i].Scenario));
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
                Rounds = [.. scenario.Rounds.Select(r => r is [var only] && ReferenceEquals(only, following) ? [following with { Writes = writes }] : r).Where((_, i) => i != at)],
            };
            if (!Accept(ref scenario, merged, "шаги слиты"))
                at++;
        }

        foreach (var step in scenario.Steps.Where(s => s.Commit || s.RaceMs > 0).ToList())
            Accept(ref scenario, Map(scenario, s => ReferenceEquals(s, step) ? s with { Commit = false, RaceMs = 0 } : s), "обычная правка");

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
        scenario = ShrinkNodes(scenario, node => node is MemberDeclarationSyntax and not (BaseNamespaceDeclarationSyntax or GlobalStatementSyntax or EnumMemberDeclarationSyntax), "без лишних членов");
        return ShrinkNodes(scenario, node => node is UsingDirectiveSyntax or AttributeListSyntax or GlobalStatementSyntax || node is StatementSyntax and not BlockSyntax && node.Parent is BlockSyntax, "без лишних строк");
    }

    private Scenario ShrinkNodes(Scenario scenario, Func<SyntaxNode, bool> matches, string what)
    {
        var keys = AllTexts(scenario).SelectMany(f => Nodes(f.Path, f.Text, matches)).Select(n => n.Key).Distinct().ToList();
        return Reduce(scenario, keys, (s, kept, all) =>
        {
            var removed = all.Except(kept).ToHashSet(StringComparer.Ordinal);
            return Texts(s, (path, text) =>
            {
                return !State.IsSource(path) ? text : Cut(text, [.. Nodes(path, text, matches).Where(n => removed.Contains(n.Key)).Select(n => (n.Node.FullSpan.Start, n.Node.FullSpan.End))]);
            });
        }, what);

        static IEnumerable<(string Path, string Text)> AllTexts(Scenario scenario) =>
            scenario.Start.Files.Select(f => (f.Key, f.Value)).Concat(scenario.Steps.SelectMany(s => s.Writes).Where(w => w.Value is not null).Select(w => (w.Key, w.Value!))).Where(f => State.IsSource(f.Key)).Distinct();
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

    private static string Cut(string text, List<(int Start, int End)> spans)
    {
        var result = new System.Text.StringBuilder();
        var position = 0;
        foreach (var (start, end) in spans.Order())
        {
            if (start > position)
                result.Append(text, position, start - position);
            position = Math.Max(position, end);
        }
        return result.Append(text, position, text.Length - position).ToString();
    }

    private static Scenario Renumber(Scenario scenario)
    {
        var trees = scenario.Steps.Select(s => s.Tree).Distinct().ToList();
        return Map(scenario, step => step with { Tree = trees.IndexOf(step.Tree) });
    }
}
