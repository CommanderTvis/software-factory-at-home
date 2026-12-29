using System.Text;

namespace Sfah.Worker.Engine;

/// <summary>Сводка записей слежки (<c>engine/trace</c>): какие файлы и папки трогали все процессы одной сборки.</summary>
internal sealed class Trace
{
    private static readonly string Temporary = Real(Path.TrimEndingDirectorySeparator(Path.GetTempPath()) + Path.DirectorySeparatorChar);

    /// <summary>На macOS эти папки — ссылки в /private. Текущую папку система называет настоящим именем, а программы пишут и так, и так.</summary>
    private static string Real(string path) => OperatingSystem.IsMacOS()
        && (path.StartsWith("/tmp/", StringComparison.Ordinal) || path.StartsWith("/var/", StringComparison.Ordinal) || path.StartsWith("/etc/", StringComparison.Ordinal)) ? "/private" + path : path;

    public Dictionary<string, FileUse> Files { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Listed { get; } = new(StringComparer.Ordinal);

    /// <summary>Когда запустилась последняя программа, которая спрашивала о файле.</summary>
    public Dictionary<string, long> AskedAt { get; } = new(StringComparer.Ordinal);

    /// <summary>Программы, за которыми проследить нельзя: о том, что они читали, ничего не известно.</summary>
    public HashSet<string> Opaque { get; } = new(StringComparer.Ordinal);

    /// <summary>Сборки незнакомых задач, которые открыл узел.</summary>
    public HashSet<string> Separate { get; } = new(StringComparer.Ordinal);

    /// <summary>Главный процесс читал файлы. Иначе библиотека подключилась, но вызовов не видит.</summary>
    public bool IsHostSeen { get; private set; }

    private readonly HashSet<string> _written = new(StringComparer.Ordinal);

    /// <param name="hosts">Файлы процессов, которые выполняют цели. Остальные — программы из задач.</param>
    /// <param name="nodes">Те из них, где работают только отдельные задачи.</param>
    /// <param name="foreign">Сборки незнакомых задач этой сборки. Узел, который их не открывал, выполнял только задачи SDK, а о них известно всё.</param>
    /// <param name="old">Записи, начатые в прошлых сборках. О чужих worktree в них речь идёт потому, что те собирал тот же процесс.</param>
    /// <param name="others">Эти чужие worktree.</param>
    /// <param name="ignored">Папки, о которых помнить не нужно: временные и свои.</param>
    /// <param name="compiler">Подмена csc: её входы известны из команды.</param>
    public static Trace Read(IEnumerable<string> files, IReadOnlySet<string> hosts, IReadOnlySet<string> nodes, IReadOnlySet<string> old, string[] others, string root, string[] ignored, string compiler, string[] foreign)
    {
        var trace = new Trace();
        string[] skipped = [Temporary, Real("/tmp/"), .. ignored.Select(folder => Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar)];
        string[] elsewhere = [.. others.Where(other => other != root).Select(other => other + Path.DirectorySeparatorChar)];
        var prefix = root + Path.DirectorySeparatorChar;
        var isRootTemporary = skipped.Any(folder => root.StartsWith(folder, StringComparison.Ordinal));
        var starts = new Dictionary<int, (int Count, string Program)>();
        foreach (var file in files)
        {
            ReadOnlySpan<byte> rest = File.ReadAllBytes(file);
            var place = FileUse.None;
            if (nodes.Contains(file))
                foreach (var assembly in foreign)
                    foreach (var path in Opened(rest, Path.GetFileName(assembly)))
                    {
                        place = FileUse.Node;
                        trace.Separate.Add(path);
                    }
            var opened = hosts.Contains(file) ? FileUse.Host : FileUse.Tool;
            var started = opened == FileUse.Tool && long.TryParse(Path.GetFileNameWithoutExtension(file).AsSpan(Path.GetFileName(file).IndexOf('-') + 1), out var time) ? time : 0;
            var program = "";
            var (isNetworked, isGitOnly) = (false, false);
            var isOld = old.Contains(file);
            var (isPlain, isCompiler) = (false, false);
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
                    isCompiler = path == compiler;
                    // protoc пишет в исходник имя .proto относительно его корня. Полный путь, если он там есть, виден как текст.
                    isPlain = path.Contains("/grpc.tools/", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(path) is "protoc" or "grpc_csharp_plugin";
                }
                // Входы подмены csc известны из команды, а отозвалась ли она, знать нужно.
                if (isCompiler && record[0] != 'l')
                    continue;
                if (record[0] is (byte)'p' or (byte)'e' or (byte)'q' or (byte)'l')
                {
                    Count(starts, (char)record[0], path);
                    continue;
                }
                trace.IsHostSeen |= record[0] == 'r' && opened == FileUse.Host && !nodes.Contains(file);
                if (record[0] == 'g')
                {
                    // Входы этой программы известны, и она не лучше и не хуже задачи.
                    (isGitOnly, opened, started) = (true, FileUse.Host, 0);
                    continue;
                }
                if (isGitOnly && OnlyGit((char)record[0], ref path, prefix) is false)
                    continue;
                if (isOld && !path.StartsWith(prefix, StringComparison.Ordinal) && elsewhere.Any(other => path.StartsWith(other, StringComparison.Ordinal)))
                    continue;
                if (isPlain && record[0] == 'w')
                    record = "u"u8;
                trace.Take((char)record[0], path, opened, place, started, root, skipped, isRootTemporary, ref isNetworked);
            }
            if (isNetworked && opened == FileUse.Tool)
                trace.Opaque.Add(program + " (network)");
        }
        // Отзыв программы, которую запустил узел прошлой сборки, мог лечь к записям той сборки.
        foreach (var file in starts.Count == 0 ? [] : files.Select(file => Path.GetDirectoryName(file)!).Distinct().SelectMany(Directory.GetFiles).Except(files))
            foreach (var record in Encoding.UTF8.GetString(File.ReadAllBytes(file)).Split('\0').Where(record => record.StartsWith('l')))
                Count(starts, 'l', record[1..]);
        foreach (var (count, program) in starts.Values)
            if (count > 0)
                trace.Opaque.Add(program);
        return trace;
    }

