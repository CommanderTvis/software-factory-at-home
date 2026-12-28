// async и await: каналы, таймеры, отмена, исключения, контекст, перечисления, порядок продолжений.
using System.Runtime.CompilerServices;
using System.Threading.Channels;

Console.WriteLine($"{await Sum(10)} {await SumValue(0)} {await SumValue(10)}");
Console.WriteLine(string.Join(' ', await Task.WhenAll(Enumerable.Range(1, 20).Select(async i => { await Task.Delay(20 - i); return i * i; }))));

var channel = Channel.CreateBounded<int>(4);
var producer = Task.Run(async () =>
{
    for (var i = 0; i < 1000; i++)
        await channel.Writer.WriteAsync(i);
    channel.Writer.Complete();
});
long total = 0;
await foreach (var item in channel.Reader.ReadAllAsync())
    total += item;
await producer;
Console.WriteLine(total);

var pipeline = Channel.CreateUnbounded<string>();
var workers = Enumerable.Range(0, 4).Select(w => Task.Run(async () => { for (var i = 0; i < 50; i++) { await Task.Yield(); pipeline.Writer.TryWrite($"{w}-{i}"); } })).ToArray();
await Task.WhenAll(workers);
pipeline.Writer.Complete(new InvalidDataException("done badly"));
var seen = new List<string>();
try
{
    while (true)
        seen.Add(await pipeline.Reader.ReadAsync());
}
catch (ChannelClosedException error)
{
    Console.WriteLine($"{seen.Count} {seen.Distinct().Count()} {error.InnerException?.Message}");
}

using (var source = new CancellationTokenSource())
{
    var waiting = Forever(source.Token);
    source.CancelAfter(30);
    try
    {
        await waiting;
    }
    catch (OperationCanceledException error)
    {
        Console.WriteLine($"{error.GetType().Name} {waiting.Status} {error.CancellationToken == source.Token}");
    }
}
using (var source = new CancellationTokenSource())
{
    var order = new List<int>();
    using var a = source.Token.Register(() => order.Add(1));
    using var b = source.Token.Register(() => order.Add(2));
    source.Cancel();
    Console.WriteLine($"{string.Join(',', order)} {source.IsCancellationRequested} {await Status(Task.Delay(-1, source.Token))}");
}

try
{
    await Deep(5);
}
catch (InvalidOperationException error)
{
    Console.WriteLine($"{error.Message} {error.StackTrace!.Split('\n').Count(l => l.Contains("Deep"))}");
}
var both = Task.WhenAll(Fail("a", 5), Fail("b", 1), Task.CompletedTask);
try
{
    await both;
}
catch (Exception error)
{
    Console.WriteLine($"{error.Message} {both.Exception!.InnerExceptions.Count} {string.Join(',', both.Exception.InnerExceptions.Select(e => e.Message))}");
}
Console.WriteLine(await Finally());

var local = new AsyncLocal<string>();
local.Value = "outer";
await Task.Run(async () =>
{
    Console.Write(local.Value + " ");
    local.Value = "inner";
    await Task.Yield();
    Console.Write(local.Value + " ");
});
Console.WriteLine(local.Value);

var ticks = 0;
using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(3)))
    while (ticks < 5 && await timer.WaitForNextTickAsync())
        ticks++;
var fired = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
using (new Timer(_ => fired.TrySetResult(ticks), null, 5, Timeout.Infinite))
    Console.WriteLine(await fired.Task);

await foreach (var n in Numbers(5).WithCancellation(CancellationToken.None))
    Console.Write(n + " ");
Console.WriteLine();
try
{
    await foreach (var n in Numbers(10))
        if (n == 3)
            break;
}
finally
{
    Console.WriteLine("left");
}

await using (var resource = new Resource())
    Console.WriteLine(resource.Name);
