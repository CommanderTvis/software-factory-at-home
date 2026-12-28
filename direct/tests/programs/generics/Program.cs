// Обобщённый код: общий для ссылочных типов, виртуальные обобщённые методы, статические виртуальные, вариантность, глубокие подстановки.
using System.Numerics;
using System.Runtime.CompilerServices;

Console.WriteLine($"{Name<int>.Of()} {Name<string>.Of()} {Name<List<string>>.Of()} {Name<Dictionary<string, int[]>>.Of()} {Name<(int, string)>.Of()}");
Name<int>.Count++;
Name<string>.Count += 2;
Name<object>.Count += 3;
Console.WriteLine($"{Name<int>.Count} {Name<string>.Count} {Name<object>.Count} {Name<Uri>.Count}");

Base worker = args.Length > 5 ? new Base() : new Derived();
Console.WriteLine($"{worker.Make<int>(5)} {worker.Make("s")} {worker.Make(new List<int> { 1 })} {worker.Make(2.5)} {worker.Make<object?>(null)}");
IMaker maker = new Derived();
Console.WriteLine($"{maker.Build<string, int>("k", 3)} {maker.Build<object, string>(1, "v")} {maker.Default<long>()}");
Func<int, string> bound = worker.Make<int>;
Func<string, string> boundShared = worker.Make<string>;
Console.WriteLine($"{bound(9)} {boundShared("d")}");

Console.WriteLine($"{Total([1, 2, 3])} {Total([1.5, 2.5])} {Total([1m, 2m])} {Total(new BigInteger[] { 1, BigInteger.Pow(2, 100) })}");
Console.WriteLine($"{Zero<Meters>()} {Add(new Meters(2), new Meters(3))} {Describe<Meters>()} {Describe<Feet>()} {DescribeMany<Feet, Meters>()}");

IEnumerable<object> covariant = new List<string> { "a", "b" };
Action<string> contravariant = (Action<object>)(o => Console.Write($"[{o}] "));
contravariant("text");
IComparer<string> comparer = new Lengths();
Console.WriteLine($"{covariant.Count()} {comparer.Compare("aaa", "b")} {covariant is IEnumerable<string>} {(object)new int[1] is uint[]} {(object)new List<int>() is IEnumerable<object>} {(object)new string[1] is IReadOnlyList<object>}");
IProducer<object> producer = new StringProducer();
Console.WriteLine($"{producer.Produce()} {((IProducer<object>)new BothProducer()).Produce()}");

Console.WriteLine(Nest<int>());
Console.WriteLine(Nest<string>());
Console.WriteLine(new Tree<int>(5, new Tree<int>(3, null, null), new Tree<int>(8, new Tree<int>(6, null, null), null)).Fold((a, l, r) => a + l + r, 0));
Console.WriteLine(new Tree<string>("m", new Tree<string>("a", null, null), null).Fold((a, l, r) => $"({l}{a}{r})", ""));

