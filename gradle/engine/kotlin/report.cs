#!/usr/bin/env dotnet
// Собирает docs/gradle-kotlin.md из замеров и сверок с паспортами. Все числа берутся из данных.
//
//   mise run gradle:kotlin:report               пересоздать документ
//   mise run gradle:kotlin:report -- --check    убедиться, что он соответствует данным, ничего не записывая
#:property PublishAot=false
#:include ../lib/Work.cs
#:include ../../../scripts/lib/Options.cs

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "mise run gradle:kotlin:report -- [--check]", [], ["--check"]);
    const string Name = "docs/gradle-kotlin.md";
    var (text, hasAfter) = Page.Render();
    var target = Host.At(Name);
    if (!options.Has("--check"))
        File.WriteAllText(target, text);
    else if (!File.Exists(target) || File.ReadAllText(target) != text)
        throw new Refusal($"{Name}: не соответствует данным, пересоздайте: mise run gradle:kotlin:report");
    Console.WriteLine(!options.Has("--check")
        ? target
        : hasAfter
            ? $"{Name}: соответствует данным"
            : $"{Name}: соответствует данным, страница ждёт замера с меткой after (mise run gradle:kotlin:measure -- --label after)");
});

internal static class Data
{
    /// <summary>Строки таблицы. Без паспорта или с изменёнными данными — отказ.</summary>
    public static List<Dictionary<string, string>> Rows(string name)
    {
        var path = Path.Combine(Host.At("gradle/engine/kotlin/results"), name);
        if (!File.Exists(path))
            return [];
        Provenance.Load(path);
        var lines = File.ReadAllLines(path);
        var names = lines[0].Split('\t');
        // Сообщение о расхождении бывает в несколько строк, продолжения колонок не имеют.
        return [.. lines.Skip(1).Where(line => line.Split('\t').Length == names.Length).Select(line => names.Zip(line.Split('\t')).ToDictionary(p => p.First, p => p.Second))];
    }

    public static double Median(IEnumerable<double> values)
    {
        double[] sorted = [.. values.Order()];
        return sorted.Length == 0 ? double.NaN : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
    }

    public static double Of(string label, string project, string setup, string name, string column = "seconds") =>
        Median(Rows($"{label}.{project}.{setup}.tsv").Where(r => r["case"] == name).Select(r => double.Parse(r[column], CultureInfo.InvariantCulture)));

    public static string Seconds(double value) => double.IsNaN(value) ? "–" : value.ToString(value < 1 ? "0.00" : "0.0", CultureInfo.InvariantCulture) + " s";

    public static string Times(double value) => double.IsNaN(value) ? "–" : value.ToString("0.00", CultureInfo.InvariantCulture);
}

