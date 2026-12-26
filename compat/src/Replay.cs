/// <summary>
/// Повторяет одно сохранённое расхождение на каждом варианте, каждый раз в новом процессе, и считает разные результаты.
/// Если тот же набор результатов даёт и стоковый csc, дело не в патчах, а в его собственной нестабильности.
/// </summary>
internal static class Replay
{
    public static void Run(string kept)
    {
        var sdk = Path.GetFileName(kept.TrimEnd('/')).Split('-')[0];
        var command = new CscCommand("", "", File.ReadAllText(Path.Combine(kept, "cwd")), []);
        var output = Path.Combine(Directory.CreateDirectory(Work.At("run", "replay")).FullName, "out");

        // Испорченные файлы в проекте уже удалены, вместо них берутся сохранённые копии. Путь попадает в PDB, но он у всех вариантов один.
        var copies = Directory.GetFiles(kept, "*.cs").ToDictionary(f => Path.GetFileName(f)!);
        var args = File.ReadAllLines(Path.Combine(kept, "args.rsp"))
            .Select(a => copies.TryGetValue(Path.GetFileName(a.Trim('"')), out var copy) ? $"\"{copy}\"" : a)
            .Select(a => a.Replace(File.ReadAllText(Path.Combine(kept, "output")), output)).ToArray();

        Result? first = null;
        foreach (var variant in new[] { "stock", "clean", "patched", "traced" })
        {
            using var compiler = new Compiler(sdk, variant, server: false);
            var results = Enumerable.Range(0, 10).Select(_ => compiler.Run(command, args, output)).ToList();
            first ??= results[0];
            Console.WriteLine($"{variant}: отличия от первого результата stock");
            foreach (var group in results.GroupBy(r => string.Join(", ", first.Differences(r))))
                Console.WriteLine($"  ×{group.Count()} {(group.Key.Length == 0 ? "нет" : group.Key)}");
        }
    }
}
