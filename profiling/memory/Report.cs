// Строит docs/memory-profile.md и docs/memory-profile.svg по данным profiling/results/memory и сверяет готовые с ними.
// Текст лежит в document.md рядом, числа в нём — подстановки {{ключ}}. Ни одного результата замера в тексте самом нет:
// правка числа в документе, в графике или в данных роняет check.
using System.Globalization;
using System.Text.RegularExpressions;
using MemProfile;

internal static class Report
{
    private static string Results => Path.Combine(Provenance.Root, "profiling/results/memory");

    private static string Document => Path.Combine(Provenance.Root, "docs/memory-profile.md");

    private static string Drawing => Path.ChangeExtension(Document, ".svg");

    private static readonly string[] s_profiled = ["roslyn-stock", "roslyn-patched", "mudblazor-stock", "mudblazor-patched"];

    /// <summary>Файлы каждого шага. На все файлы шага один паспорт, рядом с первым из них.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Files = new Dictionary<string, string[]>
    {
        ["profile"] =
        [
            .. s_profiled.SelectMany(name => new[] { $"{name}-timeline.tsv", $"{name}-timeline.steps.tsv", $"{name}-live.tsv", $"{name}-heap-methods.txt" }),
            "roslyn-stock-repeat-timeline.tsv", "roslyn-stock-repeat-timeline.steps.tsv", "roslyn-stock-heap-end.txt", "orchard-stock-end-live.tsv", "roslyn-stock-allocations.txt",
        ],
        ["measure"] = ["peak.tsv", "orchard-stock-idle.txt"],
        ["variants"] = ["roslyn-gc-stock.tsv", "roslyn-patches.tsv", "mudblazor-patches.tsv", "mudblazor-interleaved.tsv", "orchard-interleaved.tsv"],
    };

    public static void Write()
    {
        var (text, svg) = Build();
        File.WriteAllText(Document, text);
        File.WriteAllText(Drawing, svg);
    }

    public static void Check()
    {
        var (text, svg) = Build();
        foreach (var (file, expected) in new[] { (Document, text), (Drawing, svg) })
        {
            if (!File.Exists(file))
                throw new Refusal($"нет {Path.GetFileName(file)}: mise run profile:memory -- chart");
            var (written, built) = (File.ReadAllText(file).Split('\n'), expected.Split('\n'));
            if (written.SequenceEqual(built))
                continue;
            var line = Enumerable.Range(0, Math.Max(written.Length, built.Length)).First(i => i >= written.Length || i >= built.Length || written[i] != built[i]);
            throw new Refusal($"{Path.GetFileName(file)} не совпадает с данными, первая разница в строке {line + 1}:\n  в файле:  {written.ElementAtOrDefault(line)}\n  по данным: {built.ElementAtOrDefault(line)}\n"
                + "Построить заново: mise run profile:memory -- chart");
        }
        Console.WriteLine($"{Path.GetFileName(Document)} и {Path.GetFileName(Drawing)} совпадают с данными");
    }

    private static (string Text, string Svg) Build()
    {
        var passports = Files.ToDictionary(step => step.Key, step => Provenance.Load([.. step.Value.Select(file => Path.Combine(Results, file))]));
        var data = new Data(Results, passports);
        var template = File.ReadAllText(Path.Combine(Provenance.Root, "profiling/memory/document.md")).ReplaceLineEndings("\n");
        var text = Regex.Replace(template, @"\{\{([^{}]+)\}\}", match => data.Value(match.Groups[1].Value));
        var svg = Chart.Draw(
        [
            "Stock compiler: Microsoft.CodeAnalysis.CSharp", Path.Combine(Results, "roslyn-stock-timeline.tsv"), Path.Combine(Results, "roslyn-stock-live.tsv"),
            "With patches 01–06", Path.Combine(Results, "roslyn-patched-timeline.tsv"), Path.Combine(Results, "roslyn-patched-live.tsv"),
        ]);
        return (text, svg);
    }

    /// <summary>Значения подстановок.</summary>
    private sealed class Data(string results, IReadOnlyDictionary<string, System.Text.Json.Nodes.JsonObject> passports)
    {
        private const double Mb = 1 << 20, Gb = 1 << 30;

        private static readonly CultureInfo s_invariant = CultureInfo.InvariantCulture;

