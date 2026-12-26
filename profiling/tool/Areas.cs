using System.Globalization;
using System.Text;
using Microsoft.Diagnostics.Runtime;

namespace MemProfile;

/// <summary>
/// Живая куча из дампа по областям графика. Области и их порядок заданы в <see cref="Names"/>.
/// Строки, массивы и коллекции относятся к области ближайшего доминатора, у которого она есть.
/// </summary>
internal static class Areas
{
    public static readonly string[] Names = ["text", "trees", "metadata", "symbols", "bodies", "emit", "other"];

    private const sbyte Other = 6;

    /// <summary>Общие объекты воркера: корни и кэши. Всё, до чего от них можно дойти, принадлежит не текущей проверке.</summary>
    private static readonly string[] s_shared = ["Sfah.Worker.Roots", "Sfah.Worker.TreeCache", "Sfah.Worker.MetadataCache", "Sfah.Worker.AnalyzerStore", "Sfah.Worker.FileHashes"];

    /// <summary>
    /// Печатает строки «ключ, байты»: live.область, shared.область (часть live, которую держат корни и кэши воркера),
    /// native.metadata (метаданные ссылок в обычной памяти), heap.objects (все объекты кучи вместе с мёртвыми).
    /// Код 3 — дамп снят посреди сборки мусора.
    /// </summary>
    public static int Run(Options options)
    {
        if (options.Get("--probe") is { } dump)
            return Probe(dump);
        using var graph = new HeapGraph(options.Rest[0]);
        if (!graph.Heap.CanWalkHeap)
        {
            Console.Error.WriteLine("дамп снят посреди сборки мусора");
            return 3;
        }
        var count = graph.Address.Length;
        var own = graph.TypeNames.Select(Of).ToArray();
        var area = new sbyte[count];
        area[0] = Other;
        for (var i = 1; i < count; i++)
            area[i] = own[graph.Type[i]] is >= 0 and var known ? known : area[graph.Dominator[i]];

        var shared = Reachable(graph, s_shared);
        var live = new long[Names.Length];
        var held = new long[Names.Length];
        long native = 0, nativeHeld = 0;
        for (var i = 1; i < count; i++)
        {
            live[area[i]] += graph.Size[i];
            if (shared[i])
                held[area[i]] += graph.Size[i];
            if (graph.NameOf(i) == "System.Reflection.Internal.NativeHeapMemoryBlock")
            {
                var size = graph.ObjectOf(i).ReadField<int>("_size");
                native += size;
                if (shared[i])
                    nativeHeld += size;
            }
        }
        for (var i = 0; i < Names.Length; i++)
            Console.WriteLine($"live.{Names[i]}\t{live[i]}\nshared.{Names[i]}\t{held[i]}");
        Console.WriteLine($"native.metadata\t{native}\nnative.shared\t{nativeHeld}");
        Console.WriteLine($"heap.objects\t{graph.Heap.Segments.Sum(s => (long)s.ObjectRange.Length)}");
        // Точка внутри кучи: по ней в smaps находится весь диапазон, который зарезервировал сборщик. Неизменяемые сегменты лежат отдельно.
        Console.WriteLine($"heap.address\t{graph.Heap.Segments.Where(s => s.Kind != GCSegmentKind.Frozen).MaxBy(s => s.ObjectRange.Length)!.ObjectRange.Start}");
        if (options.Get("--types") is { } path)
            WriteTypes(graph, area, path);
        return 0;
    }

    /// <summary>
    /// Быстрая проверка, годится ли дамп: сборка мусора не идёт и стеки всех потоков читаются. На негодном дампе
    /// библиотека отладки может и упасть, поэтому для вызывающего любой ненулевой код значит «снять заново».
    /// </summary>
    private static int Probe(string dump)
    {
        using var target = DataTarget.LoadDump(dump);
        using var runtime = target.ClrVersions.Single().CreateRuntime();
        if (!runtime.Heap.CanWalkHeap)
            return 3;
        Console.WriteLine(runtime.Heap.EnumerateRoots().Count());
        return 0;
    }

    private static bool[] Reachable(HeapGraph graph, string[] types)
    {
        var seen = new bool[graph.Address.Length];
        var pending = new Stack<int>(Enumerable.Range(1, seen.Length - 1).Where(i => types.Contains(graph.NameOf(i))));
        foreach (var i in pending)
            seen[i] = true;
        while (pending.TryPop(out var id))
        {
            foreach (var address in graph.ObjectOf(id).EnumerateReferenceAddresses(carefully: false, considerDependantHandles: true))
            {
                if (graph.Index.TryGetValue(address, out var next) && !seen[next])
                {
                    seen[next] = true;
                    pending.Push(next);
                }
            }
        }
        return seen;
    }

