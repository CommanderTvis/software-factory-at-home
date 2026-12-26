// Сверяет числа docs/memory-profile.md с данными. Текст документа может меняться и переводиться, поэтому сравниваются только числа:
// каждое число документа должно быть либо в списке ниже, где записано, откуда оно берётся, либо среди постоянных,
// а каждое число списка должно встретиться в документе.
using System.Globalization;
using System.Text.RegularExpressions;

internal static class Claims
{
    /// <summary>Настройки, номера патчей, объёмы машины и правка в строках: это не результаты замеров.</summary>
    private static readonly string[] s_constants = ["4", "16", "11.0.100", "3", "0", "5", "1", "2", "6", "192", "45"];

    public static void Check(string document, string results)
    {
        foreach (var file in Directory.GetFiles(results).Where(file => !file.EndsWith(".run.json", StringComparison.Ordinal)))
            Provenance.Load(file);
        var text = Regex.Replace(File.ReadAllText(document), @"`[^`]*`|<img[^>]*>|SHA256|crossgen2|x64|cgroup v1", " ");
        // Патчи называются двумя цифрами: 01, 06–08.
        text = Regex.Replace(text, @"\b0\d\b", " ");
        var written = Regex.Matches(text, @"\d+(?:[.,]\d+)*").Select(m => m.Value.Replace(',', '.')).ToHashSet();
        var expected = new Data(results).Claims().ToArray();
        var wrong = expected.Where(claim => !written.Contains(claim.Value)).Select(claim => $"в документе нет числа {claim.Value}: {claim.Source}")
            .Concat(written.Except(expected.Select(claim => claim.Value)).Except(s_constants).Select(number => $"число {number} не подтверждено данными")).ToArray();
        if (wrong.Length > 0)
            throw new Refusal($"{Path.GetFileName(document)} расходится с данными:\n{string.Join('\n', wrong)}");
        Console.WriteLine($"{Path.GetFileName(document)}: {expected.Length} чисел совпали с данными");
    }

    private sealed class Data(string results)
    {
        private const double Mb = 1 << 20;

        private string[][] Rows(string file) => [.. File.ReadLines(Path.Combine(results, file)).Skip(1).Select(line => line.Split('\t'))];

        private string[] Row(string file, string name, int column = 0) => Rows(file).First(row => row.Length > column && row[column] == name);

        private double Live(string file, string phase, int column) => Numbers.Parse(Row(file, phase)[column]) / Mb;

        private static string Whole(double value) => Math.Round(value, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture);

        private static string Tenth(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

        private static double Number(string text) => Numbers.Parse(text);

        /// <summary>Начало фазы на шкале времени, с.</summary>
        private double Start(string phase) => Number(Row("roslyn-stock-timeline.tsv", phase, 1)[0]) / 1000;

        private double Heap(string file, string category) => Number(Row(file, category)[2]);

        public IEnumerable<(string Value, string Source)> Claims()
        {
            // Таблицы пиков: медиана, разброс, время.
            foreach (var (file, name, time) in new[]
            {
                ("roslyn-gc-stock.tsv", "server", 1), ("roslyn-patches.tsv", "p1", 1), ("roslyn-patches.tsv", "p12-5", 1), ("roslyn-patches.tsv", "p123-5", 1), ("roslyn-patches.tsv", "p125-5", 1), ("roslyn-patches.tsv", "p124-5", 1),
                ("peak.tsv", "roslyn stock", 1), ("peak.tsv", "roslyn patched", 1), ("peak.tsv", "roslyn patched, малое поколение 0", 1),
                ("peak.tsv", "mudblazor stock", 1), ("peak.tsv", "mudblazor patched", 1), ("peak.tsv", "mudblazor patched, малое поколение 0", 1),
                ("peak.tsv", "orchard stock", 0), ("peak.tsv", "orchard patched", 0), ("peak.tsv", "orchard patched, малое поколение 0", 0),
            })
            {
                var row = Row(file, name);
                foreach (var column in new[] { 2, 3, 4 })
                    yield return (row[column], $"{file}, {name}, пик");
                yield return (time == 0 ? row[8] : Tenth(Number(row[8])), $"{file}, {name}, время");
            }

            // Фазы.
            yield return (Tenth(Start("references") - Start("parse")), "разбор, с");
            yield return (Tenth(Start("declarations") - Start("generators")), "генераторы, с");
            yield return (Tenth(Start("methods") - Start("declarations")), "объявления, с");

            // Куча к концу тел методов.
            const string stock = "roslyn-stock-heap-methods.txt";
            yield return (Whole(Live("roslyn-stock-live.tsv", "methods", 2)), "живое после тел методов");
            foreach (var category in new[] { "красные узлы", "связанные деревья", "зелёные узлы", "анализаторы и семантические модели", "символы исходников", "тексты файлов", "биндеры" })
                yield return (Whole(Heap(stock, category)), $"{stock}, {category}");
        }
    }
}
