// Сверка определения IL с настоящей средой: методы из байтов IL выполняет CLR, ответы пишутся в файл,
// а `translation il <файл>` повторяет их исполнителем определения.
// dotnet run --file verified/translation/tests/runtime.cs -- <файл> [программ] [начальное число]
#:property PublishAot=false
using System.Reflection.Emit;
using System.Text;

var output = args[0];
var programs = args.Length > 1 ? int.Parse(args[1]) : 20_000;
var random = new Random(args.Length > 2 ? int.Parse(args[2]) : 1);
long[] edges =
[
    0, 1, 2, 3, 5, 7, 10, 31, 32, 33, 63, 64, 127, 128, 255, 256, 32767, 32768, 65535, 65536, int.MaxValue, int.MinValue, uint.MaxValue, 1L << 32, long.MaxValue, long.MinValue,
    -1, -2, -3, -7, -128, -129, -32768, -32769,
];
using var file = new StreamWriter(output);
var methods = 0L;
var calls = 0L;

// Каждая операция на всех парах границ.
foreach (var wide in (bool[])[false, true])
{
    var ty = wide ? Ty.I8 : Ty.I4;
    byte[][] binary =
    [
        [0x58], [0x59], [0x5a], [0x5b], [0x5c], [0x5d], [0x5e], [0x5f], [0x60], [0x61], [0xd6], [0xd7], [0xd8], [0xd9], [0xda], [0xdb],
    ];
    foreach (var op in binary)
        Pairs(new Method([ty, ty], [], true, ty, [0x02, 0x03, .. op, 0x2a]));
    foreach (var op in (byte[][])[[0x62], [0x63], [0x64]])
        Pairs(new Method([ty, Ty.I4], [], true, ty, [0x02, 0x03, .. op, 0x2a]));
    foreach (var op in (byte[])[1, 2, 3, 4, 5])
        Pairs(new Method([ty, ty], [], true, Ty.I4, [0x02, 0x03, 0xfe, op, 0x2a]));
    // beq..blt.un: короткие и длинные.
    for (byte op = 0x2e; op <= 0x37; op++)
        Pairs(new Method([ty, ty], [], true, Ty.I4, [0x02, 0x03, op, 2, 0x16, 0x2a, 0x17, 0x2a]));
    for (byte op = 0x3b; op <= 0x44; op++)
        Pairs(new Method([ty, ty], [], true, Ty.I4, [0x02, 0x03, op, 2, 0, 0, 0, 0x16, 0x2a, 0x17, 0x2a]));
    foreach (var op in (byte[])[0x2c, 0x2d])
        Single(new Method([ty], [], true, Ty.I4, [0x02, op, 2, 0x16, 0x2a, 0x17, 0x2a]));
    foreach (var op in (byte[])[0x65, 0x66])
        Single(new Method([ty], [], true, ty, [0x02, op, 0x2a]));
    foreach (var op in (byte[])[0x67, 0x68, 0x69, 0x6a, 0x6d, 0x6e, 0xd1, 0xd2, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89, 0xb3, 0xb4, 0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba])
        Single(new Method([ty], [], true, op is 0x6a or 0x6e or 0x85 or 0x89 or 0xb9 or 0xba ? Ty.I8 : Ty.I4, [0x02, op, 0x2a]));
}
// native int: все преобразования в него, а рядом с int32 — операции, которые это допускают.
foreach (var ty in (Ty[])[Ty.I4, Ty.I8, Ty.N])
{
    foreach (var op in (byte[])[0xd3, 0xe0, 0xd4, 0xd5, 0x8a, 0x8b])
        Single(new Method([ty], [], true, Ty.N, [0x02, op, 0x2a]));
    if (ty != Ty.I8)
        Single(new Method([ty], [Ty.N], true, Ty.N, [0x02, 0x0a, 0x06, 0x2a]));
}
foreach (var types in (Ty[][])[[Ty.N, Ty.N], [Ty.N, Ty.I4], [Ty.I4, Ty.N]])
{
    foreach (var op in (byte[])[0x58, 0x59, 0x5a, 0x5b, 0x5d, 0x5f, 0x60, 0x61, 0xd6, 0xd8, 0xda])
        Pairs(new Method(types, [], true, Ty.N, [0x02, 0x03, op, 0x2a]));
    foreach (var op in (byte[])[1, 2, 4])
        Pairs(new Method(types, [], true, Ty.I4, [0x02, 0x03, 0xfe, op, 0x2a]));
    for (byte op = 0x2e; op <= 0x32; op++)
        Pairs(new Method(types, [], true, Ty.I4, [0x02, 0x03, op, 2, 0x16, 0x2a, 0x17, 0x2a]));
}
Single(new Method([Ty.I4], [], true, Ty.I4, [0x14, 0x2c, 2, 0x16, 0x2a, 0x17, 0x2a]));
Single(new Method([Ty.I4], [], true, Ty.I4, [0x14, 0x14, 0xfe, 1, 0x2a]));
foreach (var narrow in (Ty[])[Ty.I1, Ty.U1, Ty.I2, Ty.U2])
{
    Single(new Method([Ty.I4], [narrow], true, Ty.I4, [0x02, 0x0a, 0x06, 0x2a]));
    Single(new Method([Ty.I4], [], true, narrow, [0x02, 0x2a]));
    Single(new Method([narrow], [], true, Ty.I4, [0x02, 0x2a]));
    Single(new Method([narrow, Ty.I4], [], true, Ty.I4, [0x03, 0x10, 0, 0x02, 0x2a]));
}

