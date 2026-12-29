// Случайные правки исходников: одинаковое начальное число даёт одинаковые правки. Часть не компилируется, и это тоже ответ, который
// должен совпасть.

using System.Text.RegularExpressions;

/// <param name="File">Путь от корня репозитория.</param>
internal sealed record Mutation(string File, string Kind, int Line, string Before, string After)
{
    public override string ToString() => $"{Kind} in {File}:{Line}";

    public void Apply(string root)
    {
        var path = Path.Combine(root, File);
        var lines = System.IO.File.ReadAllText(path).Split('\n').ToList();
        if (Before.Length > 0 && lines[Line - 1] != Before)
            throw new Refusal($"{path}:{Line}: строка не та");
        if (Before.Length > 0 && After.Length == 0)
            lines.RemoveAt(Line - 1);
        else if (Before.Length > 0)
            lines[Line - 1] = After;
        else
            lines.Insert(Line - 1, After);
        System.IO.File.WriteAllText(path, string.Join('\n', lines));
    }

    /// <summary>Исходники библиотек и программ workspace в постоянном порядке.</summary>
    public static string[] Files(string root, string[] packages) =>
        [.. packages.Select(package => Path.Combine(root, package, "src")).Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(folder, "*.rs", SearchOption.AllDirectories))
            .Select(file => Path.GetRelativePath(root, file)).Distinct().Order(StringComparer.Ordinal)];

    public static Mutation Next(Random random, string[] files, string root)
    {
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            var file = files[random.Next(files.Length)];
            var lines = System.IO.File.ReadAllText(Path.Combine(root, file)).Split('\n');
            var kind = random.Next(6);
            // Место: строка, с которой начинается подходящее.
            Mutation? Pick(string name, Func<string, bool> fits, Func<string, string> change, int after = 0)
            {
                int[] places = [.. Enumerable.Range(0, lines.Length).Where(i => fits(lines[i]))];
                if (places.Length == 0)
                    return null;
                var at = places[random.Next(places.Length)];
                return after > 0 ? new(file, name, at + 1 + after, "", change(lines[at])) : new(file, name, at + 1, lines[at], change(lines[at]));
            }

            static bool Function(string line) => Regex.IsMatch(line, @"^\s*(pub(\([a-z]+\))? )?(async )?fn \w+.*\{$");
            var number = random.Next(1000);
            var made = kind switch
            {
                0 or 1 => Pick("statement in a body", Function, _ => $"        let _probe_{number} = {number};", 1),
                2 => Pick("number", line => Regex.IsMatch(line, @"[ (]\d+[,;)]") && !line.TrimStart().StartsWith("//", StringComparison.Ordinal), line => new Regex(@"(?<=[ (])\d+(?=[,;)])").Replace(line, match => $"{(int.TryParse(match.Value, out var value) ? value : 0) % 100 + 1}", 1)),
                3 => Pick("comment line", line => line.StartsWith("use ", StringComparison.Ordinal), _ => $"// probe {number}", 1),
                4 => new(file, "public function", lines.Length, "", $"pub fn probe_{number}<T: Copy>(value: T) -> T {{ value }}"),
                _ => Pick("line removed", line => line.TrimStart().StartsWith("let ", StringComparison.Ordinal) && line.EndsWith(';'), _ => ""),
            };
            if (made is not null)
                return made;
        }
        throw new Refusal("в проекте негде сделать правку");
    }
}
