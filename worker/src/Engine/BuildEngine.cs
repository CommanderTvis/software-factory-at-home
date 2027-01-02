using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <summary>
/// Собирает worktree наименьшей работой. Ничего не изменилось — сверяет состояние диска. Изменились только файлы, которые читает компилятор
/// или которые копируются, — компилирует и копирует сам. Иначе выполняет цели MSBuild в готовом процессе и запоминает, что они видели.
/// Каждый быстрый путь вправе отказаться: тогда сборку делают цели.
/// </summary>
internal sealed class BuildEngine : IBuildEngine, IDisposable
{
    private readonly CompilerHost _compiler;
    private readonly Hosts _hosts;
    private readonly string _directory, _version;
    private readonly Kept _kept;
    private readonly int _cores;
    private readonly ConcurrentDictionary<string, RootGate> _roots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BuildRecord> _records = new(StringComparer.Ordinal);

    /// <summary>
    /// Что нынешний процесс с целями видел вне worktree. Разобранные файлы SDK и пакетов он помнит, и в следующей сборке обращения к ним уже не будет.
    /// </summary>
    private readonly Dictionary<string, FileUse> _outside = new(StringComparer.Ordinal);
    private int _outsideOf;

    /// <summary>Домашняя папка самой программы: что в ней появляется и исчезает, к сборке не относится. Пусто, если её не узнать.</summary>
    private readonly string[] _home = [];

