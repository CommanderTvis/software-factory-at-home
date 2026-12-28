using System.Text;

namespace Sfah.Worker.Engine;

/// <summary>Сводка записей слежки (<c>engine/trace</c>): какие файлы и папки трогали все процессы одной сборки.</summary>
internal sealed class Trace
{
    private static readonly string Temporary = Path.TrimEndingDirectorySeparator(Path.GetTempPath()) + Path.DirectorySeparatorChar;

    public Dictionary<string, FileUse> Files { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Listed { get; } = new(StringComparer.Ordinal);

    /// <summary>Когда запустилась последняя программа, которая спрашивала о файле.</summary>
    public Dictionary<string, long> AskedAt { get; } = new(StringComparer.Ordinal);

    /// <summary>Программы, за которыми проследить нельзя: о том, что они читали, ничего не известно.</summary>
    public HashSet<string> Opaque { get; } = new(StringComparer.Ordinal);

    private readonly HashSet<string> _written = new(StringComparer.Ordinal);

    /// <param name="hosts">Файлы процессов, которые выполняют цели. Остальные — программы из задач.</param>
    /// <param name="nodes">Те из них, где работают только отдельные задачи.</param>
    /// <param name="old">Записи, начатые в прошлых сборках. О чужих worktree в них речь идёт потому, что те собирал тот же процесс.</param>
    /// <param name="others">Эти чужие worktree.</param>
    /// <param name="ignored">Папки, о которых помнить не нужно: временные и свои.</param>
    /// <param name="compiler">Подмена csc: её входы известны из команды.</param>
    public static Trace Read(IEnumerable<string> files, IReadOnlySet<string> hosts, IReadOnlySet<string> nodes, IReadOnlySet<string> old, string[] others, string root, string[] ignored, string compiler)
    {
        var trace = new Trace();
        string[] skipped = [Temporary, "/tmp/", .. ignored.Select(folder => Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar)];
        string[] foreign = [.. others.Where(other => other != root).Select(other => other + Path.DirectorySeparatorChar)];
        var prefix = root + Path.DirectorySeparatorChar;
        var isRootTemporary = skipped.Any(folder => root.StartsWith(folder, StringComparison.Ordinal));
        foreach (var file in files)
        {
            ReadOnlySpan<byte> rest = File.ReadAllBytes(file);
            var opened = hosts.Contains(file) ? FileUse.Host : FileUse.Tool;
            var started = opened == FileUse.Tool && long.TryParse(Path.GetFileNameWithoutExtension(file).AsSpan(Path.GetFileName(file).IndexOf('-') + 1), out var time) ? time : 0;
            var program = "";
            var (isNetworked, isGitOnly) = (false, false);
            var isOld = old.Contains(file);
            var isPlain = false;
            for (var isFirst = true; !rest.IsEmpty; isFirst = false)
            {
                var end = rest.IndexOf((byte)0);
                if (end < 0)
                    break;
                var record = rest[..end];
                rest = rest[(end + 1)..];
                if (record.Length < 2)
                    continue;
                var path = Encoding.UTF8.GetString(record[1..]);
                if (isFirst)
                {
                    program = path;
                    if (path == compiler)
                        break;
                    // protoc пишет в исходник имя .proto относительно его корня. Полный путь, если он там есть, виден как текст.
                    isPlain = path.Contains("/grpc.tools/", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(path) is "protoc" or "grpc_csharp_plugin";
                }
                if (record[0] == 'g')
                {
                    // Входы этой программы известны, и она не лучше и не хуже задачи.
                    (isGitOnly, opened, started) = (true, FileUse.Host, 0);
                    continue;
                }
                if (isGitOnly && OnlyGit((char)record[0], ref path, prefix) is false)
                    continue;
                if (isOld && !path.StartsWith(prefix, StringComparison.Ordinal) && foreign.Any(other => path.StartsWith(other, StringComparison.Ordinal)))
                    continue;
                if (isPlain && record[0] == 'w')
                    record = "u"u8;
                trace.Take((char)record[0], path, opened, nodes.Contains(file) ? FileUse.Node : FileUse.None, started, root, skipped, isRootTemporary, ref isNetworked);
            }
            if (isNetworked && opened == FileUse.Tool)
                trace.Opaque.Add(program + " (network)");
        }
        return trace;
    }

    /// <summary>Важно ли обращение для программы, которой нужны только коммиты и метки.</summary>
    private static bool OnlyGit(char kind, ref string path, string prefix)
    {
        var name = Path.GetFileName(path);
        var isGit = path.Contains("/.git/", StringComparison.Ordinal) || name == ".git";
        if (!isGit)
            return kind is 'r' or 'x' or 'w' && !path.StartsWith(prefix, StringComparison.Ordinal);
        if (name.StartsWith("index", StringComparison.Ordinal))
            return false;
        // Объекты git не меняются, важно только, что история понадобилась.
        if (path.IndexOf("/objects", StringComparison.Ordinal) is > 0 and var at && path.LastIndexOf("/.git/", at + 1, StringComparison.Ordinal) is >= 0)
        {
            path = path[..(at + "/objects".Length)];
            return kind is 'r' or 's';
        }
        return true;
    }

    private void Take(char kind, string raw, FileUse opened, FileUse place, long started, string root, string[] skipped, bool isRootTemporary, ref bool isNetworked)
    {
        if (kind == 't')
            return;
        if (kind == 'n')
        {
            isNetworked = true;
            return;
        }
        var path = Path.TrimEndingDirectorySeparator(raw.Contains("/.", StringComparison.Ordinal) || raw.Contains("//", StringComparison.Ordinal) ? Path.GetFullPath(raw) : raw);
        var isInside = path == root || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        if (!(isInside && isRootTemporary) && skipped.Any(folder => path.StartsWith(folder, StringComparison.Ordinal)))
            return;
        switch (kind)
        {
            case '!':
                Opaque.Add(path);
                break;
            case 'd':
                Listed.Add(path);
                break;
            case 'w' or 'u':
                Files[path] = Files.GetValueOrDefault(path) | FileUse.Output | (kind == 'w' && opened == FileUse.Tool ? FileUse.ToolWrote : FileUse.None);
                _written.Add(Path.GetDirectoryName(path) ?? "");
                break;
            default:
                if (started > AskedAt.GetValueOrDefault(path))
                    AskedAt[path] = started;
                Files[path] = Files.GetValueOrDefault(path) | (kind is 'r' or 'x' ? opened : opened == FileUse.Tool ? FileUse.ToolAsked : FileUse.HostAsked) | place;
                break;
        }
    }

    /// <summary>Добавляет то, о чём записи слежки не говорят.</summary>
    public void Add(string path, FileUse use)
    {
        Files[path] = Files.GetValueOrDefault(path) | use;
        if ((use & FileUse.Output) != 0)
            _written.Add(Path.GetDirectoryName(path) ?? "");
    }

    /// <summary>Папки, в которые сборка что-то записала.</summary>
    public IReadOnlyCollection<string> WrittenFolders => _written;

    /// <summary>Папку вне worktree сборка меняла сама, значит, её состав — не вход.</summary>
    public bool WroteInto(string folder) => _written.Contains(folder);
}
