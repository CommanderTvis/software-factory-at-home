// Исключения во всех видах: фильтры, вложенные finally, повторный бросок, аппаратные ошибки, стеки.
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

var trace = new List<string>();
void Log(string text) => trace.Add(text);
void Show(string name)
{
    Console.WriteLine($"{name}: {string.Join(' ', trace)}");
    trace.Clear();
}

try
{
    try
    {
        Log("try");
        throw new InvalidOperationException("one");
    }
    catch (InvalidOperationException e) when (Filter("no", false))
    {
        Log("never " + e.Message);
    }
    catch (InvalidOperationException e) when (Filter("throws", true, true))
    {
        Log("never " + e.Message);
    }
    finally
    {
        Log("inner-finally");
    }
}
catch (Exception e) when (Filter("yes", true))
{
    Log("caught-" + e.Message);
}
finally
{
    Log("outer-finally");
}
Show("filters run before finally");

bool Filter(string name, bool answer, bool fail = false)
{
    Log("filter-" + name);
    return fail ? throw new Exception("from filter") : answer;
}

Console.WriteLine(Return(1) + " " + Return(2) + " " + Return(3));
int Return(int kind)
{
    var value = 10;
    for (var i = 0; i < 3; i++)
    {
        try
        {
            if (kind == 1)
                return value;
            if (kind == 2 && i < 2)
                continue;
            if (kind == 3)
                break;
        }
        finally
        {
            value += 5;
            Log($"finally{kind}{i}");
        }
        value *= 2;
    }
    return value;
}
Show("leave through finally");

try
{
    try
    {
        throw new ArgumentException("first");
    }
    finally
    {
        try
        {
            throw new FormatException("inside finally");
        }
        catch (FormatException)
        {
            Log("handled inside finally");
        }
    }
}
catch (ArgumentException e)
{
    Log(e.Message);
}
try
{
    try
    {
        throw new ArgumentException("lost");
    }
    finally
    {
        throw new FormatException("replaces");
    }
}
catch (Exception e)
{
    Log(e.GetType().Name);
}
Show("throw in finally");

try
{
    Rethrow(0);
}
catch (Exception e)
{
    Console.WriteLine(e);
}
try
{
    Rethrow(1);
}
catch (Exception e)
{
    Console.WriteLine(e);
}
try
{
    Rethrow(2);
}
catch (Exception e)
{
    Console.WriteLine(e);
}
var captured = ExceptionDispatchInfo.Capture(Catch(() => Thrower("captured"))!);
try
{
    captured.Throw();
}
catch (Exception e)
{
    Console.WriteLine(e);
}

Console.WriteLine("-- hardware and runtime checks");
int zero = args.Length, minus = args.Length - 1;
int[]? noArray = null;
string? noString = null;
Node? noNode = null;
var array = new int[3];
object boxed = 5;
object[] objects = new string[2];
Report(() => 1 / zero);
Report(() => 1L % zero);
Report(() => int.MinValue / minus);
Report(() => long.MinValue % minus);
Report(() => 1u / (uint)zero);
Report(() => 1m / zero);
Report(() => noArray![0]);
Report(() => noArray!.Length);
Report(() => noString!.Length);
Report(() => noNode!.Next!.Value);
Report(() => { noNode!.Value = 5; return 0; });
Report(() => noNode!.Virtual());
Report(() => noNode!.Far);
Report(() => array[3 + zero]);
Report(() => array[minus]);
Report(() => { array[5 + zero] = 1; return 0; });
Report(() => array[(long)uint.MaxValue + zero]);
Report(() => (string)boxed);
Report(() => (long)boxed);
Report(() => (IDisposable)boxed);
Report(() => { objects[0] = new object(); return 0; });
Report(() => new int[minus]);
Report(() => new int[2, minus]);
Report(() => checked(int.MaxValue + (zero + 1)));
Report(() => checked((byte)(300 + zero)));
Report(() => checked((uint)(minus)));
Report(() => checked((int)(1e10 + zero)));
Report(() => checked(long.MaxValue * (zero + 2)));
Report(() => (int)(object?)noString!);
Report(() => ((Func<int>?)null)!());
Report(() => new List<int>()[0]);
Report(() => new Dictionary<string, int>()["missing"]);
Report(() => "abc".Substring(5));
Report(() => int.Parse("x"));
Report(() => Enum.Parse<DayOfWeek>("Nonday"));
Report(() => Convert.ToByte(-1));
Report(() => new Span<int>(array)[3..5].Length);
Report(() => array.AsSpan(1)[2]);
Report<int>(() => throw null!);
Report(() => Failing.Value);
Report(() => Failing.Value);
Report(() => Activator.CreateInstance<Private>().ToString()!.Length);
Report(() => { RuntimeHelpers.EnsureSufficientExecutionStack(); return 1; });
Report(() => ((ICloneable)new int[] { 1 }).Clone() is int[] copy ? copy[0] : 0);

