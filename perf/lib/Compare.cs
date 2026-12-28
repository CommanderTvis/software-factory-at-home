// Сравнение двух версий и рост памяти: парные отношения времён по кругам, односторонняя граница и заметный размер замедления.
// Версии идут по кругам вперемешку, поэтому сравниваем пары одного круга: машина меняется медленно, пары её не путают.
// Регрессия — когда замедление значимо (граница с уверенностью 95 % выше нуля) и больше того, что эти прогоны вообще различают
// с мощностью 80 %. Утечка — когда значимо растёт пик памяти от круга к кругу.
internal static class Compare
{
    /// <summary>Итог сравнения: сколько пар, оценка замедления, его граница, заметный размер и вердикт.</summary>
    public sealed record Regression(int Pairs, double Slowdown, double LowerSlowdown, double Detectable, bool Regressed)
    {
        public string Describe() => Regressed
            ? $"замедление {Slowdown:P1}, значимо (нижняя граница {LowerSlowdown:P1}) и больше заметного {Detectable:P1}"
            : $"замедление {Slowdown:P1}, нижняя граница {LowerSlowdown:P1}, заметно от {Detectable:P1}: регрессии нет";
    }

    /// <summary>Пары одного круга: ln(значение после / значение до), только где есть действительные прогоны обеих версий.</summary>
    public static List<double> PairedLogs(IEnumerable<Run> before, IEnumerable<Run> after, Func<Run, double> value)
    {
        var baseline = before.Where(r => r.Valid).ToDictionary(r => r.Round, value);
        var logs = new List<double>();
        foreach (var run in after.Where(r => r.Valid).OrderBy(r => r.Round))
        {
            if (baseline.TryGetValue(run.Round, out var old) && old > 0 && value(run) > 0)
                logs.Add(Math.Log(value(run) / old));
        }
        return logs;
    }

    /// <summary>
    /// Сравнение: среднее отношений по кругам, одностороннее 95 % и заметный размер при 80 % мощности.
    /// Регрессия, если граница выше нуля и оценка замедления больше заметного размера.
    /// </summary>
    public static Regression Regress(IReadOnlyList<double> logs)
    {
        var n = logs.Count;
        if (n < 3)
            return new Regression(n, double.NaN, double.NaN, double.PositiveInfinity, false);
        var slowdown = Math.Exp(logs.Average()) - 1;
        var lower = Math.Exp(Stats.MeanLowerBound(logs)) - 1;
        var detectable = Stats.DetectableSlowdown(logs);
        return new Regression(n, slowdown, lower, detectable, lower > 0 && slowdown > detectable);
    }

    /// <summary>
    /// Рост значения по кругам: наклон по методу наименьших квадратов и его одностороннее 95 % нижняя граница.
    /// Утечка, если граница больше нуля. Возвращает наклон в единицах значения за круг.
    /// </summary>
    public static (double Slope, double LowerSlope, int Points) Trend(IReadOnlyList<(double Round, double Value)> points)
    {
        var n = points.Count;
        if (n < 4)
            return (double.NaN, double.NaN, n);
        var meanX = points.Average(p => p.Round);
        var meanY = points.Average(p => p.Value);
        var sxx = points.Sum(p => (p.Round - meanX) * (p.Round - meanX));
        var sxy = points.Sum(p => (p.Round - meanX) * (p.Value - meanY));
        var slope = sxy / sxx;
        var intercept = meanY - slope * meanX;
        var residual = points.Sum(p => Math.Pow(p.Value - (intercept + slope * p.Round), 2));
        var standardError = Math.Sqrt(residual / (n - 2) / sxx);
        return (slope, slope - Stats.StudentQuantile(Stats.Confidence, n - 2) * standardError, n);
    }
}
