using System.Xml.Linq;

/// <summary>
/// Собственные тесты Roslyn на исходниках без патчей и с патчами. Важна только разница между прогонами.
/// Тесты собраны в Debug, поэтому работают и внутренние Debug.Assert компилятора.
/// </summary>
internal static class Suites
{
    public const string Header = "sdk\tsuite\ttests\tpassed\tfailed\tskipped\tchanged\tok";

    private static readonly string[] Names = ["Syntax", "Symbol", "Semantic", "Emit", "Emit2", "Emit3", "CSharp15", "IOperation", "CommandLine", "EndToEnd", "Core"];

    public static void Run(string sdk, string commit, string reports, StreamWriter rows)
    {
        var tree = Work.At("src", sdk);
        foreach (var variant in new[] { "stock", "patched" })
        {
            var waiting = Names.Where(suite => !File.Exists(Report(variant, suite))).ToList();
            if (waiting.Count == 0)
                continue;
            Build(tree, sdk, commit, patched: variant == "patched");
            foreach (var suite in waiting)
            {
                var (name, report) = (Assembly(suite), Report(variant, suite));
                // Код возврата не важен: часть тестов может падать на Linux и без патчей. Сравниваются отчёты.
                var run = Probe.Run("dotnet", ["vstest", name + ".dll", $"--logger:xunit;LogFilePath={report}.new"],
                    Path.Combine(tree, "src/roslyn/artifacts/bin", name, "Debug/net10.0"), seconds: 3 * 3600);
                File.WriteAllText(report + ".log", run.Text);
                if (!File.Exists(report + ".new"))
                    throw new Refusal($"{sdk} {suite} {variant}: нет отчёта, см. {report}.log");
                File.Move(report + ".new", report);
                Console.WriteLine($"{sdk} {suite} {variant}: {run.Seconds:0} с");
            }
        }
        foreach (var suite in Names)
        {
            var (before, after) = (Load(Report("stock", suite)), Load(Report("patched", suite)));
            var changed = before.Keys.Union(after.Keys).Order(StringComparer.Ordinal).Where(k => before.GetValueOrDefault(k) != after.GetValueOrDefault(k))
                .Select(k => $"{k}: {before.GetValueOrDefault(k) ?? "none"} -> {after.GetValueOrDefault(k) ?? "none"}").ToList();
            int Count(string outcome) => before.Values.Sum(v => v.Split(',').Count(o => outcome.Length == 0 || o == outcome));
            rows.WriteLine(Row.Join(sdk, suite, Count(""), Count("Pass"), Count("Fail"), Count("Skip"), string.Join("; ", changed), changed.Count == 0 ? 1 : 0));
        }

        string Report(string variant, string suite) => Path.Combine(reports, variant, Assembly(suite) + ".xml");
    }

    private static string Assembly(string suite) => suite == "Core" ? "Microsoft.CodeAnalysis.UnitTests" : $"Microsoft.CodeAnalysis.CSharp.{suite}.UnitTests";

    /// <summary>Оба варианта собираются в одном дереве по очереди: копии заняли бы лишние гигабайты.</summary>
    private static void Build(string tree, string sdk, string commit, bool patched)
    {
        var roslyn = Path.Combine(tree, "src/roslyn");
        if (!Directory.Exists(roslyn))
            Work.Clone(tree, "dotnet/dotnet", commit, only: "src/roslyn");
        Host.Run("git", ["-C", tree, "checkout", "-q", "-f", "FETCH_HEAD"]);
        Host.Run("git", ["-C", tree, "clean", "-q", "-fd"]);
        Work.PinSdk(roslyn, sdk);
        if (patched)
            Host.Run("git", ["-C", tree, "apply", "--whitespace=nowarn", .. Directory.GetFiles(Host.At($"roslyn/patches/{sdk}"), "*.patch").Order(StringComparer.Ordinal)]);
        var log = Path.Combine(tree, $"build-{(patched ? "patched" : "stock")}.log");
        var build = Probe.Run("dotnet", ["msbuild", Host.At("compat/suites.proj"), "-restore", "-t:Build", $"-p:Roslyn={roslyn}", "-m:4", "-nr:false", "-v:m"], roslyn, seconds: 2 * 3600);
        File.WriteAllText(log, build.Text);
        if (build.Code != 0)
            throw new Refusal($"{sdk}: тесты Roslyn не собрались, см. {log}");
        var compiler = File.ReadAllBytes(Path.Combine(roslyn, "artifacts/bin/Microsoft.CodeAnalysis.CSharp/Debug/net10.0/Microsoft.CodeAnalysis.CSharp.dll"));
        if (compiler.AsSpan().IndexOf("SymbolOverlay"u8) >= 0 != patched)
            throw new Refusal($"{sdk}: в сборке тестов не те исходники, патчи должны быть {(patched ? "наложены" : "сняты")}");
    }

    /// <summary>Имя теста и его исходы. У теорий имена иногда повторяются, поэтому исходов может быть несколько.</summary>
    private static Dictionary<string, string> Load(string file) =>
        XDocument.Load(file).Descendants("test")
            .GroupBy(t => t.Attribute("name")!.Value)
            .ToDictionary(g => g.Key, g => string.Join(',', g.Select(t => t.Attribute("result")!.Value).Order(StringComparer.Ordinal)));
}