for (var n = 0; n < programs; n++)
{
    var method = new Generator(random, edges).Make();
    Run(method, [.. Enumerable.Range(0, 12).Select(_ => method.Args.Select(ty => Value(ty)).ToArray())]);
}
Console.WriteLine($"методов {methods}, вызовов {calls}");
return 0;

void Pairs(Method m) => Run(m, [.. from a in edges from b in edges select (long[])[Cut(m.Args[0], a), Cut(m.Args[1], b)]]);
void Single(Method m) => Run(m, [.. from a in edges select (long[])[.. m.Args.Select(ty => Cut(ty, a))]]);

long Value(Ty ty) => Cut(ty, random.Next(4) switch
{
    0 or 1 => edges[random.Next(edges.Length)],
    2 => random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64),
    _ => random.NextInt64(long.MinValue, long.MaxValue),
});

static long Cut(Ty ty, long v) => ty switch { Ty.I1 => (sbyte)v, Ty.U1 => (byte)v, Ty.I2 => (short)v, Ty.U2 => (ushort)v, Ty.I4 => (int)v, _ => v };

static Type Clr(Ty ty) => ty switch { Ty.I1 => typeof(sbyte), Ty.U1 => typeof(byte), Ty.I2 => typeof(short), Ty.U2 => typeof(ushort), Ty.I4 => typeof(int), Ty.N => typeof(nint), _ => typeof(long) };

static object Box(Ty ty, long v) => ty switch { Ty.I1 => (object)(sbyte)v, Ty.U1 => (byte)v, Ty.I2 => (short)v, Ty.U2 => (ushort)v, Ty.I4 => (int)v, Ty.N => (nint)v, _ => v };

void Run(Method m, long[][] inputs)
{
    var dynamic = new DynamicMethod("m", Clr(m.Ret), [.. m.Args.Select(Clr)], typeof(Program).Module, true) { InitLocals = m.Zeroed };
    var info = dynamic.GetDynamicILInfo();
    var locals = SignatureHelper.GetLocalVarSigHelper();
    foreach (var ty in m.Locals)
        locals.AddArgument(Clr(ty));
    info.SetLocalSignature(locals.GetSignature());
    info.SetCode(m.Code, 64);
    methods++;
    var line = new StringBuilder($"{string.Join(',', m.Args)}|{string.Join(',', m.Locals)}|{(m.Zeroed ? 1 : 0)}|{m.Ret}|{Convert.ToHexString(m.Code)}|");
    foreach (var input in inputs)
    {
        calls++;
        string answer;
        try
        {
            var value = dynamic.Invoke(null, [.. m.Args.Zip(input, Box)])!;
            answer = (value is nint address ? address : Convert.ToInt64(value)).ToString();
        }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException is DivideByZeroException)
        {
            answer = "D";
        }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException is OverflowException)
        {
            answer = "O";
        }
        line.Append(string.Join(',', input)).Append('=').Append(answer).Append(';');
    }
    file.WriteLine(line);
}

internal enum Ty { I1, U1, I2, U2, I4, I8, N }

internal sealed record Method(Ty[] Args, Ty[] Locals, bool Zeroed, Ty Ret, byte[] Code);

