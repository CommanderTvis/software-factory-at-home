#!/usr/bin/env dotnet
// Доля методов настоящих программ, перевод которых в машинный код доказан, и что мешает остальным.
//   mise run verified:share                 собрать десять программ прямым компилятором, проверить каждый метод, напечатать таблицы
//   mise run verified:share -- --save       ещё и записать их в verified/translation/results с паспортом и вписать в README.md
//   mise run verified:share -- --check      сверить README.md с записанными таблицами, ничего не измеряя
//   --only a,b    только эти программы (записать такое нельзя), --keep папка    оставить там пары и приговоры
#:include ../../../direct/tests/lib/Programs.cs
#:include ../../../scripts/lib/Options.cs
#:include ../../../scripts/lib/Provenance.cs

using System.Globalization;
using System.Text;

return Host.Script(() =>
{
    var options = new Options(args, "mise run verified:share -- [--save] [--check] [--only a,b] [--keep папка]", ["--only", "--keep"], ["--save", "--check"]);
    if (options.Has("--check"))
    {
        Provenance.Load(Tables.Files);
        if (File.ReadAllText(Tables.Readme) != Tables.Filled())
            throw new Refusal("verified/translation/README.md расходится с таблицами: mise run verified:share -- --save");
        Console.WriteLine("README.md совпадает с таблицами");
        return;
    }
    string[] all = ["hello", "console", "collections", "json", "numerics", "strings", "spans", "generics", "crypto", "opensource"];
    var names = options["--only"]?.Split(',') ?? all;
    if (options.Has("--save") && options["--only"] is not null)
        throw new Refusal("записываются только все программы сразу");
    string[] code = [.. Direct.Code, "direct/tests/programs", "direct/tests/template", "verified/translation/src"];
    if (options.Has("--save"))
        Provenance.Require(code);

    Direct.Build(dev: true);
    Host.Run("cargo", ["build", "--release", "--quiet", "--manifest-path", Host.At("verified/Cargo.toml"), "-p", "verified-translation", "--bin", "translation"]);
    var folder = options["--keep"] is { } keep ? Path.GetFullPath(keep) : Directory.CreateTempSubdirectory("sfah-share-").FullName;
    var programs = new List<(string Name, Method[] Methods, int Left)>();
    try
    {
        foreach (var name in names)
            programs.Add(Measure(name, Path.Combine(folder, name)));
    }
    finally
    {
        if (options["--keep"] is null)
            Host.Delete(folder);
    }

    // Один и тот же метод библиотеки входит в каждую программу: разными считаются строки, у которых отличается IL, код или имя.
    var distinct = programs.SelectMany(p => p.Methods).DistinctBy(m => m.Line).ToArray();
    // Обзор не должен врать о том, что проверка уже умеет: у принятого метода препятствий нет.
    if (distinct.FirstOrDefault(m => m.Verdict == "accepted" && m.Missing.Length > 0) is { } odd)
        throw new Refusal($"принят метод с признаком, который обзор считает препятствием: {odd.Name}: {string.Join(", ", odd.Missing)}");
    Directory.CreateDirectory(Tables.Folder);
    string[][] tables = [Tables.Share(programs, distinct), Tables.Reasons(distinct), Tables.Steps(distinct), Tables.Order(distinct), Tables.Sets(distinct)];
    foreach (var (file, lines) in Tables.Files.Zip(tables))
        Console.WriteLine($"{Path.GetFileName(file)}\n{string.Join('\n', lines)}\n");
    foreach (var bad in distinct.Where(m => m.Verdict == "wrong"))
        Console.WriteLine($"НЕВЕРНЫЙ КОД: {bad.Name}: {bad.Why}");
    if (options.Has("--save"))
    {
        foreach (var (file, lines) in Tables.Files.Zip(tables))
            File.WriteAllLines(file, lines);
        Console.WriteLine(Provenance.Write(Tables.Files, "mise run verified:share -- --save", [], [("sdk", Direct.Sdk), ("ilc", Direct.Version), ("programs", string.Join(' ', names))], code));
        File.WriteAllText(Tables.Readme, Tables.Filled());
    }
    if (distinct.Any(m => m.Verdict == "wrong"))
        throw new Refusal("есть методы с неверным кодом");
});

