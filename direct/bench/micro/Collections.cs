namespace Micro;

internal static class Collections
{
    public static readonly Bench[] All =
    [
        new("collections", "list_add", () => () => ListAdd(2000)),
        new("collections", "list_foreach", () => { var list = Lcg.Ints(4000, 1000).ToList(); return () => ListForeach(list); }),
        new("collections", "list_index", () => { var list = Lcg.Ints(4000, 1000).ToList(); return () => ListIndex(list); }),
        new("collections", "list_insert_remove", () => () => ListInsertRemove(300)),
        new("collections", "dict_int_get", () =>
        {
            var keys = Lcg.Ints(1000, 1 << 20);
            var map = new Dictionary<int, int>();
            foreach (var key in keys)
                map[key] = key ^ 5;
            return () => DictGet(map, keys);
        }),
        new("collections", "dict_int_add", () => { var keys = Lcg.Ints(1000, 1 << 20); return () => DictAdd(keys); }),
        new("collections", "dict_string", () =>
        {
            var words = Lcg.Words(1000);
            var copies = words.Select(w => new string(w.AsSpan())).ToArray();
            var map = new Dictionary<string, int>();
            foreach (var word in words)
                map[word] = word.Length;
            return () => DictString(map, copies);
        }),
        new("collections", "dict_struct", () => { var keys = Lcg.Ints(1000, 100); return () => DictStruct(keys); }),
        new("collections", "hashset", () => { var a = Lcg.Ints(1000, 3000); var b = Lcg.Ints(1000, 3000, 7); return () => HashSets(a, b); }),
        new("collections", "sorted_dictionary", () => { var keys = Lcg.Ints(500, 5000); return () => Sorted(keys); }),
        new("collections", "priority_queue", () => { var keys = Lcg.Ints(1000, 100000); return () => Priority(keys); }),
        new("collections", "queue_stack", () => () => QueueStack(2000)),
        new("collections", "sort_int", () => { var data = Lcg.Ints(2000, 1 << 24); var copy = new int[data.Length]; return () => SortInt(data, copy); }),
        new("collections", "sort_comparison", () => { var data = Lcg.Ints(1000, 1 << 24); var copy = new int[data.Length]; return () => SortComparison(data, copy); }),
        new("collections", "sort_string", () => { var data = Lcg.Words(500); var copy = new string[data.Length]; return () => SortString(data, copy); }),
        new("collections", "sort_struct_icomparable", () =>
        {
            var data = Lcg.Ints(1000, 1 << 10).Select((v, i) => new Item(v, i)).ToArray();
            var copy = new Item[data.Length];
            return () => SortStruct(data, copy);
        }),
        new("collections", "binary_search", () => { var data = Lcg.Ints(4096, 1 << 24); Array.Sort(data); var keys = Lcg.Ints(1000, 1 << 24, 3); return () => Search(data, keys); }),
    ];

    private readonly record struct Point(int X, int Y);

    private readonly struct Item(int key, int order) : IComparable<Item>
    {
        public readonly int Key = key, Order = order;

        public int CompareTo(Item other) => Key != other.Key ? Key.CompareTo(other.Key) : Order.CompareTo(other.Order);
    }

    private static long ListAdd(int count)
    {
        var list = new List<int>();
        for (var i = 0; i < count; i++)
            list.Add(i * 3);
        return list.Count + list[count / 2];
    }

    private static long ListForeach(List<int> list)
    {
        long sum = 0;
        foreach (var value in list)
            sum += value;
        return sum;
    }

