// Параллельные перестановки значений: кольца целых, дробных и векторов длиннее набора регистров, обмен аргументов, константы среди них.
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
foreach (int count in new[] { 0, 1, 2, 3, 4, 5, 7, 16, 35, 100 })
{
    Console.WriteLine($"Doubles2 {count} {Rings.Doubles2(count % 3, count):R}");
    Console.WriteLine($"Doubles3 {count} {Rings.Doubles3(count % 3, count):R}");
    Console.WriteLine($"Doubles8 {count} {Rings.Doubles8(count % 3, count):R}");
    Console.WriteLine($"Doubles14 {count} {Rings.Doubles14(count % 3, count):R}");
    Console.WriteLine($"Doubles15 {count} {Rings.Doubles15(count % 3, count):R}");
    Console.WriteLine($"Doubles16 {count} {Rings.Doubles16(count % 3, count):R}");
    Console.WriteLine($"Doubles17 {count} {Rings.Doubles17(count % 3, count):R}");
    Console.WriteLine($"Doubles24 {count} {Rings.Doubles24(count % 3, count):R}");
    Console.WriteLine($"Doubles33 {count} {Rings.Doubles33(count % 3, count):R}");
    Console.WriteLine($"Floats3 {count} {Rings.Floats3(count % 3, count):R}");
    Console.WriteLine($"Floats15 {count} {Rings.Floats15(count % 3, count):R}");
    Console.WriteLine($"Floats16 {count} {Rings.Floats16(count % 3, count):R}");
    Console.WriteLine($"Floats17 {count} {Rings.Floats17(count % 3, count):R}");
    Console.WriteLine($"Floats24 {count} {Rings.Floats24(count % 3, count):R}");
    Console.WriteLine($"Ints2 {count} {Rings.Ints2(count % 3, count)}");
    Console.WriteLine($"Ints3 {count} {Rings.Ints3(count % 3, count)}");
    Console.WriteLine($"Ints8 {count} {Rings.Ints8(count % 3, count)}");
    Console.WriteLine($"Ints12 {count} {Rings.Ints12(count % 3, count)}");
    Console.WriteLine($"Ints13 {count} {Rings.Ints13(count % 3, count)}");
    Console.WriteLine($"Ints14 {count} {Rings.Ints14(count % 3, count)}");
    Console.WriteLine($"Ints15 {count} {Rings.Ints15(count % 3, count)}");
    Console.WriteLine($"Ints16 {count} {Rings.Ints16(count % 3, count)}");
    Console.WriteLine($"Ints17 {count} {Rings.Ints17(count % 3, count)}");
    Console.WriteLine($"Ints24 {count} {Rings.Ints24(count % 3, count)}");
    Console.WriteLine($"Longs3 {count} {Rings.Longs3(count % 3, count)}");
    Console.WriteLine($"Longs13 {count} {Rings.Longs13(count % 3, count)}");
    Console.WriteLine($"Longs14 {count} {Rings.Longs14(count % 3, count)}");
    Console.WriteLine($"Longs15 {count} {Rings.Longs15(count % 3, count)}");
    Console.WriteLine($"Longs16 {count} {Rings.Longs16(count % 3, count)}");
    Console.WriteLine($"Longs24 {count} {Rings.Longs24(count % 3, count)}");
    Console.WriteLine($"DoublesMixed4 {count} {Rings.DoublesMixed4(count % 3, count):R}");
    Console.WriteLine($"DoublesMixed16 {count} {Rings.DoublesMixed16(count % 3, count):R}");
    Console.WriteLine($"DoublesMixed20 {count} {Rings.DoublesMixed20(count % 3, count):R}");
    Console.WriteLine($"DoublesConst4 {count} {Rings.DoublesConst4(count % 3, count):R}");
    Console.WriteLine($"DoublesConst14 {count} {Rings.DoublesConst14(count % 3, count):R}");
    Console.WriteLine($"DoublesConst17 {count} {Rings.DoublesConst17(count % 3, count):R}");
    Console.WriteLine($"DoublesConst20 {count} {Rings.DoublesConst20(count % 3, count):R}");
    Console.WriteLine($"LongsConst4 {count} {Rings.LongsConst4(count % 3, count)}");
    Console.WriteLine($"LongsConst12 {count} {Rings.LongsConst12(count % 3, count)}");
    Console.WriteLine($"LongsConst15 {count} {Rings.LongsConst15(count % 3, count)}");
    Console.WriteLine($"LongsConst20 {count} {Rings.LongsConst20(count % 3, count)}");
    Console.WriteLine($"DoublesAll17 {count} {Rings.DoublesAll17(count % 3, count):R}");
    Console.WriteLine($"DoublesAll20 {count} {Rings.DoublesAll20(count % 3, count):R}");
    Console.WriteLine($"DoublesCall4 {count} {Rings.DoublesCall4(count % 3, count):R}");
    Console.WriteLine($"DoublesCall16 {count} {Rings.DoublesCall16(count % 3, count):R}");
    Console.WriteLine($"DoublesCall20 {count} {Rings.DoublesCall20(count % 3, count):R}");
    Console.WriteLine($"IntsCall4 {count} {Rings.IntsCall4(count % 3, count)}");
    Console.WriteLine($"IntsCall14 {count} {Rings.IntsCall14(count % 3, count)}");
    Console.WriteLine($"Vectors {count} {Vectors(count)}");
    Console.WriteLine($"Swap {count} {Swap(1, 2, 3, 4, 5, 6, 1.5, 2.5, 3.5, 4.5, 5.5, 6.5, 7.5, 8.5, count):R}");
}
Console.WriteLine(Program.Touched);

