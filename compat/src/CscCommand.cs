namespace Sfah.Compat;

/// <summary>Один вызов csc, записанный compat/capture.targets во время обычной сборки.</summary>
internal sealed record CscCommand(string Project, string Name, string Directory, string[] Args)
{
    private static readonly string[] Outputs = ["out", "refout", "pdb", "doc", "generatedfilesout", "errorlog"];

    public static List<CscCommand> Load(string work, string sdk)
    {
        var result = new List<CscCommand>();
        var root = Path.Combine(work, "commands", sdk);
        foreach (var project in System.IO.Directory.GetDirectories(root).Order(StringComparer.Ordinal))
        {
            var seen = new HashSet<string>();
            foreach (var file in System.IO.Directory.GetFiles(project, "*.txt"))
            {
                var lines = File.ReadAllLines(file).Select(line => line.Split('\t', 2)).ToArray();
                string Value(string kind) => lines.First(l => l[0] == kind)[1];
                var args = lines.Where(l => l[0] == "arg").Select(l => l[1]).ToArray();
                var command = new CscCommand(Path.GetFileName(project), Value("project"), Value("cwd"), args);
                // Без исходников или без ссылок команда ничего не проверяет. Одинаковые вызовы считаются один раз.
                if (command.Sources().Any() && seen.Add(command.Directory + string.Join('\n', args)))
                    result.Add(command);
            }
        }
        // Имена файлов записи случайные, а порядок команд должен быть одним и тем же при каждом запуске.
        return [.. result.OrderBy(c => c.Project, StringComparer.Ordinal).ThenBy(c => c.Name, StringComparer.Ordinal)
            .ThenBy(c => string.Join('\n', c.Args), StringComparer.Ordinal)];
    }

    public static string? Option(string arg, string name) =>
        arg.Length > name.Length + 1 && arg[0] is '/' or '-' && arg[name.Length + 1] is ':'
            && arg.AsSpan(1, name.Length).Equals(name, StringComparison.OrdinalIgnoreCase)
            ? arg[(name.Length + 2)..].Trim('"')
            : null;

    public string FullPath(string arg) => Path.GetFullPath(arg.Trim('"'), Directory);

    /// <summary>Номера аргументов, которые называют файлы с кодом.</summary>
    public IEnumerable<int> Sources() => Enumerable.Range(0, Args.Length)
        .Where(i => Args[i].Trim('"').EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !Args[i].Contains(':') && File.Exists(FullPath(Args[i])));

    /// <summary>Те же аргументы, но всё, что пишет компилятор, попадает в одну папку. Имена файлов остаются.</summary>
    public string[] WriteTo(string directory)
    {
        var result = new List<string>();
        foreach (var arg in Args)
        {
            // Этот ключ нельзя передавать в файле ответа, он добавляется при запуске.
            if (arg.TrimStart('/', '-').Equals("noconfig", StringComparison.OrdinalIgnoreCase))
                continue;
            // Печатает время работы анализаторов, а оно у каждого запуска своё.
            if (arg.TrimStart('/', '-').TrimEnd('+').Equals("reportanalyzer", StringComparison.OrdinalIgnoreCase))
                continue;
            var name = Outputs.FirstOrDefault(o => Option(arg, o) is not null);
            if (name is null)
            {
                // MSBuild берёт в кавычки имена с пробелами и точками с запятой, а записанный аргумент их не содержит.
                var bare = arg.Contains('"') || arg.IndexOfAny([' ', ';', ',']) < 0 || !File.Exists(FullPath(arg));
                result.Add(bare ? arg : $"\"{arg}\"");
                continue;
            }
            var value = Option(arg, name)!;
            var target = name switch
            {
                "refout" => Path.Combine(directory, "ref", Path.GetFileName(value)),
                "generatedfilesout" => Path.Combine(directory, "generated"),
                "errorlog" => Path.Combine(directory, Path.GetFileName(value.Split(',')[0])) + (value.Contains(',') ? value[value.IndexOf(',')..] : ""),
                _ => Path.Combine(directory, Path.GetFileName(value)),
            };
            result.Add($"/{name}:\"{target}\"");
        }
        return [.. result];
    }
}