internal static class Page
{
    public static (string Text, bool HasAfter) Render()
    {
        var text = new StringBuilder();
        void Line(string line = "") => text.Append(line).Append('\n');
        void Table(string[] head, IEnumerable<string[]> rows)
        {
            Line($"| {string.Join(" | ", head)} |");
            Line($"|{string.Concat(head.Select(_ => "---|"))}");
            foreach (var row in rows)
                Line($"| {string.Join(" | ", row)} |");
            Line();
        }
        var allProjects = Project.All("gradle/engine/kotlin/projects.json");
        // Паспорта уже снятых замеров before проверяются и до появления after.
        foreach (var project in allProjects)
            foreach (var setup in new[] { "stock", "engine", "check" })
                _ = Data.Rows($"before.{project.Name}.{setup}.tsv");
        var projects = allProjects.Where(p => Data.Rows($"after.{p.Name}.engine.tsv").Count > 0).ToArray();

        Line("# Kotlin tasks of Gradle in a new worktree");
        Line();
        Line($"In `sfah gradle` a Kotlin compile task that has never run in a worktree does not start from nothing. It takes the outputs and the incremental state that the nearest worktree left, and the project's own Kotlin plugin compiles only the difference. The build scripts do not change. [gradle/engine/kotlin](../gradle/engine/kotlin/README.md) says how.");
        Line();
        Line("## One line changed, compile, one test");
        Line();
        if (projects.Length == 0)
        {
            Line("This section waits for a measurement with the label `after` in `gradle/engine/kotlin/results`: `mise run gradle:kotlin:measure -- --label after`.");
            Line();
        }
        else
        {
            Line($"4 cores, 14 GB limit, stock Gradle {Pins.GradleVersion} with the build cache, the configuration cache, parallel tasks and a warm daemon. Medians. \"Before\" is the patched Gradle without this change. `sfah check` only checks types and runs no test.");
            Line();
            Table(["Project", "Worktree", "Stock", "Before", "Now", "`sfah check`"], projects.SelectMany(p => new[] { ("warm", "edit"), ("new", "new-worktree"), ("new, nothing changed", "hit"), ("new commit, no edit", "commit") }.Where(c => !double.IsNaN(Data.Of("after", p.Name, "engine", c.Item2))).Select(c => new[]
            {
                p.Title, c.Item1, Data.Seconds(Data.Of("after", p.Name, "stock", c.Item2)), Data.Seconds(Data.Of("before", p.Name, "engine", c.Item2)),
                Data.Seconds(Data.Of("after", p.Name, "engine", c.Item2)), Data.Seconds(Data.Of("before", p.Name, "check", c.Item2)),
            })));
            Line("The target for a new worktree is 1.5 times the warm one. Nothing may be more than 5 % slower than stock.");
            Line();
            Table(["Project", "New to warm, now", "Warm, now to stock", "Most memory, stock", "Most memory, now"], projects.Select(p =>
            {
                string Memory(string setup) => (Data.Rows($"after.{p.Name}.{setup}.tsv").Select(r => double.Parse(r["peak_pss_mb"], CultureInfo.InvariantCulture)).DefaultIfEmpty(double.NaN).Max() / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
                var warm = Data.Of("after", p.Name, "engine", "edit");
                return new[] { p.Title, Data.Times(Data.Of("after", p.Name, "engine", "new-worktree") / warm), Data.Times(warm / Data.Of("after", p.Name, "stock", "edit")), Memory("stock"), Memory("engine") };
            }));
        }

        var subjects = JsonNode.Parse(File.ReadAllText(Host.At("gradle/engine/kotlin/verify.json")))!.AsObject()
            .Select(s => (s.Key, About: (string?)s.Value!["about"] ?? "", Rows: Data.Rows($"verify.{s.Key}.tsv"))).Where(s => s.Rows.Count > 0).ToArray();
        int Sum(IEnumerable<Dictionary<string, string>> rows, string column) => rows.Sum(r => int.Parse(r[column], CultureInfo.InvariantCulture));
        Line("## Is the answer the same");
        Line();
        Line("Random edits in three worktrees: bodies, signatures, inferred types, constants, inline functions, new, deleted and moved files, compiler options, library versions, type errors. Android projects get views, layouts, strings and commits as well. `plugins` and `older` are fixed lists of edits on which incremental Kotlin is known to go wrong, each in a new worktree. Half of the random steps wipe the worktree first, so it has only the states of the others. After each step classes, generated sources, messages, test results and the exit code are compared with a clean stock build of the same files.");
        Line();
        Table(["Project", "What it has", "Steps", "Differences", "From another worktree", "From its own state", "Whole", "Refused"], subjects.Select(s => new[]
        {
            s.Key, s.About, $"{s.Rows.Count}", $"{s.Rows.Count(r => r["difference"] != "")}", $"{Sum(s.Rows, "from_base")}", $"{Sum(s.Rows, "from_own")}", $"{Sum(s.Rows, "whole")}", $"{Sum(s.Rows, "refused")}",
        }));
        Line("The last four columns count runs of tasks. The first build of every series is in \"whole\".");
        Line();
        // У записи damaged в incremental.tsv поле причины пустое.
        var reasons = subjects.SelectMany(s => s.Rows.Skip(1)).SelectMany(r => r["why"].Split("; ", StringSplitOptions.RemoveEmptyEntries)).Select(w => w[(w.IndexOf(": ", StringComparison.Ordinal) + 2)..])
            .Select(w => w.Length == 0 ? "the taken state was damaged" : Regex.Replace(w, @"^(not a known kind of task|.*may link files|not cacheable|its files cannot be compared): .*", "$1"))
            .GroupBy(w => w).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToArray();
        Line("Why a task did not start from a state, after the first build, by the number of cases:");
        Line();
        Table(["Reason", "Cases"], reasons.Select(g => new[] { g.Key, $"{g.Count()}" }));

        Line("## Planted mistakes");
        Line();
        Line("Each is put into the engine, and the fixed part of the check has to find it.");
        Line();
        Table(["Mistake", "Found at"], Data.Rows("bugs.tsv").Select(r => new[] { r["what"], r["found_at"] }));

        Line("## Repeat it");
        Line();
        Line("- `mise run gradle:kotlin:measure -- --label after` measures. Linux x64 with cgroup v1, root and 16 GB.");
        Line("- `mise run gradle:kotlin:verify -- --subject detekt --steps 30 --seed 1` compares with stock Gradle, `-- --bugs` plants the mistakes.");
        Line("- `mise run gradle:kotlin:report` rebuilds this page, `-- --check` only compares it with the data.");
        return (text.ToString(), projects.Length > 0);
    }
}
