using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Worker.Engine;

/// <summary>
/// Коммит, который входы компиляции называют, а <c>PlaceFinder</c> не нашёл. Он берёт последний файл с именем на AssemblyInfo.cs, и в веб-проекте
/// это файл Razor без версии. Ещё коммит стоит в файле Source Link.
/// </summary>
internal static partial class CommitName
{
    [GeneratedRegex("""AssemblyInformationalVersionAttribute\("[^"]*\+([0-9a-f]{40})"\)""")]
    private static partial Regex Version();

    [GeneratedRegex("/([0-9a-f]{40})/")]
    private static partial Regex Link();

    private static readonly ConcurrentDictionary<string, (string Hash, string Commit)> Known = new(StringComparer.Ordinal);

    /// <returns>Пустая строка: коммита нет или их несколько, например у подмодулей.</returns>
    public static string Of(CSharpCommandLineArguments parsed, FileHashes hashes, string root)
    {
        var found = parsed.SourceFiles.Select(file => file.Path).Where(path => ResultCache.IsIntermediate(path, root) && path.EndsWith("AssemblyInfo.cs", StringComparison.OrdinalIgnoreCase)).Select(path => Find(path, Version(), hashes)).ToList();
        if (parsed.SourceLink is { } link)
            found.Add(Find(Path.GetFullPath(link, parsed.BaseDirectory ?? "/"), Link(), hashes));
        return found.Where(commit => commit.Length > 0).Distinct(StringComparer.Ordinal).ToArray() is [var one] ? one : "";
    }

    private static string Find(string path, Regex pattern, FileHashes hashes)
    {
        try
        {
            var hash = hashes.Get(path).Hash;
            if (Known.TryGetValue(path, out var known) && known.Hash == hash)
                return known.Commit;
            var commits = pattern.Matches(File.ReadAllText(path)).Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).ToArray();
            var commit = commits is [var one] ? one : "";
            Known[path] = (hash, commit);
            return commit;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }
}
