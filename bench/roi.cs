#!/usr/bin/env dotnet
// Строит docs/ROI.md из bench/roi.template.md и bench/results. Числа в шаблоне не пишутся: их подставляют выражения {{...}}, список в lib/Roi.cs.
//
//   mise run bench:roi                 переписать документ по записанным данным, без замеров
//   mise run bench:roi -- --check      отказ, если документ не совпадает с данными
//   mise run bench:roi -- --measure [--repos eshop,quartz] [--max-n 30]
//       собрать sfah, домерить недостающее (Linux, root, несколько часов) и переписать документ.
//       Измеренное второй раз не запускается, поэтому прерванный замер продолжается той же командой.
//   --version версия                   строить по этой версии sfah, а не по последней измеренной
#:property PublishAot=false
#:include ../scripts/lib/Provenance.cs
#:include lib/Results.cs
#:include lib/Toml.cs
#:include lib/Shell.cs
#:include lib/Repo.cs
#:include lib/Session.cs
#:include lib/Roi.cs
#:include lib/Capacity.cs

using System.Diagnostics;
using System.Text.RegularExpressions;

return Provenance.Run(() =>
{
    var given = new Dictionary<string, string>();
    for (var i = 0; i < args.Length; i++)
        given[args[i]] = args[i] is "--check" or "--measure" ? "" : args[i] is "--repos" or "--max-n" or "--version" && i + 1 < args.Length ? args[++i]
            : throw new Refusal($"не понят параметр {args[i]}, есть --check, --measure, --repos, --max-n, --version");
    if (given.ContainsKey("--measure"))
        Measure(given.GetValueOrDefault("--repos", "eshop,quartz").Split(','), int.Parse(given.GetValueOrDefault("--max-n", "30")));

    var rows = Results.Load(Results.Proven());
    var last = rows.Where(row => row.Version != "" && given.GetValueOrDefault("--version", row.Version) == row.Version).MaxBy(row => row["time"], StringComparer.Ordinal)
        ?? throw new Refusal("нет замеров sfah с паспортом");
    var data = new Data(rows, last.Machine, last.Version);
    var template = File.ReadAllText(Path.Combine(Provenance.Root, "bench/roi.template.md"));
    var text = Regex.Replace(template, @"\{\{(.+?)\}\}", match => Values.Get(data, match.Groups[1].Value.Split(' ')));
    var path = Path.Combine(Provenance.Root, "docs/ROI.md");
    if (given.ContainsKey("--check"))
    {
        var (now, then) = (text.Split('\n'), File.ReadAllText(path).Split('\n'));
        var line = Enumerable.Range(0, Math.Max(now.Length, then.Length)).FirstOrDefault(i => now.ElementAtOrDefault(i) != then.ElementAtOrDefault(i), -1);
        if (line >= 0)
            throw new Refusal($"docs/ROI.md:{line + 1} не совпадает с данными, обновите: mise run bench:roi\nв документе: {then.ElementAtOrDefault(line)}\nпо данным:   {now.ElementAtOrDefault(line)}");
    }
    else
        File.WriteAllText(path, text);
    Console.WriteLine($"docs/ROI.md: sfah {data.Version}, {data.Machine}{(given.ContainsKey("--check") ? ", совпадает с данными" : "")}");
});

static void Measure(string[] repos, int maxN)
{
    Run("mise", "run", "build");
    var (version, machine) = (Journal.SfahVersion(), Journal.Machine());
    // Сток с большим N сам остановится у предела времени или памяти.
    (Variant Variant, int[] Counts)[] series =
    [
        (Variant.Check, [1, 2, 4, 8, 16, 30]), (Variant.Build, [1, 2, 4, 8]), (Variant.Project, [1, 2, 4, 8]),
        (Variant.Stock, [1, 2, 4, 8, 16]), (Variant.Bare, [1, 2, 4]), (Variant.StockProject, [1, 2, 4, 8]),
    ];
    foreach (var repo in repos)
        foreach (var (variant, counts) in series)
        {
            var data = new Data(Results.Load(Results.Proven()), machine, version);
            var left = counts.TakeWhile(n => data.Bad(repo, variant, n) is null)
                .Where(n => n <= maxN && !data.Find(repo, variant, n, "leaf-red").Any(row => row.Ok)).ToArray();
            if (left.Length > 0)
                Run(Path.Combine(Provenance.Root, "bench/tool.sh"), "bench", "--repos", repo, "--compiler", variant.Compiler, "--variants", variant.Name,
                    "--n", string.Join(',', left), "--out", OwnFile(variant.Compiler == "sfah" ? $"sfah-{version}" : "stock-control", machine));
        }
}

// Файл этой машины. Чужие результаты не дополняются: номер в имени отличает машины.
static string OwnFile(string name, string machine)
{
    for (var number = 1; ; number++)
    {
        var path = $"bench/results/{name}{(number == 1 ? "" : $"-{number}")}.tsv";
        var full = Path.Combine(Provenance.Root, path);
        if (!File.Exists(full) || File.ReadAllText(full).StartsWith($"# {machine},", StringComparison.Ordinal))
            return path;
    }
}

static void Run(string program, params string[] arguments)
{
    using var process = Process.Start(new ProcessStartInfo(program, arguments) { WorkingDirectory = Provenance.Root })!;
    process.WaitForExit();
    if (process.ExitCode != 0)
        throw new Refusal($"{Path.GetFileName(program)} {string.Join(' ', arguments)}: код {process.ExitCode}");
}
