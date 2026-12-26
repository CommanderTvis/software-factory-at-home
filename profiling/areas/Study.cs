// Что и на чём измеряется: проекты, правки, сценарии, фазы и области.
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Правка worktree: в файле проекта заменяется первое вхождение текста.</summary>
internal sealed record Edit(string File, string Before, string After);

internal static class Study
{
    public const double Mb = 1 << 20;

    public static readonly string[] Heap = ["text", "trees", "metadata", "symbols", "bodies", "emit", "other"];
    public static readonly string[] Areas = ["runtime", .. Heap, "garbage"];
    public static readonly string[] Phases = ["start", "parse", "refs", "generators", "declare", "bodies", "analyze", "emit"];

    public static readonly string Work = Path.Combine(Toolchain.Work, "areas");
    public static readonly string Results = Path.Combine(Toolchain.Repo, "profiling/results/areas");

    /// <summary>Код, от которого зависят числа. Если он изменился после замера, сводить старые прогоны нельзя.</summary>
    public static readonly string[] Code = [.. Provenance.Code, "profiling/areas.cs", "profiling/areas", "profiling/lib", "profiling/tool", "profiling/capture-csc.cs"];

    /// <summary>Какие процессы запускает группа и какие сценарии в них идут. Сценарий с «~» в таблицы не попадает.</summary>
    public static readonly Dictionary<string, string[]> Scenarios = new()
    {
        ["stock"] = ["stock-root", "stock-worktree"], ["own"] = ["stock-root~", "stock-worktree-own"], ["noemit"] = ["stock-root-noemit", "stock-worktree-noemit"],
        ["own-noemit"] = ["stock-root-noemit~", "stock-worktree-own-noemit"],
        ["check"] = ["sfah-root", "sfah-worktree"], ["build"] = ["sfah-build-root", "sfah-build-worktree"],
    };

    private const string Cleared = "            _bestResultState = ThreeState.Unknown;\n";
    private const string Annotated = "    internal readonly struct TypeWithAnnotations : IFormattable\n    {\n";
    private const string Builder = "    public readonly struct CssBuilder\n    {\n";
    private const string Constructor = "        public CssBuilder()\n        {\n";
    private const string Styled = "        public StyleBuilder()\n        {\n";
    private const string Reset = "            _kind = LookupResultKind.Empty;\n";
    private const string Released = "                        builder.Clear();\n";
    private const string Compared = "        return base.CompareTo(other);\n";
    private const string Hashed = "    /// <inheritdoc />\n    public override int GetHashCode()\n";

    public static readonly Dictionary<(string Subject, string Name), Edit> Edits = new()
    {
        [("roslyn", "body")] = new("Binder/Semantics/OverloadResolution/OverloadResolutionResult.cs", Cleared, Cleared + "            _ = this.ResultsBuilder.Count;\n"),
        [("roslyn", "api")] = new("Symbols/TypeWithAnnotations.cs", Annotated, Annotated + "        public static int SfahAdded(int value) => value + 1;\n"),
        [("roslyn-asis", "body")] = new("Binder/Semantics/OverloadResolution/OverloadResolutionResult.cs", Cleared, Cleared + "            _ = this.ResultsBuilder.Count;\n"),
        [("mudblazor", "body")] = new("Utilities/CssBuilder.cs", Constructor, Constructor + "            _ = string.Empty.Length;\n"),
        [("mudblazor", "api")] = new("Utilities/CssBuilder.cs", Builder,
            Builder + "        /// <summary>Added.</summary>\n        /// <param name=\"value\">Value.</param>\n        /// <returns>Value.</returns>\n        public static int SfahAdded(int value) => value + 1;\n\n"),
        [("quartz", "body")] = new("JobKey.cs", Compared, "        _ = string.Empty.Length;\n" + Compared),
        [("quartz", "api")] = new("JobKey.cs", Hashed, "    /// <summary>Added.</summary>\n    public static int SfahAdded(int value) => value + 1;\n\n" + Hashed),
    };

    /// <summary>Вторая правка каждого из двух агентов в его рабочем дереве, тоже в теле метода.</summary>
    public static readonly Dictionary<(string Subject, int Agent), Edit> AgentEdits = new()
    {
        [("roslyn", 1)] = new("Binder/LookupResult.cs", Reset, Reset + "            _ = _symbolList.Count;\n"),
        [("roslyn", 2)] = new("Symbols/ConstraintsHelper.cs", Released, "                        _ = builder.Count;\n" + Released),
        [("mudblazor", 1)] = new("Utilities/StyleBuilder.cs", Styled, Styled + "            _ = string.Empty.Length;\n"),
        [("mudblazor", 2)] = new("Utilities/CssBuilder.cs", Constructor, Constructor + "            _ = string.Empty.GetType();\n"),
    };

