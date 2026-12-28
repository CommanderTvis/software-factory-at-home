// Язык: сопоставление с образцом, switch, записи, итераторы, индексаторы, операторы, using, goto, кортежи, строковые литералы, порядок вычислений.
using System.Collections;
using System.Runtime.CompilerServices;

object?[] things = [1, -5, 3.5, "text", "", null, 'c', new int[] { 1, 2, 3 }, new Point(1, 2), new Point(0, 9), new Employee("Ann", 5, null), new Employee("Bob", 1, new Employee("Ann", 5, null)), DayOfWeek.Friday, 10_000_000_000, (1, "t"), new List<int> { 7 }, true, 200];
foreach (var thing in things)
    Console.Write(Describe(thing) + "; ");
Console.WriteLine();
for (var i = -2; i < 20; i++)
    Console.Write($"{Dense(i)},{Sparse(i * 1000)},{Text(i switch { 0 => "alpha", 1 => "beta", 2 => "gamma", 3 => "delta", 4 => "epsilon", 5 => "zeta", 6 => "eta", 7 => "theta", _ => "other" })} ");
Console.WriteLine();
foreach (int[] list in (int[][])[[], [1], [1, 2], [1, 2, 3], [9, 0, 0, 9]])
    Console.Write(list switch { [] => "empty ", [var only] => $"one{only} ", [1, .., 3] => "1..3 ", [var head, .. var rest] => $"{head}+{rest.Length} " });
Console.WriteLine();

var point = new Point(3, 4);
var moved = point with { Y = 40 };
var (x, y) = moved;
Console.WriteLine($"{point} {moved} {x + y} {point == new Point(3, 4)} {point.GetHashCode() == new Point(3, 4).GetHashCode()} {point.Equals((object)moved)}");
var boss = new Employee("Eve", 9, null);
var worker = new Manager("Joe", 3, boss, 4);
Employee copied = worker with { Age = 4 };
Console.WriteLine($"{copied} {copied.Equals(worker)} {copied is Manager { Reports: > 3, Boss.Name: ['E', ..] }} {worker == new Manager("Joe", 3, boss, 4)}");

Console.WriteLine(string.Join(' ', Numbers(20).Where(n => n % 3 == 0)));
using (var walk = Numbers(100).GetEnumerator())
{
    walk.MoveNext();
    walk.MoveNext();
    Console.WriteLine(walk.Current);
}
var tree = new Tree { 5, 2, 8, 1, 9, 3 };
Console.WriteLine($"{string.Join(' ', tree)} {tree[2]} {tree[^1]} {tree["max"]}");
Money a = 5, b = new(2.5m);
Console.WriteLine($"{a + b} {a - b} {-a} {a * 3} {a > b} {(decimal)a} {(a ? "rich" : "poor")} {a++} {a} {b == new Money(2.5m)}");
checked
{
    var c = new Money(1);
    c += 4;
    Console.WriteLine(c);
}

var order = new StringBuilder();
int Side(int n)
{
    order.Append(n).Append(' ');
    return n;
}
var cells = new int[10];
cells[Side(1)] = Side(2) + Side(3) * Side(4);
cells[Side(5)] += Side(6);
Three(Side(7), c: Side(8), b: Side(9));
var flag = Side(0) > 0 && Side(99) > 0 || Side(10) > 0;
int? maybe = null;
maybe ??= Side(11);
Console.WriteLine($"{order}{flag} {maybe} {cells[1]} {cells[5]}");
var index = 0;
var post = new int[4];
post[index++] = index++;
post[index] = index = 3;
index += index++ + ++index;
Console.WriteLine($"{string.Join(' ', post)} {index}");

using (new Scope("outer"))
using (new Scope("inner"))
    Console.Write("body ");
Console.WriteLine();
var tries = 0;
again:
if (++tries < 5)
    goto again;
for (var i = 0; ; i++)
{
    for (var j = 0; j < 10; j++)
    {
        if (i * j == 42)
        {
            Console.WriteLine($"{tries} {i} {j}");
            goto done;
        }
        if (j > i)
            break;
    }
}
done:
(int Left, string Right) tuple = (1, "r");
(tuple.Left, tuple.Right) = (tuple.Right.Length + 1, tuple.Left.ToString());
Console.WriteLine($"{tuple} {(1, 2) == (1, 2)} {(1, (2, 3)).Item2.Item2} {Swapped((1, 2, 3, 4, 5, 6, 7, 8, 9))}");
Console.WriteLine($$"""
    raw "quoted" {{tries}}
      indented {braces}
    """);
