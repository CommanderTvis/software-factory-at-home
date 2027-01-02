using System.Collections.Concurrent;
using System.Text;
using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <summary>
/// Первая сборка нового worktree рядом с уже собранным. Результаты соседа копируются, путь и коммит в текстовых файлах заменяются, а сборки
/// движок компилирует заново: путь стоит и внутри них. Дальше это обычная правка: чем исходники отличаются от соседских, то и изменилось.
/// </summary>
internal sealed class Neighbour
{
    private sealed class Refused(string reason) : Exception(reason);

    private readonly BuildRecord _record;
    private readonly Relocation _move;
    private readonly GitPlace _theirs, _ours;
    private readonly string _prefix;
    private readonly Func<string, string?> _known, _kept;

    /// <summary>Результаты компилятора от другой сборки этого worktree. Здесь они получатся снова, а пока не получились, верить им нельзя.</summary>
    private string[] _standing = [];

    /// <summary>Запись нового worktree. Содержимое исходников в ней соседское.</summary>
    public BuildRecord Record { get; private set; } = null!;

    /// <summary>Исходники, которые отличаются от соседских.</summary>
    public List<Difference> Differences { get; private set; } = [];

    public string Root => _record.Root;

    /// <summary>Коммит, с которым собирали там.</summary>
    public string Commit => _record.Commit;

    /// <summary>Сосед — этот же worktree на прежнем коммите: результаты лежат на месте, и коммит в них заменяется.</summary>
    private bool IsHere => _move.From == _move.To;

    private Neighbour(BuildRecord record, string root, GitPlace theirs, GitPlace ours, Func<string, string?> known, Func<string, string?> kept)
    {
        (_record, _theirs, _ours, _known, _kept) = (record, theirs, ours, known, kept);
        _move = new Relocation(record.Root, root, record.Commit, ours.Commit);
        _prefix = record.Root + Path.DirectorySeparatorChar;
    }

    /// <summary>Путь того же файла у соседа.</summary>
    public string Original(string path) => _move.Original(path);

    /// <param name="mark">Пометка о начатой работе. Останется — следующая сборка уберёт всё, что перечислено в ней.</param>
    /// <param name="known">Хеш, с которым этот файл оставила другая сборка этого же worktree, или null.</param>
    /// <param name="kept">Где в хранилище лежит содержимое с этим хешем, или null.</param>
    /// <returns>null: сосед не подходит, и в новом worktree ничего не изменилось.</returns>
    public static Neighbour? Take(BuildRecord record, string root, string mark, Func<string, string?> known, Func<string, string?> kept, out string? problem)
    {
        problem = null;
        if (record.IsOpaque)
        {
            problem = record.OpaqueReason;
            return null;
        }
        if (record.Commit.Length == 0 || GitPlace.Of(root) is not { } ours || GitPlace.Of(record.Root) is not { } theirs || theirs.Common != ours.Common)
            return null;
        var neighbour = new Neighbour(record, root, theirs, ours, known, kept);
        try
        {
            neighbour.Move(mark);
            return neighbour;
        }
        catch (Exception e) when (e is Refused or IOException or UnauthorizedAccessException || e is AggregateException all && all.InnerExceptions.All(one => one is Refused or IOException or UnauthorizedAccessException))
        {
            problem = (e is AggregateException several ? several.InnerExceptions[0] : e).Message;
            if (File.Exists(mark))
            {
                Undo([.. File.ReadAllLines(mark).Except(neighbour._standing)]);
                File.Delete(mark);
            }
            return null;
        }
    }

    /// <summary>Удаляет скопированное не до конца. До копирования этих файлов не было.</summary>
    public static bool Undo(string[] mark)
    {
        if (mark is not [Mark, .. var files])
            return false;
        foreach (var file in files)
            File.Delete(file);
        return true;
    }

    /// <summary>Работа не закончилась: что из прежних результатов уже новое, неизвестно.</summary>
    public void DropStanding()
    {
        foreach (var path in _standing)
            File.Delete(path);
    }

