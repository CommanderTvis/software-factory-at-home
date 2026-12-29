// Случайные программы: по номеру всегда выходит один и тот же текст. Ищут сочетания, которых нет в написанных руками тестах.
#:include Compare.cs

using System.Text;

internal static class Fuzz
{
    /// <summary>Сколько программ в полной проверке. В быстрой одна.</summary>
    public const int Count = 24;

    private const int Methods = 120;

    private static readonly string[] s_types = ["int", "uint", "long", "ulong", "short", "ushort", "sbyte", "byte", "float", "double", "bool", "S", "P"];

    public static Own Load(int seed)
    {
        var name = $"fuzz-{seed:00}";
        var text = new Writer(seed).Program();
        var file = Store.At($"fuzz/{name}-{Store.Hash(text)}.cs");
        if (!File.Exists(file))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        var built = Compile.CSharp([file, Suite.Support[0]], [], new CSharpOptions("app", true, [], [], Executable: true, Generators: false), "global using System; global using System.Runtime.CompilerServices;");
        return built.Error is null
            ? new Own(name, new TestProgram(name, built.File, [], [], []), Recipe.Template, [new Case("", [], "", [])], null, true)
            : throw new Refusal($"{name}: {built.Error}");
    }

    private sealed class Writer(int seed)
    {
        private readonly Random _random = new(seed);
        private readonly StringBuilder _text = new();
        private readonly List<(string Name, string Return, string[] Parameters)> _methods = [];
        private List<(string Name, string Type)> _locals = [];
        private int _loops, _names;

        /// <summary>То, что почти всегда кончается исключением, бывает редко: иначе метод обрывается в самом начале и проверяет мало.</summary>
        private bool Rare => _random.Next(40) == 0;

        private T Pick<T>(IReadOnlyList<T> from) => from[_random.Next(from.Count)];

        public string Program()
        {
            for (var i = 0; i < Methods; i++)
                Method(i);
            var main = new StringBuilder("internal static class Program\n{\n    private static int Main()\n    {\n");
            foreach (var (name, _, parameters) in _methods)
                for (var i = 0; i < 4; i++)
                    main.Append($"        F.Try(\"{name}\", () => F.Trace(F.{name}({string.Join(", ", parameters.Select(Constant))})));\n");
            return $$"""
                {{main}}        return 0;
                    }
                }
                internal struct S { public int A; public double B; public long C; public S(int a, double b, long c) { A = a; B = b; C = c; } }
                internal struct P { public float A; public short B; public P(float a, short b) { A = a; B = b; } }
                internal sealed class Box { public int I; public long L; public double D; public S S; public string T = ""; public byte B = 200; public sbyte Y = -7; public short H = -300; public ushort U = 40000; public float F = 2.5f; public uint N = 3000000000; }
                internal static unsafe class F
                {
                    static ulong s_sum; static int s_int = 7; static long s_long = -9; static double s_double = 1.25;
                    static readonly byte[] s_bytes = [0, 1, 127, 128, 129, 200, 254, 255]; static readonly sbyte[] s_signed = [0, 1, 127, -128, -127, -1, 64, -64];
                    static readonly short[] s_shorts = [0, 1, 127, 128, 255, -1, short.MinValue, short.MaxValue]; static readonly ushort[] s_words = [0, 1, 127, 128, 255, 256, 32768, 65535];
                    static readonly float[] s_floats = [0f, -0f, 1.5f, -2.25f, float.NaN, float.MaxValue, 1e-3f, 100f]; static byte s_byte = 128; static short s_short = -1;
                    static readonly int[] s_array = [1, -2, 3, int.MaxValue, int.MinValue, 0, 17, 255];
                    // Чего не должен сосчитать ещё Roslyn: деление на ноль и переполнение в постоянных — ошибки компиляции.
                    static T O<T>(T x) => x;
                    static void Add(ulong x) => s_sum = (s_sum ^ x) * 1099511628211 + 1;
                    public static void Trace(long x) => Add((ulong)x);
                    public static void Trace(ulong x) => Add(x);
                    public static void Trace(int x) => Add((ulong)x);
                    public static void Trace(uint x) => Add(x);
                    public static void Trace(bool x) => Add(x ? 1u : 0);
                    public static void Trace(double x) => Add(double.IsNaN(x) ? 1 : BitConverter.DoubleToUInt64Bits(x));
                    public static void Trace(float x) => Add(float.IsNaN(x) ? 1 : BitConverter.SingleToUInt32Bits(x));
                    public static void Trace(S x) { Trace(x.A); Trace(x.B); Trace(x.C); }
                    public static void Trace(P x) { Trace(x.A); Trace(x.B); }
                    public static void Try(string name, Action run)
                    {
                        s_sum = 14695981039346656037; s_int = 7; s_long = -9; s_double = 1.25; s_byte = 128; s_short = -1;
                        try { run(); }
                        catch (ArithmeticException e) { Console.Write(e.GetType().Name + " "); }
                        catch (IndexOutOfRangeException e) { Console.Write(e.GetType().Name + " "); }
                        catch (NullReferenceException e) { Console.Write(e.GetType().Name + " "); }
                        Console.WriteLine($"{name} {s_sum:x} {s_int} {s_long} {s_byte} {s_short} {BitConverter.DoubleToUInt64Bits(double.IsNaN(s_double) ? 0 : s_double):x}");
                    }
                {{_text}}
                }
                """;
        }

