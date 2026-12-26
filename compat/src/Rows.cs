using System.Globalization;

/// <summary>Строка таблицы с данными: значения по именам столбцов.</summary>
internal sealed class Row(string[] header, string line)
{
    private readonly string[] _cells = line.Split('\t');

    public string this[string column] => _cells[Array.IndexOf(header, column)];

    public double Number(string column) => double.Parse(this[column], CultureInfo.InvariantCulture);

    public bool Has(string column) => header.Contains(column);

    public static Row[] Parse(IEnumerable<string> lines)
    {
        var all = lines.ToArray();
        var header = all[0].Split('\t');
        return [.. all.Skip(1).Select(line => new Row(header, line))];
    }

    /// <summary>Собирает строку. Табуляции и переводы строк из чужого вывода сломали бы таблицу.</summary>
    public static string Join(params object[] cells) =>
        string.Join('\t', cells.Select(c => Convert.ToString(c, CultureInfo.InvariantCulture)!.Replace('\t', ' ').ReplaceLineEndings(" ")));

    public static double Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }
}
