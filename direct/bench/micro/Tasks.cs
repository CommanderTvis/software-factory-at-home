using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Micro;

internal static class Tasks
{
    public static readonly Bench[] All =
    [
        new("async", "await_completed", () => () => Completed(500).GetAwaiter().GetResult()),
        new("async", "await_value_task", () => () => ValueTasks(1000).GetAwaiter().GetResult()),
        new("async", "await_yield", () => () => Yielding(200).GetAwaiter().GetResult()),
        new("async", "channel", () => () => Channels(500).GetAwaiter().GetResult()),
        new("async", "semaphore_slim", () => { var gate = new SemaphoreSlim(1); return () => Semaphore(gate, 500).GetAwaiter().GetResult(); }),
        new("async", "when_all", () => () => WhenAll(100).GetAwaiter().GetResult()),
        new("async", "async_enumerable", () => () => Stream(300).GetAwaiter().GetResult()),
        new("async", "task_completion_source", () => () => Completion(300).GetAwaiter().GetResult()),
        new("async", "lock_interlocked", () => { var gate = new Lock(); return () => Locks(gate, new object(), 1000); }),
    ];

    private static async Task<long> Completed(int count)
    {
        long sum = 0;
        for (var i = 0; i < count; i++)
            sum += await Middle(i);
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<long> Middle(int value) => await Leaf(value) + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<long> Leaf(int value)
    {
        await Task.CompletedTask;
        return value * 1000L;
    }

    private static async Task<long> ValueTasks(int count)
    {
        long sum = 0;
        for (var i = 0; i < count; i++)
            sum += await Value(i);
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async ValueTask<int> Value(int value)
    {
        await default(ValueTask);
        return value ^ 1;
    }

    private static async Task<long> Yielding(int count)
    {
        long sum = 0;
        for (var i = 0; i < count; i++)
        {
            await Task.Yield();
            sum += i;
        }
        return sum;
    }

    private static async Task<long> Channels(int count)
    {
        var channel = Channel.CreateBounded<int>(16);
        var producer = Task.Run(async () =>
        {
            for (var i = 0; i < count; i++)
                await channel.Writer.WriteAsync(i);
            channel.Writer.Complete();
        });
        long sum = 0;
        await foreach (var value in channel.Reader.ReadAllAsync())
            sum = sum * 3 + value;
        await producer;
        return sum;
    }

    private static async Task<long> Semaphore(SemaphoreSlim gate, int count)
    {
        long sum = 0;
        for (var i = 0; i < count; i++)
        {
            await gate.WaitAsync();
            try
            {
                sum += i;
            }
            finally
            {
                gate.Release();
            }
        }
        return sum;
    }

    private static async Task<long> WhenAll(int count)
    {
        var tasks = new Task<int>[count];
        for (var i = 0; i < count; i++)
        {
            var value = i;
            tasks[i] = Task.Run(() => value * 2);
        }
        long sum = 0;
        foreach (var value in await Task.WhenAll(tasks))
            sum += value;
        return sum;
    }

    private static async Task<long> Stream(int count)
    {
        long sum = 0;
        await foreach (var value in Produce(count))
            sum += value;
        return sum;
    }

    private static async IAsyncEnumerable<int> Produce(int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (i % 50 == 0)
                await Task.Yield();
            yield return i;
        }
    }

    private static async Task<long> Completion(int count)
    {
        long sum = 0;
        for (var i = 0; i < count; i++)
        {
            var source = new TaskCompletionSource<int>();
            var waiting = Wait(source.Task);
            source.SetResult(i);
            sum += await waiting;
        }
        return sum;
    }

    private static async Task<int> Wait(Task<int> task) => await task + 1;

    private static long Locks(Lock gate, object monitor, int count)
    {
        long sum = 0, shared = 0;
        for (var i = 0; i < count; i++)
        {
            lock (gate)
                sum += i;
            lock (monitor)
                sum ^= i * 5;
            Interlocked.Add(ref shared, sum & 7);
        }
        return sum + shared;
    }
}
