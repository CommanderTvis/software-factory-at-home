// Таблицы с табуляцией и одной строкой заголовка.
using System.Globalization;

internal static class Table
{
    public static void Write(string path, string[] header, IEnumerable<object[]> rows) =>
        File.WriteAllText(path, string.Concat(rows.Prepend(header).Select(row => string.Join('\t', row.Select(Text)) + "\n")));

    private static string Text(object value) => value is double number ? Numbers.Two(number) : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    public static List<Dictionary<string, string>> Read(string path)
    {
        var lines = File.ReadAllLines(path);
        var header = lines[0].Split('\t');
        return [.. lines.Skip(1).Where(line => line.Length > 0).Select(line => header.Zip(line.Split('\t')).GroupBy(p => p.First).ToDictionary(g => g.Key, g => g.First().Second))];
    }
}
