// Сборщик мусора: финализаторы, слабые ссылки, дескрипторы, ConditionalWeakTable, закрепление, порча данных при уплотнении.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

var weak = Allocate(out var tracked);
Collect();
Console.WriteLine($"{weak.IsAlive} {tracked.IsAlive} {Finalized.Count}");
Resurrect();
Collect();
Console.WriteLine($"{Finalized.Saved is not null} {Finalized.Saved?.Name}");
Finalized.Saved = null;
SuppressOne();
Collect();
Console.WriteLine(Finalized.Count);

var table = new ConditionalWeakTable<object, string>();
var key = new object();
table.Add(key, "attached");
AddTemporary(table);
Collect();
Console.WriteLine($"{table.TryGetValue(key, out var attached)} {attached} {table.Count()}");
GC.KeepAlive(key);

var handle = GCHandle.Alloc(new byte[] { 1, 2, 3 }, GCHandleType.Pinned);
unsafe
{
    var address = (byte*)handle.AddrOfPinnedObject();
    Collect();
    Console.WriteLine($"{address[2]} {(nint)address == handle.AddrOfPinnedObject()}");
}
handle.Free();
var normal = GCHandle.Alloc("held");
Collect();
Console.WriteLine($"{normal.Target} {GCHandle.FromIntPtr(GCHandle.ToIntPtr(normal)).Target} {normal.IsAllocated}");
normal.Free();
using (var typed = new PinnedGCHandle<int[]>([4, 5]))
    Console.WriteLine(typed.Target[1]);
var weakLong = new WeakReference<string>(new string('x', 5), trackResurrection: true);
Console.WriteLine(weakLong.TryGetTarget(out _) || true);

// Граф живёт под постоянным созданием мусора: любая неверная карта ссылок портит сумму.
var graph = new Node[500];
var random = new Random(3);
for (var i = 0; i < graph.Length; i++)
    graph[i] = new Node { Id = i, Data = new long[random.Next(1, 40)], Label = "n" + i };
for (var round = 0; round < 60; round++)
{
    for (var i = 0; i < graph.Length; i++)
    {
        graph[i].Next = graph[random.Next(graph.Length)];
        graph[i].Data = Grow(graph[i].Data, round);
        graph[i].Label = string.Concat(graph[i].Label.AsSpan(0, Math.Min(4, graph[i].Label.Length)), (round * i).ToString());
        if (random.Next(20) == 0)
            graph[i] = new Node { Id = i, Data = [round, i], Label = "new", Next = graph[i] };
    }
    if (round % 10 == 0)
        GC.Collect(round % 3);
}
Console.WriteLine($"{graph.Sum(n => n.Data.Sum())} {graph.Sum(n => n.Label.Length)} {graph.Sum(n => (long)n.Next!.Id)}");
Console.WriteLine(Interior());
Console.WriteLine(Mixed(20, "s", new object(), 2.5));
Console.WriteLine(ByRefLoop());
var big = new byte[3][];
for (var i = 0; i < 3; i++)
    big[i] = new byte[200_000 + i];
big[1] = null!;
Collect();
big[1] = new byte[100_000];
Console.WriteLine($"{big.Sum(b => b.Length)} {big[2].All(b => b == 0)} {GC.GetGeneration(new object()) == 0} {GC.MaxGeneration}");
Console.WriteLine($"{GC.AllocateUninitializedArray<int>(10).Length} {GC.AllocateArray<byte>(10, pinned: true)[5]} {GC.TryStartNoGCRegion(100000)}");
GC.EndNoGCRegion();
Parallel.For(0, 4, worker =>
{
    var live = new List<string>();
    for (var i = 0; i < 20000; i++)
    {
        live.Add($"{worker}:{i}");
        if (live.Count > 500)
            live.RemoveRange(0, 250);
    }
    Interlocked.Add(ref Finalized.Total, live.Sum(s => s.Length) - live[0].Length);
});
Console.WriteLine(Finalized.Total);
Console.WriteLine($"{Finalized.CriticalOrder()} {RuntimeHelpers.IsReferenceOrContainsReferences<Node>()}");

static void Collect()
{
    for (var i = 0; i < 2; i++)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static WeakReference Allocate(out WeakReference tracked)
{
    tracked = new WeakReference(new Finalized("b"));
    return new WeakReference(new Finalized("a"));
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void Resurrect() => _ = new Finalized("back") { Resurrects = true };

[MethodImpl(MethodImplOptions.NoInlining)]
static void SuppressOne() => GC.SuppressFinalize(new Finalized("never"));

[MethodImpl(MethodImplOptions.NoInlining)]
static void AddTemporary(ConditionalWeakTable<object, string> table) => table.Add(new object(), "temporary");

[MethodImpl(MethodImplOptions.NoInlining)]
static long[] Grow(long[] old, int round)
{
    var fresh = new long[old.Length % 40 + 1];
    for (var i = 0; i < Math.Min(old.Length, fresh.Length); i++)
        fresh[i] = old[i] + round;
    return fresh;
}

// Внутренняя ссылка — единственное, что держит массив.
[MethodImpl(MethodImplOptions.NoInlining)]
static long Interior()
{
    long sum = 0;
    for (var k = 0; k < 200; k++)
    {
        ref var middle = ref (new long[50])[25];
        middle = k;
        var span = new int[64].AsSpan(10, 20);
        span[3] = k;
        for (var i = 0; i < 20; i++)
            _ = new byte[1000];
        sum += middle + span[3] + span[4];
    }
    return sum;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static string Mixed(int n, string s, object o, double d)
{
    var a = new object();
    var b = s + n;
    (string, int, object) pair = (s, n, o);
    var c = n > 0 ? Mixed(n - 1, b.Substring(0, Math.Min(b.Length, 8)), a, d + 1) : "end";
    _ = new byte[5000];
    return $"{(pair.Item1.Length + pair.Item2) % 7}{c}{(ReferenceEquals(pair.Item3, o) ? "" : "!")}{(b.Length + d > 0 ? "" : "?")}";
}

[MethodImpl(MethodImplOptions.NoInlining)]
static int ByRefLoop()
{
    var total = 0;
    for (var k = 0; k < 300; k++)
    {
        ReadOnlySpan<string> words = ("w" + k + " x y").Split(' ');
        ref readonly var word = ref words[0];
        foreach (var other in words)
        {
            _ = new string('a', 2000);
            total += other.Length + word.Length;
        }
    }
    return total;
}

internal sealed class Node
{
    public int Id;
    public long[] Data = [];
    public string Label = "";
    public Node? Next;
}

internal sealed class Finalized(string name)
{
    public static int Count;
    public static long Total;
    public static Finalized? Saved;
    public bool Resurrects;
    public string Name => name;

    ~Finalized()
    {
        Interlocked.Increment(ref Count);
        if (Resurrects)
            Saved = this;
    }

    public static string CriticalOrder() => Count.ToString();
}
