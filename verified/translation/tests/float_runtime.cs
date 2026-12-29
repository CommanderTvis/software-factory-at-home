// Сверка определения IL для дробных чисел с настоящей средой: методы из байтов IL выполняет CLR, ответы пишутся в файл,
// а tests/float_il.rs повторяет их исполнителем определения (FLOAT_ANSWERS=<файл>).
// dotnet run --file verified/translation/tests/float_runtime.cs -- <файл> [программ] [начальное число] [значений на операнд]
#:property PublishAot=false
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

var output = args[0];
var programs = args.Length > 1 ? int.Parse(args[1]) : 20_000;
var random = new Random(args.Length > 2 ? int.Parse(args[2]) : 1);
var keep = args.Length > 3 ? int.Parse(args[3]) : int.MaxValue;
long[] whole =
[
    0, 1, 2, -1, -2, 127, 128, 255, 32768, 65535, int.MaxValue, int.MinValue, uint.MaxValue, 1L << 32, long.MaxValue, long.MinValue, long.MinValue + 1,
    // Середины между соседними float и double и числа рядом: ответ зависит от того, одно округление или два.
    (1L << 24) + 1, (1L << 24) + 3, (1L << 53) + 1, (1L << 53) + 3, (1L << 62) + (1L << 38), (1L << 62) + (1L << 38) + 1, (1L << 62) + (1L << 9), (1L << 62) + (1L << 9) + 1,
    long.MinValue + (1L << 39) + 1, long.MinValue + (1L << 39), long.MinValue + (1L << 10) + 1, long.MinValue + 3 * (1L << 39), -(1L << 39) - 1, -1024, -1025, -(1L << 39), -(1L << 39) + 1,
];
double[] some =
[
    0.0, 1, 1.5, 0.5, 0.9999999999999999, 2, 3, 0.1, 127, 127.5, 128, 128.5, 129, 255.9, 256, 32767.5, 32768, 32769, 65535.9, 65536, 2147483647, 2147483647.5, 2147483648, 2147483648.5, 2147483649,
    4294967295, 4294967295.5, 4294967296, 9223372036854774784, 9223372036854775808, 9223372036854777856, 18446744073709549568, 18446744073709551616.0, 1e300, 1e-300, double.MaxValue, 2.2250738585072014e-308,
    5e-324, 1e-310, float.MaxValue, 3.4028235677973366e38, 1.401298464324817e-45, 7.006492321624085e-46, 1.1754943508222875e-38, 16777217, 1.00000005960464477539, double.PositiveInfinity,
];
long[] doubles = [.. some.SelectMany(d => new[] { d, -d }).Select(BitConverter.DoubleToInt64Bits), 0x7ff8000000000000, unchecked((long)0xfff8000000000000), 0x7ff0000000000001, 0x7ff8000000001234, unchecked((long)0xfff0000020000000)];
long[] singles = [.. some.SelectMany(d => new[] { (float)d, -(float)d }).Select(f => (long)(uint)BitConverter.SingleToInt32Bits(f)).Distinct(), 0x7fc00000, 0xffc00000, 0x7f800001, 0x7fc01234];
using var file = new StreamWriter(output) { NewLine = "\n" };
var methods = 0L;
var calls = 0L;

Ty[] floats = [Ty.R4, Ty.R8];
foreach (var a in floats)
{
    foreach (var b in floats)
    {
        // Операция над разными размерами идёт в double; ответ записан и как double, и как float.
        foreach (var ret in floats)
            foreach (var op in (byte[])[0x58, 0x59, 0x5a, 0x5b, 0x5d])
                Pairs(new Method([a, b], [], ret, [0x02, 0x03, op, 0x2a]));
        foreach (var op in (byte[])[1, 2, 3, 4, 5])
            Pairs(new Method([a, b], [], Ty.I4, [0x02, 0x03, 0xfe, op, 0x2a]));
        for (byte op = 0x2e; op <= 0x37; op++)
            Pairs(new Method([a, b], [], Ty.I4, [0x02, 0x03, op, 2, 0x16, 0x2a, 0x17, 0x2a]));
        for (byte op = 0x3b; op <= 0x44; op++)
            Pairs(new Method([a, b], [], Ty.I4, [0x02, 0x03, op, 2, 0, 0, 0, 0x16, 0x2a, 0x17, 0x2a]));
        // Передача, хранение и ответ другого размера.
        Single(new Method([a], [b], a, [0x02, 0x0a, 0x06, 0x2a]));
        Single(new Method([a], [], b, [0x02, 0x2a]));
        Single(new Method([a, b], [], b, [0x02, 0x10, 1, 0x03, 0x2a]));
        foreach (var op in (byte[])[0x65, 0x6b, 0x6c, 0x76, 0xc3])
            Single(new Method([a], [], b, [0x02, op, 0x2a]));
    }
    foreach (var op in (byte[])[0x67, 0x68, 0x69, 0x6a, 0x6d, 0x6e, 0xd1, 0xd2, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89, 0xb3, 0xb4, 0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba])
        Single(new Method([a], [], op is 0x6a or 0x6e or 0x85 or 0x89 or 0xb9 or 0xba ? Ty.I8 : Ty.I4, [0x02, op, 0x2a]));
    foreach (var from in (Ty[])[Ty.I4, Ty.I8, Ty.I1, Ty.U1, Ty.I2, Ty.U2])
    {
        foreach (var op in (byte[][])[[0x6b], [0x6c], [0x76], [0x76, 0x6b], [0x76, 0x6c, 0x6b], [0x6c, 0x6b]])
            Single(new Method([from], [], a, [0x02, .. op, 0x2a]));
    }
}
for (var n = 0; n < programs; n++)
{
    var method = new Generator(random, singles, doubles).Make();
    Run(method, [.. Enumerable.Range(0, 12).Select(_ => method.Args.Select(Value).ToArray())]);
}
Console.WriteLine($"методов {methods}, вызовов {calls}");
return 0;

