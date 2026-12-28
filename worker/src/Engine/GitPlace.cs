namespace Sfah.Worker.Engine;

/// <summary>Где у worktree данные git и какой в нём коммит. Читаются сами файлы: запуск git стоил бы дороже всего остального.</summary>
internal sealed record GitPlace(string Directory, string Common, string Commit, string Branch)
{
    /// <summary>null: это не worktree git или его данные устроены незнакомо.</summary>
    public static GitPlace? Of(string root)
    {
        try
        {
            var directory = Path.Combine(root, ".git");
            if (File.Exists(directory))
            {
                if (File.ReadAllText(directory).Trim() is not ['g', 'i', 't', 'd', 'i', 'r', ':', .. var place])
                    return null;
                directory = Path.GetFullPath(place.Trim(), root);
            }
            if (!System.IO.Directory.Exists(directory))
                return null;
            var link = Path.Combine(directory, "commondir");
            var common = File.Exists(link) ? Path.GetFullPath(File.ReadAllText(link).Trim(), directory) : directory;
            var head = File.ReadAllText(Path.Combine(directory, "HEAD")).Trim();
            var branch = head.StartsWith("ref: ", StringComparison.Ordinal) ? head[5..].Trim() : "HEAD";
            if (branch != "HEAD")
                head = Resolve(head[5..], common);
            return head.Length is 40 or 64 && head.All(char.IsAsciiHexDigit) ? new GitPlace(directory, common, head, branch) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Resolve(string name, string common)
    {
        var loose = Path.Combine(common, name);
        if (File.Exists(loose))
            return File.ReadAllText(loose).Trim();
        var packed = Path.Combine(common, "packed-refs");
        return File.Exists(packed) ? File.ReadLines(packed).FirstOrDefault(line => line.EndsWith(" " + name, StringComparison.Ordinal))?.Split(' ')[0] ?? "" : "";
    }

    /// <summary>Файлы, по которым узнаётся новый коммит.</summary>
    public IEnumerable<string> Watched(string root)
    {
        yield return Path.Combine(root, ".git");
        yield return Path.Combine(Directory, "HEAD");
        yield return Path.Combine(Directory, "commondir");
        yield return Path.Combine(Common, "config");
        yield return Path.Combine(Common, "packed-refs");
        if (File.ReadAllText(Path.Combine(Directory, "HEAD")).Trim() is ['r', 'e', 'f', ':', ' ', .. var name])
            yield return Path.Combine(Common, name);
    }

    /// <summary>По этим файлам видно, на какой ветке стоит worktree. Коммит от них не зависит.</summary>
    public bool IsBranch(string path) => path == Path.Combine(Directory, "HEAD") || path == Path.Combine(Directory, "ORIG_HEAD") || IsUnder(path, Path.Combine(Common, "refs", "heads"));

    /// <summary>Метки и история у всех worktree одни. Остальное в папке git у каждого своё или меняется с каждым коммитом.</summary>
    public bool IsShared(string path) =>
        IsUnder(path, Path.Combine(Common, "refs", "tags")) || IsUnder(path, Path.Combine(Common, "objects")) || path == Path.Combine(Common, "packed-refs") || path == Path.Combine(Common, "shallow");

    public bool Contains(string path) => IsUnder(path, Directory) || IsUnder(path, Common);

    private static bool IsUnder(string path, string folder) => path == folder || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}
