using System.Runtime.CompilerServices;

namespace Micro;

internal static class Calls
{
    public static readonly Bench[] All =
    [
        new("calls", "virtual_call", () => { var shapes = Shapes(1000); return () => Virtual(shapes); }),
        new("calls", "interface_call", () => { var shapes = Shapes(1000).ToArray<IShape>(); return () => Interface(shapes); }),
        new("calls", "delegate_call", () => { var functions = Functions(); return () => Delegates(functions, 1000); }),
        new("calls", "static_call_struct", () => () => StructCalls(1000)),
        new("calls", "recursion", () => () => Fib(18)),
        new("calls", "generic_shared", () => { var words = Lcg.Words(500); return () => Shared<string>(words) + Shared<object>(words); }),
        new("calls", "generic_virtual", () => { Visitor[] visitors = [new CountVisitor(), new TypeVisitor()]; return () => GenericVirtual(visitors, 500); }),
        new("calls", "static_virtual", () => { var data = Lcg.Ints(2000, 1000); return () => Fold<int, Add>(data) + Fold<int, Xor>(data); }),
        new("calls", "exceptions", () => () => Exceptions(20)),
        new("calls", "try_finally", () => () => Finally(2000)),
        new("calls", "type_checks", () => { var shapes = Shapes(1000).ToArray<object>(); return () => Types(shapes); }),
        new("calls", "static_fields", () => () => Statics(2000)),
        new("calls", "thread_static", () => () => ThreadStatics(2000)),
        new("calls", "switch_int", () => { var data = Lcg.Ints(2000, 12); return () => Switch(data); }),
        new("calls", "switch_string", () => { string[] names = ["get", "post", "put", "delete", "patch", "options", "none"]; var data = Lcg.Ints(1000, names.Length).Select(i => names[i]).ToArray(); return () => StringSwitch(data); }),
        new("calls", "array_covariance", () => { var target = new object[1000]; var source = Lcg.Words(1000); return () => Covariant(target, source); }),
        new("calls", "interpreter", () => { var code = Machine.Program(); return () => Machine.Run(code, 300); }),
    ];

    private interface IShape
    {
        int Area();
    }

    private abstract class Shape(int size) : IShape
    {
        protected int Size = size;

        public abstract int Area();
    }

    private class Square(int size) : Shape(size)
    {
        public override int Area() => Size * Size;
    }

    private sealed class Circle(int size) : Shape(size)
    {
        public override int Area() => Size * 3;
    }

    private sealed class Tile(int size) : Square(size)
    {
        public override int Area() => Size + 1;
    }

    private static Shape[] Shapes(int count) =>
        [.. Lcg.Ints(count, 1000).Select(v => (v % 4) switch { 0 => new Square(v), 1 => new Circle(v), 2 => (Shape)new Tile(v), _ => new Circle(v + 1) })];

    private static long Virtual(Shape[] shapes)
    {
        long sum = 0;
        foreach (var shape in shapes)
            sum += shape.Area();
        return sum;
    }

    private static long Interface(IShape[] shapes)
    {
        long sum = 0;
        foreach (var shape in shapes)
            sum += shape.Area();
        return sum;
    }

    private static Func<int, int>[] Functions()
    {
        var offset = 5;
        return [x => x + 1, x => x * offset, Twice, x => x ^ offset];
    }

    private static int Twice(int value) => value * 2;

    private static long Delegates(Func<int, int>[] functions, int count)
    {
        long sum = 0;
        for (var i = 0; i < count; i++)
            sum += functions[i & 3](i);
        return sum;
    }

    private readonly record struct Pair(long A, long B);

    private readonly record struct Triple(long A, int B, string C);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Pair Swap(Pair pair) => new(pair.B + 1, pair.A);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Triple Shift(Triple triple, int by) => new(triple.A + by, triple.B ^ by, triple.C);

    private static long StructCalls(int count)
    {
        var pair = new Pair(1, 2);
        var triple = new Triple(1, 2, "abc");
        for (var i = 0; i < count; i++)
        {
            pair = Swap(pair);
            triple = Shift(triple, i);
        }
        return pair.A * 31 + pair.B + triple.A + triple.B + triple.C.Length;
    }

    private static long Fib(int n) => n < 2 ? n : Fib(n - 1) + Fib(n - 2);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Shared<T>(T[] items) where T : class
    {
        var list = new List<T>(items.Length);
        long sum = 0;
        foreach (var item in items)
        {
            if (item is T typed && !EqualityComparer<T>.Default.Equals(typed, default))
                list.Add(typed);
        }
        sum += list.Count + typeof(T).Name.Length;
        return sum;
    }

    private abstract class Visitor
    {
        public abstract long Visit<T>(T value);
    }

    private sealed class CountVisitor : Visitor
    {
        public override long Visit<T>(T value) => value is null ? 0 : 1;
    }

    private sealed class TypeVisitor : Visitor
    {
        public override long Visit<T>(T value) => typeof(T) == typeof(int) ? 3 : 7;
    }

    private static long GenericVirtual(Visitor[] visitors, int count)
    {
        long sum = 0;
        for (var i = 0; i < count; i++)
        {
            var visitor = visitors[i & 1];
            sum += visitor.Visit(i) + visitor.Visit("x");
        }
        return sum;
    }

    private interface IFold<T>
    {
        static abstract T Next(T state, T value);
    }