Console.WriteLine($"{Params(1, 2, 3)} {Params()} {ParamsSpan(4, 5)} {Optional(b: 3)} {Caller()} {nameof(Tree.Add)} {sizeof(decimal)} {default(Point) is { X: 0 }} {unchecked((byte)-1)} {5 / 2 * 2.0} {'a' + 1} {(char)('a' + 1)} {1 << 33} {-7 / 2} {-7 % 3} {7 >> 1}");
Default holder = new();
Console.WriteLine($"{((IDefault)holder).Hello()} {((IDefault)new Overriding()).Hello()} {IDefault.Shared}");
Console.WriteLine($"{Initial.Order}");
var bag = new Dictionary<string, int[]> { ["k"] = [1, 2], ["m"] = [.. cells[..2], 100] };
bag["k"][^1]++;
Console.WriteLine($"{string.Join(',', bag["k"])} {string.Join(',', bag["m"])}");
Console.WriteLine($"{Ackermann(2, 9)} {Collatz(27)} {Primes(1000)} {Matrix(20):F4} {Hanoi(12)} {Queens(6)}");

static string Describe(object? thing) => thing switch
{
    null => "null",
    int n and > 0 and < 100 => $"small {n}",
    int n when n < 0 => "negative",
    int => "big int",
    double d => FormattableString.Invariant($"double {d}"),
    string { Length: 0 } => "empty string",
    string s => $"string {s}",
    char and (>= 'a' and <= 'z') => "letter",
    int[] { Length: var length } => $"array {length}",
    Point { X: 0, Y: var y } => $"on axis {y}",
    Point(var x, _) => $"point {x}",
    Employee { Boss.Name: "Ann" } => "works for Ann",
    Employee e => e.Name,
    DayOfWeek.Friday or DayOfWeek.Saturday => "weekend soon",
    long and > int.MaxValue => "long",
    ITuple { Length: 2 } t => $"tuple {t[1]}",
    IList { Count: 1 } => "list",
    not false => "true or so",
    _ => "?",
};

