// Приостановка async-методов: что переживает await, откуда метод продолжается, куда приходят результат и исключение.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

Console.WriteLine($"{await Ready(1)} {await Later(2)} {await Loop(6)} {await Many(3)}");
Console.WriteLine($"{await Try(0)} | {await Try(1)} | {await Try(2)} | {await Try(3)}");
Console.WriteLine(await Nested(4));
Console.WriteLine($"{await Generic("a", "b")} {await Generic(1, 2)} {await Generic((1, "x"), (2, "y"))} {await new Box<string>("boxed").Get(2)} {await new Box<long>(7).Get(3)}");
Console.WriteLine(await Vectors(2.5f));
Console.WriteLine(await Structs(5));
Console.WriteLine(await Stacked(1, 2, 3, 4, 5, 6, 7, 8, "nine", 10.5, (11, "twelve"), new Wide(13, "w", 14, "x", 15)));
Console.WriteLine(await Small(200, -100, 60000, -30000, 'z', true, 1.5f));
Console.WriteLine($"{await Forward(8)} {await ForwardValue(9)} {await ForwardConditional(true)} {await ForwardConditional(false)} {await AsTask(10)} {await Wrapped(11)}");
await ForwardVoid(12);
await ForwardWider(13);
Console.WriteLine(await Virtual(new Derived()) + await Virtual(new Base()));
Console.WriteLine(await new Counter { Start = 5 }.Advance(3));
Console.WriteLine($"{await Interface<Value>(new Value(3))} {await Interface<Reference>(new Reference("r"))} {await ((IWork)new Value(4)).Default(1)}");
Console.WriteLine(await Spans("some text here"));
Console.WriteLine(await Stacks(await Later(1), Later(2), Later(3)));

var flowing = new AsyncLocal<int> { Value = 1 };
Console.Write(await Change(flowing, 2));
Console.Write(flowing.Value + " ");
var changing = Change(flowing, 3);
Console.Write(flowing.Value + " ");
Console.Write(await changing);
Console.WriteLine(flowing.Value);
try
{
    await ChangeAndThrow(flowing);
}
catch (InvalidOperationException error)
{
    Console.WriteLine($"{error.Message} {flowing.Value}");
}

using (var context = new Single())
{
    var log = new List<string>();
    context.Run(async () =>
    {
        log.Add(Where());
        await Task.Delay(1);
        log.Add(Where());
        await Task.Delay(1).ConfigureAwait(false);
        log.Add(Where());
    });
    context.Run(async () =>
    {
        log.Add(await Inner(true));
        log.Add(Where());
        log.Add(await Inner(false));
        log.Add(Where());
        await Task.Yield();
        log.Add(Where());
        await ReadyValue(1).ConfigureAwait(false);
        log.Add(Where());
        try
        {
            await FailLater("in context");
        }
        catch (ArgumentException error)
        {
            log.Add(error.Message + Where());
        }
    });
    Console.WriteLine(string.Join(' ', log));
}

var watch = new WeakReference(null);
await Holds(watch);
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();
Console.WriteLine(watch.IsAlive);

var tasks = Enumerable.Range(0, 200).Select(i => Task.Run(() => Garbage(i))).ToArray();
Console.WriteLine((await Task.WhenAll(tasks)).Sum());
try
{
    await Outer();
}
catch (Exception error)
{
    Console.WriteLine(error);
}
var enumerated = 0;
await foreach (var item in Stream(20))
    enumerated += item;
Console.WriteLine(enumerated);

static string Where() => SynchronizationContext.Current is Single ? "inside" : "outside";

static async Task<int> Ready(int x) => x;

static async Task<int> Later(int x)
{
    await Task.Yield();
    return x;
}

static async ValueTask<int> ReadyValue(int x) => x;

static async ValueTask<int> LaterValue(int x)
{
    await Task.Delay(1);
    return x;
}

static async Task<long> Loop(int n)
{
    long sum = 0;
    var text = "";
    for (var i = 0; i < n; i++)
    {
        for (var j = 0; j < i; j++)
        {
            sum += await (j % 2 == 0 ? Ready(j) : Later(j));
            text += j;
        }
        await Task.Yield();
        sum = sum * 3 + text.Length;
    }
    return sum;
}

static async Task<string> Many(int seed)
{
    int a = await Later(seed), b = await Later(a + 1), c = await Ready(b + 1), d = await LaterValue(c + 1);
    var text = $"{a}{b}{c}{d}";
    switch (await Later(seed))
    {
        case 1: text += await Generic("one", "1"); break;
        case 3: text += await Generic("three", "3"); break;
        default: text += "none"; break;
    }
    double e = await Later(5) / 2.0;
    await Task.Yield();
    return $"{text}{e.ToString(System.Globalization.CultureInfo.InvariantCulture)}{seed}";
}

