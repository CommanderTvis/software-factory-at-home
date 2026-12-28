// Числа замера: отношение по кругам, его границы и отметка о шуме.
using System.Globalization;

/// <summary>Один показатель: значения обеих сторон по кругам. Отношение больше единицы — кандидат хуже.</summary>
internal sealed class Row(string group, string name, string unit, bool higherIsBetter = false)
{
    public const string Header = "label\tgroup\tname\tunit\tstock\tcandidate\tratio\tratio_low\tratio_high\tnoise\tnote";

    public string Group => group;
    public string Name => name;
    public string Unit => unit;
    public List<double>[] Values { get; } = [[], []];
    public string Note { get; set; } = "";

    /// <summary>Время работы кода: из этих строк считается среднее геометрическое.</summary>
    public bool RunTime => IsRunTime(group, unit);

    public static bool IsRunTime(string group, string unit) => group != "start" && unit.Contains("cycles");

    /// <summary>Показатели, по которым проверяется граница в два раза.</summary>
    public bool Limited => RunTime || unit is "req/s" or "ms";

    public bool Complete => Values.All(v => v.Count > 0);

    /// <summary>Отношения сторон по кругам, по возрастанию. В круге стороны идут подряд, поэтому медленные минуты машины сокращаются.</summary>
    private double[] Ratios => [.. Values[0].Zip(Values[1], (stock, candidate) => higherIsBetter ? stock / candidate : candidate / stock).Order()];

    /// <summary>Медиана отношений по кругам.</summary>
    public double Ratio => Median(Ratios);

    /// <summary>
    /// Границы, в которых медиана лежит с вероятностью 95 % при любом распределении: сколько кругов могло случайно попасть по одну сторону,
    /// говорит биномиальный закон. Меньше шести кругов дают вероятность ниже.
    /// </summary>
    public (double Low, double High) Interval
    {
        get
        {
            var ratios = Ratios;
            var skip = 0;
            var chance = Math.Pow(0.5, ratios.Length);
            for (var sum = chance; sum <= 0.025 && skip < (ratios.Length - 1) / 2; sum += chance)
            {
                skip++;
                chance = chance * (ratios.Length - skip + 1) / skip;
            }
            skip = Math.Max(0, skip - 1);
            return (ratios[skip], ratios[^(skip + 1)]);
        }
    }

    /// <summary>Шум: в границы попадает единица, то есть разница не доказана.</summary>
    public bool Noise => Interval is (<= 1, >= 1);

    public double Middle(int side) => Median([.. Values[side].Order()]);

    private static double Median(double[] sorted) => (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;

    public string Text(string label) => string.Join('\t', new[]
    {
        label, group, name, unit, Number(Middle(0)), Number(Middle(1)), Ratio3(Ratio),
        Ratio3(Interval.Low), Ratio3(Interval.High), Noise ? "noise" : "", Note,
    });

    private static string Ratio3(double value) => value.ToString("0.000", CultureInfo.InvariantCulture);

    private static string Number(double value) => value.ToString(value >= 1000 ? "0" : "0.###", CultureInfo.InvariantCulture);

    public static double GeometricMean(IEnumerable<double> ratios) => Math.Exp(ratios.Select(ratio => Math.Log(ratio)).DefaultIfEmpty(0).Average());
}
