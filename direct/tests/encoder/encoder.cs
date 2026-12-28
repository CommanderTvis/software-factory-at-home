#!/usr/bin/env dotnet
// Проверка кодировщика x64: выдаём тысячи инструкций и сверяем с тем, что в них видит objdump.
//   dotnet run --file direct/tests/encoder/encoder.cs            все проверки
//   dotnet run --file direct/tests/encoder/encoder.cs -- forms   ещё и список форм, которых у инструкций нет
//   dotnet run --file direct/tests/encoder/encoder.cs -- speed   скорость выдачи
#:property AllowUnsafeBlocks=true
#:property LangVersion=preview
#:property PublishAot=false
#:property Nullable=disable
#:property NoWarn=CA2265
#:include ../../compiler/Jit/Asm/Operands.cs
#:include ../../compiler/Jit/Asm/SseOp.cs
#:include ../../compiler/Jit/Asm/Assembler.cs
#:include ../../compiler/Jit/Asm/Simd.cs

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

using Sfah.Direct;

if (args.Contains("speed"))
    return Speed.Run();

var test = new Cases();
Integer.Add(test);
Vector.Add(test);
int bad = test.Check(args.Contains("forms"));
bad += Branches.Run();
Console.WriteLine(bad == 0 ? "encoder: всё сходится" : $"encoder: расхождений {bad}");
return bad == 0 ? 0 : 1;

/// <summary>Инструкции в одном буфере и ожидаемый текст каждой.</summary>
internal sealed class Cases
{
    public readonly Assembler A = new();
    private readonly List<(int Start, int End, string Text, string Group)> _list = [];

    /// <summary>group не null: форма может не существовать, тогда вся группа обязана быть (bad).</summary>
    public void Add(string text, Action<Assembler> emit, string group = null)
    {
        int start = A.Position;
        emit(A);
        _list.Add((start, A.Position, text, group));
        // После недопустимых байтов objdump должен снова попасть на границу инструкции
        if (group != null)
        {
            for (int i = 0; i < 15; i++)
                A.Nop();
        }
    }

    public int Check(bool forms)
    {
        int end = A.Position;
        A.Finish();
        string file = Path.GetTempFileName();
        File.WriteAllBytes(file, A.Code[..end].ToArray());
        var info = new ProcessStartInfo("objdump", ["-D", "-b", "binary", "-m", "i386:x86-64", "-M", "intel", "--no-show-raw-insn", "-w", file]) { RedirectStandardOutput = true };
        var seen = new Dictionary<int, string>();
        using (Process p = Process.Start(info))
        {
            while (p.StandardOutput.ReadLine() is { } line)
            {
                int colon = line.IndexOf(":\t", StringComparison.Ordinal);
                if (colon > 0 && int.TryParse(line.AsSpan(0, colon).Trim(), NumberStyles.HexNumber, null, out int at))
                    seen[at] = Regex.Replace(line[(colon + 2)..], @"\s+(#.*)?$", "");
            }
            p.WaitForExit();
            if (p.ExitCode != 0)
                throw new InvalidOperationException("objdump не отработал");
        }
        File.Delete(file);

        int failed = 0;
        var shown = new Dictionary<string, int>();
        var groups = new Dictionary<string, (int Good, int Bad)>();
        for (int i = 0; i < _list.Count; i++)
        {
            (int start, int next, string text, string group) = _list[i];
            string got = seen.GetValueOrDefault(start, "нет инструкции");
            // Вся длина занята одной инструкцией
            bool whole = (next == end || seen.ContainsKey(next));
            for (int k = start + 1; k < next && whole; k++)
                whole = !seen.ContainsKey(k);
            if (group != null)
            {
                (int good, int none) = groups.GetValueOrDefault(group);
                if (got.Contains("(bad)")) { groups[group] = (good, none + 1); continue; }
                groups[group] = (good + 1, none);
            }
            string a = Vector.Normalize(got, group != null), b = group != null ? text : Regex.Replace(text, " +", " ");
            if (group != null)
            {
                // Кодировка та, которую просили
                byte first = A.Code[start];
                string kind = group.Split(' ')[1];
                whole &= kind == (first == 0x62 ? "EVEX" : first is 0xC4 or 0xC5 ? "VEX" : "SSE");
                // Длина вектора; у остальных видов кортежа её проверяет масштаб смещения
                var tuple = (SseOp)((uint)Enum.Parse<SseOp>(group.Split(' ')[0]) & 0xF0000);
                if (kind == "VEX" && tuple is SseOp.TtFull or SseOp.TtFullMem && Regex.IsMatch(got, "[xyz]mm"))
                    whole &= got.Contains("ymm", StringComparison.OrdinalIgnoreCase) == (group.Split(' ')[2] == "32") || got.Contains("zmm", StringComparison.OrdinalIgnoreCase);
            }
            if (!whole || a != b)
            {
                failed++;
                if (shown.TryGetValue(group ?? b.Split(' ')[0], out int already) ? already < 1 : shown.Count < 200)
                    Console.WriteLine($"{start:x}: ждали '{b}', получили '{a}' ({got}) байты {Convert.ToHexString(A.Code[start..next])}");
                shown[group ?? b.Split(' ')[0]] = already + 1;
            }
        }
        // Форма либо есть целиком, либо её нет; у каждой инструкции есть хотя бы одна
        foreach ((string group, (int good, int none)) in groups)
        {
            if (good != 0 && none != 0)
            {
                failed++;
                Console.WriteLine($"{group}: {good} верных и {none} недопустимых");
            }
            else if (none != 0 && forms)
                Console.WriteLine($"нет формы: {group}");
        }
        foreach (var op in groups.GroupBy(g => g.Key.Split(' ')[0]))
        {
            if (op.All(g => g.Value.Good == 0))
            {
                failed++;
                Console.WriteLine($"{op.Key}: ни одной верной формы");
            }
        }
        Console.WriteLine($"инструкций {_list.Count}, байтов {end}, форм векторных {groups.Count(g => g.Value.Good > 0)}, несуществующих {groups.Count(g => g.Value.Good == 0)}");
        return failed;
    }
}

