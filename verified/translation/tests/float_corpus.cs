// Программа для проверки прямого компилятора: методы с дробными числами, написанные руками, и случайные.
// dotnet run --file verified/translation/tests/float_corpus.cs -- <папка> [случайных методов] [начальное число]
// В папке появятся Program.cs и csproj. Собранная программа зовёт каждый метод на особых значениях и печатает ответы: вывод
// стандартного NativeAOT и прямого компилятора обязан совпасть. С SFAH_DIRECT_PAIRS=<файл> прямой компилятор запишет пары
// «IL и код»; строки с «[floats]M.» берёт tests/float_pairs.rs. Константы в них записаны байтами: `место:=байты`.
#:property PublishAot=false
using System.Text;

var folder = Directory.CreateDirectory(args[0]).FullName;
var count = args.Length > 1 ? int.Parse(args[1]) : 300;
var random = new Random(args.Length > 2 ? int.Parse(args[2]) : 1);

string[] numbers = ["float", "double", "int", "uint", "long", "ulong", "short", "byte", "sbyte", "ushort"];
var all = new StringBuilder();
foreach (var f in (string[])["float", "double"])
{
    foreach (var (name, op) in ((string, string)[])[("Add", "+"), ("Sub", "-"), ("Mul", "*"), ("Div", "/"), ("Rem", "%")])
    {
        all.AppendLine($"    public static {f} {name}_{f}({f} a, {f} b) => a {op} b;");
        all.AppendLine($"    public static double {name}_mixed_{f}({f} a, double b) => b {op} a;");
        all.AppendLine($"    public static {f} {name}_const_{f}({f} a) => 1.5f {op} a {op} 3;");
        all.AppendLine($"    public static {f} {name}_self_{f}({f} a) => a {op} a;");
    }
    foreach (var (name, op) in ((string, string)[])[("Lt", "<"), ("Le", "<="), ("Gt", ">"), ("Ge", ">="), ("Eq", "=="), ("Ne", "!=")])
    {
        all.AppendLine($"    public static bool {name}_{f}({f} a, {f} b) => a {op} b;");
        all.AppendLine($"    public static bool {name}_not_{f}({f} a, {f} b) => !(a {op} b);");
        all.AppendLine($"    public static int {name}_branch_{f}({f} a, {f} b, int c) {{ if (a {op} b) return c + 1; return c - 7; }}");
        all.AppendLine($"    public static int {name}_branch_not_{f}({f} a, {f} b, int c) {{ if (!(a {op} b)) c = c * 3; return c - 7; }}");
        all.AppendLine($"    public static {f} {name}_select_{f}({f} a, {f} b) => a {op} b ? a : b;");
        all.AppendLine($"    public static long {name}_pick_{f}({f} a, {f} b, long c, long d) => a {op} b ? c : d;");
        all.AppendLine($"    public static bool {name}_zero_{f}({f} a) => a {op} 0;");
        all.AppendLine($"    public static bool {name}_and_{f}({f} a, {f} b, {f} c) => a {op} b && b {op} c;");
    }
    foreach (var n in numbers.Where(n => n != f))
    {
        all.AppendLine($"    public static {n} To_{n}_{f}({f} a) => unchecked(({n})a);");
        all.AppendLine($"    public static {f} From_{n}_{f}({n} a) => a{(n == "double" ? " > 1 ? 1 : (float)a" : "")};");
        all.AppendLine($"    public static {f} Sum_{n}_{f}({f} a, {n} b) => ({f})(a + b);");
        if (n is not ("float" or "double"))
            all.AppendLine($"    public static {n} Checked_{n}_{f}({f} a) => checked(({n})a);");
    }
    all.AppendLine($$"""
        public static {{f}} Neg_{{f}}({{f}} a) => -a;
        public static {{f}} Abs_{{f}}({{f}} a) => a < 0 ? -a : a;
        public static {{f}} Clamp_{{f}}({{f}} a, {{f}} lo, {{f}} hi) => a < lo ? lo : a > hi ? hi : a;
        public static {{f}} Zero_{{f}}() => 0;
        public static {{f}} Constant_{{f}}() => 0.1f;
        public static {{f}} Second_{{f}}(int x, {{f}} a, long y, {{f}} b) => b;
        public static {{f}} Newton_{{f}}({{f}} a) { {{f}} x = a; for (int i = 0; i < 6; i++) x = (x + a / x) / 2; return x; }
        public static {{f}} Harmonic_{{f}}(byte n) { {{f}} s = 0; for (int i = 1; i <= n; i++) s += ({{f}})1 / i; return s; }
        public static {{f}} Horner_{{f}}({{f}} x) => ((((x * 0.5f + 1) * x - 2.25f) * x + 0.125f) * x - 7) * x + 1;
        public static int Halvings_{{f}}({{f}} x) { int n = 0; while (x > 1 && n < 2000) { x /= 2; n++; } return n; }
        public static {{f}} Eight_{{f}}({{f}} a, {{f}} b, {{f}} c, {{f}} d, {{f}} e, {{f}} f, {{f}} g, {{f}} h) => a - b * c + d / e - f * g + h;
        public static {{f}} Rotate_{{f}}({{f}} a, {{f}} b, {{f}} c, byte n) { for (int i = 0; i < n; i++) { {{f}} t = a; a = b; b = c; c = t; } return a - b * 2 + c * 3; }
        public static {{f}} Pressure_{{f}}({{f}} a, {{f}} b, {{f}} c, {{f}} d, byte n) {
            {{f}} e = a * b, f = c * d, g = a + c, h = b + d, i = c - a, j = d - b, k = a * c, l = b * d, m = a - d, o = b - c, p = a / 3, q = b / 5, r = c / 7, s = d / 9, t = a + 1, u = b + 2, v = c + 3;
            for (int z = 0; z < n; z++) { e += f; f -= g; g *= 0.5f; h += i; i -= j; j += k; k -= l; l += m; m -= o; o += p; p -= q; q += r; r -= s; s += t; t -= u; u += v; v -= e; }
            return a + b + c + d + e + f + g + h + i + j + k + l + m + o + p + q + r + s + t + u + v; }
        public static {{f}} Across_{{f}}({{f}} a, {{f}} b, {{f}} c, int x) { {{f}} r = a % b; return r * c + b - a + x; }
        public static long Mixture_{{f}}({{f}} a, long x, {{f}} b, int y, ulong z) { {{f}} s = a * x + b * y - z; return s > b ? (long)s : (long)(ulong)(b - s); }
    """);
}

