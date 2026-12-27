// Статистика гарантий: сколько прогонов нужно, что значит «доля прогонов в границе» и какое замедление заметно.
// Распределение времени не предполагается. Доля q подтверждена, если нижняя граница доли с уверенностью 95 % не ниже q:
// это точная граница Клоппера–Пирсона. Без предположений о распределении при нуле промахов она равна 0.05^(1/n).
// Объём выборки записан в guarantees.toml до замера, остановка раньше возможна только при провале (см. FailedEarly).
// Для регрессии между версиями нужна парная статистика: отношения времён по кругам, односторонняя граница среднего логарифма.
using System.Globalization;

internal static class Stats
{
    /// <summary>Одностороннее доверие гарантии.</summary>
    public const double Confidence = 0.95;

    private const double Alpha = 1 - Confidence;

    private static readonly double[] s_logFactorial = BuildLogFactorial(5000);

    /// <summary>Нижняя граница доли прогонов в границе при <paramref name="misses"/> промахах из <paramref name="n"/>.</summary>
    public static double LowerShare(int n, int misses)
    {
        var successes = n - misses;
        if (n <= 0 || successes <= 0)
            return 0;
        if (misses == 0)
            return Math.Pow(Alpha, 1.0 / n);
        // P(успехов не меньше s | p) растёт с p. Граница — такое p, при котором эта вероятность равна Alpha.
        double low = 0, high = 1;
        for (var i = 0; i < 100; i++)
        {
            var middle = (low + high) / 2;
            if (TailAtLeast(n, successes, middle) < Alpha)
                low = middle;
            else
                high = middle;
        }
        return low;
    }

    /// <summary>Наименьшее число прогонов без промахов, при котором нижняя граница доли не ниже <paramref name="share"/>.</summary>
    public static int RunsNeeded(double share) => (int)Math.Ceiling(Math.Log(Alpha) / Math.Log(share));

    /// <summary>Наибольшее число промахов, которое допускает план из <paramref name="n"/> прогонов для доли <paramref name="share"/>; -1, если и без промахов нельзя.</summary>
    public static int MaxMisses(int n, double share)
    {
        var allowed = -1;
        for (var misses = 0; misses <= n; misses++)
        {
            if (LowerShare(n, misses) < share)
                break;
            allowed = misses;
        }
        return allowed;
    }

    /// <summary>
    /// Ранний провал: даже если все оставшиеся прогоны уложатся в границу, план не даст долю <paramref name="share"/>.
    /// Остановка по этому правилу не искажает вывод: решение «не гарантируется» принимается без обращения к будущим данным.
    /// Остановки по успеху нет: досрочный успех исказил бы уверенность, поэтому план идёт до конца.
    /// </summary>
    public static bool FailedEarly(int planned, int misses, double share) => LowerShare(planned, misses) < share;

    /// <summary>Квантиль распределения Стьюдента, одностороннее <paramref name="level"/>, df степеней свободы.</summary>
    public static double StudentQuantile(double level, int df)
    {
        double low = 0, high = 1000;
        for (var i = 0; i < 200; i++)
        {
            var middle = (low + high) / 2;
            if (StudentCdf(middle, df) < level)
                low = middle;
            else
                high = middle;
        }
        return (low + high) / 2;
    }

    /// <summary>Односторонняя граница среднего логарифма отношений: с уверенностью 95 % среднее не ниже этого значения.</summary>
    public static double MeanLowerBound(IReadOnlyList<double> logs)
    {
        var n = logs.Count;
        var mean = logs.Average();
        var deviation = StandardDeviation(logs);
        return mean - StudentQuantile(Confidence, n - 1) * deviation / Math.Sqrt(n);
    }

    /// <summary>
    /// Наименьшее замедление (доля, не логарифм), которое этот разброс отличит от нуля с мощностью 80 % при одностороннем 95 %.
    /// Считает по разбросу уже собранных отношений, поэтому число в отчёте не придумано.
    /// </summary>
    public static double DetectableSlowdown(IReadOnlyList<double> logs)
    {
        var n = logs.Count;
        if (n < 3)
            return double.PositiveInfinity;
        var deviation = StandardDeviation(logs);
        var df = n - 1;
        var effect = (StudentQuantile(Confidence, df) + StudentQuantile(0.8, df)) * deviation / Math.Sqrt(n);
        return Math.Exp(effect) - 1;
    }

