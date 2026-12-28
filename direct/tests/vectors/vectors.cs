#!/usr/bin/env dotnet
// Сверка векторных методов со стандартным NativeAOT. По отражению перечисляет открытые методы Vector128, Vector<T>, Vector64
// и классов X86, пишет программу, которая вызывает каждый на наборе особых значений, собирает её обоими генераторами и сравнивает вывод.
//   dotnet run --file direct/tests/vectors/vectors.cs                     всё
//   dotnet run --file direct/tests/vectors/vectors.cs -- Vector128 X86    только эти части
//   dotnet run --file direct/tests/vectors/vectors.cs -- run              без перевыпуска: снова нашим генератором и сравнить
// Подробности одного метода: artifacts/direct/vectors/ours '<имя из вывода>' и то же с stock.
#:property LangVersion=preview
#:property AllowUnsafeBlocks=true
#:include ../../lib/Direct.cs
#:include ../lib/Pair.cs

using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;

return Host.Script(() =>
{
    var pair = new Pair("vectors");
    bool again = args.Contains("run");
    var parts = args.Where(a => a != "run").ToArray();
    if (parts.Length == 0)
        parts = ["Vector128", "Vector", "X86", "Vector64", "Vector256", "Math"];
    if (!again)
    {
        var generator = new Generator();
        foreach (string part in parts)
            generator.Part(part);
        pair.Project(new() { ["Generated.cs"] = generator.Text(), ["Program.cs"] = File.ReadAllText(Host.At("direct/tests/vectors/Harness.cs.txt")), ["Calls.cs"] = File.ReadAllText(Host.At("direct/tests/vectors/Calls.cs.txt")) });
        Console.WriteLine($"методов {generator.Count}, пропущено {generator.Skipped.Count}: {string.Join(", ", generator.Skipped.Distinct().Order())}");
        pair.Stock();
    }
    pair.Ours();
    if (!pair.Same())
        throw new Refusal("вывод отличается от стандартного NativeAOT");
});

internal sealed class Generator
{
    private static readonly Type[] s_elements = [typeof(sbyte), typeof(byte), typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(nint), typeof(nuint)];
    private static readonly int[] s_shifts = [0, 1, 7, 8, 15, 17, 31, 33, 63, 64, -1];
    private static readonly int[] s_bytes = [0, 1, 2, 3, 4, 5, 7, 8, 9, 12, 15, 16, 17, 27, 31, 32, 63, 64, 0x4E, 0x55, 0x93, 0xB1, 0xE4, 0xFF];
    private static readonly Dictionary<string, string> s_operators = new()
    {
        ["op_Addition"] = "+", ["op_Subtraction"] = "-", ["op_Multiply"] = "*", ["op_Division"] = "/", ["op_BitwiseAnd"] = "&", ["op_BitwiseOr"] = "|", ["op_ExclusiveOr"] = "^",
        ["op_LessThan"] = "<", ["op_LessThanOrEqual"] = "<=", ["op_GreaterThan"] = ">", ["op_GreaterThanOrEqual"] = ">=", ["op_Equality"] = "==", ["op_Inequality"] = "!=", ["op_LeftShift"] = "<<", ["op_RightShift"] = ">>", ["op_UnsignedRightShift"] = ">>>", ["op_OnesComplement"] = "~", ["op_UnaryNegation"] = "-", ["op_UnaryPlus"] = "+",
    };

    private static readonly Type[] s_small = [typeof(Vector2), typeof(Vector3), typeof(Vector4), typeof(Plane), typeof(Quaternion)];

    private readonly StringBuilder _code = new();
    private readonly List<string> _names = [];
    public readonly List<string> Skipped = [];
    public int Count => _names.Count;