        private void Method(int index)
        {
            var parameters = Enumerable.Range(0, _random.Next(0, 9)).Select(_ => Pick(s_types)).ToArray();
            var result = Pick(s_types);
            _locals = [.. parameters.Select((p, i) => ($"p{i}", p))];
            _loops = _names = 0;
            if (_random.Next(2) == 0)
                _text.Append("    [MethodImpl(MethodImplOptions.NoInlining)]\n");
            _text.Append($"    public static {result} M{index}({string.Join(", ", _locals.Select(l => $"{l.Type} {l.Name}"))})\n    {{ unchecked {{\n        Box box = new Box(); int[] array = [3, 1, 4, 1, 5, 9, 2, 6]; byte[] bytes = [9, 0, 128, 255, 127, 3, 200, 1]; Span<short> shorts = [5, -5, 300, -300, 0, 32767, -32768, 1];\n");
            foreach (var type in s_types.Where(_ => _random.Next(2) == 0).Append("int"))
                Declare(type, "        ");
            // Изредка одного типа больше, чем регистров.
            if (_random.Next(8) == 0 && Pick<string>(["double", "float", "int", "long"]) is var many)
                for (var i = _random.Next(6, 20); i > 0; i--)
                    Declare(many, "        ");
            for (var i = _random.Next(3, 9); i > 0; i--)
                Statement(3, "        ");
            foreach (var (name, _) in _locals.ToArray())
                if (_random.Next(2) == 0)
                    _text.Append($"        Trace({name});\n");
            _text.Append($"        return {Expression(result, 3)};\n    }} }}\n");
            _methods.Add(($"M{index}", result, parameters));
        }

        private void Declare(string type, string indent)
        {
            var name = $"v{_names++}";
            _text.Append($"{indent}{type} {name} = {Expression(type, 2)};\n");
            _locals.Add((name, type));
        }

        private void Block(int depth, string indent, string head, string tail = "")
        {
            var known = _locals.Count;
            _text.Append($"{indent}{head}\n{indent}{{\n");
            for (var i = _random.Next(1, 4); i > 0; i--)
                Statement(depth - 1, indent + "    ");
            _text.Append(tail.Length == 0 ? "" : $"{indent}    {tail}\n").Append($"{indent}}}\n");
            _locals.RemoveRange(known, _locals.Count - known);
        }

