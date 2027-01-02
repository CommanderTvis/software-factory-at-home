using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Sfah.Engine;

namespace Sfah.Worker.Engine;

/// <summary>
/// Правка файлов, которые читает только компилятор или которые только копируются. Компиляции повторяются по запомненным командам в порядке
/// зависимостей, копии — по запомненным парам. Всё, в чём есть сомнение, — отказ: цели MSBuild доделают работу с любого места.
/// </summary>
internal sealed partial class QuickEdit(CompilerHost compiler, BuildRecord record, BuildOrder order, IReadOnlyDictionary<string, string> environment, Steps steps, Neighbour? neighbour = null)
{
    public string? Refusal { get; private set; }

    private sealed class Refused(string reason) : Exception(reason);

    /// <summary>null: нужны цели, причина в <see cref="Refusal"/>.</summary>
    public BuildAnswer? Run(List<Difference> differences, CancellationToken cancellationToken)
    {
        try
        {
            return neighbour is not null ? RunOrRefuse(differences, cancellationToken)
                : record.Facts.Attempt(() => RunOrRefuse(differences, cancellationToken), answer => !answer.IsFailed);
        }
        catch (Refused refused)
        {
            Refusal = refused.Message;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            Refusal = e.Message;
        }
        return null;
    }

    private BuildAnswer RunOrRefuse(List<Difference> differences, CancellationToken cancellationToken)
    {
        if (record.IsOpaque)
            throw new Refused(record.OpaqueReason);
        if ((neighbour is null ? record.Checks.Repeated : record.Checks.Moved) is { } check)
            throw new Refused(check);
        var sources = record.Copies.ToLookup(pair => pair.From, pair => pair.To, StringComparer.Ordinal);
        var origins = record.Copies.ToLookup(pair => pair.To, pair => pair.From, StringComparer.Ordinal);
        var inputs = record.Compilations.SelectMany(one => one.Inputs.Select(input => (input, one))).ToLookup(pair => pair.input, pair => pair.one, StringComparer.Ordinal);
        var edited = new Dictionary<string, (FileState State, string Hash)>(StringComparer.Ordinal);
        foreach (var (path, kind) in differences)
        {
            Demand(kind == Change.Edited, path, kind == Change.Added ? "appeared" : "disappeared");
            var use = record.Facts.UseOf(path);
            Demand((use & FileUse.Output) == 0, path, "an output that something else changed");
            Demand(record.Facts.HashOf(path) is not null && path.StartsWith(order.Root + Path.DirectorySeparatorChar, StringComparison.Ordinal), path, "changed outside of the worktree");
            Demand(!record.Imports.Contains(path), path, "a project file");
            CheckReaders(path, use);
            Demand(inputs.Contains(path) || sources.Contains(path), path, "it is not known what it affects");
            // Состояние снимается до чтения: если файл изменится во время работы, следующая сборка увидит разницу.
            var state = FileState.Of(path);
            Demand(state is { IsDirectory: false }, path, "disappeared");
            edited[path] = (state!.Value, Facts.Hash(path));
        }

        var compiled = Compile(edited.Keys, inputs, cancellationToken, out var output, out var changed, out var count);
        if (!compiled)
            return new BuildAnswer { IsFailed = true, Output = output, Console = StockConsole.Compose(order, BuiltAnyway(inputs), output, isFailed: true), Work = $"compiled {count}" };
        var copied = Copy(edited.ToDictionary(pair => pair.Key, pair => pair.Value.Hash, StringComparer.Ordinal), changed, sources, origins, inputs);

        var missed = Fault.StaleReference || Fault.LateCopy ? null : _expected.Keys.FirstOrDefault(target => !_waiting.Keys.Any(step => step.Target == target));
        Demand(missed is null, missed ?? "", "public members of its references changed, and a task of a package reads them");

        foreach (var (path, (state, hash)) in edited)
            if (FileState.Of(path) == state)
                record.Facts.Update(path, hash);
        return new BuildAnswer { Output = output + string.Concat(record.Messages.Select(line => line + "\n")), Console = StockConsole.Compose(order, record.Said, output), Work = $"compiled {count}, copied {copied}" };
    }