    public static double StandardDeviation(IReadOnlyList<double> values)
    {
        var mean = values.Average();
        return Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1));
    }

    /// <summary>P(успехов не меньше s), n опытов, вероятность успеха p. Суммы в логарифмах: n до тысяч.</summary>
    private static double TailAtLeast(int n, int s, double p)
    {
        var logP = Math.Log(p);
        var logQ = Math.Log(1 - p);
        double total = 0;
        for (var k = s; k <= n; k++)
            total += Math.Exp(LogChoose(n, k) + k * logP + (n - k) * logQ);
        return total;
    }

    private static double LogChoose(int n, int k) => s_logFactorial[n] - s_logFactorial[k] - s_logFactorial[n - k];

    private static double[] BuildLogFactorial(int size)
    {
        var table = new double[size + 1];
        for (var i = 2; i <= size; i++)
            table[i] = table[i - 1] + Math.Log(i);
        return table;
    }

    /// <summary>Функция распределения Стьюдента через неполную бета-функцию.</summary>
    private static double StudentCdf(double t, int df)
    {
        var x = df / (df + t * t);
        var tail = 0.5 * RegularizedBeta(x, df / 2.0, 0.5);
        return t >= 0 ? 1 - tail : tail;
    }

    /// <summary>Регуляризованная неполная бета-функция I_x(a, b), дробь Лентца (Numerical Recipes, betacf).</summary>
    private static double RegularizedBeta(double x, double a, double b)
    {
        if (x <= 0)
            return 0;
        if (x >= 1)
            return 1;
        var front = Math.Exp(LogGamma(a + b) - LogGamma(a) - LogGamma(b) + a * Math.Log(x) + b * Math.Log(1 - x));
        if (x < (a + 1) / (a + b + 2))
            return front * ContinuedFraction(x, a, b) / a;
        return 1 - front * ContinuedFraction(1 - x, b, a) / b;
    }

    private static double ContinuedFraction(double x, double a, double b)
    {
        const double tiny = 1e-300;
        var c = 1.0;
        var d = 1 - (a + b) * x / (a + 1);
        if (Math.Abs(d) < tiny)
            d = tiny;
        d = 1 / d;
        var h = d;
        for (var m = 1; m <= 1000; m++)
        {
            var m2 = 2 * m;
            var step = m * (b - m) * x / ((a + m2 - 1) * (a + m2));
            d = 1 + step * d;
            if (Math.Abs(d) < tiny)
                d = tiny;
            c = 1 + step / c;
            if (Math.Abs(c) < tiny)
                c = tiny;
            d = 1 / d;
            h *= d * c;
            step = -(a + m) * (a + b + m) * x / ((a + m2) * (a + m2 + 1));
            d = 1 + step * d;
            if (Math.Abs(d) < tiny)
                d = tiny;
            c = 1 + step / c;
            if (Math.Abs(c) < tiny)
                c = tiny;
            d = 1 / d;
            var delta = d * c;
            h *= delta;
            if (Math.Abs(delta - 1) < 3e-12)
                break;
        }
        return h;
    }

    /// <summary>Логарифм гамма-функции, ряд Ланцоша.</summary>
    private static double LogGamma(double x)
    {
        double[] coefficients = [76.18009172947146, -86.50532032941677, 24.01409824083091, -1.231739572450155, 0.1208650973866179e-2, -0.5395239384953e-5];
        var y = x;
        var tmp = x + 5.5;
        tmp -= (x + 0.5) * Math.Log(tmp);
        double series = 1.000000000190015;
        foreach (var c in coefficients)
            series += c / ++y;
        return -tmp + Math.Log(2.5066282746310005 * series / x);
    }

    /// <summary>Число для отчёта: процент с одним знаком после запятой, по-английски.</summary>
    public static string Percent(double fraction) => (fraction * 100).ToString("0.0", CultureInfo.InvariantCulture) + " %";
}
