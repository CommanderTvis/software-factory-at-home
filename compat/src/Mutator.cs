using System.Text.RegularExpressions;

namespace Sfah.Compat;

/// <summary>Случайные правки кода и параметров компиляции. Одно и то же зерно даёт одну и ту же правку.</summary>
internal static partial class Mutator
{
    private static readonly string[] Types =
        ["int", "string", "bool", "object", "long", "double", "char", "byte", "decimal", "void", "var", "dynamic", "T", "nint"];
    private static readonly string[] Modifiers =
        ["public", "private", "internal", "protected", "static", "readonly", "sealed", "abstract", "virtual", "override", "async", "partial",
         "ref", "out", "in", "const", "unsafe", "required", "file", "params", "new", "extern", "volatile"];
    private static readonly string[] Operators =
        ["+", "-", "*", "/", "==", "!=", "<", ">", "<=", ">=", "&&", "||", "&", "|", "^", "??", "=", "+=", "=>", "?.", ".", ",", "is", "as"];
    private static readonly string[] Statements =
        ["return;", "return null;", "throw null;", "break;", "yield break;", "await System.Threading.Tasks.Task.Yield();", "int zz = 0;", "goto end;",
         "lock (this) { }", "using var q = default(System.IDisposable);", "var (a1, b1) = (1, \"x\");", "int Local(int v) => v + 1;", ";", "{", "}",
         "System.Func<int, int> f1 = x => x; f1(2);", "unsafe { int* p = null; }", "checked { }", "_ = 1 switch { 1 => 2, _ => 3 };",
         "#if DEBUG", "#endif", "#nullable disable", "#pragma warning disable", "/// <summary>", "/*", "System.Span<int> sp = [1, 2];"];
    private static readonly string[] Members =
        ["private int zzField;", "public int ZzProperty { get; set; }", "~ZzWrong() { }", "public event System.Action ZzEvent;",
         "public override string ToString() => \"\";", "public static implicit operator int(object o) => 0;", "private class ZzNested<T> where T : new() { }",
         "public required int ZzRequired { get; init; }", "record struct ZzRecord(int A, string B);", "enum ZzEnum { A, B = A, C = 1 << 3 }",
         "[System.Obsolete(\"zz\", true)] void ZzOld() { }", "async System.Threading.Tasks.Task ZzAsync() { }",
         "System.Collections.Generic.IEnumerable<int> ZzIterator() { yield return 1; }", "delegate void ZzDelegate(ref int a, params int[] b);",
         "void ZzMethod(int a = 1, string b = null) { a++; }", "int this[int zz] => zz;"];

    [GeneratedRegex("""//[^\n]*|/\*.*?\*/|"(\\.|[^"\\\n])*"|'(\\.|[^'\\\n])+'|[A-Za-z_@][A-Za-z_0-9]*|[0-9][A-Za-z0-9_.]*|=>|\?\?|\?\.|[=!<>+\-*/&|]=|&&|\|\||\+\+|--|\S""", RegexOptions.Singleline)]
    private static partial Regex Token();

    /// <summary>Портит текст: до четырёх правок подряд.</summary>
    public static (string Text, string Description) Edit(string text, Random random)
    {
        var descriptions = new List<string>();
        for (var count = random.Next(3) == 0 ? random.Next(2, 5) : 1; count > 0; count--)
        {
            var kind = random.Next(18);
            var next = Edit(text, kind, random);
            if (next is null || next == text)
                continue;
            text = next;
            descriptions.Add(Names[kind]);
        }
        return (text, string.Join('+', descriptions));
    }

    private static readonly string[] Names =
        ["удалён токен", "повторён токен", "переставлены токены", "другое имя", "другой литерал", "другой тип", "другой модификатор", "другой оператор",
         "удалена строка", "повторена строка", "переставлены строки", "удалён блок строк", "вставлен оператор", "вставлен член", "удалён символ",
         "обрезан файл", "удалён using", "вставлен комментарий"];

