using System.Numerics;

namespace Micro;

internal static class Numerics
{
    public static readonly Bench[] All =
    [
        new("numerics", "sieve", () => { var marks = new bool[20000]; return () => Sieve(marks); }),
        new("numerics", "int_loop", () => () => Collatz(200)),
        new("numerics", "long_divide", () => () => Divide(1000)),
        new("numerics", "matrix_multiply", () => { var a = Matrix(40, 1); var b = Matrix(40, 2); return () => Multiply(a, b); }),
        new("numerics", "matrix_multiply_2d", () => { var a = Matrix2(30, 1); var b = Matrix2(30, 2); return () => Multiply2(a, b); }),
        new("numerics", "mandelbrot", () => () => Mandelbrot(32)),
        new("numerics", "nbody", () => () => NBody.Simulate(200)),
        new("numerics", "spectral_norm", () => () => Spectral(40)),
        new("numerics", "fannkuch", () => () => Fannkuch(7)),
        new("numerics", "span_checked_access", () => { var data = Lcg.Ints(4000, 1000); return () => Spans(data); }),
        new("numerics", "struct_vector3", () => { var data = Lcg.Ints(900, 100).Chunk(3).Select(c => new Vec(c[0], c[1], c[2])).ToArray(); return () => Structs(data); }),
        new("numerics", "decimal", () => () => Decimals(200)),
        new("numerics", "big_integer", () => () => Big(120)),
        new("numerics", "checked_math", () => { var data = Lcg.Ints(3000, 1000); return () => Checked(data); }),
        new("numerics", "crc32", () => { var table = Table(); var data = Bytes(4000); return () => Crc(table, data); }),
        new("numerics", "sha256_managed", () => { var data = Bytes(1024); return () => Sha256(data); }),
        new("numerics", "bit_operations", () => { var data = Lcg.Ints(2000, 1 << 28); return () => Bits(data); }),
        new("numerics", "float_convert_math", () => () => Floats(500)),
    ];

    private static byte[] Bytes(int count) => [.. Lcg.Ints(count, 256).Select(v => (byte)v)];

    private static long Sieve(bool[] marks)
    {
        Array.Clear(marks);
        var count = 0;
        for (var i = 2; i < marks.Length; i++)
        {
            if (marks[i])
                continue;
            count++;
            for (var j = i * 2; j < marks.Length; j += i)
                marks[j] = true;
        }
        return count;
    }

    private static long Collatz(int limit)
    {
        long best = 0;
        for (var i = 1; i < limit; i++)
        {
            uint value = (uint)i;
            var steps = 0;
            while (value != 1)
            {
                value = (value & 1) == 0 ? value >> 1 : value * 3 + 1;
                steps++;
            }
            best = best * 3 + steps;
        }
        return best;
    }

    private static long Divide(int count)
    {
        long sum = 1;
        for (long i = 1; i <= count; i++)
            sum += (i * 1234567891L) / (i + 3) + (i * 987654321L) % (i + 7) + i / 10 + i % 7;
        return sum;
    }

    private static double[][] Matrix(int size, uint seed)
    {
        var random = new Lcg(seed);
        var result = new double[size][];
        for (var i = 0; i < size; i++)
        {
            result[i] = new double[size];
            for (var j = 0; j < size; j++)
                result[i][j] = random.Next(100) / 8.0;
        }
        return result;
    }

    private static long Multiply(double[][] a, double[][] b)
    {
        var size = a.Length;
        double trace = 0;
        for (var i = 0; i < size; i++)
        {
            for (var j = 0; j < size; j++)
            {
                double sum = 0;
                for (var k = 0; k < size; k++)
                    sum += a[i][k] * b[k][j];
                if (i == j)
                    trace += sum;
            }
        }
        return BitConverter.DoubleToInt64Bits(trace);
    }

    private static double[,] Matrix2(int size, uint seed)
    {
        var random = new Lcg(seed);
        var result = new double[size, size];
        for (var i = 0; i < size; i++)
        {
            for (var j = 0; j < size; j++)
                result[i, j] = random.Next(100) / 8.0;
        }
        return result;
    }

    private static long Multiply2(double[,] a, double[,] b)
    {
        var size = a.GetLength(0);
        double trace = 0;
        for (var i = 0; i < size; i++)
        {
            for (var j = 0; j < size; j++)
            {
                double sum = 0;
                for (var k = 0; k < size; k++)
                    sum += a[i, k] * b[k, j];
                if (i == j)
                    trace += sum;
            }
        }
        return BitConverter.DoubleToInt64Bits(trace);
    }

