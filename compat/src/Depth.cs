using System.Diagnostics;

namespace Sfah.Compat;

/// <summary>
/// Ищет глубину вложенности, до которой компилятор ещё справляется. Глубже стоковый csc сообщает CS8078,
/// а при нехватке стека процесс падает. Предел зависит от размера кадров, то есть от того, как собраны сборки.
/// </summary>
internal static class Depth
{
    private const int Limit = 16_000;

    private static readonly (string Name, Func<int, string> Code)[] Shapes =
    [
        ("скобки", n => $"int x = {new string('(', n)}1{new string(')', n)};"),
        ("отрицания", n => $"bool q = true; bool x = {new string('!', n)}q;"),
        ("условия", n => $"bool q = true; int x = {string.Concat(Enumerable.Repeat("q ? 1 : ", n))}0;"),
        ("вызовы", n => $"object x = new System.Text.StringBuilder(){string.Concat(Enumerable.Repeat(".Append(1)", n))};"),
        ("вложенные if", n => $"int x = 0; {string.Concat(Enumerable.Repeat("if (x == 0) {", n))} x++; {new string('}', n)}"),
    ];

    public static int Compare(string work, string sdk, Options options)
    {
        var variants = options.Get("variants", "stock,clean,patched").Split(',');
        var directory = Path.Combine(work, "run", $"depth-{sdk}");
        Directory.CreateDirectory(directory);
        var failed = false;
        foreach (var (name, code) in Shapes)
        {
            var found = new List<(int Depth, string End)>();
            foreach (var variant in variants)
            {
                var compiler = Path.Combine(work, "compilers", sdk, variant, "csc.dll");
                var (good, bad, end) = (1, Limit, Try(compiler, directory, code(Limit)));
                if (end == "")
                    good = Limit;
                while (end != "" && bad - good > good / 50 + 1)
                {
                    var middle = (good + bad) / 2;
                    if (Try(compiler, directory, code(middle)) is { Length: > 0 } reason)
                        (bad, end) = (middle, reason);
                    else
                        good = middle;
                }
                found.Add((good, end));
                Console.WriteLine($"{sdk} {name}, {variant}: {(end == "" ? $"не меньше {Limit}" : $"до {good}, глубже {end}")}");
            }
            // Поиск неточен, поэтому различием считается заметный сдвиг предела или другой исход за ним.
            var stock = found[0];
            failed |= found.Skip(1).Any(f => f.Depth < stock.Depth * 0.9 || f.End != stock.End);
        }
        return failed ? 1 : 0;
    }

    private static string Try(string compiler, string directory, string body)
    {
        File.WriteAllText(Path.Combine(directory, "deep.cs"), $"class C {{ static void Main() {{ {body} }} }}");
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { compiler, "/noconfig", "/nologo", "/nostdlib+", "/debug-", "/out:deep.dll", "/r:" + Path.Combine(runtime, "System.Private.CoreLib.dll"), "/r:" + Path.Combine(runtime, "System.Runtime.dll"), "deep.cs" })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd() + error.Result;
        process.WaitForExit();
        return process.ExitCode == 0 ? "" : output.Contains("CS8078") ? "ошибка CS8078" : output.Contains("Stack overflow") ? "падение: переполнен стек" : $"код {process.ExitCode}: {output.Split('\n')[0]}";
    }
}
