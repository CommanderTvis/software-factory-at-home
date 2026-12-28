namespace Micro;

internal static class Memory
{
    public static readonly Bench[] All =
    [
        new("gc", "small_objects", () => () => Small(2000)),
        new("gc", "binary_trees", () => () => Tree.Make(11).Count()),
        new("gc", "arrays", () => () => Arrays(500)),
        new("gc", "closures", () => () => Closures(1000)),
        new("gc", "boxing", () => () => Boxing(1000)),
        new("gc", "survivors", () => { var kept = new Node?[20000]; return () => Survivors(kept); }),
        new("gc", "object_graph_write", () => { var nodes = Enumerable.Range(0, 1000).Select(i => new Node(i, null)).ToArray(); return () => Links(nodes); }),
    ];

    private sealed class Node(int value, Node? next)
    {
        public int Value = value;
        public Node? Next = next;
    }

    private sealed class Tree(Tree? left, Tree? right)
    {
        public static Tree Make(int depth) => depth == 0 ? new Tree(null, null) : new Tree(Make(depth - 1), Make(depth - 1));

        public long Count() => left is null ? 1 : 1 + left.Count() + right!.Count();
    }

    private static long Small(int count)
    {
        Node? head = null;
        long sum = 0;
        for (var i = 0; i < count; i++)
        {
            head = new Node(i, i % 100 == 0 ? null : head);
            sum += head.Next?.Value ?? 1;
        }
        return sum;
    }

    private static long Arrays(int count)
    {
        long sum = 0;
        for (var i = 1; i <= count; i++)
        {
            var bytes = new byte[i];
            var names = new string?[i % 32];
            bytes[^1] = (byte)i;
            sum += bytes[i - 1] + names.Length;
        }
        return sum;
    }

    private static long Closures(int count)
    {
        long sum = 0;
        for (var i = 0; i < count; i++)
        {
            var captured = i;
            Func<int, int> add = x => x + captured;
            sum += add(1);
        }
        return sum;
    }

    private static long Boxing(int count)
    {
        var items = new object[count];
        for (var i = 0; i < count; i++)
            items[i] = i % 2 == 0 ? i : (object)(long)i;
        long sum = 0;
        foreach (var item in items)
            sum += item is int number ? number : (long)item;
        return sum;
    }

    private static long Survivors(Node?[] kept)
    {
        for (var i = 0; i < 4000; i++)
            kept[i * 7919L % kept.Length] = new Node(i, new Node(1, null));
        long sum = 0;
        for (var i = 0; i < 4000; i++)
            sum += kept[i * 7919L % kept.Length]!.Value;
        return sum;
    }

    /// <summary>Барьеры записи в старые объекты.</summary>
    private static long Links(Node[] nodes)
    {
        for (var i = 1; i < nodes.Length; i++)
            nodes[i].Next = nodes[i * 7 % nodes.Length];
        long sum = 0;
        foreach (var node in nodes)
            sum += node.Next?.Value ?? 0;
        return sum;
    }
}