        private string[] Lines(string file) => File.ReadAllLines(Path.Combine(results, file));

        private string[] Row(string file, string name) =>
            Lines(file).Select(line => line.Split('\t')).FirstOrDefault(row => row[0] == name) ?? throw new Refusal($"{file}: нет строки {name}");

        private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);

        private static string Whole(double value) => Math.Round(value, MidpointRounding.AwayFromZero).ToString("F0", s_invariant);

        private static string Tenth(double value) => value.ToString("F1", s_invariant);

        // Таблицы пиков: вариант, запусков, затем тройки «медиана, мин, макс» для пика cgroup, пика anon, времени и CPU.
        private double Peak(string file, string name) => Number(Row(file + ".tsv", name)[2]);

        private double Time(string file, string name) => Number(Row(file + ".tsv", name)[8]);

        private double Cpu(string file, string name) => Number(Row(file + ".tsv", name)[11]);

        private string Range(string file, string name) => Row(file + ".tsv", name) is var row ? $"{row[3]}–{row[4]}" : "";

        /// <summary>Значения всех запусков варианта, который чередовался с другими по одному запуску.</summary>
        private double[] Alternated(string file, string name, int column) =>
            [.. Lines(file + ".tsv").Select(line => line.Split('\t')).Where(row => row[0] == name).Select(row => Number(row[column]))];

        private static double Median(double[] values)
        {
            double[] sorted = [.. values.Order()];
            return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
        }

        // Живое на границах фаз: фаза, мс, живое, ..., занято GC [8], RssAnon [9], RssFile [10], RssShmem [11], выделено всего [12].
        private double Live(string file, string phase, int column) => Number(Row(file + "-live.tsv", phase)[column]);

        /// <summary>Сколько секунд шла фаза по шкале времени: от её первого отсчёта до первого отсчёта следующей, все отрезки вместе.</summary>
        private double Phase(string name, string phase)
        {
            var samples = Lines(name + "-timeline.tsv").Skip(1).Select(line => line.Split('\t')).Select(row => (Time: Number(row[0]), Phase: row[1])).ToArray();
            double total = 0;
            for (var i = 0; i + 1 < samples.Length; i++)
            {
                if (samples[i].Phase == phase)
                    total += samples[i + 1].Time - samples[i].Time;
            }
            return total / 1000;
        }

        /// <summary>Время каждой из компиляций подряд в одном процессе: от начала разбора до начала следующего.</summary>
        private double[] Repeats()
        {
            var samples = Lines("roslyn-stock-repeat-timeline.tsv").Skip(1).Select(line => line.Split('\t')).Select(row => (Time: Number(row[0]), Phase: row[1])).ToArray();
            var starts = samples.Where((sample, i) => sample.Phase == "parse" && (i == 0 || samples[i - 1].Phase != "parse")).Select(sample => sample.Time).Append(samples[^1].Time).ToArray();
            return [.. starts.Zip(starts.Skip(1), (from, to) => (to - from) / 1000)];
        }

        // Отчёт о куче: раздел «Категории» с колонками «категория, объектов, МБ, не читано».
        private Dictionary<string, (double Size, double Untouched)> Categories(string name) =>
            Lines(name + "-heap-methods.txt").SkipWhile(line => line != "## Категории").Skip(2).TakeWhile(line => line.Length > 0)
                .Select(line => line.Split('\t')).ToDictionary(row => row[0], row => (Number(row[2]), Number(row[3])));

        private double Heap(string name, params string[] categories) =>
            Categories(name) is var all ? categories.Sum(category => all.TryGetValue(category, out var found) ? found.Size : throw new Refusal($"{name}: нет категории {category}")) : 0;

        private double Found(string file, string pattern) =>
            Lines(file).Select(line => Regex.Match(line, pattern)).FirstOrDefault(match => match.Success) is { } match
                ? Number(match.Groups[1].Value) : throw new Refusal($"{file}: не найдено {pattern}");

        private double Idle(int line) => Found("orchard-stock-idle.txt", line == 0 ? @"^сразу:.*?(\d+) kB" : @"^через.*?(\d+) kB") / 1024;

        private System.Text.Json.Nodes.JsonNode Session(string step) => passports[step]["sessions"]!.AsArray()[^1]!;