    private struct Add : IFold<int>
    {
        public static int Next(int state, int value) => state + value;
    }

    private struct Xor : IFold<int>
    {
        public static int Next(int state, int value) => state * 3 ^ value;
    }

    private static T Fold<T, TFold>(T[] data) where T : struct where TFold : IFold<T>
    {
        T state = default;
        foreach (var value in data)
            state = TFold.Next(state, value);
        return state;
    }

    private static long Exceptions(int count)
    {
        long sum = 0;
        for (var i = 0; i < count; i++)
        {
            try
            {
                sum += Throwing(i, 3);
            }
            catch (InvalidOperationException error) when (error.Message.Length > 2)
            {
                sum += error.Message.Length;
            }
            catch (ArgumentException)
            {
                sum += 100;
            }
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Throwing(int value, int depth)
    {
        if (depth == 0)
            throw value % 2 == 0 ? new InvalidOperationException("even") : new ArgumentException("odd");
        try
        {
            return Throwing(value, depth - 1) + 1;
        }
        finally
        {
            s_counter ^= value;
        }
    }

    private static long Finally(int count)
    {
        long sum = 0;
        for (var i = 0; i < count; i++)
        {
            try
            {
                sum += i;
                if (sum % 7 == 0)
                    continue;
                sum ^= 3;
            }
            finally
            {
                sum++;
            }
        }
        return sum;
    }

    private static long Types(object[] items)
    {
        long sum = 0;
        foreach (var item in items)
        {
            if (item is Circle)
                sum += 1;
            else if (item is Square square)
                sum += ((Shape)square).Area();
            if (item is IShape)
                sum += 3;
            if (item is IDisposable)
                sum += 1000;
        }
        return sum;
    }

    private static int s_counter;
    private static readonly int[] s_weights = Lcg.Ints(16, 100);

    private static class Lazy
    {
        // Явный статический конструктор: доступ к полям требует проверки, что он выполнился.
        static Lazy() => Value = Environment.ProcessId > 0 ? 3 : 4;

        public static int Value;
    }

    private static long Statics(int count)
    {
        s_counter = 0;
        for (var i = 0; i < count; i++)
        {
            s_counter += s_weights[i & 15];
            s_counter ^= Lazy.Value;
        }
        return s_counter;
    }

    [ThreadStatic]
    private static int t_number;
    [ThreadStatic]
    private static List<int>? t_list;

    private static long ThreadStatics(int count)
    {
        t_number = 0;
        t_list ??= [1, 2, 3];
        for (var i = 0; i < count; i++)
            t_number += t_list!.Count + i;
        return t_number;
    }

    private static long Switch(int[] data)
    {
        long sum = 0;
        foreach (var value in data)
        {
            switch (value)
            {
                case 0: sum += 1; break;
                case 1: sum ^= 5; break;
                case 2: sum += sum & 3; break;
                case 3: sum -= 7; break;
                case 4: sum *= 3; break;
                case 5: sum += value; break;
                case 6: sum ^= sum >> 3; break;
                case 7: sum += 11; break;
                case 9: sum--; break;
                default: sum += 2; break;
            }
        }
        return sum;
    }

    private static long StringSwitch(string[] data)
    {
        long sum = 0;
        foreach (var name in data)
        {
            sum = sum * 3 + name switch
            {
                "get" => 1, "post" => 2, "put" => 3, "delete" => 4, "patch" => 5, "options" => 6, "head" => 7, "trace" => 8, _ => 0,
            };
        }
        return sum;
    }

    private static long Covariant(object[] target, string[] source)
    {
        for (var i = 0; i < target.Length; i++)
            target[i] = source[i];
        long sum = 0;
        for (var i = 0; i < target.Length; i++)
            sum += ((string)target[i]).Length;
        return sum;
    }

    /// <summary>Маленький интерпретатор: большой switch, поля, массивы, ветвления.</summary>
    private sealed class Machine
    {
        private readonly int[] _stack = new int[16];
        private int _top;
        private int _a, _b;

        public static (byte Op, int Argument)[] Program() =>
        [
            (0, 7), (1, 0), (0, 3), (2, 0), (3, 0), (4, 5), (1, 1), (5, 0), (6, 1), (3, 0), (1, 0), (7, 0),
        ];

        public static long Run((byte Op, int Argument)[] code, int rounds)
        {
            var machine = new Machine();
            for (var i = 0; i < rounds; i++)
                machine.Step(code);
            return machine._a * 31L + machine._b;
        }

        private void Step((byte Op, int Argument)[] code)
        {
            for (var at = 0; at < code.Length; at++)
            {
                var (op, argument) = code[at];
                switch (op)
                {
                    case 0: _stack[_top++] = argument; break;
                    case 1:
                        if (argument == 0)
                            _a = _stack[--_top];
                        else
                            _b = _stack[--_top];
                        break;
                    case 2: _stack[_top++] = _a; break;
                    case 3: _top--; _stack[_top - 1] += _stack[_top]; break;
                    case 4: _stack[_top - 1] *= argument; _stack[_top] = _stack[_top - 1] ^ _b; _top++; break;
                    case 5: _stack[_top++] = _b & 0xFFFF; break;
                    case 6: _stack[_top++] = argument; _top--; _stack[_top - 1] -= argument; break;
                    case 7: _top = 0; break;
                    default: throw new InvalidOperationException();
                }
            }
        }
    }
}
