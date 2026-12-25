using System.Diagnostics;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Runtime;

namespace Sfah.Reuse.Meter;

/// <summary>Метка в куче: по ней разбор снимка находит то, что держит один worktree.</summary>
internal sealed class HeapMark(string name, object target)
{
    public string Name = name;
    public object Target = target;
}

/// <summary>Считает по снимку кучи, какие байты достижимы только из второй компиляции.</summary>
internal static class Heap
{
    public static readonly List<HeapMark> Marks = [];

    public static void Dump(string path)
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        Console.WriteLine($"куча после сборки мусора: {GC.GetTotalMemory(false) / 1e6:F0} МБ");
        File.Delete(path);
        new DiagnosticsClient(Environment.ProcessId).WriteDump(DumpType.WithHeap, path, WriteDumpFlags.None);
    }

    /// <summary>Кто держит объект этого типа: путь от корня сборщика мусора.</summary>
    public static void Explain(string path, string typeName)
    {
        using var target = DataTarget.LoadDump(path);
        using var runtime = target.ClrVersions.Single().CreateRuntime();
        var parents = new Dictionary<ulong, ulong>();
        var queue = new Queue<ulong>();
        var kinds = new Dictionary<ulong, string>();
        foreach (var root in runtime.Heap.EnumerateRoots())
        {
            if (parents.TryAdd(root.Object.Address, 0))
            {
                kinds[root.Object.Address] = root.RootKind.ToString();
                queue.Enqueue(root.Object.Address);
            }
        }
        while (queue.TryDequeue(out var address))
        {
            var obj = runtime.Heap.GetObject(address);
            if (obj.Type?.Name == typeName)
            {
                for (; address != 0; address = parents[address])
                    Console.WriteLine($"  {runtime.Heap.GetObject(address).Type?.Name} {kinds.GetValueOrDefault(address)}");
                return;
            }
            foreach (var next in obj.EnumerateReferenceAddresses())
            {
                if (parents.TryAdd(next, address))
                    queue.Enqueue(next);
            }
        }
        Console.WriteLine("  никто");
    }

    private static readonly string[] Kinds =
        ["зелёный синтаксис", "красный синтаксис", "тексты", "объявления", "символы исходников", "обёртки символов", "атрибуты", "связывание", "символы метаданных", "диагностики", "прочее"];

    /// <summary>Вид объекта или -1: массивы, словари и строки относятся к тому, кто на них сослался.</summary>
    private static int Kind(string name)
    {
        const string Compiler = "Microsoft.CodeAnalysis.";
        if (!name.StartsWith(Compiler, StringComparison.Ordinal) || name.Contains('['))
            return -1;
        var tick = name.IndexOf('<');
        var plain = tick < 0 ? name : name[..tick];
        var type = plain[(plain.LastIndexOf('.') + 1)..];
        if (plain.Contains(".InternalSyntax.") || type is "GreenNode")
            return 0;
        if (plain.Contains(".Text."))
            return 2;
        if (type.Contains("Diagnostic"))
            return 9;
        if (type.Contains("Attribute"))
            return 6;
        if (type.EndsWith("Declaration", StringComparison.Ordinal) || type.StartsWith("DeclarationTable", StringComparison.Ordinal) || type.StartsWith("SyntaxAndDeclaration", StringComparison.Ordinal))
            return 3;
        if (plain.Contains(".Symbols.Retargeting."))
            return 5;
        if (plain.Contains(".Metadata.PE."))
            return 8;
        if (type.StartsWith("Bound", StringComparison.Ordinal) || type.Contains("Binder") || type.Contains("CheckTrace"))
            return 7;
        if (plain.Contains(".Symbols.") || type.EndsWith("Symbol", StringComparison.Ordinal))
            return 4;
        if (plain.Contains(".CSharp.Syntax.") || type.Contains("SyntaxTree") || type.StartsWith("SyntaxNode", StringComparison.Ordinal) || type.StartsWith("SyntaxList", StringComparison.Ordinal))
            return 1;
        return 10;
    }

    /// <param name="types">Сколько самых тяжёлых типов показать в своей части.</param>
    public static void Analyze(string path, string? json, int types)
    {
        var clock = Stopwatch.StartNew();
        using var target = DataTarget.LoadDump(path, new CacheOptions { UseOSMemoryFeatures = true, MaxDumpCacheSize = 4L << 30 });
        using var runtime = target.ClrVersions.Single().CreateRuntime();
        var heap = runtime.Heap;

        var addresses = new List<ulong>(1 << 22);
        var sizes = new List<uint>(1 << 22);
        var kinds = new List<sbyte>(1 << 22);
        var byTable = new Dictionary<ulong, sbyte>();
        var tables = new List<ulong>(1 << 22);
        var names = new Dictionary<ulong, string>();
        var marks = new List<(string Name, ulong Target)>();
        foreach (var obj in heap.EnumerateObjects())
        {
            if (obj.Type is not { } type || type.IsFree)
                continue;
            if (!byTable.TryGetValue(type.MethodTable, out var kind))
                byTable[type.MethodTable] = kind = (sbyte)Kind(type.Name ?? "");
            if (types > 0)
            {
                names.TryAdd(type.MethodTable, type.Name ?? "?");
                tables.Add(type.MethodTable);
            }
            addresses.Add(obj.Address);
            sizes.Add((uint)obj.Size);
            kinds.Add(kind);
            if (type.Name == typeof(HeapMark).FullName)
                marks.Add((obj.ReadStringField("Name")!, obj.ReadObjectField("Target").Address));
        }
        var sorted = addresses.ToArray();
        var order = Enumerable.Range(0, sorted.Length).ToArray();
        Array.Sort(sorted, order);

        var baseline = marks.Single(m => m.Name == "base");
        var fromBase = new byte[sorted.Length];
        var known = Walk(baseline.Target, fromBase, 1, stopAt: null);
        Print("base", known, null, 0);
        var rows = new List<string> { Row("base", known, null, 0) };
        foreach (var (name, start) in marks.Where(m => m.Name != "base").OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            var shared = 0L;
            var own = Walk(start, new byte[sorted.Length], 1, stopAt: fromBase);
            var all = Walk(start, new byte[sorted.Length], 1, stopAt: null);
            shared = all.Sum() - own.Sum();
            Print(name, own, all, shared);
            PrintTypes(start);
            rows.Add(Row(name, own, all, shared));
        }
        if (json is not null)
            File.AppendAllLines(json, rows);
        Console.WriteLine($"разбор снимка: {clock.Elapsed.TotalSeconds:F0} с, объектов {sorted.Length:N0}");

        // Обход в ширину. Объекты базы второй раз не считаются и дальше не раскрываются: всё за ними тоже принадлежит базе.
        long[] Walk(ulong start, byte[] seen, byte mark, byte[]? stopAt)
        {
            var bytes = new long[Kinds.Length];
            var queue = new Queue<(int Index, sbyte Parent)>();
            Visit(start, 10);
            while (queue.TryDequeue(out var item))
            {
                var kind = kinds[order[item.Index]];
                if (kind < 0)
                    kind = item.Parent;
                bytes[kind] += sizes[order[item.Index]];
                foreach (var next in heap.GetObject(sorted[item.Index]).EnumerateReferenceAddresses(carefully: false, considerDependantHandles: false))
                    Visit(next, kind);
            }
            return bytes;

            void Visit(ulong address, sbyte parent)
            {
                var index = Array.BinarySearch(sorted, address);
                if (index < 0 || seen[index] != 0)
                    return;
                if (stopAt is not null && stopAt[index] != 0)
                    return;
                seen[index] = mark;
                queue.Enqueue((index, parent));
            }
        }

        void PrintTypes(ulong start)
        {
            if (types == 0)
                return;
            var seen = new byte[sorted.Length];
            Walk(start, seen, 1, stopAt: fromBase);
            foreach (var group in Enumerable.Range(0, seen.Length).Where(i => seen[i] != 0).GroupBy(i => tables[order[i]])
                .Select(g => (Name: names[g.Key], Count: g.Count(), Bytes: g.Sum(i => (long)sizes[order[i]]))).OrderByDescending(g => g.Bytes).Take(types))
                Console.WriteLine($"    {group.Bytes,10:N0} {group.Count,7:N0} {group.Name}");
        }

        static void Print(string name, long[] own, long[]? all, long shared)
        {
            Console.WriteLine();
            Console.WriteLine(all is null
                ? $"{name}: {own.Sum() / 1e6:F1} МБ"
                : $"{name}: своих {own.Sum() / 1e6:F2} МБ, взято у базы {shared / 1e6:F1} МБ, доля базы {100.0 * shared / all.Sum():F2}%");
            for (var i = 0; i < own.Length; i++)
            {
                if (own[i] > 0)
                    Console.WriteLine($"  {Kinds[i],-20} {own[i] / 1e6,9:F2} МБ" + (all is null ? "" : $" из {all[i] / 1e6,9:F2}"));
            }
        }

        static string Row(string name, long[] own, long[]? all, long shared) =>
            string.Join('\t', [name, own.Sum().ToString(), (all?.Sum() ?? 0).ToString(), shared.ToString(), .. own.Select(b => b.ToString())]);
    }
}
