// Чтение bench/results и вид чисел в отчётах. Общее для report.cs и roi.cs.
using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>Строка файла результатов: столбцы по имени, машина и версия sfah из первых двух строк файла.</summary>
internal sealed class Row(Dictionary<string, string> cells, string machine, string version, string file)
{
    public string this[string column] => cells[column];
    public string Machine => machine;
    public string Version => version;
    public string File => file;
    public bool Ok => cells["status"] == "ok";
    public double Number(string column) => double.Parse(cells[column], CultureInfo.InvariantCulture);
    public double[] Walls => [.. cells["walls_s"].Split(';').Select(wall => double.Parse(wall, CultureInfo.InvariantCulture))];
}

internal static class Results
{
    public static readonly (string Name, string Title)[] Steps =
    [
        ("first", "first build, cold servers"), ("first-warm", "first build, warm servers"), ("noop", "no edits"), ("leaf-body", "method body, leaf"),
        ("root-body", "method body, root"), ("root-api", "API, root"), ("undo", "API edit undone"), ("leaf-file", "new file, leaf"),
        ("root-file", "new file, root"), ("leaf-red", "type error, leaf"),
    ];

    public static string Title(string step) => Steps.Single(s => s.Name == step).Title;

    public static string Folder { get; } = Path.Combine(Provenance.Root, "bench/results");

    /// <summary>Файлы замеров. Рядом лежат *.worker.tsv с памятью воркера и agent.tsv с памятью агента, это другие таблицы.</summary>
    public static string[] Files(string folder) =>
        [.. Directory.GetFiles(folder, "*.tsv").Where(path => !path.EndsWith(".worker.tsv", StringComparison.Ordinal) && Path.GetFileName(path) != "agent.tsv").Order(StringComparer.Ordinal)];

    /// <summary>Файлы с паспортом. Паспорт сверяется с данными, файл без паспорта в отчёты не идёт.</summary>
    public static string[] Proven() =>
        [.. Files(Folder).Where(path =>
        {
            if (File.Exists(Provenance.PathOf(path)))
                return Provenance.Load(path) is not null;
            Console.Error.WriteLine($"{Path.GetFileName(path)} пропущен: нет паспорта, неизвестно, как получены эти числа");
            return false;
        })];

    public static List<Row> Load(IEnumerable<string> files)
    {
        var rows = new List<Row>();
        foreach (var path in files)
        {
            var lines = File.ReadAllLines(path);
            var machine = Regex.Match(lines[0], @"^# (.*?), ядер (\d+)");
            var version = Regex.Match(lines[1], @"версия sfah (\S+)");
            var table = lines.Where(line => !line.StartsWith('#')).ToArray();
            var columns = table[0].Split('\t');
            foreach (var line in table.Skip(1))
            {
                var cells = columns.Zip(line.Split('\t')).ToDictionary(pair => pair.First, pair => pair.Second);
                rows.Add(new Row(cells, machine.Success ? $"{machine.Groups[1]}, ядер {machine.Groups[2]}" : Path.GetFileName(path),
                    version.Success && cells["compiler"] == "sfah" ? version.Groups[1].Value : "", Path.GetFileName(path)));
            }
        }
        return rows;
    }

    /// <summary>Заголовки файлов результатов русские, а отчёты английские.</summary>
    public static string English(string text)
    {
        foreach (var (old, fresh) in new[]
        {
            ("ядер ", "cores: "), ("ОЗУ ", "RAM "), ("предел cgroup ", "cgroup limit "), ("бюджет ", "budget "), ("мест ", "slots: "), (" МБ", " MB"),
        })
            text = text.Replace(old, fresh, StringComparison.Ordinal);
        return text;
    }

    public static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    /// <summary>Число с заданной дробной частью. Точная половина округляется к чётному, а не от нуля, как делает формат F.</summary>
    public static string Fixed(double value, int digits)
    {
        var scale = Math.Pow(10, digits);
        var scaled = value * scale;
        var half = double.IsInteger(value * Math.Pow(2, digits + 1)) && Math.Abs(scaled - Math.Truncate(scaled)) == 0.5;
        return (half ? Math.Round(scaled, MidpointRounding.ToEven) / scale : value).ToString("F" + digits, CultureInfo.InvariantCulture);
    }

    public static string Seconds(double value) => Fixed(value, value >= 10 ? 0 : value >= 1 ? 1 : 2);

    public static string Spread(IReadOnlyCollection<double> values) =>
        values.Count == 1 ? Seconds(Median(values)) : $"{Seconds(Median(values))} ({Seconds(values.Min())}–{Seconds(values.Max())})";
}