internal static class Integer
{
    private static readonly string[] R8 = ["al", "cl", "dl", "bl", "spl", "bpl", "sil", "dil", "r8b", "r9b", "r10b", "r11b", "r12b", "r13b", "r14b", "r15b"];
    private static readonly string[] R16 = ["ax", "cx", "dx", "bx", "sp", "bp", "si", "di", "r8w", "r9w", "r10w", "r11w", "r12w", "r13w", "r14w", "r15w"];
    private static readonly string[] R32 = ["eax", "ecx", "edx", "ebx", "esp", "ebp", "esi", "edi", "r8d", "r9d", "r10d", "r11d", "r12d", "r13d", "r14d", "r15d"];
    private static readonly string[] R64 = ["rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15"];
    public static readonly Reg[] All = [.. Enumerable.Range(0, 16).Select(i => (Reg)i)];
    private static readonly Reg[] Few = [Reg.RAX, Reg.RSP, Reg.RBP, Reg.RDI, Reg.R8, Reg.R12, Reg.R13, Reg.R15];
    private static readonly int[] Sizes = [1, 2, 4, 8];
    private static readonly int[] Disps = [0, 1, 127, 128, -1, -128, -129, 0x12345678, int.MinValue];

    public static string N(Reg r, int size) => (size switch { 1 => R8, 2 => R16, 4 => R32, _ => R64 })[(int)r];
    private static string P(int size) => size switch { 1 => "BYTE", 2 => "WORD", 4 => "DWORD", 8 => "QWORD", _ => "XMMWORD" } + " PTR ";
    private static string Hex(long v) => v < 0 ? "-0x" + (-v).ToString("x") : "0x" + v.ToString("x");
    /// <summary>objdump печатает константу беззнаковой в размере операнда.</summary>
    private static string I(int v, int size) => "0x" + (size switch { 1 => (byte)v, 2 => (ushort)v, 4 => (uint)v, _ => (ulong)v }).ToString("x");

    public static string Mem(in Addr a)
    {
        if (a.Symbol != null)
            throw new NotSupportedException();
        var s = new StringBuilder();
        if (a.Base != Reg.None)
            s.Append(N(a.Base, 8));
        if (a.HasIndex)
        {
            if (s.Length != 0) s.Append('+');
            s.Append(a.IsVector ? "v" + a.Index : N((Reg)a.Index, 8)).Append('*').Append(1 << a.ScaleLog);
        }
        if (s.Length == 0)
            return "ds:" + I(a.Disp, 8);
        bool forced = a.Base == Reg.None || ((int)a.Base & 7) == 5;
        if (a.Disp != 0 || forced)
            s.Append(a.Disp < 0 ? "-0x" : "+0x").Append(Math.Abs((long)a.Disp).ToString("x"));
        return $"[{s}]";
    }

    public static IEnumerable<Addr> FewAddrs()
    {
        yield return new Addr(Reg.RAX);
        yield return new Addr(Reg.RSP, 8);
        yield return new Addr(Reg.RBP);
        yield return new Addr(Reg.R12, 0x1000);
        yield return new Addr(Reg.R13, Reg.R14, 8);
        yield return new Addr(Reg.RBX, Reg.R9, 4, -64);
        yield return new Addr(Reg.R8, Reg.RCX, 2, 0x200);
        yield return new Addr(Reg.None, Reg.R10, 8, 16);
    }

