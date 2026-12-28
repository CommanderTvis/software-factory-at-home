// Делегаты: замыкания, цепочки, открытые и закрытые, над структурами и статическими методами, указатели на функции, события.
using System.Runtime.CompilerServices;

var makers = new List<Func<int>>();
for (var i = 0; i < 3; i++)
{
    var copy = i;
    makers.Add(() => copy++ * 10 + i);
}
Console.WriteLine(string.Join(' ', makers.Select(m => m())) + " " + string.Join(' ', makers.Select(m => m())));

Func<int, int> chain = null!;
chain += x => { Console.Write($"a{x} "); return 1; };
Func<int, int> second = x => { Console.Write($"b{x} "); return 2; };
chain += second;
chain += Static;
Console.WriteLine($"{chain(5)} {chain.GetInvocationList().Length}");
chain -= second;
Console.WriteLine($"{chain(6)} {(chain - chain) is null} {chain == second} {second.Equals(second)} {new Func<int, int>(Static) == new Func<int, int>(Static)}");
Action failing = () => Console.Write("one ");
failing += () => throw new InvalidOperationException("two");
failing += () => Console.Write("three ");
try
{
    failing();
}
catch (InvalidOperationException e)
{
    Console.WriteLine(e.Message);
}

var counter = new Counter { Value = 5 };
Func<int> boxed = counter.Next;
Console.WriteLine($"{boxed()} {boxed()} {counter.Value}");
Animal animal = new Dog();
Func<string> speak = animal.Speak;
Func<string, string> extension = "text".Twice;
Func<string, int> unbound = (Func<string, int>)Delegate.CreateDelegate(typeof(Func<string, int>), typeof(string).GetProperty("Length")!.GetMethod!);
Console.WriteLine($"{speak()} {extension("+")} {unbound("12345")} {((IAnimal)animal).Name()} {new Func<string>(((IAnimal)animal).Name)()}");
Func<int, long, double, string, byte, float, short, object, int, int, string> many = (a, b, c, d, e, f, g, h, i, j) => FormattableString.Invariant($"{a}{b}{c}{d}{e}{f}{g}{h}{i}{j}");
Console.WriteLine(many(1, 2, 3.5, "s", 4, 5.5f, 6, 'c', 7, 8));
Wide wide = new Holder(3).Sum;
Console.WriteLine(wide(new Large(1, 2, 3, 4, 5), 1.5, new Small(6, 7), out var count) + " " + count);
Modify modify = (ref int x, in int y) => ref Add(ref x, y);
var target = 1;
modify(ref target, 5) *= 2;
Console.WriteLine(target);

var source = new Source();
EventHandler<int> first = (_, n) => Console.Write($"first{n} ");
source.Changed += first;
source.Changed += (sender, n) => Console.Write($"second{n}{sender!.GetType().Name} ");
source.Raise(1);
source.Changed -= first;
source.Raise(2);
Console.WriteLine();
Console.WriteLine($"{Compose<int, string, int>(x => new string('x', x), s => s.Length + 1)(4)} {Fix<int, long>(self => n => n <= 1 ? 1 : n * self(n - 1))(15)}");
var expensive = Memo((int n) => { Console.Write("miss "); return n * n; });
Console.WriteLine($"{expensive(3)} {expensive(3)} {expensive(4)}");
Console.WriteLine($"{((Func<object>)(() => "covariant"))()} {chain.Method.Name.Length > 0} {boxed.Target is Counter} {new Func<int, int>(Static).Target is null}");
unsafe
{
    delegate*<ref int, void> bump = &Bump;
    bump(ref target);
    delegate* unmanaged<int, int> native = &Native;
    // Только над значениями: у обобщённого метода над ссылочными типами код общий, адрес такого метода указывает на пару «код и словарь»,
    // и опубликованный ILC при оптимизации переходит по нему как по коду. Программа падает с SIGSEGV в __fatpointer_...Pair.
    delegate*<int, long, string> generic = &Pair<int, long>;
    Console.WriteLine($"{target} {native(20)} {generic(5, 1)} {((delegate*<int, int>)&Static)(3)}");
}
IEnumerable<int> Lazy(int n)
{
    Console.Write("started ");
    for (var i = 0; i < n; i++)
        yield return Captured(i);
    int Captured(int x) => x + target;
}
var lazy = Lazy(3);
Console.Write("before ");
Console.WriteLine(string.Join(' ', lazy));

[MethodImpl(MethodImplOptions.NoInlining)]
static int Static(int x)
{
    Console.Write($"s{x} ");
    return 3;
}
static ref int Add(ref int x, int y)
{
    x += y;
    return ref x;
}
static void Bump(ref int x) => x++;
[System.Runtime.InteropServices.UnmanagedCallersOnly]
static int Native(int x) => x + 1;
static string Pair<A, B>(A a, B b) => $"{typeof(A).Name}{a}{typeof(B).Name}{b}";
static Func<A, C> Compose<A, B, C>(Func<A, B> f, Func<B, C> g) => x => g(f(x));
static Func<A, R> Fix<A, R>(Func<Func<A, R>, Func<A, R>> f) => x => f(Fix(f))(x);
static Func<A, R> Memo<A, R>(Func<A, R> f) where A : notnull
{
    var known = new Dictionary<A, R>();
    return x => known.TryGetValue(x, out var r) ? r : known[x] = f(x);
}

internal delegate string Wide(Large large, double x, Small small, out int count);
internal delegate ref int Modify(ref int x, in int y);
internal readonly record struct Large(long A, long B, long C, long D, long E);
internal readonly record struct Small(int A, int B);

internal struct Counter
{
    public int Value;
    public int Next() => ++Value;
}

internal interface IAnimal
{
    string Name() => "default";
}

internal class Animal : IAnimal
{
    public virtual string Speak() => "...";
}

internal sealed class Dog : Animal
{
    public override string Speak() => "woof";
}

internal sealed class Holder(int factor)
{
    public string Sum(Large large, double x, Small small, out int count)
    {
        count = factor;
        return FormattableString.Invariant($"{(large.A + large.E) * factor + small.B} {x}");
    }
}

internal sealed class Source
{
    public event EventHandler<int>? Changed;
    public void Raise(int n) => Changed?.Invoke(this, n);
}

internal static class Extensions
{
    public static string Twice(this string text, string between) => text + between + text;
}
