using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Sfah.Worker;

/// <summary>
/// Собирает папки сборки по записи прошлой сборки: компилирует проекты, у которых изменились входы, и повторяет копии. Договор тот же, что у
/// любой сборки: проект, конфигурация и worktree на входе, а на выходе готовые папки, ошибки компилятора или отказ с причиной.
/// </summary>
internal sealed class OutputBuilder(CompilerHost host, ProjectPlans plans, FileHashes hashes, string cacheDirectory, string dotnet, string sdkVersion)
{
    private static readonly DateTime s_distrusted = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // Сколько последних записей сравнивать с worktree.
    private const int Candidates = 8;

    private readonly ConcurrentDictionary<string, Emitted> _emitted = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _busy = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (BuildRecord Record, PlanFiles Files)> _records = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<CopiedFile>> _earlier = new(StringComparer.Ordinal);
    private readonly string _directory = Path.Combine(cacheDirectory, "outputs");
    private readonly string _dotnetRoot = Path.GetDirectoryName(Path.GetFullPath(dotnet))! + Path.DirectorySeparatorChar;

    /// <summary>Запоминает компиляцию, которую вызвала записываемая сборка.</summary>
    public Response Note(Request request, Response response)
    {
        if (request.Target.Length == 0 || response.ExitCode != 0 || response.Error is not null)
            return response;
        string[] args = [.. ProjectPlans.WithoutShadowed(CompilerHost.ExpandResponseFiles(request.Args, request.Cwd), request.Root, request.Cwd)];
        if (host.OutputsOf(request with { Args = args }) is { } outputs)
            _emitted[outputs[0]] = new Emitted(args, request.Cwd, outputs, [.. outputs.Select(path => hashes.Get(path).Hash)], Diagnostics(response));
        return response;
    }

    /// <summary>Вывод компилятора без заголовка с версией и авторскими правами.</summary>
    private static string Diagnostics(Response response) => string.Concat(response.Output.Split('\n')
        .Where(line => line.Trim().Length > 0 && !line.StartsWith("Microsoft (R) ", StringComparison.Ordinal) && !line.StartsWith("Copyright (C) Microsoft", StringComparison.Ordinal)).Select(line => line + "\n"));

    // Настройки над worktree MSBuild берёт тоже, поэтому запись годится только там, где над корнем лежит то же самое.
    private string Family(Request request) => Digest(
        [BuildRecord.CurrentFormat, sdkVersion, Path.GetRelativePath(request.Root, request.Target), request.Configuration, .. plans.Above(request.Root), .. Named(request, "property").Select(pair => $"{pair.Key}={pair.Value}").Order(StringComparer.Ordinal)]);

