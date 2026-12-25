using System.Text.RegularExpressions;

namespace Sfah.Fuzz;

/// <summary>Ответ проверки: код завершения и отсортированные диагностики. Корень worktree заменён меткой.</summary>
/// <param name="Problem">Проверка не состоялась или кэш не подтвердился. Само по себе это уже находка.</param>
internal sealed record Outcome(int ExitCode, string[] Lines, string? Problem = null)
{
    public const string Root = "{root}";
    public const string Unconfirmed = "кэш не подтвердился";

    public bool Green => ExitCode == 0;

    /// <summary>Проекты, о которых эталон ничего не знает.</summary>
    public HashSet<string> Blocked { get; init; } = [];

    public static string[] Normalize(string output, string root) =>
        [.. output.Split('\n').Select(line => line.TrimEnd().Replace(root, Root, StringComparison.Ordinal)).Where(line => line.Length > 0).Order(StringComparer.Ordinal)];
}

/// <summary>Расхождение проверяемого ответа с эталоном.</summary>
/// <param name="Missing">Есть в эталоне, но не в ответе.</param>
/// <param name="Extra">Есть в ответе, но не в эталоне.</param>
internal sealed partial record Difference(string Kind, string Against, string[] Missing, string[] Extra)
{
    public const string FullCheck = "sfah check --no-cache";
    public const string Stock = "стоковый csc";

    public string[] Ids { get; } = [.. Missing.Concat(Extra).SelectMany(line => Id().Matches(line)).Select(m => m.Value).Distinct().Order(StringComparer.Ordinal)];

    public string Signature => $"{Kind}, {Against}, {string.Join(' ', Ids)}";

    /// <summary>Уменьшенная последовательность должна показывать ту же ошибку, а не просто какую-нибудь.</summary>
    public bool IsSame(Difference other) =>
        Kind == other.Kind && Against == other.Against && (Ids.Length == 0 || Ids.Intersect(other.Ids).Any());

    public static Difference? Between(Outcome ours, Outcome expected, string against)
    {
        if (ours.Problem is { } problem)
            return new Difference(problem.Split(':')[0], against, [], [problem]);
        string[] missing = [.. expected.Lines.Except(ours.Lines)], extra = [.. ours.Lines.Except(expected.Lines)];
        if (ours.ExitCode != expected.ExitCode)
            return new Difference(ours.Green ? "ложный зелёный" : expected.Green ? "ложный красный" : "другой код завершения", against, missing, extra);
        return missing.Length + extra.Length > 0 ? new Difference("другие диагностики", against, missing, extra) : null;
    }

    [GeneratedRegex(@"\b(CS|MSB|NETSDK|NU)\d+\b")]
    private static partial Regex Id();
}