Console.WriteLine($"{Swap((1, "x"))} {Swap(("y", 2.5f))} {Pick(true, new Big(1, 2, 3, 4), default).C} {Pick(false, "a", "b")}");
Console.WriteLine($"{Same(1, 1)} {Same("a", "a")} {Same<object>(1, 1)} {Same(new Big(1, 2, 3, 4), new Big(1, 2, 3, 4))} {EqualityComparer<Big>.Default.Equals(default, new Big(0, 0, 0, 0))} {Comparer<int>.Default.Compare(3, 2)}");
Console.WriteLine($"{Kind<int>()} {Kind<int?>()} {Kind<string>()} {Kind<DayOfWeek>()} {Kind<Big>()} {Unsafe.SizeOf<Pair<byte, long>>()} {Unsafe.SizeOf<Pair<byte, byte>>()} {default(Pair<int, string>).Second is null}");
Console.WriteLine($"{Constrained(new Counter())} {ConstrainedClass(new Counter())} {Boxing(5)} {Boxing(new Counter())}");
Console.WriteLine(string.Join(' ', Repeat(3, () => new StringBuilder("sb")).Select(s => s.Append('!').ToString())));
Console.WriteLine($"{Statics<int>.Slot} {Statics<string>.Slot} {Statics<Uri>.Slot} {Shared<string>()} {Shared<Version>()}");
var list = new Linked<string>();
list.Add("1");
list.Add("2");
Console.WriteLine($"{string.Join(',', list)} {list.Convert(int.Parse).Sum()} {typeof(Linked<>.Node).Name} {list.GetType()} {typeof(Dictionary<,>).MakeGenericType(typeof(string), typeof(int)) == typeof(Dictionary<string, int>)}");
Console.WriteLine($"{new Outer<int>.Inner<string>().Say()} {new Outer<string>.Inner<string>().Say()} {Outer<double>.Create<char>()}");
Console.WriteLine(Curry<int, string, double, string>((a, b, c) => FormattableString.Invariant($"{a}{b}{c}"))(1)("two")(3.5));
var virtualCalls = new Shape<int>[] { new Square(3), new Named<int>("n", 4) };
foreach (var shape in virtualCalls)
    Console.Write($"{shape.Area()} {shape.Map(a => a + 0.5)} {shape} ");
Console.WriteLine();

static T Total<T>(T[] items) where T : INumber<T>, IAdditionOperators<T, T, T>
{
    var sum = T.Zero;
    foreach (var item in items)
        sum += item;
    return sum;
}

static T Zero<T>() where T : IUnit<T> => T.Zero;
static T Add<T>(T a, T b) where T : IUnit<T> => a + b;
static string Describe<T>() where T : IUnit<T> => T.Name + T.Symbol;
static string DescribeMany<T, U>() where T : IUnit<T> where U : IUnit<U> => Describe<T>() + Describe<U>();

static string Nest<T>() => Nest2<List<T>>() + Nest2<Pair<T, T[]>>() + Nest2<Pair<Pair<T, int>, Pair<string, T>>>();
static string Nest2<T>() => Nest3<T[]>() + Nest3<Pair<T, List<T>>>() + Nest3<Func<T, T>>();
static string Nest3<T>() => $"{typeof(T).Name}{Holder<T>.Id}{Holder<Pair<T, T>>.Id}{new List<T>().Count} ";

static (B, A) Swap<A, B>((A, B) pair) => (pair.Item2, pair.Item1);
[MethodImpl(MethodImplOptions.NoInlining)]
static T Pick<T>(bool first, T a, T b) => first ? a : b;
static bool Same<T>(T a, T b) => EqualityComparer<T>.Default.Equals(a, b);
static string Kind<T>() => $"{typeof(T).IsValueType}/{default(T) is null}/{RuntimeHelpers.IsReferenceOrContainsReferences<T>()}";
static int Constrained<T>(T value) where T : ICounter
{
    value.Increment();
    value.Increment();
    return value.Count;
}
static int ConstrainedClass<T>(T value) where T : ICounter => ((ICounter)value).Count;
static string Boxing<T>(T value) => value!.ToString() + (value is int) + (value is ICounter);
static IEnumerable<T> Repeat<T>(int n, Func<T> make) where T : class
{
    for (var i = 0; i < n; i++)
        yield return make();
}
[MethodImpl(MethodImplOptions.NoInlining)]
static string Shared<T>() where T : class => typeof(T).Name + new T[2].GetType().Name + (new List<T>() is IEnumerable<object>);
static Func<A, Func<B, Func<C, R>>> Curry<A, B, C, R>(Func<A, B, C, R> f) => a => b => c => f(a, b, c);

internal static class Name<T>
{
    public static int Count;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Of() => typeof(T).ToString().Replace("System.", "").Replace("Collections.Generic.", "");
}

internal static class Holder<T>
{
    public static readonly int Id = typeof(T).ToString().Length;
}