for (var n = 0; n < count; n++)
{
    string[] types = ["float", "double", "float", "double", "int", "long", "uint", "ulong"];
    var scope = new List<(string Name, string Type)>();
    for (var k = 0; k < random.Next(1, 6); k++)
        scope.Add(("a" + k, types[random.Next(types.Length)]));
    var head = string.Join(", ", scope.Select(v => v.Type + " " + v.Name));
    var ret = types[random.Next(types.Length)];
    var body = new StringBuilder();
    for (var k = random.Next(5); k > 0; k--)
    {
        if (random.Next(3) == 0)
        {
            var (name, type) = scope[random.Next(scope.Count)];
            body.Append($"if ({Condition(scope)}) {name} = ({type})({Value(scope, 2)}); ");
        }
        else if (random.Next(4) == 0)
        {
            var (name, type) = scope[random.Next(scope.Count)];
            body.Append($"for (int i{k} = 0; i{k} < {random.Next(1, 6)}; i{k}++) {name} = ({type})({Value(scope, 2)}); ");
        }
        else
        {
            var type = types[random.Next(types.Length)];
            body.Append($"{type} v{k} = ({type})({Value(scope, 3)}); ");
            scope.Add(("v" + k, type));
        }
    }
    all.AppendLine($"    public static {ret} Random{n}({head}) {{ unchecked {{ {body}return ({ret})({Value(scope, 3)}); }} }}");
}

string Condition(List<(string Name, string Type)> scope) =>
    $"{(random.Next(4) == 0 ? "!" : "")}({Real(scope, 1)} {new[] { "<", "<=", ">", ">=", "==", "!=" }[random.Next(6)]} {Real(scope, 1)}){(random.Next(4) == 0 ? $" {(random.Next(2) == 0 ? "&&" : "||")} {Condition(scope)}" : "")}";

