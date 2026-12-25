using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace Sfah.Reuse.Meter;

/// <summary>
/// Время жизни. Корень не держит worktree, даже пока тот жив и проверяется. Worktree держит корень, но после его смерти
/// корень свободен.
/// </summary>
internal static class Life
{
    public static int Run(Corpus corpus, string? dump)
    {
        var first = RootHoldsNothing(corpus);
        var second = WorktreeFreesRoot(corpus, dump);
        return first && second ? 0 : 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool RootHoldsNothing(Corpus corpus)
    {
        var (root, dead) = Check(corpus);
        Collect();
        var held = dead.Where(pair => pair.Value.Any(r => r.TryGetTarget(out _))).Select(pair => pair.Key).ToList();
        Console.WriteLine(held.Count == 0 ? $"корень жив, умерших worktree {dead.Count}, ни один не удержан" : $"корень держит: {string.Join(", ", held)}");
        GC.KeepAlive(root);
        return held.Count == 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool WorktreeFreesRoot(Corpus corpus, string? dump)
    {
        // Ссылка лежит в массиве: временные переменные неоптимизированного метода живут до его конца.
        var worktree = new ProjectCheck?[1];
        var weak = KeepWorktree(corpus, worktree);
        Collect();
        var holds = IsAlive(weak);
        Console.WriteLine(holds ? "живой worktree держит корень" : "живой worktree потерял корень");
        worktree[0] = null;
        Collect();
        var free = !IsAlive(weak);
        Console.WriteLine(free ? "после смерти worktree корень свободен" : "корень удержан после смерти worktree");
        if (!free && dump is not null)
        {
            Heap.Dump(dump);
            Heap.Explain(dump, "Microsoft.CodeAnalysis.CSharp.CSharpCompilation");
        }
        GC.KeepAlive(worktree);
        return holds && free;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAlive(WeakReference<object> weak) => weak.TryGetTarget(out _);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (RootCheck Root, Dictionary<string, WeakReference<object>[]> Dead) Check(Corpus corpus)
    {
        var root = RootCheck.Run(corpus.Compile());
        var dead = new Dictionary<string, WeakReference<object>[]>();
        foreach (var row in Rows.All)
        {
            var check = Rows.Reuse(row, corpus, root);
            check.EmitReference();
            // Если отличия ничего не меняют, worktree пользуется компиляцией самого корня.
            dead[row] = check.Compilation == root.Compilation ? [new(check)] : [new(check), new(check.Compilation), new(check.Compilation.Assembly)];
        }
        return (root, dead);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<object> KeepWorktree(Corpus corpus, ProjectCheck?[] worktree)
    {
        var root = RootCheck.Run(corpus.Compile());
        worktree[0] = Rows.Reuse("api", corpus, root);
        return new WeakReference<object>(root.Compilation);
    }

    private static void Collect()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }
    }
}