    public static void Add(Cases t)
    {
        // Все виды адресов на одной инструкции
        foreach (Reg b in All.Append(Reg.None))
        {
            foreach (int d in Disps)
            {
                var plain = b == Reg.None ? Addr.Abs(d) : new Addr(b, d);
                t.Add($"mov edx,{(b == Reg.None ? P(4) + Mem(plain) : P(4) + Mem(plain))}", a => a.Mov(4, Reg.RDX, plain));
                foreach (Reg x in All)
                {
                    if (x == Reg.RSP)
                        continue;
                    foreach (int s in Sizes)
                    {
                        var m = new Addr(b, x, s, d);
                        t.Add($"lea r9,{Mem(m)}", a => a.Lea(8, Reg.R9, m));
                    }
                }
            }
        }

        foreach (int z in Sizes)
        {
            foreach (Reg d in All)
            {
                foreach (Reg s in All)
                {
                    foreach (AluOp op in Enum.GetValues<AluOp>())
                        t.Add($"{Name(op)} {N(d, z)},{N(s, z)}", a => a.Alu(op, z, d, s));
                    t.Add($"test {N(d, z)},{N(s, z)}", a => a.Test(z, d, s));
                    if (d != Reg.RAX && s != Reg.RAX || z == 1)
                        t.Add($"xchg {N(s, z)},{N(d, z)}", a => a.Xchg(z, d, s));
                    int mz = z == 8 ? 8 : 4;
                    t.Add($"mov {N(d, mz)},{N(s, mz)}", a => a.Mov(z, d, s));
                    if (z <= 2)
                        t.Add($"movzx {N(d, 4)},{N(s, z)}", a => a.Movzx(z, d, s));
                    if (z <= 4)
                    {
                        t.Add($"{(z == 4 ? "movsxd" : "movsx")} {N(d, 8)},{N(s, z)}", a => a.Movsx(z, 8, d, s));
                        if (z < 4)
                            t.Add($"movsx {N(d, 4)},{N(s, z)}", a => a.Movsx(z, 4, d, s));
                    }
                    t.Add($"crc32 {N(d, z == 8 ? 8 : 4)},{N(s, z)}", a => a.Crc32(z, d, s));
                    if (z == 1)
                        continue;
                    foreach (Cc cc in Enum.GetValues<Cc>())
                        t.Add($"cmov{Name(cc)} {N(d, z)},{N(s, z)}", a => a.Cmov(cc, z, d, s));
                    foreach (BitOp op in Enum.GetValues<BitOp>())
                        t.Add($"{op.ToString().ToLowerInvariant()} {N(d, z)},{N(s, z)}", a => a.Bit(op, z, d, s));
                    t.Add($"imul {N(d, z)},{N(s, z)}", a => a.Imul(z, d, s));
                    t.Add($"imul {N(d, z)},{N(s, z)},{I(-5, z)}", a => a.Imul(z, d, s, -5));
                    t.Add($"imul {N(d, z)},{N(s, z)},{I(0x1234, z)}", a => a.Imul(z, d, s, 0x1234));
                    t.Add($"bsf {N(d, z)},{N(s, z)}", a => a.Bsf(z, d, s));
                    t.Add($"bsr {N(d, z)},{N(s, z)}", a => a.Bsr(z, d, s));
                    t.Add($"popcnt {N(d, z)},{N(s, z)}", a => a.Popcnt(z, d, s));
                    t.Add($"tzcnt {N(d, z)},{N(s, z)}", a => a.Tzcnt(z, d, s));
                    t.Add($"lzcnt {N(d, z)},{N(s, z)}", a => a.Lzcnt(z, d, s));
                    t.Add($"shld {N(d, z)},{N(s, z)},0x7", a => a.Shld(z, d, s, 7));
                    t.Add($"shrd {N(d, z)},{N(s, z)},0x7", a => a.Shrd(z, d, s, 7));
                    t.Add($"shld {N(d, z)},{N(s, z)},cl", a => a.Shld(z, d, s));
                    t.Add($"shrd {N(d, z)},{N(s, z)},cl", a => a.Shrd(z, d, s));
                    if (z == 2)
                        continue;
                    t.Add($"adcx {N(d, z)},{N(s, z)}", a => a.Adcx(z, d, s));
                    t.Add($"adox {N(d, z)},{N(s, z)}", a => a.Adox(z, d, s));
                    foreach (Reg v in Few)
                    {
                        t.Add($"andn {N(d, z)},{N(v, z)},{N(s, z)}", a => a.Bmi(SseOp.Andn, z, d, v, s));
                        t.Add($"mulx {N(d, z)},{N(v, z)},{N(s, z)}", a => a.Bmi(SseOp.Mulx, z, d, v, s));
                        t.Add($"pdep {N(d, z)},{N(v, z)},{N(s, z)}", a => a.Bmi(SseOp.Pdep, z, d, v, s));
                        t.Add($"pext {N(d, z)},{N(v, z)},{N(s, z)}", a => a.Bmi(SseOp.Pext, z, d, v, s));
                        t.Add($"shlx {N(d, z)},{N(s, z)},{N(v, z)}", a => a.Bmi(SseOp.Shlx, z, d, v, s));
                        t.Add($"shrx {N(d, z)},{N(s, z)},{N(v, z)}", a => a.Bmi(SseOp.Shrx, z, d, v, s));
                        t.Add($"sarx {N(d, z)},{N(s, z)},{N(v, z)}", a => a.Bmi(SseOp.Sarx, z, d, v, s));
                        t.Add($"bextr {N(d, z)},{N(s, z)},{N(v, z)}", a => a.Bmi(SseOp.Bextr, z, d, v, s));
                        t.Add($"bzhi {N(d, z)},{N(s, z)},{N(v, z)}", a => a.Bmi(SseOp.Bzhi, z, d, v, s));
                    }
                    t.Add($"blsr {N(d, z)},{N(s, z)}", a => a.Bmi(SseOp.Blsr, z, d, Reg.None, s));
                    t.Add($"blsi {N(d, z)},{N(s, z)}", a => a.Bmi(SseOp.Blsi, z, d, Reg.None, s));
                    t.Add($"blsmsk {N(d, z)},{N(s, z)}", a => a.Bmi(SseOp.Blsmsk, z, d, Reg.None, s));
                    t.Add($"rorx {N(d, z)},{N(s, z)},0x9", a => a.Rorx(z, d, s, 9));
                }

                foreach (int v in new[] { 0, 1, 127, 128, -1, -128, -129, 0x1234, int.MaxValue, int.MinValue })
                {
                    if (z == 1 && v != (sbyte)v || z == 2 && v != (short)v)
                        continue;
                    foreach (AluOp op in Enum.GetValues<AluOp>())
                        t.Add($"{Name(op)} {N(d, z)},{I(v, z)}", a => a.Alu(op, z, d, v));
                    t.Add($"test {N(d, z)},{I(v, z)}", a => a.Test(z, d, v));
                }
                foreach (ShiftOp op in Enum.GetValues<ShiftOp>())
                {
                    string n = op.ToString().ToLowerInvariant();
                    t.Add($"{n} {N(d, z)},cl", a => a.Shift(op, z, d));
                    t.Add($"{n} {N(d, z)},1", a => a.Shift(op, z, d, 1));
                    t.Add($"{n} {N(d, z)},0x5", a => a.Shift(op, z, d, 5));
                }
                t.Add($"not {N(d, z)}", a => a.Not(z, d));
                t.Add($"neg {N(d, z)}", a => a.Neg(z, d));
                t.Add($"mul {N(d, z)}", a => a.Mul(z, d));
                t.Add($"imul {N(d, z)}", a => a.ImulWide(z, d));
                t.Add($"div {N(d, z)}", a => a.Div(z, d));
                t.Add($"idiv {N(d, z)}", a => a.Idiv(z, d));
                t.Add($"inc {N(d, z)}", a => a.Inc(z, d));
                t.Add($"dec {N(d, z)}", a => a.Dec(z, d));
                if (z >= 4)
                    t.Add($"bswap {N(d, z)}", a => a.Bswap(z, d));
                if (z > 1)
                {
                    foreach (BitOp op in Enum.GetValues<BitOp>())
                        t.Add($"{op.ToString().ToLowerInvariant()} {N(d, z)},0xd", a => a.Bit(op, z, d, 13));
                }

                foreach (Addr m in FewAddrs())
                {
                    string p = P(z) + Mem(m);
                    foreach (AluOp op in Enum.GetValues<AluOp>())
                    {
                        t.Add($"{Name(op)} {N(d, z)},{p}", a => a.Alu(op, z, d, m));
                        t.Add($"{Name(op)} {p},{N(d, z)}", a => a.Alu(op, z, m, d));
                    }
                    t.Add($"mov {p},{N(d, z)}", a => a.Mov(z, m, d));
                    t.Add($"test {p},{N(d, z)}", a => a.Test(z, m, d));
                    t.Add($"xchg {p},{N(d, z)}", a => a.Xchg(z, m, d));
                    t.Add($"xadd {p},{N(d, z)}", a => a.Xadd(z, m, d));
                    t.Add($"lock cmpxchg {p},{N(d, z)}", a => { a.Lock(); a.Cmpxchg(z, m, d); });
                    t.Add($"crc32 {N(d, z == 8 ? 8 : 4)},{p}", a => a.Crc32(z, d, m));
                    if (z <= 2)
                        t.Add($"movzx {N(d, 4)},{p}", a => a.Movzx(z, d, m));
                    if (z <= 4)
                        t.Add($"{(z == 4 ? "movsxd" : "movsx")} {N(d, 8)},{p}", a => a.Movsx(z, 8, d, m));
                    if (z < 4)
                        t.Add($"movsx {N(d, 4)},{p}", a => a.Movsx(z, 4, d, m));
                    if (z == 1)
                        continue;
                    t.Add($"lea {N(d, z)},{Mem(m)}", a => a.Lea(z, d, m));
                    t.Add($"cmovbe {N(d, z)},{p}", a => a.Cmov(Cc.BE, z, d, m));
                    t.Add($"imul {N(d, z)},{p}", a => a.Imul(z, d, m));
                    t.Add($"imul {N(d, z)},{p},0x7", a => a.Imul(z, d, m, 7));
                    t.Add($"imul {N(d, z)},{p},0x700", a => a.Imul(z, d, m, 0x700));
                    t.Add($"bsf {N(d, z)},{p}", a => a.Bsf(z, d, m));
                    t.Add($"bsr {N(d, z)},{p}", a => a.Bsr(z, d, m));
                    t.Add($"popcnt {N(d, z)},{p}", a => a.Popcnt(z, d, m));
                    t.Add($"tzcnt {N(d, z)},{p}", a => a.Tzcnt(z, d, m));
                    t.Add($"lzcnt {N(d, z)},{p}", a => a.Lzcnt(z, d, m));
                    t.Add($"movbe {N(d, z)},{p}", a => a.Movbe(z, d, m));
                    t.Add($"movbe {p},{N(d, z)}", a => a.Movbe(z, m, d));
                    if (z == 2)
                        continue;
                    t.Add($"mov {N(d, z)},{p}", a => a.Mov(z, d, m));
                    t.Add($"movnti {p},{N(d, z)}", a => a.Movnti(z, m, d));
                    t.Add($"adcx {N(d, z)},{p}", a => a.Adcx(z, d, m));
                    t.Add($"adox {N(d, z)},{p}", a => a.Adox(z, d, m));
                    t.Add($"andn {N(d, z)},{N(d, z)},{p}", a => a.Bmi(SseOp.Andn, z, d, d, m));
                    t.Add($"shlx {N(d, z)},{p},{N(d, z)}", a => a.Bmi(SseOp.Shlx, z, d, d, m));
                    t.Add($"blsr {N(d, z)},{p}", a => a.Bmi(SseOp.Blsr, z, d, Reg.None, m));
                    t.Add($"rorx {N(d, z)},{p},0x3", a => a.Rorx(z, d, m, 3));
                }
            }

            foreach (Addr m in FewAddrs())
            {
                string p = P(z) + Mem(m);
                foreach (int v in new[] { 0, -1, 127, 0x1234, int.MinValue })
                {
                    if (z == 1 && v != (sbyte)v || z == 2 && v != (short)v)
                        continue;
                    foreach (AluOp op in Enum.GetValues<AluOp>())
                        t.Add($"{Name(op)} {p},{I(v, z)}", a => a.Alu(op, z, m, v));
                    t.Add($"mov {p},{I(v, z)}", a => a.Mov(z, m, v));
                    t.Add($"test {p},{I(v, z)}", a => a.Test(z, m, v));
                }
                foreach (ShiftOp op in Enum.GetValues<ShiftOp>())
                {
                    string n = op.ToString().ToLowerInvariant();
                    t.Add($"{n} {p},cl", a => a.Shift(op, z, m));
                    t.Add($"{n} {p},1", a => a.Shift(op, z, m, 1));
                    t.Add($"{n} {p},0x5", a => a.Shift(op, z, m, 5));
                }
                t.Add($"not {p}", a => a.Not(z, m));
                t.Add($"neg {p}", a => a.Neg(z, m));
                t.Add($"mul {p}", a => a.Mul(z, m));
                t.Add($"imul {p}", a => a.ImulWide(z, m));
                t.Add($"div {p}", a => a.Div(z, m));
                t.Add($"idiv {p}", a => a.Idiv(z, m));
                t.Add($"lock inc {p}", a => { a.Lock(); a.Inc(z, m); });
                t.Add($"dec {p}", a => a.Dec(z, m));
                if (z > 1)
                    t.Add($"lock bts {p},0x7", a => { a.Lock(); a.Bit(BitOp.Bts, z, m, 7); });
            }
        }

        foreach (Reg d in All)
        {
            foreach (long v in new[] { 0, 1, int.MaxValue, 0x80000000L, uint.MaxValue, -1, int.MinValue, 0x100000000L, long.MinValue, int.MinValue - 1L })
            {
                string text = v == (long)(uint)v ? $"mov {N(d, 4)},0x{v:x}" : v == (int)v ? $"mov {N(d, 8)},0x{v:x}" : $"movabs {N(d, 8)},0x{v:x}";
                t.Add(text, a => a.MovImm(d, v));
            }
            t.Add($"xor {N(d, 4)},{N(d, 4)}", a => a.Zero(d));
            t.Add($"push {N(d, 8)}", a => a.Push(d));
            t.Add($"pop {N(d, 8)}", a => a.Pop(d));
            t.Add($"call {N(d, 8)}", a => a.Call(d));
            t.Add($"jmp {N(d, 8)}", a => a.Jmp(d));
            t.Add($"rex.W{((int)d >= 8 ? "B" : "")} jmp {N(d, 8)}", a => a.TailJmp(d));
            foreach (Cc cc in Enum.GetValues<Cc>())
                t.Add($"set{Name(cc)} {N(d, 1)}", a => a.Setcc(cc, d));
        }
        foreach (Addr m in FewAddrs())
        {
            t.Add($"push QWORD PTR {Mem(m)}", a => a.Push(m));
            t.Add($"call QWORD PTR {Mem(m)}", a => a.Call(m));
            string rex = "rex.W" + (m.HasIndex && m.Index >= 8 ? "X" : "") + (m.Base != Reg.None && (int)m.Base >= 8 ? "B" : "");
            t.Add($"{rex} jmp QWORD PTR {Mem(m)}", a => a.TailJmp(m));
            t.Add($"cmpxchg16b OWORD PTR {Mem(m)}", a => a.CmpxchgPair(16, m));
            t.Add($"cmpxchg8b QWORD PTR {Mem(m)}", a => a.CmpxchgPair(8, m));
            t.Add($"setg BYTE PTR {Mem(m)}", a => a.Setcc(Cc.G, m));
            int hint = 0;
            foreach (string h in new[] { "nta", "t0", "t1", "t2" })
            {
                int k = hint++;
                t.Add($"prefetch{h} BYTE PTR {Mem(m)}", a => a.Prefetch(k, m));
            }
        }
        t.Add("mov rax,QWORD PTR fs:0x0", a => a.Mov(8, Reg.RAX, Addr.Abs(0).WithFs()));
        t.Add("mov rax,QWORD PTR fs:[rcx+0x8]", a => a.Mov(8, Reg.RAX, new Addr(Reg.RCX, 8).WithFs()));
        t.Add("mov QWORD PTR gs:[rcx],r9", a => a.Mov(8, new Addr(Reg.RCX).WithGs(), Reg.R9));
        t.Add("push 0x7", a => a.Push(7));
        t.Add("push 0x700", a => a.Push(0x700));
        t.Add("cdq", a => a.Cdq(4)); t.Add("cqo", a => a.Cdq(8));
        t.Add("cwde", a => a.Cwde(4)); t.Add("cdqe", a => a.Cwde(8));
        t.Add("mfence", a => a.Mfence()); t.Add("lfence", a => a.Lfence()); t.Add("sfence", a => a.Sfence());
        t.Add("pause", a => a.Pause()); t.Add("serialize", a => a.Serialize());
        t.Add("int3", a => a.Int3()); t.Add("ud2", a => a.Ud2()); t.Add("ret", a => a.Ret());
        foreach ((int z, char c, string r) in new[] { (1, 'B', "al"), (2, 'W', "ax"), (4, 'D', "eax"), (8, 'Q', "rax") })
        {
            string p = P(z);
            t.Add($"rep movs {p}es:[rdi],{p}ds:[rsi]", a => a.RepMovs(z));
            t.Add($"rep stos {p}es:[rdi],{r}", a => a.RepStos(z));
            t.Add($"movs {p}es:[rdi],{p}ds:[rsi]", a => a.Movs(z));
            t.Add($"stos {p}es:[rdi],{r}", a => a.Stos(z));
        }
        string[] nops = ["nop", "xchg ax,ax", "nop DWORD PTR [rax]", "nop DWORD PTR [rax+0x0]", "nop DWORD PTR [rax+rax*1+0x0]", "nop WORD PTR [rax+rax*1+0x0]",
            "nop DWORD PTR [rax+0x0]", "nop DWORD PTR [rax+rax*1+0x0]", "nop WORD PTR [rax+rax*1+0x0]"];
        for (int i = 0; i < nops.Length; i++)
        {
            int n = i + 1;
            t.Add(nops[i], a => a.Nop(n));
        }
        t.Add("vzeroupper", a => a.Vzeroupper());
        foreach (bool vex in new[] { false, true })
        {
            t.Add($"{(vex ? "v" : "")}maskmovdqu xmm9,xmm2", a => { a.UseVex = vex; a.Maskmovdqu(Xmm.X9, Xmm.X2); a.UseVex = false; });
            t.Add($"{(vex ? "v" : "")}maskmovdqu xmm1,xmm12", a => { a.UseVex = vex; a.Maskmovdqu(Xmm.X1, Xmm.X12); a.UseVex = false; });
        }
    }

