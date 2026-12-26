/// <summary>
/// Ищет глубину вложенности, до которой компилятор ещё справляется. Глубже стоковый csc сообщает CS8078,
/// а при нехватке стека процесс падает. Предел зависит от размера кадров, то есть от того, как собраны сборки.
/// Поэтому патчи сравниваются с clean, а stock-il показывает стоковые сборки без их готового машинного кода.
/// </summary>
internal static class Depth
{
    public const string Header = "sdk\tshape\tvariant\tdepth\tend\tok";
    public const int Limit = 16_000;

    private static readonly (string Name, Func<int, string> Code)[] Shapes =
    [
        ("parentheses", n => $"int x = {new string('(', n)}1{new string(')', n)};"),
        ("negations", n => $"bool q = true; bool x = {new string('!', n)}q;"),
        ("conditional expressions", n => $"bool q = true; int x = {string.Concat(Enumerable.Repeat("q ? 1 : ", n))}0;"),
        ("calls", n => $"object x = new System.Text.StringBuilder(){string.Concat(Enumerable.Repeat(".Append(1)", n))};"),
        ("nested if", n => $"int x = 0; {string.Concat(Enumerable.Repeat("if (x == 0) {", n))} x++; {new string('}', n)}"),
    ];

    private static readonly string[] Compared = ["stock", "stock-il", "clean", "patched"];

    public static void Compare(string sdk, StreamWriter rows)
    {
        foreach (var (name, code) in Shapes)
        {
            var found = new Dictionary<string, (int Depth, string End)>();
            Parallel.ForEach(Compared, variant =>
            {
                var directory = Directory.CreateDirectory(Work.At("run", $"depth-{variant}")).FullName;
                var (good, bad, end) = (1, Limit, Try(sdk, variant, directory, code(Limit)));
                if (end == "")
                    good = Limit;
                while (end != "" && bad - good > good / 50 + 1)
                {
                    var middle = (good + bad) / 2;
                    if (Try(sdk, variant, directory, code(middle)) is { Length: > 0 } reason)
                        (bad, end) = (middle, reason);
                    else
                        good = middle;
                }
                lock (found)
                    found[variant] = (good, end);
            });
            foreach (var variant in Compared)
            {
                // Поиск неточен, поэтому различием считается заметный сдвиг предела или другой исход за ним.
                var ((depth, end), clean) = (found[variant], found["clean"]);
                rows.WriteLine(Row.Join(sdk, name, variant, depth, end, variant != "patched" || (depth >= clean.Depth * 0.9 && end == clean.End) ? 1 : 0));
            }
        }
    }

    /// <summary>Чем кончилась компиляция. Пусто, если всё хорошо.</summary>
    private static string Try(string sdk, string variant, string directory, string body)
    {
        File.WriteAllText(Path.Combine(directory, "deep.cs"), $"class C {{ static void Main() {{ {body} }} }}");
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var compiler = Path.Combine(Variants.DirectoryOf(sdk, variant == "stock-il" ? "stock" : variant), "csc.dll");
        var run = Probe.Run("dotnet",
            [compiler, "/noconfig", "/nologo", "/nostdlib+", "/debug-", "/out:deep.dll", $"/r:{runtime}/System.Private.CoreLib.dll", $"/r:{runtime}/System.Runtime.dll", "deep.cs"],
            directory, variant == "stock-il" ? [("DOTNET_ReadyToRun", "0")] : null);
        return run.Code == 0 ? "" : run.Text.Contains("CS8078") ? "CS8078" : run.Text.Contains("Stack overflow") ? "stack overflow" : $"code {run.Code}: {run.Text.Split('\n')[0]}";
    }
}
