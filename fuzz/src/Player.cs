namespace Sfah.Fuzz;

/// <summary>
/// Придумывает правки для одного worktree. Без присмотра случайные правки быстро ломают код навсегда, а в сломанном
/// коде ошибки разбора скрывают всё остальное. Поэтому worktree знает ответ эталона и через несколько красных шагов чинится.
/// </summary>
/// <param name="builds">Доля шагов, на которых решение собирают командой dotnet build.</param>
internal sealed class Player(int tree, Random random, State start, double builds)
{
    private readonly List<State> history = [start];
    /// <summary>Правки, после которых sfah заново спрашивает MSBuild об аргументах компиляции.</summary>
    private static readonly Edit[] Structural = [.. Edits.All.Where(e => e.Name is "файл: добавить" or "файл: удалить" or "файл: переместить" or "partial" or "проект")];

    private bool built;
    private string[] noisy = [];
    private int lastGreen;
    private int patience = 1;

    public State State => history[^1];

    public void Learn(Outcome expected)
    {
        noisy = [.. expected.Lines.Where(line => line.StartsWith(Outcome.Root + "/", StringComparison.Ordinal) && line.Contains(".cs(", StringComparison.Ordinal))
            .Select(line => line[(Outcome.Root.Length + 1)..(line.IndexOf(".cs(", StringComparison.Ordinal) + 3)]).Distinct()];
        if (!expected.Green)
        {
            patience--;
            return;
        }
        lastGreen = history.Count - 1;
        patience = random.Next(4);
    }

    public Step Next(IReadOnlyList<State> others, SortedDictionary<string, State> branches, bool build = false)
    {
        if (random.NextDouble() < builds || build)
        {
            history.Add(State);
            built = true;
            return new Step(tree, "сборка", "dotnet build", new(StringComparer.Ordinal), Build: true);
        }
        var (next, kind, note, commit) = Choose(others, branches);
        var step = new Step(tree, kind, note, State.Difference(next), commit, random.NextDouble() < 0.08 ? random.Next(5, 400) : 0);
        history.Add(next);
        return step;
    }

    private (State Next, string Kind, string Note, bool Commit) Choose(IReadOnlyList<State> others, SortedDictionary<string, State> branches)
    {
        var broken = lastGreen < history.Count - 1 && patience < 0;
        if (broken && random.NextDouble() < 0.8)
        {
            // Либо всё сразу, либо по одному шагу назад.
            return random.NextDouble() < 0.7
                ? (history[lastGreen], "починка", $"возврат на {history.Count - 1 - lastGreen} шагов", false)
                : (history[^2], "починка", "отменён последний шаг", false);
        }
        var choice = random.NextDouble();
        if (choice < 0.05 && history.Count > 2)
        {
            var back = random.Next(1, Math.Min(history.Count, 12));
            return (history[^(back + 1)], "откат", $"на {back} шагов назад", false);
        }
        if (choice < 0.09)
        {
            // Ветки общие: на ветку, начатую в одном worktree, переходит другой.
            branches["b" + random.Next(4)] = State;
            var name = branches.Keys.ElementAt(random.Next(branches.Count));
            return (branches[name], "ветка", $"переход на {name}", true);
        }
        if (choice < 0.11)
            return (State, "без изменений", "повторная проверка", false);

        // Собрали, добавили файл, проверили — обычный ход работы. MSBuild при этом видит готовые сборки.
        var edits = built && random.NextDouble() < 0.6 ? Structural : Edits.All;
        built = false;
        var total = edits.Sum(e => e.Weight);
        while (true)
        {
            var at = random.Next(total);
            var edit = edits.First(e => (at -= e.Weight) < 0);
            var context = new EditContext(random, State, others, noisy);
            if (edit.Apply(context) && context.State.Hash != State.Hash)
                return (context.State, edit.Name, context.Note, false);
        }
    }
}