static (string, Method[], int) Measure(string name, string folder)
{
    // hello — программа, из публикации которой проверка прямого компилятора берёт аргументы.
    var (program, recipe) = name == "hello" ? (new TestProgram(name, "", [], [], []), Recipe.Template) : Programs.Load(name) is var own ? (own.Program, own.Recipe) : default;
    var pairs = folder + ".pairs";
    Directory.CreateDirectory(folder);
    File.Delete(pairs);
    var compiler = new Compiler("pairs", Direct.Dev, [("SFAH_DIRECT_JIT", "1"), ("SFAH_DIRECT_PAIRS", pairs)], false);
    var built = compiler.Build(program, recipe, folder);
    if (built.Outcome != Outcome.Built)
        throw new Refusal($"{name}: {built.Text}");
    var left = File.ReadLines(compiler.Log(folder)).Count(line => line.Split('\t')[1] != "ours");
    var lines = File.ReadAllLines(pairs);
    var verdicts = Probe.Run(Host.At("verified/target/release/translation"), ["verdicts", pairs], seconds: 3600).Require();
    File.WriteAllText(folder + ".verdicts", verdicts);
    var answers = verdicts.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    if (answers.Length != lines.Length)
        throw new Refusal($"{name}: методов {lines.Length}, приговоров {answers.Length}");
    Console.WriteLine($"{name}: методов {lines.Length}");
    return (name, [.. lines.Zip(answers, Method.Read)], left);
}

/// <summary>Метод, приговор и всё, чего проверка ещё не знает из встреченного в нём и во встроенных в него телах.</summary>
internal sealed record Method(string Line, string Name, string Verdict, string Why, bool Loops, string[] Missing)
{
    /// <summary>Признаки, которые проверка уже умеет. Дополняется с каждым шагом.</summary>
    private static readonly string[] s_known = ["instance method", "references", "byrefs", "native int"];

