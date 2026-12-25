using Microsoft.Diagnostics.Runtime;

namespace MemProfile;

/// <summary>Достижимая часть управляемой кучи из дампа: объекты, ссылки и дерево доминаторов.</summary>
internal sealed class HeapGraph : IDisposable
{
    private readonly DataTarget _target;

    public ClrHeap Heap { get; }
    public string[] TypeNames { get; }

    // Объекты пронумерованы в порядке обхода в глубину от корней. Номер 0 — общий корень.
    public ulong[] Address = [];
    public int[] Size = [];
    public int[] Type = [];
    public int[] Dominator = [];
    public long[] Retained = [];
    public long TotalBytes;
    public Dictionary<ulong, int> Index = [];

    public HeapGraph(string dump, bool dominators = true)
    {
        _target = DataTarget.LoadDump(dump);
        Heap = _target.ClrVersions.Single().CreateRuntime().Heap;

        var types = new Dictionary<ulong, int>();
        var names = new List<string> { "(корень)" };
        var addresses = new List<ulong> { 0 };
        var sizes = new List<int> { 0 };
        var kinds = new List<int> { 0 };
        var parent = new List<int> { -1 };
        var edgeFrom = new List<int>();
        var edgeTo = new List<int>();

        int Visit(ClrObject o, int from)
        {
            var type = o.Type!;
            if (!types.TryGetValue(type.MethodTable, out var kind))
            {
                types[type.MethodTable] = kind = names.Count;
                names.Add(type.Name ?? "?");
            }
            var id = addresses.Count;
            Index[o.Address] = id;
            addresses.Add(o.Address);
            sizes.Add((int)o.Size);
            kinds.Add(kind);
            parent.Add(from);
            return id;
        }

        // Обход в глубину с явным стеком: порядок номеров нужен алгоритму доминаторов.
        var stack = new Stack<(int Id, IEnumerator<ulong> Next)>();
        void Walk(ulong root)
        {
            Follow(0, root);
            while (stack.Count > 0)
            {
                var (id, next) = stack.Peek();
                if (!next.MoveNext())
                {
                    next.Dispose();
                    stack.Pop();
                    continue;
                }
                Follow(id, next.Current);
            }
        }
        void Follow(int from, ulong address)
        {
            if (address == 0)
                return;
            if (!Index.TryGetValue(address, out var id))
            {
                var o = Heap.GetObject(address);
                if (!o.IsValid)
                    return;
                id = Visit(o, from);
                stack.Push((id, ((IEnumerable<ulong>)[.. o.EnumerateReferenceAddresses(carefully: false, considerDependantHandles: true)]).GetEnumerator()));
            }
            edgeFrom.Add(from);
            edgeTo.Add(id);
        }
        // Слабые ссылки сюда не входят.
        foreach (var root in Heap.EnumerateRoots())
            Walk(root.Object.Address);

        Address = [.. addresses];
        Size = [.. sizes];
        Type = [.. kinds];
        TypeNames = [.. names];
        TotalBytes = Size.Sum(s => (long)s);
        if (dominators)
            BuildDominators([.. parent], edgeFrom, edgeTo);
    }

    public string NameOf(int id) => TypeNames[Type[id]];

    public ClrObject ObjectOf(int id) => Heap.GetObject(Address[id]);

    /// <summary>Алгоритм SEMI-NCA: номера уже в порядке обхода в глубину.</summary>
    private void BuildDominators(int[] parent, List<int> from, List<int> to)
    {
        var count = Address.Length;
        var start = new int[count + 1];
        foreach (var t in to)
            start[t + 1]++;
        for (var i = 0; i < count; i++)
            start[i + 1] += start[i];
        var fill = (int[])start.Clone();
        var predecessors = new int[to.Count];
        for (var i = 0; i < to.Count; i++)
            predecessors[fill[to[i]]++] = from[i];

        var semi = new int[count];
        var label = new int[count];
        var ancestor = new int[count];
        for (var i = 0; i < count; i++)
        {
            semi[i] = label[i] = i;
            ancestor[i] = -1;
        }
        var path = new Stack<int>();
        int Eval(int v)
        {
            if (ancestor[v] < 0)
                return v;
            for (var a = v; ancestor[ancestor[a]] >= 0; a = ancestor[a])
                path.Push(a);
            while (path.TryPop(out var a))
            {
                var up = ancestor[a];
                if (semi[label[up]] < semi[label[a]])
                    label[a] = label[up];
                ancestor[a] = ancestor[up];
            }
            return label[v];
        }
        for (var w = count - 1; w > 0; w--)
        {
            semi[w] = parent[w];
            for (var i = start[w]; i < start[w + 1]; i++)
            {
                var candidate = semi[Eval(predecessors[i])];
                if (candidate < semi[w])
                    semi[w] = candidate;
            }
            ancestor[w] = parent[w];
        }

        Dominator = parent;
        for (var w = 1; w < count; w++)
        {
            while (Dominator[w] > semi[w])
                Dominator[w] = Dominator[Dominator[w]];
        }
        Retained = new long[count];
        for (var w = count - 1; w > 0; w--)
        {
            Retained[w] += Size[w];
            Retained[Dominator[w]] += Retained[w];
        }
    }

    public void Dispose() => _target.Dispose();
}