static async Task FailLater(string text)
{
    await Task.Yield();
    throw new ArgumentException(text);
}

static async Task<string> Try(int mode)
{
    var log = "" + mode;
    try
    {
        log += "a";
        try
        {
            if (mode == 1)
                await FailLater("one");
            if (mode == 2)
                throw new FormatException("two");
            log += await Later(5);
            if (mode == 3)
                return log + "early";
        }
        catch (ArgumentException error)
        {
            log += error.Message;
            await Task.Yield();
            log += "handled";
        }
        finally
        {
            log += "f";
            await Task.Yield();
            log += "g";
        }
        log += "b";
    }
    catch (FormatException error) when (error.Message == "two")
    {
        log += "outer" + await Later(6);
    }
    return log;
}

static async Task<string> Nested(int depth)
{
    try
    {
        if (depth == 0)
            await FailLater("deep");
        return depth + await Nested(depth - 1);
    }
    catch (ArgumentException error) when (depth == 2)
    {
        await Task.Yield();
        return "caught " + error.Message + depth;
    }
    finally
    {
        await Task.Yield();
    }
}

static async Task<T> GenericOne<T>(T value)
{
    await Task.Yield();
    return value;
}

static async Task<string> Generic<T>(T first, T second)
{
    var list = new List<T> { first };
    await Task.Yield();
    list.Add(await GenericOne(second));
    var name = typeof(T).Name;
    await Task.Yield();
    return $"{name}:{string.Join(',', list)}:{typeof(T) == typeof(int)}";
}

static async Task<string> Vectors(float x)
{
    var a = new Vector4(x, 2, 3, 4);
    var b = Vector128.Create(1, 2, 3, 4);
    var c = Vector256.Create(1.5, 2.5, 3.5, 4.5);
    await Task.Yield();
    a += Vector4.One;
    b *= b;
    var back = await GenericOne(c);
    await Task.Yield();
    return $"{a.X + a.W} {b.GetElement(3)} {Vector256.EqualsAll(c, back)}".Replace(',', '.');
}

static async Task<string> Structs(int x)
{
    var one = new Wide(x, "first", x + 1, "second", (byte)(x + 2));
    var pair = (x, Name: "pair");
    decimal money = x * 1.25m;
    DateTime? when = new DateTime(2020, 1, x);
    Guid? none = null;
    await Task.Yield();
    var two = await GenericOne(one with { B = "changed" });
    pair.x += two.A;
    var (number, word) = await GenericOne(pair);
    var span = await GenericOne(TimeSpan.FromSeconds(x));
    return $"{one.B}{one.D}{one.E} {two.B}{two.C} {number}{word} {(int)(money * 100)} {when!.Value.Day} {none is null} {span.TotalSeconds}";
}

static async Task<string> Stacked(int a, int b, int c, int d, int e, int f, int g, int h, string i, double j, (int, string) k, Wide l)
{
    await Task.Yield();
    var sum = a + b + c + d + e + f + g + h + (int)(j * 2);
    a = 100;
    l = l with { A = 99 };
    await Task.Yield();
    return $"{sum} {a} {i} {k} {l.A} {l.B} {l.C} {l.D} {l.E}";
}

static async Task<string> Small(byte a, sbyte b, ushort c, short d, char e, bool f, float g)
{
    await Task.Yield();
    a += 100;
    d -= 10000;
    await Task.Yield();
    return $"{a} {b} {c} {d} {e} {f} {(int)(g * 2)} {await GenericOne(a)} {await GenericOne(d)} {await GenericOne(!f)}";
}

// Обычные методы, которые возвращают чужой Task: у каждого есть и async-вариант с тем же телом.
[MethodImpl(MethodImplOptions.NoInlining)]
static Task<int> Forward(int x) => Later(x);
static ValueTask<int> ForwardValue(int x) => LaterValue(x);
static Task<int> ForwardConditional(bool now)
{
    if (now)
        return Task.FromResult(1);
    try
    {
        return Later(2);
    }
    finally
    {
        Console.Write("");
    }
}
static Task<int> AsTask(int x) => LaterValue(x).AsTask();
static ValueTask<int> Wrapped(int x) => new(Later(x));
static ValueTask ForwardVoid(int x) => new(Later(x));
static Task ForwardWider(int x) => Later(x);

static async Task<string> Virtual(Base b) => $"{await b.Work(1)}{await b.Text()} ";

static async Task<string> Interface<T>(T work) where T : IWork => $"{await work.Work(2)} {await work.Default(5)}";