    /// <summary>Что мерит команда без аргументов: проект, правка, группы, число кругов.</summary>
    public static readonly (string Subject, string Edit, string[] Groups, int Runs)[] All =
    [
        ("roslyn", "body", [.. Scenarios.Keys], 5), ("roslyn", "api", [.. Scenarios.Keys], 5), ("roslyn-asis", "body", ["check"], 5),
        ("mudblazor", "body", [.. Scenarios.Keys], 5), ("mudblazor", "api", [.. Scenarios.Keys], 5), ("quartz", "body", [.. Scenarios.Keys], 5),
    ];
}

/// <summary>Настройки одного ряда: проект с правкой.</summary>
internal sealed record Series(string Subject, string Edit, string[] Groups, int Runs, int Shots, int Parallel)
{
    public string Name => $"{Subject}-{Edit}";
    public string Base => Path.Combine(Study.Work, Subject);
    public string Folder(string group, string run) => Path.Combine(Base, "runs", Edit, group, run);
    public string LiveLog => Path.Combine(Base, "runs", Edit, "live.tsv");
    public string Table(string suffix) => Path.Combine(Study.Results, Name + suffix);

    /// <summary>Прогоны сценария и тот из них, у которого время медианное.</summary>
    public (Scenario Median, Scenario[] Runs) Measured(string group, string scenario)
    {
        Scenario[] runs = [.. Enumerable.Range(0, Runs).Select(i => Session.Load(Folder(group, $"run{i}"))[scenario])];
        return (runs.OrderBy(r => r.Ended - r.Started).ElementAt(runs.Length / 2), runs);
    }
}

/// <summary>Один прогон сценария. Время в секундах монотонных часов, память в байтах.</summary>
internal sealed class Scenario
{
    public double Started { get; set; }
    public double Ended { get; set; }
    public double Cpu { get; set; }
    public double Steal { get; set; }

    /// <summary>Опросы: время, RssAnon, RssFile, RssShmem.</summary>
    public required List<double[]> Rows { get; set; }
    public required Dictionary<string, double> Hits { get; set; }

    /// <summary>Вехи по порядку: фазы компиляции или общие вехи двух агентов.</summary>
    public string[] Order { get; set; } = Study.Phases;
    public Shot? Idle { get; set; }
    public List<double[]> Pauses { get; set; } = [];
    public List<Shot> Shots { get; set; } = [];

    /// <summary>Первый сервер в stock-worktree-own: снимок и память до начала и после конца сценария.</summary>
    public Shot? First { get; set; }
    public long[]? Held { get; set; }
    public long[]? HeldAfter { get; set; }
    public double? Retained { get; set; }
    public string? Status { get; set; }

    /// <summary>Время работы без остановок на снимки.</summary>
    public double Active(double at) => at - Started - Pauses.Where(p => p[0] < at).Sum(p => Math.Min(p[1], at) - p[0]);

    /// <summary>Начала фаз в секундах работы. Фаза, начавшаяся раньше предыдущей, пропускается.</summary>
    public (List<(string Phase, double At)> Phases, double End) Boundaries()
    {
        var found = new List<(string, double)> { ("start", 0.0) };
        var last = 0.0;
        foreach (var phase in Order.Skip(1))
        {
            if (Hits.TryGetValue(phase, out var hit) && Active(hit) is var at && at >= last)
            {
                found.Add((phase, at));
                last = at;
            }
        }
        return (found, Active(Ended));
    }
}

/// <summary>Снимок остановленного процесса. Состав появляется после разбора дампа.</summary>
internal sealed class Shot
{
    public string Dump { get; set; } = "";
    public required long[] Memory { get; set; }
    public double At { get; set; }
    public int Attempt { get; set; }
    public Dictionary<string, long> Values { get; set; } = [];

    /// <summary>Занятая память в диапазоне сборщика мусора и анонимная память вне его.</summary>
    public long Heap { get; set; }
    public long Outside { get; set; }

    public double Live => Study.Heap.Sum(area => Values[$"live.{area}"]);
}

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
}
