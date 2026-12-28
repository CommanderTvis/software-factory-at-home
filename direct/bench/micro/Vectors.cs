using System.Numerics;
using System.Runtime.Intrinsics;

namespace Micro;

internal static class Vectors
{
    public static readonly Bench[] All =
    [
        new("vectors", "vector128_sum", () => { var data = Lcg.Ints(4000, 1000); return () => Sum128(data); }),
        new("vectors", "vector256_float", () => { var data = Lcg.Ints(4000, 1000).Select(v => v / 8f).ToArray(); return () => Dot256(data); }),
        new("vectors", "vector_t", () => { var data = Lcg.Ints(4000, 1000); return () => Generic(data); }),
        new("vectors", "vector_ascii_search", () => { var data = new byte[8000]; Array.Fill(data, (byte)'a'); data[7990] = 200; return () => Search(data); }),
        new("vectors", "system_matrix", () => () => Matrices(200)),
        new("vectors", "span_helpers", () => { var a = new byte[4000]; var b = new byte[4000]; return () => Helpers(a, b); }),
    ];

    private static long Sum128(ReadOnlySpan<int> data)
    {
        var sum = Vector128<int>.Zero;
        var mask = Vector128.Create(1);
        var i = 0;
        for (; i <= data.Length - Vector128<int>.Count; i += Vector128<int>.Count)
        {
            var value = Vector128.Create(data.Slice(i, Vector128<int>.Count));
            sum += Vector128.ConditionalSelect(Vector128.Equals(value & mask, mask), value, value * 2);
        }
        long total = Vector128.Sum(sum);
        for (; i < data.Length; i++)
            total += data[i];
        return total;
    }

    private static long Dot256(ReadOnlySpan<float> data)
    {
        var sum = Vector256<float>.Zero;
        for (var i = 0; i <= data.Length - Vector256<float>.Count; i += Vector256<float>.Count)
        {
            var value = Vector256.Create(data.Slice(i, Vector256<float>.Count));
            sum += value * value + Vector256.Max(value, Vector256.Create(2f));
        }
        return BitConverter.SingleToInt32Bits(Vector256.Sum(sum));
    }

    private static long Generic(int[] data)
    {
        // Ширина Vector<T> у компиляторов может различаться, сумма от неё не зависит.
        var sum = Vector<int>.Zero;
        var i = 0;
        for (; i <= data.Length - Vector<int>.Count; i += Vector<int>.Count)
            sum += new Vector<int>(data, i) & new Vector<int>(1023);
        long total = Vector.Sum(sum);
        for (; i < data.Length; i++)
            total += data[i] & 1023;
        return total;
    }

    private static long Search(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i <= data.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
        {
            var bits = Vector128.Create(data.Slice(i, Vector128<byte>.Count)).ExtractMostSignificantBits();
            if (bits != 0)
                return i + BitOperations.TrailingZeroCount(bits);
        }
        return -1;
    }

    private static long Matrices(int count)
    {
        var matrix = Matrix4x4.Identity;
        var point = new Vector3(1, 2, 3);
        for (var i = 0; i < count; i++)
        {
            matrix = Matrix4x4.Multiply(matrix, new Matrix4x4(1, 0.5f, 0, 0, -0.5f, 1, 0, 0, 0, 0, 1, 0, 0.1f, 0, 0, 1)) * 0.9f;
            point = Vector3.Normalize(Vector3.Transform(point, matrix) + new Vector3(0.1f * i));
        }
        return BitConverter.SingleToInt32Bits(Vector3.Dot(point, new Vector3(1, 10, 100)));
    }

    private static long Helpers(byte[] a, byte[] b)
    {
        a.AsSpan().Fill(7);
        a.AsSpan().CopyTo(b);
        b[3999] = 9;
        long sum = a.AsSpan().SequenceEqual(b) ? 1 : 0;
        sum += b.AsSpan().IndexOf((byte)9) + a.AsSpan().CommonPrefixLength(b);
        b.AsSpan(0, 3000).Clear();
        b.AsSpan().Reverse();
        return sum + b.AsSpan().Count((byte)7) + b[0];
    }
}