[MethodImpl(MethodImplOptions.NoInlining)]
static string Vectors(int count)
{
    Vector128<int> v0 = Vector128.Create(0, count, 0, -1);
    Vector128<int> v1 = Vector128.Create(1, count, 3, -2);
    Vector128<int> v2 = Vector128.Create(2, count, 6, -3);
    Vector128<int> v3 = Vector128.Create(3, count, 9, -4);
    Vector128<int> v4 = Vector128.Create(4, count, 12, -5);
    Vector128<int> v5 = Vector128.Create(5, count, 15, -6);
    Vector128<int> v6 = Vector128.Create(6, count, 18, -7);
    Vector128<int> v7 = Vector128.Create(7, count, 21, -8);
    Vector128<int> v8 = Vector128.Create(8, count, 24, -9);
    Vector128<int> v9 = Vector128.Create(9, count, 27, -10);
    Vector128<int> v10 = Vector128.Create(10, count, 30, -11);
    Vector128<int> v11 = Vector128.Create(11, count, 33, -12);
    Vector128<int> v12 = Vector128.Create(12, count, 36, -13);
    Vector128<int> v13 = Vector128.Create(13, count, 39, -14);
    Vector128<int> v14 = Vector128.Create(14, count, 42, -15);
    Vector128<int> v15 = Vector128.Create(15, count, 45, -16);
    Vector128<int> v16 = Vector128.Create(16, count, 48, -17);
    Vector128<int> v17 = Vector128.Create(17, count, 51, -18);
    Vector128<int> v18 = Vector128.Create(18, count, 54, -19);
    Vector128<int> v19 = Vector128.Create(19, count, 57, -20);
    Vector128<int> total = default;
    for (int i = 0; i < count; i++)
    {
        Vector128<int> first = v0;
        v0 = v1;
        v1 = v2;
        v2 = v3;
        v3 = v4;
        v4 = v5;
        v5 = v6;
        v6 = v7;
        v7 = v8;
        v8 = v9;
        v9 = v10;
        v10 = v11;
        v11 = v12;
        v12 = v13;
        v13 = v14;
        v14 = v15;
        v15 = v16;
        v16 = v17;
        v17 = v18;
        v18 = v19;
        v19 = first;
        total = total * 3 + v0;
    }
    return $"{total} {v0} {v1} {v2} {v3} {v4} {v5} {v6} {v7} {v8} {v9} {v10} {v11} {v12} {v13} {v14} {v15} {v16} {v17} {v18} {v19}";
}

// Аргументы меняются местами при вызове самого себя: перестановка идёт по регистрам соглашения и по стеку.
[MethodImpl(MethodImplOptions.NoInlining)]
static double Swap(int a, int b, int c, int d, int e, int f, double p, double q, double r, double s, double t, double u, double v, double w, int left) =>
    left == 0 ? a + b * 2 + c * 3 + d * 4 + e * 5 + f * 6 + p * 7 + q * 8 + r * 9 + s * 10 + t * 11 + u * 12 + v * 13 + w * 14
        : Swap(b, a, d, e, f, c, q, r, s, t, u, v, w, p, left - 1) + 1;

public static partial class Program
{
    public static long Touched;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Touch(int i) => Touched += i;
}
