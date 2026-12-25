using System.Runtime.InteropServices;

namespace MemProfile;

/// <summary>Что лежит в куче: по категориям, по типам, по владельцам, повторы строк, пустоты в массивах и нечитанное.</summary>
internal static class HeapReport
{
    public static int Run(Options options)
    {
        using var graph = new HeapGraph(options.Rest[0]);
        var top = options.Int("--top", 40);
        var count = graph.Address.Length;
        Console.WriteLine($"# {Path.GetFileName(options.Rest[0])}: живых объектов {count - 1}, {Mb(graph.TotalBytes)} МБ");

        // Общие типы (строки, массивы, коллекции) относятся к ближайшему доминатору из Roslyn.
        var own = graph.TypeNames.Select(Categories.Of).ToArray();
        var category = new string[count];
        category[0] = "прочее";
        for (var i = 1; i < count; i++)
            category[i] = own[graph.Type[i]] ?? category[graph.Dominator[i]];

        var pages = options.Get("--touched") is { } file ? MemoryMarshal.Cast<byte, ulong>(File.ReadAllBytes(file)).ToArray().ToHashSet() : null;
        bool Touched(int i)
        {
            for (var page = graph.Address[i] & ~4095ul; page < graph.Address[i] + (ulong)graph.Size[i]; page += 4096)
            {
                if (pages!.Contains(page))
                    return true;
            }
            return false;
        }

        Console.WriteLine("\n## Категории\nкатегория\tобъектов\tМБ" + (pages is null ? "" : "\tне читано, МБ"));
        foreach (var group in Enumerable.Range(1, count - 1).GroupBy(i => category[i]).Select(g => (g.Key, Count: g.Count(), Bytes: g.Sum(i => (long)graph.Size[i]), Cold: pages is null ? 0 : g.Where(i => !Touched(i)).Sum(i => (long)graph.Size[i]))).OrderByDescending(g => g.Bytes))
            Console.WriteLine($"{group.Key}\t{group.Count}\t{Mb(group.Bytes)}" + (pages is null ? "" : $"\t{Mb(group.Cold)}"));

        // Удерживаемое считается только для внешнего объекта типа, вложенные такого же типа уже входят в него.
        var types = graph.TypeNames.Length;
        var shallow = new long[types];
        var number = new int[types];
        var retained = new long[types];
        var cold = new long[types];
        for (var i = 1; i < count; i++)
        {
            var type = graph.Type[i];
            shallow[type] += graph.Size[i];
            number[type]++;
            if (pages is not null && !Touched(i))
                cold[type] += graph.Size[i];
        }
        // Обход дерева доминаторов: число предков каждого типа на пути от корня.
        var children = Enumerable.Range(1, count - 1).ToLookup(i => graph.Dominator[i]);
        var depth = new int[types];
        var stack = new Stack<(int Id, bool Leave)>();
        stack.Push((0, false));
        while (stack.TryPop(out var item))
        {
            var type = graph.Type[item.Id];
            if (item.Leave)
            {
                depth[type]--;
                continue;
            }
            if (depth[type]++ == 0)
                retained[type] += graph.Retained[item.Id];
            stack.Push((item.Id, true));
            foreach (var child in children[item.Id])
                stack.Push((child, false));
        }

        Console.WriteLine("\n## Типы по собственному размеру\nтип\tобъектов\tМБ\tудерживают, МБ" + (pages is null ? "" : "\tне читано, МБ"));
        foreach (var type in Enumerable.Range(1, types - 1).OrderByDescending(t => shallow[t]).Take(top))
            Console.WriteLine($"{graph.TypeNames[type]}\t{number[type]}\t{Mb(shallow[type])}\t{Mb(retained[type])}" + (pages is null ? "" : $"\t{Mb(cold[type])}"));
        Console.WriteLine("\n## Типы по удерживаемому\nтип\tобъектов\tМБ\tудерживают, МБ");
        foreach (var type in Enumerable.Range(1, types - 1).OrderByDescending(t => retained[t]).Take(top))
            Console.WriteLine($"{graph.TypeNames[type]}\t{number[type]}\t{Mb(shallow[type])}\t{Mb(retained[type])}");

        Console.WriteLine("\n## Кто держит крупные типы\nтип\tвладелец по дереву доминаторов\tМБ");
        foreach (var type in Enumerable.Range(1, types - 1).OrderByDescending(t => shallow[t]).Take(top / 2))
        {
            foreach (var owner in Enumerable.Range(1, count - 1).Where(i => graph.Type[i] == type).GroupBy(i => Owner(i)).Select(g => (g.Key, Bytes: g.Sum(i => (long)graph.Size[i]))).OrderByDescending(g => g.Bytes).Take(3))
                Console.WriteLine($"{graph.TypeNames[type]}\t{owner.Key}\t{Mb(owner.Bytes)}");
        }
        string Owner(int i)
        {
            var names = new List<string>();
            for (var d = graph.Dominator[i]; names.Count < 3; d = graph.Dominator[d])
            {
                if (names.Count == 0 || names[^1] != graph.NameOf(d))
                    names.Add(graph.NameOf(d));
                if (d == 0)
                    break;
            }
            return string.Join(" < ", names);
        }

        Waste(graph, top);
        return 0;
    }