long[] All(Ty ty) => ty switch { Ty.R4 => singles, Ty.R8 => doubles, _ => whole };

long[] Edges(Ty ty)
{
    var all = All(ty);
    // Малый набор берёт не начало списка, а случайные значения.
    return keep >= all.Length ? all : random.GetItems(all, keep);
}

void Pairs(Method m) { var (x, y) = (Edges(m.Args[0]), Edges(m.Args[1])); Run(m, [.. from a in x from b in y select (long[])[a, b]]); }
// Один операнд дёшев: его значения берутся все.
void Single(Method m) => Run(m, [.. from a in All(m.Args[0]) select (long[])[a, .. m.Args.Skip(1).Select(_ => 0L)]]);

long Value(Ty ty) => random.Next(3) != 0 ? Edges(ty)[random.Next(Edges(ty).Length)] : ty switch
{
    Ty.R4 => (uint)random.NextInt64(), Ty.R8 => random.NextInt64(long.MinValue, long.MaxValue), _ => random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64),
};

static Type Clr(Ty ty) => ty switch
{
    Ty.I1 => typeof(sbyte), Ty.U1 => typeof(byte), Ty.I2 => typeof(short), Ty.U2 => typeof(ushort), Ty.I4 => typeof(int), Ty.I8 => typeof(long), Ty.R4 => typeof(float), _ => typeof(double),
};

static object Box(Ty ty, long v) => ty switch
{
    Ty.I1 => (object)(sbyte)v, Ty.U1 => (byte)v, Ty.I2 => (short)v, Ty.U2 => (ushort)v, Ty.I4 => (int)v, Ty.I8 => v, Ty.R4 => BitConverter.Int32BitsToSingle((int)v), _ => BitConverter.Int64BitsToDouble(v),
};

void Run(Method m, long[][] inputs)
{
    var dynamic = new DynamicMethod("m", Clr(m.Ret), [.. m.Args.Select(Clr)], typeof(Program).Module, true) { InitLocals = true };
    var info = dynamic.GetDynamicILInfo();
    var locals = SignatureHelper.GetLocalVarSigHelper();
    foreach (var ty in m.Locals)
        locals.AddArgument(Clr(ty));
    info.SetLocalSignature(locals.GetSignature());
    info.SetCode(m.Code, 64);
    methods++;
    var line = new StringBuilder($"{string.Join(',', m.Args)}|{string.Join(',', m.Locals)}|1|{m.Ret}|{Convert.ToHexStringLower(m.Code)}|");
    foreach (var input in inputs)
    {
        calls++;
        string answer;
        try
        {
            answer = dynamic.Invoke(null, [.. m.Args.Zip(input, Box)]) switch
            {
                float f => ((uint)BitConverter.SingleToInt32Bits(f)).ToString("x"),
                double d => BitConverter.DoubleToInt64Bits(d).ToString("x"),
                var v => Convert.ToInt64(v).ToString("x"),
            };
        }
        catch (TargetInvocationException e) when (e.InnerException is DivideByZeroException)
        {
            answer = "D";
        }
        catch (TargetInvocationException e) when (e.InnerException is OverflowException)
        {
            answer = "O";
        }
        line.Append(string.Join(',', input.Select(v => v.ToString("x")))).Append('=').Append(answer).Append(';');
    }
    file.WriteLine(line);
}

internal enum Ty { I1, U1, I2, U2, I4, I8, R4, R8 }

internal sealed record Method(Ty[] Args, Ty[] Locals, Ty Ret, byte[] Code);

/// <summary>Случайная программа: присваивания и ветвления вперёд, выражения из дробных и целых.</summary>
internal sealed class Generator(Random random, long[] singles, long[] doubles)
{
    private readonly List<byte> _code = [];
    private Ty[] _args = [], _locals = [];