// Дробное выражение: к нему всегда можно приписать знак и операцию.
string Real(List<(string Name, string Type)> scope, int depth) => depth == 0 || random.Next(5) == 0
    ? $"({new[] { "float", "double" }[random.Next(2)]}){scope[random.Next(scope.Count)].Name}"
    : random.Next(8) switch
    {
        0 => $"(-{Real(scope, depth - 1)})",
        1 => $"((double){Real(scope, depth - 1)})",
        2 => $"((float){Real(scope, depth - 1)})",
        3 => $"(({new[] { "float", "double" }[random.Next(2)]})({new[] { "int", "long", "uint", "ulong", "short", "byte" }[random.Next(6)]}){Real(scope, depth - 1)})",
        4 => new[] { "0.5f", "1.0", "(-0.0)", "3.7", "1e10", "0f", "2147483648.0", "1e-3f" }[random.Next(8)],
        5 => $"({Condition(scope)} ? {Real(scope, depth - 1)} : {Real(scope, depth - 1)})",
        _ => $"({Real(scope, depth - 1)} {new[] { "+", "-", "*", "/", "+", "-", "*", "/", "%" }[random.Next(9)]} {Real(scope, depth - 1)})",
    };

string Value(List<(string Name, string Type)> scope, int depth) => Real(scope, depth);

// Вызовы: перебор особых значений по каждому аргументу, у NaN биты не печатаются.
var calls = new StringBuilder();
foreach (var line in all.ToString().Split('\n').Where(l => l.Contains("public static")))
{
    var head = line.Trim()["public static ".Length..];
    var open = head.IndexOf('(');
    var name = head[..open].Split(' ')[1];
    var types = head[(open + 1)..head.IndexOf(')')].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(a => a.Trim().Split(' ')[0]).ToArray();
    calls.AppendLine($"        {{ var r = new Sampler(\"{name}\"); for (int k = 0; k < {(types.Length == 0 ? 1 : 400)}; k++) r.Next(() => Sampler.Text(M.{name}({string.Join(", ", types.Select(t => "r." + t + "_()"))}))); r.Done(); }}");
}
File.WriteAllText(Path.Combine(folder, "Program.cs"), $$"""
#pragma warning disable
using System;
using System.Runtime.CompilerServices;

static class M
{
{{all.ToString().Replace("    public static", "    [MethodImpl(MethodImplOptions.NoInlining)] public static")}}}

sealed class Sampler(string name)
{
    static readonly double[] Edges = [0, 1, 1.5, 0.5, 2, 3, 0.1, 127.5, 128, 255.9, 256, 32767.5, 32768, 65536, 2147483647, 2147483647.5, 2147483648, 4294967295, 4294967295.5, 4294967296, 9223372036854774784, 9223372036854775808,
        9223372036854777856, 18446744073709549568, 18446744073709551616.0, 1e300, 1e-300, 5e-324, 3.4e38, 1e-45, double.PositiveInfinity, double.NaN, double.MaxValue];
    static readonly long[] Wholes = [0, 1, 2, 7, -1, 127, 255, 32768, 65535, int.MaxValue, int.MinValue, uint.MaxValue, 1L << 32, long.MaxValue, long.MinValue, (1L << 24) + 1, (1L << 53) + 1, (1L << 62) + (1L << 38) + 1, long.MinValue + (1L << 39) + 1, long.MinValue + (1L << 10) + 1];
    readonly Random _random = new(1);
    readonly System.Text.StringBuilder _line = new();
    public double double_() { double d = Edges[_random.Next(Edges.Length)]; return _random.Next(2) == 0 ? d : -d; }
    public float float_() => (float)double_();
    public long long_() => _random.Next(3) == 0 ? _random.NextInt64(long.MinValue, long.MaxValue) >> _random.Next(64) : Wholes[_random.Next(Wholes.Length)];
    public ulong ulong_() => (ulong)long_();
    public int int_() => (int)long_();
    public uint uint_() => (uint)long_();
    public short short_() => (short)long_();
    public ushort ushort_() => (ushort)long_();
    public byte byte_() => (byte)long_();
    public sbyte sbyte_() => (sbyte)long_();
    public static string Text<T>(T v) => v switch
    {
        float f => float.IsNaN(f) ? "NaN" : BitConverter.SingleToInt32Bits(f).ToString("x"), double d => double.IsNaN(d) ? "NaN" : BitConverter.DoubleToInt64Bits(d).ToString("x"), var o => o.ToString(),
    };
    public void Next(Func<string> call) { try { _line.Append(' ').Append(call()); } catch (OverflowException) { _line.Append(" O"); } }
    public void Done() => Console.WriteLine(name + _line);
}

static class Program
{
    static void Main()
    {
{{calls}}    }
}
""");
File.WriteAllText(Path.Combine(folder, "corpus.csproj"), """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
    <InvariantGlobalization>true</InvariantGlobalization>
  </PropertyGroup>
</Project>
""");
Console.WriteLine($"методов {calls.ToString().Split('\n').Length - 1}");