    public static Method Read(string line, string answer)
    {
        var fields = line.Split('|');
        var parts = answer.Split('\t');
        var found = new SortedSet<string>(fields[8].Split(',', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        foreach (var target in fields[6].Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (Helper(target[(target.IndexOf(':') + 1)..]) is { } trait)
                found.Add(trait);
        found.ExceptWith(s_known);
        return new Method(line, fields[7], parts[0], parts[1], parts[2] == "1", [.. found]);
    }

    /// <summary>Помощник среды, которого в IL не видно.</summary>
    private static string? Helper(string target)
    {
        if (target is "O" or "D")
            return null;
        var words = target[1..].Split(' ', 2);
        return words[0] switch
        {
            "ExternFunctionSymbolNode" => words[1] switch
            {
                "RhpAssignRef" or "RhpCheckedAssignRef" or "RhpByRefAssignRef" or "RhpCheckedLockCmpXchg" or "RhpCheckedXchg" => "write barrier",
                "RhpThrowEx" or "RhpRethrow" => "throw",
                "RhpGcPoll" => "collector poll",
                "__tls_get_addr" => "thread statics",
                var name when name.StartsWith("RhpNew", StringComparison.Ordinal) || name.StartsWith("RhAllocate", StringComparison.Ordinal) => "allocation",
                var name when name.Contains("Dispatch") => "interface call",
                _ => "native call",
            },
            "helper" => words[1].Contains("Static") || words[1] == "CctorTrigger" ? "static base" : words[1].Contains("Delegate") ? "delegate creation" : "generic lookup",
            "TlsRootNode" => "thread statics",
            "GCStaticsNode" or "NonGCStaticsNode" => "static fields",
            var name when name.StartsWith("ReadyToRunGenericLookup", StringComparison.Ordinal) => "generic lookup",
            "MethodReadOnlyDataNode" => "constants in memory",
            _ => null,
        };
    }
}

internal static class Tables
{
    public static string Folder => Host.At("verified/translation/results");
    public static string Readme => Host.At("verified/translation/README.md");
    public static string[] Files => [.. new[] { "share", "reasons", "steps", "order", "sets" }.Select(n => Path.Combine(Folder, n + ".tsv"))];

    /// <summary>Шаги работы и признаки, которые каждый из них закрывает.</summary>
    private static readonly (string Step, string[] Traits)[] s_steps =
    [
        ("calls", ["instance method", "references", "byrefs", "native int", "direct call", "inlined call", "virtual call", "interface call", "indirect call", "delegate call", "delegate creation", "function pointers",
            "intrinsic or removed call", "more than 6 arguments", "hidden generic argument", "generic lookup", "allocation", "casts", "boxing", "string literals", "type tokens", "throw", "static base", "switch", "collector poll", "native call"]),
        ("memory", ["fields", "static fields", "arrays", "array covariance", "indirect access", "address of a local", "structs", "stackalloc", "write barrier", "thread statics", "constants in memory"]),
        ("floats", ["floats"]),
        ("later", ["vectors", "exception handlers"]),
    ];

    private static string Row(params object[] cells) => string.Join('\t', cells);

    public static string[] Share(List<(string Name, Method[] Methods, int Left)> programs, Method[] distinct)
    {
        string One(string name, Method[] methods, string left)
        {
            int Of(string verdict) => methods.Count(m => m.Verdict == verdict);
            return Row(name, methods.Length, Of("accepted"), methods.Count(m => m.Loops), Of("wrong"), Of("unproven"), Of("extended"), Of("outside"), left, (100.0 * Of("accepted") / Math.Max(1, methods.Length)).ToString("0.00", CultureInfo.InvariantCulture));
        }
        return ["program\tmethods\taccepted\twith_loops\twrong\tnot_proven\trely_on_extended_arguments\toutside\tleft_to_ryujit\taccepted_percent", .. programs.Select(p => One(p.Name, p.Methods, $"{p.Left}")), One("distinct", distinct, "")];
    }

    private static string[] All(Method[] methods) => [.. methods.SelectMany(m => m.Missing).Distinct().Order(StringComparer.Ordinal)];

    /// <summary>По одному признаку: у скольких методов есть, скольким мешает только он, скольких он останется единственным после шагов до его шага.</summary>
    public static string[] Reasons(Method[] methods) =>
        ["feature\tmethods\tpercent\tonly_obstacle", .. All(methods).Select(t => (Trait: t, Count: methods.Count(m => m.Missing.Contains(t)), Only: methods.Count(m => m.Missing is [var one] && one == t)))
            .OrderByDescending(r => r.Count).Select(r => Row(r.Trait, r.Count, Percent(r.Count, methods.Length), r.Only))];

    private static string Percent(int count, int of) => (100.0 * count / of).ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>Сколько методов останутся без препятствий после каждого шага.</summary>
    public static string[] Steps(Method[] methods)
    {
        if (All(methods).FirstOrDefault(t => !s_steps.Any(s => s.Traits.Contains(t))) is { } stranger)
            throw new Refusal($"признак «{stranger}» не отнесён ни к одному шагу");
        var lines = new List<string> { "after_step\tmethods_without_obstacles\tpercent" };
        var closed = new HashSet<string>();
        lines.Add(Row("now", Free(methods, closed), Percent(Free(methods, closed), methods.Length)));
        foreach (var (step, traits) in s_steps)
        {
            closed.UnionWith(traits);
            lines.Add(Row(step, Free(methods, closed), Percent(Free(methods, closed), methods.Length)));
        }
        return [.. lines];
    }

    private static int Free(Method[] methods, HashSet<string> closed) => methods.Count(m => m.Missing.All(closed.Contains));

    /// <summary>
    /// Порядок, в котором признаки выгоднее закрывать. Считается с конца: из полного набора каждый раз убирается тот признак,
    /// без которого теряется меньше всего методов. С начала выбирать нельзя: первые признаки поодиночке не дают ничего.
    /// </summary>
    public static string[] Order(Method[] methods)
    {
        var left = All(methods).ToHashSet();
        var order = new List<(string Trait, int Free)>();
        while (left.Count > 0)
        {
            var free = Free(methods, left);
            var least = left.Order(StringComparer.Ordinal).MaxBy(t => { left.Remove(t); var rest = Free(methods, left); left.Add(t); return rest; })!;
            order.Add((least, free));
            left.Remove(least);
        }
        order.Reverse();
        return ["order\tfeature\tmethods_without_obstacles\tpercent", .. order.Select((o, i) => Row(i + 1, o.Trait, o.Free, Percent(o.Free, methods.Length)))];
    }

    /// <summary>Самые частые полные наборы препятствий.</summary>
    public static string[] Sets(Method[] methods) =>
        ["methods\tfeatures", .. methods.GroupBy(m => string.Join(", ", m.Missing)).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Take(40).Select(g => Row(g.Count(), g.Key.Length == 0 ? "none" : g.Key))];

    /// <summary>README.md с таблицами из файлов между отметками.</summary>
    public static string Filled()
    {
        var text = File.ReadAllText(Readme);
        foreach (var file in Files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var (from, to) = ($"<!-- {name} -->\n", $"<!-- /{name} -->");
            var (start, end) = (text.IndexOf(from, StringComparison.Ordinal), text.IndexOf(to, StringComparison.Ordinal));
            if (start < 0 || end < start)
                continue;
            var rows = File.ReadLines(file).Select(line => line.Split('\t')).ToArray();
            var table = new StringBuilder($"| {string.Join(" | ", rows[0].Select(c => c.Replace('_', ' ')))} |\n|{string.Concat(rows[0].Select(_ => "---|"))}\n");
            foreach (var row in rows.Skip(1))
                table.Append($"| {string.Join(" | ", row)} |\n");
            text = text[..(start + from.Length)] + table + text[end..];
        }
        return text;
    }
}