    private static long Mandelbrot(int size)
    {
        long inside = 0;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                double cr = 2.0 * x / size - 1.5, ci = 2.0 * y / size - 1.0, zr = 0, zi = 0;
                var i = 0;
                for (; i < 50 && zr * zr + zi * zi < 4; i++)
                    (zr, zi) = (zr * zr - zi * zi + cr, 2 * zr * zi + ci);
                inside = inside + i;
            }
        }
        return inside;
    }

    private sealed class NBody
    {
        private double _x, _y, _z, _vx, _vy, _vz, _mass;

        public static long Simulate(int steps)
        {
            var bodies = new NBody[5];
            for (var i = 0; i < bodies.Length; i++)
                bodies[i] = new NBody { _x = i * 1.5, _y = i * i * 0.7, _z = 3 - i, _vx = 0.01 * i, _vy = 0.02, _vz = -0.01 * i, _mass = 1.0 / (i + 1) };
            for (var i = 0; i < steps; i++)
                Advance(bodies, 0.01);
            double energy = 0;
            foreach (var b in bodies)
                energy += b._mass * (b._vx * b._vx + b._vy * b._vy + b._vz * b._vz);
            return BitConverter.DoubleToInt64Bits(energy);
        }

        private static void Advance(NBody[] bodies, double dt)
        {
            for (var i = 0; i < bodies.Length; i++)
            {
                var a = bodies[i];
                for (var j = i + 1; j < bodies.Length; j++)
                {
                    var b = bodies[j];
                    double dx = a._x - b._x, dy = a._y - b._y, dz = a._z - b._z;
                    var square = dx * dx + dy * dy + dz * dz;
                    var force = dt / (square * Math.Sqrt(square));
                    a._vx -= dx * b._mass * force;
                    a._vy -= dy * b._mass * force;
                    a._vz -= dz * b._mass * force;
                    b._vx += dx * a._mass * force;
                    b._vy += dy * a._mass * force;
                    b._vz += dz * a._mass * force;
                }
            }
            foreach (var b in bodies)
            {
                b._x += dt * b._vx;
                b._y += dt * b._vy;
                b._z += dt * b._vz;
            }
        }
    }

    private static double A(int i, int j) => 1.0 / ((i + j) * (i + j + 1) / 2 + i + 1);

    private static long Spectral(int size)
    {
        var u = new double[size];
        var v = new double[size];
        var t = new double[size];
        Array.Fill(u, 1);
        for (var i = 0; i < 3; i++)
        {
            Times(u, t, false);
            Times(t, v, true);
            Times(v, t, false);
            Times(t, u, true);
        }
        double vbv = 0, vv = 0;
        for (var i = 0; i < size; i++)
        {
            vbv += u[i] * v[i];
            vv += v[i] * v[i];
        }
        return BitConverter.DoubleToInt64Bits(Math.Sqrt(vbv / vv));
    }

    private static void Times(double[] source, double[] target, bool transposed)
    {
        for (var i = 0; i < target.Length; i++)
        {
            double sum = 0;
            for (var j = 0; j < source.Length; j++)
                sum += (transposed ? A(j, i) : A(i, j)) * source[j];
            target[i] = sum;
        }
    }

    private static long Fannkuch(int n)
    {
        Span<int> p = stackalloc int[n], q = stackalloc int[n], s = stackalloc int[n];
        int sign = 1, maxFlips = 0, sum = 0;
        for (var i = 0; i < n; i++)
            p[i] = q[i] = s[i] = i;
        while (true)
        {
            var q0 = p[0];
            if (q0 != 0)
            {
                for (var i = 1; i < n; i++)
                    q[i] = p[i];
                var flips = 1;
                while (true)
                {
                    var qq = q[q0];
                    if (qq == 0)
                    {
                        sum += sign * flips;
                        maxFlips = Math.Max(maxFlips, flips);
                        break;
                    }
                    q[q0] = q0;
                    if (q0 >= 3)
                    {
                        int i = 1, j = q0 - 1;
                        do
                        {
                            (q[i], q[j]) = (q[j], q[i]);
                            i++;
                            j--;
                        }
                        while (i < j);
                    }
                    q0 = qq;
                    flips++;
                }
            }
            if (sign == 1)
            {
                (p[0], p[1]) = (p[1], p[0]);
                sign = -1;
                continue;
            }
            (p[1], p[2]) = (p[2], p[1]);
            sign = 1;
            for (var i = 2; i < n; i++)
            {
                var sx = s[i];
                if (sx != 0)
                {
                    s[i] = sx - 1;
                    break;
                }
                if (i == n - 1)
                    return sum * 1000L + maxFlips;
                s[i] = i;
                var t = p[0];
                for (var j = 0; j <= i; j++)
                    p[j] = p[j + 1];
                p[i + 1] = t;
            }
        }
    }

    private static long Spans(ReadOnlySpan<int> data)
    {
        long sum = 0;
        for (var i = 0; i < data.Length; i++)
            sum += data[i];
        for (var i = 1; i < data.Length - 1; i++)
            sum ^= data[i - 1] + data[i + 1] * 3L;
        foreach (var part in new[] { 7, 64, 1000 })
        {
            for (var at = 0; at + part <= data.Length; at += part)
            {
                var slice = data.Slice(at, part);
                sum += slice[0] + slice[^1];
            }
        }
        return sum;
    }

    private readonly struct Vec(float x, float y, float z)
    {
        public readonly float X = x, Y = y, Z = z;

        public static Vec operator +(Vec a, Vec b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

        public static Vec operator *(Vec a, float k) => new(a.X * k, a.Y * k, a.Z * k);

        public static Vec Cross(in Vec a, in Vec b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

        public float Dot(Vec b) => X * b.X + Y * b.Y + Z * b.Z;
    }

    private static long Structs(Vec[] data)
    {
        var sum = new Vec(0, 0, 0);
        for (var round = 0; round < 5; round++)
        {
            for (var i = 1; i < data.Length; i++)
            {
                var cross = Vec.Cross(data[i - 1], data[i]);
                sum = (sum + cross * 0.001f) * 0.5f;
                if (cross.Dot(data[i]) > 1e9f)
                    sum += data[i];
            }
        }
        return BitConverter.SingleToInt32Bits(sum.Dot(new Vec(1, 2, 3)));
    }

    private static long Decimals(int count)
    {
        decimal total = 0;
        for (var i = 1; i <= count; i++)
        {
            total += i * 1.19m / (i + 2);
            total = Math.Round(total, 6);
            total *= 0.999m;
        }
        return (long)(total * 1000000);
    }

    private static long Big(int n)
    {
        var value = BigInteger.One;
        for (var i = 2; i <= n; i++)
            value *= i;
        return (long)(value % 1000000007) + value.ToString().Length + (long)BigInteger.ModPow(3, value / 12345, 1000003);
    }

    private static long Checked(int[] data)
    {
        checked
        {
            int sum = 0;
            long product = 0;
            for (var i = 0; i < data.Length; i++)
            {
                sum += data[i];
                product += (long)data[i] * i;
                sum -= (short)(data[i] / 2);
            }
            return sum + product;
        }
    }

    private static uint[] Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var value = i;
            for (var j = 0; j < 8; j++)
                value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
            table[i] = value;
        }
        return table;
    }

    private static long Crc(uint[] table, byte[] data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
            crc = table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static readonly uint[] s_k = [.. Enumerable.Range(2, 400).Where(n => Enumerable.Range(2, n - 2).All(d => n % d != 0)).Take(64).Select(p => (uint)((Math.Cbrt(p) % 1) * 4294967296.0))];

    private static long Sha256(byte[] data)
    {
        Span<uint> state = [0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19];
        Span<uint> w = stackalloc uint[64];
        for (var at = 0; at < data.Length; at += 64)
        {
            for (var i = 0; i < 16; i++)
                w[i] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at + i * 4));
            for (var i = 16; i < 64; i++)
            {
                var s0 = BitOperations.RotateRight(w[i - 15], 7) ^ BitOperations.RotateRight(w[i - 15], 18) ^ (w[i - 15] >> 3);
                var s1 = BitOperations.RotateRight(w[i - 2], 17) ^ BitOperations.RotateRight(w[i - 2], 19) ^ (w[i - 2] >> 10);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }
            uint a = state[0], b = state[1], c = state[2], d = state[3], e = state[4], f = state[5], g = state[6], h = state[7];
            for (var i = 0; i < 64; i++)
            {
                var t1 = h + (BitOperations.RotateRight(e, 6) ^ BitOperations.RotateRight(e, 11) ^ BitOperations.RotateRight(e, 25)) + ((e & f) ^ (~e & g)) + s_k[i] + w[i];
                var t2 = (BitOperations.RotateRight(a, 2) ^ BitOperations.RotateRight(a, 13) ^ BitOperations.RotateRight(a, 22)) + ((a & b) ^ (a & c) ^ (b & c));
                (h, g, f, e, d, c, b, a) = (g, f, e, d + t1, c, b, a, t1 + t2);
            }
            state[0] += a; state[1] += b; state[2] += c; state[3] += d; state[4] += e; state[5] += f; state[6] += g; state[7] += h;
        }
        return (long)state[0] << 32 | state[7];
    }

    private static long Bits(int[] data)
    {
        long sum = 0;
        foreach (var value in data)
        {
            var bits = (ulong)value * 0x9E3779B97F4A7C15;
            sum += BitOperations.PopCount(bits) + BitOperations.LeadingZeroCount((uint)value | 1) + BitOperations.TrailingZeroCount(bits | 1UL << 40);
            sum ^= (long)(BitOperations.RotateLeft(bits, value & 63) >> 32);
        }
        return sum;
    }

    private static long Floats(int count)
    {
        double sum = 0;
        for (var i = 1; i <= count; i++)
        {
            var value = (float)i / 3;
            sum += Math.Floor(value) + Math.Abs(-value) + (int)(value * 7.5) + (uint)i * 0.5 + Math.Max(value, 4.5f) + (long)(value * 1e6);
            sum += Math.Sin(value) + MathF.Sqrt(value);
        }
        return BitConverter.DoubleToInt64Bits(sum);
    }
}
