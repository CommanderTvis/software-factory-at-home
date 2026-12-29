// Программа для проверки прямого компилятора: целочисленные методы, написанные руками, и случайные.
// dotnet run --file verified/translation/tests/corpus.cs -- <папка> [случайных методов] [начальное число]
// В папке появятся Program.cs и corpus.csproj. Её публикуют прямым компилятором с SFAH_DIRECT_PAIRS=<файл>,
// а файл проверяет `translation check <файл>`.
#:property PublishAot=false
using System.Text;

var folder = Directory.CreateDirectory(args[0]).FullName;
var count = args.Length > 1 ? int.Parse(args[1]) : 1000;
var random = new Random(args.Length > 2 ? int.Parse(args[2]) : 1);
string[] types = ["int", "uint", "long", "ulong", "int", "long", "short", "byte", "sbyte", "ushort", "bool"];

const string Samples = """
    static int Gcd(int a, int b) { while (b != 0) { int t = a % b; a = b; b = t; } return a; }
    static uint GcdU(uint a, uint b) { while (b != 0) { uint t = a % b; a = b; b = t; } return a; }
    static int Bits(uint x) { int n = 0; while (x != 0) { x &= x - 1; n++; } return n; }
    static int BitsFast(uint x) { x -= (x >> 1) & 0x55555555; x = (x & 0x33333333) + ((x >> 2) & 0x33333333); return (int)((((x + (x >> 4)) & 0x0f0f0f0f) * 0x01010101) >> 24); }
    static long Factorial(int n) { long r = 1; for (int i = 2; i <= n; i++) r *= i; return r; }
    static int Sum(int n) { int s = 0; for (int i = 0; i < n; i++) s += i; return s; }
    static int SumDown(int n) { int s = 0; for (int i = n; i > 0; i--) s += i; return s; }
    static long SumSquares(int n) { long s = 0; for (int i = 0; i < n; i++) s += (long)i * i; return s; }
    static int CheckedSum(int n) { int s = 0; for (int i = 0; i < n; i++) s = checked(s + i * 3); return s; }
    static int Fibonacci(int n) { int a = 0, b = 1; for (int i = 0; i < n; i++) { int t = a + b; a = b; b = t; } return a; }
    static int Collatz(uint x) { int n = 0; while (x > 1 && n < 500) { x = (x & 1) == 0 ? x / 2 : 3 * x + 1; n++; } return n; }
    static bool Prime(int n) { if (n < 2) return false; for (int i = 2; (long)i * i <= n; i++) if (n % i == 0) return false; return true; }
    static uint Root(uint x) { uint r = 0; for (uint b = 1u << 15; b != 0; b >>= 1) { uint t = r + b; if (t * t <= x) r = t; } return r; }
    static int Power(int x, int n) { int r = 1; while (n > 0) { if ((n & 1) != 0) r *= x; x *= x; n >>= 1; } return r; }
    static uint Hash(uint h) { h ^= h >> 16; h *= 0x85ebca6b; h ^= h >> 13; h *= 0xc2b2ae35; h ^= h >> 16; return h; }
    static ulong Mix(ulong z) { z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9; z = (z ^ (z >> 27)) * 0x94d049bb133111eb; return z ^ (z >> 31); }
    static uint Rotate(uint x, int n) => x << n | x >> 32 - n;
    static ulong Rotate64(ulong x, int n) => x << n | x >> 64 - n;
    static bool Leap(int y) => y % 4 == 0 && (y % 100 != 0 || y % 400 == 0);
    static int DaysToYear(int y) => y * 365 + y / 4 - y / 100 + y / 400;
    static int Digits(int n) { int k = 0; do { n /= 10; k++; } while (n != 0); return k; }
    static uint Reverse(uint n) { uint r = 0; while (n != 0) { r = r * 10 + n % 10; n /= 10; } return r; }
    static int Max(int a, int b) => a > b ? a : b;
    static int Clamp(int x, int lo, int hi) => x < lo ? lo : x > hi ? hi : x;
    static long Abs(long x) => x < 0 ? -x : x;
    static int Sign(int x) => x > 0 ? 1 : x < 0 ? -1 : 0;
    static int Average(int a, int b) => (a & b) + ((a ^ b) >> 1);
    static bool Letter(char c) => (uint)((c | 0x20) - 'a') < 26;
    static int HexDigit(char c) => c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
    static short Swap(short x) => (short)(x << 8 | (ushort)x >> 8);
    static int Div(int a, int b) => a / b;
    static long Rem(long a, long b) => a % b;
    static ulong DivU(ulong a, ulong b) => a / b;
    static int DivCaught(int a, int b) => b == 0 ? 0 : a / b;
    static byte Narrow(int x) => checked((byte)x);
    static int NarrowLong(long x) => checked((int)x);
    static uint ToUnsigned(int x) => checked((uint)x);
    static int Triangle(int n) { int s = 0; for (int i = 0; i < n; i++) for (int j = 0; j <= i; j++) s += i ^ j; return s; }
    static uint Crc(uint c, byte b) { c ^= b; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320 ^ (c >> 1) : c >> 1; return c; }
    static int Steps(int a, int b) { int n = 0; while (a < b) { a += 7; n++; if (n > 1000) return -1; } return n; }
    static int Six(int a, int b, int c, int d, int e, int f) => a + 2 * b - 3 * c + d * e - f;
    static int Pressure(int a, int b, int c, int d, int e, int f) { int g = a * b, h = c * d, i = e * f, j = a + c, k = b + d, l = c - e, m = d ^ f, n = a & e; for (int q = 0; q < 10; q++) { g += h; h ^= i; i -= j; j += k; k ^= l; l += m; m -= n; n += g; } return g + h + i + j + k + l + m + n; }
""";
string[] names = [.. Samples.Split('\n').Select(l => l[..(l.Contains('(') ? l.IndexOf('(') : l.Length)].Split(' ')[^1]).Where(n => n != "")];

