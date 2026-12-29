// Программа для проверки: в каждом методе своя причина, по которой правка может задеть чужой код.
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

Console.WriteLine(Small.Twice(args.Length + 3));
Console.WriteLine(Large.Checksum(args.Length + 100));
Console.WriteLine(Switches.Enabled ? Large.Text(1) : Large.Text(2));
Shape[] shapes = [new Square(2), new Circle(3)];
Console.WriteLine(shapes.Sum(s => s.Area()));
Console.WriteLine(Shape.Describe(shapes[args.Length]));
Console.WriteLine(new Box<int>(5).Show() + new Box<string>("five").Show());
Console.WriteLine(Table.Primes[args.Length] + Table.Name);
Console.WriteLine(Reflect.Names(typeof(Square)));
Console.WriteLine(await Later.Load(args.Length));
Console.WriteLine(Safe.Parse(args.Length > 0 ? args[0] : "12"));
foreach (var item in Later.Items(3))
    Console.WriteLine(item);
Console.WriteLine(Guard.Positive(args.Length + 1));
Console.WriteLine(Prices.WithTax(args.Length + 100) + " " + Prices.Total([1, 2, args.Length]));
Console.WriteLine(Shared.First(new[] { "a", "b" }) + Shared.First(new object[] { 1, 2 }));

internal static class Small
{
    public static int Twice(int value) => value * 2;
}

internal static class Switches
{
    public static bool Enabled => false;
}

internal static class Large
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Checksum(int count)
    {
        var sum = 17;
        for (var i = 0; i < count; i++)
            sum = sum * 31 + i;
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Text(int number) => number switch
    {
        1 => "enabled",
        2 => "disabled",
        _ => "unknown " + number,
    };
}

internal abstract class Shape
{
    public abstract double Area();
    public virtual string Title => "shape";
    public static string Describe(Shape shape) => shape.Title + " " + shape.Area();
}

internal class Square(double side) : Shape
{
    public override double Area() => side * side;
    public override string Title => "square";
}

internal sealed class Circle(double radius) : Shape
{
    public override double Area() => 3 * radius * radius;
}

internal sealed class Box<T>(T value)
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public string Show() => "[" + value + "]";
}

internal static class Table
{
    public static readonly int[] Primes = [2, 3, 5, 7];
    public static readonly string Name = "prime";
}

internal static class Reflect
{
    public static string Names([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type type) =>
        string.Join(',', type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name).Order());
}

internal static class Later
{
    public static async Task<int> Load(int start)
    {
        await Task.Yield();
        return start + 40;
    }

    public static IEnumerable<string> Items(int count)
    {
        for (var i = 0; i < count; i++)
            yield return "item " + i;
    }
}

internal static class Safe
{
    public static int Parse(string text)
    {
        try
        {
            return int.Parse(text);
        }
        catch (FormatException)
        {
            return -1;
        }
    }
}

internal static class Guard
{
    public static int Positive(int value)
    {
        if (value < 0)
            Fail(value);
        return value;
    }

    // Вызывающий метод знает, что отсюда не возвращаются, и не держит кода после вызова.
    private static void Fail(int value) => throw new ArgumentOutOfRangeException(nameof(value), "negative");
}

internal static class Shared
{
    // Один код на все ссылочные типы.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string First<T>(T[] items) where T : class => typeof(T).Name + " " + items[0];
}
