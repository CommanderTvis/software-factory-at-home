// Методы [MethodImpl(Synchronized)]: монитор взят внутри, отпущен на любом выходе, на том же объекте, что и у стандартного компилятора.
using System.Globalization;
using System.Runtime.CompilerServices;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var box = new Box { Name = "a" };
box.Nothing();
Console.WriteLine($"void {Held(box)}");
Console.WriteLine($"int {box.Int(41)} {Held(box)}");
Console.WriteLine($"short {box.Short(70000)} {Held(box)}");
Console.WriteLine($"double {box.Double(1.5, 2):R} {Held(box)}");
Console.WriteLine($"text {box.Text("x")} {Held(box)}");
Console.WriteLine($"pair {box.Pair(3)} {Held(box)}");
Console.WriteLine($"mixed {box.Mixed(3)} {Held(box)}");
Console.WriteLine($"big {box.Big(5)} {Held(box)}");
Console.WriteLine($"many {box.Many(1, 2, 3, 4, 5, 6, 7, 8.5, "nine", new Big(1, 2, "3", 4))} {Held(box)}");
Console.WriteLine($"ref {box.Place(2)} {Held(box)}");
box.Place(2) = 9;
Console.WriteLine($"ref {box.Place(2)} {Held(box)}");
Console.WriteLine($"deep {box.Deep(30)} {Held(box)}");
Console.WriteLine($"stack {box.Stack(100)} {Held(box)}");
for (int i = 0; i < 6; i++)
    Console.WriteLine($"paths {i} {box.Paths(i)} {Held(box)}");
Console.WriteLine($"loop {box.Loop(1000)} {Held(box)}");

for (int i = 0; i < 4; i++)
{
    // Фильтр работает до размотки: монитор ещё взят.
    try { box.Throws(i); Console.WriteLine($"no throw {i} {Held(box)}"); }
    catch (Exception e) when (Filter(e, box)) { Console.WriteLine($"caught {e.GetType().Name} {Held(box)}"); }
}
try { box.Fails(null!); }
catch (NullReferenceException e) { Console.WriteLine(e); }
Console.WriteLine(Held(box));

// Метод сам отпустил монитор: возврат обязан бросить, а не промолчать.
try { box.Unlocks(false); Console.WriteLine("quiet"); }
catch (SynchronizationLockException e) { Console.WriteLine($"{e.GetType().Name} {Held(box)}"); }
try { box.Unlocks(true); Console.WriteLine("quiet"); }
catch (Exception e) { Console.WriteLine($"{e.GetType().Name} {Held(box)}"); }
box.Locks();
Console.WriteLine($"extra {Held(box)}");
Monitor.Exit(box);
Console.WriteLine($"extra {Held(box)}");

Console.WriteLine($"static {Statics.Get(2)} {Held(typeof(Statics))}");
try { Statics.Throw(); }
catch (InvalidOperationException e) { Console.WriteLine($"{e.Message} {Held(typeof(Statics))}"); }
Console.WriteLine($"{Shared<int>.Kind(1)} {Shared<string>.Kind("s")} {Shared<object>.Kind("o")}");
Console.WriteLine($"{Shared<string>.Pick<object>("p", 1)} {Shared<object>.Pick<string>(2, "q")} {Shared<int>.Pick<string>(3, "r")}");
Console.WriteLine($"{Plain.Of<string>("m")} {Plain.Of<int>(1)} {Plain.Of(new List<string>())}");
Console.WriteLine($"{new Shared<string>().Own("i")} {new Shared<int>().Own(7)}");
try { Shared<string>.Break("b"); }
catch (InvalidOperationException e) { Console.WriteLine($"{e.Message} {Held(typeof(Shared<string>))} {Held(typeof(Shared<object>))}"); }
Console.WriteLine(Late.Value());
try { Bad.Value(); }
catch (TypeInitializationException e) { Console.WriteLine($"{e.InnerException!.Message} {Held(typeof(Bad))}"); }