    private static string Name(AluOp op) => op.ToString().ToLowerInvariant();
    private static string Name(Cc cc) => cc.ToString().ToLowerInvariant();
}

internal static class Vector
{
    private static readonly HashSet<string> Plain = [.. "andn bextr blsi blsmsk blsr bzhi mulx pdep pext rorx sarx shlx shrx".Split(' ')];

    /// <summary>Регистры приводятся к номерам (v векторный, r целый, k маска), размер памяти убирается: он проверяется отдельно.</summary>
    public static string Normalize(string s, bool vector)
    {
        s = Regex.Replace(s, " +", " ");
        if (!vector)
            return s;
        s = Regex.Replace(s, @"^\{e?vex\} |\{1to\d+\}", "");
        s = Regex.Replace(s, @"\b[xyz]mm(\d+)", "v$1");
        s = Regex.Replace(s, @"\b(\w+) (PTR|BCST) ", m => m.Groups[2].Value == "BCST" ? "bcst " : "");
        // Целый операнд вне адреса
        return Regex.Replace(s, @"(?<=[ ,])(e?[abcd]x|e[sd]i|e[sb]p|r[abcd]x|r[sd]i|r[sb]p|r\d+d?)(?=[,{]|$)", m => "v" + Number(m.Value));
    }

    private static int Number(string r)
    {
        for (int z = 2; z <= 8; z *= 2)
        {
            for (int i = 0; i < 16; i++)
            {
                if (Integer.N((Reg)i, z) == r)
                    return i;
            }
        }
        throw new InvalidOperationException(r);
    }