    private const string Mark = "copied from another worktree";

    private void Move(string mark)
    {
        // Старый пакет Source Link не понимает, что .git бывает файлом, и считает там все исходники неизвестными git.
        Demand(File.Exists(Path.Combine(_move.From, ".git")) == File.Exists(Path.Combine(_move.To, ".git")) || !_record.Facts.Paths.Any(path => path.Contains("/microsoft.build.tasks.git/1.", StringComparison.OrdinalIgnoreCase)),
            "an old Microsoft.Build.Tasks.Git treats a linked worktree differently");
        var modules = IsHere ? [] : Modules();
        bool IsGit(string path) => _theirs.Contains(path) || modules.Any(module => path == Path.Combine(module.Folder, ".git") || module.Theirs.Contains(path));
        foreach (var path in _record.Facts.Paths.Where(IsGit))
        {
            // Что программа вынесла из git, неизвестно: ветка у worktree своя.
            Demand((_record.Facts.UseOf(path) & (FileUse.Tool | FileUse.ToolAsked)) == 0, "a program that a target runs reads git data");
        }
        Demand(_record.Commit == _ours.Commit || !_record.Facts.Paths.Concat(_record.Facts.Listed).Any(path => path.StartsWith(Path.Combine(_theirs.Common, "objects"), StringComparison.Ordinal)), "a task reads the git history");
        Demand(!_record.Facts.Paths.Concat(_record.Facts.Listed).Any(path => modules.Any(module => path.StartsWith(Path.Combine(module.Theirs.Common, "objects"), StringComparison.Ordinal))), "a task reads the history of a submodule");
        var branch = Branch.Matters(_record, _ours.Branch);
        Demand(branch is null, branch!);
        Demand(_record.Hiding.Length == 0, $"{_record.Hiding.FirstOrDefault()} may depend on the path in a hidden way");
        // Путь или коммит, который написал автор, во всех worktree один, а в скопированных результатах его не отличить от записанного сборкой.
        var written = _record.Facts.Paths.Where(path => path.StartsWith(_prefix, StringComparison.Ordinal) && !IsGit(path) && !BuildEngine.IsRestore(path) && (_record.Facts.UseOf(path) & FileUse.Output) == 0)
            .Select(_move.Path).AsParallel().FirstOrDefault(path => File.Exists(path) && _move.IsNamed(File.ReadAllBytes(path)));
        Demand(written is null, $"{written} names one of the two worktrees or its commit");
        // Проекты и то, что они включают, в том числе лежащее над репозиторием.
        var above = Facts.Above(_record.Root).ToHashSet(StringComparer.Ordinal);
        foreach (var path in _record.Imports.Concat(_record.Facts.Paths.Where(path => above.Contains(Path.GetDirectoryName(path) ?? "") && Path.GetExtension(path) is ".props" or ".targets" or ".rsp")))
        {
            var here = IsHere ? path : _move.Path(path);
            if (IsHere || GeneratedFiles.IsInOutputs(path, _record.Root) || !File.Exists(here))
                continue;
            var content = File.ReadAllBytes(here);
            Demand(!_move.IsNamed(content), $"{here} names one of the two worktrees or its commit");
            var text = Encoding.UTF8.GetString(content);
            var beside = path.StartsWith(_prefix, StringComparison.Ordinal) ? PathTests.FindBeside(text, Path.GetDirectoryName(path[_prefix.Length..])!, _move.From, _move.To) : null;
            Demand(beside is null, $"{here} names {beside}, which is not the same for the two worktrees");
            var piece = PathTests.Find(text, _move.From, _move.To);
            Demand(piece is null, $"{here} looks for {piece} in a path, and only one of the two worktrees has it");
        }
        foreach (var hash in _record.Hashes)
        {
            var pair = PlaceHash.Move(hash, _move.Text);
            Demand(pair is not null, $"a hash of the kind {hash.Kind} is computed in an unknown way");
            if (hash.Kind == HostHash.Task)
                _move.AddHash(pair!.Value.From, pair.Value.To);
            else if (hash.Kind == HostHash.Content)
                _move.AddFolder(pair!.Value.From, pair.Value.To);
            else
                _move.Add(pair!.Value.From, pair.Value.To);
        }
        var compiled = _record.Compiled();
        string[] outputs = [.. _record.Facts.Paths.Where(path => path.StartsWith(_prefix, StringComparison.Ordinal) && !IsGit(path) && (_record.Facts.UseOf(path) & FileUse.Output) != 0)];
        // Сборка может переписывать и файл из git. Если он уже такой, каким она его оставляет, трогать его незачем.
        string[] standing = IsHere ? [] : [.. outputs.Where(path => File.Exists(_move.Path(path)))];
        // Сборка другого проекта в этом worktree могла уже сделать часть того же: такие файлы обязаны быть такими, какими их сделал бы перенос.
        var moves = new ConcurrentBag<string>();
        Parallel.ForEach(standing, path => Demand(IsSame(path, _move.Path(path), compiled, moves), $"{_move.Path(path)} already exists"));
        _standing = [.. standing.Where(compiled.Contains).Select(_move.Path)];
        outputs = [.. outputs.Except(standing)];

        if (IsHere)
            Parallel.ForEach(compiled, path => Demand(_record.Facts.StateOf(path) is not { } state || FileState.Of(path) == state || File.Exists(path) && Facts.Hash(path) == _record.Facts.HashOf(path), $"{path} is not what the build left"));
        foreach (var path in outputs.Where(path => !compiled.Contains(path) && !BuildEngine.IsRestore(path)))
            Demand((_record.Facts.UseOf(path) & FileUse.ToolWrote) == 0, $"{path} was written by a program, and it is not known how it depends on the path");

        var facts = _record.Facts.Moved(_move, path => path == Path.Combine(_record.Root, ".git") || IsGit(path) && !_theirs.IsShared(path), _theirs.IsShared);
        var foreign = IsHere ? null : facts.WatchAbove(_move.From, _move.To);
        Demand(foreign is null, $"{foreign} is above only one of the two worktrees");
        var edited = facts.CompareFiles(withOutputs: false);
        var changed = edited.Select(difference => difference.Path).ToHashSet(StringComparer.Ordinal);
        var origins = _record.Copies.ToLookup(pair => pair.To, pair => pair.From, StringComparer.Ordinal);
        var copiesFrom = _record.Copies.ToLookup(pair => pair.From, pair => pair.To, StringComparer.Ordinal);
        // Копия файла из пакета или SDK, переданная дальше по цепочке проектов, остаётся тем же внешним файлом и не содержит путей worktree.
        var foreignCopies = new HashSet<string>(StringComparer.Ordinal);
        var foreignQueue = new Queue<string>();
        foreach (var (from, to) in _record.Copies)
            if (!from.StartsWith(_prefix, StringComparison.Ordinal) && to.StartsWith(_prefix, StringComparison.Ordinal) && foreignCopies.Add(to))
                // Переписанная после копирования уже не чужая: дальше по цепочке её содержимое проверяется.
                if (_record.Facts.StateOf(from) is { } source && _record.Facts.StateOf(to) is { } copy && source.Length == copy.Length)
                    foreignQueue.Enqueue(to);
        while (foreignQueue.TryDequeue(out var current))
        {
            var currentHash = _record.Facts.HashOf(current);
            foreach (var next in copiesFrom[current])
                if (next.StartsWith(_prefix, StringComparison.Ordinal) && _record.Facts.HashOf(next) == currentHash && foreignCopies.Add(next))
                    foreignQueue.Enqueue(next);
        }
        var keptModes = _record.Kept.ToDictionary(file => file.Path, file => file.Mode, StringComparer.Ordinal);
        string[] copied = [.. outputs.Where(path => !compiled.Contains(path))];
        // Файлы, которых никто не открывал: о них известно лишь, что они лежали в папке. Например, nuget.dgspec.json.
        string[] seen = [.. GeneratedFiles.Among([.. _record.Facts.OnlyListed.Where(path => path.StartsWith(_prefix, StringComparison.Ordinal) && GeneratedFiles.IsInOutputs(path, _move.From)
            && !compiled.Contains(path) && File.Exists(path) && (IsHere || !File.Exists(_move.Path(path))))], _move.From)];
        // Порядок записи результатов у соседа сохраняется, но все они новее исходников.
        var times = copied.Select(path => _record.Facts.StateOf(path)!.Value.Written).Distinct().Order().ToArray();
        var first = DateTime.UtcNow.AddTicks(-10L * times.Length);

        // На месте сначала считается всё новое содержимое: при отказе прежнее должно остаться целым.
        var rewritten = new ConcurrentBag<Action>();
        void Write(Action action)
        {
            if (IsHere)
                rewritten.Add(action);
            else
                action();
        }
        void Begin() => File.WriteAllLines(mark, outputs.Concat(seen).Select(_move.Path).Concat(_standing).Prepend(Mark));

        Directory.CreateDirectory(Path.GetDirectoryName(mark)!);
        if (!IsHere)
            Begin();
        foreach (var folder in outputs.Concat(seen).Select(path => Path.GetDirectoryName(_move.Path(path))!).ToHashSet(StringComparer.Ordinal))
            Directory.CreateDirectory(folder);
        foreach (var path in standing)
            facts.Update(_move.Path(path), Facts.Hash(_move.Path(path)));
        var dropped = new ConcurrentBag<string>();
        var clean = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        // Чьи хеши записаны в результатах и какие файлы здесь другие: пересечься они не должны.
        var mentioned = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var replaced = new ConcurrentBag<string>(compiled.Concat(moves).Select(path => _record.Facts.HashOf(path)).OfType<string>());
        var scans = new ConcurrentDictionary<string, Lazy<(byte[]? Moved, string? NewHash)>>(StringComparer.Ordinal);
        static bool IsSpecialPath(string path) =>
            PackageAssets.Is(path)
            || path.EndsWith(".cache", StringComparison.Ordinal)
            || path.EndsWith(".cache.json", StringComparison.Ordinal)
            || Path.GetExtension(path).ToLowerInvariant() is ".cs" or ".vb" or ".fs";
        (byte[]? Moved, string? NewHash) ScanStandard(string fromPath, string recordPath)
        {
            var bytes = File.ReadAllBytes(fromPath);
            Demand(!_move.IsInBinary(bytes), $"{recordPath}: the path of the worktree is inside a binary file");
            var fragment = CodeFragment.Is(bytes);
            var replacedBytes = fragment ? _move.ReplaceInFragment(bytes) : Moved(recordPath, bytes);
            Demand(!fragment || replacedBytes is not null, $"{recordPath}: its strings are written in an unknown way");
            Relocation.FindContentHashes(bytes, known => mentioned.TryAdd(known, recordPath));
            var changedBytes = replacedBytes is not null && !replacedBytes.AsSpan().SequenceEqual(bytes);
            return changedBytes ? (replacedBytes, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(replacedBytes!))) : (null, null);
        }
        Parallel.ForEach(Partitioner.Create(copied, EnumerablePartitionerOptions.NoBuffering), path =>
        {
            var target = _move.Path(path);
            var state = _record.Facts.StateOf(path)!.Value;
            var hash = _record.Facts.HashOf(path)!;
            var from = Theirs(path);
            Demand(from is not null, $"{path} is not what the build there left");
            var isForeign = origins[path].Any(origin => !origin.StartsWith(_prefix, StringComparison.Ordinal));
            var isForeignContent = isForeign || foreignCopies.Contains(path);
            byte[]? moved = null;
            bool isNew;
            string? newHash = null;
            if (isForeignContent)
            {
                isNew = false;
            }
            else if (!IsSpecialPath(path))
            {
                var scanned = scans.GetOrAdd(hash, _ => new Lazy<(byte[]?, string?)>(() => ScanStandard(from!, path), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
                moved = scanned.Moved;
                newHash = scanned.NewHash;
                isNew = moved is not null;
            }
            else
            {
                // Один и тот же файл лежит во многих папках.
                var content = clean.ContainsKey(hash) ? null : File.ReadAllBytes(from!);
                var isBinary = content is not null && _move.IsInBinary(content);
                var memory = isBinary && PackageAssets.Is(path) ? PackageAssets.Move(content!, _move) : null;
                if (isBinary && memory is null)
                {
                    // Память самих задач о прошлой сборке. Без неё они проверят всё заново.
                    Demand(path.EndsWith(".cache", StringComparison.Ordinal), $"{path}: the path of the worktree is inside a binary file");
                    dropped.Add(target);
                    if (IsHere)
                        Write(() => File.Delete(target));
                    return;
                }
                var isFragment = content is not null && CodeFragment.Is(content);
                // Складывают строки только исходники.
                Demand(content is null || isFragment || Path.GetExtension(path).ToLowerInvariant() is not (".cs" or ".vb" or ".fs") || !_move.IsCut(content), $"{path}: the path of the worktree is cut into pieces");
                moved = memory is not null ? memory : content is null ? null : isFragment ? _move.ReplaceInFragment(content) : Moved(path, content);
                Demand(!isFragment || moved is not null, $"{path}: its strings are written in an unknown way");
                // Память задач о прошлой сборке чужому хешу не поверит и посчитает заново.
                if (content is not null && !path.EndsWith(".cache", StringComparison.Ordinal) && !path.EndsWith(".cache.json", StringComparison.Ordinal))
                    Relocation.FindContentHashes(content, known => mentioned.TryAdd(known, path));
                isNew = moved is not null && !moved.AsSpan().SequenceEqual(content);
                if (content is not null && !isNew)
                    clean.TryAdd(hash, 0);
            }
            var steps = new List<Action>();
            if (isNew)
                replaced.Add(hash);
            if (IsHere && !isNew)
                return;
            if (isNew)
            {
                steps.Add(() =>
                {
                    File.WriteAllBytes(target, moved!);
                    if (!OperatingSystem.IsWindows() && !IsHere)
                        File.SetUnixFileMode(target, from == path ? File.GetUnixFileMode(path) : ModeOf(path, keptModes));
                });
                hash = newHash ?? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(moved!));
            }
            else
            {
                steps.Add(() =>
                {
                    File.Copy(from!, target);
                    if (from != path && !OperatingSystem.IsWindows())
                        File.SetUnixFileMode(target, ModeOf(path, keptModes));
                });
            }
            if (!isForeign)
            {
                var source = origins[path].Select(_move.Path).FirstOrDefault(origin => facts.UseOf(origin) is var use && (use & FileUse.Output) == 0 && !changed.Contains(origin) && File.Exists(origin));
                steps.Add(() => File.SetLastWriteTimeUtc(target, source is not null ? File.GetLastWriteTimeUtc(source) : first.AddTicks(10L * Array.BinarySearch(times, state.Written))));
            }
            steps.Add(() => facts.Update(target, hash));
            Write(() => steps.ForEach(step => step()));
        });
        foreach (var hash in replaced)
            Demand(!mentioned.TryGetValue(hash, out var path), $"{path} holds a hash of a file that is different here");
        foreach (var path in seen)
        {
            var content = File.ReadAllBytes(path);
            if (_move.IsInBinary(content) && PackageAssets.Is(path) && PackageAssets.Move(content, _move) is { } memory)
                Write(() => File.WriteAllBytes(_move.Path(path), memory));
            else if (_move.IsInBinary(content))
                dropped.Add(_move.Path(path));
            else if (Moved(path, content) is var moved && (moved is not null || !IsHere))
                Write(() => File.WriteAllBytes(_move.Path(path), moved ?? content));
        }
        if (IsHere)
        {
            Begin();
            foreach (var action in rewritten)
                action();
        }
        foreach (var path in dropped)
            facts.Forget(path);
        // Пустые папки, которые создала сборка.
        foreach (var folder in facts.Listed.Where(folder => GeneratedFiles.IsInOutputs(folder, _move.To)).Concat(facts.Made).Where(folder => folder.StartsWith(_move.To + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.Exists(folder)))
            Directory.CreateDirectory(folder);
        if (_record.Facts.Paths.Any(_theirs.Contains))
            facts.Watch(_ours.Watched(_move.To), _move.To);
        foreach (var module in modules)
            facts.Watch(module.Ours.Watched(_move.Path(module.Folder)), _move.To);
        edited.AddRange(facts.CompareFolders().Where(difference => (facts.UseOf(difference.Path) & FileUse.Output) == 0));
        Differences = [.. edited.Distinct()];
        Record = Renamed(facts);
    }

    /// <summary>Лежит ли в этом worktree то же, что получилось бы переносом. Память задач и восстановления у каждого своя и остаётся здешней.</summary>
    private bool IsSame(string path, string here, HashSet<string> compiled, ConcurrentBag<string> moves)
    {
        if (compiled.Contains(path))
            return _known(here) is { Length: > 0 } left && Facts.Hash(here) == left;
        if (IsReferenceMemory(path) || path.EndsWith(".dswa.cache.json", StringComparison.Ordinal) || Path.GetFileName(path) == "project.nuget.cache" || path.EndsWith(".nuget.dgspec.json", StringComparison.Ordinal))
            return true;
        if (Theirs(path) is not { } from || File.ReadAllBytes(from) is var content && _move.IsInBinary(content))
            return false;
        var moved = CodeFragment.Is(content) ? _move.ReplaceInFragment(content) : Moved(path, content) ?? content;
        if (moved is null)
            return false;
        if (!moved.AsSpan().SequenceEqual(content))
            moves.Add(path);
        return File.ReadAllBytes(here).AsSpan().SequenceEqual(moved);
    }

    /// <summary>Содержимое на новом месте. null: оно там такое же.</summary>
    private byte[]? Moved(string path, byte[] content)
    {
        const string Memory = ".cache";
        // Рядом со списком файлов для сервера лежит его хеш.
        if (path.EndsWith(".json" + Memory, StringComparison.Ordinal) && Theirs(path[..^Memory.Length]) is { } list && File.ReadAllBytes(list) is var known && AssetManifest.Is(known)
            && AssetManifest.HashOf(known) == Encoding.UTF8.GetString(content))
            return Moved(list, known) is { } other ? Encoding.UTF8.GetBytes(AssetManifest.HashOf(other)!) : null;
        var moved = _move.Replace(content);
        if (moved is null || !AssetManifest.Is(content))
            return moved;
        moved = AssetManifest.Rehash(content, moved);
        Demand(moved is not null, $"{path}: its hash is computed in an unknown way");
        return moved;
    }

    /// <summary>
    /// Файл с тем содержимым, которое оставила там эта сборка. Сборка другого проекта могла его с тех пор переписать, и тогда прежнее есть в хранилище.
    /// </summary>
    private string? Theirs(string path)
    {
        if (_record.Facts.HashOf(path) is not { Length: > 0 } hash)
            return null;
        var info = new FileInfo(path);
        if (info.LinkTarget is not null)
            return null;
        return info.Exists && (FileState.Of(path) == _record.Facts.StateOf(path) || Facts.Hash(path) == hash) ? path : IsHere ? null : _kept(hash);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static UnixFileMode ModeOf(string path, Dictionary<string, int> keptModes) => keptModes.TryGetValue(path, out var mode) ? (UnixFileMode)mode : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    /// <summary>Память ResolveAssemblyReference о прочитанных ссылках: на результат она не влияет.</summary>
    private static bool IsReferenceMemory(string path) => path.EndsWith(".AssemblyReference.cache", StringComparison.Ordinal);

    /// <summary>Подмодули, о которых спрашивала сборка. У каждого worktree данные git для них свои, а коммит и адрес обязаны совпасть.</summary>
    private (string Folder, GitPlace Theirs, GitPlace Ours)[] Modules()
    {
        var found = new List<(string, GitPlace, GitPlace)>();
        foreach (var path in _record.Facts.Paths.Where(path => path.EndsWith("/.git", StringComparison.Ordinal) && path.StartsWith(_prefix, StringComparison.Ordinal) && Path.GetDirectoryName(path) != _record.Root))
        {
            var folder = Path.GetDirectoryName(path)!;
            if (!Path.Exists(path) && !Path.Exists(_move.Path(path)))
                continue;
            var (theirs, ours) = (GitPlace.Of(folder), GitPlace.Of(_move.Path(folder)));
            Demand(theirs is not null && ours is not null && theirs.Commit == ours.Commit && theirs.Branch == ours.Branch && Settings(theirs).SequenceEqual(Settings(ours)),
                $"the submodule {Path.GetRelativePath(_record.Root, folder)} is in another state there");
            found.Add((folder, theirs!, ours!));
        }
        return [.. found];

        // Путь к рабочей папке у каждого свой и на результат не влияет.
        static string[] Settings(GitPlace place) => Path.Combine(place.Common, "config") is var file && File.Exists(file)
            ? [.. File.ReadLines(file).Select(line => line.Trim()).Where(line => !line.StartsWith("worktree", StringComparison.Ordinal))] : [];
    }

    private BuildRecord Renamed(Facts facts)
    {
        string[] Paths(IEnumerable<string> paths) => [.. paths.Select(_move.Path)];
        (string, string)[] Pairs((string From, string To)[] pairs) => [.. pairs.Select(pair => (_move.Path(pair.From), _move.Path(pair.To)))];
        return new BuildRecord
        {
            Root = _move.To, Commit = _ours.Commit, Branch = _ours.Branch, GitReaders = _record.GitReaders, Facts = facts,
            Compilations = [.. _record.Compilations.Select(one => new Compilation(_move.Path(one.Project), _move.Path(one.Directory), [.. one.Args.Select(_move.Text)], one.IsOurs, Paths(one.Inputs), Paths(one.Outputs),
                _move.Path(one.Assembly), _move.Path(one.Reference)))],
            Copies = Pairs(_record.Copies), ReferenceCopies = Pairs(_record.ReferenceCopies),
            Readers = _record.Readers.ToDictionary(pair => _move.Path(pair.Key), pair => pair.Value, StringComparer.Ordinal), Uncertain = [.. _record.Uncertain.Select(_move.Text)], Isolated = [.. _record.Isolated.Select(_move.Text)], KnowsBranch = _record.KnowsBranch,
            Hashes = [.. _record.Hashes.Select(hash => hash.Items.Select(_move.Text).ToArray() is var items ? hash with { Items = items, Value = PlaceHash.Of(hash, items)! } : hash)], Hiding = _record.Hiding,
            Steps = [.. _record.Steps.Select(step => new HostStep(_move.Path(step.Project), step.Task, step.Assembly, _move.Path(step.Target), [.. step.Parameters.Select(parameter => parameter.Select(_move.Path).ToArray())]))],
            Imports = [.. Paths(_record.Imports)], Messages = [.. _record.Messages.Select(_move.Text)], Said = [.. _record.Said.Select(line => line with { Text = _move.Text(line.Text) })], Leftovers = Paths(_record.Leftovers), Undeclared = Paths(_record.Undeclared), Markers = Paths(_record.Markers), Checks = _record.Checks.Renamed(_move),
            Projects = [.. _record.Projects.Select(one => new BuiltProject(_move.Path(one.Project), one.Framework, _move.Path(one.OutputDirectory), _move.Path(one.Assembly)))],
            Scopes = [.. _record.Scopes.Select(scope => new HostScope(_move.Path(scope.Project), Paths(scope.Imports), Paths(scope.References), Paths(scope.Outputs), Paths(scope.TouchedFiles), Paths(scope.TouchedFolders)))],
        };
    }

    private static void Demand(bool condition, string reason)
    {
        if (!condition)
            throw new Refused(reason);
    }
}
