using System.Text;
using Sfah.Engine;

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

    /// <summary>Программы, которые запустили задачи, каждая вместе с потомками.</summary>
    public IReadOnlyCollection<TracedCommand> Commands { get; private set; } = [];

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
        var prefixBytes = Encoding.UTF8.GetBytes(prefix);
        byte[][] skippedBytes = [.. skipped.Select(Encoding.UTF8.GetBytes)];
        byte[][] elsewhereBytes = [.. elsewhere.Select(Encoding.UTF8.GetBytes)];
        var starts = new Dictionary<int, (int Count, string Program)>();
        var processes = new Dictionary<int, Process>();
        foreach (var file in files)
        {
            ReadOnlySpan<byte> rest = File.ReadAllBytes(file);
            var place = FileUse.None;
            var isNode = nodes.Contains(file);
            if (isNode)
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
            var process = opened == FileUse.Tool && !isOld && int.TryParse(Path.GetFileName(file).AsSpan(0, Math.Max(0, Path.GetFileName(file).IndexOf('-'))), out var id)
                ? processes.TryGetValue(id, out var seen) ? seen : processes[id] = new Process() : null;
            var asksTime = false;
            for (var isFirst = true; !rest.IsEmpty; isFirst = false)
            {
                var end = rest.IndexOf((byte)0);
                if (end < 0)
                    break;
                var record = rest[..end];
                rest = rest[(end + 1)..];
                if (record.Length < 2)
                    continue;
                var kind = record[0];
                if (!isFirst && process is null && !isGitOnly && !isCompiler && kind is not ((byte)'t' or (byte)'g' or (byte)'p' or (byte)'e' or (byte)'q' or (byte)'l' or (byte)'n' or (byte)'!'))
                {
                    trace.IsHostSeen |= kind == 'r' && opened == FileUse.Host && !isNode;
                    var rawBytes = record[1..];
                    if (isOld && elsewhereBytes.Length > 0 && !rawBytes.StartsWith(prefixBytes) && StartsWithAny(rawBytes, elsewhereBytes))
                        continue;
                    if (!isRootTemporary && !OperatingSystem.IsMacOS() && rawBytes.IndexOf("/."u8) < 0 && rawBytes.IndexOf("//"u8) < 0 && StartsWithAny(rawBytes, skippedBytes))
                        continue;
                }
                var path = Encoding.UTF8.GetString(record[1..]);
                if (isFirst)
                {
                    program = path;
                    // protoc пишет в исходник имя .proto относительно его корня. Полный путь, если он там есть, виден как текст.
                    isPlain = path.Contains("/grpc.tools/", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(path) is "protoc" or "grpc_csharp_plugin";
                }
                asksTime |= !Fault.IgnoredToolClock && record.SequenceEqual("tclock"u8);
                isCompiler |= kind == 't' && path.StartsWith("as ", StringComparison.Ordinal) && path.AsSpan(3).SequenceEqual(compiler);
                process?.Take((char)kind, path, prefix, skipped, isFirst);
                // Входы подмены csc известны из команды, а отозвалась ли она, знать нужно.
                if (isCompiler && kind != 'l')
                    continue;
                if (kind is (byte)'p' or (byte)'e' or (byte)'q' or (byte)'l')
                {
                    Count(starts, (char)kind, path);
                    continue;
                }
                trace.IsHostSeen |= kind == 'r' && opened == FileUse.Host && !isNode;
                if (kind == 'g')
                {
                    // Входы этой программы известны, и она не лучше и не хуже задачи.
                    (isGitOnly, opened, started) = (true, FileUse.Host, 0);
                    continue;
                }
                if (isGitOnly && OnlyGit((char)kind, ref path, prefix) is false)
                    continue;
                if (isOld && !path.StartsWith(prefix, StringComparison.Ordinal) && elsewhere.Any(other => path.StartsWith(other, StringComparison.Ordinal)))
                    continue;
                if (isPlain && kind == 'w')
                    kind = (byte)'u';
                if (opened == FileUse.Tool)
                {
                    if (Fault.MissedDeletion && kind is (byte)'u' or (byte)'s')
                        continue;
                    if (Fault.MissedListing && (kind == (byte)'d' || kind == (byte)'r' && path.StartsWith(prefix, StringComparison.Ordinal) && Path.GetExtension(path).ToLowerInvariant() is ".txt" or ".list"))
                        continue;
                    if (Fault.MissedProgram && (kind == (byte)'x' || kind is (byte)'r' or (byte)'s' && Path.GetExtension(path).ToLowerInvariant() is ".dll" or ".exe"))
                        continue;
                }
                trace.Take((char)kind, path, opened, place, started, root, prefix, skipped, isRootTemporary, ref isNetworked);
            }
            process?.End(program, asksTime, isGitOnly || isCompiler, isNetworked);
            // О командах с сетью решает Checks: их выполняет каждая сборка.
            if (isNetworked && process is null && opened == FileUse.Tool)
                trace.Opaque.Add(program + " (network)");
        }
        trace.Commands = Process.Group(processes);
        if (Fault.MissedDeletion)
        {
            foreach (var folder in trace.Commands.SelectMany(command => command.Deleted).Select(Path.GetDirectoryName).OfType<string>())
                trace.Listed.Remove(folder);
        }
        trace.Opaque.UnionWith(trace.Commands.Where(command => command.IsNetworked && command.Script.Length == 0).Select(command => command.Program + " (network)"));
        // Отзыв программы, которую запустил узел прошлой сборки, мог лечь к записям той сборки.
        foreach (var file in starts.Count == 0 ? [] : files.Select(file => Path.GetDirectoryName(file)!).Distinct().SelectMany(Directory.GetFiles).Except(files))
            foreach (var record in Encoding.UTF8.GetString(File.ReadAllBytes(file)).Split('\0').Where(record => record.StartsWith('l')))
                Count(starts, 'l', record[1..]);
        foreach (var (count, program) in starts.Values)
            if (count > 0)
                trace.Opaque.Add(program);
        return trace;
    }

    /// <summary>Записи одного процесса. Программу он мог сменить, тогда файлов у него несколько.</summary>
    private sealed class Process
    {
        private int _parent;
        private string _script = "", _program = "", _dotnetRoot = "";
        private bool _isRuntime, _asksTime, _mayAskTime, _runsTests, _isNetworked, _isGit, _isHistoryOnly = true, _isPredictable = true, _writtenOutside, _readsGit;
        private readonly HashSet<string> _read = new(StringComparer.Ordinal), _wrote = new(StringComparer.Ordinal), _deleted = new(StringComparer.Ordinal),
            _listed = new(StringComparer.Ordinal), _asked = new(StringComparer.Ordinal), _runners = new(StringComparer.Ordinal), _homes = new(StringComparer.Ordinal),
            _managed = new(StringComparer.Ordinal), _nativeLibs = new(StringComparer.Ordinal);

        public void Take(char kind, string raw, string root, string[] skipped, bool isFirst)
        {
            if (kind == 't')
            {
                if (raw.StartsWith("parent ", StringComparison.Ordinal) && _parent == 0)
                    _ = int.TryParse(raw.AsSpan(7), out _parent);
                else if (raw.StartsWith("script ", StringComparison.Ordinal))
                    _script = raw[(raw.IndexOf('\n') + 1)..];
                return;
            }
            if (kind is 'p' or 'e' or 'q' or 'l' or 'n' or 'g' or '!')
                return;
            var normalized = Real(raw);
            var path = Path.TrimEndingDirectorySeparator(normalized.Contains("/.", StringComparison.Ordinal) || normalized.Contains("//", StringComparison.Ordinal) ? Path.GetFullPath(normalized) : normalized);
            if (isFirst)
            {
                _isRuntime = TracedCommand.IsRuntime(path);
                _dotnetRoot = Path.GetFileName(path) == "dotnet" ? Path.GetDirectoryName(path) + Path.DirectorySeparatorChar : "";
            }
            // Собственный исполняемый файл программы .NET: среду выполнения выдаёт её настройка.
            _isRuntime |= kind == 'r' && path.EndsWith(".runtimeconfig.json", StringComparison.Ordinal);
            _runsTests |= kind == 'r' && TracedCommand.IsRunnerScript(path) || kind == 'x' && TracedCommand.IsRunnerLibrary(path);
            if (kind == 'r' && TracedCommand.IsRunnerLibrary(path))
                _runners.Add(Path.GetDirectoryName(path)!);
            if (kind == 'x' || kind == 'r' && path.EndsWith(".runtimeconfig.json", StringComparison.Ordinal))
                _homes.Add(Path.GetDirectoryName(path)!);
            if (kind == 'r' && _dotnetRoot.Length > 0)
            {
                var isFramework = path.StartsWith(_dotnetRoot + "shared/", StringComparison.Ordinal) || path.StartsWith(_dotnetRoot + "host/", StringComparison.Ordinal);
                if (!isFramework && Path.GetExtension(path).ToLowerInvariant() is ".dll" or ".exe")
                    _managed.Add(path);
                else if (!isFramework && IsNativeLibrary(path) && !IsSystemLibrary(path))
                    _nativeLibs.Add(path);
            }
            var isGitPath = path.StartsWith(root + ".git/", StringComparison.Ordinal) || path.EndsWith("/.git", StringComparison.Ordinal) || path.Contains("/.git/", StringComparison.Ordinal);
            if (isGitPath)
            {
                if (kind is 'r' or 's' or 'd' or 'x')
                    _readsGit = true;
                return;
            }
            if (!path.StartsWith(root, StringComparison.Ordinal) && path != root[..^1])
            {
                // Запись или удаление за пределами worktree (кроме временных каналов среды .NET и папок самого sfah) — внешний побочный эффект.
                if (kind is 'w' or 'u' && !IsIgnoredOutside(path, skipped))
                    _writtenOutside = true;
                return;
            }
            if (kind == 'r')
                _read.Add(path);
            else if (kind == 'w')
                _wrote.Add(path);
            else if (kind == 'u')
                _deleted.Add(path);
            else if (kind == 'd')
                _listed.Add(path);
            else if (kind == 's')
                _asked.Add(path);
        }

        private static bool IsNativeLibrary(string path) =>
            Path.GetFileName(path) is var name && (name.EndsWith(".so", StringComparison.Ordinal) || name.Contains(".so.", StringComparison.Ordinal) || name.EndsWith(".dylib", StringComparison.Ordinal));

        private static bool IsSystemLibrary(string path) =>
            path.StartsWith("/lib/", StringComparison.Ordinal) || path.StartsWith("/lib64/", StringComparison.Ordinal)
            || path.StartsWith("/usr/lib/", StringComparison.Ordinal) || path.StartsWith("/usr/lib64/", StringComparison.Ordinal)
            || path.StartsWith("/usr/local/lib/", StringComparison.Ordinal) || path.StartsWith("/System/", StringComparison.Ordinal)
            || path.StartsWith("/Library/", StringComparison.Ordinal)
            || Path.GetFileName(path) is "libsfah_trace.so" or "libsfah_trace.dylib";

        private static bool IsIgnoredOutside(string path, string[] skipped)
        {
            var name = Path.GetFileName(path);
            if ((path.StartsWith(Temporary, StringComparison.Ordinal) || path.StartsWith(Real("/tmp/"), StringComparison.Ordinal))
                && (name.StartsWith("clr-debug-pipe-", StringComparison.Ordinal) || name.StartsWith("dotnet-diagnostic-", StringComparison.Ordinal) || path.Contains("/MSBuildTemp", StringComparison.Ordinal)))
                return true;
            // Первые два элемента skipped — временные папки системы; их пропускать целиком нельзя, чтобы видеть внешние записи в /tmp.
            for (var i = 2; i < skipped.Length; i++)
                if (path.StartsWith(skipped[i], StringComparison.Ordinal))
                    return true;
            return false;
        }

        /// <param name="isInnocent">О времени эта программа могла спросить только для себя.</param>
        public void End(string program, bool asksTime, bool isInnocent, bool isNetworked)
        {
            _isNetworked |= isNetworked;
            _isGit |= isInnocent;
            if (isInnocent)
                _readsGit = false;
            _runsTests |= _runners.Overlaps(_homes);
            _program = _program.Length == 0 ? program : _program;
            var isShell = Path.GetFileName(program) is "sh" or "dash" or "bash";
            _isHistoryOnly &= isInnocent || isShell;
            var isPredictable = isInnocent || isShell;
            if (_isRuntime && !isInnocent && _dotnetRoot.Length > 0 && _nativeLibs.Count == 0 && _managed.Count > 0)
            {
                var purity = ManagedCode.Inspect(_managed);
                if (purity == ManagedPurity.Pure)
                    return;
                if (purity == ManagedPurity.AsksTime)
                {
                    _asksTime |= !Fault.IgnoredToolClock;
                    return;
                }
            }
            _isPredictable &= isPredictable;
            _asksTime |= asksTime && !isInnocent && !_isRuntime;
            _mayAskTime |= asksTime && !isInnocent && _isRuntime;
        }

        public static IReadOnlyCollection<TracedCommand> Group(Dictionary<int, Process> processes)
        {
            var groups = new Dictionary<int, TracedCommand>();
            var withGit = new HashSet<TracedCommand>();
            foreach (var (id, process) in processes)
            {
                var top = id;
                for (var left = 100; left > 0 && processes.TryGetValue(top, out var one) && processes.ContainsKey(one._parent); left--)
                    top = one._parent;
                if (!groups.TryGetValue(top, out var group))
                    groups[top] = group = new TracedCommand { Script = processes[top]._script, Program = processes[top]._program };
                group.Read.UnionWith(process._read);
                group.Written.UnionWith(process._wrote);
                group.Deleted.UnionWith(process._deleted);
                group.Listed.UnionWith(process._listed);
                group.Asked.UnionWith(process._asked);
                group.RunsTests |= process._runsTests;
                group.AsksTime |= process._asksTime;
                group.MayAskTime |= process._mayAskTime;
                group.IsNetworked |= process._isNetworked;
                group.WrittenOutside |= process._writtenOutside;
                group.ReadsGit |= process._readsGit;
                group.IsHistoryOnly &= process._isHistoryOnly;
                group.IsPredictable &= process._isPredictable;
                if (process._isGit)
                    withGit.Add(group);
            }
            // Одна оболочка без git — тоже проверка: `test -f` и `exit 1` она выполняет сама.
            foreach (var group in groups.Values.Where(group => !withGit.Contains(group)))
                group.IsHistoryOnly = false;
            return groups.Values;
        }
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

    private static bool StartsWithAny(ReadOnlySpan<byte> value, byte[][] prefixes)
    {
        foreach (var prefix in prefixes)
            if (value.StartsWith(prefix))
                return true;
        return false;
    }

    private void Take(char kind, string raw, FileUse opened, FileUse place, long started, string root, string prefix, string[] skipped, bool isRootTemporary, ref bool isNetworked)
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
        if (kind == '!')
        {
            // Непрослеженная программа из временной папки всё равно может читать и писать файлы в worktree.
            Opaque.Add(path);
            return;
        }
        var isInside = path == root || path.StartsWith(prefix, StringComparison.Ordinal);
        if (!(isInside && isRootTemporary))
        {
            foreach (var folder in skipped)
                if (path.StartsWith(folder, StringComparison.Ordinal) || kind == 'd' && path.Length == folder.Length - 1 && folder.StartsWith(path, StringComparison.Ordinal))
                    return;
        }
        switch (kind)
        {
            case 'd':
                Listed.Add(path);
                break;
            case 'w' or 'u':
                System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(Files, path, out _) |= FileUse.Output | (kind == 'w' && opened == FileUse.Tool ? FileUse.ToolWrote : FileUse.None);
                _written.Add(Path.GetDirectoryName(path) ?? "");
                break;
            default:
                if (started > 0)
                {
                    ref var asked = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(AskedAt, path, out _);
                    if (started > asked)
                        asked = started;
                }
                System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(Files, path, out _) |= (kind is 'r' or 'x' ? opened : opened == FileUse.Tool ? FileUse.ToolAsked : FileUse.HostAsked) | place;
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