    private static string Mnemonic(string n, int enc, bool isReg)
    {
        n = Regex.Replace(n, "(ToGpr|Mr|Merge|Evex)$", "");
        n = n.ToLowerInvariant();
        n = Regex.Replace(n, "^(vp?(gather|scatter).*|kmov.)msk$", "$1");
        n = Regex.Replace(n, "^(kmov.|vpbroadcast.)gpr$", "$1");
        n = Regex.Replace(n, "^(p(sll|srl|sra)[wdq]|vpsraq)i$", "$1");
        n = Regex.Replace(n, "^(vperm(pd|q))reg$", "$1");
        n = Regex.Replace(n, "^(vpermilp.)var$", "$1");
        n = Regex.Replace(n, "^(v?cvt\\w*?(2u?si|si2s[sdh]))(32|64)$", "$1");
        n = n == "movd32" ? "movd" : n == "movd64" ? "movq" : n;
        if (enc == 2)
        {
            n = n switch
            {
                "movdqa" => "vmovdqa32", "movdqu" => "vmovdqu32", "pand" or "por" or "pxor" or "pandn" => $"v{n}d",
                "roundps" or "roundpd" or "roundss" or "roundsd" => "vrndscale" + n[5..],
                _ => n
            };
        }
        else
        {
            n = Regex.Replace(n, "^(vbroadcast|vextract|vinsert)([fi])32x4$", "$1${2}128");
        }
        return enc != 0 && n[0] is not ('v' or 'k') && !Plain.Contains(n) ? "v" + n : n;
    }

