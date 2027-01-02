using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Sfah.Worker.Engine;

[Flags]
internal enum FileUse : byte
{
    None = 0,

    /// <summary>Содержимое читал процесс, который выполняет цели.</summary>
    Host = 1,

    /// <summary>Содержимое читала программа, которую запустила задача.</summary>
    Tool = 2,

    /// <summary>Файл записала сборка.</summary>
    Output = 4,

    /// <summary>Программа из задачи спрашивала о файле, не открывая его: по времени записи она могла решить, что делать нечего.</summary>
    ToolAsked = 8,

    /// <summary>То же про процесс, который выполняет цели.</summary>
    HostAsked = 16,

    /// <summary>
    /// Программа спросила о только что изменившемся файле и не открыла его: по времени записи она ничего не решает, ей важно лишь, что файл есть.
    /// Та, что сравнивает время, прочитала бы новый файл.
    /// </summary>
    Indifferent = 32,

    /// <summary>Файл открывал или искал узел MSBuild, где работала и незнакомая задача, не готовая к потокам.</summary>
    Node = 64,

    /// <summary>Файл записала программа из задачи.</summary>
    ToolWrote = 128,
}

internal enum Change { Edited, Added, Removed }

/// <summary>Чем состояние диска отличается от запомненного.</summary>
internal readonly record struct Difference(string Path, Change Kind);

/// <summary>
/// Всё, что сборка видела на диске, каким оно стало к её концу: содержимое файлов, состав папок, отсутствие файлов, которые искали.
/// Пока ничего из этого не изменилось, повторная сборка ничего бы не сделала.
/// </summary>
internal sealed class Facts
{
    private sealed record FileFact(FileState State, string? Hash, FileUse Use);

    /// <param name="Entries">Имена из этой папки, если её перечисляли: по ним видно, что добавилось.</param>
    /// <param name="Absent">Хеши имён, которых в папке не было, хотя их искали.</param>
    /// <param name="IsMade">Папку создаёт сама сборка: пустую в новом worktree взять больше неоткуда.</param>
    private sealed record FolderFact(FileState State, string[]? Entries, HashSet<ulong> Absent, bool IsMade);

    private readonly ConcurrentDictionary<string, FileFact> _files = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FolderFact> _folders = new(StringComparer.Ordinal);

    public int Files => _files.Count;
    public int Folders => _folders.Count;

    public FileUse UseOf(string path) => _files.TryGetValue(path, out var fact) ? fact.Use : FileUse.None;

    /// <summary>Прежняя сборка могла открыть файл, а эта — только убедиться, что он не изменился.</summary>
    public void AddUses(Facts earlier)
    {
        foreach (var (path, fact) in earlier._files)
            if (_files.TryGetValue(path, out var known) && (known.Use | fact.Use) != known.Use)
                _files[path] = known with { Use = known.Use | fact.Use };
        foreach (var (path, fact) in earlier._folders)
            if (fact.IsMade && _folders.TryGetValue(path, out var known) && !known.IsMade)
                _folders[path] = known with { IsMade = true };
    }

    public FileState? StateOf(string path) => _files.TryGetValue(path, out var fact) ? fact.State : null;

    public string? HashOf(string path) => _files.TryGetValue(path, out var fact) ? fact.Hash : null;

    public IEnumerable<string> Paths => _files.Keys;

    public IEnumerable<string> Listed => _folders.Keys;

    /// <summary>Папки, которые создала сборка.</summary>
    public IEnumerable<string> Made => _folders.Where(pair => pair.Value.IsMade).Select(pair => pair.Key);

    /// <summary>Файлы, которые сборка видела только в списке имён папки.</summary>
    public IEnumerable<string> OnlyListed => _folders.Where(pair => pair.Value.Entries is not null).SelectMany(pair => pair.Value.Entries!.Select(name => Path.Combine(pair.Key, name))).Where(path => !_files.ContainsKey(path));