Console.WriteLine(await new Custom(41));
var gate = new SemaphoreSlim(2);
int inside = 0, most = 0;
await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ =>
{
    await gate.WaitAsync();
    var now = Interlocked.Increment(ref inside);
    InterlockedMax(ref most, now);
    await Task.Delay(1);
    Interlocked.Decrement(ref inside);
    gate.Release();
}));
Console.WriteLine($"{most <= 2} {inside}");
Console.WriteLine($"{await Task.WhenAny(Task.Delay(5000), Task.FromResult(1)) is Task<int>} {await Task.FromResult(3).WaitAsync(TimeSpan.FromSeconds(1))}");
try
{
    await Task.Delay(-1).WaitAsync(TimeSpan.FromMilliseconds(5));
}
catch (TimeoutException error)
{
    Console.WriteLine(error.Message);
}
Console.WriteLine(await Big(1, 2.5, "s", 3, (4, 5), 6m));
await Parallel.ForEachAsync(Enumerable.Range(0, 100), async (i, token) => { await Task.Yield(); Interlocked.Add(ref total, i); });
Console.WriteLine(total);

static async Task<int> Sum(int n)
{
    var sum = 0;
    for (var i = 0; i < n; i++)
    {
        await Task.Yield();
        sum += i;
    }
    return sum;
}

static async ValueTask<int> SumValue(int n)
{
    if (n == 0)
        return -1;
    await Task.Delay(1).ConfigureAwait(false);
    return n;
}

static async Task Forever(CancellationToken token) => await Task.Delay(Timeout.Infinite, token);

static async Task<TaskStatus> Status(Task task)
{
    await task.ContinueWith(_ => { }, TaskContinuationOptions.ExecuteSynchronously);
    return task.Status;
}

static async Task Deep(int depth)
{
    await Task.Yield();
    if (depth == 0)
        throw new InvalidOperationException("bottom");
    await Deep(depth - 1);
}

static async Task Fail(string name, int delay)
{
    await Task.Delay(delay);
    throw new ArgumentException(name);
}

static async Task<string> Finally()
{
    var log = new StringBuilder();
    try
    {
        try
        {
            await Fail("x", 1);
        }
        catch (ArgumentException error) when (Note(log, error.Message))
        {
            await Task.Yield();
            log.Append("caught ");
            throw new NotSupportedException("y", error);
        }
        finally
        {
            await Task.Yield();
            log.Append("finally ");
        }
    }
    catch (NotSupportedException error)
    {
        log.Append(error.InnerException!.Message);
    }
    return log.ToString();
}

static bool Note(StringBuilder log, string text)
{
    log.Append("filter-").Append(text).Append(' ');
    return true;
}

static async IAsyncEnumerable<int> Numbers(int n, [EnumeratorCancellation] CancellationToken token = default)
{
    try
    {
        for (var i = 0; i < n; i++)
        {
            await Task.Yield();
            yield return i;
        }
    }
    finally
    {
        await Task.Yield();
        Console.Write("closed ");
    }
}

static async Task<string> Big(byte a, double b, string c, long d, (int, int) e, decimal f)
{
    var g = new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);
    await Task.Yield();
    var h = a + b + d + e.Item1;
    await Task.Yield();
    return FormattableString.Invariant($"{a} {b} {c} {d} {e} {f} {g} {h}");
}

static void InterlockedMax(ref int place, int value)
{
    int old;
    while ((old = Volatile.Read(ref place)) < value && Interlocked.CompareExchange(ref place, value, old) != old)
    {
    }
}

internal sealed class Resource : IAsyncDisposable
{
    public string Name => "resource";

    public async ValueTask DisposeAsync()
    {
        await Task.Yield();
        Console.WriteLine("disposed");
    }
}

internal readonly struct Custom(int value)
{
    public Awaiter GetAwaiter() => new(value);

    internal readonly struct Awaiter(int value) : ICriticalNotifyCompletion
    {
        public bool IsCompleted => false;
        public int GetResult() => value + 1;
        public void OnCompleted(Action continuation) => ThreadPool.QueueUserWorkItem(_ => continuation());
        public void UnsafeOnCompleted(Action continuation) => ThreadPool.UnsafeQueueUserWorkItem(_ => continuation(), null);
    }
}