    /// <summary>Запуски программ против отзывов библиотеки из них (macOS, <c>engine/trace/src/macos.rs</c>): запись — номер процесса и программа.</summary>
    private static void Count(Dictionary<int, (int Count, string Program)> starts, char kind, string record)
    {
        var space = record.IndexOf(' ');
        if (space < 0 || !int.TryParse(record.AsSpan(0, space), out var process))
            return;
        var (count, program) = starts.GetValueOrDefault(process, (0, ""));
        starts[process] = kind is 'p' or 'e' ? (count + 1, record[(space + 1)..]) : (count - 1, program);
    }

    /// <summary>Файлы с таким именем, которые открывал процесс. Сборку он мог загрузить и по другому пути, а загруженная остаётся в нём навсегда.</summary>
    private static List<string> Opened(ReadOnlySpan<byte> records, string name)
    {
        var found = new List<string>();
        var end = Encoding.UTF8.GetBytes($"/{name}\0");
        for (int from = 0, at; (at = records[from..].IndexOf(end)) >= 0; from += at + end.Length)
        {
            var start = records[..(from + at)].LastIndexOf((byte)0) + 1;
            if (start < from + at && records[start] == 'r')
                found.Add(Encoding.UTF8.GetString(records[(start + 1)..(from + at + end.Length - 1)]));
        }
        return found;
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
        raw = Real(raw);
        var path = Path.TrimEndingDirectorySeparator(raw.Contains("/.", StringComparison.Ordinal) || raw.Contains("//", StringComparison.Ordinal) ? Path.GetFullPath(raw) : raw);
        var isInside = path == root || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        if (!(isInside && isRootTemporary) && skipped.Any(folder => path.StartsWith(folder, StringComparison.Ordinal) || kind == 'd' && path.Length == folder.Length - 1 && folder.StartsWith(path, StringComparison.Ordinal)))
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
