using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sfah.Fuzz;

/// <summary>Ответ проверки: код завершения и отсортированные диагностики. Корень worktree заменён меткой.</summary>
/// <param name="Problem">Проверка не состоялась или кэш не подтвердился. Само по себе это уже находка.</param>
internal sealed partial record Outcome(int ExitCode, string[] Lines, string? Problem = null)
{
    public const string Root = "{root}";
    public const string Unconfirmed = "кэш не подтвердился";
    public const string OnlyFull = "only in full: ";
    public const string OnlyQuick = "only in incremental: ";
    public const string InReference = "ссылочная сборка: ";

    /// <summary>Код, с которым sfah сообщает, что проверить не смог.</summary>
    public const int NotChecked = 2;

    public bool Green => ExitCode == 0;

    /// <summary>Откуда взялись ответы проектов.</summary>
    public Served Served { get; init; } = new(0, 0, 0);

    /// <summary>Почему проверка не состоялась. Если она не состоялась и в эталоне, это согласие.</summary>
    public string? Refusal { get; init; }

    /// <summary>Проекты, о которых эталон ничего не знает.</summary>
    public HashSet<string> Blocked { get; init; } = [];

    public static string[] Normalize(string output, string root) =>
        [.. output.Split('\n').Select(line => line.TrimEnd().Replace(root, Root, StringComparison.Ordinal)).Where(line => line.Length > 0).Order(StringComparer.Ordinal)];