    /// <summary>Крупнейшие типы каждой области: по ним проверяется, что область выбрана верно.</summary>
    private static void WriteTypes(HeapGraph graph, sbyte[] area, string path)
    {
        var text = new StringBuilder("область\tтип\tобъектов\tМБ\n");
        foreach (var group in Enumerable.Range(1, area.Length - 1).GroupBy(i => area[i]).OrderBy(g => g.Key))
        {
            foreach (var type in group.GroupBy(i => graph.Type[i]).Select(g => (g.Key, Count: g.Count(), Bytes: g.Sum(i => (long)graph.Size[i]))).OrderByDescending(g => g.Bytes).Take(25))
                text.AppendLine(CultureInfo.InvariantCulture, $"{Names[group.Key]}\t{graph.TypeNames[type.Key]}\t{type.Count}\t{HeapReport.Mb(type.Bytes)}");
        }
        File.WriteAllText(path, text.ToString());
    }

    /// <summary>Номер области по имени типа или -1, если тип общий.</summary>
    private static sbyte Of(string type)
    {
        if (type.EndsWith("[]", StringComparison.Ordinal))
            return -1;
        if (type.StartsWith("System.Reflection.Metadata.", StringComparison.Ordinal) || type.StartsWith("System.Reflection.PortableExecutable.", StringComparison.Ordinal))
            return type.Contains("Builder", StringComparison.Ordinal) || type.Contains("Blob", StringComparison.Ordinal) && !type.Contains("Reader", StringComparison.Ordinal) ? Area("emit") : Area("metadata");
        if (type.StartsWith("System.Reflection.Internal.", StringComparison.Ordinal))
            return Area("metadata");
        if (type.StartsWith("Microsoft.DiaSymReader.", StringComparison.Ordinal))
            return Area("emit");
        // Места символов и ссылки на их объявления; таблицы строк и лексем разбора.
        if (type is "Microsoft.CodeAnalysis.SourceLocation" || type.EndsWith("SyntaxReference", StringComparison.Ordinal))
            return Area("symbols");
        if (type.StartsWith("Roslyn.Utilities.TextKeyedCache", StringComparison.Ordinal) || type.StartsWith("Roslyn.Utilities.StringTable", StringComparison.Ordinal))
            return Area("text");
        // Дерево ссылается на текст и зелёный корень, а не наоборот, поэтому обе области видны по самим типам.
        return Categories.Of(type) switch
        {
            null => -1,
            "зелёные узлы" or "тексты файлов" => Area("text"),
            "красные узлы" or "деревья: сами объекты" => Area("trees"),
            "символы из ссылок" or "метаданные ссылок" or "чтение и запись метаданных (SRM)" => Area("metadata"),
            "символы исходников" or "символы подставленные и синтезированные" or "таблица объявлений" => Area("symbols"),
            "связанные деревья" or "биндеры" or "анализаторы и семантические модели" => Area("bodies"),
            "метаданные и IL на выходе" or "тела методов и модуль на выходе" => Area("emit"),
            _ => IsBody(type) ? Area("bodies") : Other,
        };
    }

    /// <summary>Анализ потоков, понижение и выбор перегрузок: общая классификация складывает их в «прочее».</summary>
    private static bool IsBody(string type) =>
        s_bodies.Any(part => type.Contains(part, StringComparison.Ordinal));

    private static readonly string[] s_bodies =
    [
        "Walker", "Rewriter", "FlowAnalysis", "MethodCompiler", "OverloadResolution", "MemberResolution", "MemberAnalysis", "LookupResult",
        "TypeInferrer", "Operations.", "FlowState", "UnboundLambda", "MethodGroup", "TypeCompilationState", "ExecutableCode", "MethodBodySemantic",
        "CompilationUnitCompletedEvent", "SymbolDeclaredCompilationEvent",
    ];

    private static sbyte Area(string name) => (sbyte)Array.IndexOf(Names, name);
}

/// <summary>Адреса методов в живом процессе: по ним драйвер замера ставит метки фаз, не трогая сам компилятор.</summary>
internal static class Methods
{
    /// <summary><c>methods pid Тип.Метод ...</c>: печатает имя и адрес кода. У метода с перегрузками берётся каждая.</summary>
    public static int Run(Options options)
    {
        using var target = DataTarget.AttachToProcess(int.Parse(options.Rest[0], CultureInfo.InvariantCulture), suspend: true);
        var runtime = target.ClrVersions.Single().CreateRuntime();
        var wanted = options.Rest.Skip(1).Select(name => (Name: name, Type: name[..name.LastIndexOf('.')], Method: name[(name.LastIndexOf('.') + 1)..])).ToArray();
        foreach (var module in runtime.EnumerateModules())
        {
            foreach (var (name, typeName, methodName) in wanted)
            {
                if (module.EnumerateTypeDefToMethodTableMap().Select(pair => runtime.GetTypeByMethodTable(pair.MethodTable)).FirstOrDefault(t => t?.Name == typeName) is not { } type)
                    continue;
                foreach (var method in type.Methods.Where(m => m.Name == methodName && m.NativeCode is not (0 or ulong.MaxValue)))
                    Console.WriteLine($"{name}\t{method.NativeCode}");
            }
        }
        return 0;
    }
}
