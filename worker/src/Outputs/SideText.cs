using System.Security.Cryptography;
using System.Text;

namespace Sfah.Worker;

/// <summary>Тексты, которые MSBuild пишет в obj и bin: перевод между местом и метками и хеши списков.</summary>
internal static class SideText
{
    public const string CommitMark = "{sfah-commit}";

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Текст с метками вместо корня и коммита или null, если это не текст или обратная замена его не вернёт.</summary>
    public static string? ToPortable(byte[] content, string root, string commit)
    {
        if (content.AsSpan().IndexOf((byte)0) >= 0)
            return null;
        try
        {
            var portable = ToPortable(Strict.GetString(content), root, commit);
            return Strict.GetBytes(FromPortable(portable, root, commit)).AsSpan().SequenceEqual(content) ? portable : null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    public static string ToPortable(string text, string root, string commit)
    {
        text = WorktreeFiles.Move(text, root, ProjectPlans.RootMark);
        return commit.Length > 0 ? text.Replace(commit, CommitMark, StringComparison.Ordinal) : text;
    }

    public static string FromPortable(string text, string root, string commit) =>
        text.Replace(ProjectPlans.RootMark, root, StringComparison.Ordinal).Replace(CommitMark, commit, StringComparison.Ordinal);

    /// <summary>То же, что задача Hash из MSBuild. Длина старого результата называет алгоритм: SHA-1 или SHA-256.</summary>
    public static string HashOf(IEnumerable<string> items, bool ignoreCase, int length)
    {
        using var hash = IncrementalHash.CreateHash(length == 40 ? HashAlgorithmName.SHA1 : HashAlgorithmName.SHA256);
        foreach (var item in items)
            hash.AppendData(Encoding.UTF8.GetBytes((ignoreCase ? item.ToUpperInvariant() : item) + "\u2028"));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Коммит, который сейчас выбран в worktree, или пустая строка.</summary>
    public static string Commit(string root)
    {
        try
        {
            var git = Path.Combine(root, ".git");
            if (File.Exists(git))
                git = Path.GetFullPath(File.ReadAllText(git).Replace("gitdir:", "", StringComparison.Ordinal).Trim(), root);
            if (!File.Exists(Path.Combine(git, "HEAD")))
                return "";
            var common = File.Exists(Path.Combine(git, "commondir")) ? Path.GetFullPath(File.ReadAllText(Path.Combine(git, "commondir")).Trim(), git) : git;
            var head = File.ReadAllText(Path.Combine(git, "HEAD")).Trim();
            for (var depth = 0; head.StartsWith("ref: ", StringComparison.Ordinal) && depth < 5; depth++)
            {
                var name = head[5..];
                var file = new[] { git, common }.Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists);
                var packed = Path.Combine(common, "packed-refs");
                head = file is not null ? File.ReadAllText(file).Trim()
                    : File.Exists(packed) ? File.ReadLines(packed).FirstOrDefault(line => line.EndsWith(" " + name, StringComparison.Ordinal))?.Split(' ')[0] ?? "" : "";
            }
            return head.Length >= 40 && head.All(char.IsAsciiHexDigit) ? head : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }
}