    public static void Add(Cases t)
    {
        Xmm[][] low = [[0, (Xmm)1, (Xmm)2], [(Xmm)9, (Xmm)2, (Xmm)3], [(Xmm)4, (Xmm)13, (Xmm)5], [(Xmm)6, (Xmm)7, (Xmm)12], [(Xmm)15, (Xmm)14, (Xmm)11]];
        Xmm[][] high = [[0, (Xmm)1, (Xmm)2], [(Xmm)17, (Xmm)2, (Xmm)3], [(Xmm)4, (Xmm)22, (Xmm)5], [(Xmm)6, (Xmm)7, (Xmm)25], [(Xmm)9, (Xmm)18, (Xmm)20], [(Xmm)31, (Xmm)30, (Xmm)29]];
        foreach (string name in Enum.GetNames<SseOp>())
        {
            SseOp op = Enum.Parse<SseOp>(name);
            if ((op & (SseOp.Leg | SseOp.Vex | SseOp.Evex)) == 0 || (op & (SseOp)0xFF) == op || name is "Leg" or "Vex" or "Evex" || Plain.Contains(name.ToLowerInvariant()))
                continue;
            bool mr = name.EndsWith("Mr", StringComparison.Ordinal) || name is "Pextrb" or "Pextrw" or "Pextrd" or "Pextrq" or "Extractps" or "Vcvtps2ph"
                || name.StartsWith("Movnt", StringComparison.Ordinal) && name != "Movntdqa" || name.StartsWith("Vextract", StringComparison.Ordinal)
                || name.Contains("compress") || name.Contains("scatter") || Regex.IsMatch(name, "^Vpmov(u?s)?(wb|dw|db|qw|qd|qb)$");
            bool gather = name.Contains("gather") || name.Contains("scatter");
            bool two = (op & SseOp.Nds) != 0, ext = (op & SseOp.Ext0) != 0, imm = (op & SseOp.Ib) != 0;
            bool needMask = gather && (op & SseOp.Evex) != 0;
            bool k = name[0] == 'K';
            bool implicit0 = (op & SseOp.Vex) == 0 && name is "Blendvps" or "Blendvpd" or "Pblendvb" or "Sha256rnds2";
            string kindText = ((SseOp)((uint)op & 0xF0000)).ToString();
            for (int enc = 0; enc < 3; enc++)
            {
                if ((op & (enc == 0 ? SseOp.Leg : enc == 1 ? SseOp.Vex : SseOp.Evex)) == 0)
                    continue;
                foreach (int vl in enc == 0 || k ? new[] { 16 } : enc == 1 ? new[] { 16, 32 } : new[] { 16, 32, 64 })
                {
                    string mn = Mnemonic(name, enc, true);
                    int e = enc, l = vl;
                    foreach (Xmm[] set in enc == 2 ? high : low)
                    {
                        int r = (int)set[0], v = (int)set[1], m = (int)set[2];
                        // Регистры масок и целые не бывают старше
                        if (k) { r &= 7; v &= 7; m &= 7; }
                        bool dstMask = enc == 2 && Regex.IsMatch(name, "cmp|Vptest|fpclass|shufbitqmb|2m$|p2inter");
                        if (dstMask) r = name.Contains("inter") ? r & 6 : r & 7;
                        if (Regex.IsMatch(name, "Vpmovm2")) m &= 7;
                        if (enc == 2 && Regex.IsMatch(name, "2u?si|^Kmov")) r &= 15;
                        if (enc == 2 && Regex.IsMatch(name, "si2s|Gpr|^Movd(32|64)|^Pextr|^Extractps|^Pinsr|^Vmovw")) m &= 15;
                        if (enc == 0) { if (two) v = r; if (ext) v = m; }
                        int i = imm ? 0x55 : -1;
                        string tail = imm ? ",0x55" : implicit0 ? ",v0" : "";
                        int reg = ext ? 0 : r;
                        bool dstK = k || dstMask;
                        string rt = (dstK ? "k" : "v") + r, vt = (k ? "k" : "v") + v, mt = (k || Regex.IsMatch(name, "Vpmovm2") ? "k" : "v") + m;
                        if (name.StartsWith("Kmov", StringComparison.Ordinal))
                        {
                            if (name.EndsWith("ToGpr", StringComparison.Ordinal)) rt = "v" + r;
                            else if (name.EndsWith("Gpr", StringComparison.Ordinal)) mt = "v" + m;
                        }
                        if (name is "Vblendvps" or "Vblendvpd" or "Vpblendvb") { i = 0x50; tail = ",v5"; }
                        // У новых целочисленных масочных команд второй источник печатается четвёрткой
                        string regs = enc == 0 && ext ? mt : enc == 0 && two ? $"{rt},{mt}" : ext ? $"{vt},{mt}" : two ? $"{rt},{vt},{mt}" : mr ? $"{mt},{rt}" : $"{rt},{mt}";
                        EvexOpt mask = needMask ? EvexOpt.Mask(KReg.K3) : default;
                        bool memoryOnly = name is "Movss" or "MovssMr" or "Movsd" or "MovsdMr" or "Vmovsh" or "VmovshMr"
                            or "Movlps" or "MovlpsMr" or "Movhps" or "MovhpsMr" or "Movlpd" or "MovlpdMr" or "Movhpd" or "MovhpdMr";
                        if (!gather && !memoryOnly)
                            t.Add($"{mn} {regs}{tail}", a => { a.UseVex = e != 0; Emit(a, op, l, reg, two || ext ? v : -1, m, i, e); }, $"{name} {Enc(enc)} {vl} регистры");

                        Addr[] mems = gather
                            ? [new Addr(Reg.RAX, (Xmm)m, 4, 64), new Addr(Reg.R12, (Xmm)m, 8), new Addr(Reg.R13, (Xmm)(m ^ 8), 1, 7)]
                            : [new Addr(Reg.RAX), new Addr(Reg.R12, 64), new Addr(Reg.RBP, Reg.R9, 4, 128), new Addr(Reg.RSP, 0x1040), new Addr(Reg.R13, 4), new Addr(Reg.R14, -1024)];
                        foreach (Addr mem in mems)
                        {
                            string at = Integer.Mem(mem);
                            string text = needMask
                                ? name.Contains("scatter") ? $"{at}{{k3}},{rt}" : $"{rt}{{k3}},{at}"
                                : gather ? $"{rt},{at},{vt}"
                                : enc == 0 && two ? $"{rt},{at}" : ext ? $"{vt},{at}" : two ? mr ? $"{at},{vt},{rt}" : $"{rt},{vt},{at}" : mr ? $"{at},{rt}" : $"{rt},{at}";
                            if (name is "Movhlps" or "Movlhps")
                                continue;
                            if (enc == 0 && ext)
                                continue;       // сдвиг на константу бывает только у регистра
                            if (gather && enc == 1 && (r == v || r == mem.Index || v == mem.Index))
                                continue;
                            if (enc == 2 && kindText is "0" or "None" || k && !name.StartsWith("Kmov", StringComparison.Ordinal))
                                continue;
                            t.Add($"{mn} {text}{tail}", a => { a.UseVex = e != 0; EmitMem(a, op, l, reg, two || ext ? v : -1, mem, i, e, mask); }, $"{name} {Enc(enc)} {vl} память");
                        }
                    }
                    if (enc != 2 || needMask)
                        continue;

                    // Маска, обнуление, размножение, округление
                    bool maskDst = Regex.IsMatch(name, "cmp|Vptest|fpclass|shufbitqmb|p2inter");
                    string d1 = maskDst ? "k2" : "v18", ops = ext ? "v19,v21" : two ? $"{d1},v19,v21" : mr ? "v21,v18" : $"{d1},v21";
                    int dr = maskDst ? 2 : 18;
                    if (((uint)op & 0xF0000) == 0 || Regex.IsMatch(name, "2u?si|si2s|Gpr|^Movd(32|64)|^Pextr|^Extractps|^Pinsr|^Vmovw|^Movh|^Movl|^Movnt|^Pslldq|^Psrldq|^Insertps|comis|^Psadbw|p2inter|^Aes|^Pclm|^Movd32|^Movq|^Movd(qa|qu|32|64)?(Mr)?$|^Mov[ua]p.Mr|^Vmovdq.*Mr|^Movs[sd](Mr)?$|^Vmovsh(Mr)?$"))
                        continue;
                    string it = imm ? ",0x55" : "";
                    int im = imm ? 0x55 : -1;
                    int vv = two || ext ? 19 : -1;
                    int comma = ops.IndexOf(',');
                    t.Add($"{mn} {ops[..comma]}{{k5}}{ops[comma..]}{it}", a => a.Vec(op, l, ext ? 0 : dr, vv, 21, im, EvexOpt.Mask(KReg.K5)), $"{name} EVEX {vl} маска");
                    bool noZero = maskDst;
                    if (!noZero)
                        t.Add($"{mn} {ops[..comma]}{{k5}}{{z}}{ops[comma..]}{it}", a => a.Vec(op, l, ext ? 0 : dr, vv, 21, im, EvexOpt.Mask(KReg.K5, true)), $"{name} EVEX {vl} обнуление");
                    if (kindText is "TtFull" or "TtHalf" && !name.EndsWith("Mr", StringComparison.Ordinal))
                    {
                        var bm = new Addr(Reg.RAX, 64);
                        string bt = ext ? "v19,bcst [rax+0x40]" : two ? $"{d1},v19,bcst [rax+0x40]" : $"{d1},bcst [rax+0x40]";
                        t.Add($"{mn} {bt}{it}", a => a.Vec(op, l, ext ? 0 : dr, vv, bm, im, EvexOpt.Broadcast), $"{name} EVEX {vl} размножение");
                    }
                }
            }
        }
        foreach ((SseOp op, int vl, string text) in new[] { (SseOp.Addps, 64, "vaddps v1,v2,v3"), (SseOp.Mulsd, 16, "vmulsd v1,v2,v3"), (SseOp.Vfmadd213pd, 64, "vfmadd213pd v1,v2,v3") })
        {
            int i = 0;
            foreach (string mode in new[] { "{rn-sae}", "{rd-sae}", "{ru-sae}", "{rz-sae}" })
            {
                int k = i++;
                t.Add($"{text}{mode}", a => a.Vec(op, vl, 1, 2, 3, -1, EvexOpt.Round(k)), $"{op} EVEX {vl} округление");
            }
        }
        t.Add("vmaxps v1,v2,v3{sae}", a => a.Vec(SseOp.Maxps, 64, 1, 2, 3, -1, EvexOpt.Sae), "Maxps EVEX 64 sae");
        t.A.UseVex = false;
    }

