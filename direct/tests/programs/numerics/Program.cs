// Числа: преобразования с насыщением и проверкой, NaN, целочисленные крайности, Half, decimal, Int128, BigInteger, Math.
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
double[] doubles = [0, -0.0, 1.5, -1.5, 2.5, 0.1, 1e10, -1e10, 1e19, -1e19, 1e300, double.Epsilon, double.NaN, double.PositiveInfinity, double.NegativeInfinity, 2147483647.5, -2147483648.5, 4294967295.5, 9223372036854775807.0, 127.9, 255.9, 65535.9, -0.9];
foreach (var d in doubles)
{
    Console.WriteLine($"{d:R}: {(sbyte)d} {(byte)d} {(short)d} {(ushort)d} {(int)d} {(uint)d} {(long)d} {(ulong)d} {(nint)d} {(char)d + 0} {(float)d:R} {(Half)d} | {Checked(() => checked((byte)d))} {Checked(() => checked((int)d))} {Checked(() => checked((uint)d))} {Checked(() => checked((long)d))} {Checked(() => checked((ulong)d))} {Checked(() => (decimal)d)}");
    Console.WriteLine($"  {Math.Floor(d):R} {Math.Ceiling(d):R} {Math.Round(d):R} {Math.Round(d, MidpointRounding.AwayFromZero):R} {Math.Truncate(d):R} {Math.Sqrt(d):R} {Math.Abs(d):R} {Math.Sign(double.IsNaN(d) ? 0 : d)} {d % 3:R} {Math.Min(d, 1):R} {Math.Max(d, 1):R} {d < 1} {d > 1} {d == d} {!(d >= 1)} {d != 0} {BitConverter.DoubleToInt64Bits(d):x} {Math.IEEERemainder(d, 3):R} {double.IsNegative(d)}");
}
float[] floats = [0, -0f, 1.5f, -1.5f, 3e9f, -3e9f, 1e20f, float.NaN, float.PositiveInfinity, float.MaxValue, float.Epsilon, 16777217f];
foreach (var f in floats)
    Console.WriteLine($"{f:R}: {(int)f} {(uint)f} {(long)f} {(ulong)f} {(short)f} {(double)f:R} {MathF.Sqrt(f):R} {MathF.Round(f):R} {f * 3 / 3:R} {f + 1:R} {-f:R} {BitConverter.SingleToInt32Bits(f):x} {f < 1} {f >= 1} {MathF.Min(f, 2)} {f % 0.7f:R}");
long[] longs = [0, 1, -1, int.MinValue, int.MaxValue, uint.MaxValue, long.MinValue, long.MaxValue, 0x123456789ABCDEF, 255, 65536, -129];
foreach (var a in longs)
{
    Console.WriteLine($"{a}: {(sbyte)a} {(byte)a} {(short)a} {(ushort)a} {(int)a} {(uint)a} {(ulong)a} {(double)a:R} {(float)a:R} {(double)(ulong)a:R} {(float)(ulong)a:R} {(Half)a} {a >> 3} {a >>> 60} {a << 5} {-a} {~a} {(int)a >> 31} {(uint)a >> 4} {(byte)a << 24} {BitOperations.PopCount((ulong)a)}");
    foreach (var b in longs)
        if (b != 0 && !(a == long.MinValue && b == -1))
            Mix(a / b, a % b, (ulong)a / (ulong)b, (ulong)a % (ulong)b, a * b, a + b, a - b, a & b, a | b, a ^ b, a < b ? 1 : 0, (ulong)a < (ulong)b ? 1u : 0u, Math.BigMul(a, b, out var low), low, a << (int)b, a >> (int)b, (int)a * (int)b);
}
Console.WriteLine($"{Hash.Value:x16}");
int[] ints = [0, 1, -1, 7, -7, int.MinValue, int.MaxValue, 100, 1 << 30, 31];
foreach (var a in ints)
{
    Mix(a / 7, a % 7, a / -3, a % -3, a / 8, a % 8, a / 1000, (uint)a / 10, (uint)a % 10, a * 5, a * 9, a * 10, a * 24, a >> 1, a << 31, Math.Abs((long)a), (short)a / 3, (sbyte)a * (sbyte)a, (ushort)a % 100, a / int.MinValue);
    foreach (var b in ints)
        Console.Write($"{Checked(() => checked(a + b))} {Checked(() => checked(a - b))} {Checked(() => checked(a * b))} {Checked(() => checked((uint)a * (uint)b))} {Checked(() => checked((long)a * b * int.MaxValue))} {Checked(() => checked((short)(a + b)))};");
    Console.WriteLine();
}
Console.WriteLine($"{Hash.Value:x16}");
Console.WriteLine($"{Checked(() => checked(-Opaque(int.MinValue)))} {Checked(() => checked((ulong)Opaque(-1L)))} {Checked(() => checked((sbyte)Opaque(200)))} {Checked(() => checked((nuint)Opaque(-5)))} {Checked(() => Math.Abs(int.MinValue))} {Checked(() => Convert.ToInt32(2.5))} {Convert.ToInt32(3.5)} {Checked(() => Convert.ToInt32(3e9))} {Convert.ToString(-10, 2)} {Convert.ToInt64("ff", 16)}");