        private void Statement(int depth, string indent)
        {
            switch (_random.Next(depth > 0 ? 18 : 10) - 2)
            {
                case -2:
                    var small = Pick<(string Type, string Name)>([("byte", "s_byte"), ("byte", "box.B"), ("sbyte", "box.Y"), ("short", "box.H"), ("short", "s_short"), ("ushort", "box.U"), ("byte", $"bytes[{Index()}]"), ("short", $"shorts[{Index()}]"), ("float", "box.F"), ("uint", "box.N")]);
                    _text.Append($"{indent}{small.Name} {Pick<string>(["=", "+=", "-="])} {Expression(small.Type, 2)};\n");
                    break;
                case -1 when _locals.Where(l => l.Name[0] != 'i').GroupBy(l => l.Type).Where(g => g.Count() > 1).ToArray() is { Length: > 0 } groups:
                    // Обмен по кругу: перестановка мест на переходах.
                    var ring = Pick(groups).ToArray();
                    _text.Append($"{indent}({string.Join(", ", ring.Select(l => l.Name))}) = ({string.Join(", ", ring.Skip(1).Append(ring[0]).Select(l => l.Name))});\n");
                    break;
                case -1:
                    break;
                case 0:
                    Declare(Pick(s_types), indent);
                    break;
                case 1:
                    _text.Append($"{indent}{Pick<string>(["s_int", "box.I", "box.S.A", "array[" + Index() + "]"])} {Pick<string>(["=", "+=", "^=", "-="])} {Expression("int", 2)};\n");
                    break;
                case 2:
                    _text.Append($"{indent}{Pick<string>(["s_long", "box.L", "box.S.C"])} {Pick<string>(["=", "+=", "|=", "*="])} {Expression("long", 2)};\n");
                    break;
                case 3:
                    _text.Append($"{indent}{Pick<string>(["s_double", "box.D", "box.S.B"])} {Pick<string>(["=", "+=", "*=", "-="])} {Expression("double", 2)};\n");
                    break;
                case 4:
                    _text.Append($"{indent}Trace({Expression(Pick(s_types), 2)});\n");
                    break;
                case <= 7 when _locals.Where(l => l.Name[0] != 'i').ToArray() is { Length: > 0 } open:
                    var (name, type) = Pick(open);
                    _text.Append($"{indent}{name} = {Expression(type, 3)};\n");
                    break;
                case 8 or 9:
                    Block(depth, indent, $"if ({Expression("bool", 2)})");
                    if (_random.Next(2) == 0)
                        Block(depth, indent, "else");
                    break;
                case 10 or 11 when _loops < 3:
                    var loop = $"i{_loops++}";
                    _locals.Add((loop, "int"));
                    Block(depth, indent, $"for (int {loop} = 0; {loop} < {_random.Next(2, 12)}; {loop}++)", _random.Next(3) == 0 ? $"if ({Expression("bool", 1)}) {Pick<string>(["break", "continue"])};" : "");
                    _locals.Remove((loop, "int"));
                    break;
                case 12:
                    Block(depth, indent, "try");
                    if (_random.Next(2) == 0)
                    {
                        Block(depth, indent, $"catch (ArithmeticException) when ({Expression("bool", 1)})");
                        Block(depth, indent, "catch (IndexOutOfRangeException)");
                    }
                    else
                        Block(depth, indent, "finally");
                    break;
                case 13:
                    _text.Append($"{indent}switch ({Expression("int", 1)} & 7)\n{indent}{{\n");
                    for (var i = 0; i < _random.Next(3, 7); i++)
                        Block(depth, indent + "    ", $"case {i}:", "break;");
                    _text.Append($"{indent}}}\n");
                    break;
                default:
                    _text.Append($"{indent}box.T = box.T.Length > 40 ? \"\" : box.T + {Expression("int", 1)}; Trace(box.T.Length);\n");
                    break;
            }
        }

        // Изредка индекс не проверен, и метод обязан бросить исключение на том же месте.
        private string Index() => Rare ? Expression("int", 1) : $"({Expression("int", 1)}) & 7";

