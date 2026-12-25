namespace MemProfile;

/// <summary>
/// Компиляция для повтора: папка с файлами <c>cwd</c>, <c>args.rsp</c> (по аргументу в строке).
/// Все выходные файлы уведены в отдельную папку, чтобы повтор не трогал исходную сборку.
/// </summary>
internal static class Cases
{
    private static readonly string[] Outputs = ["out", "refout", "pdb", "doc", "generatedfilesout", "errorlog", "touchedfiles", "reportanalyzer"];
    private static readonly string[] Dropped = ["noconfig", "shared", "errorlog", "touchedfiles", "generatedfilesout"];

    public static int Prepare(string capture, string cases, string output)
    {
        output = Path.GetFullPath(output);
        var found = new List<(string Name, string Cwd, string[] Args)>();
        foreach (var directory in Directory.GetDirectories(capture))
        {
            var cwd = File.ReadAllText(Path.Combine(directory, "cwd")).Trim();
            var args = File.ReadLines(Path.Combine(directory, "args.rsp")).SelectMany(Split).ToArray();
            var name = Path.GetFileNameWithoutExtension(Value(args.Single(a => Named(a, "out"))));
            found.Add((name, cwd, args));
        }

        if (Directory.Exists(cases))
            Directory.Delete(cases, recursive: true);
        foreach (var (name, cwd, args) in found.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            var target = Path.Combine(output, name);
            var result = new List<string>();
            foreach (var arg in args)
            {
                if (Dropped.Any(d => Named(arg, d)))
                    continue;
                if (Outputs.FirstOrDefault(o => Named(arg, o)) is { } option)
                    result.Add($"/{option}:{Path.Combine(target, option == "refout" ? "ref" : "", Path.GetFileName(Value(arg)))}");
                else
                    result.Add(arg);
            }
            var folder = Path.Combine(cases, name);
            if (Directory.Exists(folder))
                throw new InvalidOperationException($"два проекта с именем {name}");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "cwd"), cwd);
            File.WriteAllLines(Path.Combine(folder, "args.rsp"), result);
            File.WriteAllText(Path.Combine(folder, "out"), target);
        }
        Console.WriteLine($"{cases}: {found.Count}");
        return 0;
    }

    /// <summary>Аргументы в файле разделены пробелами. Кавычки сохраняются: они защищают пробелы и запятые в путях.</summary>
    private static IEnumerable<string> Split(string line)
    {
        var current = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in line.TrimStart('\uFEFF'))
        {
            if (c == '"')
                quoted = !quoted;
            if (c == ' ' && !quoted)
            {
                if (current.Length > 0)
                    yield return current.ToString();
                current.Clear();
            }
            else
                current.Append(c);
        }
        if (current.Length > 0)
            yield return current.ToString();
    }

    private static bool Named(string arg, string option) =>
        arg.StartsWith('/') && (arg.AsSpan(1).Equals(option, StringComparison.OrdinalIgnoreCase)
            || arg.AsSpan(1).StartsWith(option + ":", StringComparison.OrdinalIgnoreCase)
            || arg.AsSpan(1).StartsWith(option + "+", StringComparison.OrdinalIgnoreCase));

    private static string Value(string arg) => arg[(arg.IndexOf(':') + 1)..].Trim('"');
}