Console.WriteLine("-- nested");
Console.WriteLine(Depth(200));
int Depth(int n)
{
    try
    {
        if (n == 0)
            throw new Exception("deep");
        return Depth(n - 1);
    }
    catch (Exception) when (n % 50 == 49 && n > 150)
    {
        return n;
    }
    finally
    {
        array[0]++;
    }
}
Console.WriteLine(array[0]);
var chain = Catch(() =>
{
    try
    {
        Thrower("inner");
    }
    catch (Exception e)
    {
        throw new AggregateException("outer", e, new IOException("disk"));
    }
})!;
Console.WriteLine(chain);
Console.WriteLine($"{chain.GetBaseException().Message} {chain.InnerException!.TargetSite is null} {chain.HResult:x8}");
var count = 0;
for (var i = 0; i < 2000; i++)
    try
    {
        if (i % 2 == 0)
            throw new Custom(i);
        count++;
    }
    catch (Custom e) when (e.Number % 4 == 0)
    {
        count += 10;
    }
    catch (Custom e)
    {
        count += e.Number % 3;
    }
Console.WriteLine(count);
Console.WriteLine(Locals(3));
AppDomain.CurrentDomain.FirstChanceException += (_, e) => count++;
Catch(() => throw new Exception());
Console.WriteLine(count);
Struct value = default;
try
{
    value.Fill(zero);
}
catch (DivideByZeroException)
{
    Console.WriteLine($"{value.A} {value.B}");
}

static double Locals(int n)
{
    // Значения, живущие через бросок в регистрах и на стеке.
    double x = n, y = n * 2;
    long a = n * 3, b = n * 5;
    string s = "s" + n;
    try
    {
        x += 1;
        a += 7;
        s += "!";
        if (n > 0)
            Thrower("locals");
        x = -1;
    }
    catch (NotImplementedException)
    {
        x += a;
        b += (long)y;
    }
    return x + y + a + b + s.Length;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void Thrower(string message) => throw new NotImplementedException(message);

[MethodImpl(MethodImplOptions.NoInlining)]
static void Rethrow(int kind)
{
    try
    {
        Thrower("again");
    }
    catch (Exception e)
    {
        if (kind == 0)
            throw;
        if (kind == 1)
            throw e;
        throw new InvalidOperationException("wrapped", e);
    }
}

static Exception? Catch(Action action)
{
    try
    {
        action();
        return null;
    }
    catch (Exception e)
    {
        return e;
    }
}

static void Report<T>(Func<T> action, [CallerArgumentExpression(nameof(action))] string text = "")
{
    try
    {
        Console.WriteLine($"{text} = {action()}");
    }
    catch (Exception e)
    {
        Console.WriteLine($"{text} -> {e.GetType().Name}: {e.Message}{(e.InnerException is { } inner ? " / " + inner.GetType().Name : "")}");
    }
}

internal class Node
{
    public int Value;
    public Node? Next;
    private Large _large;
    public int Far;
    public virtual int Virtual() => Value;
}

[InlineArray(5000)]
internal struct Large
{
    private long _item;
}

internal sealed class Custom(int number) : Exception
{
    public int Number => number;
}

internal static class Failing
{
    public static readonly int Value = int.Parse("bad");
}

internal sealed class Private
{
    public Private() => throw new NotSupportedException("constructor");
}

internal struct Struct
{
    public int A, B;

    public void Fill(int zero)
    {
        A = 1;
        B = 5 / zero;
        A = 2;
    }
}