        private string Constant(string type) => type switch
        {
            "int" => Pick<string>(["0", "1", "-1", "int.MaxValue", "int.MinValue", $"{_random.Next(-200, 200)}", $"{_random.Next()}"]),
            "uint" => Pick<string>(["0u", "1u", "uint.MaxValue", "0x80000000u", $"{_random.Next()}u"]),
            "long" => Pick<string>(["0L", "-1L", "long.MaxValue", "long.MinValue", $"{_random.NextInt64()}L", $"{_random.Next(-99, 99)}L"]),
            "ulong" => Pick<string>(["0UL", "ulong.MaxValue", "0x8000000000000000UL", $"{_random.NextInt64()}UL"]),
            "short" => $"(short)({_random.Next(-32768, 32768)})",
            "ushort" => $"(ushort){_random.Next(65536)}",
            "sbyte" => $"(sbyte)({_random.Next(-128, 128)})",
            "byte" => $"(byte){_random.Next(256)}",
            "float" => Pick<string>(["0f", "-0f", "1.5f", "float.NaN", "float.PositiveInfinity", "float.MaxValue", $"{_random.Next(-1000, 1000)}.25f"]),
            "double" => Pick<string>(["0.0", "-0.0", "-2.5", "double.NaN", "double.NegativeInfinity", "double.Epsilon", "1e19", $"{_random.Next(-100000, 100000)}.125"]),
            "bool" => Pick<string>(["true", "false"]),
            "S" => $"new S({Constant("int")}, {Constant("double")}, {Constant("long")})",
            _ => $"new P({Constant("float")}, {Constant("short")})",
        };

        /// <summary>Короткое значение, лежащее в памяти: в поле, массиве, по ссылке.</summary>
        private string Stored(string type) => type switch
        {
            "byte" => Pick<string>(["s_byte", "box.B", $"bytes[{Index()}]", $"s_bytes[{Index()}]", $"Unsafe.Add(ref s_bytes[0], ({Expression("int", 0)}) & 7)"]),
            "sbyte" => Pick<string>(["box.Y", $"s_signed[{Index()}]"]),
            "short" => Pick<string>(["s_short", "box.H", $"shorts[{Index()}]", $"s_shorts[{Index()}]"]),
            _ => Pick<string>(["box.U", $"s_words[{Index()}]"]),
        };

        /// <summary>Постоянная у границы типа или у границы более короткого.</summary>
        private string Edge(string type) => type switch
        {
            "byte" => Pick<string>(["0", "1", "127", "128", "129", "255"]),
            "sbyte" => Pick<string>(["0", "-1", "127", "-128"]),
            "short" => Pick<string>(["0", "-1", "127", "128", "255", "-129", "32767", "-32768"]),
            "ushort" => Pick<string>(["0", "1", "127", "255", "256", "32767", "32768", "65535"]),
            "int" => Pick<string>(["0", "-1", "1", "127", "128", "-128", "-129", "65535", "int.MaxValue", "int.MinValue"]),
            "uint" => Pick<string>(["0u", "1u", "127u", "128u", "0x7FFFFFFFu", "0x80000000u", "uint.MaxValue"]),
            "long" => Pick<string>(["0L", "-1L", "127L", "128L", "0x7FFFFFFFL", "0x80000000L", "0xFFFFFFFFL", "-0x80000000L", "-0x80000001L", "long.MinValue"]),
            "ulong" => Pick<string>(["0UL", "1UL", "0x7FFFFFFFUL", "0x80000000UL", "0xFFFFFFFFUL", "0x8000000000000000UL"]),
            _ => Constant(type),
        };

