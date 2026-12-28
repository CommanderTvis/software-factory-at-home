using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Sfah.Worker;

/// <summary>
/// Запись стадий каждого проекта для расчёта расписания: <c>SFAH_TRACE=файл</c>, читает её <c>profiling/schedule.cs</c>.
/// Процессорное время — всего процесса, поэтому у стадии оно своё, только если проекты идут по одному (<c>SFAH_PARALLEL=1</c>).
/// </summary>
internal sealed class StageTrace
{
    private static readonly string? s_file = Environment.GetEnvironmentVariable("SFAH_TRACE") is { Length: > 0 } file ? file : null;
    private static readonly Lock s_guard = new();

    private readonly string _project;
    private double _began, _cpu;

    private StageTrace(string project)
    {
        _project = project;
        (_began, _cpu) = (Now, Cpu);
    }

    public static bool IsOn => s_file is not null;

    private static double Now => Environment.TickCount64;

    private static double Cpu => Environment.CpuUsage.TotalTime.TotalMilliseconds;

    public static StageTrace? Start(string project) => IsOn ? new StageTrace(project) : null;

    /// <summary>Стадия закончилась, началась следующая.</summary>
    public void Mark(string stage)
    {
        var (now, cpu) = (Now, Cpu);
        Write("stage", _project, stage, Number(_began), Number(now), Number(cpu - _cpu));
        (_began, _cpu) = (now, cpu);
    }

    /// <summary>Сколько работал каждый генератор проекта. У генератора без новых входов это почти ноль.</summary>
    public void Generators(GeneratorDriver driver)
    {
        foreach (var generator in driver.GetTimingInfo().GeneratorTimes)
            Write("generator", _project, generator.Generator.GetGeneratorType().FullName ?? "", Number(generator.ElapsedTime.TotalMilliseconds));
    }

    /// <summary>Сколько работал каждый анализатор проекта, сумма по потокам. Это таблица, которую csc печатает с <c>/reportanalyzer</c>.</summary>
    public void Analyzers(string report)
    {
        foreach (var line in report.Split('\n'))
        {
            // Строка анализатора: секунды, проценты, имя и коды в скобках. У строки сборки отступ перед именем меньше.
            var parts = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3 && line.TrimEnd().EndsWith(')') && double.TryParse(parts[0].TrimStart('<'), CultureInfo.CurrentCulture, out var seconds))
                Write("analyzer", _project, parts[2].Trim(), Number(seconds * 1000));
        }
    }

    /// <summary>Действия анализатора, которых у него больше нуля.</summary>
    public void Kinds(string analyzer, Microsoft.CodeAnalysis.Diagnostics.Telemetry.AnalyzerActionCounts info) =>
        Write("kinds", _project, analyzer, string.Join(',', new[]
        {
            ("start", info.CompilationStartActionsCount), ("end", info.CompilationEndActionsCount), ("compilation", info.CompilationActionsCount),
            ("symbolstart", info.SymbolStartActionsCount), ("additional", info.AdditionalFileActionsCount), ("model", info.SemanticModelActionsCount),
            ("tree", info.SyntaxTreeActionsCount), ("symbol", info.SymbolActionsCount), ("node", info.SyntaxNodeActionsCount),
            ("operation", info.OperationActionsCount + info.OperationBlockActionsCount + info.OperationBlockStartActionsCount),
            ("block", info.CodeBlockActionsCount + info.CodeBlockStartActionsCount), ("serial", info.Concurrent ? 0 : 1),
        }.Where(pair => pair.Item2 > 0).Select(pair => $"{pair.Item1}={pair.Item2}")));

    /// <summary>Что повторено после правки: анализаторы, которым понадобился весь проект, и число файлов для остальных.</summary>
    public void Redone(IEnumerable<string> whole, int files) => Write("redone", _project, string.Join(',', whole), Number(files));

    /// <summary>Событие запроса: начало с графом проектов или конец. Последними идут паузы мусорщика, число сборок мусора второго и нулевого поколения и работа JIT: миллисекунды и методы.</summary>
    public static void Note(string kind, params string[] values)
    {
        if (IsOn)
            Write([kind, .. values, Number(Now), Number(Cpu), Number(GC.GetTotalPauseDuration().TotalMilliseconds), Number(GC.CollectionCount(2)), Number(GC.CollectionCount(0)),
                Number(System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds), Number(System.Runtime.JitInfo.GetCompiledMethodCount())]);
    }

    private static string Number(double value) => value.ToString("0", CultureInfo.InvariantCulture);

    private static void Write(params string[] values)
    {
        lock (s_guard)
            File.AppendAllText(s_file!, string.Join('\t', values) + "\n");
    }
}