static async Task<int> Spans(string text)
{
    var count = Words(text);
    await Task.Yield();
    ReadOnlySpan<char> span = text;
    count += span.Length;
    await Task.Yield();
    span = text.AsSpan(2);
    return count * 100 + span.Length;

    static int Words(ReadOnlySpan<char> text) => text.Count(' ') + 1;
}

static async Task<string> Stacks(int a, Task<int> b, Task<int> c) => string.Concat(a.ToString(), Pair(await b, a), await c, (await Later(7)).ToString());
static string Pair(int a, int b) => $"<{a}{b}>";

static async Task<string> Change(AsyncLocal<int> local, int value)
{
    local.Value = value * 10;
    await Task.Yield();
    var text = local.Value + " ";
    local.Value = value * 100;
    await Task.Yield();
    return text + local.Value + " ";
}

static async Task ChangeAndThrow(AsyncLocal<int> local)
{
    local.Value = 777;
    throw new InvalidOperationException("sync throw");
}

static async Task<string> Inner(bool capture)
{
    await Task.Delay(1).ConfigureAwait(capture);
    return Where();
}

// После await массив уже не нужен: продолжение не должно его держать.
[MethodImpl(MethodImplOptions.NoInlining)]
static async Task Holds(WeakReference watch)
{
    Fill(watch);
    await Task.Yield();
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Fill(WeakReference watch) => watch.Target = new byte[1000];
}

static async Task<int> Garbage(int seed)
{
    var keep = new List<string>();
    object[] nested = [seed, "n" + seed];
    for (var i = 0; i < 10; i++)
    {
        keep.Add(new string((char)('a' + i), i + 1));
        var made = await GenericOne(new Wide(i, "g" + i, seed, "h" + i, (byte)i));
        if (i % 3 == 0)
            GC.Collect(0);
        nested = [nested, made.B, made.D];
        await Task.Yield();
    }
    var depth = 0;
    while (nested is [object[] inner, string b, string d])
    {
        nested = inner;
        depth += b.Length + d.Length;
    }
    return depth + keep.Sum(k => k.Length) + (int)nested[0];
}

static async Task Outer()
{
    try
    {
        await Middle(1);
    }
    catch (ArgumentException error)
    {
        throw new InvalidOperationException("wrapped", error);
    }
}

static async Task Middle(int x)
{
    await Task.Yield();
    await FailLater("stack" + x);
    Console.WriteLine("unreachable");
}

static async IAsyncEnumerable<int> Stream(int n)
{
    for (var i = 0; i < n; i++)
    {
        if (i % 3 == 0)
            await Task.Yield();
        yield return await Later(i);
    }
}

internal record struct Wide(int A, string B, long C, string D, byte E);

internal sealed class Box<T>(T value)
{
    public async Task<string> Get(int n)
    {
        var text = "";
        for (var i = 0; i < n; i++)
        {
            text += value;
            await Task.Yield();
        }
        return text + typeof(T).Name;
    }
}

internal class Base
{
    public virtual async Task<int> Work(int x)
    {
        await Task.Yield();
        return x;
    }

    public virtual Task<string> Text() => Task.FromResult("base");
}

internal sealed class Derived : Base
{
    public override async Task<int> Work(int x) => 10 + await base.Work(x);

    public override async Task<string> Text()
    {
        await Task.Yield();
        return "derived" + await base.Text();
    }
}

internal interface IWork
{
    ValueTask<int> Work(int x);

    async Task<string> Default(int x)
    {
        await Task.Yield();
        return "default" + await Work(x) + GetType().Name;
    }
}

internal readonly struct Value(int number) : IWork
{
    public async ValueTask<int> Work(int x)
    {
        await Task.Yield();
        return number * x;
    }
}

internal sealed class Reference(string text) : IWork
{
    public async ValueTask<int> Work(int x)
    {
        await Task.Yield();
        return text.Length + x;
    }
}

internal struct Counter
{
    public int Start;

    public async Task<int> Advance(int by)
    {
        Start += by;
        await Task.Yield();
        Start += by;
        return Start;
    }
}

// Контекст с одним потоком: продолжения выполняются по очереди там, где стоит Run.
internal sealed class Single : SynchronizationContext, IDisposable
{
    private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback, object?)> _queue = [];

    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

    public void Run(Func<Task> action)
    {
        var old = Current;
        SetSynchronizationContext(this);
        var task = action();
        SetSynchronizationContext(old);
        while (!task.IsCompleted)
        {
            if (!_queue.TryTake(out var item, 5))
                continue;
            SetSynchronizationContext(this);
            item.Item1(item.Item2);
            SetSynchronizationContext(old);
        }
        task.GetAwaiter().GetResult();
    }

    public void Dispose() => _queue.Dispose();
}