        private string Expression(string type, int depth)
        {
            if (_locals.Where(l => l.Type == type).ToArray() is { Length: > 0 } same && _random.Next(depth + 1) == 0)
                return Pick(same).Name;
            if (depth <= 0)
                return Constant(type);
            string Sub(string t) => Expression(t, depth - 1);
            // Вызов прежних методов: только вне циклов, иначе время растёт степенью.
            if (_loops == 0 && _random.Next(12) == 0 && _methods.Skip(Math.Max(0, _methods.Count - 40)).Where(m => m.Return == type).ToArray() is { Length: > 0 } callable)
            {
                var (name, _, parameters) = Pick(callable);
                return $"{name}({string.Join(", ", parameters.Select(p => Expression(p, 1)))})";
            }
            if (_random.Next(8) == 0)
                return $"({Sub("bool")} ? {Sub(type)} : {Sub(type)})";
            string Small() => $"unchecked(({type})({Sub(Pick<string>(["int", "long", "uint", "double", "byte", "float"]))}))";
            switch (type)
            {
                case "int" or "long" or "uint" or "ulong":
                    return _random.Next(12) switch
                    {
                        0 => Small(),
                        1 => $"({Sub(type)} {Pick<string>(["/", "%"])} O({Sub(type)}{(Rare ? "" : " | 1")}))",
                        2 => $"({Sub(type)} {Pick<string>(["<<", ">>", ">>>"])} {Sub("int")})",
                        3 when type == "int" => Pick<string>(["s_int", "box.I", $"array[{Index()}]", $"s_array[{Index()}]", "box.S.A", $"{Sub("S")}.A", "array.Length"]),
                        3 when type == "long" => Pick<string>(["s_long", "box.L", "box.S.C", $"{Sub("S")}.C", $"((long){Sub("int")} * {Sub("int")})"]),
                        4 when Rare => $"checked(O(unchecked({Sub(type)})) {Pick<string>(["+", "-", "*"])} O(unchecked({Sub(type)})))",
                        4 => $"checked((O(unchecked({Sub(type)})) >> {(type is "int" or "uint" ? 17 : 34)}) {Pick<string>(["+", "*"])} (O(unchecked({Sub(type)})) >> {(type is "int" or "uint" ? 17 : 34)}))",
                        5 => $"(~{Sub(type)})",
                        6 => $"Math.{Pick<string>(["Max", "Min"])}({Sub(type)}, {Sub(type)})",
                        _ => $"({Sub(type)} {Pick<string>(["+", "-", "*", "&", "|", "^"])} {Sub(type)})",
                    };
                case "short" or "ushort" or "sbyte" or "byte":
                    return _random.Next(3) == 0 ? Small() : Stored(type);
                case "float" or "double":
                    return _random.Next(9) switch
                    {
                        0 => Small(),
                        1 when type == "double" => Pick<string>(["s_double", "box.D", "box.S.B", $"{Sub("S")}.B"]),
                        1 => $"{Sub("P")}.A",
                        2 => $"(({type})({Sub(Pick<string>(["int", "uint", "long", "ulong", "short"]))}))",
                        5 when type == "float" => Pick<string>(["box.F", $"s_floats[{Index()}]"]),
                        3 when type == "double" => $"Math.{Pick<string>(["Sqrt", "Abs", "Floor", "Ceiling", "Truncate"])}({Sub(type)})",
                        4 => $"(-({Sub(type)}))",
                        _ => $"({Sub(type)} {Pick<string>(["+", "-", "*", "/"])} {Sub(type)})",
                    };
                case "bool":
                    var compared = Pick<string>(["int", "uint", "long", "ulong", "double", "float", "byte", "sbyte", "short", "ushort"]);
                    return _random.Next(9) switch
                    {
                        2 or 3 => $"({Sub(compared)} {Pick<string>(["<", ">", "<=", ">=", "==", "!="])} {Edge(compared)})",
                        4 when compared is "byte" or "sbyte" or "short" or "ushort" => $"({Stored(compared)} {Pick<string>(["<", ">", "<=", ">=", "==", "!="])} {Edge(compared)})",
                        0 => $"(!{Sub("bool")})",
                        1 => $"({Sub("bool")} {Pick<string>(["&&", "||", "^", "&"])} {Sub("bool")})",
                        _ => $"({Sub(compared)} {Pick<string>(["<", ">", "<=", ">=", "==", "!="])} {Sub(compared)})",
                    };
                case "S":
                    return _random.Next(3) == 0 ? "box.S" : $"new S({Sub("int")}, {Sub("double")}, {Sub("long")})";
                default:
                    return $"new P({Sub("float")}, {Sub("short")})";
            }
        }
    }
}