[MethodImpl(MethodImplOptions.NoInlining)]
static int Dense(int n)
{
    switch (n)
    {
        case 0: return 10;
        case 1:
        case 2: return 20;
        case 3: goto case 0;
        case 4: return 40;
        case 5: return 50;
        case 7: return 70;
        case 8: goto default;
        case 9: return 90;
        default: return -1;
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static string Sparse(int n) => n switch { 0 => "z", 1000 => "1k", 5000 => "5k", 7000 => "7k", 11000 => "11k", 1000000 => "1m", < 0 => "neg", _ => "-" };

[MethodImpl(MethodImplOptions.NoInlining)]
static int Text(string s) => s switch { "alpha" => 1, "beta" => 2, "gamma" => 3, "delta" => 4, "epsilon" => 5, "zeta" => 6, "eta" => 7, "theta" => 8, _ => 0 };

static IEnumerable<int> Numbers(int n)
{
    try
    {
        for (var i = 0; i < n; i++)
        {
            if (i == 13)
                yield break;
            yield return i;
        }
    }
    finally
    {
        Console.Write("[end] ");
    }
}

static void Three(int a, int b, int c) { }
static (int, int) Swapped((int, int, int, int, int, int, int, int, int) t) => (t.Item9, t.Item1);
static int Params(params int[] n) => n.Length * 100 + n.Sum();
static int ParamsSpan(params ReadOnlySpan<int> n) => n.Length * 100 + n[^1];
static string Optional(int a = 1, int b = 2, string c = "d") => $"{a}{b}{c}";
static string Caller([CallerMemberName] string member = "", [CallerLineNumber] int line = 0) => member.Length > 0 ? line > 100 ? "far" : "near" : "";
static int Ackermann(int m, int n) => m == 0 ? n + 1 : n == 0 ? Ackermann(m - 1, 1) : Ackermann(m - 1, Ackermann(m, n - 1));
static int Collatz(long n)
{
    var steps = 0;
    while (n != 1)
    {
        n = (n & 1) == 0 ? n >> 1 : 3 * n + 1;
        steps++;
    }
    return steps;
}
static int Primes(int limit)
{
    var composite = new bool[limit + 1];
    var count = 0;
    for (var i = 2; i <= limit; i++)
    {
        if (composite[i])
            continue;
        count++;
        for (var j = i * i; j <= limit; j += i)
            composite[j] = true;
    }
    return count;
}
static double Matrix(int n)
{
    double[,] a = new double[n, n], b = new double[n, n];
    double trace = 0;
    for (var i = 0; i < n; i++)
        for (var j = 0; j < n; j++)
        {
            a[i, j] = 1.0 / (i + j + 1);
            b[i, j] = i - j * 0.5;
        }
    for (var i = 0; i < n; i++)
        for (var k = 0; k < n; k++)
            trace += a[i, k] * b[k, i];
    return trace;
}
static int Hanoi(int n, int from = 1, int to = 3) => n == 0 ? 0 : Hanoi(n - 1, from, 6 - from - to) + 1 + Hanoi(n - 1, 6 - from - to, to);
static int Queens(int n, int row = 0, int columns = 0, int left = 0, int right = 0)
{
    if (row == n)
        return 1;
    var count = 0;
    for (var free = ((1 << n) - 1) & ~(columns | left | right); free != 0; free &= free - 1)
    {
        var bit = free & -free;
        count += Queens(n, row + 1, columns | bit, (left | bit) << 1, (right | bit) >> 1);
    }
    return count;
}

internal readonly record struct Point(int X, int Y);
internal record Employee(string Name, int Age, Employee? Boss);
internal sealed record Manager(string Name, int Age, Employee? Boss, int Reports) : Employee(Name, Age, Boss);

internal sealed class Tree : IEnumerable<int>
{
    private sealed class Node(int value)
    {
        public readonly int Value = value;
        public Node? Left, Right;
    }

    private Node? _root;
    public int Count { get; private set; }

    public void Add(int value)
    {
        ref var place = ref _root;
        while (place is not null)
            place = ref value < place.Value ? ref place.Left : ref place.Right;
        place = new Node(value);
        Count++;
    }

    public int this[int index] => this.ElementAt(index);
    public int this[string what] => what == "max" ? this.Max() : throw new ArgumentException(what);

    public IEnumerator<int> GetEnumerator() => Walk(_root).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private static IEnumerable<int> Walk(Node? node)
    {
        if (node is null)
            yield break;
        foreach (var value in Walk(node.Left))
            yield return value;
        yield return node.Value;
        foreach (var value in Walk(node.Right))
            yield return value;
    }
}

internal readonly struct Money(decimal amount) : IEquatable<Money>
{
    private readonly decimal _amount = amount;
    public static implicit operator Money(int n) => new(n);
    public static explicit operator decimal(Money m) => m._amount;
    public static Money operator +(Money a, Money b) => new(a._amount + b._amount);
    public static Money operator checked +(Money a, Money b) => new(a._amount + b._amount + 1000);
    public static Money operator -(Money a, Money b) => new(a._amount - b._amount);
    public static Money operator -(Money a) => new(-a._amount);
    public static Money operator *(Money a, int n) => new(a._amount * n);
    public static Money operator ++(Money a) => new(a._amount + 1);
    public static bool operator >(Money a, Money b) => a._amount > b._amount;
    public static bool operator <(Money a, Money b) => a._amount < b._amount;
    public static bool operator ==(Money a, Money b) => a._amount == b._amount;
    public static bool operator !=(Money a, Money b) => !(a == b);
    public static bool operator true(Money a) => a._amount > 0;
    public static bool operator false(Money a) => a._amount <= 0;
    public bool Equals(Money other) => this == other;
    public override bool Equals(object? other) => other is Money m && this == m;
    public override int GetHashCode() => _amount.GetHashCode();
    public override string ToString() => "$" + _amount.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

internal sealed class Scope : IDisposable
{
    private readonly string _name;
    public Scope(string name) => Console.Write($"open-{_name = name} ");
    public void Dispose() => Console.Write($"close-{_name} ");
}

internal interface IDefault
{
    static int Shared = 12;
    string Hello() => $"default {Private()}";
    private string Private() => GetType().Name;
}

internal sealed class Default : IDefault;

internal sealed class Overriding : IDefault
{
    string IDefault.Hello() => "overridden";
}

internal static class Initial
{
    private static readonly StringBuilder s_log = new();
    private static readonly int s_first = Note(1);
    private static readonly int s_second = Note(2);
    public static string Order = $"{s_log}{s_first}{s_second}";
    private static int Note(int n)
    {
        s_log.Append($"init{n} ");
        return n;
    }
}
