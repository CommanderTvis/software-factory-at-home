// __makeref, __reftype, __refvalue и массивы с начальными данными, чью длину видно только при запуске.
using System.Globalization;
using System.Runtime.CompilerServices;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

int number = 5;
TypedReference r = __makeref(number);
Console.WriteLine($"{__reftype(r)} {__refvalue(r, int)}");
__refvalue(r, int) = 7;
Console.WriteLine(number);
string text = "abc";
TypedReference s = __makeref(text);
__refvalue(s, string) += "d";
GC.Collect();
Console.WriteLine($"{__reftype(s)} {__refvalue(s, string)} {text}");
Console.WriteLine($"{Refs.Try(s)} {Refs.Try(r)}");

var box = new Box { Value = 1.5, Name = "box", Point = new Point(3, 4) };
Refs.Fill(__makeref(box.Value), 2.25);
Refs.Fill(__makeref(box.Name), "renamed");
Refs.Fill(__makeref(box.Point), new Point(8, 9));
Console.WriteLine($"{box.Value:R} {box.Name} {box.Point}");
var items = new string[3];
for (int i = 0; i < items.Length; i++)
    Refs.Fill(__makeref(items[i]), "item" + i);
Console.WriteLine(string.Join(",", items));
Console.WriteLine($"{Refs.Kind("x")} {Refs.Kind(1)} {Refs.Kind(new List<string>())} {Refs.Kind(new Point(1, 2))}");
Console.WriteLine($"{Refs.Read<string>("shared")} {Refs.Read(12)} {Refs.Read<object>("other")}");
Console.WriteLine(Refs.Many(1, 2, 3, 4, 5, __makeref(number), 6));
Console.WriteLine(Refs.Moves(new Holder { Text = "moved" }));
try { Refs.Wrong(__makeref(text)); }
catch (InvalidCastException e) { Console.WriteLine(e); }
Console.WriteLine($"{TypedReference.ToObject(__makeref(number))} {TypedReference.GetTargetType(s)}");
try { Console.WriteLine(__reftype(default(TypedReference)) is null); }
catch (Exception e) { Console.WriteLine(e.GetType().Name); }

Console.WriteLine(Tables.Sum(Tables.Flat()));
Console.WriteLine(Tables.Sum(Tables.Square()));
Console.WriteLine(Tables.Sum(Tables.Cube()));
Console.WriteLine(string.Join(",", Tables.Letters().Cast<char>()));
Console.WriteLine(string.Join(",", Tables.Colors().Cast<ConsoleColor>()));
Console.WriteLine(string.Join(",", Tables.Doubles().Cast<double>().Select(d => d.ToString("R"))));

record struct Point(int X, int Y);

class Box
{
    public double Value;
    public string Name = "";
    public Point Point;
}

class Holder { public string Text = ""; }

static class Refs
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Fill<T>(TypedReference to, T value) => __refvalue(to, T) = value;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Kind<T>(T value) => __reftype(__makeref(value)).ToString();

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static T Read<T>(T value)
    {
        TypedReference r = __makeref(value);
        return __refvalue(r, T);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Try(TypedReference r)
    {
        try { return __refvalue(r, string); }
        catch (InvalidCastException) { return "not a string"; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Wrong(TypedReference r) => __refvalue(r, int);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Many(int a, int b, int c, int d, int e, TypedReference onStack, int f) => a + b + c + d + e + f + __refvalue(onStack, int);

    // Объект держит только сама ссылка, и он при этом переезжает.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Moves(Holder holder)
    {
        TypedReference r = __makeref(holder.Text);
        holder = null!;
        for (int i = 0; i < 3; i++)
        {
            GC.KeepAlive(new byte[1000]);
            GC.Collect();
        }
        return __refvalue(r, string);
    }
}

static class Tables
{
    public static int[] Flat() => [1, 2, 3, 4, 5, 6, 7, 8, 9];
    public static int[,] Square() => new[,] { { 1, 2, 3 }, { 4, 5, 6 }, { 7, 8, 9 } };
    public static int[,,] Cube() => new[,,] { { { 1, 2 }, { 3, 4 } }, { { 5, 6 }, { 7, 8 } } };
    public static char[,] Letters() => new[,] { { 'a', 'b', 'c', 'd' }, { 'e', 'f', 'g', 'h' } };
    public static ConsoleColor[,] Colors() => new[,] { { ConsoleColor.Red, ConsoleColor.Blue, ConsoleColor.Green }, { ConsoleColor.Cyan, ConsoleColor.Gray, ConsoleColor.White } };
    public static double[,] Doubles() => new[,] { { 1.5, 2.5, 3.5 }, { 4.25, 5.125, -0.0 } };

    public static string Sum(Array a)
    {
        long sum = 0;
        foreach (int v in a)
            sum = sum * 3 + v;
        return $"{a.Rank} {a.Length} {sum}";
    }
}
