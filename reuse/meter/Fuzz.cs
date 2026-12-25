using System.Collections.Immutable;
using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Sfah.Reuse.Meter;

/// <summary>
/// Сверяет проверку по корню с чистой проверкой: диагностики и ссылочную сборку. Правки случайны и часто ошибочны,
/// номер правки полностью её определяет.
/// </summary>
internal static class Fuzz
{
    public static int Run(Corpus corpus, int seed, int count, string? row)
    {
        var root = RootCheck.Run(corpus.Compile());
        var reference = root.EmitReference();
        var failures = 0;
        var refusals = new List<string>();
        var repeated = new List<int>();
        var stages = new int[4];
        var (reuseTime, cleanTime) = (TimeSpan.Zero, TimeSpan.Zero);
        for (var number = seed; number < seed + count; number++)
        {
            var random = new Random(number);
            var (files, description) = Edits.Random(corpus.Files, root.Compilation, random);
            var (parse, options, references) = row is null
                ? (corpus.ParseOptions, root.Compilation.Options, root.Compilation.ExternalReferences) : Rows.Change(row, corpus, root.Compilation);

            var clock = Stopwatch.StartNew();
            string[] actual;
            ProjectCheck check;
            byte[]? image;
            try
            {
                check = root.Check(files, parse, options, references);
                actual = Lines(check);
                reuseTime += clock.Elapsed;
                image = check.SameReference ? reference : check.EmitReference();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failures++;
                Console.WriteLine($"{number}: ИСКЛЮЧЕНИЕ, {description}\n{string.Join('\n', exception.ToString().Split('\n').Take(9))}");
                continue;
            }
            if (check.Refusal is { } refusal)
                refusals.Add(refusal);
            else
                repeated.Add(check.Repeated);

            // Чистая проверка не делит с корнем ни одного дерева.
            clock.Restart();
            var other = corpus.With(files);
            if (Environment.GetEnvironmentVariable("SFAH_FUZZ_TRACE") is not null) Console.WriteLine($"{number}: {description}");
            var clean = RootCheck.Run(CSharpCompilation.Create(root.Compilation.AssemblyName, other.Parse(parse), references, options));
            var expected = Lines(clean);
            cleanTime += clock.Elapsed;
            stages[Stage(clean)]++;
            var same = actual.SequenceEqual(expected);
            var sameImage = (image ?? []).AsSpan().SequenceEqual(clean.EmitReference() ?? []);
            if (same && sameImage)
                continue;
            failures++;
            Console.WriteLine($"{number}: РАСХОЖДЕНИЕ, {description}; {(check.Refusal is not null ? "полная" : $"повторено {check.Repeated}")}, сборка {(sameImage ? "та же" : "другая")} (корня: {check.SameReference})");
            foreach (var line in expected.Except(actual).Take(5))
                Console.WriteLine("  пропало: " + line);
            foreach (var line in actual.Except(expected).Take(5))
                Console.WriteLine("  лишнее:  " + line);
            if (!same && expected.ToHashSet().SetEquals(actual))
                Console.WriteLine("  различается только число повторов");
        }
        repeated.Sort();
        Console.WriteLine($"правок {count}, расхождений {failures}, полных проверок {refusals.Count}, "
            + $"повторено файлов: медиана {(repeated.Count == 0 ? 0 : repeated[repeated.Count / 2])}, максимум {repeated.LastOrDefault()} из {corpus.Files.Length}; "
            + $"среднее время {reuseTime.TotalSeconds / count:F2} с против {cleanTime.TotalSeconds / count:F2} с");
        Console.WriteLine($"чистая проверка: без ошибок {stages[0]}, ошибки разбора {stages[1]}, объявлений {stages[2]}, тел {stages[3]}");
        foreach (var group in refusals.GroupBy(r => r.Split(':', '(')[0].TrimEnd()).OrderByDescending(g => g.Count()))
            Console.WriteLine($"  целиком {group.Count()}: {group.First()}");
        return failures == 0 ? 0 : 1;
    }

    private static int Stage(ProjectCheck check) =>
        Array.FindIndex([check.Raw.Parsed, check.Raw.Declared, check.Raw.Bodies], stage => stage.Any(d => d.Severity == DiagnosticSeverity.Error)) + 1;

    private static string[] Lines(ProjectCheck check) => [.. check.Report().Select(d => d.ToString()).Order(StringComparer.Ordinal)];
}
