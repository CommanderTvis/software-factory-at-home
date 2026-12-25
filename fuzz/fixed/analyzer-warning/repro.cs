// Повторяет случай на пустом кэше: dotnet run --file repro.cs -- путь/к/sfah
// Без параметра берётся sfah из PATH. Код 1 — расхождение есть, 0 — его нет.
using System.Diagnostics;
using System.Text.RegularExpressions;

var here = (string)AppContext.GetData("EntryPointFileDirectoryPath")!;
var sfah = args.Length > 0 ? Path.GetFullPath(args[0]) : "sfah";
var work = Directory.CreateTempSubdirectory("sfah-repro-").FullName;
// На macOS временная папка доступна и через ссылку, а программы печатают настоящий путь.
if (Directory.Exists("/private" + work))
    work = "/private" + work;
Environment.SetEnvironmentVariable("SFAH_MEMORY_MB", Environment.GetEnvironmentVariable("SFAH_MEMORY_MB") ?? "1024");
var unconfirmed = false;
var finished = false;
string[] ours = [];
Console.CancelKeyPress += (_, _) => Finish();
try
{
    // Worktree 0, состояние: полная проверка
    ours = Check(0);

    // Сравниваются только диагностики компилятора. Проекты, зависящие от сломанных, стоковый csc не компилирует.
    var stock = Path.Combine(work, "stock");
    Copy(Tree(0), stock);
    var built = Run("dotnet", stock, "home", ["build", "Shop.slnx", "-nologo", "-v:q", "-clp:NoSummary", "-nodeReuse:false", "-m:2", "-p:UseSharedCompilation=false", "-p:SfahDisabled=true"]);
    return Compare("стоковый csc", Compiler(built.StandardOutput.Split('\n'), stock), Compiler(ours, stock));
}
finally
{
    Finish();
}

string Tree(int tree)
{
    var root = Path.Combine(work, "tree" + tree);
    if (!Directory.Exists(root))
    {
        Copy(Path.Combine(here, "start"), root);
        File.WriteAllText(Path.Combine(root, ".git"), "gitdir: elsewhere\n");
    }
    return root;
}

string[] Check(int tree) => Ask(Tree(tree), "home");

// Последняя строка ответа — итог со временем, сравнивать её незачем. Код 2 с обеих сторон — согласие.
string[] Ask(string root, string home, params string[] more)
{
    var answer = Run(sfah, root, home, ["check", "Shop.slnx", "--limit", "0", .. more]);
    if (answer.StandardError.Contains("was not confirmed"))
    {
        unconfirmed = true;
        Console.WriteLine(answer.StandardError.Trim());
    }
    var lines = answer.ExitStatus.ExitCode == 2 ? [] : answer.StandardOutput.TrimEnd().Split('\n').SkipLast(1).Select(line => line.TrimEnd());
    return [.. lines, $"код {answer.ExitStatus.ExitCode}"];
}

ProcessTextOutput Run(string program, string root, string home, string[] arguments)
{
    // После Ctrl-C новая проверка снова подняла бы демон.
    if (finished && arguments is not ["stop"])
        Thread.Sleep(Timeout.Infinite);
    var start = new ProcessStartInfo(program, arguments) { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
    start.Environment["SFAH_HOME"] = Path.Combine(work, home);
    return Process.RunAndCaptureText(start);
}

// Время файлов не сохраняется: для MSBuild и sfah это обычная новая запись.
void Copy(string from, string to)
{
    foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
    {
        var path = Path.GetRelativePath(from, file);
        if (path == "deleted.txt" || path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            continue;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(to, path))!);
        File.WriteAllBytes(Path.Combine(to, path), File.ReadAllBytes(file));
    }
}

void Finish()
{
    finished = true;
    foreach (var home in new[] { "home", "full-home" }.Where(home => Directory.Exists(Path.Combine(work, home))))
        Run(sfah, work, home, ["stop"]);
    // Остановленный демон ещё может дописывать журнал.
    for (var left = 50; Directory.Exists(work) && left > 0; left--)
    {
        try { Directory.Delete(work, recursive: true); }
        catch (IOException) { Thread.Sleep(100); }
    }
}

string[] Compiler(string[] lines, string root) =>
    [.. lines.Where(line => Regex.IsMatch(line, "(error|warning) CS[0-9]+:"))
        .Select(line => Regex.Replace(line.TrimEnd().Replace(root + Path.DirectorySeparatorChar, "").Replace('\\', '/'), @"^CSC : | \[[^\]]*\]$", ""))];

int Compare(string against, string[] expected, string[] actual)
{
    foreach (var line in expected.Except(actual).Order())
        Console.WriteLine($"нет:     {line}");
    foreach (var line in actual.Except(expected).Order())
        Console.WriteLine($"лишнее:  {line}");
    var same = !unconfirmed && expected.ToHashSet().SetEquals(actual);
    Console.WriteLine(same ? "расхождения нет" : $"расхождение, образец — {against}");
    return same ? 0 : 1;
}