    public BuildEngine(CompilerHost compiler, Hosts hosts, string directory, string sdk)
    {
        (_compiler, _hosts, _directory) = (compiler, hosts, directory);
        _kept = new Kept(compiler.Results);
        _cores = Environment.ProcessorCount;
        // Свою домашнюю папку программа помечает файлом с этим именем.
        for (var folder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory)); folder is not null && _home.Length == 0; folder = Path.GetDirectoryName(folder))
            if (File.Exists(Path.Combine(folder, "sfah-home")))
                _home = [folder];
        _version = sdk + typeof(BuildEngine).Module.ModuleVersionId.ToString("N");
    }

    public BuildAnswer Build(BuildOrder order, CancellationToken cancellationToken)
    {
        // Отмена и сбой в этом месте ничего не портят: записи остаются прежними, а недоделанное видно по диску.
        var gate = _roots.GetOrAdd(order.Root, _ => new RootGate());
        gate.Enter(cancellationToken);
        var isFirst = false;
        try
        {
            return BuildAlone(order, ref isFirst, cancellationToken);
        }
        finally
        {
            if (isFirst)
                _first.Release();
            gate.Exit();
            _compiler.Prepare();
        }
    }

    /// <summary>
    /// Сборки с нуля всё равно идут по одной. Кто дождался своей очереди, у того за это время мог появиться готовый сосед.
    /// </summary>
    private readonly SemaphoreSlim _first = new(1, 1);

    /// <param name="isFirst">Занята очередь сборок с нуля.</param>
    private BuildAnswer BuildAlone(BuildOrder order, ref bool isFirst, CancellationToken cancellationToken)
    {
        var environment = order.Environment ?? Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(pair => (string)pair.Key, pair => (string?)pair.Value ?? "");
        var properties = ResponseFiles.Read(order.Target, out var refusal);
        if (refusal is not null)
            return new BuildAnswer { Refusal = $"an option the engine does not support: {refusal}" };
        // Конфигурация по умолчанию — дело проектов, как у dotnet build без -c.
        if (order.Configuration.Length > 0)
            properties["Configuration"] = order.Configuration;
        foreach (var (name, value) in order.Properties)
            properties[name] = value;

        var path = RecordPath(order, properties, environment, out _);
        var mark = Path.Combine(Path.GetDirectoryName(path)!, "running");
        var reason = Recover(mark, order.Root);
        var record = order.Fresh || HostProcess.Tracer is null ? null : _records.TryGetValue(path, out var known) ? known : BuildRecord.Load(path);
        // После неудачной или прерванной сборки состояние диска записи не соответствует, но она знает команды и чьи результаты лежат на диске.
        if (record is null && !order.Fresh && HostProcess.Tracer is not null && BuildRecord.Load(path + Spoiled) is { } spoiled)
        {
            record = spoiled;
            reason ??= "the previous build failed";
        }
        if (reason is null && !order.Fresh && HostProcess.Tracer is not null && Past(order, path, ref record) is { } same)
            return same;
        // Worktree удалили и создали заново на том же месте или вычистили: прежняя запись ничего не даёт.
        if (record is { Compilations.Length: > 0 } && reason is null && !record.Compilations.Any(one => File.Exists(one.Assembly)))
        {
            _records.TryRemove(path, out _);
            // Могли удалить только сборки. Остальное, что записала та сборка, без её записи никто бы уже не убрал.
            Clear(record, order.Root);
            File.Delete(path);
            record = null;
        }
        var isTaken = false;
        if (reason is null && !order.Fresh && HostProcess.Tracer is not null)
        {
            // Тот же worktree на другом коммите сам себе сосед.
            var here = record is { Commit.Length: > 0, IsOpaque: false } && GitPlace.Of(order.Root) is { Commit: { Length: > 0 } commit } && commit != record.Commit ? record : null;
            var nearby = record is null ? Nearby(path, order.Root, mark, ref reason) : null;
            if (record is null && nearby is null)
            {
                isFirst = _first.Wait(0, cancellationToken);
                if (!isFirst)
                {
                    _first.Wait(cancellationToken);
                    isFirst = true;
                    reason = null;
                    nearby = Nearby(path, order.Root, mark, ref reason);
                    if (nearby is not null)
                    {
                        _first.Release();
                        isFirst = false;
                    }
                }
            }
            if ((record is null ? nearby : here is null ? null : Neighbour.Take(here, order.Root, mark, _ => null, _ => null, out reason)) is { } neighbour)
            {
                isTaken = true;
                var source = here is null ? $"took the outputs of {neighbour.Root}" : "kept the outputs of the previous commit";
                record = neighbour.Record;
                var edit = new QuickEdit(_compiler, record, order, environment, StepsOf(order, environment), neighbour);
                var answer = edit.Run(neighbour.Differences, cancellationToken);
                if (answer is { IsFailed: false })
                    Remember(path, record);
                else
                {
                    neighbour.DropStanding();
                    record.Save(answer is null ? path : path + Spoiled);
                }
                File.Delete(mark);
                if (answer is not null)
                    return answer with { Projects = answer.IsFailed ? [] : record.Projects, Work = $"{source}; {answer.Work}" };
                reason = $"{source}, but {edit.Refusal}";
                // От соседа могли остаться файлы, которых здесь никто не сделает.
                if (neighbour.Differences.Any(edit.LeavesLeftovers))
                    Clear(record, order.Root);
                else
                    Prepare(record, neighbour.Differences, order.Root);
                foreach (var place in GeneratedFiles.Among([.. record.Checks.Marks.Where(File.Exists)], order.Root))
                    File.Delete(place);
            }
        }
        List<Difference>? partialDifferences = null;
        var canPartial = false;
        if (isTaken)
        {
            // Состояние перед целями уже приготовлено.
        }
        else if (record is not null && reason is not null)
        {
            if (record.IsOpaque && reason == "the previous build was interrupted")
            {
                // Непрослеженная программа могла оставить недописанные файлы вне папок, которые видел Recover.
                Clear(record, order.Root);
                record = null;
            }
            else
            {
                Prepare(record, record.Facts.Compare(), order.Root);
            }
        }
        else if (record is not null)
        {
            _records[path] = record;
            var differences = record.Facts.Compare();
            // Прошлая правка не скомпилировалась или её оборвали, и часть результатов уже новая. Они возвращаются к прежним, и правка начинается с начала.
            // Кроме отметок о тестах: их удаляют, чтобы тесты выполнились.
            if (!record.IsOpaque && record.Checks.Moved is null && differences.Where(difference => (record.Facts.UseOf(difference.Path) & FileUse.Output) != 0).ToList() is { Count: > 0 } spoilt && _kept.Restore(record, null, spoilt) is not null)
                differences = record.Facts.Compare();
            var edit = new QuickEdit(_compiler, record, order, environment, StepsOf(order, environment));
            if (!record.IsOpaque && edit.Run(differences, cancellationToken) is { } answer)
            {
                if (!answer.IsFailed)
                    Remember(path, record);
                return answer with { Projects = answer.IsFailed ? [] : record.Projects };
            }
            reason ??= record.IsOpaque ? record.OpaqueReason : edit.Refusal;
            Prepare(record, differences, order.Root);
            if (differences.Any(difference => difference.Kind == Change.Removed && (record.Facts.UseOf(difference.Path) & FileUse.Output) == 0 && edit.LeavesLeftovers(difference)))
                Clear(record, order.Root);
            else if (!record.IsOpaque)
            {
                partialDifferences = differences;
                canPartial = true;
            }
        }
        if (canPartial && record is not null && partialDifferences is not null && HostProcess.Tracer is not null
            && PartialBuild.Affected(record, order, partialDifferences) is { } subset
            && ExecutePartial(order, properties, environment, path, mark, record, subset, partialDifferences, reason ?? "partial targets", cancellationToken) is { } partial)
            return partial;
        return Execute(order, properties, environment, path, mark, record, reason ?? (order.Fresh ? "asked to build everything again" : "the first build here"), cancellationToken);
    }

    private Steps StepsOf(BuildOrder order, IReadOnlyDictionary<string, string> environment) => new(_hosts, _directory, order.Root, environment);

    /// <summary>
    /// Ищет сборку, исходники которой совпадают с нынешними: последнюю или одну из прежних на этом же коммите. Чего из её результатов
    /// недостаёт, возвращается из хранилища.
    /// </summary>
    /// <param name="record">Последняя запись. Становится найденной, если подошла другая.</param>
    private BuildAnswer? Past(BuildOrder order, string path, ref BuildRecord? record)
    {
        // Запись с непрослеженной программой не может ответить сама, а чужие файлы поверх неё вернуть нельзя: неизвестно, что она оставила на диске.
        if (record is { IsOpaque: true })
            return null;
        var root = order.Root;
        var git = GitPlace.Of(root);
        List<Difference> differences = [];
        if (record is not null)
        {
            differences = Compare(record, git, root);
            // Ответ таких команд верен только сейчас, и прежний за новый выдавать нельзя.
            if (record.Checks.Repeated is not null)
                return null;
            if (differences.Count == 0)
            {
                _records[path] = record;
                return Success(order, record, "nothing changed");
            }
            if (record.Checks.Moved is null && Restore(record, null, differences, out var work))
            {
                Remember(path, record);
                return Success(order, record, work);
            }
        }
        foreach (var file in PastOf(path, git?.Commit ?? ""))
        {
            if (record is not null && !Sources.MayMatch(file + Sources.Suffix, record, differences) || BuildRecord.Load(file) is not { } past || past.IsOpaque || past.Checks.Moved is not null)
                continue;
            if (!Restore(past, record, Compare(past, git, root), out var work))
                continue;
            record = past;
            Remember(path, past);
            return Success(order, past, $"built before; {work}");
        }
        return null;
    }

    /// <summary>Разница с диском. Другая ветка на том же коммите разницей не считается, если проекты о ветке не спрашивают.</summary>
    private static List<Difference> Compare(BuildRecord record, GitPlace? git, string root)
    {
        var differences = record.Facts.Compare();
        if (differences.Count == 0 || git is null || record.Commit.Length == 0 || git.Commit != record.Commit || record.Uncertain.Any(one => Branch.MayRead(one, ""))
            || differences.All(difference => !git.IsBranch(difference.Path)))
            return differences;
        var head = Path.Combine(git.Directory, "HEAD");
        var use = record.Facts.UseOf(head);
        if ((use & (FileUse.Tool | FileUse.ToolAsked)) != 0 || record.Readers.ContainsKey(head) || Branch.Matters(record, git.Branch) is not null)
            return differences;
        foreach (var difference in differences.Where(difference => git.IsBranch(difference.Path)).ToArray())
        {
            record.Facts.Drop(difference.Path);
            differences.Remove(difference);
        }
        record.Branch = git.Branch;
        record.Facts.Watch(git.Watched(root), root);
        return differences;
    }

    private bool Restore(BuildRecord record, BuildRecord? current, List<Difference> differences, out string work)
    {
        work = "nothing changed";
        if (differences.Count > 0 || current is not null)
        {
            if (_kept.Restore(record, current, differences) is not { } count)
                return false;
            work = $"put back {count} files";
        }
        return record.Facts.Compare().Count == 0;
    }

    // Последняя запись на диске одна, а прежние лежат рядом: по несколько на коммит, чтобы правки не вытеснили другую ветку.

    private const int PastPerCommit = 4, PastCommits = 12;

    private static string PastFolder(string path) => path + ".past";

    private static IEnumerable<string> PastOf(string path, string commit) => !Directory.Exists(PastFolder(path)) ? []
        : new DirectoryInfo(PastFolder(path)).GetFiles($"{Name(commit)}-*").Where(file => file.Extension.Length == 0).OrderByDescending(file => file.LastWriteTimeUtc).Select(file => file.FullName).ToArray();

    private static string Name(string commit) => commit.Length > 0 ? commit[..12] : "none";

    private static void AddPast(string path, BuildRecord record)
    {
        var folder = Directory.CreateDirectory(PastFolder(path));
        var digest = Sources.Of(record, out var data);
        var place = Path.Combine(folder.FullName, $"{Name(record.Commit)}-{digest}");
        File.WriteAllBytes(place + Sources.Suffix, data);
        // Save пишет запись во временный файл и переименовывает целиком, поэтому старый файл не меняется и его можно связать жёсткой ссылкой.
        LinkOrCopy(path, place);
        File.SetLastWriteTimeUtc(place, DateTime.UtcNow);
        var commits = folder.GetFiles().Where(file => file.Extension.Length == 0).GroupBy(file => file.Name.Split('-')[0]).OrderByDescending(group => group.Max(file => file.LastWriteTimeUtc)).ToArray();
        foreach (var old in commits.Take(PastCommits).SelectMany(group => group.OrderByDescending(file => file.LastWriteTimeUtc).Skip(PastPerCommit)).Concat(commits.Skip(PastCommits).SelectMany(group => group)))
        {
            old.Delete();
            File.Delete(old.FullName + Sources.Suffix);
        }
    }

    private static void LinkOrCopy(string from, string to)
    {
        File.Delete(to);
#if NET11_0_OR_GREATER
        try
        {
            File.CreateHardLink(to, from);
            return;
        }
        catch (IOException)
        {
        }
#else
        if (!OperatingSystem.IsWindows() && HardLink(from, to) == 0)
            return;
#endif
        File.Copy(from, to, overwrite: true);
    }