/// <summary>Случайная программа: операторы с пустым стеком между ними, ветвления вперёд и циклы со счётчиком.</summary>
internal sealed class Generator(Random random, long[] edges)
{
    private readonly List<byte> _code = [];
    private Ty[] _args = [], _locals = [];
    private int _counters;

    private static bool Wide(Ty ty) => ty is Ty.I8 or Ty.N;

    public Method Make()
    {
        var all = Enum.GetValues<Ty>();
        Ty Any() => random.Next(3) == 0 ? all[random.Next(all.Length)] : random.Next(2) == 0 ? Ty.I4 : Ty.I8;
        _args = [.. Enumerable.Range(0, random.Next(1, 7)).Select(_ => Any())];
        // Последние три переменные — счётчики циклов.
        _locals = [.. Enumerable.Range(0, random.Next(0, 6)).Select(_ => Any()), Ty.I4, Ty.I4, Ty.I4];
        var ret = Any();
        Block(random.Next(1, 7), 0);
        Expression(Wide(ret), 3);
        _code.Add(0x2a);
        return new Method(_args, _locals, true, ret, [.. _code]);
    }

    private void Block(int statements, int depth)
    {
        for (var n = 0; n < statements; n++)
        {
            switch (random.Next(depth < 3 ? 9 : 6))
            {
                case 6:
                {
                    // if с необязательным else
                    var skip = Branch(depth);
                    Block(random.Next(1, 3), depth + 1);
                    if (random.Next(2) == 0)
                    {
                        _code.Add(0x38);
                        var end = Hole();
                        Fill(skip);
                        Block(random.Next(1, 3), depth + 1);
                        Fill(end);
                    }
                    else
                    {
                        Fill(skip);
                    }
                    break;
                }
                case 7 when _counters < 3:
                {
                    // Счётчик от числа до нуля.
                    var local = _locals.Length - 3 + _counters++;
                    Constant(random.Next(1, 6), false);
                    Local(0x0a, 0x13, 0x0e, local);
                    var top = _code.Count;
                    Block(random.Next(1, 3), depth + 1);
                    Local(0x06, 0x11, 0x0c, local);
                    _code.AddRange([0x17, 0x59, 0x25]);
                    Local(0x0a, 0x13, 0x0e, local);
                    _code.Add(0x3a);
                    _code.AddRange(BitConverter.GetBytes(top - (_code.Count + 4)));
                    _counters--;
                    break;
                }
                case 8:
                    Expression(random.Next(2) == 0, 2);
                    _code.Add(0x26);
                    break;
                case 0 or 1:
                {
                    var arg = random.Next(_args.Length);
                    Expression(Wide(_args[arg]), 3);
                    if (random.Next(4) == 0) _code.AddRange([0xfe, 0x0b, (byte)arg, 0]); else _code.AddRange([0x10, (byte)arg]);
                    break;
                }
                default:
                {
                    if (_locals.Length == 3)
                        break;
                    var local = random.Next(_locals.Length - 3);
                    Expression(Wide(_locals[local]), 3);
                    Local(0x0a, 0x13, 0x0e, local);
                    break;
                }
            }
        }
    }

    // Условный переход вперёд; возвращает место смещения.
    private int Branch(int depth)
    {
        var wide = random.Next(2) == 0;
        Expression(wide, 2);
        if (random.Next(3) == 0)
        {
            _code.Add((byte)random.Next(0x39, 0x3b));
        }
        else
        {
            Expression(wide, 2);
            _code.Add((byte)random.Next(0x3b, 0x45));
        }
        return Hole();
    }

    private int Hole()
    {
        _code.AddRange([0, 0, 0, 0]);
        return _code.Count - 4;
    }

    private void Fill(int hole)
    {
        var bytes = BitConverter.GetBytes(_code.Count - (hole + 4));
        for (var k = 0; k < 4; k++)
            _code[hole + k] = bytes[k];
    }

    private void Local(byte tiny, byte small, byte full, int n)
    {
        if (n < 4 && random.Next(4) != 0) _code.Add((byte)(tiny + n));
        else if (random.Next(4) != 0) _code.AddRange([small, (byte)n]);
        else _code.AddRange([0xfe, full, (byte)n, 0]);
    }

