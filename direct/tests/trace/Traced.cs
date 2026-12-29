// direct:trace: собирает каждую программу с записями SFAH_DIRECT_TRACE во временную папку, прогоняет по ним обе проверки и удаляет папку.
// Записи велики (у программы на ASP.NET это гигабайты), поэтому программы идут по одной. Подключается из check.cs через #:include.

internal static class Traced
{
    public static void Check(Unit[] units, Compiler compiler, bool keep)
    {
        string root = Host.At("artifacts/direct/trace/all");
        string keys = Host.At("artifacts/direct/trace/keys.txt");
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        var bad = new List<string>();
        int refused = 0;
        foreach (var unit in units.OrderBy(u => u.Name, StringComparer.Ordinal))
        {
            string work = Path.Combine(root, unit.Name), traces = Path.Combine(work, "traces");
            if (new DriveInfo(Host.Root).AvailableFreeSpace < 8L << 30)
                throw new Refusal("на диске меньше 8 ГБ: записи большой программы могут не поместиться");
            // Записи прошлого прогона с --keep не должны попасть в этот.
            Host.Delete(work);
            var tracing = compiler with { Environment = [.. compiler.Environment, ("SFAH_DIRECT_TRACE", traces)] };
            var built = tracing.Build(unit.Program, unit.Recipe, Path.Combine(work, "out"));
            Host.Delete(Path.Combine(work, "out"));
            if (built.Outcome != Outcome.Built)
            {
                Host.Delete(work);
                if (built.Outcome == Outcome.Refused)
                    refused++;
                else
                    bad.Add(unit.Name);
                Console.WriteLine($"{unit.Name,-28} {(built.Outcome == Outcome.Refused ? "отказ" : "НЕ СОБРАНА")}: {built.Text.Trim()}");
                continue;
            }
            var structure = Script("trace.cs", traces);
            var collector = Script("gc.cs", traces);
            bool good = structure.Code == 0 && collector.Code == 0;
            seen.UnionWith(structure.Text.Split('\n').Where(line => line.StartsWith("ключ ", StringComparison.Ordinal)).Select(line => line[5..].Trim()));
            Console.WriteLine($"{unit.Name,-28} {(good ? "сходится" : "ОШИБКИ")}: {Summary(structure.Text, "проверено")}; сборщик мусора: {Summary(collector.Text, "проверено")}");
            if (!good)
            {
                bad.Add(unit.Name);
                foreach (var (name, answer) in (ReadOnlySpan<(string, Answer)>)[("trace.cs", structure), ("gc.cs", collector)])
                {
                    if (answer.Code != 0)
                        Console.WriteLine($"  {name}:\n    " + string.Join("\n    ", answer.Text.Trim().Split('\n').Where(line => !line.StartsWith("ключ ", StringComparison.Ordinal)).Take(60)));
                }
            }
            else if (keep)
            {
                foreach (string line in collector.Text.Split('\n').Where(line => line.StartsWith("  сомнение", StringComparison.Ordinal)))
                    Console.WriteLine(line);
            }
            if (!keep)
                Host.Delete(work);
        }
        // Ключи копятся по всем прогонам: по частям корпуса видно, какие из описанных не встретились ни разу.
        if (File.Exists(keys))
            seen.UnionWith(File.ReadLines(keys));
        Directory.CreateDirectory(Path.GetDirectoryName(keys)!);
        File.WriteAllLines(keys, seen);
        string[] never = [.. TraceFormat.Described().Except(seen)];
        Console.WriteLine($"программ {units.Length}: с ошибками {bad.Count}, отказов {refused}{(bad.Count > 0 ? ": " + string.Join(", ", bad) : "")}");
        if (never.Length > 0)
            Console.WriteLine($"описаны в README, но не встретились ни разу (список накоплен в {keys}): {string.Join(' ', never)}");
        if (bad.Count > 0)
            throw new Refusal("записи не сходятся");
    }

    private static Answer Script(string script, string traces) =>
        Probe.Run("dotnet", ["run", "--file", Host.At("direct/tests/trace/" + script), "--", "planted", traces], seconds: 3600);

    private static string Summary(string text, string start) => text.Split('\n').FirstOrDefault(line => line.StartsWith(start, StringComparison.Ordinal)) ?? "нет итога";
}
