// Структуры всех размеров и смесей полей: параметры, возврат, поля, массивы, виртуальные вызовы, делегаты, async, упаковка. Порождающий код проходит по каждой одним путём.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

long hash = 17;
Go(new A1 { A = 1 }, new A1 { A = 200 });
Go(new A2 { A = -1, B = 2 }, new A2 { A = 3, B = -4 });
Go(new A3 { A = 1, B = 2, C = 3 }, new A3 { C = 9 });
Go(new A5 { A = 1, B = 2 }, new A5 { A = 255, B = -1 });
Go(new A8 { A = 1.5f, B = 2 }, new A8 { A = -0f, B = int.MinValue });
Go(new A12 { A = 1, B = 2, C = 3 }, new A12 { A = float.NaN, B = 1, C = 0 });
Go(new A16 { A = 1, B = 2.5 }, new A16 { A = -1, B = double.MaxValue });
Go(new B16 { A = 1.5, B = 2 }, new B16 { A = 0, B = long.MinValue });
Go(new R8 { A = "ref" }, new R8 { A = null });
Go(new R16 { A = "x", B = 5 }, new R16 { A = "y", B = -5 });
Go(new Q16 { A = 5, B = "x" }, new Q16 { A = -5, B = "yy" });
Go(new R16D { A = "x", B = 5.5 }, new R16D { A = "y", B = -5 });
Go(new R24 { A = "x", B = "y", C = 7 }, new R24 { A = "q", B = null, C = 1 });
Go(new L40 { A = 1, B = 2, C = "s", D = 3.5, E = 4 }, new L40 { E = 9 });
Go(new D32 { A = 1, B = 2, C = 3, D = 4 }, new D32 { D = -4 });
Go(new V16 { A = Vector128.Create(1, 2, 3, 4) }, new V16 { A = Vector128.Create(-1) });
Go(new V24 { A = Vector128.Create(1, 2, 3, 4), B = 5 }, new V24 { B = 9 });
Go(new Empty(), new Empty());
Go(new N9 { A = new A3 { A = 1, B = 2, C = 3 }, B = new A5 { A = 4, B = 5 } }, new N9());
Go<(byte, double, string)>((1, 2.5, "t"), (3, 4.5, "u"));
Go<(int, (long, float), bool)>((1, (2, 3.5f), true), default);
Go<int?>(5, null);
Go<(string?, int?)>(("a", null), (null, 5));
Go<decimal>(1.5m, -2m);
Go<Guid>(new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11), Guid.Empty);
Go<Int128>(Int128.MaxValue, -1);
Go<DateTime>(new DateTime(2026, 1, 1), DateTime.MinValue);
Go<char>('x', 'я');
Go<Half>((Half)1.5, Half.NaN);
Go<Memory<byte>>(new byte[3], default);
Go<object>("o", 5);
Console.WriteLine(hash);
Console.WriteLine($"{Many(new A1 { A = 1 }, 2, new A8 { A = 3, B = 4 }, 5.5, new L40 { A = 6 }, 7, new A16 { A = 8, B = 9 }, 10, 11, new R16 { A = "12", B = 13 }, 14.5f, new A12 { A = 15 }, 16)}");
Console.WriteLine($"{Unsafe.SizeOf<A3>()} {Unsafe.SizeOf<A5>()} {Unsafe.SizeOf<L40>()} {Unsafe.SizeOf<N9>()} {Unsafe.SizeOf<Empty>()} {Unsafe.SizeOf<V24>()} {Unsafe.SizeOf<R24>()}");

void Go<T>(T a, T b)
{
    var worker = new Worker<T>();
    Virtual<T> second = worker;
    var array = new T[3];
    array[1] = Echo(a);
    array[2] = b;
    worker.Field = array[1];
    Func<T, T, (T, T)> swap = (x, y) => (y, x);
    var pair = swap(worker.Field, array[2]);
    var text = $"{Show(second.Give(a, 1))} {Show(second.Give(b, -1))} {Show(pair.Item1)} {Show(pair.Item2)} {Show(Late(5, 1.5, a, "s", b))} {Show(Later(a, b).GetAwaiter().GetResult())} {Show((T)(object?)a!)} {EqualityComparer<T>.Default.Equals(a, b)} {EqualityComparer<T>.Default.Equals(array[1], a)} {Show(ByRef(ref array[0], a))} {Show(array[0])}";
    Console.WriteLine($"{typeof(T).Name}: {text}");
    foreach (var c in text)
        hash = unchecked(hash * 31 + c);
}

static string Show<T>(T value) => FormattableString.Invariant($"{value}");

[MethodImpl(MethodImplOptions.NoInlining)]
static T Echo<T>(T value) => value;

[MethodImpl(MethodImplOptions.NoInlining)]
static T Late<T>(int a, double b, T c, string d, T e) => a > 3 && b > 1 && d.Length == 1 ? e : c;

[MethodImpl(MethodImplOptions.NoInlining)]
static T ByRef<T>(ref T place, T value)
{
    var old = place;
    place = value;
    return old;
}

static async Task<T> Later<T>(T a, T b)
{
    await Task.Yield();
    var keep = a;
    await Task.Yield();
    return keep is null ? b : keep;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static string Many(A1 a, int b, A8 c, double d, L40 e, byte f, A16 g, long h, short i, R16 j, float k, A12 l, uint m) => FormattableString.Invariant($"{a}{b}{c}{d}{e}{f}{g}{h}{i}{j}{k}{l}{m}");

internal abstract class Virtual<T>
{
    public abstract T Give(T value, int n);
}

internal sealed class Worker<T> : Virtual<T>
{
    public T Field = default!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public override T Give(T value, int n)
    {
        var old = Field;
        Field = value;
        return n > 0 ? value : old;
    }
}

internal record struct A1 { public byte A; }
internal record struct A2 { public sbyte A; public short B; }
internal record struct A3 { public byte A, B, C; }
internal record struct A5 { public byte A; public int B; }
internal record struct A8 { public float A; public int B; }
internal record struct A12 { public float A, B, C; }
internal record struct A16 { public long A; public double B; }
internal record struct B16 { public double A; public long B; }
internal record struct R8 { public string? A; }
internal record struct R16 { public string? A; public long B; }
internal record struct Q16 { public long A; public string? B; }
internal record struct R16D { public string? A; public double B; }
internal record struct R24 { public string? A, B; public int C; }
internal record struct L40 { public long A, B; public string? C; public double D; public int E; }
internal record struct D32 { public double A, B, C, D; }
internal record struct V16 { public Vector128<int> A; }
internal record struct V24 { public Vector128<int> A; public int B; }
internal record struct Empty;
internal record struct N9 { public A3 A; public A5 B; }