    /// <summary>Повторы строк и незаполненные массивы.</summary>
    private static void Waste(HeapGraph graph, int top)
    {
        var strings = new Dictionary<string, (int Count, int Size)>();
        long empty = 0, arrays = 0;
        var tables = new Dictionary<string, (int Count, long Bytes, long Empty)>();
        var sparse = new Dictionary<string, (int Count, long Bytes, long Empty)>();
        for (var i = 1; i < graph.Address.Length; i++)
        {
            var name = graph.NameOf(i);
            if (name == "System.String")
            {
                var text = graph.ObjectOf(i).AsString(4096) ?? "";
                strings[text] = (strings.GetValueOrDefault(text).Count + 1, graph.Size[i]);
            }
            else if ((name.StartsWith("System.Collections.Generic.Dictionary<", StringComparison.Ordinal) || name.StartsWith("System.Collections.Generic.HashSet<", StringComparison.Ordinal)) && !name.Contains(">+", StringComparison.Ordinal))
            {
                var table = graph.ObjectOf(i);
                var entries = table.ReadObjectField("_entries");
                if (entries.IsNull)
                    continue;
                var length = entries.AsArray().Length;
                var used = table.ReadField<int>("_count") - table.ReadField<int>("_freeCount");
                var bytes = (long)entries.Size;
                var old = tables.GetValueOrDefault(name);
                tables[name] = (old.Count + 1, old.Bytes + bytes, old.Empty + (long)(bytes * (1 - (double)used / length)));
            }
            else if (name.EndsWith("[]", StringComparison.Ordinal) && graph.Size[i] >= 64)
            {
                var array = graph.ObjectOf(i).AsArray();
                if (array.Rank != 1 || !array.Type.ComponentType!.IsObjectReference)
                    continue;
                var values = array.ReadValues<ulong>(0, array.Length);
                if (values is null)
                    continue;
                var holes = values.Count(v => v == 0) * 8L;
                arrays += graph.Size[i];
                empty += holes;
                var old = sparse.GetValueOrDefault(name);
                sparse[name] = (old.Count + 1, old.Bytes + graph.Size[i], old.Empty + holes);
            }
        }
        var extra = strings.Values.Sum(s => (long)(s.Count - 1) * s.Size);
        Console.WriteLine($"\n## Повторы и пустоты\nстрок {strings.Values.Sum(s => s.Count)}, {Mb(strings.Values.Sum(s => (long)s.Count * s.Size))} МБ, из них повторы {Mb(extra)} МБ");
        foreach (var (text, value) in strings.OrderByDescending(s => (long)(s.Value.Count - 1) * s.Value.Size).Take(10))
            Console.WriteLine($"  {Mb((long)(value.Count - 1) * value.Size)} МБ\t{value.Count} раз\t{(text.Length > 60 ? text[..60] + "…" : text).ReplaceLineEndings(" ")}");
        Console.WriteLine($"словари и множества: {tables.Values.Sum(t => t.Count)}, ячейки {Mb(tables.Values.Sum(t => t.Bytes))} МБ, из них пусто {Mb(tables.Values.Sum(t => t.Empty))} МБ");
        foreach (var (name, value) in tables.OrderByDescending(s => s.Value.Empty).Take(8))
            Console.WriteLine($"  {name}\t{value.Count}\t{Mb(value.Bytes)} МБ\tпусто {Mb(value.Empty)} МБ");
        Console.WriteLine($"массивы ссылок от 64 байт: {Mb(arrays)} МБ, пустых ячеек {Mb(empty)} МБ");
        foreach (var (name, value) in sparse.OrderByDescending(s => s.Value.Empty).Take(top / 2))
            Console.WriteLine($"  {name}\t{value.Count}\t{Mb(value.Bytes)} МБ\tпусто {Mb(value.Empty)} МБ");
    }