    private static string Enc(int enc) => enc == 0 ? "SSE" : enc == 1 ? "VEX" : "EVEX";

    /// <summary>EVEX навязывается старшим регистром или маской k0 с лишним битом нельзя, поэтому у общей инструкции снимается признак VEX.</summary>
    private static SseOp Force(SseOp op, int enc) => enc == 2 ? op & ~(SseOp.Vex | SseOp.Leg) : op;

    private static void Emit(Assembler a, SseOp op, int vl, int reg, int v, int m, int imm, int enc) => a.Vec(Force(op, enc), vl, reg, v, m, imm);
    private static void EmitMem(Assembler a, SseOp op, int vl, int reg, int v, in Addr m, int imm, int enc, EvexOpt opt) => a.Vec(Force(op, enc), vl, reg, v, m, imm, opt);
}

/// <summary>Метки и укорачивание: случайные программы, каждая сверяется с медленным независимым расчётом.</summary>
internal static class Branches
{
    public static int Run()
    {
        var rnd = new Random(12345);
        var a = new Assembler();
        int failed = 0, shorts = 0, longs = 0;
        for (int round = 0; round < 3000; round++)
        {
            a.Reset();
            int n = rnd.Next(1, 60);
            var labels = new Label[n];
            for (int i = 0; i < n; i++)
                labels[i] = a.NewLabel();
            var ends = new List<(Label End, int Target, int Kind)>();   // метка сразу после инструкции
            var refs = new List<(Label After, string Symbol)>();
            for (int i = 0; i < n; i++)
            {
                if (rnd.Next(8) == 0)
                    a.Align(1 << rnd.Next(2, 6));
                a.Bind(labels[i]);
                int bytes = rnd.Next(4) == 0 ? rnd.Next(200) : rnd.Next(30);
                for (int k = 0; k < bytes; k++)
                    a.Int3();
                int to = rnd.Next(n);
                switch (rnd.Next(6))
                {
                    case 0: a.Jmp(labels[to]); ends.Add((a.Mark(), to, 16)); break;
                    case 1: a.Call(labels[to]); ends.Add((a.Mark(), to, 32)); break;
                    case 2: a.Lea(8, Reg.RAX, Addr.Rip(labels[to])); ends.Add((a.Mark(), to, 33)); break;
                    case 3: a.Call($"s{i}"); refs.Add((a.Mark(), $"s{i}")); break;
                    default: Cc cc = (Cc)rnd.Next(16); a.Jcc(cc, labels[to]); ends.Add((a.Mark(), to, (int)cc)); break;
                }
            }
            a.Finish();
            ReadOnlySpan<byte> code = a.Code;
            foreach ((Label end, int target, int kind) in ends)
            {
                int e = a.OffsetOf(end), want = a.OffsetOf(labels[target]);
                bool far = kind switch
                {
                    16 => e >= 5 && code[e - 5] == 0xE9 && e + BitConverter.ToInt32(code[(e - 4)..]) == want,
                    32 => e >= 5 && code[e - 5] == 0xE8 && e + BitConverter.ToInt32(code[(e - 4)..]) == want,
                    33 => e >= 7 && code[e - 6] == 0x8D && e + BitConverter.ToInt32(code[(e - 4)..]) == want,
                    _ => e >= 6 && code[e - 6] == 0x0F && code[e - 5] == (0x80 | kind) && e + BitConverter.ToInt32(code[(e - 4)..]) == want,
                };
                bool near = kind <= 16 && e >= 2 && code[e - 2] == (kind == 16 ? 0xEB : 0x70 | kind) && e + (sbyte)code[e - 1] == want;
                // Длинный остаётся, только если короткий мог не достать: запас на выравнивания
                if (!far && !near || !near && kind <= 16 && Math.Abs(want - e) < 128 - 31 * 9 / 9 * 3)
                {
                    failed++;
                    Console.WriteLine($"раунд {round}: переход {kind} на {target}, конец {e}, цель {want}");
                }
                if (kind <= 16) { if (near) shorts++; else longs++; }
            }
            ReadOnlySpan<Reloc> relocs = a.Relocs;
            for (int i = 0; i < relocs.Length; i++)
            {
                int e = a.OffsetOf(refs[i].After);
                if ((string)relocs[i].Target != refs[i].Symbol || relocs[i].Offset != e - 4 || code[e - 5] != 0xE8)
                {
                    failed++;
                    Console.WriteLine($"раунд {round}: ссылка {refs[i].Symbol} сдвинута");
                }
            }
        }
        Console.WriteLine($"переходов коротких {shorts}, длинных {longs}");

        // Слагаемое в ссылке учитывает байты после поля
        a.Reset();
        a.Alu(AluOp.Cmp, 4, Addr.Rip("s", 8), 0x1234);
        a.Alu(AluOp.Cmp, 4, Addr.Rip("s"), 1);
        a.Vec(SseOp.Pshufd, 16, 1, -1, Addr.Rip("s"), 7);
        a.Finish();
        int[] addends = [8 - 4, -1, -1];
        for (int i = 0; i < 3; i++)
        {
            if (BitConverter.ToInt32(a.Code[a.Relocs[i].Offset..]) != addends[i])
            {
                failed++;
                Console.WriteLine($"слагаемое {i} неверно");
            }
        }
        return failed;
    }
}