    private static long ListIndex(List<int> list)
    {
        long sum = 0;
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] > 500)
                sum += list[i];
            else
                list[i] = list[i];
        }
        return sum;
    }

    private static long ListInsertRemove(int count)
    {
        var list = new List<string>();
        for (var i = 0; i < count; i++)
            list.Insert(i / 2, "x");
        for (var i = 0; i < count - 10; i++)
            list.RemoveAt(list.Count / 3);
        return list.Count;
    }

    private static long DictGet(Dictionary<int, int> map, int[] keys)
    {
        long sum = 0;
        foreach (var key in keys)
        {
            if (map.TryGetValue(key, out var value))
                sum += value;
            if (map.ContainsKey(key + 1))
                sum++;
        }
        return sum;
    }

    private static long DictAdd(int[] keys)
    {
        var map = new Dictionary<int, int>();
        foreach (var key in keys)
            map[key] = key;
        foreach (var key in keys)
            map[key] += 1;
        long sum = 0;
        foreach (var (key, value) in map)
            sum += value - key;
        return sum;
    }

    private static long DictString(Dictionary<string, int> map, string[] keys)
    {
        long sum = 0;
        foreach (var key in keys)
            sum += map[key];
        return sum;
    }

    private static long DictStruct(int[] keys)
    {
        var map = new Dictionary<Point, int>();
        for (var i = 1; i < keys.Length; i++)
        {
            var point = new Point(keys[i - 1], keys[i]);
            map.TryGetValue(point, out var old);
            map[point] = old + i;
        }
        long sum = map.Count;
        for (var i = 1; i < keys.Length; i++)
            sum += map[new Point(keys[i - 1], keys[i])];
        return sum;
    }

    private static long HashSets(int[] a, int[] b)
    {
        var set = new HashSet<int>(a);
        var other = new HashSet<int>(b);
        long sum = set.Count;
        set.IntersectWith(other);
        sum = sum * 1000 + set.Count;
        set.UnionWith(other);
        foreach (var value in b)
        {
            if (set.Remove(value))
                sum += value;
        }
        return sum;
    }

    private static long Sorted(int[] keys)
    {
        var map = new SortedDictionary<int, int>();
        foreach (var key in keys)
            map[key] = key / 2;
        long sum = 0;
        foreach (var pair in map)
            sum = sum * 3 + pair.Value;
        return sum;
    }

    private static long Priority(int[] keys)
    {
        var queue = new PriorityQueue<int, int>();
        foreach (var key in keys)
            queue.Enqueue(key, key);
        long sum = 0;
        while (queue.TryDequeue(out var key, out _))
            sum = sum * 3 + key;
        return sum;
    }

    private static long QueueStack(int count)
    {
        var queue = new Queue<long>();
        var stack = new Stack<long>();
        for (var i = 0; i < count; i++)
        {
            queue.Enqueue(i);
            if ((i & 3) == 3)
                stack.Push(queue.Dequeue());
        }
        long sum = 0;
        while (queue.Count > 0)
            sum = sum * 3 + queue.Dequeue();
        while (stack.Count > 0)
            sum = sum * 5 + stack.Pop();
        return sum;
    }

    private static long SortInt(int[] data, int[] copy)
    {
        data.CopyTo(copy, 0);
        Array.Sort(copy);
        return copy[0] + copy[copy.Length / 2] * 3L;
    }

    private static long SortComparison(int[] data, int[] copy)
    {
        data.CopyTo(copy, 0);
        Array.Sort(copy, static (a, b) => b.CompareTo(a));
        return copy[0] + copy[copy.Length / 2] * 3L;
    }

    private static long SortString(string[] data, string[] copy)
    {
        data.CopyTo(copy, 0);
        Array.Sort(copy, StringComparer.Ordinal);
        return copy[0].Length + copy[copy.Length / 2][0] * 100L;
    }

    private static long SortStruct(Item[] data, Item[] copy)
    {
        data.CopyTo(copy, 0);
        Array.Sort(copy);
        return copy[0].Order + copy[copy.Length / 2].Order * 1000L;
    }

    private static long Search(int[] data, int[] keys)
    {
        long sum = 0;
        foreach (var key in keys)
            sum += Array.BinarySearch(data, key);
        return sum;
    }
}
