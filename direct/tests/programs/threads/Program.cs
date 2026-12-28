// Потоки, блокировки, Interlocked, данные потока.
var results = new int[8];
var threads = Enumerable.Range(0, 8).Select(i => new Thread(state =>
{
    for (var k = 0; k < 10000; k++)
        Holder.Local += (int)state!;
    results[i] = Holder.Local;
}) { Name = $"t{i}" }).ToArray();
for (var i = 0; i < 8; i++)
    threads[i].Start(i);
foreach (var thread in threads)
    thread.Join();
Console.WriteLine($"{string.Join(' ', results)} {Holder.Local}");

var plain = 0;
var guarded = 0L;
var modern = new Lock();
object old = new();
Parallel.For(0, 8, _ =>
{
    for (var i = 0; i < 20000; i++)
    {
        lock (old)
            plain++;
        lock (modern)
            guarded += i;
    }
});
Console.WriteLine($"{plain} {guarded}");

int a = 0;
long b = 0;
nint c = 0;
object? d = null;
double e = 1;
Console.WriteLine($"{Interlocked.Increment(ref a)} {Interlocked.Add(ref b, 5_000_000_000)} {Interlocked.Decrement(ref a)} {Interlocked.Exchange(ref a, 9)} {Interlocked.CompareExchange(ref a, 3, 9)} {Interlocked.CompareExchange(ref a, 4, 9)} {a} {Interlocked.CompareExchange(ref d, "x", null) is null} {d} {Interlocked.And(ref a, 2)} {Interlocked.Or(ref a, 12)} {a} {Interlocked.Exchange(ref e, 2.5)} {e} {Interlocked.Exchange(ref c, 7)} {c}");
byte f = 250;
short g = -1;
Console.WriteLine($"{Interlocked.Exchange(ref f, 3)} {f} {Interlocked.CompareExchange(ref g, 5, -1)} {g} {Volatile.Read(ref b)}");

var pulses = new List<int>();
var turn = 0;
var players = Enumerable.Range(0, 3).Select(id => new Thread(() =>
{
    for (var round = 0; round < 4; round++)
        lock (pulses)
        {
            while (turn % 3 != id)
                Monitor.Wait(pulses);
            pulses.Add(id);
            turn++;
            Monitor.PulseAll(pulses);
        }
})).ToArray();
Array.ForEach(players, p => p.Start());
Array.ForEach(players, p => p.Join());
Console.WriteLine(string.Join("", pulses));
try
{
    Monitor.Exit(new object());
}
catch (SynchronizationLockException error)
{
    Console.WriteLine(error.Message);
}

using var ready = new ManualResetEventSlim();
using var auto = new AutoResetEvent(false);
using var countdown = new CountdownEvent(3);
using var barrier = new Barrier(3, x => Console.Write($"phase{x.CurrentPhaseNumber} "));
for (var i = 0; i < 3; i++)
    ThreadPool.QueueUserWorkItem(_ => { ready.Wait(); barrier.SignalAndWait(); barrier.SignalAndWait(); countdown.Signal(); });
ready.Set();
countdown.Wait();
Console.WriteLine($"{countdown.IsSet} {auto.WaitOne(1)} {auto.Set()} {auto.WaitOne()}");

using var values = new ThreadLocal<List<int>>(() => [], trackAllValues: true);
Parallel.For(0, 1000, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => values.Value!.Add(i));
Console.WriteLine($"{values.Values.Sum(v => v.Count)} {values.Values.SelectMany(v => v).Sum()}");

var gate = new ReaderWriterLockSlim();
var shared = new Dictionary<int, int>();
Parallel.For(0, 200, i =>
{
    if (i % 5 == 0)
    {
        gate.EnterWriteLock();
        shared[i] = i;
        gate.ExitWriteLock();
    }
    else
    {
        gate.EnterReadLock();
        shared.TryGetValue(i, out var _);
        gate.ExitReadLock();
    }
});
Console.WriteLine(shared.Values.Sum());

var lazy = new Lazy<int>(() => Interlocked.Increment(ref Holder.Created));
Parallel.For(0, 50, _ => { _ = lazy.Value; });
Console.WriteLine($"{Holder.Created} {Once.Value} {Holder.Started}");
var query = Enumerable.Range(0, 10000).AsParallel().Where(n => n % 7 == 0).Select(n => (long)n).Sum();
Console.WriteLine(query);
var interrupted = new Thread(() =>
{
    try
    {
        Thread.Sleep(Timeout.Infinite);
    }
    catch (ThreadInterruptedException error)
    {
        Console.WriteLine(error.Message);
    }
});
interrupted.Start();
interrupted.Interrupt();
interrupted.Join();
Console.WriteLine($"{Thread.CurrentThread.IsThreadPoolThread} {threads[0].ThreadState} {threads[3].Name} {threads[0].IsAlive}");
var small = new Thread(() => Console.WriteLine(Recurse(500)), 256 * 1024);
small.Start();
small.Join();

static int Recurse(int n) => n == 0 ? 0 : 1 + Recurse(n - 1);

internal static class Holder
{
    [ThreadStatic]
    public static int Local;
    [ThreadStatic]
    private static object? s_reference;
    public static int Created;
    public static string Started = s_reference is null ? "none" : "some";
}

internal static class Once
{
    public static readonly int Value = Compute();
    private static int Compute()
    {
        Thread.Sleep(5);
        return 77;
    }
}