internal static class Statics<T>
{
    public static readonly string Slot = $"slot of {typeof(T).Name}";
    static Statics() => Console.Write($"cctor-{typeof(T).Name} ");
}

internal class Base
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public virtual string Make<T>(T value) => $"base<{typeof(T).Name}>{value}";
}

internal interface IMaker
{
    string Build<K, V>(K key, V value);
    string Default<T>() => $"default {typeof(T).Name} {default(T)}";
}

internal class Derived : Base, IMaker
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public override string Make<T>(T value) => $"derived<{typeof(T).Name}>{value}";
    public string Build<K, V>(K key, V value) => $"{typeof(K).Name}={key},{typeof(V).Name}={value}";
}

internal interface IUnit<T> : IAdditionOperators<T, T, T> where T : IUnit<T>
{
    static abstract T Zero { get; }
    static abstract string Name { get; }
    static virtual string Symbol => "?";
}

internal readonly record struct Meters(double Value) : IUnit<Meters>
{
    public static Meters Zero => new(0);
    public static string Name => "meters";
    public static string Symbol => "m";
    public static Meters operator +(Meters a, Meters b) => new(a.Value + b.Value);
}

internal sealed record Feet(double Value) : IUnit<Feet>
{
    public static Feet Zero => new(0);
    public static string Name => "feet";
    public static Feet operator +(Feet a, Feet b) => new(a.Value + b.Value);
}

internal sealed class Lengths : IComparer<object>
{
    public int Compare(object? a, object? b) => a!.ToString()!.Length - b!.ToString()!.Length;
}

internal interface IProducer<out T>
{
    T Produce();
}

internal sealed class StringProducer : IProducer<string>
{
    public string Produce() => "string";
}

internal sealed class BothProducer : IProducer<string>, IProducer<Uri>
{
    string IProducer<string>.Produce() => "first";
    Uri IProducer<Uri>.Produce() => new("x:y");
}

internal sealed class Tree<T>(T value, Tree<T>? left, Tree<T>? right)
{
    public R Fold<R>(Func<T, R, R, R> f, R seed) => f(value, left is null ? seed : left.Fold(f, seed), right is null ? seed : right.Fold(f, seed));
}

internal record struct Big(long A, long B, int C, int D);

internal struct Pair<A, B>
{
    public A First;
    public B Second;
}

internal interface ICounter
{
    int Count { get; }
    void Increment();
}

internal struct Counter : ICounter
{
    public int Count { get; private set; }
    public void Increment() => Count++;
    public override readonly string ToString() => $"counter{Count}";
}

internal sealed class Linked<T> : IEnumerable<T>
{
    internal sealed class Node(T value)
    {
        public T Value = value;
        public Node? Next;
    }

    private Node? _head, _tail;

    public void Add(T value)
    {
        var node = new Node(value);
        if (_tail is null)
            _head = _tail = node;
        else
            _tail = _tail.Next = node;
    }

    public IEnumerable<R> Convert<R>(Func<T, R> convert)
    {
        for (var node = _head; node is not null; node = node.Next)
            yield return convert(node.Value);
    }

    public IEnumerator<T> GetEnumerator() => Convert(v => v).GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class Outer<T>
{
    internal sealed class Inner<U>
    {
        public string Say() => $"{typeof(T).Name}+{typeof(U).Name}";
    }

    public static string Create<V>() => new Inner<V>().Say();
}

internal abstract class Shape<T>
{
    public abstract T Area();
    public virtual string Map<R>(Func<T, R> f) => FormattableString.Invariant($"{f(Area())}");
}

internal sealed class Square(int side) : Shape<int>
{
    public override int Area() => side * side;
    public override string ToString() => "square";
}

internal sealed class Named<T>(string name, T area) : Shape<T>
{
    public override T Area() => area;
    public override string Map<R>(Func<T, R> f) => name + base.Map(f);
}