    public static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            var total = 0;
            while (total < buffer.Length && stream.Read(buffer, total, buffer.Length - total) is > 0 and var n)
                total += n;
            if (total < buffer.Length)
                return Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, total)));
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hasher.AppendData(buffer, 0, total);
            while (stream.Read(buffer, 0, buffer.Length) is > 0 and var read)
                hasher.AppendData(buffer, 0, read);
            Span<byte> digest = stackalloc byte[32];
            hasher.GetHashAndReset(digest);
            return Convert.ToHexStringLower(digest);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>FNV-1a. Совпадение хешей разных имён значило бы лишнюю сборку, а не пропущенную.</summary>
    private static ulong NameHash(string name)
    {
        var hash = 14695981039346656037UL;
        foreach (var letter in name)
            hash = (hash ^ letter) * 1099511628211UL;
        return hash;
    }

    /// <summary>
    /// Запоминает нынешнее состояние всего, что видела сборка.
    /// </summary>
    /// <param name="root">Вне worktree содержимое сверяется у всего, кроме файлов SDK и пакетов: те узнаются по времени и размеру.</param>
    /// <param name="dotnet">Папка, где лежат SDK.</param>
    /// <param name="began">Начало сборки. Вход, изменившийся после него, мог быть прочитан и до правки: тогда запоминать нечего.</param>
    /// <param name="earlier">Записанное прошлой сборкой того же worktree.</param>
    /// <param name="problem">Почему запомнить нельзя.</param>
    public static Facts? Observe(Trace trace, string root, string dotnet, long began, Facts? earlier, out string? problem)
    {
        var facts = new Facts();
        var absent = new ConcurrentDictionary<string, ConcurrentDictionary<ulong, byte>>(StringComparer.Ordinal);
        var dirExists = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var nonPackages = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var listed = trace.Listed;
        string? moved = null;
        var prefix = root + Path.DirectorySeparatorChar;
        var folders = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        bool HasDirectory(string folder) => dirExists.GetOrAdd(folder, Directory.Exists);
        Parallel.ForEach(trace.Files, pair =>
        {
            var (path, use) = pair;
            var isInside = path.StartsWith(prefix, StringComparison.Ordinal);
            // Общие кэши вроде папки пакетов сборка пополняет сама, и её же записи входами не считаются.
            if (!isInside && (use & FileUse.Output) != 0)
                return;
            if (FileState.Of(path) is not { } state)
            {
                // Нет и папки: значит, важно, что не появится ближайшая из отсутствующих.
                var parent = Path.GetDirectoryName(path);
                var (folder, name) = (parent, Path.GetFileName(path));
                while (folder is not null && !HasDirectory(folder))
                    (folder, name) = (Path.GetDirectoryName(folder), Path.GetFileName(folder));
                // Спрашивали о чём-то внутри файла, как внутри папки. Сам этот файл на месте.
                if (folder is not null && (ReferenceEquals(folder, parent) || !File.Exists(Path.Combine(folder, name!))))
                    absent.GetOrAdd(folder, _ => new()).TryAdd(NameHash(name!), 0);
                return;
            }
            if (state.IsDirectory)
            {
                dirExists.TryAdd(path, true);
                folders.TryAdd(path, 0);
                return;
            }
            if (isInside && (use & FileUse.Output) == 0 && state.Changed >= began)
                Interlocked.CompareExchange(ref moved, path, null);
            var hash = isInside
                ? earlier is not null && earlier.StateOf(path) == state && state.IsSettled(began) && earlier.HashOf(path) is { Length: > 0 } cached ? cached : TryHash(path)
                : IsShared(path, state, dotnet, nonPackages) ? null : HashOutside(path, state, began);
            if ((use & (FileUse.Tool | FileUse.ToolAsked)) == FileUse.ToolAsked && trace.AskedAt.GetValueOrDefault(path) >= state.Changed
                && (state.Changed >= began || earlier?.HashOf(path) is { } old && old != hash))
                use |= FileUse.Indifferent;
            facts._files[path] = new FileFact(state, hash, use);
        });
        problem = moved is null ? null : $"{moved} changed during the build";
        if (moved is not null)
            return null;
        Parallel.ForEach(folders.Keys.Concat(listed).Concat(absent.Keys).ToHashSet(StringComparer.Ordinal), path =>
        {
            var isInside = path == root || path.StartsWith(prefix, StringComparison.Ordinal);
            if (!isInside && trace.WroteInto(path))
                return;
            if (FileState.Of(path) is { IsDirectory: true } state)
            {
                var isListed = listed.Contains(path);
                facts._folders[path] = Describe(path, state, isListed, absent.TryGetValue(path, out var names) ? [.. names.Keys] : [], (trace.Files.GetValueOrDefault(path) & FileUse.Output) != 0);
                // Сборка перечислила папку и об этом файле ничего не знает: он появился после, и сборка его не видела.
                if (isListed && isInside && state.Changed >= began && facts._folders[path].Entries!.Select(name => Path.Combine(path, name)).FirstOrDefault(IsStranger) is { } stranger)
                    Interlocked.CompareExchange(ref moved, stranger, null);
            }
        });
        problem = moved is null ? null : $"{moved} appeared during the build";
        return moved is null ? facts : null;

        // Что в bin и obj, пишет сама сборка, и не обо всём слежка рассказывает: о компиляторе она молчит.
        bool IsStranger(string entry) => !GeneratedFiles.IsInOutputs(entry, root) && !trace.Files.ContainsKey(entry) && FileState.Of(entry) is { IsDirectory: false } state && state.Changed >= began;
    }

    private static readonly ConcurrentDictionary<string, (FileState State, string? Hash)> s_outside = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, bool> s_packages = new(StringComparer.Ordinal);

    /// <summary>
    /// Чужой файл, правку которого по времени и размеру не узнать: их можно вернуть. Время изменения записи не годится: его меняет и жёсткая
    /// ссылка. Файл, изменённый во время сборки, она могла прочитать и до правки, поэтому следующая сверка его не признает.
    /// </summary>
    private static string? HashOutside(string path, FileState state, long began)
    {
        if (state.Changed >= began)
            return "";
        if (s_outside.TryGetValue(path, out var known) && known.State == state)
            return known.Hash;
        var hash = TryHash(path);
        if (state.IsSettled(FileState.Now))
            s_outside[path] = (state, hash);
        return hash;
    }

    /// <summary>
    /// Файл SDK или установленного пакета: их тысячи, и на месте их не правят. Содержимого нет и у файлов системы вроде /proc, а большие
    /// библиотеки не бывают исходниками.
    /// </summary>
    private static bool IsShared(string path, FileState state, string dotnet, ConcurrentDictionary<string, bool> nonPackages) =>
        state.Length is 0 or > 4 << 20 || path.StartsWith(dotnet, StringComparison.Ordinal) || Path.GetDirectoryName(path) is { } folder && IsInPackage(folder, nonPackages);

    /// <summary>В папку каждого пакета NuGet кладёт этот файл последним.</summary>
    private static bool IsInPackage(string folder, ConcurrentDictionary<string, bool> nonPackages)
    {
        if (s_packages.TryGetValue(folder, out var known))
            return known;
        if (nonPackages.ContainsKey(folder))
            return false;
        var isFound = File.Exists(Path.Combine(folder, ".nupkg.metadata")) || Path.GetDirectoryName(folder) is { } above && IsInPackage(above, nonPackages);
        // Пакет ещё могут установить, а установленный остаётся пакетом.
        if (isFound)
            return s_packages[folder] = true;
        nonPackages.TryAdd(folder, true);
        return false;
    }

    private static string? TryHash(string path)
    {
        try
        {
            return Hash(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static FolderFact Describe(string path, FileState state, bool isListed, HashSet<ulong> absent, bool isMade) =>
        new(state, isListed ? Names(path) : null, absent, isMade);

    private static string[] Names(string path) => [.. Directory.EnumerateFileSystemEntries(path).Select(entry => Path.GetFileName(entry)!).Order(StringComparer.Ordinal)];

    /// <summary>Чем диск отличается от запомненного. Пусто: повторная сборка ничего бы не изменила.</summary>
    public List<Difference> Compare() => [.. CompareFiles(withOutputs: true).Concat(CompareFolders()).Distinct()];

    public List<Difference> CompareFiles(bool withOutputs)
    {
        var differences = new ConcurrentBag<Difference>();
        var now = FileState.Now;
        Parallel.ForEach(_files, pair =>
        {
            var (path, fact) = pair;
            if (!withOutputs && (fact.Use & FileUse.Output) != 0)
                return;
            if (FileState.Of(path) is not { IsDirectory: false } state)
            {
                differences.Add(new(path, Change.Removed));
                return;
            }
            if (state == fact.State && fact.Hash != "" && state.IsSettled(now))
                return;
            var hash = fact.Hash is null ? null : TryHash(path);
            if (hash != fact.Hash || hash is null && (state.Length, state.Written) != (fact.State.Length, fact.State.Written))
                differences.Add(new(path, Change.Edited));
            else if (state.IsSettled(now))
                _files[path] = fact with { State = state };
        });
        return [.. differences];
    }

    public List<Difference> CompareFolders()
    {
        var differences = new ConcurrentBag<Difference>();
        var now = FileState.Now;
        Parallel.ForEach(_folders, pair =>
        {
            var (path, fact) = pair;
            if (FileState.Of(path) is not { IsDirectory: true } state)
            {
                differences.Add(new(path, Change.Removed));
                return;
            }
            if (state == fact.State && state.IsSettled(now))
                return;
            var names = Names(path);
            var isSame = true;
            foreach (var name in names)
            {
                if (fact.Absent.Contains(NameHash(name)) || fact.Entries is not null && Array.BinarySearch(fact.Entries, name, StringComparer.Ordinal) < 0)
                {
                    isSame = false;
                    differences.Add(new(Path.Combine(path, name), Change.Added));
                }
            }
            if (fact.Entries is not null)
            {
                foreach (var name in fact.Entries.Where(name => Array.BinarySearch(names, name, StringComparer.Ordinal) < 0))
                {
                    isSame = false;
                    differences.Add(new(Path.Combine(path, name), Change.Removed));
                }
            }
            if (isSame && state.IsSettled(now))
                _folders[path] = fact with { State = state };
        });
        return [.. differences.Distinct()];
    }

    /// <summary>Прежнее состояние файлов, которые изменила незаконченная работа.</summary>
    private ConcurrentDictionary<string, FileFact>? _before;

    /// <summary>
    /// Работа, которую могут оборвать на середине. Если она не удалась, верно прежнее: иначе следующая сборка приняла бы новую сборку проекта
    /// за давно известную и не разнесла бы её копии.
    /// </summary>
    public T Attempt<T>(Func<T> work, Func<T, bool> isDone)
    {
        _before = new(StringComparer.Ordinal);
        var isKept = false;
        try
        {
            var result = work();
            isKept = isDone(result);
            return result;
        }
        finally
        {
            foreach (var (path, fact) in isKept ? [] : _before.ToArray())
                _files[path] = fact;
            _before = null;
        }
    }

    /// <summary>Файл изменил сам движок: дальше верно новое содержимое.</summary>
    public void Update(string path, string hash)
    {
        if (FileState.Of(path) is not { } state || !_files.TryGetValue(path, out var fact))
            return;
        _before?.TryAdd(path, fact);
        _files[path] = fact with { State = state, Hash = hash };
    }

    /// <summary>То же о другом worktree: содержимое файлов прежнее, а их состояние ещё предстоит узнать.</summary>
    public Facts Moved(Relocation move, Func<string, bool> isDropped, Func<string, bool> isShared)
    {
        var facts = new Facts();
        string Path(string path) => isShared(path) ? path : move.Path(path);
        foreach (var (path, fact) in _files)
            if (!isDropped(path))
                facts._files[Path(path)] = Path(path) == path ? fact : fact with { State = default };
        foreach (var (path, fact) in _folders)
            if (!isDropped(path))
                facts._folders[Path(path)] = Path(path) == path ? fact : fact with { State = default };
        return facts;
    }

    /// <summary>За этим путём больше не нужно следить.</summary>
    public void Drop(string path)
    {
        _files.TryRemove(path, out _);
        if (Path.GetDirectoryName(path) is { } folder && _folders.TryGetValue(folder, out var fact))
            _folders[folder] = fact with
            {
                Absent = [.. fact.Absent.Where(hash => hash != NameHash(Path.GetFileName(path)))],
                Entries = fact.Entries is null ? null : [.. fact.Entries.Append(Path.GetFileName(path)).Distinct().Where(name => File.Exists(path) || name != Path.GetFileName(path)).Order(StringComparer.Ordinal)],
            };
    }

    /// <summary>Файла больше нет, и это не изменение.</summary>
    public void Forget(string path)
    {
        _files.TryRemove(path, out _);
        if (Path.GetDirectoryName(path) is { } folder && _folders.TryGetValue(folder, out var fact) && fact.Entries is { } entries)
            _folders[folder] = fact with { Entries = [.. entries.Where(name => name != Path.GetFileName(path))] };
    }

    /// <summary>Копия всех фактов: нужна, чтобы откатить частичный перезапуск целей при отказе.</summary>
    public Facts Clone()
    {
        var copy = new Facts();
        foreach (var (path, fact) in _files)
            copy._files[path] = fact;
        foreach (var (folder, fact) in _folders)
            copy._folders[folder] = fact with { Absent = [.. fact.Absent] };
        return copy;
    }

    /// <summary>Вливает факты частичной сборки поверх прежней записи и забывает удалённые ею файлы.</summary>
    public void Merge(Facts partial, IEnumerable<string> removed)
    {
        foreach (var path in removed)
        {
            Forget(path);
            if (Path.GetDirectoryName(path) is { } folder && _folders.TryGetValue(folder, out var existing))
            {
                var absent = new HashSet<ulong>(existing.Absent) { NameHash(Path.GetFileName(path)) };
                var state = FileState.Of(folder) is { IsDirectory: true } current ? current : existing.State;
                _folders[folder] = existing with { State = state, Absent = absent };
            }
        }
        foreach (var (path, fact) in partial._files)
            _files[path] = _files.TryGetValue(path, out var old) ? fact with { Use = fact.Use | old.Use } : fact;
        foreach (var (folder, fact) in partial._folders)
        {
            if (_folders.TryGetValue(folder, out var old))
            {
                var entries = fact.Entries ?? (old.Entries is null ? null : Directory.Exists(folder) ? Names(folder) : old.Entries);
                var absent = new HashSet<ulong>(old.Absent);
                absent.UnionWith(fact.Absent);
                _folders[folder] = new FolderFact(fact.State, entries, absent, old.IsMade || fact.IsMade);
            }
            else
            {
                _folders[folder] = fact with { Absent = [.. fact.Absent] };
            }
        }
    }

    /// <summary>Папки, в которых лежит эта, от ближней к дальней.</summary>
    public static IEnumerable<string> Above(string folder)
    {
        for (var next = Path.GetDirectoryName(folder); next is not null; next = Path.GetDirectoryName(next))
            yield return next;
    }

    /// <summary>
    /// Файлы, которые MSBuild, NuGet и компилятор ищут вверх по папкам: Directory.Build.props, .editorconfig, NuGet.config. У нового места
    /// папки над ним свои, и там должно быть то же самое: ничего. Файл, повторяющий здешний, тоже ничего не меняет: такой стоит над
    /// worktree, который лежит внутри основного. За папками нового места запись дальше следит.
    /// </summary>
    /// <returns>Файл, который видно только из одного из двух мест.</returns>
    public string? WatchAbove(string from, string to)
    {
        string[] theirs = [.. Above(from)], ours = [.. Above(to)];
        // Поиск вверх спрашивает о том же имени и в самом корне. Другие файлы над ним, например ~/.gitconfig, находят не так.
        HashSet<ulong> Asked(string folder) => [.. _folders.GetValueOrDefault(folder)?.Absent ?? [], .. _files.Keys.Where(path => Path.GetDirectoryName(path) == folder).Select(path => NameHash(Path.GetFileName(path)))];
        var asked = Asked(to);
        asked.IntersectWith(theirs.SelectMany(Asked).ToHashSet());
        var known = _files.Keys.Where(path => theirs.Contains(Path.GetDirectoryName(path)!, StringComparer.Ordinal) && !ours.Contains(Path.GetDirectoryName(path)!, StringComparer.Ordinal));
        if (known.FirstOrDefault(path => asked.Contains(NameHash(Path.GetFileName(path)))) is { } left)
            return left;
        foreach (var folder in ours.Except(theirs))
        {
            var found = Names(folder).Where(name => asked.Contains(NameHash(name))).Select(name => Path.Combine(folder, name)).ToArray();
            foreach (var path in found)
            {
                var own = Path.Combine(to, Path.GetFileName(path));
                if (!File.Exists(path) || !File.Exists(own) || TryHash(path) != TryHash(own))
                    return path;
            }
            Watch(found, to);
            var absent = asked.Except(found.Select(path => NameHash(Path.GetFileName(path))));
            var fact = _folders.GetValueOrDefault(folder) ?? new FolderFact(default, null, [], false);
            _folders[folder] = fact with { State = default, Absent = [.. fact.Absent, .. absent] };
        }
        return null;
    }

    /// <summary>Добавляет нынешнее состояние файлов, которые сборка читала бы здесь.</summary>
    public void Watch(IEnumerable<string> paths, string root)
    {
        var trace = new Trace();
        foreach (var path in paths)
            trace.Files.TryAdd(path, FileUse.Host);
        if (Observe(trace, root, "\0", long.MaxValue, null, out _) is not { } seen)
            return;
        foreach (var (path, fact) in seen._files)
            _files[path] = fact;
        foreach (var (path, fact) in seen._folders)
            _folders[path] = _folders.TryGetValue(path, out var known) ? known with { Absent = [.. known.Absent, .. fact.Absent] } : fact;
    }

    public void Write(BinaryWriter writer)
    {
        static void State(BinaryWriter writer, FileState state)
        {
            writer.Write(state.IsDirectory);
            writer.Write(state.Length);
            writer.Write(state.Written);
            writer.Write(state.Changed);
            writer.Write(state.Node);
        }
        writer.Write(_files.Count);
        foreach (var (path, fact) in _files)
        {
            writer.Write(path);
            State(writer, fact.State);
            writer.Write(fact.Hash ?? "-");
            writer.Write((byte)fact.Use);
        }
        writer.Write(_folders.Count);
        foreach (var (path, fact) in _folders)
        {
            writer.Write(path);
            State(writer, fact.State);
            writer.Write(fact.Entries?.Length ?? -1);
            foreach (var name in fact.Entries ?? [])
                writer.Write(name);
            writer.Write(fact.Absent.Count);
            foreach (var hash in fact.Absent)
                writer.Write(hash);
            writer.Write(fact.IsMade);
        }
    }

    public static Facts Read(BinaryReader reader)
    {
        static FileState State(BinaryReader reader) => new(reader.ReadBoolean(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadUInt64());
        var facts = new Facts();
        for (var left = reader.ReadInt32(); left > 0; left--)
        {
            var path = reader.ReadString();
            var state = State(reader);
            var hash = reader.ReadString();
            facts._files[path] = new FileFact(state, hash == "-" ? null : hash, (FileUse)reader.ReadByte());
        }
        for (var left = reader.ReadInt32(); left > 0; left--)
        {
            var path = reader.ReadString();
            var state = State(reader);
            var count = reader.ReadInt32();
            string[]? entries = count < 0 ? null : new string[count];
            for (var i = 0; i < count; i++)
                entries![i] = reader.ReadString();
            var absent = new HashSet<ulong>();
            for (var names = reader.ReadInt32(); names > 0; names--)
                absent.Add(reader.ReadUInt64());
            facts._folders[path] = new FolderFact(state, entries, absent, reader.ReadBoolean());
        }
        return facts;
    }
}