int depth;
List<(string Name, string Type)> scope = [];

string Constant(string type)
{
    long[] edges = [0, 1, 2, 3, 5, 7, 8, 10, 16, 31, 100, 127, 255, 1000, 65535, 0x7fffffff];
    var v = random.Next(3) == 0 ? random.Next() : edges[random.Next(edges.Length)];
    return type switch { "bool" => random.Next(2) == 0 ? "true" : "false", "int" or "uint" or "long" or "ulong" => random.Next(3) == 0 && type is "int" or "long" ? $"(-{v})" : $"unchecked(({type}){v})", _ => $"unchecked(({type}){v})" };
}

string Leaf(string type)
{
    var known = scope.Where(v => v.Type == type).ToArray();
    if (known.Length > 0 && random.Next(4) != 0)
        return known[random.Next(known.Length)].Name;
    var other = scope.Where(v => v.Type != "bool").ToArray();
    return type != "bool" && other.Length > 0 && random.Next(3) != 0 ? $"unchecked(({type}){other[random.Next(other.Length)].Name})" : Constant(type);
}

string Expression(string type, int deep)
{
    if (deep <= 0 || random.Next(6) == 0)
        return Leaf(type);
    if (type == "bool")
    {
        var of = types[random.Next(6)];
        return random.Next(5) switch
        {
            0 => $"({Expression("bool", deep - 1)} {(random.Next(2) == 0 ? "&&" : "||")} {Expression("bool", deep - 1)})",
            1 => $"!{Expression("bool", 0)}",
            _ => $"({Expression(of, deep - 1)} {((string[])["<", "<=", ">", ">=", "==", "!="])[random.Next(6)]} {Expression(of, deep - 1)})",
        };
    }
    string A() => Expression(type, deep - 1);
    // Постоянные выражения компилятор C# считает сам и на переполнении останавливается.
    string Live(string of) => Expression(of, 0) is var text && System.Text.RegularExpressions.Regex.IsMatch(text, "[avi][0-9]") ? text : $"({text} + unchecked(({of})a0))";
    var odd = random.Next(2, 1000);
    if (type is "short" or "byte" or "sbyte" or "ushort")
        return random.Next(6) == 0 ? $"checked(({type}){Live(random.Next(2) == 0 ? "int" : "long")})" : $"unchecked(({type}){Expression(random.Next(2) == 0 ? "int" : "long", deep - 1)})";
    return random.Next(17) switch
    {
        0 or 1 => $"({A()} + {A()})", 2 => $"({A()} - {A()})", 3 => $"({A()} * {A()})", 4 => $"({A()} & {A()})", 5 => $"({A()} | {A()})", 6 => $"({A()} ^ {A()})",
        7 => $"({A()} << {(random.Next(2) == 0 ? random.Next(64) : Expression("int", 0))})",
        8 => $"({A()} >> {(random.Next(2) == 0 ? random.Next(64) : Expression("int", 0))})",
        9 => $"({A()} {(random.Next(2) == 0 ? "/" : "%")} {Live(type)})",
        10 => $"({A()} {(random.Next(2) == 0 ? "/" : "%")} {odd})",
        11 => type is "int" or "long" ? $"(-{A()})" : $"(~{A()})",
        12 => $"checked({Live(type)} {"+-*"[random.Next(3)]} {Live(type)})",
        13 => $"({Expression("bool", deep - 1)} ? {A()} : {A()})",
        14 => $"checked(({type}){Live(types[random.Next(6)])})",
        _ => $"unchecked(({type}){Expression(types[random.Next(6)], deep - 1)})",
    };
}