    public static string Mb(long bytes) => (bytes / 1048576.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
}

internal static class Categories
{
    /// <summary>Категория по имени типа или null, если тип общий и отвечает за него владелец.</summary>
    public static string? Of(string type)
    {
        const string root = "Microsoft.CodeAnalysis.";
        if (type.StartsWith("Microsoft.Cci.", StringComparison.Ordinal))
            return "метаданные и IL на выходе";
        if (!type.StartsWith(root, StringComparison.Ordinal))
            return type.StartsWith("System.Reflection.Metadata", StringComparison.Ordinal) ? "чтение и запись метаданных (SRM)" : null;
        if (type.EndsWith("[]", StringComparison.Ordinal))
            return null;
        var name = type[root.Length..];
        var simple = name.Split('<', '+')[0].Split('.')[^1];
        if (name.Contains("Syntax.InternalSyntax", StringComparison.Ordinal) || simple is "GreenNode")
            return "зелёные узлы";
        if (name.StartsWith("Text.", StringComparison.Ordinal))
            return "тексты файлов";
        if (name.StartsWith("PooledObjects", StringComparison.Ordinal) || name.StartsWith("Collections", StringComparison.Ordinal) || simple is "SmallDictionary" or "ConsList" or "Roslyn")
            return null;
        if (name.StartsWith("CSharp.Syntax.", StringComparison.Ordinal) || name.StartsWith("Syntax.", StringComparison.Ordinal))
            return "красные узлы";
        if (simple.EndsWith("Binder", StringComparison.Ordinal) || simple is "BinderFactory" or "BinderCacheKey" || simple.Contains("BinderFactory", StringComparison.Ordinal))
            return "биндеры";
        if (name.StartsWith("CSharp.Bound", StringComparison.Ordinal) || name.StartsWith("CSharp.Conversion", StringComparison.Ordinal))
            return "связанные деревья";
        if (name.StartsWith("CodeGen.", StringComparison.Ordinal) || name.StartsWith("Emit.", StringComparison.Ordinal) || name.StartsWith("CSharp.Emit.", StringComparison.Ordinal))
            return "тела методов и модуль на выходе";
        if (name.Contains("Symbols.Metadata.PE", StringComparison.Ordinal))
            return "символы из ссылок";
        if (name.Contains("Symbols.", StringComparison.Ordinal) || simple.EndsWith("Symbol", StringComparison.Ordinal))
            return simple.Contains("Synthesized", StringComparison.Ordinal) || simple.Contains("Substituted", StringComparison.Ordinal) || simple.Contains("Constructed", StringComparison.Ordinal)
                ? "символы подставленные и синтезированные" : "символы исходников";
        if (simple.Contains("Declaration", StringComparison.Ordinal))
            return "таблица объявлений";
        if (name.StartsWith("Diagnostics.", StringComparison.Ordinal) || simple.Contains("Analyzer", StringComparison.Ordinal) || simple.Contains("SemanticModel", StringComparison.Ordinal))
            return "анализаторы и семантические модели";
        if (simple.Contains("Diagnostic", StringComparison.Ordinal))
            return "диагностики";
        if (simple.EndsWith("SyntaxTree", StringComparison.Ordinal) || simple is "ParsedSyntaxTree")
            return "деревья: сами объекты";
        if (simple.Contains("Metadata", StringComparison.Ordinal) || simple is "PEModule" or "PEAssembly")
            return "метаданные ссылок";
        return "Roslyn, прочее";
    }
}
