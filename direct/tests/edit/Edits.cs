// Правки, после которых постоянный компилятор сверяется с чистой сборкой. Подключается через #:include.

/// <summary>Правка: в файле текст From меняется на To. Правки накладываются на исходный текст, а не друг на друга.</summary>
internal sealed record Edit(string Name, string From, string To)
{
    public string File { get; init; } = "Program.cs";

    /// <summary>Правка меняет не только тела методов или состав программы. Остальные обязаны обойтись без полной сборки.</summary>
    public bool Full { get; init; }
}

internal static class Edits
{
    public static readonly Edit[] All =
    [
        new("nothing", "", ""),
        new("small method, inlined into its caller", "value * 2", "value * 3"),
        new("same method again", "value * 2", "value * 2 + 1"),
        new("large method", "sum * 31 + i", "sum * 33 + i"),
        new("large method calls a known method", "        return sum;", "        return sum + Small.Twice(count);"),
        new("text", "\"unknown \"", "\"not known \""),
        new("two texts become one", "1 => \"enabled\"", "1 => \"disabled\""),
        new("comment moves lines", "internal static class Small", "// A comment.\n\ninternal static class Small"),
        // В начале программы ILC выбрасывает ветку по Switches.Enabled, строки такого метода он хранит отдельно.
        new("comment moves lines of a method with a removed branch", "Console.WriteLine(Small.Twice(args.Length + 3));", "// A comment.\n\nConsole.WriteLine(Small.Twice(args.Length + 3));"),
        new("line above a throw", "        if (value < 0)\n            Fail(value);", "        // A comment.\n        if (value < 0)\n            Fail(value);"),
        new("statement above a throw", "    public static int Positive(int value)\n    {\n", "    public static int Positive(int value)\n    {\n        value += 0 * value + 1;\n        value--;\n"),
        new("renamed local", "var sum = 17;\n        for (var i = 0; i < count; i++)\n            sum = sum * 31 + i;\n        return sum;",
            "var total = 17;\n        for (var i = 0; i < count; i++)\n            total = total * 31 + i;\n        return total;"),
        new("property that switches a branch", "Enabled => false", "Enabled => true"),
        new("virtual method body", "side * side", "side * side + 1"),
        new("generic method body", "\"[\" + value + \"]\"", "\"<\" + value + \">\""),
        new("async method body", "start + 40", "start + 41"),
        new("iterator body", "\"item \" + i", "\"entry \" + i"),
        new("exception filter", "catch (FormatException)", "catch (FormatException) when (text.Length > 1)"),
        new("another exception type", "catch (FormatException)", "catch (OverflowException)"),
        new("lambda body", "s => s.Area()", "s => s.Area() + 1"),
        new("new lambda", "shapes.Sum(", "shapes.Where(s => s.Title != \"\").Sum(") { Full = true },
        new("static initializer, array", "[2, 3, 5, 7]", "[2, 3, 5, 11]") { Full = true },
        new("static initializer, text", "Name = \"prime\"", "Name = \"primes\"") { Full = true },
        new("new method", "public static int Twice(int value) => value * 2;",
            "public static int Twice(int value) => Once(value) * 2;\n    [MethodImpl(MethodImplOptions.NoInlining)]\n    private static int Once(int value) => value + 1;") { Full = true },
        new("new type", "public static int Twice(int value) => value * 2;\n}",
            "public static int Twice(int value) => value * 2 + new Extra().ToString().Length;\n}\n\ninternal sealed class Extra { public override string ToString() => \"extra\"; }") { Full = true },
        new("new generic instantiation", "new Box<string>(\"five\").Show()", "new Box<string>(\"five\").Show() + new Box<long>(5).Show()") { Full = true },
        new("new override", "=> 3 * radius * radius;", "=> 3 * radius * radius;\n    public override string Title => \"circle\";") { Full = true },
        new("another allocated type", "new Circle(3)]", "new Square(4)]") { Full = true },
        new("new framework call", "return sum;", "return sum + Math.BigMul(count, count).ToString().Length;") { Full = true },
        new("reflection on another type", "Names(typeof(Square))", "Names(typeof(Circle))") { Full = true },
        new("reflection with a warning", "Names(typeof(Square))", "Names(shapes[0].GetType())") { Full = true },
        new("attribute", "internal static class Safe", "[System.ComponentModel.Description(\"safe\")]\ninternal static class Safe") { Full = true },
        new("helper that never returned now returns", "=> throw new ArgumentOutOfRangeException(nameof(value), \"negative\");", "{ try { if (value < -5) throw new ArgumentOutOfRangeException(nameof(value), \"negative\"); } catch (FormatException) { } }"),
        new("code shared by reference types", "typeof(T).Name + \" \" + items[0]", "typeof(T).Name + \": \" + items[^1]"),
        new("shared code asks for another type", "typeof(T).Name + \" \" + items[0]", "typeof(List<T>).Name + \" \" + items[0]") { Full = true },
        new("method that always throws", "=> value * 2;", "=> throw new InvalidOperationException(\"no\");") { Full = true },
        new("another integer constant", "args.Length + 100)", "args.Length + 200)"),
        new("library: method inlined into the program", "price / 5", "price / 4") { File = "../parts/Prices.cs" },
        new("library: loop", "sum += WithTax(price);", "sum += WithTax(price) + 1;") { File = "../parts/Prices.cs" },
        new("library: new public method", "public static int Total(", "public static int Half(int price) => price / 2;\n\n    public static int Total(") { File = "../parts/Prices.cs", Full = true },
        new("back to the start", "", ""),
    ];
}