IRunner runner = new Runner();
Console.WriteLine($"{runner.Run(5)} {Held(runner)}");
Func<int, int> action = box.Int;
Console.WriteLine($"{action(1)} {Held(box)}");
var watch = new Events();
watch.Changed += () => Console.WriteLine("changed");
watch.Raise();

var counter = new Counter();
var threads = new Thread[8];
for (int t = 0; t < threads.Length; t++)
{
    int id = t;
    (threads[t] = new Thread(() =>
    {
        for (int i = 0; i < 5000; i++)
        {
            counter.Add(1);
            Counter.AddAll(1);
            Shared<string>.Count();
            if (i % 50 != 0)
                continue;
            try { counter.AddAndThrow(1); }
            catch (InvalidOperationException) { }
        }
    })).Start();
}
foreach (Thread t in threads)
    t.Join();
Console.WriteLine($"{counter.Value} {Counter.All} {Shared<string>.Counted}");

// Ожидание и сигнал работают только у того, кто держит монитор.
var gate = new Gate();
var waiter = new Thread(() => Console.WriteLine($"woken {gate.Wait()}"));
waiter.Start();
gate.Open();
waiter.Join();

static bool Held(object o) => Monitor.IsEntered(o);

static bool Filter(Exception e, object o)
{
    Console.WriteLine($"filter {e.GetType().Name} {Held(o)}");
    return true;
}

record struct Pair(long A, string B);
record struct Mixed(double A, int B);
record struct Big(long A, long B, string C, double D);

class Box
{
    public string Name = "";
    private readonly int[] _data = new int[4];

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Nothing() => Console.WriteLine($"in {Monitor.IsEntered(this)}");

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int Int(int x) => Monitor.IsEntered(this) ? x + 1 : -1;

    [MethodImpl(MethodImplOptions.Synchronized)]
    public short Short(int x) => (short)x;

    [MethodImpl(MethodImplOptions.Synchronized)]
    public double Double(double a, float b) => a * b;

    [MethodImpl(MethodImplOptions.Synchronized)]
    public string Text(string s) { GC.Collect(); return Name + s; }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public Pair Pair(int x) => new(x, new string('p', x));

    [MethodImpl(MethodImplOptions.Synchronized)]
    public Mixed Mixed(int x) => new(x / 2.0, x);

    [MethodImpl(MethodImplOptions.Synchronized)]
    public Big Big(int x) => new(x, x * 2, new string('b', x), x / 4.0);

    [MethodImpl(MethodImplOptions.Synchronized)]
    public string Many(int a, long b, byte c, int d, int e, int f, int g, double h, string i, Big j) => $"{a}{b}{c}{d}{e}{f}{g}{h}{i}{j} {Monitor.IsEntered(this)}";