    private void Constant(long v, bool wide)
    {
        if (wide && random.Next(2) == 0) { _code.Add(0x21); _code.AddRange(BitConverter.GetBytes(v)); return; }
        var small = (int)v;
        if (small is >= -1 and <= 8 && random.Next(4) != 0) _code.Add((byte)(0x16 + small));
        else if (small is >= -128 and < 128 && random.Next(4) != 0) _code.AddRange([0x1f, (byte)small]);
        else { _code.Add(0x20); _code.AddRange(BitConverter.GetBytes(small)); }
        if (wide) _code.Add((byte)(random.Next(2) == 0 ? 0x6a : 0x6e));
    }

    private void Expression(bool wide, int depth)
    {
        switch (depth == 0 ? random.Next(3) : random.Next(12))
        {
            case 0:
                Constant(random.Next(2) == 0 ? edges[random.Next(edges.Length)] : random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64), wide);
                return;
            case 1 or 2:
            {
                // Аргумент или переменная нужного типа, а если такой нет — с преобразованием.
                var n = random.Next(_args.Length + _locals.Length);
                Ty ty;
                if (n < _args.Length)
                {
                    ty = _args[n];
                    if (n < 4 && random.Next(4) != 0) _code.Add((byte)(0x02 + n)); else if (random.Next(4) != 0) _code.AddRange([0x0e, (byte)n]); else _code.AddRange([0xfe, 0x09, (byte)n, 0]);
                }
                else
                {
                    n -= _args.Length;
                    ty = _locals[n];
                    Local(0x06, 0x11, 0x0c, n);
                }
                if (Wide(ty) != wide) _code.Add(wide ? (byte)(random.Next(2) == 0 ? 0x6a : 0x6e) : (byte)(random.Next(2) == 0 ? 0x69 : 0x6d));
                return;
            }
            case 3:
            {
                Expression(wide, depth - 1);
                _code.Add((byte)random.Next(0x65, 0x67));
                return;
            }
            case 4:
            {
                Expression(wide, depth - 1);
                if (random.Next(4) != 0) Constant(random.Next(wide ? 64 : 32), false);
                else { Expression(false, depth - 1); Constant(wide ? 63 : 31, false); _code.Add(0x5f); }
                _code.Add((byte)random.Next(0x62, 0x65));
                return;
            }
            case 5 when !wide:
            {
                var of = random.Next(2) == 0;
                Expression(of, depth - 1);
                Expression(of, depth - 1);
                _code.AddRange([0xfe, (byte)random.Next(1, 6)]);
                return;
            }
            case 6:
            {
                Expression(random.Next(2) == 0, depth - 1);
                byte[] to = wide ? [0x6a, 0x6e, 0xd3, 0xe0] : [0x67, 0x68, 0x69, 0x6d, 0xd1, 0xd2];
                _code.Add(to[random.Next(to.Length)]);
                return;
            }
            case 7 when random.Next(3) == 0:
            {
                Expression(random.Next(2) == 0, depth - 1);
                byte[] to = wide ? [0x85, 0x89, 0xb9, 0xba, 0xd4, 0xd5, 0x8a, 0x8b] : [0x82, 0x83, 0x84, 0x86, 0x87, 0x88, 0xb3, 0xb4, 0xb5, 0xb6, 0xb7, 0xb8];
                _code.Add(to[random.Next(to.Length)]);
                return;
            }
            case 9 when wide && random.Next(2) == 0:
            {
                // int32 рядом со словом размера адреса
                var first = random.Next(2) == 0;
                Expression(first, depth - 1);
                Expression(!first, depth - 1);
                byte[] mixed = [0x58, 0x59, 0x5a, 0x5f, 0x60, 0x61, 0xd6];
                _code.Add(mixed[random.Next(mixed.Length)]);
                return;
            }
            case 8:
            {
                // dup: x op x
                Expression(wide, depth - 1);
                _code.AddRange([0x25, (byte)random.Next(0x58, 0x5b)]);
                return;
            }
            default:
            {
                Expression(wide, depth - 1);
                Expression(wide, depth - 1);
                byte[] common = [0x58, 0x59, 0x5a, 0x5f, 0x60, 0x61];
                byte[] rare = [0x5b, 0x5c, 0x5d, 0x5e, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xdb];
                _code.Add(random.Next(5) == 0 ? rare[random.Next(rare.Length)] : common[random.Next(common.Length)]);
                return;
            }
        }
    }
}