    private static string Digest(IEnumerable<string> lines) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))))[..24];

    /// <summary>Параметры вида <c>вид:имя=значение</c>.</summary>
    private static Dictionary<string, string> Named(Request request, string kind)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var arg in request.Args.Where(arg => arg.StartsWith(kind + ":", StringComparison.Ordinal)))
        {
            var (at, equals) = (kind.Length + 1, arg.IndexOf('='));
            if (equals > at)
                result[arg[at..equals]] = arg[(equals + 1)..];
        }
        return result;
    }

    private string StatePath(Request request, string family) => Path.Combine(_directory, "states", Digest([request.Root, family]) + ".json");

    private string Store(byte[] content) => Path.GetFileName(host.StoreObject(content));

    private static Response Answer(BuildAnswer answer, Stopwatch watch) => new()
    {
        Output = JsonSerializer.Serialize(answer, RecordJson.Default.BuildAnswer), Projects = answer.Projects, CachedProjects = answer.Projects - answer.Compiled.Length,
        Milliseconds = watch.Elapsed.TotalMilliseconds,
    };

    private T Exclusive<T>(Request request, Func<T> work, CancellationToken cancellationToken)
    {
        // Два запроса об одном решении писали бы в одни и те же файлы.
        var busy = _busy.GetOrAdd(request.Root, _ => new SemaphoreSlim(1));
        busy.Wait(cancellationToken);
        try
        {
            using var pause = host.Pause();
            return work();
        }
        finally
        {
            busy.Release();
        }
    }

    // Запись

    /// <summary>Разбирает только что законченную сборку. В <c>Args</c> папка с журналом: <c>log:папка=</c>.</summary>
    public Response Record(Request request)
    {
        var watch = Stopwatch.StartNew();
        return Exclusive(request, () =>
        {
            var folder = request.TempDir;
            var trace = StageTrace.Start("record");
            var log = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(folder, "build.json")), LogJson.Default.LoggedBuild)!;
            trace?.Mark("log");
            var files = plans.FilesOf(request.Root);
            trace?.Mark("files");
            var captured = plans.ReadRecorded(folder, request.Root, files);
            trace?.Mark("projects");
            if (captured.Length == 0)
                return Answer(BuildAnswer.Refuse("the build did not tell about any project"), watch);
            var commit = SideText.Commit(request.Root);
            // Между вопросом и этой сборкой могла пройти другая, о ней знает только заказчик.
            if (_before.TryRemove(request.Root, out var before) && !request.Args.Contains("asked"))
                before = null;
            var recorder = new Recorder(request.Root, commit, _dotnetRoot, log, captured, _emitted, hashes, Store) { Earlier = request.NoCache && _earlier.TryRemove(request.Root, out var earlier) ? earlier : [], Before = before };
            var tests = captured.Where(Recorder.IsTest).Select(project => new TestProject(project.Project, project.Framework, project.Values)).ToArray();
            try
            {
                var record = recorder.Record(files, Named(request, "variable"), ProjectPlans.TreeOf(request.Root));
                trace?.Mark("record");
                if (recorder.Unknown.Count > 0 && !request.NoCache)
                {
                    // Эти копии остались от прежних сборок. Без них следующая сборка назовёт источник каждой.
                    foreach (var path in recorder.Unknown)
                        File.Delete(path);
                    _earlier[request.Root] = recorder.Copied;
                    return Answer(new BuildAnswer { Status = "again", Reason = $"{recorder.Unknown.Count} files of an older build, for example {Path.GetFileName(recorder.Unknown[0])}", Tests = tests }, watch);
                }
                if (recorder.Unknown.Count > 0)
                    throw new RefusedException($"the source of {Path.GetFileName(recorder.Unknown[0])} is unknown");
                var family = Family(request);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(record, RecordJson.Default.BuildRecord);
                var id = Digest([Convert.ToHexStringLower(SHA256.HashData(bytes))]);
                ResultCache.Publish(Path.Combine(_directory, "records", family, id + ".json"), partial => File.WriteAllBytes(partial, bytes));
                _records[id] = (record, ProjectPlans.Without(files, record.Placed));
                var keys = record.Projects.Select(project => (NameOf(project), project.Cwd, project.Args)).Concat(record.Satellites.Select(satellite => (Path.GetFileName(satellite.Outputs[0]), satellite.Cwd, satellite.Args)))
                    .Select(project => KeyOf(project.Item1, Compilation(request, project.Cwd, project.Args, commit))).ToArray();
                trace?.Mark("keys");
                Save(request, family, new BuildState(id, keys, [.. record.Projects.Select(project => project.Hashes), .. record.Satellites.Select(satellite => satellite.Hashes)],
                    [.. record.Projects.Select(project => project.Outputs).Concat(record.Satellites.Select(satellite => satellite.Outputs)).Select(outputs => _emitted[Local(outputs[0], request.Root, commit)].Output)]));
                return Answer(new BuildAnswer { Status = "ready", Tests = tests, Projects = record.Projects.Length }, watch);
            }
            catch (RefusedException refusal)
            {
                return Answer(new BuildAnswer { Status = "refused", Reason = refusal.Message, Tests = tests, Projects = captured.Length }, watch);
            }
        }, CancellationToken.None);
    }

    private void Save(Request request, string family, BuildState state) =>
        ResultCache.Publish(StatePath(request, family), partial => File.WriteAllBytes(partial, JsonSerializer.SerializeToUtf8Bytes(state, RecordJson.Default.BuildState)));

    private BuildState? LoadState(Request request, string family)
    {
        try
        {
            var path = StatePath(request, family);
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), RecordJson.Default.BuildState) : null;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return null;
        }
    }

    private (BuildRecord Record, PlanFiles Files)? Load(string family, string id)
    {
        if (_records.TryGetValue(id, out var known))
            return known;
        try
        {
            var record = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(_directory, "records", family, id + ".json")), RecordJson.Default.BuildRecord)!;
            return _records[id] = (record, ProjectPlans.Without(PlanFiles.Read(File.ReadAllBytes(host.ObjectPath(record.Files))), record.Placed));
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return null;
        }
    }

    // Сборка

    private static string Local(string value, string root, string commit) => SideText.FromPortable(value, root, commit);

    private static string NameOf(RecordedProject project) => Path.GetFileNameWithoutExtension(project.Project);

    private static Request Compilation(Request request, string cwd, string[] args, string commit) => new()
    {
        Op = "compile", Root = request.Root, Cwd = Local(cwd, request.Root, commit), TempDir = Path.GetTempPath(), LibDir = request.LibDir,
        Args = [.. args.Select(arg => Local(arg, request.Root, commit))],
    };

    /// <summary>
    /// Ключ входов компиляции. Кэшу сборок он нужен строже: файлы генераторов туда не попадают, а /deterministic- каждый раз даёт другие байты.
    /// Здесь же важно одно — изменились ли входы, как и для MSBuild.
    /// </summary>
    private string KeyOf(string name, Request compilation)
    {
        string[] args = [.. compilation.Args.Where(arg => !Recorder.IsGeneratedFolder(arg) && !arg.StartsWith("/deterministic", StringComparison.OrdinalIgnoreCase)), "/deterministic+"];
        if (host.KeyOf(compilation with { Args = args }) is { } key)
            return Digest([key, .. compilation.Args.Except(args)]);
        throw new RefusedException(Recorder.FilesIn(compilation.Args, compilation.Cwd).FirstOrDefault(path => !File.Exists(path) && !path.Contains(',')) is { } missing
            ? $"{Path.GetFileName(missing)}, which {name} needs, is missing" : $"{name} is compiled with options whose result sfah does not track");
    }

    /// <summary>Какие файлы были в worktree, когда о сборке спросили. После отказа сразу идёт dotnet build, и её запись узнаёт по ним, что добавила она.</summary>
    private readonly ConcurrentDictionary<string, PlanFiles> _before = new(StringComparer.Ordinal);

    public Response Prepare(Request request, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        return Exclusive(request, () =>
        {
            try
            {
                return Answer(PrepareNow(request, cancellationToken), watch);
            }
            catch (RefusedException refusal)
            {
                return Answer(BuildAnswer.Refuse(refusal.Message), watch);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or AggregateException { InnerException: IOException or RefusedException or UnauthorizedAccessException })
            {
                // Файл исчез или занят. Обычная сборка либо справится, либо назовёт причину.
                return Answer(BuildAnswer.Refuse(((e as AggregateException)?.InnerException ?? e).Message), watch);
            }
        }, cancellationToken);
    }

    private BuildAnswer PrepareNow(Request request, CancellationToken cancellationToken)
    {
        // Файл, который изменят после этого, окажется новее всего, что здесь записано.
        var moment = DateTime.UtcNow;
        var stages = new Dictionary<string, double>();
        var clock = Stopwatch.StartNew();
        void Mark(string stage)
        {
            stages[stage] = stages.GetValueOrDefault(stage) + clock.Elapsed.TotalMilliseconds;
            clock.Restart();
        }

        var family = Family(request);
        var folder = Path.Combine(_directory, "records", family);
        var state = LoadState(request, family);
        var known = !Directory.Exists(folder) ? [] : new DirectoryInfo(folder).GetFiles("*.json").OrderByDescending(file => file.LastWriteTimeUtc).Take(Candidates)
            .Select(file => Path.GetFileNameWithoutExtension(file.Name)).OrderByDescending(id => id == state?.Record).ToArray();
        var present = plans.FilesOf(request.Root);
        _before[request.Root] = present;
        if (known.Length == 0)
            return BuildAnswer.Refuse("this project was not built yet");
        var commit = SideText.Commit(request.Root);
        Mark("files");

        // Подходит первая запись, которую можно продолжить без MSBuild. О причине отказа судят по самой близкой.
        string? reason = null;
        foreach (var id in known)
        {
            if (Load(family, id) is not { } found)
                continue;
            var (record, old) = found;
            var files = ProjectPlans.Without(present, record.Placed);
            var plan = plans.Follow(new PlanState(record.Plans, record.Inputs, old, ""), files, request.Target, request.Root, request.Configuration, cancellationToken);
            var refusal = plan.State is null ? plan.Reason : Differs(record, request, commit);
            if (refusal is null && record.Projects.Any(project => project.EmbedsUntracked) && files.Paths.Except(old.Paths).Any(path => PlanFiles.NameOf(path) == ".gitignore"))
                refusal = "a new .gitignore may change the sources that SourceLink embeds";
            if (refusal is not null)
            {
                reason ??= refusal;
                continue;
            }
            Mark("plan");
            _before.TryRemove(request.Root, out _);
            return Assemble(request, family, id, record, plan.State!, state?.Record == id ? state : null, files, commit, moment, stages, Mark, cancellationToken);
        }
        return BuildAnswer.Refuse(reason ?? "the record of the last build is lost");
    }

    /// <summary>Чем это место отличается от записанной сборки, кроме исходников, или null.</summary>
    private string? Differs(BuildRecord record, Request request, string commit)
    {
        if (record.Local is { } local && record.Root != request.Root)
            return local;
        if (record.Commit != commit && record.Committed is { } holder)
            return $"another commit is checked out, and {Path.GetFileName(holder)} holds the old one";
        if (record.Commit != commit && (record.Foreign is not null || record.Commit.Length != commit.Length))
            return $"another commit is checked out, and {record.Foreign ?? "the version of the assembly"} may depend on it";
        var environment = Named(request, "variable");
        foreach (var (name, hash) in record.Variables)
        {
            if (Recorder.HashOf(environment.GetValueOrDefault(name)) != hash)
                return $"the environment variable {name} changed";
        }
        foreach (var (name, reading) in record.Watched)
        {
            var path = Local(name, request.Root, commit);
            if (!File.Exists(path) || hashes.Get(path).Hash != reading.Hash)
                return $"{name.Replace(ProjectPlans.RootMark + "/", "", StringComparison.Ordinal)} changed, and {reading.By} reads it";
        }
        return null;
    }

    private BuildAnswer Assemble(
        Request request, string family, string id, BuildRecord record, PlanState plan, BuildState? state, PlanFiles files, string commit, DateTime moment,
        Dictionary<string, double> stages, Action<string> mark, CancellationToken cancellationToken)
    {
        var count = record.Projects.Length;
        var args = new string[count][];
        var resourced = new Dictionary<string, (string[] Old, string[] New)>(StringComparer.Ordinal);
        for (var index = 0; index < count; index++)
        {
            args[index] = record.Projects[index].Args;
            if (ReferenceEquals(plan.Projects[index].Args, record.Plans[index].Args) || plan.Projects[index].Args.AsSpan().SequenceEqual(record.Plans[index].Args))
                continue;
            if (record.Projects[index].EmbedsUntracked)
                CheckEmbedded(record.Projects[index], Sources(record.Plans[index].Args), Sources(plan.Projects[index].Args), request.Root, cancellationToken);
            args[index] = SourceOrder.Apply(record.Projects[index], record.Plans[index].Args, plan.Projects[index].Args, request.Root);
            resourced[Path.GetFileName(record.Projects[index].Project)] = (Sources(record.Projects[index].Args), Sources(args[index]));
        }

        // Тексты MSBuild. Все они входы компиляторов или файлы, без которых следующая сборка начнёт сначала.
        var written = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        Parallel.ForEach(record.Sides, side =>
        {
            if (WriteSide(side, request.Root, commit, resourced, moment))
                written[side.Path] = true;
        });
        // Одни из этих файлов MSBuild пишет по другим, а другие — по исходникам. Окажись вход новее выхода, он написал бы выход снова,
        // и проект скомпилировался бы ещё раз. Поэтому время у них общее.
        var texts = record.Sides.Where(side => side.Kind != SideKind.Disposable).Select(side => (side.Path, Local: Local(side.Path, request.Root, commit))).Where(side => !Recorder.IsRestored(side.Local) || written.ContainsKey(side.Path)).ToArray();
        var newest = record.Watched.Keys.Concat(record.Inputs.SelectMany(inputs => inputs.Imports)).Distinct().Select(path => File.GetLastWriteTimeUtc(Local(path, request.Root, commit))).DefaultIfEmpty().Max();
        if (!written.IsEmpty || texts.Any(side => File.GetLastWriteTimeUtc(side.Local) < newest))
        {
            foreach (var side in texts)
                File.SetLastWriteTimeUtc(side.Local, moment);
        }
        mark("texts");

        var copied = 0;
        var compiled = new ConcurrentBag<string>();
        var all = count + record.Satellites.Length;
        var (keys, results, outputs) = (new string[all], new string[all][], new string[all]);
        var requests = Enumerable.Range(0, count).Select(index => Compilation(request, record.Projects[index].Cwd, args[index], commit)).ToArray();
        var makers = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < count; index++)
        {
            foreach (var path in record.Projects[index].Outputs.Concat(record.Projects[index].Copies.Select(copy => copy.Target)))
                makers[Local(path, request.Root, commit)] = index;
        }
        int[] Below(int index) => [.. requests[index].Args.Where(arg => ProjectPlans.IsReference(arg) || ProjectPlans.IsAnalyzer(arg))
            .Select(arg => makers.GetValueOrDefault(Path.GetFullPath(ProjectPlans.ReferencePath(arg), requests[index].Cwd), index)).Where(maker => maker < index).Distinct()];
        CheckFinished();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var failures = new ConcurrentDictionary<int, string>();
        // Файлы записаны, а анализаторы ещё работают.
        var verdicts = new ConcurrentDictionary<int, (Task<Response> Response, string Name, string[] Files)>();
        var isSettled = false;
        var tasks = new Task<bool>[count];
        for (var number = 0; number < count; number++)
        {
            var index = number;
            var dependencies = Below(index).Select(maker => tasks[maker]).ToArray();
            tasks[index] = Task.Run(async () =>
            {
                foreach (var dependency in dependencies)
                {
                    if (!await dependency)
                        return false;
                }
                stop.Token.ThrowIfCancellationRequested();
                return Build(index);
            }, stop.Token);
        }
        try
        {
            Wait(tasks);
            mark("compile");
            if (failures.IsEmpty)
            {
                foreach (var copy in record.Copies)
                    Interlocked.Add(ref copied, Repeat(copy, request.Root, commit));
                mark("copies");
                // Тесты могут начаться: содержимое файлов от анализаторов не зависит. Окончательный ответ всё равно за ними.
                if (verdicts.Values.Any(verdict => !verdict.Response.IsCompleted) && request.TempDir.Length > 0)
                    ResultCache.Publish(Path.Combine(request.TempDir, "early.json"), partial => File.WriteAllBytes(partial, JsonSerializer.SerializeToUtf8Bytes(Ready(), RecordJson.Default.BuildAnswer)));
            }
            Wait([.. verdicts.Values.Select(verdict => verdict.Response)]);
            foreach (var (slot, verdict) in verdicts)
                Judge(slot, verdict.Name, verdict.Response.Result);
            isSettled = failures.IsEmpty;
            if (!verdicts.IsEmpty)
                mark("analyzers");
        }
        finally
        {
            if (!isSettled)
                Distrust();
        }

        if (!failures.IsEmpty)
            return new BuildAnswer { Status = "errors", Output = string.Concat(failures.OrderBy(pair => pair.Key).Select(pair => pair.Value)), Projects = count, Compiled = [.. compiled], Stages = stages };

        // Состояние записывается последним: прерванный ответ оставит старое, и следующий сверит каждый файл заново.
        Save(request, family, new BuildState(id, keys, results, outputs));
        return Ready();

        BuildAnswer Ready() => new()
        {
            Status = "ready", Output = string.Concat(outputs), Projects = count, Compiled = [.. compiled.Order(StringComparer.Ordinal)], Copied = copied, Stages = stages,
            Tests = [.. record.Tests.Select(test => new TestProject(Local(test.Project, request.Root, commit), test.Framework, test.Values.ToDictionary(pair => pair.Key, pair => Local(pair.Value, request.Root, commit))))],
        };

        void Wait(Task[] running)
        {
            try
            {
                Task.WaitAll(running, CancellationToken.None);
            }
            catch (AggregateException e)
            {
                stop.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                throw e.InnerExceptions.OfType<RefusedException>().FirstOrDefault() ?? e.InnerExceptions.FirstOrDefault(inner => inner is not OperationCanceledException) ?? e;
            }
        }

        bool Judge(int slot, string name, Response response)
        {
            if (response.Error is not null)
                throw new RefusedException($"{name}: {response.Error}");
            outputs[slot] = Diagnostics(response);
            if (response.ExitCode == 0)
                return true;
            failures[slot] = outputs[slot];
            return false;
        }

        // csc не записал бы сборку, в которой анализатор нашёл ошибку. Старое время заставит следующую dotnet build скомпилировать её заново.
        void Distrust()
        {
            stop.Cancel();
            foreach (var verdict in verdicts.Values)
            {
                ((Task)verdict.Response).ContinueWith(_ => { }, TaskScheduler.Default).Wait(CancellationToken.None);
                foreach (var path in verdict.Files.Where(File.Exists))
                    File.SetLastWriteTimeUtc(path, s_distrusted);
            }
        }

        // Сборку, которую после компилятора переписал другой шаг, можно только взять готовой, и только если ни она, ни всё, что шаг мог
        // прочитать, не изменилось. Пока под ней ничего не собрано, ключи всех проектов под ней известны заранее.
        void CheckFinished()
        {
            foreach (var index in Enumerable.Range(0, count).Where(index => record.Projects[index].FinishedBy is not null))
            {
                var (project, name) = (record.Projects[index], NameOf(record.Projects[index]));
                var rule = $"target {project.FinishedBy} changes {name} after the compiler";
                if (state is null)
                    throw new RefusedException($"{rule}, and this worktree has no finished {name}");
                var under = new HashSet<int> { index };
                for (var added = new Queue<int>(under); added.TryDequeue(out var next);)
                {
                    foreach (var maker in Below(next).Where(under.Add))
                        added.Enqueue(maker);
                }
                foreach (var one in under)
                {
                    if (KeyOf(NameOf(record.Projects[one]), requests[one]) != state.Keys[one])
                        throw new RefusedException($"{rule}, and {(one == index ? "its sources" : NameOf(record.Projects[one]) + " below it")} changed");
                }
                var files = project.Outputs.Select(path => Local(path, request.Root, commit)).ToArray();
                if (files.Zip(state.Hashes[index]).Any(pair => !File.Exists(pair.First) || hashes.Get(pair.First).Hash != pair.Second))
                    throw new RefusedException($"{rule}, and its files are not those of the last build");
                // Новое время сборки заставило бы MSBuild повторить этот шаг над готовой сборкой.
                var newest = Recorder.FilesIn(requests[index].Args, requests[index].Cwd).Except(files).Concat(record.Inputs[index].Imports.Select(path => Local(path, request.Root, commit))).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty().Max();
                if (files.Any(path => File.GetLastWriteTimeUtc(path) < newest))
                    throw new RefusedException($"{rule}, and an input is newer than its files");
            }
            if (record.Around.Length > 0 && Recorder.Around(files, requests.Select(one => (one.Args, one.Cwd)), request.Root, hashes) != record.Around)
                throw new RefusedException($"target {record.Projects.First(project => project.FinishedBy is not null).FinishedBy} changes an assembly after the compiler and may read a file that changed");
        }

        bool Build(int index)
        {
            var project = record.Projects[index];
            var files = project.Outputs.Select(path => Local(path, request.Root, commit)).ToArray();
            Follow(index, own: false);
            if (!Ensure(index, NameOf(project), requests[index], files, record.Inputs[index].Imports.Select(path => Local(path, request.Root, commit)), () => CheckIdentity(project, files[0], requests[index], makers)))
                return false;
            for (var number = 0; number < record.Satellites.Length; number++)
            {
                var satellite = record.Satellites[number];
                if (satellite.Follows == index && !Ensure(
                        count + number, Path.GetFileName(satellite.Outputs[0]), Compilation(request, satellite.Cwd, satellite.Args, commit),
                        [.. satellite.Outputs.Select(path => Local(path, request.Root, commit))], [files[0]], () => { }))
                    return false;
            }
            Follow(index, own: true);
            foreach (var copy in project.Copies)
                Interlocked.Add(ref copied, Repeat(copy, request.Root, commit));
            return true;
        }

        // Файлы, которые MSBuild пишет по сборкам: от чужих они нужны до компиляции, от своей появляются после неё.
        void Follow(int index, bool own)
        {
            foreach (var side in record.Sides.Where(side => side.Owner == index && side.Sources is not null && side.Sources.Contains(index) == own))
            {
                var path = Local(side.Path, request.Root, commit);
                var made = side.Sources!.SelectMany(source => record.Projects[source].Outputs).Select(output => File.GetLastWriteTimeUtc(Local(output, request.Root, commit))).Max();
                if (File.Exists(path) && File.GetLastWriteTimeUtc(path) < made)
                    File.SetLastWriteTimeUtc(path, made);
            }
        }

        // Делает выходы одной компиляции такими, какими их сделал бы компилятор по нынешним входам.
        bool Ensure(int slot, string name, Request compilation, string[] files, IEnumerable<string> imports, Action check)
        {
            // Правка, сделанная после этого, окажется новее сборки, и MSBuild её увидит.
            var began = DateTime.UtcNow;
            keys[slot] = KeyOf(name, compilation);
            if (state is not null && state.Keys[slot] == keys[slot] && files.Zip(state.Hashes[slot]).All(pair => File.Exists(pair.First) && hashes.Get(pair.First).Hash == pair.Second))
            {
                results[slot] = state.Hashes[slot];
                outputs[slot] = state.Outputs[slot];
            }
            else
            {
                foreach (var file in files)
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                // Папку для файлов генераторов создаёт MSBuild, компилятору она нужна готовой.
                if (compilation.Args.FirstOrDefault(Recorder.IsGeneratedFolder) is { } generated)
                    Directory.CreateDirectory(Path.GetFullPath(generated[(generated.IndexOf(':') + 1)..].Trim('"'), compilation.Cwd));
                compiled.Add(name);
                var emitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var response = Task.Run(() => host.OnCompilerThread(() => host.Compile(compilation, stop.Token, emitted: () =>
                {
                    verdicts[slot] = (null!, name, files);
                    emitted.TrySetResult();
                })), CancellationToken.None);
                Task.WaitAny([response, emitted.Task], CancellationToken.None);
                if (verdicts.ContainsKey(slot))
                {
                    verdicts[slot] = (response, name, files);
                    outputs[slot] = "";
                }
                else if (!Judge(slot, name, response.GetAwaiter().GetResult()))
                {
                    return false;
                }
                check();
                results[slot] = [.. files.Select(path => hashes.Get(path).Hash)];
            }
            Freshen(compilation, imports, files, began);
            return true;
        }
    }

    /// <summary>
    /// MSBuild сравнивает время файлов, а не содержимое. Если вход новее сборки, но сборка уже такая, какой её сделал бы компилятор,
    /// ей ставится новое время, иначе следующая dotnet build скомпилировала бы проект снова.
    /// </summary>
    private static void Freshen(Request request, IEnumerable<string> imports, string[] outputs, DateTime time)
    {
        var newest = Recorder.FilesIn(request.Args, request.Cwd).Except(outputs).Concat(imports).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty().Max();
        if (outputs.All(path => File.GetLastWriteTimeUtc(path) >= newest))
            return;
        foreach (var path in outputs)
            File.SetLastWriteTimeUtc(path, time);
    }

    /// <summary>
    /// SourceLink вкладывает в PDB исходники, которые git не хранит: те, что подходят под .gitignore, и те, что лежат вне репозитория.
    /// Новый файл, который просто ещё не добавлен, к ним не относится. Списка вложенных файлов никто, кроме SourceLink, не меняет.
    /// </summary>
    private static void CheckEmbedded(RecordedProject project, string[] old, string[] current, string root, CancellationToken cancellationToken)
    {
        string[] changed = [.. old.Except(current).Concat(current.Except(old)).Select(source => Path.GetFullPath(Local(source, root, ""), Local(project.Cwd, root, "")))];
        foreach (var part in changed.Chunk(200))
        {
            // Код 0: правило нашлось. Код 1: ни одного. Остальное — чужой репозиторий внутри этого или другая неясность.
            var start = CompilerHost.Tool("git", root);
            foreach (var arg in (string[])["check-ignore", "--no-index", "--", .. part])
                start.ArgumentList.Add(arg);
            if (part.Any(path => !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) || CompilerHost.Execute(start, cancellationToken).ExitCode != 1)
                throw new RefusedException($"{NameOf(project)} embeds files unknown to git, and its list of sources changed");
        }
    }

    private static string[] Sources(string[] args) => [.. args.Where(SourceModel.IsSource)];

    private bool WriteSide(SideFile side, string root, string commit, Dictionary<string, (string[] Old, string[] New)> resourced, DateTime moment)
    {
        if (side.Kind == SideKind.Disposable)
            return false;
        var path = Local(side.Path, root, commit);
        var stored = host.ObjectPath(side.Content);
        if (side.Kind == SideKind.Binary)
        {
            if (File.Exists(path) && hashes.Get(path).Hash == side.Content && (OperatingSystem.IsWindows() || (int)File.GetUnixFileMode(path) == side.Mode))
                return false;
            Replace(path, partial => WithMode(partial, () => File.Copy(stored, partial)), moment);
            return true;
        }
        // ReadAllText убрал бы метку порядка байтов, а она часть файла.
        var text = Encoding.UTF8.GetString(File.ReadAllBytes(stored));
        if (side.Kind == SideKind.Hash)
        {
            var items = JsonSerializer.Deserialize(text, RecordJson.Default.StringArray)!;
            var name = Path.GetFileName(path);
            foreach (var (_, (old, current)) in resourced.Where(pair => name == pair.Key + ".CoreCompileInputs.cache"))
                items = SourceOrder.Replace(items, old, current);
            var length = File.Exists(path) && new FileInfo(path).Length < 60 ? 40 : 64;
            text = SideText.HashOf(items.Select(item => Local(item, root, commit)), side.IgnoresCase, length) + side.Tail;
        }
        else
        {
            text = Local(text, root, commit);
        }
        var bytes = new UTF8Encoding(false).GetBytes(text);
        if (File.Exists(path) && new FileInfo(path).Length == bytes.Length && hashes.Get(path).Hash == Convert.ToHexStringLower(SHA256.HashData(bytes)))
            return false;
        Replace(path, partial => WithMode(partial, () => File.WriteAllBytes(partial, bytes)), moment);
        return true;

        void WithMode(string partial, Action write)
        {
            write();
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(partial, (UnixFileMode)side.Mode);
        }
    }

    /// <summary>Повторяет копию, если файлы разные. Время записи остаётся от источника, как после задачи Copy.</summary>
    private int Repeat(CopiedFile copy, string root, string commit)
    {
        var (source, target) = (Local(copy.Source, root, commit), Local(copy.Target, root, commit));
        var from = new FileInfo(source);
        if (!from.Exists)
            throw new RefusedException($"{source} is missing: restore the packages");
        var to = new FileInfo(target);
        if (to.Exists && to.Length == from.Length && (to.LastWriteTimeUtc == from.LastWriteTimeUtc || hashes.Get(source).Hash == hashes.Get(target).Hash))
        {
            // Копию, у которой другое время, задача Copy сделала бы заново. Ссылочная сборка, наоборот, хранит время, когда изменилась.
            if (to.LastWriteTimeUtc != from.LastWriteTimeUtc && !IsReference(target))
                File.SetLastWriteTimeUtc(target, from.LastWriteTimeUtc);
            return 0;
        }
        Replace(target, partial => File.Copy(source, partial), from.LastWriteTimeUtc);
        return 1;
    }

    private static bool IsReference(string path) => Path.GetFileName(Path.GetDirectoryName(path)) == "ref";

    /// <summary>
    /// Файл появляется под своим именем целиком. Прежний остаётся тем, кто его открыл: тесты прошлого запуска могли ещё не закончиться.
    /// </summary>
    private static void Replace(string path, Action<string> write, DateTime time)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var partial = $"{path}.{Guid.NewGuid():N}.sfah";
        try
        {
            write(partial);
            File.SetLastWriteTimeUtc(partial, time);
            File.Move(partial, path, overwrite: true);
        }
        catch
        {
            File.Delete(partial);
            throw;
        }
    }

    /// <summary>От имени сборки и её ссылок зависит то, что пишут задачи SDK. Новая ссылка на пакет или рамку там уже учтена, на чужой файл — нет.</summary>
    private static void CheckIdentity(RecordedProject project, string assembly, Request request, Dictionary<string, int> makers)
    {
        var now = Recorder.IdentityOf(assembly).Split('\n');
        var then = project.Identity.Split('\n');
        if (now[0] != then[0])
            throw new RefusedException($"the version or the name of {NameOf(project)} changed");
        foreach (var added in now.Except(then))
        {
            var name = added.Split(',')[0] + ".dll";
            var source = request.Args.Where(ProjectPlans.IsReference).Select(arg => Path.GetFullPath(ProjectPlans.ReferencePath(arg), request.Cwd))
                .FirstOrDefault(path => Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase));
            var separator = Path.DirectorySeparatorChar;
            if (source is null || !makers.ContainsKey(source) && !source.Contains($"{separator}packs{separator}", StringComparison.Ordinal) && !source.Contains($"{separator}packages{separator}", StringComparison.Ordinal))
                throw new RefusedException($"{NameOf(project)} now uses {name}, and only MSBuild finds what it needs");
        }
    }
}