Console.WriteLine("-- math");
foreach (var x in new[] { 0.5, -0.5, 1, 10, 0.001, 100.25 })
    Console.WriteLine($"{Math.Sin(x):R} {Math.Cos(x):R} {Math.Tan(x):R} {Math.Atan(x):R} {Math.Exp(x):R} {Math.Log(Math.Abs(x)):R} {Math.Log2(Math.Abs(x)):R} {Math.Log10(Math.Abs(x)):R} {Math.Pow(x, 3):R} {Math.Pow(Math.Abs(x), 0.3):R} {Math.Cbrt(x):R} {Math.Sinh(x / 50):R} {Math.Atan2(x, 2):R} {Math.FusedMultiplyAdd(x, x, 1):R} {Math.ScaleB(x, 3):R} {Math.ILogB(x)} {MathF.Sin((float)x):R} {Math.SinCos(x)} {Math.BitIncrement(x):R} {Math.CopySign(x, -1):R} {Math.Clamp(x, 0, 1):R}");
Console.WriteLine($"{Math.DivRem(17, 5)} {Math.DivRem(-17L, 5L)} {Math.BigMul(int.MaxValue, int.MinValue)} {Math.Round(2.345, 2)} {Math.Round(-2.5)} {0.1 + 0.2 == 0.3} {0.1f + 0.2f == 0.3f} {(double)0.1f:R} {1.0 / 3 * 3 == 1} {double.MaxValue * 2} {0.0 / 0.0} {1 / double.NegativeInfinity:R}");

Console.WriteLine("-- half and decimal");
Console.WriteLine($"{(Half)1.5 + (Half)2} {Half.MaxValue} {(Half)100000} {(int)(Half)(-3.7)} {(Half)0.1:R} {Half.Epsilon} {(Half)1 / (Half)3} {Half.IsNaN((Half)double.NaN)} {(byte)(Half)300} {BitConverter.HalfToUInt16Bits((Half)(-2))}");
decimal[] decimals = [0m, 1.10m, -1.5m, 2.5m, 0.0000000000000000000000000001m, decimal.MaxValue, 79228162514264.337593543950335m, -123456789.987654321m];
foreach (var m in decimals)
    Console.WriteLine($"{m} {Checked(() => m + 1)} {Checked(() => m * 3)} {Checked(() => m / 7)} {m % 1.3m} {decimal.Round(m, 1)} {Math.Floor(m)} {-m} {Checked(() => (int)m)} {Checked(() => (long)m)} {(double)m:R} {(float)m:R} {decimal.GetBits(m)[3]:x} {m.CompareTo(1.1m)} {m == 1.1m}");

Console.WriteLine("-- wide");
Int128[] wides = [0, 1, -1, Int128.MaxValue, Int128.MinValue, (Int128)long.MaxValue + 1, -((Int128)1 << 100)];
foreach (var a in wides)
{
    Console.WriteLine($"{a} {(long)a} {(ulong)a} {(double)a:R} {(int)a} {a >> 65} {a << 3} {~a} {UInt128.LeadingZeroCount((UInt128)a)} {a:x}");
    foreach (var b in wides)
        if (b != 0 && !(a == Int128.MinValue && b == -1))
            Console.Write($"{a / b},{a % b},{a * b},{(UInt128)a / (UInt128)b},{a > b},{Checked(() => checked(a + b))};");
    Console.WriteLine();
}
var big = BigInteger.Pow(3, 500) - BigInteger.Parse("123456789012345678901234567890");
Console.WriteLine($"{big} {big % 1000007} {BigInteger.GreatestCommonDivisor(big, 999)} {BigInteger.ModPow(5, 1000, 1009)} {(big >> 700).ToString("x")} {big.GetBitLength()} {(double)big:R} {BigInteger.Divide(-big, 7) % 100}");
Console.WriteLine($"{Complex.Sqrt(new Complex(-4, 0))} {Complex.Pow(new Complex(1, 1), 2).Real:F6}");
Console.WriteLine($"{Generic<int>(300)} {Generic<byte>(300)} {Generic<double>(300)} {Generic<Half>(300)} {Generic<Int128>(300)} {int.CreateTruncating(5e10)} {byte.CreateSaturating(-5)} {ulong.CreateChecked(5)} {nint.Size} {ushort.CreateTruncating(65601)}");
var random = new Random(7);
ulong acc = 0;
for (var i = 0; i < 20000; i++)
{
    long a = random.NextInt64(long.MinValue, long.MaxValue), b = random.NextInt64(long.MinValue, long.MaxValue);
    var x = random.NextDouble() * 1000 - 500;
    acc = unchecked(acc * 31 + (ulong)(a / (b | 1)) + (ulong)(a % (b >> 40 | 1)) + (ulong)((uint)a / ((uint)b | 1)) + (ulong)BitConverter.DoubleToInt64Bits(x * b + a / x) + (ulong)(long)(x * 1e15) + (uint)(int)x + Math.BigMul((ulong)a, (ulong)b, out _));
}
Console.WriteLine($"{acc:x} {random.Next()} {Random.Shared.Next(1)}");

[MethodImpl(MethodImplOptions.NoInlining)]
static string Generic<T>(int value) where T : INumberBase<T> => T.CreateTruncating(value).ToString()!;

[MethodImpl(MethodImplOptions.NoInlining)]
static T Opaque<T>(T value) => value;

static void Mix(params ReadOnlySpan<Number> values)
{
    foreach (var value in values)
        Hash.Value = unchecked((Hash.Value ^ value.Bits) * 1099511628211);
}

static string Checked<T>(Func<T> action)
{
    try
    {
        return $"{action()}";
    }
    catch (OverflowException)
    {
        return "overflow";
    }
}

internal static class Hash
{
    public static ulong Value = 14695981039346656037;
}

internal readonly record struct Number(ulong Bits)
{
    public static implicit operator Number(long value) => new((ulong)value);
    public static implicit operator Number(ulong value) => new(value);
    public static implicit operator Number(uint value) => new(value);
    public static implicit operator Number(int value) => new((ulong)value);
}