    private static string? Edit(string text, int kind, Random random)
    {
        var tokens = Token().Matches(text).Where(m => !m.Value.StartsWith("//") && !m.Value.StartsWith("/*")).ToArray();
        if (tokens.Length < 4)
            return null;
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Split(newline).ToList();

        Match? Pick(Func<Match, bool> filter)
        {
            var found = tokens.Where(filter).ToArray();
            return found.Length == 0 ? null : found[random.Next(found.Length)];
        }
        string? Replace(Match? token, string value) => token is null ? null : text[..token.Index] + value + text[(token.Index + token.Length)..];
        string One(string[] values) => values[random.Next(values.Length)];
        string? Lines(Action change)
        {
            change();
            return string.Join(newline, lines);
        }
        bool IsName(Match m) => char.IsLetter(m.Value[0]) || m.Value[0] == '_';

        switch (kind)
        {
            case 0: return Replace(tokens[random.Next(tokens.Length)], "");
            case 1:
                var twice = tokens[random.Next(tokens.Length)];
                return Replace(twice, twice.Value + " " + twice.Value);
            case 2:
                var at = random.Next(tokens.Length - 1);
                var (left, right) = (tokens[at], tokens[at + 1]);
                return text[..left.Index] + right.Value + " " + left.Value + text[(right.Index + right.Length)..];
            case 3: return Replace(Pick(IsName), Pick(IsName)!.Value);
            case 4: return Replace(Pick(m => m.Value[0] is '"' or '\'' || char.IsDigit(m.Value[0])), One(["0", "1", "-1", "2147483648", "\"zz\"", "null", "'c'", "1.5", "$\"{1}\"", "true", "\"\"u8"]));
            case 5: return Replace(Pick(m => Types.Contains(m.Value)), One(Types));
            case 6: return Replace(Pick(m => Modifiers.Contains(m.Value)), One(Modifiers));
            case 7: return Replace(Pick(m => Operators.Contains(m.Value)), One(Operators));
            case 8: return Lines(() => lines.RemoveAt(random.Next(lines.Count)));
            case 9: return Lines(() => { var i = random.Next(lines.Count); lines.Insert(i, lines[i]); });
            case 10: return Lines(() => { var (i, j) = (random.Next(lines.Count), random.Next(lines.Count)); (lines[i], lines[j]) = (lines[j], lines[i]); });
            case 11: return Lines(() => { var i = random.Next(lines.Count); lines.RemoveRange(i, Math.Min(random.Next(2, 20), lines.Count - i)); });
            case 12: return AfterBrace(One(Statements));
            case 13: return AfterBrace(One(Members));
            case 14: return text.Remove(random.Next(text.Length), 1);
            case 15: return text[..random.Next(text.Length)];
            case 16: return Lines(() => { var i = lines.FindIndex(l => l.StartsWith("using ")); if (i >= 0) lines.RemoveAt(i); });
            default: return Lines(() => lines.Insert(random.Next(lines.Count), "// zz"));
        }

        string? AfterBrace(string value) =>
            Pick(m => m.Value == "{") is { } brace ? text.Insert(brace.Index + 1, newline + value + newline) : null;
    }

    /// <summary>Меняет параметры компиляции: режимы языка, вывода и состав входов.</summary>
    public static (string[] Args, string Description) EditOptions(CscCommand command, string[] args, Random random)
    {
        string[] flags =
        [
            "/nullable:enable", "/nullable:disable", "/nullable:warnings", "/warnaserror+", "/warnaserror-", "/warn:9999", "/warn:0", "/checked+",
            "/optimize+", "/optimize-", "/debug:embedded", "/debug:portable", "/debug-", "/langversion:latest", "/langversion:preview", "/langversion:8",
            "/langversion:7.3", "/unsafe-", "/unsafe+", "/preferreduilang:ru", "/preferreduilang:de", "/preferreduilang:ja", "/define:DEBUG;TRACE",
            "/nowarn:CS0618", "/warnaserror+:CS0168,CS0219,CS0414,CS0169,CS0649", "/highentropyva-", "/platform:x64", "/skipanalyzers+",
            "/skipanalyzers-", "/reportivts+", "/publicsign-", "/target:module", "/target:library", "/features:strict", "/parallel-", "/fullpaths-",
        ];
        switch (random.Next(8))
        {
            case 0:
                var references = Enumerable.Range(0, args.Length).Where(i => CscCommand.Option(args[i], "reference") is not null).ToArray();
                if (references.Length == 0)
                    goto default;
                var gone = references[random.Next(references.Length)];
                return ([.. args.Where((_, i) => i != gone)], "без ссылки " + Path.GetFileName(args[gone].Trim('"')));
            case 1:
                var sources = Enumerable.Range(0, args.Length).Where(i => args[i].EndsWith(".cs") && !args[i].Contains(':')).ToArray();
                if (sources.Length < 2)
                    goto default;
                var file = sources[random.Next(sources.Length)];
                return ([.. args.Where((_, i) => i != file)], "без файла " + Path.GetFileName(args[file]));
            default:
                var flag = flags[random.Next(flags.Length)];
                return ([.. args, flag], flag);
        }
    }
}