    /// <summary>Проекты, которые dotnet build собрал бы, несмотря на ошибку в соседнем: их строки остаются в выводе.</summary>
    private HostLine[] BuiltAnyway(ILookup<string, Compilation> inputs)
    {
        var copies = record.Copies.Concat(record.ReferenceCopies).ToLookup(pair => pair.From, pair => pair.To, StringComparer.Ordinal);
        var lost = new HashSet<Compilation>(_failed.Keys, ReferenceEqualityComparer.Instance);
        var files = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(lost.SelectMany(one => one.Outputs));
        while (queue.TryDequeue(out var file))
        {
            if (!files.Add(file))
                continue;
            foreach (var next in copies[file])
                queue.Enqueue(next);
            foreach (var reader in inputs[file].Where(lost.Add))
                foreach (var next in reader.Outputs)
                    queue.Enqueue(next);
        }
        return [.. record.Said.Where(line => !line.IsWarning && line.Text.Split(" -> ") is [_, var path] && !files.Contains(path))];
    }

    private readonly ConcurrentDictionary<Compilation, byte> _failed = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Могла ли правка оставить на диске результат, которого у сборки с нуля не было бы. Компилятор и копирование убирают за собой сами,
    /// а что писала своя цель по исчезнувшему файлу, не знает никто.
    /// </summary>
    public bool LeavesLeftovers(Difference difference)
    {
        var (path, kind) = difference;
        // Новый исходник только добавляет. Другой новый файл может оказаться условным импортом и что-то выключить.
        if (kind == Change.Added)
            return Path.GetExtension(path).ToLowerInvariant() is not (".cs" or ".cshtml" or ".razor");
        try
        {
            CheckReaders(path, record.Facts.UseOf(path));
        }
        catch (Refused)
        {
            return true;
        }
        return record.Imports.Contains(path) || !record.Copies.Any(pair => pair.From == path) && !record.Compilations.Any(one => one.Inputs.Contains(path, StringComparer.Ordinal));
    }

    private static void Demand(bool condition, string path, string reason)
    {
        if (!condition)
            throw new Refused($"{path}: {reason}");
    }

    /// <param name="isSameSurface">Открытые члены этой сборки прежние.</param>
    private void CheckReaders(string path, FileUse use, bool isSameSurface = false)
    {
        // Имя и версии сборки, которую компилирует движок, не меняются: иначе он отказывается от правки сам, см. CompileOne.
        Demand(!record.Readers.TryGetValue(path, out var reader) || reader.StartsWith('~') && _built.Value.Contains(path) || reader.StartsWith(HostStep.Mark) && record.Steps.Any(step => step.Target == path) || isSameSurface && reader.StartsWith('='), path, $"read by {reader}");
        if (!isSameSurface)
            foreach (var step in _byReference.Value[path])
                _expected[step.Target] = 0;
        Demand((use & FileUse.Tool) == 0 && (use & (FileUse.ToolAsked | FileUse.Indifferent)) != FileUse.ToolAsked, path, "seen by a program that a target runs");
        var isolated = (use & FileUse.Node) == 0 ? null : record.Isolated.FirstOrDefault(task => Branch.MayRead(task, path));
        Demand(isolated is null, path, $"may have been read by {isolated}");
        var uncertain = (use & (FileUse.Host | FileUse.HostAsked)) == 0 ? null : record.Uncertain.FirstOrDefault(task => Branch.MayRead(task, path));
        Demand(uncertain is null, path, $"may have been read by {uncertain}");
    }

    /// <summary>Всё, что пишет компилятор, и копии этого.</summary>
    private readonly Lazy<HashSet<string>> _built = new(record.Compiled);

    /// <summary>Компиляции нового worktree, чью ссылочную сборку нельзя взять у соседа.</summary>
    private readonly HashSet<Compilation> _awaited = new(ReferenceEqualityComparer.Instance);