    private Ty Any() => random.Next(4) switch { 0 => Ty.I4, 1 => Ty.I8, 2 => Ty.R4, _ => Ty.R8 };
    private static bool Float(Ty ty) => ty is Ty.R4 or Ty.R8;

    public Method Make()
    {
        _args = [.. Enumerable.Range(0, random.Next(1, 6)).Select(_ => Any())];
        _locals = [.. Enumerable.Range(0, random.Next(1, 6)).Select(_ => Any())];
        var ret = Any();
        Block(random.Next(1, 6), 0);
        Value(ret, 3);
        _code.Add(0x2a);
        return new Method(_args, _locals, ret, [.. _code]);
    }

    private void Block(int statements, int depth)
    {
        for (var n = 0; n < statements; n++)
        {
            if (depth < 3 && random.Next(4) == 0)
            {
                var ty = Any();
                Value(ty, 2);
                Value(ty, 2);
                _code.Add((byte)random.Next(0x3b, 0x45));
                _code.AddRange([0, 0, 0, 0]);
                var hole = _code.Count;
                Block(random.Next(1, 3), depth + 1);
                var bytes = BitConverter.GetBytes(_code.Count - hole);
                for (var k = 0; k < 4; k++)
                    _code[hole - 4 + k] = bytes[k];
            }
            else
            {
                var n2 = random.Next(_args.Length + _locals.Length);
                Value(n2 < _args.Length ? _args[n2] : _locals[n2 - _args.Length], 3);
                _code.AddRange(n2 < _args.Length ? [0x10, (byte)n2] : [0x13, (byte)(n2 - _args.Length)]);
            }
        }
    }

    /// <summary>Целое точно этого типа; дробное — любого из двух размеров: хранение и ответ приведут сами.</summary>
    private void Value(Ty ty, int depth)
    {
        if (Float(ty)) { Real(depth); return; }
        var wide = ty == Ty.I8;
        switch (depth == 0 ? random.Next(2) : random.Next(6))
        {
            case 0:
                _code.Add((byte)random.Next(0x15, 0x1f));
                if (wide) _code.Add(0x6a);
                return;
            case 1:
                if (Load(t => t == ty)) return;
                goto case 0;
            case 2:
                Value(ty, depth - 1);
                Value(ty, depth - 1);
                _code.Add((byte)random.Next(0x58, 0x5b));
                return;
            case 3 when !wide:
                Real(depth - 1);
                Real(depth - 1);
                _code.AddRange([0xfe, (byte)random.Next(1, 6)]);
                return;
            default:
                Real(depth - 1);
                byte[] to = wide ? [0x6a, 0x6e, 0x6a, 0x6e, 0x85, 0x89, 0xb9, 0xba] : [0x67, 0x68, 0x69, 0x6d, 0xd1, 0xd2, 0x69, 0x6d, 0x82, 0x83, 0x84, 0x86, 0x87, 0x88, 0xb3, 0xb4, 0xb5, 0xb6, 0xb7, 0xb8];
                _code.Add(to[random.Next(to.Length)]);
                return;
        }
    }

    private bool Load(Predicate<Ty> good)
    {
        Ty[] all = [.. _args, .. _locals];
        int[] fit = [.. Enumerable.Range(0, all.Length).Where(k => good(all[k]))];
        if (fit.Length == 0)
            return false;
        var n = fit[random.Next(fit.Length)];
        _code.AddRange(n < _args.Length ? [0x0e, (byte)n] : [0x11, (byte)(n - _args.Length)]);
        return true;
    }

    private void Real(int depth)
    {
        switch (depth == 0 ? random.Next(3) : random.Next(10))
        {
            case 0:
                if (random.Next(2) == 0) { _code.Add(0x22); _code.AddRange(BitConverter.GetBytes((int)singles[random.Next(singles.Length)])); }
                else { _code.Add(0x23); _code.AddRange(BitConverter.GetBytes(doubles[random.Next(doubles.Length)])); }
                return;
            case 1 or 2:
                if (Load(Float)) return;
                goto case 0;
            case 3:
                Real(depth - 1);
                _code.Add(random.Next(8) == 0 ? (byte)0xc3 : (byte)random.Next(0x6b, 0x6d));
                return;
            case 4:
                Real(depth - 1);
                _code.Add(0x65);
                return;
            case 5:
                Value(random.Next(2) == 0 ? Ty.I4 : Ty.I8, depth - 1);
                byte[][] to = [[0x6b], [0x6c], [0x76], [0x76, 0x6b], [0x76, 0x6c]];
                _code.AddRange(to[random.Next(to.Length)]);
                return;
            default:
                Real(depth - 1);
                Real(depth - 1);
                byte[] ops = [0x58, 0x59, 0x5a, 0x5b, 0x58, 0x59, 0x5a, 0x5b, 0x5d];
                _code.Add(ops[random.Next(ops.Length)]);
                return;
        }
    }
}