#if !NET11_0_OR_GREATER
    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link", SetLastError = false)]
    private static extern int HardLink([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string oldPath,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string newPath);
#endif

    private static BuildAnswer Success(BuildOrder order, BuildRecord record, string work) =>
        new() { Projects = record.Projects, Console = StockConsole.Compose(order, record.Said, ""), Output = string.Concat(record.Messages.Select(line => line + "\n")), Work = work };

    /// <param name="key">Имя той же сборки без сеансовых переменных: под ним помнится, какие из них она называет.</param>
    private string RecordPath(BuildOrder order, Dictionary<string, string> properties, IReadOnlyDictionary<string, string> environment, out string key)
    {
        var text = new StringBuilder();
        // Папку вызова видят проекты, поэтому сборка из другой папки — другая сборка. Чаще всего это корень или папка проекта.
        text.Append(_version).Append('\0').Append(order.Cwd.Length == 0 ? "" : Path.GetRelativePath(order.Root, order.Cwd)).Append('\0').Append(Path.GetRelativePath(order.Root, order.Target)).Append('\0').Append(order.Restore).Append('\0').Append(order.Compiler).Append('\0').Append(EnvironmentKey.Of(environment));
        foreach (var (name, value) in properties.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            text.Append('\0').Append(name.ToUpperInvariant()).Append('=').Append(value);
        static string Short(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24];
        key = Short(text.ToString());
        if (_hosts.Variables.Of(key) is { Length: > 0 } names)
            text.Append('\0').Append(Variables.Values(names, environment, order.Root));
        return Path.Combine(_directory, "records", Short(order.Root), Short(text.ToString()));
    }

    /// <summary>Самый свежий из соседних worktree, собранных так же.</summary>
    private Neighbour? Nearby(string path, string root, string mark, ref string? reason)
    {
        var records = Path.GetDirectoryName(Path.GetDirectoryName(path))!;
        if (!Directory.Exists(records))
            return null;
        var known = Left(path);
        var files = Directory.EnumerateDirectories(records).Select(folder => Path.Combine(folder, Path.GetFileName(path))).Where(file => file != path && File.Exists(file))
            .OrderByDescending(File.GetLastWriteTimeUtc).Take(5).ToList();
        // Пока там идёт сборка, файлы меняются. Долго ждать нельзя: тот worktree может ждать этого. Поэтому сначала те, где не ждут вовсе.
        foreach (var patience in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(5) })
        {
            foreach (var file in files.ToArray())
            {
                Neighbour? neighbour = null;
                string? problem = null;
                var loaded = _records.GetValueOrDefault(file) ?? BuildRecord.Load(file);
                if (loaded is { IsOpaque: true })
                {
                    files.Remove(file);
                    reason ??= $"the first build here ({loaded.OpaqueReason})";
                    continue;
                }
                if (loaded is { } record && Directory.Exists(record.Root) && !_roots.GetOrAdd(record.Root, _ => new RootGate())
                    .TryRead(patience, () => neighbour = Neighbour.Take(_records.GetValueOrDefault(file) ?? record, root, mark, known, _kept.Find, out problem)))
                    continue;
                if (neighbour is not null)
                    return neighbour;
                files.Remove(file);
                reason ??= problem is null ? null : $"the first build here ({problem})";
            }
        }
        return null;
    }

    /// <summary>Какими оставили файлы другие сборки этого worktree: например, решения целиком, когда теперь просят один его проект.</summary>
    private Func<string, string?> Left(string path)
    {
        var others = new Lazy<BuildRecord[]>(() => Path.GetDirectoryName(path) is var folder && Directory.Exists(folder)
            ? [.. new DirectoryInfo(folder!).GetFiles().Where(file => file.Extension.Length == 0 && file.Name != "running" && file.FullName != path).OrderByDescending(file => file.LastWriteTimeUtc)
                .Select(file => _records.GetValueOrDefault(file.FullName) ?? BuildRecord.Load(file.FullName)).OfType<BuildRecord>().Where(record => !record.IsOpaque)] : []);
        return file => others.Value.Where(record => (record.Facts.UseOf(file) & FileUse.Output) != 0).Select(record => record.Facts.HashOf(file)).FirstOrDefault(hash => hash is not null);
    }

    /// <summary>Записи сборок, после которых цели начали новую и пока не закончили.</summary>
    private const string Spoiled = ".spoiled";

    private void Remember(string path, BuildRecord record)
    {
        _records[path] = record;
        record.Kept = record.IsOpaque ? [] : _kept.Keep(record) ?? [];
        // Запись на диске нужна только следующему воркеру. Если она отстанет, он увидит разницу и соберёт заново.
        record.Save(path);
        if (!record.IsOpaque)
            AddPast(path, record);
        File.Delete(path + Spoiled);
    }

    // Цели MSBuild

    private BuildAnswer Execute(BuildOrder order, Dictionary<string, string> properties, IReadOnlyDictionary<string, string> environment, string path, string mark, BuildRecord? earlier,
        string reason, CancellationToken cancellationToken)
    {
        _records.TryRemove(path, out _);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (order.Fresh)
            File.Delete(path + Spoiled);
        if (File.Exists(path))
            File.Move(path, path + Spoiled, overwrite: true);
        var answerPath = _hosts.NewAnswer();
        BuildAnswer? Run() => _hosts.Use<BuildAnswer?>(environment, Path.GetDirectoryName(order.Target)!, process => ExecuteOn(process, order, properties, environment, answerPath, ref path, mark, earlier, reason, cancellationToken), cancellationToken);
        try
        {
            // Процесс с целями могла завершить система, когда кончилась память. Вторая неудача подряд — уже отказ.
            var answer = Run() ?? Run() ?? new BuildAnswer { Refusal = $"{order.Target}: the process that runs the targets ended twice" };
            if (!_records.TryGetValue(path, out var record) || record.Leftovers.Length == 0)
                return answer;
            // Файл без источника могла подхватить любая цель, поэтому удалить его одного мало.
            var leftovers = record.Leftovers;
            _records.TryRemove(path, out _);
            File.Move(path, path + Spoiled, overwrite: true);
            Clear(record, order.Root, earlier);
            (earlier, reason) = (record, $"{reason}; from empty folders, because nothing asked for {Path.GetRelativePath(order.Root, leftovers[0])}{(leftovers.Length > 1 ? $" and {leftovers.Length - 1} more" : "")}");
            answer = Run() ?? Run() ?? new BuildAnswer { Refusal = $"{order.Target}: the process that runs the targets ended twice" };
            if (_records.TryGetValue(path, out var fresh))
            {
                fresh.Leftovers = [];
                fresh.Undeclared = [.. fresh.Undeclared.Union(leftovers.Where(File.Exists))];
                Remember(path, fresh);
            }
            return answer;
        }
        finally
        {
            File.Delete(answerPath);
        }
    }

    /// <summary>null: процесс завершился, не ответив.</summary>
    private BuildAnswer? ExecuteOn(HostProcess process, BuildOrder order, Dictionary<string, string> properties, IReadOnlyDictionary<string, string> environment, string answerPath, ref string path, string mark, BuildRecord? earlier, string reason,
        CancellationToken cancellationToken)
    {
        var began = FileState.Now;
        var traces = process.NewTrace();
        Directory.CreateDirectory(Path.GetDirectoryName(mark)!);
        File.WriteAllLines(mark, [process.Id.ToString(), began.ToString(), traces]);
        HostAnswer answer;
        try
        {
            answer = process.Ask(new HostOrder
            {
                Op = "build", Answer = answerPath, Projects = [order.Target], Properties = properties, Restore = order.Restore, Cores = _cores,
                Trace = HostProcess.Tracer is null ? "" : traces, Compiler = order.Compiler, Root = order.Root, CompileAll = earlier is null,
                Cwd = order.Cwd, Verbosity = order.Verbosity, Summary = order.Summary,
            }, cancellationToken, HostProcess.StuckOf(environment));
        }
        catch (OperationCanceledException)
        {
            Recover(mark, order.Root);
            throw;
        }
        // Повтор мог бы встать так же, и ждать пришлось бы трижды.
        if (process.Stalled is { } stalled)
        {
            Recover(mark, order.Root);
            return new BuildAnswer { Refusal = $"{order.Target}: {stalled}", Work = reason };
        }
        if (!process.IsAlive)
        {
            Recover(mark, order.Root);
            return null;
        }
        if (answer.Error is { } error)
        {
            // Сбой движка о проекте ничего не говорит, и сборку заканчивает стоковый MSBuild.
            process.Dispose();
            Recover(mark, order.Root);
            return new BuildAnswer { Refusal = $"{order.Target}: {error}", Work = reason };
        }
        // Если проект не вычислился, список файлов неполон, а ложная ошибка заставит агента чинить правильный код.
        var names = _hosts.Variables.In(answer.Imported, answer.TaskAssemblies);
        if (!_hosts.Accepts(process, environment, answer.IsSuccess || answer.Imported.Length > 0 && !answer.Messages.Any(line => line.Contains("error MSB", StringComparison.Ordinal)) ? names : Variables.Everything))
        {
            Recover(mark, order.Root);
            return null;
        }
        // Запись должна лечь туда, где её найдёт сборка с теми же значениями, и только она.
        RecordPath(order, properties, environment, out var key);
        _hosts.Variables.Add(key, names);
        path = RecordPath(order, properties, environment, out _);
        var output = string.Concat(answer.Messages.Select(line => line + "\n"));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        if (!answer.IsSuccess)
        {
            process.Traces(traces);
            File.Delete(mark);
            return new BuildAnswer { IsFailed = true, Output = output, Console = answer.Console, Work = $"ran the targets: {reason}" };
        }
        BuiltProject[] projects = [.. answer.Outputs.Select(one => new BuiltProject(one.Project, one.Framework, one.Directory, one.Assembly))];
        var why = "files are not traced on this system";
        if (HostProcess.Tracer is not null && Describe(process, traces, answer, projects, order, began, earlier, out why) is { } record)
            Remember(path, record);
        File.Delete(mark);
        return new BuildAnswer { Projects = projects, Output = output, Console = answer.Console, Work = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"ran the targets in {answer.Seconds:F1} s with {answer.RestoreSeconds:F1} s of restore, recorded them in {watch.Elapsed.TotalSeconds:F1} s: ") + $"{reason}{(why is null ? "" : $"; not remembered: {why}")}" };
    }

    /// <summary>Собирает запись о сборке. null: следующая сборка снова выполнит цели, и <paramref name="problem"/> говорит почему.</summary>
    private BuildRecord? Describe(HostProcess process, string traces, HostAnswer answer, BuiltProject[] projects, BuildOrder order, long began, BuildRecord? earlier, out string? problem)
    {
        var (hosts, nodes, old, files) = process.Traces(traces);
        var trace = Trace.Read(files, hosts, nodes, old, [.. _roots.Keys], order.Root, [_directory, .. _home], order.Compiler, [.. answer.Isolated.Select(task => task[1])]);
        // Библиотеку слежки система могла и не загрузить: чужая libc или запрет на подмену. Тогда записей просто нет.
        if (!files.Any(file => hosts.Contains(file) && !nodes.Contains(file)) || !trace.IsHostSeen)
        {
            problem = "the library that traces files did not load";
            return null;
        }
        var rootPrefix = order.Root + Path.DirectorySeparatorChar;
        string[] opaque = [.. trace.Opaque.Union(earlier?.Opaque ?? [])];
        if (trace.Opaque.Count > 0)
        {
            // Непрослеженная программа могла сама записать объявленные выходы целей или обновить прежний результат без участия хоста.
            foreach (var output in answer.Commands.SelectMany(command => command.Outputs).Where(path => path.StartsWith(rootPrefix, StringComparison.Ordinal) && File.Exists(path)))
                trace.Add(output, FileUse.Output);
            foreach (var path in (earlier?.Facts.Paths ?? []).Where(path => (earlier!.Facts.UseOf(path) & FileUse.Output) != 0 && path.StartsWith(rootPrefix, StringComparison.Ordinal)
                && FileState.Of(path) is { } state && state.Changed >= began))
                trace.Add(path, FileUse.Output);
        }
        string[] leftovers = [.. (earlier?.Facts.Paths ?? []).Where(path => (earlier!.Facts.UseOf(path) & FileUse.Output) != 0 && path.StartsWith(rootPrefix, StringComparison.Ordinal)
            && !trace.Files.ContainsKey(path) && !IsBookkeeping(path, trace) && !earlier.Undeclared.Contains(path, StringComparer.Ordinal) && File.Exists(path))];
        // Сборка задачи — вход, даже если лежит во временной папке.
        foreach (var assembly in answer.Isolated.Select(task => task[1]).Where(File.Exists))
            trace.Add(assembly, FileUse.Host);
        // Задачу могла выполнить и чужая фабрика прямо в главном процессе: тогда узел её сборку не открывал.
        bool IsSeparate(string[] task) => trace.Separate.Contains(task[1]);
        string Named(string[] task) => $"the task {task[0]} of {task[1]}";
        string[] isolated = [.. answer.Isolated.Where(IsSeparate).Select(Named)], uncertain = [.. answer.Uncertain, .. answer.Isolated.Where(task => !IsSeparate(task)).Select(Named)];
        Merge(process, trace, order.Root);

        var compilations = new Dictionary<string, Compilation>(StringComparer.Ordinal);
        // Пропущенная компиляция значит, что её входы и команда прежние.
        // Target framework или проект могли убрать. Свежесть остальных MSBuild проверил, а значит, видел их сборки.
        bool IsStillBuilt(Compilation one) => trace.Files.ContainsKey(one.Assembly) && File.Exists(one.Assembly);
        // Повторённые сейчас начались позже пропущенных и стоят после них: на порядок опирается быстрая правка.
        var exists = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        Compilation[] repeated = [.. answer.Compilations.AsParallel().AsOrdered().Select(command => CompilationReader.Read(command, order.Compiler, exists))];
        foreach (var one in (earlier?.Compilations ?? []).Where(IsStillBuilt).ExceptBy(repeated.Select(one => one.Assembly), one => one.Assembly, StringComparer.Ordinal).Concat(repeated))
            compilations[one.Assembly] = one;
        // Файлы, которые назвали сами исходники, — такие же входы: их правка требует той же компиляции, хотя MSBuild о них не знает.
        var ours = compilations.Values.Where(one => one.IsOurs).ToArray();
        var includedAll = new string[]?[ours.Length];
        Parallel.For(0, ours.Length, index => includedAll[index] = _compiler.IncludedFiles(ours[index].Args, ours[index].Directory));
        for (var index = 0; index < ours.Length; index++)
        {
            if (includedAll[index] is not { } included)
            {
                problem = $"{ours[index].Project}: the name of the signing key in the source is not a plain string";
                return null;
            }
            if (included.Length > 0)
                compilations[ours[index].Assembly] = ours[index] with { Inputs = [.. ours[index].Inputs.Union(included, StringComparer.Ordinal)] };
        }
        foreach (var one in compilations.Values)
        {
            foreach (var input in one.Inputs)
                trace.Add(input, FileUse.None);
            foreach (var output in one.Outputs)
                trace.Add(output, FileUse.Output);
        }
        foreach (var input in answer.CompileInputs)
            trace.Add(input, FileUse.None);
        foreach (var place in ResponseFiles.Places(order.Target))
            trace.Add(place, FileUse.None);
        // Что видела прошлая сборка этого worktree, может помнить и процесс, и пропущенная цель.
        foreach (var path in earlier?.Facts.Paths ?? [])
            trace.Files.TryAdd(path, FileUse.None);

        // Результаты могла оставить и сборка до движка: эта их только проверила. Без git на файл из bin полагаться нельзя, он бывает и исходником.
        // Папка с проектом внутри не годится: в ней и неизвестный git файл может быть чужим.
        string[] places = [.. projects.Select(project => project.OutputDirectory + Path.DirectorySeparatorChar).Distinct()
            .Where(place => !answer.Imports.Concat(projects.Select(project => project.Project)).Any(file => !GeneratedFiles.IsInOutputs(file, order.Root) && file.StartsWith(place, StringComparison.Ordinal)))];
        string[] candidates = [.. trace.Files.AsParallel().Where(pair => (pair.Value & FileUse.Output) == 0 && pair.Key.StartsWith(rootPrefix, StringComparison.Ordinal)
            && (GeneratedFiles.IsInOutputs(pair.Key, order.Root) || places.Any(place => pair.Key.StartsWith(place, StringComparison.Ordinal))) && File.Exists(pair.Key)).Select(pair => pair.Key)];
        foreach (var path in GeneratedFiles.Among(candidates, order.Root))
            trace.Add(path, FileUse.Output);
        if (Fault.MissedImport)
            foreach (var path in answer.Imports.Where(path => path.EndsWith(".props", StringComparison.Ordinal)))
                trace.Files.Remove(path);
        if (Facts.Observe(trace, order.Root, _hosts.Shared, began, earlier?.Facts, out problem) is not { } facts)
            return null;
        if (earlier is not null)
            facts.AddUses(earlier.Facts);
        bool IsLive((string From, string To) pair) => facts.HashOf(pair.From) is { Length: > 0 } hash && facts.HashOf(pair.To) == hash;
        var git = GitPlace.Of(order.Root);
        static IEnumerable<(string, string)> Pairs(string[][] pairs) => pairs.Select(pair => (pair[0], pair[1]));
        return new BuildRecord
        {
            Root = order.Root, Commit = git?.Commit ?? "", Branch = git?.Branch ?? "", GitReaders = [.. answer.GitReaders.Union(earlier?.GitReaders ?? [])], Facts = facts, Compilations = [.. compilations.Values.Where(one => facts.HashOf(one.Assembly) is not null)],
            Copies = [.. Pairs(answer.Copies).Union(earlier?.Copies ?? []).Where(IsLive)],
            ReferenceCopies = [.. Pairs(answer.ReferenceCopies).Union(earlier?.ReferenceCopies ?? [])],
            Readers = answer.Readers, Uncertain = uncertain, Isolated = isolated, KnowsBranch = answer.KnowsBranch,
            Hashes = [.. answer.Hashes.UnionBy(earlier?.Hashes ?? [], hash => hash.Value)], Hiding = [.. answer.Hiding.Union(earlier?.Hiding ?? answer.Skipped.Select(target => target + ", which ran before the engine knew this worktree"))],
            // Свежую сборку цель пропускает, и задача в этой сборке не называется.
            Steps = [.. answer.Steps.UnionBy((earlier?.Steps ?? []).Where(step => answer.Readers.GetValueOrDefault(step.Target)?.StartsWith(HostStep.Mark) == true), step => step.Target)],
            Imports = new(answer.Imports, StringComparer.Ordinal), Projects = projects, Messages = answer.Lasting, Said = answer.Said, Leftovers = leftovers, Undeclared = earlier?.Undeclared ?? [],
            Markers = [.. answer.Markers.Union(earlier?.Markers ?? [])], Opaque = opaque, Checks = Checks.Of(trace.Commands, answer, facts, earlier, order.Root),
            Scopes = PartialBuild.Enrich(answer.Scopes, trace.Commands, answer, order.Root),
        };
    }

    /// <summary>
    /// Выполняет цели только для затронутых проектов через временный <c>.slnf</c>.
    /// null: доказательство частичной сборки не сошлось — вызывающий код выполнит полную сборку.
    /// </summary>
    private BuildAnswer? ExecutePartial(BuildOrder order, Dictionary<string, string> properties, IReadOnlyDictionary<string, string> environment, string path, string mark, BuildRecord earlier,
        string[] subset, List<Difference> differences, string reason, CancellationToken cancellationToken)
    {
        var filterPath = PartialBuild.WriteFilter(Path.Combine(_directory, "filters"), order.Target, subset);
        var answerPath = _hosts.NewAnswer();
        var cwd = order.Cwd.Length > 0 ? order.Cwd : Path.GetDirectoryName(order.Target)!;
        var restore = order.Restore && PartialBuild.NeedsRestore(earlier, differences);
        try
        {
            return _hosts.Use<BuildAnswer?>(environment, cwd, process =>
            {
                var began = FileState.Now;
                var traces = process.NewTrace();
                Directory.CreateDirectory(Path.GetDirectoryName(mark)!);
                File.WriteAllLines(mark, [process.Id.ToString(), began.ToString(), traces]);
                HostAnswer answer;
                try
                {
                    answer = process.Ask(new HostOrder
                    {
                        Op = "build", Answer = answerPath, Projects = [filterPath], Properties = properties, Restore = restore, Cores = _cores,
                        Trace = traces, Compiler = order.Compiler, Root = order.Root, CompileAll = false,
                        Cwd = cwd, Verbosity = order.Verbosity, Summary = order.Summary,
                    }, cancellationToken, HostProcess.StuckOf(environment));
                }
                catch (OperationCanceledException)
                {
                    Recover(mark, order.Root);
                    throw;
                }
                if (process.Stalled is not null || !process.IsAlive || answer.Error is not null)
                {
                    if (answer.Error is not null)
                        process.Dispose();
                    Recover(mark, order.Root);
                    return null;
                }
                var names = _hosts.Variables.In(answer.Imported, answer.TaskAssemblies);
                if (!_hosts.Accepts(process, environment, answer.IsSuccess || answer.Imported.Length > 0 && !answer.Messages.Any(line => line.Contains("error MSB", StringComparison.Ordinal)) ? names : Variables.Everything))
                {
                    Recover(mark, order.Root);
                    return null;
                }
                // Правка проекта могла сослаться на новую переменную: запись ложится туда, где её найдёт сборка с теми же значениями.
                RecordPath(order, properties, environment, out var key);
                _hosts.Variables.Add(key, names);
                var place = RecordPath(order, properties, environment, out _);
                var output = string.Concat(answer.Messages.Select(line => line + "\n"));
                var watch = Stopwatch.StartNew();
                if (!answer.IsSuccess)
                {
                    // Часть результатов уже новая, и прежняя запись о них не знает.
                    _records.TryRemove(path, out _);
                    if (File.Exists(path))
                        File.Move(path, path + Spoiled, overwrite: true);
                    process.Traces(traces);
                    File.Delete(mark);
                    return new BuildAnswer { IsFailed = true, Output = output, Console = answer.Console, Work = $"ran the targets for {subset.Length} of {earlier.Scopes.Length} projects: {reason}" };
                }
                var (hosts, nodes, old, files) = process.Traces(traces);
                var trace = Trace.Read(files, hosts, nodes, old, [.. _roots.Keys], order.Root, [_directory, .. _home], order.Compiler, [.. answer.Isolated.Select(task => task[1])]);
                if (!files.Any(file => hosts.Contains(file) && !nodes.Contains(file)) || !trace.IsHostSeen || trace.Opaque.Count > 0)
                {
                    File.Delete(mark);
                    return null;
                }
                var affectedSet = new HashSet<string>(subset, StringComparer.Ordinal);
                if (PartialBuild.WroteOutside(trace, earlier, affectedSet, order.Root))
                {
                    File.Delete(mark);
                    return null;
                }
                foreach (var assembly in answer.Isolated.Select(task => task[1]).Where(File.Exists))
                    trace.Add(assembly, FileUse.Host);
                bool IsSeparate(string[] task) => trace.Separate.Contains(task[1]);
                string Named(string[] task) => $"the task {task[0]} of {task[1]}";
                string[] isolated = [.. answer.Isolated.Where(IsSeparate).Select(Named)], uncertain = [.. answer.Uncertain, .. answer.Isolated.Where(task => !IsSeparate(task)).Select(Named)];
                if (isolated.Length > 0 || uncertain.Length > 0)
                {
                    File.Delete(mark);
                    return null;
                }
                Merge(process, trace, order.Root);
                var exists = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
                var repeated = new Dictionary<string, Compilation>(StringComparer.Ordinal);
                foreach (var one in answer.Compilations.AsParallel().AsOrdered().Select(command => CompilationReader.Read(command, order.Compiler, exists)))
                    repeated[one.Assembly] = one;
                var ours = repeated.Values.Where(one => one.IsOurs).ToArray();
                var includedAll = new string[]?[ours.Length];
                Parallel.For(0, ours.Length, index => includedAll[index] = _compiler.IncludedFiles(ours[index].Args, ours[index].Directory));
                for (var index = 0; index < ours.Length; index++)
                {
                    if (includedAll[index] is not { } included)
                    {
                        File.Delete(mark);
                        return null;
                    }
                    if (included.Length > 0)
                        repeated[ours[index].Assembly] = ours[index] with { Inputs = [.. ours[index].Inputs.Union(included, StringComparer.Ordinal)] };
                }
                foreach (var one in repeated.Values)
                {
                    foreach (var input in one.Inputs)
                        trace.Add(input, FileUse.None);
                    foreach (var file in one.Outputs)
                        trace.Add(file, FileUse.Output);
                }
                foreach (var input in answer.CompileInputs)
                    trace.Add(input, FileUse.None);
                if (Fault.MissedImport)
                    foreach (var imported in answer.Imports.Where(imported => imported.EndsWith(".props", StringComparison.Ordinal)))
                        trace.Files.Remove(imported);
                if (Facts.Observe(trace, order.Root, _hosts.Shared, began, earlier.Facts, out _) is not { } partialFacts)
                {
                    File.Delete(mark);
                    return null;
                }
                BuiltProject[] builtProjects = [.. answer.Outputs.Select(one => new BuiltProject(one.Project, one.Framework, one.Directory, one.Assembly))];
                var partialScopes = PartialBuild.Enrich(answer.Scopes, trace.Commands, answer, order.Root);
                var partialChecks = Checks.Of(trace.Commands, answer, partialFacts, earlier, order.Root);
                var merged = PartialBuild.Merge(earlier, answer, trace, partialFacts, builtProjects, [.. repeated.Values], partialScopes, partialChecks, isolated, uncertain);
                if (merged.Facts.Compare().Count > 0)
                {
                    File.Delete(mark);
                    return null;
                }
                Remember(place, merged);
                File.Delete(mark);
                return new BuildAnswer
                {
                    Projects = merged.Projects,
                    Output = output,
                    Console = answer.Console,
                    Work = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"ran the targets for {subset.Length} of {earlier.Scopes.Length} projects in {answer.Seconds:F1} s, recorded them in {watch.Elapsed.TotalSeconds:F1} s: ") + reason,
                };
            }, cancellationToken);
        }
        finally
        {
            File.Delete(answerPath);
            File.Delete(filterPath);
        }
    }

    private void Merge(HostProcess process, Trace trace, string root)
    {
        if (_outsideOf != process.Id)
            _outside.Clear();
        _outsideOf = process.Id;
        var prefix = root + Path.DirectorySeparatorChar;
        foreach (var (path, use) in _outside)
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
                trace.Files.TryAdd(path, use);
        string[] others = [.. _roots.Keys.Select(other => other + Path.DirectorySeparatorChar)];
        foreach (var (path, use) in trace.Files)
            if (!others.Any(other => path.StartsWith(other, StringComparison.Ordinal)))
                _outside[path] = use;
    }

    // Состояние перед целями

    /// <summary>
    /// Цели верят времени записи. Правка со старым временем осталась бы незамеченной, а испорченный результат — на месте.
    /// </summary>
    private void Prepare(BuildRecord record, List<Difference> differences, string root)
    {
        var broken = new List<string>();
        var (prefix, isUnseen, now) = (root + Path.DirectorySeparatorChar, false, DateTime.UtcNow);
        // Время самого нового результата: вход новее него заметит любая цель.
        var newest = new Lazy<long>(() => record.Facts.Paths.Where(path => (record.Facts.UseOf(path) & FileUse.Output) != 0).Select(path => FileState.Of(path)?.Written ?? 0).DefaultIfEmpty().Max());
        foreach (var (path, kind) in differences)
        {
            if (kind == Change.Removed)
                continue;
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
            {
                // Чужому файлу время менять нельзя.
                isUnseen |= (record.Facts.UseOf(path) & FileUse.Output) == 0 && FileState.Of(path) is { IsDirectory: false } state && state.Written <= newest.Value;
                continue;
            }
            if ((record.Facts.UseOf(path) & FileUse.Output) != 0 && !IsRestore(path))
            {
                if (File.Exists(path) && Facts.Hash(path) is var hash && !_records.Values.Any(other => other != record && other.Facts.HashOf(path) == hash))
                    broken.Add(path);
            }
            else if (File.Exists(path))
            {
                File.SetLastWriteTimeUtc(path, now);
                // У ссылки меняется её собственное время, а цели смотрят на файл, на который она ведёт; время может не опередить результат и при совпадении шага часов.
                isUnseen |= FileState.Of(path) is { } state && state.Written <= newest.Value;
            }
            else if (kind == Change.Added && Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is null && !GeneratedFiles.IsInOutputs(path, root) && !path.EndsWith(Path.DirectorySeparatorChar + ".git", StringComparison.Ordinal))
            {
                // Новая папка целиком (переключение ветки, перенос) может принести файлы со старым временем.
                foreach (var file in Directory.EnumerateFiles(path, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    if (GeneratedFiles.IsInOutputs(file, root) || File.ResolveLinkTarget(file, returnFinalTarget: false) is not null)
                        continue;
                    if (FileState.Of(file) is { IsDirectory: false } state && state.Written <= newest.Value)
                    {
                        File.SetLastWriteTimeUtc(file, now);
                        isUnseen |= FileState.Of(file) is { } updated && updated.Written <= newest.Value;
                    }
                }
            }
        }
        // Правку со старым временем цели не увидят, пока на месте то, что из неё сделано.
        if (isUnseen)
            Clear(record, root);
        // Список сборок с переводами зависит от того, какие есть файлы, а цель, которая его пишет, сверяет только их время.
        if (differences.Any(difference => difference.Kind != Change.Edited && (record.Facts.UseOf(difference.Path) & FileUse.Output) == 0))
            Age(record.Facts.Paths.Where(path => path.EndsWith(".deps.json", StringComparison.Ordinal) && path.StartsWith(prefix, StringComparison.Ordinal) && (record.Facts.UseOf(path) & FileUse.Output) != 0));
        if (differences.Count > 0)
            foreach (var path in GeneratedFiles.Among([.. record.Markers.Where(File.Exists)], root))
                File.Delete(path);
        broken.RemoveAll(path => !File.Exists(path));
        var generated = GeneratedFiles.Among(broken, root).ToHashSet(StringComparer.Ordinal);
        foreach (var path in broken)
        {
            if (generated.Contains(path))
                File.Delete(path);
            else
                // git о файле не знает, и удалять его нельзя: вдруг он чей-то. Старый файл цели перепишут сами.
                File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddYears(30));
        }
    }

    /// <summary>Цели перепишут эти файлы: любой их вход новее.</summary>
    private static void Age(IEnumerable<string> paths)
    {
        foreach (var path in paths.Where(File.Exists))
            File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddYears(30));
    }

    /// <summary>
    /// Стирает результаты, кроме файлов восстановления: их имена постоянны, а устаревшие NuGet перепишет сам.
    /// Пустые папки, которые git велел не замечать, убирает снизу вверх: цели вроде !Exists('node_modules') смотрят на саму папку.
    /// </summary>
    private static void Clear(BuildRecord record, string root, BuildRecord? earlier = null)
    {
        var prefix = root + Path.DirectorySeparatorChar;
        static bool ExistsAsFileOrLink(string path) => File.Exists(path) || new FileInfo(path).LinkTarget is not null;
        var deleted = GeneratedFiles.Among([.. record.Facts.Paths.Where(path => (record.Facts.UseOf(path) & FileUse.Output) != 0).Concat(record.Facts.OnlyListed.Where(path => GeneratedFiles.IsInOutputs(path, root)))
            .Where(path => path.StartsWith(prefix, StringComparison.Ordinal) && !IsRestore(path) && ExistsAsFileOrLink(path))], root);
        foreach (var path in deleted)
            File.Delete(path);
        // Чего git не велит не замечать, удалять нельзя: вдруг оно чьё-то.
        Age(record.Facts.Paths.Where(path => (record.Facts.UseOf(path) & FileUse.Output) != 0 && path.StartsWith(prefix, StringComparison.Ordinal) && !IsRestore(path)));
        // Папки, оставшиеся пустыми после удаления результатов, и пустые папки самой сборки.
        var folders = new HashSet<string>(StringComparer.Ordinal);
        void Collect(string? folder)
        {
            for (; folder is not null && folder.StartsWith(prefix, StringComparison.Ordinal) && folders.Add(folder); folder = Path.GetDirectoryName(folder))
            {
            }
        }
        foreach (var path in deleted)
            Collect(Path.GetDirectoryName(path));
        foreach (var folder in record.Facts.Made.Concat(earlier?.Facts.Made ?? []))
            Collect(folder);
        foreach (var folder in GeneratedFiles.Among([.. folders.Where(Directory.Exists)], root).OrderByDescending(path => path.Length))
            if (Directory.Exists(folder) && new DirectoryInfo(folder).LinkTarget is null && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
    }

    /// <summary>
    /// Файлы SDK, которые остаются от прошлой сборки по праву: отметка о копировании и исходник сборки с переводами, которую цель проверила.
    /// </summary>
    private static bool IsBookkeeping(string path, Trace trace) => IsRestore(path) || path.EndsWith(".Up2Date", StringComparison.Ordinal)
        || path.EndsWith(".resources.cs", StringComparison.Ordinal) && trace.Files.ContainsKey(Path.ChangeExtension(path, ".dll"));

    internal static bool IsRestore(string path) => Path.GetFileName(path) is var name && (name is "project.assets.json" or "project.nuget.cache" || name.EndsWith(".nuget.g.props", StringComparison.Ordinal)
        || name.EndsWith(".nuget.g.targets", StringComparison.Ordinal) || name.EndsWith(".nuget.dgspec.json", StringComparison.Ordinal));

    /// <summary>
    /// Убирает за прерванной сборкой: недописанный файл новее своих входов, и цели сочли бы его готовым.
    /// </summary>
    /// <returns>Причина выполнять цели или null, если прерванной сборки не было.</returns>
    private static string? Recover(string mark, string root)
    {
        if (!File.Exists(mark))
            return null;
        var lines = File.ReadAllLines(mark);
        if (Neighbour.Undo(lines))
        {
            File.Delete(mark);
            return null;
        }
        if (lines is [var process, var began, var traces])
        {
            Finish(int.Parse(process), "sfah-engine.dll", "/MSBuild\0--sdk\0");
            // Программы из задач переживают того, кто их запустил, и продолжают писать. Свои узнаются по папке записей в окружении.
            for (var isQuiet = false; !isQuiet && Directory.Exists(traces);)
            {
                isQuiet = true;
                foreach (var file in Directory.GetFiles(traces))
                    if (int.TryParse(Path.GetFileName(file).Split('-')[0], out var id) && Finish(id, traces))
                        isQuiet = false;
            }
            var trace = Trace.Read(Directory.Exists(traces) ? Directory.GetFiles(traces) : [], new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), [], root, [], "", []);
            var since = long.Parse(began);
            string[] written = [.. trace.WrittenFolders.Where(folder => folder.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && Directory.Exists(folder))
                .SelectMany(Directory.EnumerateFiles).Where(file => FileState.Of(file) is { } state && state.Changed >= since && IsOurs(file))];
            // Рядом могла появиться и правка пользователя: её трогать нельзя. Компилятор не прослежен, но пишет он только в папки результатов.
            bool IsOurs(string file) => (trace.Files.GetValueOrDefault(file) & FileUse.Output) != 0 || GeneratedFiles.IsInOutputs(file, root);
            var generated = GeneratedFiles.Among(written, root).ToHashSet(StringComparer.Ordinal);
            foreach (var file in written)
            {
                if (generated.Contains(file))
                    File.Delete(file);
                else
                    File.SetLastWriteTimeUtc(file, DateTime.UnixEpoch.AddYears(30));
            }
        }
        File.Delete(mark);
        return "the previous build was interrupted";
    }

    /// <summary>Завершает процесс прерванной сборки, если под этим номером всё ещё он.</summary>
    /// <param name="marks">Что из этого должно стоять в его команде или окружении.</param>
    private static bool Finish(int id, params string[] marks)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            var description = Processes.Describe(id);
            if (!marks.Any(mark => description.Contains(mark, StringComparison.Ordinal)))
                return false;
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            return true;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            // Его уже нет.
            return false;
        }
    }

    public void Dispose() => _hosts.Dispose();
}
