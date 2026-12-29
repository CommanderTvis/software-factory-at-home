// Одна программа: эталон, проверяемая сборка, запуск обеих и сравнение.
#:include Programs.cs
#:include Fuzz.cs

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

/// <summary>Исключённый тест. Scope — all или gcstress: только при сборке мусора без остановки.</summary>
internal sealed record Excluded(string Test, string Scope, string Reason);

internal sealed record Unit(string Name, TestProgram Program, Recipe Recipe, Own? Own)
{
    public int Count => Own?.Cases.Length ?? Program.Tests.Length;

    public string Test(int index) => Own is null ? Program.Tests[index] : $"{Name}: {Own.Cases[index].Name}".TrimEnd(' ', ':');
}

/// <summary>Итог программы. Failures — готовые к печати строки.</summary>
internal sealed record Report(string Name, int Tests)
{
    public int Same, Frames, Varies, Different, Unstable, Excluded, StockFails, Ours, Fallback;
    public Outcome Outcome = Outcome.Built;
    public string Text = "";
    public double StockSeconds, IlcSeconds, LinkSeconds, RunSeconds;
    public List<string> Failures { get; } = [];
    public Dictionary<string, int> Reasons { get; } = [];

    public bool Good => Outcome == Outcome.Built && Different == 0 && Unstable == 0;
}

internal sealed class Checker(Compiler compiler, Stress? stress, bool keep)
{
    /// <summary>Подмена программы для проверяемого компилятора: так сюда попадает испорченный IL.</summary>
    public Func<TestProgram, TestProgram> Replace { get; init; } = program => program;

    private static readonly JsonSerializerOptions s_json = new() { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };

