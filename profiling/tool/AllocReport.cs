using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

namespace MemProfile;

/// <summary>
/// Выделения по местам вызова из трассы EventPipe. Если дан дамп из того же запуска без единой сборки мусора,
/// адреса не менялись, и каждая выборка делится на короткоживущую и дожившую до дампа.
/// </summary>
internal static class AllocReport
{
    public static int Run(Options options)
    {
        using var heap = options.Get("--dump") is { } dump ? new HeapGraph(dump, dominators: false) : null;
        var etlx = TraceLog.CreateFromEventPipeDataFile(options.Rest[0]);
        using var log = new TraceLog(etlx);
        var bySite = new Dictionary<string, (long Bytes, long Alive)>();
        var byStep = new Dictionary<string, (long Bytes, long Alive)>();
        var byType = new Dictionary<string, (long Bytes, long Alive)>();
        long total = 0, survived = 0, samples = 0, collections = 0;
        var source = log.Events.GetSource();
        source.Clr.GCStart += _ => collections++;
        void Add(TraceEvent e, string type, ulong address, long bytes)
        {
            samples++;
            total += bytes;
            var alive = heap?.Index.ContainsKey(address) == true ? bytes : 0;
            survived += alive;
            string site = "?", step = "вне шагов";
            for (var frame = e.CallStack(); frame is not null; frame = frame.Caller)
            {
                var method = frame.CodeAddress.FullMethodName;
                if (!method.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal))
                    continue;
                method = method.Split('(')[0].Replace("Microsoft.CodeAnalysis.", "");
                if (site == "?" && !method.StartsWith("PooledObjects", StringComparison.Ordinal) && !method.StartsWith("Collections", StringComparison.Ordinal))
                    site = method;
                if (step == "вне шагов" && Steps.FirstOrDefault(s => method.Contains(s.Mark, StringComparison.Ordinal)).Name is { } name)
                    step = name;
            }
            Count(bySite, $"{site} → {type}", bytes, alive);
            Count(byStep, step, bytes, alive);
            Count(byType, type, bytes, alive);
        }
        source.Clr.GCAllocationTick += e => Add(e, e.TypeName, e.Address, e.AllocationAmount64);
        source.Process();

        Console.WriteLine($"# выборок {samples}, выделено {HeapReport.Mb(total)} МБ, дожило {HeapReport.Mb(survived)} МБ, сборок мусора {collections}");
        var top = options.Int("--top", 40);
        Print("Шаг", byStep, top);
        Print("Тип", byType, top);
        Print("Место вызова", bySite, top * 2);
        if (survived > 0)
        {
            Console.WriteLine("\n## Места вызова по дожившему\nместо\tМБ\tдожило, МБ");
            foreach (var (key, value) in bySite.OrderByDescending(p => p.Value.Alive).Take(top))
                Console.WriteLine($"{key}\t{HeapReport.Mb(value.Bytes)}\t{HeapReport.Mb(value.Alive)}");
        }
        return 0;

        static void Count(Dictionary<string, (long, long)> map, string key, long bytes, long alive)
        {
            var (b, a) = map.GetValueOrDefault(key);
            map[key] = (b + bytes, a + alive);
        }
        static void Print(string title, Dictionary<string, (long Bytes, long Alive)> map, int top)
        {
            Console.WriteLine($"\n## {title}\nимя\tМБ\tдожило, МБ");
            foreach (var (key, value) in map.OrderByDescending(p => p.Value.Bytes).Take(top))
                Console.WriteLine($"{key}\t{HeapReport.Mb(value.Bytes)}\t{HeapReport.Mb(value.Alive)}");
        }
    }

    // Порядок важен: первым проверяется ближайший к выделению кадр.
    private static readonly (string Mark, string Name)[] Steps =
    [
        ("NullableWalker.AnalyzeIfNeeded", "анализ nullable"),
        ("FlowAnalysisPass.Rewrite", "анализ потоков"),
        ("DefiniteAssignmentPass.Analyze", "анализ потоков"),
        ("RefSafetyAnalysis.Analyze", "анализ потоков"),
        ("DiagnosticsPass.IssueDiagnostics", "анализ потоков"),
        ("LowerBodyOrInitializer", "ловеринг"),
        ("GenerateMethodBody", "генерация IL"),
        ("BindMethodBody", "связывание"),
        ("BindFieldInitializers", "связывание"),
        ("CompileNamedType", "остальное в типе"),
        ("SerializePeToStream", "запись сборки и PDB"),
        ("GetSourceDeclarationDiagnostics", "символы и их диагностики"),
        ("RunGenerators", "генераторы"),
        ("AnalyzerDriver", "анализаторы"),
        ("AnalyzerExecutor", "анализаторы"),
        ("ParseFile", "разбор"),
        ("ReferenceManager", "ссылки"),
    ];
}
