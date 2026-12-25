using System.Xml.Linq;

namespace Sfah.Compat;

/// <summary>Сравнивает отчёты xunit о двух прогонах тестов самого Roslyn. Важна только разница между ними.</summary>
internal static class Suites
{
    public static int Compare(string stock, string patched)
    {
        var failed = false;
        var total = 0;
        foreach (var file in Directory.GetFiles(stock, "*.xml").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var other = Path.Combine(patched, Path.GetFileName(file));
            if (!File.Exists(other))
            {
                Console.WriteLine($"{name}: нет отчёта патченого");
                failed = true;
                continue;
            }
            var (before, after) = (Load(file), Load(other));
            var keys = before.Keys.Union(after.Keys).Order(StringComparer.Ordinal).ToArray();
            var changed = keys.Where(k => before.GetValueOrDefault(k) != after.GetValueOrDefault(k)).ToArray();
            total += before.Count;
            int Count(string outcome) => before.Values.Sum(v => v.Split(',').Count(o => o == outcome));
            Console.WriteLine($"{name}: тестов {before.Values.Sum(v => v.Split(',').Length)}, прошло {Count("Pass")}, упало {Count("Fail")}, пропущено {Count("Skip")}, отличий {changed.Length}");
            foreach (var key in changed)
                Console.WriteLine($"  {key}: сток {before.GetValueOrDefault(key) ?? "нет"}, с патчами {after.GetValueOrDefault(key) ?? "нет"}");
            failed |= changed.Length > 0;
        }
        return failed || total == 0 ? 1 : 0;
    }

    /// <summary>Имя теста и его исходы. У теорий имена иногда повторяются, поэтому исходов может быть несколько.</summary>
    private static Dictionary<string, string> Load(string file) =>
        XDocument.Load(file).Descendants("test")
            .GroupBy(t => t.Attribute("name")!.Value)
            .ToDictionary(g => g.Key, g => string.Join(',', g.Select(t => t.Attribute("result")!.Value).Order(StringComparer.Ordinal)));
}