    public string Text()
    {
        var text = new StringBuilder("using System;\nusing System.Numerics;\nusing System.Runtime.CompilerServices;\nusing System.Runtime.Intrinsics;\nusing System.Runtime.Intrinsics.X86;\n#pragma warning disable\ninternal static unsafe partial class Generated\n{\n");
        text.Append(_code);
        text.Append("    public static readonly (string Name, Action Run)[] All =\n    [\n");
        for (int k = 0; k < _names.Count; k++)
            text.Append($"        (\"{_names[k]}\", M{k}),\n");
        return text.Append("    ];\n}\n").ToString();
    }

    public void Part(string part)
    {
        switch (part)
        {
            case "Vector128": Both(typeof(Vector128), typeof(Vector128<>)); break;
            case "Vector64": Both(typeof(Vector64), typeof(Vector64<>)); break;
            case "Vector256": Both(typeof(Vector256), typeof(Vector256<>)); break;
            case "Vector": Both(typeof(Vector), typeof(Vector<>)); break;
            case "Math":
                foreach (Type type in (Type[])[typeof(Math), typeof(MathF), typeof(double), typeof(float), typeof(BitOperations), typeof(BitConverter)])
                    Methods(type);
                break;
            case "X86":
                foreach (Type type in (Type[])[typeof(Sse), typeof(Sse2), typeof(Sse3), typeof(Ssse3), typeof(Sse41), typeof(Sse42), typeof(Popcnt), typeof(Lzcnt), typeof(Bmi1), typeof(Bmi2), typeof(Aes), typeof(Pclmulqdq),
                    typeof(Sse.X64), typeof(Sse2.X64), typeof(Sse41.X64), typeof(Sse42.X64), typeof(Avx), typeof(Avx2), typeof(Fma), typeof(X86Base), typeof(X86Base.X64), typeof(Popcnt.X64), typeof(Lzcnt.X64), typeof(Bmi1.X64), typeof(Bmi2.X64)])
                    Methods(type);
                break;
            default: throw new Refusal("нет такой части: " + part);
        }
    }

    private void Both(Type plain, Type generic)
    {
        Methods(plain);
        foreach (Type element in s_elements)
            Methods(generic.MakeGenericType(element));
    }