        /// <summary>Строк, которые патч добавляет и убирает.</summary>
        private static int Changed(string patch) =>
            File.ReadLines(Directory.GetFiles(Path.Combine(Provenance.Root, "profiling/patches"), patch + "-*.patch").Single())
                .Count(line => (line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal)) || (line.StartsWith('-') && !line.StartsWith("--", StringComparison.Ordinal)));

        /// <summary>
        /// Ключ подстановки. <c>peak|range|time:таблица:вариант</c> берутся из таблиц пиков прямо, остальное — по имени.
        /// </summary>
        public string Value(string key) => key.Split(':') switch
        {
            ["peak", var file, var name] => Whole(Peak(file, name)),
            ["range", var file, var name] => Range(file, name),
            ["time", var file, var name] => Tenth(Time(file, name)),
            ["seconds", var file, var name] => Whole(Time(file, name)),
            ["heap", var name, var category] => Whole(Heap(name, category)),
            _ => Named(key),
        };

        private const string Stock = "roslyn-stock", Patched = "roslyn-patched", Analyzed = "mudblazor-stock";

        private static string Percent(double from, double to) => Whole(Math.Abs(to / from - 1) * 100);

        private static string Change(double from, double to) => (Math.Round((to / from - 1) * 100, MidpointRounding.AwayFromZero)).ToString("+0;−0;0", s_invariant) + " %";

        private string Named(string key)
        {
            var machine = Session("measure")["machine"]!;
            const string small = ", малое поколение 0";
            return key switch
            {
                "sdk" => (string)Session("measure")["sdk"]!,
                "cores" => $"{machine["cores"]}",
                "memory" => Whole(Number(machine["memory_gb"]!.ToString())),
                "cpu" => (string)machine["cpu"]!,
                "system" => (string)machine["system"]!,
                "date" => ((string)Session("measure")["date"]!)[..10],
                "runs" => (string)Session("measure")["runs"]!,
                "orchard-projects" => (string)Session("measure")["orchard_projects"]!,

                // Изменение пика при правках.
                "removed-settings" => Whole(Peak("peak", "roslyn stock") - Peak("peak", "roslyn patched" + small)),
                "removed-first" => Whole(Peak("roslyn-gc-stock", "server") - Peak("roslyn-patches", "p1")),
                "removed-first-percent" => Percent(Peak("roslyn-gc-stock", "server"), Peak("roslyn-patches", "p1")),
                "removed-patches" => Whole(Peak("peak", "roslyn stock") - Peak("peak", "roslyn patched")),
                "removed-small" => Whole(Peak("peak", "roslyn patched") - Peak("peak", "roslyn patched" + small)),
                "time-change" => Change(Time("peak", "roslyn stock"), Time("peak", "roslyn patched" + small)),
                "cpu-02" => Percent(Cpu("roslyn-patches", "p1"), Cpu("roslyn-patches", "p12-5")),
                "lines-01" => $"{Changed("01")}",

                "parse" => Tenth(Phase(Stock, "parse")),
                "generators" => Tenth(Phase(Stock, "generators")),
                "declarations" => Tenth(Phase(Stock, "declarations")),
                "bodies-patched" => Whole(Phase(Patched, "methods")),
                "bodies-stock" => Whole(Phase(Stock, "methods")),

                // Куча к концу тел методов.
                "live" => Whole(Live(Stock, "methods", 2) / Mb),
                "occupied" => Whole(Live(Stock, "methods", 8) / Mb),
                "provider" => Whole(Found(Stock + "-heap-methods.txt", @"^Microsoft\.CodeAnalysis\.Diagnostics\.CachingSemanticModelProvider\+PerCompilationProvider\t\d+\t[\d.]+\t([\d.]+)")),
                "dumped" => Whole(Found(Stock + "-heap-methods.txt", @"живых объектов \d+, ([\d.]+) МБ")),
                "untouched" => Whole(Categories(Stock).Values.Sum(category => category.Untouched)),
                "outside" => Whole((Live(Stock, "methods", 9) - Live(Stock, "methods", 8)) / Mb),
                "jit" => Whole(Live(Stock, "methods", 11) / Mb),
                "mapped" => Whole(Live(Stock, "methods", 10) / Mb),
                "duplicates" => Whole(Found(Stock + "-heap-methods.txt", @"из них повторы ([\d.]+) МБ")),
                "empty-tables" => Whole(Found(Stock + "-heap-methods.txt", @"^словари и множества:.*из них пусто ([\d.]+) МБ")),
                "allocated" => Tenth(Found("roslyn-stock-allocations.txt", @"выделено ([\d.]+) МБ") / 1024),
                "survived-percent" => Whole(100 * Found("roslyn-stock-allocations.txt", @"дожило ([\d.]+) МБ") / Found("roslyn-stock-allocations.txt", @"выделено ([\d.]+) МБ")),
                "razor-live" => Whole(Live(Analyzed, "methods", 2) / Mb),
                "razor-allocated" => Tenth(Live(Analyzed, "после компиляции", 12) / Gb),
                "razor-analyzers" => Tenth((Live(Analyzed, "docs+usings", 12) - Live(Analyzed, "methods", 12)) / Gb),

                // MudBlazor и OrchardCore.
                "razor-small" => Whole(Peak("peak", "mudblazor patched") - Peak("peak", "mudblazor patched" + small)),
                "razor-small-slower" => Percent(Time("peak", "mudblazor patched"), Time("peak", "mudblazor patched" + small)),
                "razor-small-slower-stock" => Percent(Time("peak", "mudblazor stock"), Time("peak", "mudblazor stock" + small)),
                "razor-alternated-stock" => Whole(Median(Alternated("mudblazor-interleaved", "stock", 2))),
                "razor-alternated-patched" => Whole(Median(Alternated("mudblazor-interleaved", "patched", 2))),
                "razor-alternated-stock-range" => Spread(Alternated("mudblazor-interleaved", "stock", 2)),
                "razor-alternated-patched-range" => Spread(Alternated("mudblazor-interleaved", "patched", 2)),
                "razor-alternated-runs" => $"{Alternated("mudblazor-interleaved", "stock", 2).Length}",
                "orchard-alternated-stock" => Whole(Median(Alternated("orchard-interleaved", "stock", 2))),
                "orchard-alternated-patched" => Whole(Median(Alternated("orchard-interleaved", "patched", 2))),
                "orchard-alternated-stock-range" => Spread(Alternated("orchard-interleaved", "stock", 2)),
                "orchard-alternated-patched-range" => Spread(Alternated("orchard-interleaved", "patched", 2)),
                "orchard-alternated-runs" => $"{Alternated("orchard-interleaved", "stock", 2).Length}",

                // Настройки.
                "cpu1-lower" => Percent(Peak("roslyn-gc-stock", "server"), Peak("roslyn-patches", "stock-cpu1")),
                "cpu1-slower" => Percent(Time("roslyn-gc-stock", "server"), Time("roslyn-patches", "stock-cpu1")),

                // Что остаётся после работы.
                "after" => Whole(Live(Stock, "после компиляции", 2) / Mb),
                "after-orchard" => Whole(Number(Row("orchard-stock-end-live.tsv", "после компиляции")[2]) / Mb),
                "held" => Whole(Number(Row("orchard-stock-end-live.tsv", "после компиляции")[9]) / Mb),
                "held-aggressive" => Whole(Number(Row("orchard-stock-end-live.tsv", "после Aggressive")[9]) / Mb),
                "held-trimmed" => Whole(Number(Row("orchard-stock-end-live.tsv", "после malloc_trim")[9]) / Mb),
                "idle-before" => Whole(Idle(0)),
                "idle-after" => Whole(Idle(1)),
                "repeats" => string.Join(", ", Repeats().Select(Whole)),
                "keep-trees" => Whole(Heap(Patched, "зелёные узлы", "тексты файлов")),
                "keep-il" => Whole(Heap(Patched, "тела методов и модуль на выходе", "диагностики")),
                "keep-symbols" => Whole(Heap(Patched, "символы исходников", "символы из ссылок")),
                "keep-symbols-stock" => Whole(Heap(Stock, "символы исходников", "символы из ссылок")),
                _ => throw new Refusal($"profiling/memory/document.md: неизвестная подстановка {{{{{key}}}}}"),
            };
        }

        private static string Spread(double[] values) => $"{Whole(values.Min())}–{Whole(values.Max())}";
    }
}
