// Правки, на которых тёплый компилятор сверяется с чистой сборкой. Подключается через #:include после Ilc.cs.

/// <summary>Правка: в файле текст From меняется на To. Правки накладываются на исходный текст, а не друг на друга.</summary>
internal sealed record Edit(string Name, string File, string From, string To)
{
    /// <summary>Вторая замена той же правки, по умолчанию в том же файле.</summary>
    public Edit? Next { get; private init; }

    public Edit And(string from, string to, string? file = null) => this with { Next = new Edit(Name, file ?? File, from, to) };

    /// <summary>Возвращает исходные тексты прошлой правки и вносит эту. Исходные тексты копятся в <paramref name="originals"/>.</summary>
    public void Apply(string project, Dictionary<string, string> originals)
    {
        foreach (var (path, text) in originals)
            System.IO.File.WriteAllText(path, text);
        for (var edit = this; edit is not null; edit = edit.Next)
        {
            var path = Path.GetFullPath(Path.Combine(project, edit.File));
            var text = System.IO.File.ReadAllText(path);
            originals.TryAdd(path, text);
            if (edit.From.Length > 0 && !text.Contains(edit.From, StringComparison.Ordinal))
                throw new Refusal($"{path}: нет текста для правки «{Name}»");
            if (edit.From.Length > 0)
                System.IO.File.WriteAllText(path, text.Replace(edit.From, edit.To));
        }
    }
}

internal static class Lab
{
    public static readonly Subject Subject = new("lab", "Test program", null, null, ".", "lab", "Program.cs", "value * 2", "value * 3");

    public static Subject Find(string name) => name == Subject.Name ? Subject : global::Subject.Find(name);

    public static Edit[] Edits(Subject subject) => subject != Subject
        ? [new("nothing", subject.Edited, "", ""), new("method body", subject.Edited, subject.From, subject.To), new("back to the start", subject.Edited, "", "")]
        : [.. Rows.Select(row => new Edit(row.Name, "Program.cs", row.From, row.To))];

    private static readonly (string Name, string From, string To)[] Rows =
    [
        ("nothing", "", ""),
        ("small method, inlined into its caller", "value * 2", "value * 3"),
        ("same method again", "value * 2", "value * 2 + 1"),
        ("large method", "sum * 31 + i", "sum * 33 + i"),
        ("large method calls a known method", "        return sum;", "        return sum + Small.Twice(count);"),
        ("text", "\"unknown \"", "\"not known \""),
        ("two texts become one", "1 => \"enabled\"", "1 => \"disabled\""),
        ("comment moves lines", "internal static class Small", "// A comment.\n\ninternal static class Small"),
        // В начале программы ILC выбрасывает ветку по Switches.Enabled, строки такого метода он хранит отдельно.
        ("comment moves lines of a method with a removed branch", "Console.WriteLine(Small.Twice(args.Length + 3));", "// A comment.\n\nConsole.WriteLine(Small.Twice(args.Length + 3));"),
        ("renamed local", "var sum = 17;\n        for (var i = 0; i < count; i++)\n            sum = sum * 31 + i;\n        return sum;",
            "var total = 17;\n        for (var i = 0; i < count; i++)\n            total = total * 31 + i;\n        return total;"),
        ("property that switches a branch", "Enabled => false", "Enabled => true"),
        ("virtual method body", "side * side", "side * side + 1"),
        ("generic method body", "\"[\" + value + \"]\"", "\"<\" + value + \">\""),
        ("async method body", "start + 40", "start + 41"),
        ("iterator body", "\"item \" + i", "\"entry \" + i"),
        ("exception filter", "catch (FormatException)", "catch (FormatException) when (text.Length > 1)"),
        ("another exception type", "catch (FormatException)", "catch (OverflowException)"),
        ("lambda body", "s => s.Area()", "s => s.Area() + 1"),
        ("new lambda", "shapes.Sum(", "shapes.Where(s => s.Title != \"\").Sum("),
        ("static initializer, array", "[2, 3, 5, 7]", "[2, 3, 5, 11]"),
        ("static initializer, text", "Name = \"prime\"", "Name = \"primes\""),
        ("new method", "public static int Twice(int value) => value * 2;",
            "public static int Twice(int value) => Once(value) * 2;\n    [MethodImpl(MethodImplOptions.NoInlining)]\n    private static int Once(int value) => value + 1;"),
        ("new type", "public static int Twice(int value) => value * 2;\n}",
            "public static int Twice(int value) => value * 2 + new Extra().ToString().Length;\n}\n\ninternal sealed class Extra { public override string ToString() => \"extra\"; }"),
        ("new generic instantiation", "new Box<string>(\"five\").Show()", "new Box<string>(\"five\").Show() + new Box<long>(5).Show()"),
        ("new override", "=> 3 * radius * radius;", "=> 3 * radius * radius;\n    public override string Title => \"circle\";"),
        ("another allocated type", "new Circle(3)]", "new Square(4)]"),
        ("new framework call", "return sum;", "return sum + Math.BigMul(count, count).ToString().Length;"),
        ("reflection on another type", "Names(typeof(Square))", "Names(typeof(Circle))"),
        ("reflection with a warning", "Names(typeof(Square))", "Names(shapes[0].GetType())"),
        ("attribute", "internal static class Safe", "[System.ComponentModel.Description(\"safe\")]\ninternal static class Safe"),
        ("back to the start", "", ""),
    ];
}