    /// <summary>
    /// Разбирает ответ <c>sfah check --json --verbose</c>, запущенного в корне worktree. Число проектов из кэша и время
    /// в сравнение не входят: от них ответ не зависит.
    /// </summary>
    public static Outcome Parse(int exitCode, string json, string root)
    {
        using var document = JsonDocument.Parse(json);
        var answer = document.RootElement;
        if (answer.TryGetProperty("error", out var error))
            return new Outcome(exitCode, []) { Refusal = Portable(error.GetString()!) };

        var lines = new List<string>();
        foreach (var item in answer.GetProperty("diagnostics").EnumerateArray())
        {
            string? Text(string name) => item.TryGetProperty(name, out var value) ? value.ToString() : null;
            var at = Text("file") is not { } file ? "" : Path.IsPathRooted(file) ? Portable(file) : $"{Root}/{file.Replace('\\', '/')}";
            if (Text("line") is { } line)
                at += $"({line},{Text("column") ?? "1"})";
            // Проект называет MSBuild, у компилятора его нет.
            lines.Add($"{at}{(at.Length > 0 ? ": " : "")}{Text("severity")} {Text("code")}: {Portable(Text("message")!)}{(Text("project") is { } project ? $" [{project}]" : "")}");
        }
        var (cached, edited, whole) = (0, 0, 0);
        foreach (var note in answer.GetProperty("notes").EnumerateArray().Select(n => n.GetString()!))
        {
            if (Timing().Match(note) is not { Success: true } timing)
            {
                lines.Add(Portable(note));
                // У пропущенного проекта тоже есть строка со временем, но его никто не проверял.
                whole -= note.Contains(": skipped,", StringComparison.Ordinal) ? 1 : 0;
                continue;
            }
            switch (timing.Groups["from"].Value.Trim())
            {
                case "cache":
                    cached++;
                    break;
                case "body":
                    edited++;
                    break;
                case "" when !timing.Groups["name"].Value.StartsWith("project plan", StringComparison.Ordinal):
                    whole++;
                    break;
            }
        }
        return new Outcome(exitCode, [.. lines.Distinct().Order(StringComparer.Ordinal)]) { Served = new(cached, edited, Math.Max(whole, 0)) };

        string Portable(string text) => text.Replace(root, Root, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^\s*\d+ ms  (?<from>cache|body |     )?(  )?(?<name>\S.*)$")]
    private static partial Regex Timing();
}

/// <summary>Сколько проектов ответили из кэша, проверкой правки и полной проверкой.</summary>
internal sealed record Served(int Cached, int Incremental, int Whole);

/// <summary>Расхождение проверяемого ответа с эталоном.</summary>
/// <param name="Missing">Есть в эталоне, но не в ответе.</param>
/// <param name="Extra">Есть в ответе, но не в эталоне.</param>
internal sealed partial record Difference(string Kind, string Against, string[] Missing, string[] Extra)
{
    public const string FullCheck = "sfah check --no-cache";
    public const string Stock = "стоковый csc";
    public const string Worker = "полная проверка внутри воркера";

    public string[] Ids { get; } = [.. Missing.Concat(Extra).SelectMany(line => Id().Matches(line)).Select(m => m.Value).Distinct().Order(StringComparer.Ordinal)];

    public string Signature => $"{Kind}, {Against}, {string.Join(' ', Ids)}";

    /// <summary>Уменьшенная последовательность должна показывать ту же ошибку, а не просто какую-нибудь.</summary>
    public bool IsSame(Difference other) =>
        Kind == other.Kind && Against == other.Against && (Ids.Length == 0 || Ids.Intersect(other.Ids).Any());

    public static Difference? Between(Outcome ours, Outcome expected, string against)
    {
        if (ours.Problem == Outcome.Unconfirmed && against == Worker)
        {
            // С SFAH_VERIFY_INCREMENTAL=1 воркер сам печатает, чем проверка правки отличается от полной.
            string[] Marked(string mark) => [.. ours.Lines.Where(l => l.Contains(mark, StringComparison.Ordinal))
                .Select(l => l[(l.IndexOf(mark, StringComparison.Ordinal) + mark.Length)..]).Select(l => l.StartsWith(Outcome.InReference, StringComparison.Ordinal) ? l : $"{Outcome.Root}/{l}").Order(StringComparer.Ordinal)];
            var (lost, invented) = (WithoutPlace(Marked(Outcome.OnlyFull)), WithoutPlace(Marked(Outcome.OnlyQuick)));
            if (lost.Length > 0 && lost.SequenceEqual(invented))
                return null;
            (lost, invented) = ([.. lost.Except(invented)], [.. invented.Except(lost)]);
            var kind = lost.Concat(invented).All(l => l.StartsWith(Outcome.InReference, StringComparison.Ordinal)) ? ours.Lines.Any(l => l.Contains("reference assembly", StringComparison.Ordinal)) ? "ссылочная сборка разошлась" : Outcome.Unconfirmed
                : lost.Any(l => l.Contains(" error ", StringComparison.Ordinal)) ? "ложный зелёный"
                : invented.Any(l => l.Contains(" error ", StringComparison.Ordinal)) ? "ложный красный" : "другие диагностики";
            // Когда диагностики сошлись, остаётся строка воркера о том, что разошлось.
            return new Difference(kind, against, lost, invented.Length + lost.Length > 0 ? invented : [.. ours.Lines.Where(l => l.Contains("differed from full check", StringComparison.Ordinal))]);
        }
        if (ours.Problem is { } problem)
            return new Difference(problem.Split(':')[0], against, [], [problem]);
        // Не проверили оба: согласие. Тексты отказов сравнивать незачем, в них попадает порядок работы MSBuild.
        if (ours.ExitCode == Outcome.NotChecked && expected.ExitCode == Outcome.NotChecked)
            return null;
        string[] missing = [.. WithoutPlace(expected.Lines).Except(WithoutPlace(ours.Lines))], extra = [.. WithoutPlace(ours.Lines).Except(WithoutPlace(expected.Lines))];
        if (ours.ExitCode == Outcome.NotChecked || expected.ExitCode == Outcome.NotChecked)
        {
            return new Difference(ours.ExitCode == Outcome.NotChecked ? "не проверено" : "проверено вопреки эталону", against,
                [.. missing, .. expected.Refusal is { } theirs ? [theirs] : Array.Empty<string>()], [.. extra, .. ours.Refusal is { } own ? [own] : Array.Empty<string>()]);
        }
        if (ours.ExitCode != expected.ExitCode)
            return new Difference(ours.Green ? "ложный зелёный" : expected.Green ? "ложный красный" : "другой код завершения", against, missing, extra);
        return missing.Length + extra.Length > 0 ? new Difference("другие диагностики", against, missing, extra) : null;
    }

    /// <summary>В каком из файлов частичного типа сообщить о несогласии частей, стоковый csc решает по порядку файлов, а порядок не обещает никто.</summary>
    private static string[] WithoutPlace(string[] lines) =>
        [.. lines.Select(line => Partial().Match(line) is { Success: true, Index: var at } ? line[at..] : line).Distinct()];

    [GeneratedRegex(@"(error|warning) (CS0261|CS0262|CS0263|CS0264|CS0265|CS0282|CS1067):")]
    private static partial Regex Partial();

    [GeneratedRegex(@"\b(CS|MSB|NETSDK|NU)\d+\b")]
    private static partial Regex Id();
}
