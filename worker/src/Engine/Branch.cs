using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sfah.Worker.Engine;

/// <summary>Попало ли имя ветки в результат. У каждого worktree ветка своя, поэтому без ответа на это нельзя ни копировать соседа, ни пережить её смену.</summary>
internal static class Branch
{
    /// <summary>Причина, по которой результат сборки на другой ветке того же коммита мог бы быть другим, или null.</summary>
    public static string? Matters(BuildRecord record, string branch)
    {
        if (record.Branch == branch)
            return null;
        if (record.KnowsBranch)
            return "a project uses the name of the branch";
        if (record.GitReaders.FirstOrDefault(task => !IsVersioning(task)) is { } reader)
            return $"{reader} may read the name of the branch";
        if (record.GitReaders.Length == 0)
            return null;
        // Nerdbank.GitVersioning спрашивает о ветке одно: выпускают ли с неё.
        foreach (var file in record.Facts.Paths.Where(path => Path.GetFileName(path).Equals("version.json", StringComparison.OrdinalIgnoreCase) && File.Exists(path)))
        {
            try
            {
                using var text = JsonDocument.Parse(File.ReadAllBytes(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (text.RootElement.ValueKind != JsonValueKind.Object)
                    continue;
                foreach (var property in text.RootElement.EnumerateObject().Where(property => property.Name.Equals("publicReleaseRefSpec", StringComparison.OrdinalIgnoreCase)))
                    foreach (var pattern in property.Value.EnumerateArray().Select(value => value.GetString()!))
                        if (Names(record.Branch).Concat(Names(branch)).Select(name => Regex.IsMatch(name, pattern)).Distinct().Count() > 1)
                            return $"by {file} the version depends on the name of the branch";
            }
            catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException or IOException)
            {
                return $"{file} is not understood";
            }
        }
        return null;
    }

    /// <summary>Могла ли эта задача прочитать этот файл. Nerdbank.GitVersioning читает только git и свои version.json.</summary>
    public static bool MayRead(string task, string path) => !IsVersioning(task) || Path.GetFileName(path).ToLowerInvariant() is "version.json" or "version.txt" || path.Contains("/.git", StringComparison.Ordinal);

    private static bool IsVersioning(string task) => task.EndsWith("/Nerdbank.GitVersioning.Tasks.dll", StringComparison.OrdinalIgnoreCase);

    // Без ветки одна из библиотек git отвечает HEAD, другая — словами.
    private static string[] Names(string branch) => branch == "HEAD" ? ["HEAD", "(no branch)"] : [branch];
}