    /// <summary>Компиляции нового worktree, которым перенос не подошёл.</summary>
    private readonly ConcurrentDictionary<Compilation, byte> _deferred = new(ReferenceEqualityComparer.Instance);

    /// <summary>По ссылке: задачи после компиляции, которые её читают.</summary>
    private readonly Lazy<ILookup<string, HostStep>> _byReference = new(() => record.Steps.SelectMany(step => step.Parameters.Where(parameter => parameter[0] == HostStep.References).SelectMany(parameter => parameter.Skip(1)).Select(path => (path, step)))
        .ToLookup(pair => pair.path, pair => pair.step, StringComparer.Ordinal));

    /// <summary>Сборки, которые нужно доработать заново из-за новых ссылок.</summary>
    private readonly ConcurrentDictionary<string, byte> _expected = new(StringComparer.Ordinal);

    /// <summary>Задачи, которые ждут конца всех компиляций, и что проверить после каждой.</summary>
    private readonly ConcurrentDictionary<HostStep, Action> _waiting = new(ReferenceEqualityComparer.Instance);

    /// <summary>По копии: результат компиляции, с которого она снята.</summary>
    private readonly Lazy<Dictionary<string, string>> _compiledOf = new(() =>
    {
        var copies = record.Copies.ToLookup(pair => pair.From, pair => pair.To, StringComparer.Ordinal);
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var assembly in record.Compilations.Select(one => one.Assembly))
            for (var queue = new Queue<string>(copies[assembly]); queue.TryDequeue(out var copy);)
                if (found.TryAdd(copy, assembly))
                    foreach (var next in copies[copy])
                        queue.Enqueue(next);
        return found;
    });

    /// <summary>Новые сборки, у которых открытые члены прежние.</summary>
    private readonly ConcurrentDictionary<string, byte> _sameSurface = new(StringComparer.Ordinal);

    /// <summary>По результату компиляции: его копии, которые читают другие компиляции.</summary>
    private readonly Dictionary<string, string[]> _early = new(StringComparer.Ordinal);

    /// <summary>Повторяет компиляции, у которых изменились входы, и тех, до кого дошла новая ссылочная сборка.</summary>
    /// <param name="changed">Записанные файлы с новым содержимым.</param>
    private bool Compile(IEnumerable<string> edited, ILookup<string, Compilation> inputs, CancellationToken cancellationToken, out string output, out Dictionary<string, string> changed, out int count)
    {
        var fresh = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var stale = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        foreach (var path in edited)
            stale[path] = 0;
        var published = record.ReferenceCopies.ToLookup(pair => pair.From, pair => pair.To, StringComparer.Ordinal);
        var ready = record.ReferenceCopies.Select(pair => pair.To).ToHashSet(StringComparer.Ordinal);
        var producers = new Dictionary<string, Compilation>(StringComparer.Ordinal);
        foreach (var one in record.Compilations)
            foreach (var file in one.Outputs.Concat(one.Reference.Length > 0 ? published[one.Reference] : []))
                producers[file] = one;
        // Один и тот же файл пишут, например, все target framework с общим DocumentationFile. Остаётся он от последнего, и после правки последним
        // обязан быть тот же, что и в полной сборке: в записи компиляции стоят по порядку их начала. Если повторён только ранний, поздний повторяется за ним.
        var shared = new Dictionary<Compilation, Compilation[]>(ReferenceEqualityComparer.Instance);
        var writers = new Dictionary<string, Compilation>(StringComparer.Ordinal);
        foreach (var one in record.Compilations)
        {
            if (one.Outputs.Select(writers.GetValueOrDefault).OfType<Compilation>().Distinct().ToArray() is { Length: > 0 } earlier)
                shared[one] = earlier;
            foreach (var file in one.Outputs)
                writers[file] = one;
        }
        // Без ссылочной сборки зависимый проект читает копию из bin, поэтому она нужна раньше остальных копий.
        var copies = record.Copies.ToLookup(pair => pair.From, pair => pair.To, StringComparer.Ordinal);
        foreach (var one in record.Compilations)
            foreach (var file in one.Outputs)
            {
                var found = new HashSet<string>(StringComparer.Ordinal);
                for (var queue = new Queue<string>(copies[file]); queue.TryDequeue(out var copy);)
                    if (found.Add(copy))
                        foreach (var next in copies[copy])
                            queue.Enqueue(next);
                if (found.Where(inputs.Contains).ToArray() is not { Length: > 0 } read)
                    continue;
                _early[file] = read;
                foreach (var copy in read)
                    producers.TryAdd(copy, one);
            }

        var printed = new ConcurrentDictionary<Compilation, string>(ReferenceEqualityComparer.Instance);
        var isFailed = false;
        if (neighbour is not null)
        {
            // Почти всё можно перенести от соседа без компиляции, а зависимому проекту нужны только открытые члены, и они почти всегда соседские.
            // Поэтому сначала ссылочные сборки берутся готовыми, ждать некого, и каждый проект переносится, если может. Остальные компилируются
            // потом обычным порядком: начни они сразу, компилировать их пришлось бы второй раз, когда сменится ссылка. Если в сборке есть хеши
            // путей, соседская заведомо не подойдёт, и зависимые ждут свою.
            foreach (var one in record.Compilations.Where(one => one.Reference.Length > 0 && AssemblySignature.DependsOnPlace(neighbour.Original(one.Reference), neighbour.Commit == record.Commit ? "" : neighbour.Commit)))
            {
                _awaited.Add(one);
                ready.ExceptWith(published[one.Reference]);
            }
            foreach (var target in record.Compilations.Where(one => one.Reference.Length > 0).SelectMany(one => published[one.Reference]).Where(target => neighbour.Original(target) != target))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(neighbour.Original(target), target, overwrite: true);
            }
            var before = record.Compilations.Where(one => one.Reference.Length > 0 && !_awaited.Contains(one)).ToDictionary(one => one.Reference, one => AssemblySignature.Mvid(neighbour.Original(one.Reference)), StringComparer.Ordinal);
            isFailed = !Round(isFirst: true);
            stale.Clear();
            foreach (var one in isFailed ? [] : record.Compilations.Where(one => one.Reference.Length > 0 && !_awaited.Contains(one) && !_deferred.ContainsKey(one)))
            {
                var isSame = AssemblySignature.Mvid(one.Reference) == before[one.Reference];
                if (isSame)
                    _sameSurface[one.Assembly] = 0;
                foreach (var target in published[one.Reference])
                {
                    CheckReaders(target, record.Facts.UseOf(target), isSame);
                    File.Copy(one.Reference, target, overwrite: true);
                    if (!isSame)
                        stale[target] = 0;
                    fresh[target] = Facts.Hash(target);
                    record.Facts.Update(target, fresh[target]);
                }
            }
        }
        if (!isFailed && !(stale.IsEmpty && _deferred.IsEmpty))
            isFailed = !Round(isFirst: false);
        // Копии в bin ещё старые, поэтому ссылки берутся там, где их оставил компилятор.
        foreach (var (step, check) in isFailed ? [] : _waiting.ToArray())
        {
            var problem = steps.Run(step, path => _compiledOf.Value.GetValueOrDefault(path, path), cancellationToken);
            Demand(problem is null, step.Project, problem!);
            check();
            fresh[step.Target] = Facts.Hash(step.Target);
            record.Facts.Update(step.Target, fresh[step.Target]);
        }
        output = string.Concat(record.Compilations.Where(printed.ContainsKey).Select(one => Printed(printed[one], one)));
        changed = new(fresh, StringComparer.Ordinal);
        count = printed.Count;
        return !isFailed;

        // Каждая компиляция ждёт тех, чьи результаты читает, и тех, кто раньше неё писал тот же файл.
        bool Round(bool isFirst)
        {
            using var failure = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // Отдельные потоки не занимают пул, который нужен параллельному переносу внутри QuickMove, а семафор не даёт
            // создать сотни потоков сразу на больших решениях и позволяет перекрывать ожидание внешнего воркера.
            var limit = Math.Max(Environment.ProcessorCount * 2, 4);
            using var slots = new SemaphoreSlim(limit, limit);
            var isBroken = false;
            var running = new Dictionary<Compilation, Task>(ReferenceEqualityComparer.Instance);
            var wrote = new ConcurrentDictionary<Compilation, byte>(ReferenceEqualityComparer.Instance);
            Task Start(Compilation one)
            {
                if (running.TryGetValue(one, out var started))
                    return started ?? throw new Refused($"{one.Project}: compilations depend on each other in a circle");
                running[one] = null!;
                Task[] needed = [.. one.Inputs.Where(input => !isFirst || !ready.Contains(input)).Select(input => producers.GetValueOrDefault(input)).OfType<Compilation>().Where(other => other != one).Concat(shared.GetValueOrDefault(one) ?? []).Distinct().Select(Start)];
                return running[one] = Task.Run(async () =>
                {
                    await Task.WhenAll(needed);
                    if (Volatile.Read(ref isBroken) || !isFirst && !_deferred.ContainsKey(one) && !one.Inputs.Any(stale.ContainsKey) && !(shared.GetValueOrDefault(one) ?? []).Any(wrote.ContainsKey))
                        return;
                    // Того, чей результат он читает, тоже ещё нет.
                    if (isFirst && one.Inputs.Any(input => !ready.Contains(input) && producers.TryGetValue(input, out var other) && other != one && _deferred.ContainsKey(other)))
                    {
                        _deferred[one] = 0;
                        return;
                    }
                    await slots.WaitAsync(failure.Token);
                    Response answer;
                    try
                    {
                        if (Volatile.Read(ref isBroken))
                            return;
                        answer = await Task.Factory.StartNew(() => CompileOne(one, isFirst && !_awaited.Contains(one) ? null : published, isFirst, stale, fresh, failure.Token), failure.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    }
                    finally
                    {
                        slots.Release();
                    }
                    if (answer.IsPostponed)
                    {
                        _deferred[one] = 0;
                        return;
                    }
                    wrote[one] = 0;
                    printed[one] = answer.Output;
                    if (answer.ExitCode != 0)
                    {
                        _failed[one] = 0;
                        Volatile.Write(ref isBroken, true);
                    }
                }, failure.Token);
            }
            try
            {
                // Первыми в очередь становятся самые большие проекты, чтобы в конце не ждать их одних.
                Task.WhenAll(record.Compilations.OrderByDescending(one => one.Inputs.Length).Select(Start).ToArray()).GetAwaiter().GetResult();
            }
            catch
            {
                // Дальше в эти папки пишут цели, поэтому начатые компиляции нужно дождаться.
                failure.Cancel();
                foreach (var task in running.Values.OfType<Task>())
                    ((IAsyncResult)task).AsyncWaitHandle.WaitOne();
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            return !isBroken;
        }
    }

    /// <summary>Как печатает MSBuild: только сообщения, без заголовка csc.</summary>
    private static string Printed(string output, Compilation one)
    {
        string[] lines = [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r'))];
        string[] messages = [.. lines.Where(line => Message().IsMatch(line))];
        return string.Concat((messages.Length > 0 || lines.Length <= 2 ? messages : lines).Select(line => $"{line} [{one.Project}]\n"));
    }

    [GeneratedRegex(@"(^|: )(fatal )?(error|warning) \w+:")]
    private static partial Regex Message();

    private Response CompileOne(Compilation one, ILookup<string, string>? published, bool isFirst, ConcurrentDictionary<string, byte> stale, ConcurrentDictionary<string, string> fresh, CancellationToken cancellationToken)
    {
        Demand(one.IsOurs, one.Project, "compiled by another compiler");
        foreach (var file in one.Outputs.Where(file => record.Facts.StateOf(file) is not null))
            CheckReaders(file, record.Facts.UseOf(file));
        // В новом worktree прежних файлов ещё нет, сравнивать можно с соседскими.
        var signature = AssemblySignature.Of(neighbour?.Original(one.Assembly) ?? one.Assembly, neighbour?.Root ?? order.Root, neighbour?.Commit ?? record.Commit);
        var isDeferred = _deferred.ContainsKey(one);
        var isAwaited = (isFirst || isDeferred) && _awaited.Contains(one);
        var surface = isAwaited ? AssemblySignature.Surface(neighbour!.Original(one.Reference), neighbour.Commit) : "";
        var mvid = one.Reference.Length > 0 && published is not null && !isAwaited ? AssemblySignature.Mvid(isDeferred ? neighbour!.Original(one.Reference) : one.Reference) : Guid.Empty;
        var request = new Request
        {
            Op = "compile", Args = one.Args, Cwd = one.Directory, Root = order.Root,
            TempDir = environment.GetValueOrDefault("TMPDIR") is { Length: > 0 } temporary ? temporary : Path.GetTempPath(), LibDir = environment.GetValueOrDefault("LIB"), IsReadyOnly = isFirst && neighbour is not null,
        };
        Response answer;
        try
        {
            answer = compiler.OnCompilerThread(() => compiler.Compile(request, cancellationToken));
        }
        catch (Exception e) when ((e as AggregateException)?.InnerException is OutOfMemoryException || e is OutOfMemoryException)
        {
            Console.Error.WriteLine($"{one.Project}: не хватило памяти, компилирует стоковый csc");
            answer = compiler.CompileOutside(request, cancellationToken);
        }
        if (answer.Error is not null || answer.Unexplained)
            throw new Refused($"{one.Project}: {answer.Error ?? "the compiler failed without a reason"}");
        if (answer.IsPostponed)
            return answer;
        // Ссылки на диске нет: ошиблась не правка, а порядок, который движок вывел из записи.
        Demand(answer.ExitCode == 0 || !answer.Output.Contains("error CS0006", StringComparison.Ordinal), one.Project, "a reference is missing");
        if (answer.ExitCode != 0)
            return answer;
        var isSameReference = one.Reference.Length > 0 && published is not null && (isAwaited ? AssemblySignature.Surface(one.Reference, record.Commit) == surface : AssemblySignature.Mvid(one.Reference) == mvid);
        if (isSameReference)
            _sameSurface[one.Assembly] = 0;
        void CheckSignature() => Demand(AssemblySignature.Of(one.Assembly, order.Root, record.Commit) == signature, one.Project, "the name, version, references or attributes of the assembly changed");
        if (record.Steps.FirstOrDefault(step => step.Target == one.Assembly) is { } step)
        {
            Demand(!_early.ContainsKey(one.Assembly), one.Project, "other projects are compiled with an assembly that a task of a package rewrites");
            _waiting[step] = CheckSignature;
        }
        else
        {
            CheckSignature();
        }
        // Правка могла назвать файл, которого раньше никто не читал. Запись о нём не знает, и следующая его правка прошла бы незамеченной.
        var included = compiler.IncludedFiles(one.Args, one.Directory);
        Demand(included is not null, one.Project, "the name of the signing key in the source is not a plain string");
        var unknown = included!.FirstOrDefault(file => !one.Inputs.Contains(file, StringComparer.Ordinal));
        Demand(unknown is null, unknown ?? "", "the compiler did not read it before");
        foreach (var file in one.Outputs.Where(File.Exists))
        {
            Demand(record.Facts.StateOf(file) is not null, file, "the compiler did not write it before");
            Changed(file);
        }
        // Как задача CopyRefAssembly: ссылочная сборка с прежним номером не копируется, и зависимые проекты не компилируются.
        if (published is not null && one.Reference.Length > 0 && AssemblySignature.Mvid(one.Reference) != mvid)
        {
            var isSameSurface = isAwaited && isSameReference;
            foreach (var target in published[one.Reference])
            {
                CheckReaders(target, record.Facts.UseOf(target), isSameSurface);
                if (Fault.StaleReference)
                    continue;
                File.Copy(one.Reference, target, overwrite: true);
                Changed(target);
            }
        }
        else if (isDeferred && one.Reference.Length > 0)
        {
            // Соседская и оказалась той самой: зависимые уже перенесены с ней.
            foreach (var target in published![one.Reference])
            {
                CheckReaders(target, record.Facts.UseOf(target), isSameSurface: true);
                fresh[target] = Facts.Hash(target);
                record.Facts.Update(target, fresh[target]);
            }
        }
        return answer;

        void Changed(string file)
        {
            var hash = Facts.Hash(file);
            foreach (var copy in Fault.LateCopy ? [] : _early.GetValueOrDefault(file) ?? [])
            {
                CheckReaders(copy, record.Facts.UseOf(copy), IsSameSurface(file, copy));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy, overwrite: true);
                Changed(copy);
            }
            if (neighbour is not null || hash != record.Facts.HashOf(file))
            {
                fresh[file] = hash;
                stale[file] = 0;
            }
            // Время записи меняется и у файла с прежним содержимым.
            record.Facts.Update(file, hash);
        }
    }

    /// <summary>Копия сборки, у которой поменялись только тела методов.</summary>
    private bool IsSameSurface(string from, string to)
    {
        if (!_sameSurface.ContainsKey(from))
            return false;
        _sameSurface[to] = 0;
        return true;
    }

    private int Copy(Dictionary<string, string> edited, Dictionary<string, string> changed, ILookup<string, string> sources, ILookup<string, string> origins, ILookup<string, Compilation> inputs)
    {
        var contents = new Dictionary<string, string>(changed, StringComparer.Ordinal);
        foreach (var (path, hash) in edited)
            contents[path] = hash;
        var queue = new Queue<string>(contents.Keys);
        var plan = new List<(string From, string To, string Hash)>();
        while (queue.TryDequeue(out var from))
        {
            foreach (var to in sources[from])
            {
                if (contents.TryGetValue(to, out var known))
                {
                    Demand(known == contents[from], to, "different files are copied to it");
                    continue;
                }
                CheckReaders(to, record.Facts.UseOf(to), IsSameSurface(from, to));
                // Копии компиляций уже разнесены, остальные делаются после всех компиляций: та, что читает такую копию, увидела прежнюю.
                Demand(Fault.LateCopy || !inputs.Contains(to) || contents[from] == record.Facts.HashOf(to), to, "a copy that is compiled");
                contents[to] = contents[from];
                plan.Add((from, to, contents[from]));
                queue.Enqueue(to);
            }
        }
        // Файл, у которого было два одинаковых источника, получает содержимое того, что скопирован последним. Который это, запись не говорит.
        // Ранние копии, которых ждали компиляции, здесь тоже на счету, хотя в плане их нет.
        foreach (var (to, hash) in contents)
            Demand(origins[to].All(origin => (contents.GetValueOrDefault(origin) ?? record.Facts.HashOf(origin)) == hash), to, "different files are copied to it");
        if (Fault.StaleCopy && plan.Count > 0)
            plan.RemoveAt(plan.Count - 1);
        // Копия берётся из уже готового файла, поэтому порядок обхода важен, а файлы одного уровня независимы.
        foreach (var level in Levels(plan))
        {
            Parallel.ForEach(level, pair =>
            {
                File.Copy(pair.From, pair.To, overwrite: true);
                record.Facts.Update(pair.To, pair.Hash);
            });
        }
        return plan.Count;
    }

    private static IEnumerable<List<(string From, string To, string Hash)>> Levels(List<(string From, string To, string Hash)> plan)
    {
        var level = new List<(string From, string To, string Hash)>();
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in plan)
        {
            if (written.Contains(pair.From))
            {
                yield return level;
                level = [];
                written.Clear();
            }
            level.Add(pair);
            written.Add(pair.To);
        }
        if (level.Count > 0)
            yield return level;
    }
}