void Block(StringBuilder text, string indent, int statements, bool inLoop)
{
    var outer = scope.Count;
    for (var k = 0; k < statements; k++)
    {
        var writable = scope.Where(v => v.Name[0] != 'i').ToArray();
        switch (random.Next(8))
        {
            case 0 or 1:
                var type = types[random.Next(types.Length)];
                var name = $"v{depth++}";
                text.AppendLine($"{indent}{type} {name} = {Expression(type, 2)};");
                scope.Add((name, type));
                break;
            case 2 when indent.Length < 20:
                text.AppendLine($"{indent}if ({Expression("bool", 2)})\n{indent}{{");
                Block(text, indent + "    ", random.Next(1, 3), inLoop);
                text.AppendLine($"{indent}}}");
                break;
            case 3 when !inLoop:
                var i = $"i{depth++}";
                text.AppendLine($"{indent}for (int {i} = 0; {i} < {(random.Next(2) == 0 ? random.Next(1, 20).ToString() : $"({Expression("int", 0)} & 15)")}; {i}++)\n{indent}{{");
                scope.Add((i, "int"));
                Block(text, indent + "    ", random.Next(1, 4), true);
                scope.RemoveAt(scope.Count - 1);
                text.AppendLine($"{indent}}}");
                break;
            default:
                if (writable.Length > 0)
                {
                    var v = writable[random.Next(writable.Length)];
                    text.AppendLine($"{indent}{v.Name} = {Expression(v.Type, 3)};");
                }
                break;
        }
    }
    scope.RemoveRange(outer, scope.Count - outer);
}

var body = new StringBuilder();
var calls = new StringBuilder();
for (var n = 0; n < count; n++)
{
    depth = 0;
    scope = [.. Enumerable.Range(0, random.Next(1, 7)).Select(i => ($"a{i}", types[random.Next(i == 0 ? 6 : types.Length)]))];
    var result = types[random.Next(types.Length)];
    body.AppendLine($"    static {result} M{n}({string.Join(", ", scope.Select(v => $"{v.Type} {v.Name}"))})\n    {{ unchecked {{");
    Block(body, "        ", random.Next(0, 5), false);
    body.AppendLine($"        return {Expression(result, 3)};\n    }} }}");
}
foreach (var name in names.Concat(Enumerable.Range(0, count).Select(n => $"M{n}")))
    calls.AppendLine($"        Keep((Delegate){name});");
File.WriteAllText(Path.Combine(folder, "Program.cs"), $$"""
#pragma warning disable
using System;
static class Program
{
    static void Main(string[] args)
    {
{{calls}}        Console.WriteLine(kept);
    }
    static int kept;
    static void Keep(Delegate d) { if (d != null) kept++; }

{{Samples}}
{{body}}}
""");
File.WriteAllText(Path.Combine(folder, "corpus.csproj"), """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <PublishAot>true</PublishAot>
    <RuntimeIdentifier>linux-x64</RuntimeIdentifier>
    <SfahDisabled>true</SfahDisabled>
  </PropertyGroup>
</Project>
""");
Console.WriteLine($"{names.Length} methods written by hand, {count} random: {folder}");