    private void Methods(Type type)
    {
        foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            // Ответ CPUID зависит от ядра, на котором идёт поток.
            if (method.Name == "CpuId")
                continue;
            if (!method.IsGenericMethodDefinition)
            {
                Method(type, method);
                continue;
            }
            int arity = method.GetGenericArguments().Length;
            foreach (Type element in s_elements)
            {
                foreach (Type other in arity == 1 ? [null!] : (Type[])[typeof(byte), typeof(double), typeof(long), typeof(nuint)])
                {
                    MethodInfo made;
                    try
                    {
                        made = arity == 1 ? method.MakeGenericMethod(element) : method.MakeGenericMethod(element, other);
                    }
                    catch (ArgumentException)
                    {
                        continue;
                    }
                    Method(type, made);
                }
            }
        }
    }

    private static string Name(Type type)
    {
        if (type.IsPointer)
            return Name(type.GetElementType()!) + "*";
        if (type.IsArray)
            return Name(type.GetElementType()!) + "[]";
        string name = type.IsNested ? Name(type.DeclaringType!) + "." + type.Name : type == typeof(sbyte) ? "sbyte" : type == typeof(byte) ? "byte" : type == typeof(short) ? "short" : type == typeof(ushort) ? "ushort" : type == typeof(int) ? "int"
            : type == typeof(uint) ? "uint" : type == typeof(long) ? "long" : type == typeof(ulong) ? "ulong" : type == typeof(float) ? "float" : type == typeof(double) ? "double" : type == typeof(nint) ? "nint" : type == typeof(nuint) ? "nuint" : type.Name;
        return type.IsGenericType ? name[..name.IndexOf('`')] + "<" + string.Join(", ", type.GetGenericArguments().Select(Name)) + ">" : name;
    }

    private static bool IsVector(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() is var g && (g == typeof(Vector128<>) || g == typeof(Vector64<>) || g == typeof(Vector256<>) || g == typeof(Vector<>));

    private void Method(Type type, MethodInfo method)
    {
        ParameterInfo[] parameters = method.GetParameters();
        if (method.ReturnType != typeof(void) && (!method.ReturnType.IsValueType || method.ReturnType.IsByRefLike))
        {
            Skipped.Add(method.Name + ": результат " + method.ReturnType.Name);
            return;
        }
        string shown = $"{Name(type)}.{method.Name}{(method.IsGenericMethod ? "<" + string.Join(", ", method.GetGenericArguments().Select(Name)) + ">" : "")}({string.Join(", ", parameters.Select(p => p.ParameterType.IsByRef ? "ref " + Name(p.ParameterType.GetElementType()!) : Name(p.ParameterType)))})";
        // Константы: каждое значение — отдельный вызов в тексте.
        int constant = Array.FindIndex(parameters, p => p.ParameterType == typeof(byte) && p.GetCustomAttributes().Any(a => a.GetType().Name == "ConstantExpectedAttribute") && !IsScalarApi(type));
        if (constant >= 0)
        {
            Write(shown, type, method, parameters, constant, s_bytes);
            return;
        }
        int number = Array.FindIndex(parameters, p => p.ParameterType == typeof(int) && p.Name is "shiftCount" or "index");
        if (number >= 0)
        {
            bool index = parameters[number].Name == "index";
            Write(shown + " const", type, method, parameters, number, index ? [0, 1, 2, 3, 7, 15, 16, -1] : s_shifts);
        }
        int mode = Array.FindIndex(parameters, p => p.ParameterType == typeof(MidpointRounding));
        if (mode >= 0)
            Write(shown, type, method, parameters, mode, [0, 1, 2, 3, 4]);
        else
            Write(shown, type, method, parameters, -1, []);
    }

    private static bool IsScalarApi(Type type) => type == typeof(Bmi1) || type == typeof(Bmi1.X64);

    private void Write(string shown, Type type, MethodInfo method, ParameterInfo[] parameters, int constant, int[] values)
    {
        var body = new StringBuilder();
        var names = new string[parameters.Length];
        int vectors = parameters.Count(p => IsVector(p.ParameterType)), depth = 0, places = 0;
        bool buffer = false;
        string? array = null;
        for (int k = 0; k < parameters.Length; k++)
        {
            Type p = parameters[k].ParameterType;
            string loop = "ijkm"[depth].ToString();
            if (k == constant)
                continue;
            if (IsVector(p) || s_small.Contains(p))
            {
                body.Append($"        for (int {loop} = 0; {loop} < {(vectors >= 3 ? "Pool.Few" : "Pool.Many")}; {loop}++)\n");
                names[k] = $"Pool<{Name(p)}, {(IsVector(p) ? Name(p.GetGenericArguments()[0]) : "float")}>.At({loop})";
                depth++;
            }
            else if (p.IsByRef || p.IsPointer)
            {
                buffer = true;
                Type of = p.GetElementType()!;
                if (of == typeof(void))
                    of = typeof(byte);
                bool aligned = method.Name.Contains("Aligned");
                string at = $"({Name(of)}*)(buffer + {(aligned ? 32 : 33) + 32 * places++})";
                names[k] = p.IsByRef ? $"{(parameters[k].IsOut ? "out" : "ref")} *{at}" : at;
            }
            else if (s_elements.Contains(p) && p != typeof(int) && !(p == typeof(nuint) && parameters[k].Name == "elementOffset"))
            {
                if (parameters.Length > 4)
                {
                    names[k] = $"Pool<{Name(p)}, {Name(p)}>.At(n + {k})";
                    continue;
                }
                body.Append($"        for (int {loop} = 0; {loop} < {(parameters.Length >= 3 ? "Pool.Few" : "Pool.Many")}; {loop}++)\n");
                names[k] = $"Pool<{Name(p)}, {Name(p)}>.At({loop})";
                depth++;
            }
            else if (p == typeof(int) || p == typeof(nuint))
            {
                if (parameters.Length > 4)
                {
                    names[k] = $"Pool<int, int>.At(n + {k})";
                    continue;
                }
                string pool = parameters[k].Name switch { "shiftCount" => "Pool.Shifts", "index" => "Pool.Indices", "elementOffset" => "Pool.Offsets", "startIndex" or "start" => "Pool.Indices", _ => "Pool.Ints" };
                body.Append($"        foreach (int {loop} in {pool})\n");
                names[k] = p == typeof(int) ? loop : $"(nuint){loop}";
                depth++;
            }
            else if (p.IsArray && s_elements.Contains(p.GetElementType()))
            {
                names[k] = "array";
                array = Name(p.GetElementType()!);
            }
            else if (p.IsGenericType && (p.GetGenericTypeDefinition() == typeof(ReadOnlySpan<>) || p.GetGenericTypeDefinition() == typeof(Span<>)))
            {
                names[k] = "array.AsSpan()";
                array = Name(p.GetGenericArguments()[0]);
            }
            else
            {
                Skipped.Add(method.Name + ":" + p.Name);
                return;
            }
        }
        if (parameters.Length > 4)
            body.Insert(0, "        for (int n = 0; n < Pool.Many; n++)\n");
        string owner = Name(type), prefix = $"            ";
        body.Append("        {\n");
        foreach (int value in constant < 0 ? [0] : values)
        {
            var call = (string[])names.Clone();
            if (constant >= 0)
                call[constant] = parameters[constant].ParameterType.IsEnum ? $"(MidpointRounding){value}" : value.ToString();
            string text;
            if (method.Name.StartsWith("get_"))
                text = $"{owner}{(method.IsGenericMethod ? "<" + string.Join(", ", method.GetGenericArguments().Select(Name)) + ">" : "")}.{method.Name[4..]}";
            else if (s_operators.TryGetValue(method.Name, out string? sign))
                text = call.Length == 1 ? $"{sign}({call[0]})" : $"{call[0]} {sign} {(call[1].StartsWith('-') ? $"({call[1]})" : call[1])}";
            else if (method.Name.StartsWith("op_"))
                text = $"({Name(method.ReturnType)})({call[0]})";
            else
                text = $"{owner}.{method.Name}{(method.IsGenericMethod ? "<" + string.Join(", ", method.GetGenericArguments().Select(Name)) + ">" : "")}({string.Join(", ", call)})";
            if (method.ReturnType == typeof(void))
                body.Append($"{prefix}try {{ {text}; {(buffer ? "Sum.Bytes(buffer, 128);" : array != null ? "Sum.Array(array);" : "Sum.Low(1, 4);")} }} catch (Exception e) {{ Sum.Fault(e); }}\n");
            else if (method.Name is "CreateScalarUnsafe" or "ToVector128Unsafe" or "ToVector256Unsafe" or "ToVector512Unsafe" or "AsVector128Unsafe" or "AsVector3Unsafe" or "AsVector4Unsafe")
                body.Append($"{prefix}Sum.Low({text}, {(method.Name == "CreateScalarUnsafe" ? $"sizeof({Name(parameters[0].ParameterType)})" : Marshal.SizeOf(typeof(long)).ToString())});\n");
            // Исключения ждём не везде: try вокруг вызова мешает держать векторы в регистрах, а проверить надо и это.
            else if (constant < 0 && !(method.Name is "GetElement" or "WithElement" or "op_Division" or "Divide" or "Create" or "DivRem"))
                body.Append($"{prefix}Sum.Add({text});\n");
            else
                body.Append($"{prefix}try {{ Sum.Add({text}); }} catch (Exception e) {{ Sum.Fault(e); }}\n");
        }
        body.Append("        }\n");
        _code.Append($"    // {shown}\n    [MethodImpl(MethodImplOptions.NoInlining)]\n    private static void M{_names.Count}()\n    {{\n{(buffer ? "        byte* buffer = Pool.Buffer();\n" : "")}{(array != null ? $"        var array = Pool<{array}, {array}>.Fresh();\n" : "")}{body}    }}\n");
        _names.Add(shown);
    }
}