    [MethodImpl(MethodImplOptions.Synchronized)]
    public ref int Place(int i) => ref _data[i];

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int Deep(int n) => n == 0 ? 0 : 1 + Deep(n - 1);

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int Stack(int n)
    {
        Span<int> s = stackalloc int[n];
        for (int i = 0; i < n; i++)
            s[i] = i;
        int sum = 0;
        foreach (int v in s)
            sum += v;
        return sum;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public string Paths(int kind)
    {
        if (kind == 0)
            return "first";
        try
        {
            if (kind == 1)
                return "try";
            if (kind == 2)
                throw new InvalidOperationException("two");
            if (kind == 3)
                throw new ArgumentException("three");
        }
        catch (InvalidOperationException e)
        {
            return "catch " + e.Message + Monitor.IsEntered(this);
        }
        catch (ArgumentException e) when (e.Message == "three")
        {
            try { throw new FormatException("inner"); }
            catch (FormatException) { Name += "!"; }
            finally { Name += "?"; }
        }
        finally
        {
            Name += kind;
        }
        return kind == 4 ? "last" : Name;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public long Loop(int n)
    {
        long sum = 0;
        for (int i = 0; i < n; i++)
            sum += i ^ _data[i & 3];
        return sum;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Throws(int kind)
    {
        if (kind == 0)
            throw new InvalidOperationException();
        if (kind == 1)
            _data[kind * 100] = 1;
        if (kind == 2)
            Console.WriteLine(1 / (kind - 2));
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int Fails(string s) => s.Length;

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Unlocks(bool thenThrow)
    {
        Monitor.Exit(this);
        if (thenThrow)
            throw new InvalidOperationException();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Locks() => Monitor.Enter(this);
}

static class Statics
{
    [MethodImpl(MethodImplOptions.Synchronized)]
    public static string Get(int x) => $"{x} {Monitor.IsEntered(typeof(Statics))}";

    [MethodImpl(MethodImplOptions.Synchronized)]
    public static void Throw() => throw new InvalidOperationException("static " + Monitor.IsEntered(typeof(Statics)));
}

class Shared<T>
{
    public static int Counted;

    [MethodImpl(MethodImplOptions.Synchronized)]
    public static string Kind(T value) => $"{typeof(T).Name} {value} {Monitor.IsEntered(typeof(Shared<T>))}";

    [MethodImpl(MethodImplOptions.Synchronized)]
    public static string Pick<U>(T a, U b) => $"{typeof(T).Name} {typeof(U).Name} {a} {b} {Monitor.IsEntered(typeof(Shared<T>))}";

    [MethodImpl(MethodImplOptions.Synchronized)]
    public string Own(T value) => $"{typeof(T).Name} {value} {Monitor.IsEntered(this)} {Monitor.IsEntered(typeof(Shared<T>))}";

    [MethodImpl(MethodImplOptions.Synchronized)]
    public static void Break(T value) => throw new InvalidOperationException($"{typeof(T).Name} {value} {Monitor.IsEntered(typeof(Shared<T>))}");

    [MethodImpl(MethodImplOptions.Synchronized)]
    public static void Count() => Counted++;
}

static class Plain
{
    [MethodImpl(MethodImplOptions.Synchronized)]
    public static string Of<T>(T value) => $"{typeof(T).Name} {Monitor.IsEntered(typeof(Plain))}";
}

// Статический конструктор работает уже под монитором метода.
static class Late
{
    private static readonly string s_seen;

    static Late() => s_seen = $"cctor {Monitor.IsEntered(typeof(Late))}";

    [MethodImpl(MethodImplOptions.Synchronized)]
    public static string Value() => $"{s_seen} {Monitor.IsEntered(typeof(Late))}";
}

static class Bad
{
    static Bad() => throw new InvalidOperationException("bad");

    [MethodImpl(MethodImplOptions.Synchronized)]
    public static int Value() => 1;
}

interface IRunner { int Run(int x); }

class Runner : IRunner
{
    [MethodImpl(MethodImplOptions.Synchronized)]
    public virtual int Run(int x) => Monitor.IsEntered(this) ? x : -1;
}

class Events
{
    private Action? _changed;

    public event Action Changed
    {
        [MethodImpl(MethodImplOptions.Synchronized)]
        add => _changed += value;
        [MethodImpl(MethodImplOptions.Synchronized)]
        remove => _changed -= value;
    }

    public void Raise() => _changed?.Invoke();
}

class Counter
{
    public int Value;
    public static int All;

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Add(int x) => Value += x;

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void AddAndThrow(int x)
    {
        Value += x;
        throw new InvalidOperationException();
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public static void AddAll(int x) => All += x;
}

class Gate
{
    private bool _open;

    [MethodImpl(MethodImplOptions.Synchronized)]
    public int Wait()
    {
        while (!_open)
            Monitor.Wait(this);
        return 1;
    }

    [MethodImpl(MethodImplOptions.Synchronized)]
    public void Open()
    {
        _open = true;
        Monitor.PulseAll(this);
    }
}
