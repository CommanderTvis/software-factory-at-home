// Данные замера: одна строка на каждый запуск, калибровка и вердикт по гарантии. Строки не удаляются:
// недействительный прогон остаётся в файле с причиной, и отчёт показывает, сколько их было.
// Файлы замера одной машины лежат в perf/results/<идентификатор>/ с паспортом runs.run.json (scripts/lib/Provenance.cs).
using System.Globalization;

/// <summary>Одна попытка гарантии: один прогон одного инструмента, с состоянием и проверкой ответа.</summary>
internal sealed record Run(
    string Guarantee,
    string Tool,
    int Round,
    bool Valid,
    string Reason,
    bool StateOk,
    int ExitCode,
    bool OutputOk,
    double Seconds,
    double PeakMb,
    double IdleMb,
    double DiskMb,
    double Steal,
    double WaitS)
{
    public const string Header = "guarantee\ttool\tround\tvalid\treason\tstate_ok\texit\toutput_ok\twall_s\tpeak_mb\tidle_mb\tdisk_mb\tsteal\twait_s";

    public string ToLine() => string.Join('\t',
        Guarantee, Tool, Round, Valid ? 1 : 0, Reason.Replace('\t', ' ').Replace('\n', ' '), StateOk ? 1 : 0, ExitCode, OutputOk ? 1 : 0,
        Format(Seconds), Format(PeakMb), Format(IdleMb), Format(DiskMb), Format(Steal), Format(WaitS));

    public static Run Parse(string line)
    {
        var f = line.Split('\t');
        return new Run(f[0], f[1], int.Parse(f[2], CultureInfo.InvariantCulture), f[3] == "1", f[4], f[5] == "1", int.Parse(f[6], CultureInfo.InvariantCulture),
            f[7] == "1", Number(f[8]), Number(f[9]), Number(f[10]), Number(f[11]), Number(f[12]), Number(f[13]));
    }

    private static string Format(double value) => value.ToString("0.000", CultureInfo.InvariantCulture);

    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
}

/// <summary>Заход калибровки: когда (до, между кругами, после), какая работа, сколько заняла, в допуске ли.</summary>
internal static class CalibrationLog
{
    public const string Header = "point\tround\tworkload\tseconds\treference\tinside";

    public static string Line(string point, int round, Workload work) => string.Join('\t', point, round, work.Name,
        work.Seconds.ToString("0.000", CultureInfo.InvariantCulture), work.Reference.ToString("0.000", CultureInfo.InvariantCulture), work.Inside ? 1 : 0);
}

/// <summary>Вердикт по одной гарантии на одной машине: сколько прогонов в границе и что из этого следует.</summary>
internal sealed record Verdict(string Guarantee, string Machine, int Valid, int Invalid, int Misses, double Lower, double Worst, bool Passes, string Why)
{
    /// <summary>Считает по прогонам первых <paramref name="g"/>.Runs кругов: остальное не входит в план.</summary>
    public static Verdict Of(Guarantee g, string machine, IReadOnlyList<Run> runs, bool baseline)
    {
        var planned = runs.Where(r => r.Guarantee == g.Measure && r.Round <= g.Runs).ToList();
        var valid = planned.Where(r => r.Valid).ToList();
        // Промах: ответ неверен (код выхода и текст проверены в сценарии) или время больше границы. Код выхода сам по себе не промах.
        var misses = valid.Count(r => !r.OutputOk || Value(g, r) > g.Bound);
        var invalid = planned.Count(r => !r.Valid);
        var lower = Stats.LowerShare(valid.Count, misses);
        var worst = valid.Count == 0 ? double.NaN : valid.Max(r => Value(g, r));
        string why;
        var passes = false;
        if (!baseline)
            why = "машина не базовая: только для сравнения";
        else if (g.Target)
            why = "цель: не гарантия";
        else if (valid.Count < g.Runs)
            why = $"недействительных прогонов {invalid} из {g.Runs}: планом не покрыто";
        else if (lower < g.Share)
            why = $"нижняя граница доли {Stats.Percent(lower)} ниже {Stats.Percent(g.Share)}";
        else
        {
            passes = true;
            why = "проходит";
        }
        return new Verdict(g.Name, machine, valid.Count, invalid, misses, lower, worst, passes, why);
    }

    /// <summary>Значение метрики прогона в единицах гарантии: секунды или мегабайты.</summary>
    public static double Value(Guarantee g, Run r) => g.Metric switch
    {
        "time" => r.Seconds,
        "peak_mb" => r.PeakMb,
        "idle_mb" => r.IdleMb,
        "disk_mb" => r.DiskMb,
        _ => throw new Refusal($"метрика {g.Metric}"),
    };
}