    public static readonly Lazy<Excluded[]> Exclusions = new(() => [.. File.ReadLines(Host.At("direct/tests/excluded.tsv")).Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split('\t')).Select(p => new Excluded(p[0], p[1], p[2]))]);

    public static HashSet<int> Skip(Unit unit, bool stressed)
    {
        // Исключить можно один тест или весь проект.
        var names = Exclusions.Value.Where(e => e.Scope == "all" || stressed).Select(e => e.Test).ToHashSet();
        return [.. Enumerable.Range(0, unit.Count).Where(i => names.Contains(unit.Test(i)) || names.Contains(unit.Test(i).Split(':')[0]))];
    }

    public static string Work(string name) => Store.At($"work/{name}");

    public static Result?[] Execute(Unit unit, string folder, string work, IReadOnlySet<int> skip, Stress? stress = null, int? only = null)
    {
        var executable = Path.Combine(folder, "app");
        if (unit.Own is not { } own)
            return Run.Tests(executable, work, unit.Count, skip, stress, only);
        Programs.Accompany(own, folder);
        return [.. own.Cases.Select((c, i) => skip.Contains(i) || (only is not null && only != i) ? null : Run.Whole(executable, work, c, own.Stressable ? stress : null))];
    }

    /// <summary>Вывод эталона, снятый один раз без сборки мусора по принуждению: его же обязана дать проверяемая программа и под ней.</summary>
    public static (string Folder, Result?[] Results) Reference(Unit unit)
    {
        var folder = Compiler.Stock.Reuse(unit.Program, unit.Recipe);
        var skip = Skip(unit, false);
        var file = Path.Combine(folder, $"results-{Store.Hash([string.Join(',', skip.Order()), .. unit.Own?.Cases.Select(c => JsonSerializer.Serialize(c, s_json)) ?? [], unit.Own?.Native ?? "", Store.HashFile(Host.At("direct/tests/lib/Run.cs"))])}.json");
        if (!File.Exists(file))
        {
            var results = Execute(unit, folder, Work(unit.Name + ".stock"), skip);
            File.WriteAllText(file + ".new", JsonSerializer.Serialize(results, s_json));
            File.Move(file + ".new", file, overwrite: true);
        }
        return (folder, JsonSerializer.Deserialize<Result?[]>(File.ReadAllText(file), s_json)!);
    }

    public static string[] Folders(string folder, string work) => [folder, work];

    public Report Check(Unit unit)
    {
        var (stockFolder, stock) = Reference(unit);
        var report = new Report(unit.Name, unit.Count) { StockSeconds = double.Parse(File.ReadAllText(Path.Combine(stockFolder, "seconds")).Split(' ')[0], CultureInfo.InvariantCulture) };
        var output = Store.At($"out/{unit.Name}");
        var built = compiler.Build(Replace(unit.Program), unit.Recipe, output);
        report.IlcSeconds = built.IlcSeconds;
        report.LinkSeconds = built.LinkSeconds;
        ReadLog(compiler.Log(output), report);
        if (built.Outcome != Outcome.Built)
        {
            report.Outcome = built.Outcome;
            report.Text = built.Text;
            return report;
        }
        var skip = Skip(unit, stress is not null);
        // Чего не успел сам эталон, того и сравнивать не с чем.
        if (unit.Own is null)
            skip.UnionWith(Enumerable.Range(0, unit.Count).Where(i => stock[i]?.End.StartsWith("timeout", StringComparison.Ordinal) == true));
        var work = Work(unit.Name + ".ours");
        var watch = Stopwatch.StartNew();
        var ours = Execute(unit, output, work, skip, stress);
        report.RunSeconds = watch.Elapsed.TotalSeconds;
        var stockFolders = Folders(stockFolder, Work(unit.Name + ".stock"));
        var ourFolders = Folders(output, work);
        report.Excluded = skip.Count;
        Result?[]? again = null, stockAgain = null;
        // Эталон сравнивается сам с собой: сначала вся программа ещё раз, потом один этот тест несколько раз.
        bool Wavers(int test)
        {
            stockAgain ??= Execute(unit, stockFolder, Work(unit.Name + ".stock"), skip, null);
            if (stock[test] is { } before && stockAgain[test] is { } after && before.End == after.End && Compare.Of(before, stockFolders, after, stockFolders) != Verdict.Same)
                return true;
            Result? first = null;
            for (var k = 0; k < 4; k++)
            {
                if (Execute(unit, stockFolder, Work(unit.Name + ".stock"), skip, null, test)[test] is not { } next)
                    return false;
                first ??= next;
                if (next.End != first.End)
                    return false;
                if (Compare.Of(first, stockFolders, next, stockFolders) != Verdict.Same)
                    return true;
            }
            return false;
        }
        // Поток финализаторов и в одиночку успевает напечатать не всегда, поэтому попыток несколько; совпасть должно всё.
        bool Alone(int test)
        {
            for (var k = 0; k < 5; k++)
            {
                if (Execute(unit, stockFolder, Work(unit.Name + ".stock"), skip, null, test)[test] is { } lone && Execute(unit, output, work, skip, stress, test)[test] is { } own
                    && Compare.Of(lone, stockFolders, own, ourFolders) == Verdict.Same)
                    return true;
            }
            return false;
        }
        Result?[]? whole = null;
        for (var i = 0; i < unit.Count; i++)
        {
            if (skip.Contains(i))
                continue;
            if (stock[i] is not { } expected || ours[i] is not { } actual)
            {
                report.Different++;
                report.Failures.Add($"    {unit.Test(i)}: нет итога у {(stock[i] is null ? "эталона" : "проверяемой программы")}");
                continue;
            }
            if (expected.End.StartsWith("died", StringComparison.Ordinal) || expected.End.StartsWith("exception", StringComparison.Ordinal) || expected.End.StartsWith("return ", StringComparison.Ordinal) && expected.End is not ("return 100" or "return 0"))
                report.StockFails++;
            // Одинаковое падение ничего не говорит о строках после него: такую программу надо исправить, а не засчитывать.
            if (unit.Own is { Dies: false } && (expected.End.StartsWith("signal", StringComparison.Ordinal) || expected.End == "timeout"))
            {
                report.StockFails++;
                report.Different++;
                report.Failures.Add($"    {unit.Test(i)}: сам эталон не доходит до конца, {expected.End}: {expected.Errors.Split('\n')[0]}");
                continue;
            }
            var verdict = Compare.Of(expected, stockFolders, actual, ourFolders);
            if (verdict == Verdict.Frames)
            {
                var plainFolder = Compiler.Plain.Reuse(unit.Program, unit.Recipe);
                var plainWork = Work(unit.Name + ".plain");
                // Вся программа сразу: тест видит то, что оставили в процессе предыдущие, и стек от этого бывает другим.
                whole ??= Execute(unit, plainFolder, plainWork, skip, null);
                if (whole[i] is { } plain && Compare.FramesHold(plain, Folders(plainFolder, plainWork), expected, stockFolders, actual, ourFolders))
                {
                    report.Frames++;
                    continue;
                }
                verdict = Verdict.Different;
            }
            if (verdict == Verdict.Same)
            {
                report.Same++;
                continue;
            }
            // Повторяет ли свой вывод сам эталон. Если нет (время, размер кучи, порядок потоков), сравнить можно только то, чем программа кончила.
            if (expected.End == actual.End && Wavers(i))
            {
                report.Varies++;
                continue;
            }
            // Решает запуск в одиночку, если в общем процессе мешают соседи: куча прошлых тестов отнимает время, и эталон укладывается в тот же срок впритык,
            // а поток финализаторов печатает когда придётся и попадает в чужой вывод. Там должно совпасть всё.
            if ((actual.End == "timeout" || Compare.Of(Quiet(expected), stockFolders, Quiet(actual), ourFolders) == Verdict.Same) && Alone(i))
            {
                report.Same++;
                continue;
            }
            // Повторяется ли отличие. Если нет, тест зависит от времени или порядка потоков, и это тоже находка, а не успех.
            again ??= Execute(unit, output, work, skip, stress);
            var repeated = again[i] is not { } second || Compare.Of(expected, stockFolders, second, ourFolders) != Verdict.Same;
            if (repeated)
                report.Different++;
            else
                report.Unstable++;
            report.Failures.Add($"    {(repeated ? "" : "НЕУСТОЙЧИВ, со второго раза совпал: ")}{unit.Test(i)}\n{Compare.Diff(expected, stockFolders, actual, ourFolders)}      эталон:  {Command(unit, i, stockFolder)}\n      сборка:  {Command(unit, i, output)}");
        }
        if (report.Good && !keep)
            Host.Delete(output);
        return report;
    }

    /// <summary>Итог без строк, которые печатают финализаторы.</summary>
    private static Result Quiet(Result result)
    {
        static string Rest(string text) => string.Join('\n', text.Split('\n').Where(line => !line.Contains("finaliz", StringComparison.OrdinalIgnoreCase)));
        return result with { Output = Rest(result.Output), Errors = Rest(result.Errors), End = Rest(result.End).TrimEnd('\n') };
    }

    public static string Command(Unit unit, int test, string folder) =>
        unit.Own is { } own ? $"{Path.Combine(folder, "app")} {own.Cases[test].Name}".TrimEnd() : $"SFAH_ONLY={test} {Path.Combine(folder, "app")}";

    private static void ReadLog(string file, Report report)
    {
        foreach (var method in Methods(file))
            if (method.Ours)
                report.Ours++;
            else
            {
                report.Fallback++;
                report.Reasons[method.Reason] = report.Reasons.GetValueOrDefault(method.Reason) + 1;
            }
    }

    /// <summary>Журнал компилятора: хеш, ours|fallback, причина, имя — через табуляцию.</summary>
    public static IEnumerable<(bool Ours, uint Hash, string Name, string Reason)> Methods(string file) =>
        !File.Exists(file) ? [] : File.ReadLines(file).Select(l => l.Split('\t')).Where(p => p.Length == 4 && p[1] is "ours" or "fallback").Select(p => (p[1] == "ours", uint.Parse(p[0], NumberStyles.HexNumber), p[3], p[2]));
}
