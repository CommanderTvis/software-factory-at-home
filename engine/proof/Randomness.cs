/// <summary>
/// Случайна ли сама стоковая сборка: несколько сборок с нуля одного и того же коммита по одному пути, попеременно с общим сервером
/// компилятора и с новым процессом на каждую компиляцию. Файл, который вышел разным, записывается вместе с тем, совпала ли у сборок
/// его постоянная часть: только такой файл сравнения с движком смотрят свободнее.
/// </summary>
internal static class Randomness
{
    private static readonly string s_table = Host.At("engine/data/stock.tsv");

    public static void Run(IReadOnlyList<Source> sources, int runs)
    {
        var rows = new List<object[]>();
        foreach (var source in sources)
        {
            source.Fetch();
            var root = source.Folder;
            var seen = new List<Dictionary<string, (string Hash, string Text)>>();
            var assemblies = new Dictionary<string, string[]?>(StringComparer.Ordinal);
            for (var run = 0; run < runs; run++)
            {
                Repositories.Clean(root);
                var answer = run % 2 == 0 ? Reference.Stock(source.Target) : Reference.FreshStock(source.Target);
                if (answer.Code != 0)
                    throw new Refusal($"{source.Name}: стоковая сборка {run + 1} не прошла\n{Shell.Tail(answer.Text)}");
                var raw = Trees.Read(root);
                foreach (var (rel, hash) in raw)
                    if (rel.EndsWith(".dll", StringComparison.Ordinal) && !assemblies.ContainsKey(hash))
                        assemblies[hash] = new FileInfo(Path.Combine(root, rel)).Length < 1 << 26 ? Trees.AssemblyLines(Path.Combine(root, rel)) : null;
                // Хеш файла и исходный текст, чтобы после выявления непостоянных применить свободное сравнение.
                seen.Add(raw.ToDictionary(pair => pair.Key, pair => (pair.Value, Trees.Text(Path.Combine(root, pair.Key)) ?? ""), StringComparer.Ordinal));
                Console.WriteLine($"{source.Name}: сборка {run + 1} из {runs}, файлов {seen[^1].Count}");
            }
            Repositories.Clean(root);
            // Имена со случайной частью сводятся к одному, иначе такой файл выглядел бы пропавшим и новым.
            var byName = seen.Select(files => files.GroupBy(pair => Trees.MaskedName(pair.Key)).ToDictionary(g => g.Key, g => g.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(), StringComparer.Ordinal)).ToArray();
            var names = byName.SelectMany(files => files.Keys).Distinct().Order(StringComparer.Ordinal).ToArray();
            var varying = names.Where(name => byName.Select(files => files.TryGetValue(name, out var v) ? string.Join('\n', v.Select(x => x.Value.Hash)) : "missing").Distinct().Count() > 1).ToArray();
            var unstable = varying.ToHashSet(StringComparer.Ordinal);
            var variance = new Trees.StockVariance();
            foreach (var name in varying)
            {
                if (name.EndsWith(".dll", StringComparison.Ordinal))
                {
                    var hashes = byName.Select(files => files.TryGetValue(name, out var v) && v.Length == 1 ? v[0].Value.Hash : null).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
                    if (hashes.Length >= 2)
                        for (var k = 1; k < hashes.Length; k++)
                            variance.RecordDllPair(name, assemblies.GetValueOrDefault(hashes[0]), assemblies.GetValueOrDefault(hashes[k]));
                    else
                        variance.Files.Add(name);
                }
                else
                {
                    variance.Files.Add(name);
                }
            }
            foreach (var line in variance.FormatSummary(source.Name))
                Console.WriteLine(line);
            foreach (var name in varying)
            {
                var versions = byName.Select(files => files.TryGetValue(name, out var v) ? string.Join('\n', v.Select(x => x.Value.Hash)) : "missing").Distinct().Count();
                int loose;
                string kind;
                if (name.EndsWith(".dll", StringComparison.Ordinal))
                {
                    kind = variance.DllKind(name);
                    var groups = new List<string[]?>();
                    foreach (var files in byName)
                    {
                        var lines = files.TryGetValue(name, out var v) && v.Length == 1 ? assemblies.GetValueOrDefault(v[0].Value.Hash) : null;
                        if (!groups.Any(g => g is not null && lines is not null ? variance.CompareDll(name, g, lines).Count == 0 : g is null && lines is null))
                            groups.Add(lines);
                    }
                    loose = groups.Count;
                }
                else
                {
                    kind = Trees.LooseKind(name);
                    loose = byName.Select(files => files.TryGetValue(name, out var v) ? string.Join('\n', v.Select(x => Trees.Loose(x.Key, _ => x.Value.Text, unstable)).Order(StringComparer.Ordinal)) : "missing").Distinct().Count();
                }
                rows.Add([source.Name, source.Commit, runs, names.Length, name, versions, kind, loose]);
            }
            if (varying.Length == 0)
                rows.Add([source.Name, source.Commit, runs, names.Length, "-", 1, "-", 1]);
            Console.WriteLine($"{source.Name}: из {names.Length} файлов от сборки к сборке меняются {varying.Length}{(varying.Length > 0 ? ": " + string.Join(", ", varying.Take(20)) : "")}");
        }
        Table.Write(s_table, ["name", "commit", "runs", "outputs", "file", "versions", "compared_by", "loose_versions"], rows);
        Provenance.Write([s_table], $"mise run engine:proof -- stock --runs {runs} {string.Join(' ', sources.Select(s => s.Name))}", sources.Select(s => (s.Name, $"{s.Repository}@{s.Commit}")), [], ["engine/proof"]);
    }
}