internal static class Speed
{
    public static int Run()
    {
        var a = new Assembler { UseVex = true };
        for (int pass = 0; pass < 5; pass++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var w = Stopwatch.StartNew();
            const int Methods = 20000;
            long count = 0, bytes = 0;
            for (int m = 0; m < Methods; m++)
            {
                a.Reset();
                Label loop = a.Mark(), done = a.NewLabel();
                for (int i = 0; i < 40; i++)
                {
                    a.Mov(8, Reg.RAX, new Addr(Reg.RDI, 8 + i));
                    a.Alu(AluOp.Add, 4, Reg.RAX, Reg.RCX);
                    a.Alu(AluOp.Cmp, 4, Reg.RAX, i * 7);
                    a.Jcc(Cc.L, done);
                    a.Vec(SseOp.Addsd, 16, Xmm.X1, Xmm.X2, Xmm.X3);
                    a.Mov(8, new Addr(Reg.RBP, -8 * i), Reg.RDX);
                }
                a.Jcc(Cc.NE, loop);
                a.Bind(done);
                a.Ret();
                a.Finish();
                count += 242; bytes += a.Position;
            }
            double s = w.Elapsed.TotalSeconds;
            Console.WriteLine($"{count / s / 1e6:0.0} млн инструкций/с, {bytes / s / 1e6:0} МБ/с, выделено {GC.GetAllocatedBytesForCurrentThread() - before} байт");
        }
        return 0;
    }
}
