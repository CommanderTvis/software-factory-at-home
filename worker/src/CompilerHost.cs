using System.Diagnostics;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sfah.Analysis;
using Sfah.Reuse;

namespace Sfah.Worker;

/// <summary>Выполняет запросы на компиляцию и владеет общими кэшами воркера.</summary>
internal sealed class CompilerHost
{
    // Глубоко вложенные выражения компилируются рекурсивно. У Roslyn без ReadyToRun кадры больше, чем у csc, а пока код не оптимизирован —
    // намного больше. Память занимает только пройденная часть стека. Потокам пула, где связываются тела методов, тот же размер задаёт файл проекта.
    private const int CompilerStackBytes = 64 * 1024 * 1024;

    private const long TrimPauseMilliseconds = 10_000;
    private const long TreeCacheChars = 200_000_000;
    private const long MetadataCacheBytes = 1_000_000_000;

    // Сколько памяти занимает проверка проекта: ссылки и настройки, а сверх них деревья и символы каждого файла.
    private const long ProjectBytes = 30_000_000;
    private const long FileBytes = 300_000;

    // Без кэша у проекта свои символы всех ссылок, около 90 МБ. Очередь считает память файлами, поэтому это столько лишних файлов.
    private const int OwnReferencesFiles = 300;

    private readonly string _roslyn;
    private readonly FileHashes _hashes = new();
    private readonly TreeCache _trees = new(TreeCacheChars);
    private readonly Roots _roots = new();
    private readonly MetadataCache _metadata;
    private readonly AnalyzerStore _analyzers;
    private readonly ResultCache _results;
    private readonly Engine.QuickMove _moves;
    private readonly Weights _weights;

    /// <summary>Хранилище содержимого по хешу.</summary>
    public ResultCache Results => _results;

    /// <summary>Работа впрок, пока ответа никто не ждёт.</summary>
    public void Prepare() => _moves.ProveLater();

    private readonly PlaceFinder _places;
    private readonly Relocator _relocator;
    private readonly SolutionRunner _solutions;
    private readonly DeadlyProjects _deadly;
    private readonly IncludedFiles _included;
    private readonly SavedRoots _saved;
    private readonly Later _later;
    private readonly AnalysisCache _analysis;
    private readonly Slots _slots;
    private readonly long _budget, _memoryLimit;

    /// <summary>Только у воркера в машинном коде.</summary>
    private readonly Helper? _helper;

    private long _trimmed = long.MinValue / 2;
    private long _mismatches;

    public CompilerHost(string roslyn, string cacheDirectory, string dotnet, string sdkVersion, int cores, int parallelism, long memoryLimit, string sockets = "")
    {
        _slots = new Slots(cores, parallelism, HasMemory);
        _budget = memoryLimit;
        if (NativeCode.Known is not null)
        {
            string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
            _helper = new Helper(cacheDirectory, dotnet, sockets, ["--roslyn", roslyn, "--sdk", sdkVersion, "--dotnet", dotnet, "--cache", cacheDirectory, "--memory", Number(memoryLimit), "--parallel", Number(parallelism)]) { Cores = cores };
        }
        // Жёсткий потолок кучи равен всему бюджету (его задаёт демон), поэтому вытеснение начинается заметно раньше.
        _memoryLimit = memoryLimit / 3 * 2;
        var plans = new ProjectPlans(cacheDirectory, dotnet, sdkVersion, _hashes, _slots);
        _solutions = new SolutionRunner(this, plans, cacheDirectory, dotnet, roslyn);
        Outputs = new OutputBuilder(this, plans, _hashes, cacheDirectory, dotnet, sdkVersion);
        _roslyn = roslyn;
        _metadata = new MetadataCache(_hashes, MetadataCacheBytes);
        _analyzers = new AnalyzerStore(Path.Combine(cacheDirectory, "analyzers"), _hashes);
        // На результат влияют обе сборки Roslyn с патчами и сам воркер: он решает, что связывать заново.
        var version = CommonCompiler.GetProductVersion(typeof(CSharpCompiler))
            + string.Concat(new[] { typeof(CSharpCompiler), typeof(Compilation), typeof(CompilerHost) }.Select(MvidOf));
        _included = new IncludedFiles(_hashes);
        _places = new PlaceFinder(cacheDirectory, _hashes);
        _results = new ResultCache(cacheDirectory, version, _hashes, _included, _places);
        _relocator = new Relocator(cacheDirectory, _results, _places);
        _weights = new Weights(cacheDirectory);
        _moves = new Engine.QuickMove(cacheDirectory, _results, _places, Path.GetFullPath(Path.Combine(roslyn, "..", "..", "..", "..")) + Path.DirectorySeparatorChar);
        _deadly = new DeadlyProjects(cacheDirectory, version, _hashes);
        _saved = new SavedRoots(Path.Combine(cacheDirectory, "roots"), Path.Combine(cacheDirectory, "objects"), version, roslyn, _hashes, _trees, _metadata);
        _later = new Later(work => OnCompilerThread(() =>
        {
            work();
            return true;
        }));
        _analysis = new AnalysisCache(Path.Combine(cacheDirectory, "analysis"), _later);
    }

    /// <summary>Демон поделил ядра между воркерами заново.</summary>
    public void SetCores(int cores)
    {
        _slots.Cores = cores;
        _helper?.SetCores(cores);
    }

    public string StoreObject(ReadOnlySpan<byte> content) => _results.StoreObject(content);

    /// <summary>Файлы, которые компилятор прочтёт по указаниям в самих входах: вложит в документацию, возьмёт из них уровни диагностик или подпишет ими сборку.</summary>
    /// <returns>null, если исходник назвал файл не прямо, и какой это файл, неизвестно.</returns>
    public string[]? IncludedFiles(string[] args, string cwd)
    {
        var parsed = CSharpCommandLineParser.Default.Parse(ExpandResponseFiles(args, cwd), cwd, sdkDirectory: _roslyn);
        if (_included.GetKeyFiles(parsed) is not { } keys)
            return null;
        var ruleSets = parsed.RuleSetPath is { } ruleSet ? _included.GetRuleSets(Path.GetFullPath(ruleSet, cwd)) : [];
        return [.. _included.Get(parsed, checkedFiles: null).Files.Concat(ruleSets).Select(file => Path.GetFullPath(file.Path, cwd)), .. keys];
    }

    public string StoreAnalyzer(string path) => _analyzers.Store(path);

    private static string MvidOf(Type type) => type.Module.ModuleVersionId.ToString("N");

    public Response Check(Request request, CancellationToken cancellationToken)
    {
        using var pause = _later.Begin();
        return _solutions.Check(request with { Files = new CheckedFiles(_hashes) }, cancellationToken);
    }

    public Response Verify(Request request, CancellationToken cancellationToken)
    {
        using var pause = _later.Begin();
        return _solutions.Verify(request, cancellationToken);
    }

    /// <summary>Пока ответа ждут, отложенная работа не начинается.</summary>
    public Later.Pause Pause() => _later.Begin();

    /// <summary>Сборка файлов для тестов без MSBuild.</summary>
    public OutputBuilder Outputs { get; }

    /// <summary>Ключ всех входов компиляции или null, если повторить её нельзя.</summary>
    public string? KeyOf(Request request) => _results.GetKey(request.Args, ParseArguments(request), request)?.Value;

    private CSharpCommandLineArguments ParseArguments(Request request) => CSharpCommandLineParser.Default.Parse(request.Args, request.Cwd, sdkDirectory: _roslyn, request.LibDir);

    public string[]? OutputsOf(Request request) => FilesOf(ParseArguments(request));

    public string ObjectPath(string hash) => _results.ObjectPath(hash);

    /// <summary>Выполняет работу на отдельном потоке с большим стеком.</summary>
    public T OnCompilerThread<T>(Func<T> work)
    {
        T result = default!;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception e)
            {
                failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
            }
        }, CompilerStackBytes) { IsBackground = true, Name = "compile" };
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result;
    }

    /// <summary>Куча после последней сборки мусора: без мусора, который накопился с тех пор.</summary>
    private static long Heap => GC.GetGCMemoryInfo(GCKind.Any).HeapSizeBytes;

    /// <summary>
    /// Хватит ли памяти на ещё один проект. Свои мегабайты он займёт не сразу, а у начатых часть уже видна в куче, поэтому для них
    /// берётся половина оценки. Не хватит — начатые проекты сначала закончат тела.
    /// </summary>
    private bool HasMemory(int files, int running) =>
        Heap + ProjectBytes + files * FileBytes + running * FileBytes / 2 <= _memoryLimit;

    /// <summary>
    /// Очередь на компиляцию. Когда память воркера подходит к пределу, новые проекты ждут начатых, а здесь вытесняется кэш.
    /// </summary>
    private void Enter(Turn turn, CancellationToken cancellationToken)
    {
        _slots.Enter(turn, cancellationToken);
        if (Heap > _memoryLimit)
        {
            // Если память заняли сами компиляции, вытеснять нечего, а каждая такая попытка останавливает всех.
            var last = Interlocked.Read(ref _trimmed);
            if (Environment.TickCount64 - last > TrimPauseMilliseconds && Interlocked.CompareExchange(ref _trimmed, Environment.TickCount64, last) == last)
                Relieve();
        }
    }

    /// <summary>Ждёт сторонний процесс и возвращает его вывод. Отмена завершает его вместе с дочерними.</summary>
    public static (int ExitCode, string Output, string Errors) Execute(ProcessStartInfo start, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start)!;
        using var cancellation = cancellationToken.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
            {
                // Процесс успел закончиться сам.
            }
        });
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        cancellationToken.ThrowIfCancellationRequested();
        return (process.ExitCode, output, errors.Result);
    }

    /// <summary>Запуск стороннего процесса. Потолок кучи задан только воркеру и по наследству перейти не должен.</summary>
    public static ProcessStartInfo Tool(string program, string cwd)
    {
        var start = new ProcessStartInfo(program) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment.Remove("DOTNET_GCHeapHardLimit");
        return start;
    }

    /// <summary>Работа вне воркера, которая занимает машину так же, как компиляция.</summary>
    public T InQueue<T>(Turn turn, Func<T> work, CancellationToken cancellationToken)
    {
        Enter(turn, cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return work();
        }
        finally
        {
            Leave(turn);
        }
    }

    private void Leave(Turn turn)
    {
        _slots.Leave(turn);
    }

    /// <summary>То же отдельным процессом: проекту не хватило памяти здесь.</summary>
    public Response CompileOutside(Request request, CancellationToken cancellationToken)
    {
        var args = ExpandResponseFiles(request.Args, request.Cwd);
        return _solutions.CompileByStock(request, args, CSharpCommandLineParser.Default.Parse(args, request.Cwd, sdkDirectory: _roslyn, request.LibDir), cancellationToken);
    }

    /// <exception cref="OperationCanceledException">Запрос отменён. Ни в кэш, ни в корни его результат не попал.</exception>
    /// <param name="publish">
    /// Получает ссылочную сборку, как только проверены объявления. Она может оказаться не той, что в ответе: верна всегда последняя.
    /// </param>
    /// <param name="emitted">Сборка: файлы уже на месте, но ответа анализаторов ещё нет. Не вызывается, если ждать нечего.</param>
    public Response Compile(Request request, CancellationToken cancellationToken, Action<string>? publish = null, Action? emitted = null)
    {
        using var alone = _turns.Begin();
        if (_helper is null)
            return CompileHere(request, alone, cancellationToken, publish, emitted);
        // Весть о записанных файлах приходит один раз, кто бы их ни записал.
        var isWritten = 0;
        Action? written = emitted is null ? null : () =>
        {
            if (Interlocked.Exchange(ref isWritten, 1) == 0)
                emitted();
        };
        try
        {
            return CompileHere(request, alone, cancellationToken, publish, written);
        }
        catch (ForeignCodeException e)
        {
            Console.Error.WriteLine($"{request.Cwd}: анализатор или генератор не справился в машинном коде: {e.InnerException}");
            return _helper.Compile(request, "failed in native code: " + e.Message, publish, written, cancellationToken);
        }
    }

    /// <inheritdoc cref="Helper.TakeLost"/>
    public string[] TakeLost() => _helper?.TakeLost() ?? [];

    private readonly OutputTurns _turns = new();

    private Response CompileHere(Request request, OutputTurns.Turn alone, CancellationToken cancellationToken, Action<string>? publish, Action? emitted)
    {
        using var pause = _later.Begin();
        var watch = Stopwatch.StartNew();
        // Worktree внутри основного репозитория получает от MSBuild и его .editorconfig. С ним в ключе сборку другого worktree не узнать.
        string[] args = [.. ProjectPlans.WithoutShadowed(ExpandResponseFiles(request.Args, request.Cwd), request.Root, request.Cwd)];
        var parsed = CSharpCommandLineParser.Default.Parse(args, request.Cwd, sdkDirectory: _roslyn, request.LibDir);
        var outputs = request.Check ? [] : FilesOf(parsed);
        alone.Take(outputs ?? [], cancellationToken);
        var trace = StageTrace.Start(Path.Combine(parsed.OutputDirectory, parsed.OutputFileName ?? ""));
        // Когда помощник уже запущен, не считаем ключ в нативном воркере повторно: помощник сам проверит кэш.
        if (_helper is { IsRunning: true } && !request.Check && (NativeCode.LanguageRefusal(parsed) ?? NativeCode.Refusal(parsed, request.Cwd, _hashes)) is { } activeReason)
            return _helper.Compile(request, activeReason, publish, emitted, cancellationToken) with { Milliseconds = watch.Elapsed.TotalMilliseconds };
        var hasWaited = false;
        while (true)
        {
            var key = request.NoCache || outputs is null ? null : _results.GetKey(args, parsed, request);
            var ready = key is null ? null : _results.TryRestore(key, request, outputs!);
            // Ответ уже дан другому worktree, но на диск ещё не попал.
            if (ready is null && key is not null && (_later.Finish(key.Value) || key.Local is not null && _later.Finish(key.Local)))
                ready = _results.TryRestore(key, request, outputs!);
            IReadOnlySet<string> moved = new HashSet<string>();
            var kindred = key is null || ready is not null || !request.Check ? null : _results.GetPortableKey(args, parsed, request, out moved);
            if (kindred is not null && (_results.Has(kindred) || _later.Finish(kindred.Value)))
                ready = _results.TryRestore(kindred, request, outputs!);
            trace?.Mark(ready is null ? "key" : request.Check ? "cached" : "copied");
            if (ready is { } restored)
                return restored with { Milliseconds = watch.Elapsed.TotalMilliseconds };

            var project = _deadly.Identify(parsed, request);
            if (_deadly.Contains(project))
            {
                if (request.IsReadyOnly)
                    return new Response { IsPostponed = true };
                Console.Error.WriteLine($"{request.Cwd}: на этих входах воркер падал, компилирует стоковый csc");
                var stock = _solutions.CompileByStock(request, args, parsed, cancellationToken);
                if (stock.ExitCode == 0 && key is not null && !ResultCache.HasGeneratedFiles(parsed) && key == _results.GetKey(args, parsed, request with { Files = null }))
                    _results.Store(key, dependsOnRoot: true, request, stock, outputs!);
                return stock with { Milliseconds = watch.Elapsed.TotalMilliseconds };
            }

            if (_helper is not null && (NativeCode.LanguageRefusal(parsed) ?? NativeCode.Refusal(parsed, request.Cwd, _hashes)) is { } reason)
                return _helper.Compile(request, reason, publish, emitted, cancellationToken) with { Milliseconds = watch.Elapsed.TotalMilliseconds };

            var movable = key?.Movable is null ? null : _relocator.Find(key.Movable);
            using var leading = key?.Movable is null || movable is not null || hasWaited ? null : _relocator.Lead(key.Movable, cancellationToken);
            if (key?.Movable is not null && movable is null && !hasWaited)
            {
                // Тот, кого ждали, мог и не собрать проект. Тогда остальные компилируют, не выстраиваясь друг за другом.
                hasWaited = true;
                if (leading is null)
                    continue;
                // Прежний такой же запрос мог закончиться между двумя вопросами.
                movable = _relocator.Find(key.Movable);
            }
            var relocation = key?.Movable is null ? null : new Relocation(key, movable is { Refusal: null } ? movable : null, outputs!);

            var inputs = request.Check && key is not null ? ReadInputs(request, parsed) : null;
            using var building = inputs is null ? null : _roots.Build(inputs, cancellationToken);
            // Пока проверка ждала чужой корень, мог появиться и готовый ответ.
            if (inputs is not null && building is null)
                continue;
            var turn = new Turn(request.Root, request.Check, request.Path, _weights.Of(outputs is [var image, ..] ? image : "", parsed.SourceFiles.Length) + (request is { Check: true, NoCache: true } ? OwnReferencesFiles : 0));
            return InQueue(turn, () =>
            {
                var mark = _deadly.Watch(project);
                try
                {
                    watch.Restart();
                    trace?.Mark("wait");
                    return CompileNow(request, args, parsed, project, key, kindred is null ? null : (kindred, moved), inputs, relocation, outputs, trace, publish, emitted, Defer, cancellationToken) with { Milliseconds = watch.Elapsed.TotalMilliseconds };
                }
                finally
                {
                    mark.Dispose();
                }

                // Проект, который только ждёт места для тел, в падении соседа не виноват. Тела идут уже с новой отметкой.
                void Defer()
                {
                    mark.Dispose();
                    try
                    {
                        _slots.Defer(turn, cancellationToken);
                    }
                    finally
                    {
                        mark = _deadly.Watch(project);
                    }
                }
            }, cancellationToken);
        }
    }

    private CheckInputs? ReadInputs(Request request, CSharpCommandLineArguments parsed)
    {
        try
        {
            var analyzers = parsed.AnalyzerReferences.Select(r => Path.GetFullPath(r.FilePath, request.Cwd));
            return CheckInputs.Read(request, parsed, _hashes, _included.Get(parsed, request.Files), _analyzers.GetIdentity(analyzers));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private Response CompileNow(
        Request request, string[] args, CSharpCommandLineArguments parsed, string project, ResultCache.Key? key, (ResultCache.Key Key, IReadOnlySet<string> Paths)? kindred, CheckInputs? inputs,
        Relocation? relocation, string[]? outputs, StageTrace? trace, Action<string>? publish, Action? emitted, Action defer, CancellationToken requested)
    {
        // Roslyn регистрируется в токене и держит через него всю компиляцию. csc живёт одну компиляцию, а запрос — сотни проектов,
        // поэтому у каждой токен свой.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(requested);
        var cancellationToken = cancellation.Token;
        if (inputs is not null && !_roots.Has(inputs) && _saved.Restore(request, inputs, cancellationToken) is { } restored)
        {
            trace?.Mark("restore");
            _roots.Add(restored, inputs);
        }
        if (inputs is not null && CheckByRoot(request, args, inputs, trace, publish, cancellationToken) is { } quick)
        {
            // Зелёный ответ отдаётся сразу, а ложная ошибка хуже ожидания: красный подтверждается полной проверкой без кэша.
            if (VerifiesIncremental || quick.ExitCode != 0 && !IsConfirmed(quick))
            {
                var full = Run(request, args, parsed, inputs: null, shared: false, trace, out _, publish: null, cancellationToken);
                if (!Same(quick, full))
                {
                    if (Moved())
                        return full;
                    DropCaches();
                    _saved.Forget(inputs);
                    return VerifiesIncremental ? Difference(quick, full) : full with { CacheMismatch = true };
                }
            }
            var analyzed = Analyze(request, args, parsed, quick, kindred?.Paths, trace, cancellationToken);
            if (analyzed.ExitCode == 0 && !Moved())
                Store(analyzed);
            return analyzed with { Incremental = true };
        }

        // PathMap скрывает корень от компилятора, но не от генераторов: их файлы вложены в PDB, а путь из них мог попасть и в код.
        var mentionsRoot = false;
        Action<CSharpCompilation, int>? compiled = relocation is not null ? relocation.Describe : request.Check || key?.Local is null ? null
            : (compilation, _) => mentionsRoot = compilation.SyntaxTrees.AsParallel().Any(tree => tree.GetText().ToString().Contains(request.Root, StringComparison.Ordinal));
        if (relocation is not null && _moves.TryMove(relocation.Key.Movable!, relocation.Key.Place!, parsed, outputs!) is { } quickly && !Moved())
        {
            trace?.Mark("moved");
            return quickly;
        }
        if (request.IsReadyOnly)
            return new Response { IsPostponed = true };
        var response = Run(request, args, parsed, inputs, shared: !request.NoCache, trace, out var root, publish is null ? null : reference =>
        {
            publish(reference);
            defer();
        }, cancellationToken, relocation, compiled, moved: kindred?.Paths, emitted: emitted);
        if (response is { IsDeferred: true, ExitCode: 0 })
        {
            emitted?.Invoke();
            response = Analyze(request, args, parsed, response, kindred?.Paths, trace, cancellationToken);
        }
        if (!request.Check)
            trace?.Mark(relocation?.IsMoved == true ? "moved" : "built");
        if (relocation?.IsMoved == true)
        {
            if (!Moved())
                return response;
            response = Run(request, args, parsed, inputs, shared: true, trace, out root, publish: null, cancellationToken);
        }
        var isStorable = false;
        if (response.ExitCode != 0 && !request.NoCache && !VerifiesIncremental && IsConfirmed(response))
        {
            if (root is not null)
                Add(root);
        }
        else if (response.ExitCode != 0 && !request.NoCache)
        {
            // Ложная ошибка заставит агента чинить правильный код, поэтому она подтверждается без кэша.
            var confirmed = Run(request, args, parsed, inputs: null, shared: false, trace, out _, publish: null, cancellationToken);
            if (confirmed.ExitCode == 0 && !(key is not null && Moved()))
            {
                DropCaches();
                confirmed = confirmed with { CacheMismatch = true };
            }
            else if (root is not null && Lines(confirmed).SequenceEqual(Lines(response)) && !Moved())
            {
                Add(root);
            }
            response = confirmed;
        }
        else
        {
            isStorable = true;
        }
        // Корень запоминает проверку компилятором, и красный ответ анализаторов ему не мешает. На диск идёт только зелёный.
        var answer = request.Check ? Analyze(request, args, parsed, response, kindred?.Paths, trace, cancellationToken) : response;
        if (isStorable && key is not null && (request.Check || !ResultCache.HasGeneratedFiles(parsed)) && !Moved())
        {
            if (!request.Check || answer.ExitCode == 0)
            {
                var files = Store(answer, mentionsRoot);
                if (files is not null && relocation?.Generated is not null)
                {
                    _relocator.Store(relocation, files, answer.Output, parsed);
                    _moves.Store(relocation.Key.Movable!, parsed, files, answer.Output, outputs!);
                }
            }
            if (root is not null)
                Add(root);
        }
        return answer;

        // Входы изменились во время компиляции: результат к ним не относится, а два прохода могли разойтись и без вины кэша.
        // Поэтому файлы спрашиваются заново, а не берутся из начала проверки.
        bool Moved() => key != _results.GetKey(args, parsed, request with { Files = null });

        void Add(Root added)
        {
            _trees.Remember(added.Trees.Values);
            _roots.Add(added);
            if (_saved.Capture(request, args, parsed) is { } captured)
                Postpone(() => _saved.Save(added, captured));
        }

        // Выпуск сборки связывает символы заново и может исчерпать стек. Без отметки упавший после ответа воркер падал бы и дальше.
        void Postpone(Action work, string? name = null) => _later.Add(() =>
        {
            using var mark = _deadly.Watch(project);
            work();
        }, name);

        // Привязан ли ответ к worktree, решается сразу: к записи после ответа исходники уже могли измениться.
        string[]? Store(Response ready, bool mentionsRoot = false)
        {
            var dependsOnRoot = mentionsRoot || ResultCache.HasAuthoredRoot(ready.Output, request.Root, parsed);
            var files = StoreAs(key!);
            // Отмечен только ответ полной проверки: по корню генераторы могли взять прочитанное раньше. Ответ с путём такой ссылки или
            // своего worktree другому не годится: пути ссылок возвращаются по аргументам того, кто спросил.
            if (ready.IsPortable && !dependsOnRoot && kindred is { } common && !common.Paths.Any(path => ready.Output.Contains(path, StringComparison.Ordinal)))
                StoreAs(common.Key);
            return files;

            string[]? StoreAs(ResultCache.Key name)
            {
                if (ready.LateReference is not { } late)
                    return _results.Store(name, dependsOnRoot, request, ready, outputs!);
                Postpone(() =>
                {
                    if (late.Value is { } reference)
                        _results.Store(name, dependsOnRoot, request, ready with { Reference = reference }, outputs!);
                }, name.EntryFor(dependsOnRoot));
                return null;
            }
        }

        // Ложная ошибка заставит агента чинить правильный код. Чтобы отличить её от настоящей, без кэша повторяется только то место,
        // где она нашлась. Если повтор не дал в точности тех же ошибок или файлы успели измениться, решает полная проверка.
        bool IsConfirmed(Response red)
        {
            if (red.Errors is not { Lines.Length: > 0, HasPlaces: true } errors)
                return false;
            try
            {
                var repeated = Run(request, args, parsed, inputs: null, shared: false, trace, out _, publish: null, cancellationToken, suspects: errors);
                return repeated is { ExitCode: not 0, Errors: { } found } && found.Lines.SequenceEqual(errors.Lines, StringComparer.Ordinal) && !Moved();
            }
            catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException or ForeignCodeException))
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Диагностики анализаторов. Проверка компилятором их не запускает, поэтому за ней идёт проход csc с анализаторами в путях самого
    /// worktree, без корня: анализатор видит те же файлы, настройки и символы, что и при сборке. После правки внутри тел csc не нужен:
    /// повторяются только анализаторы и файлы, которых она касается, а остальное берётся из сохранённого ответа.
    /// </summary>
    private Response Analyze(
        Request request, string[] args, CSharpCommandLineArguments parsed, Response checkedByCompiler, IReadOnlySet<string>? moved, StageTrace? trace,
        CancellationToken cancellationToken)
    {
        var generated = checkedByCompiler.Generated;
        checkedByCompiler = checkedByCompiler with { Generated = null, IsDeferred = false };
        // Ошибка разбора или объявления останавливает и csc: до анализаторов он не доходит.
        if (parsed.AnalyzerReferences.IsEmpty || checkedByCompiler.Error is not null || checkedByCompiler.Errors is { StopsAnalyzers: true } && !request.NoCache)
            return checkedByCompiler;
        var loader = GetLoader(parsed, request.Cwd);
        var cache = request.NoCache ? null : OpenAnalysis(request, args, parsed, loader);
        var response = AnalyzeOnce(cache, generated);
        if (cache is null || !VerifiesIncremental || !response.IsReanalyzed)
            return response;
        var full = AnalyzeOnce(null, null);
        return Same(response, full) ? response : Difference(response, full);

        Response AnalyzeOnce(AnalysisCache.Entry? analysis, GeneratedFiles? generated)
        {
            var own = request.NoCache ? new OwnMetadata() : null;
            CSharpCompilation? compiled = null;
            var compiler = new RoslynCompiler(
                args, new BuildPaths(_roslyn, request.Cwd, _roslyn, request.TempDir), request.LibDir, loader,
                own is not null ? own.GetReference : (path, properties) => _metadata.GetReference(path, properties, path), check: false, request.Root)
            {
                Trees = request.NoCache ? null : _trees, Analyzes = true, Analysis = analysis, Generated = generated, Trace = trace, Cores = _slots.Cores,
                Compiled = (compilation, _) => compiled = compilation,
            };
            var exitCode = compiler.Run(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            trace?.Mark("analyzers");
            // После ошибок csc прерывает анализаторы, не дожидаясь их потоков, и метаданные те ещё могут читать.
            if (exitCode == 0)
                own?.Dispose();
            if (compiler.HasNothingToAnalyze)
                return checkedByCompiler;
            var isPortable = checkedByCompiler.IsPortable && compiled is not null && moved is not null
                && !PortableReference.IsObserved(compiled, moved) && !PortableReference.HasRawAccess(loader.Files, withAnalyzers: true);
            // Сообщения компилятора уже есть, и они идут первыми. В проходе анализаторов путь worktree не подменён.
            if (compiler.AnalyzerOutput is { } found)
            {
                return checkedByCompiler with
                {
                    ExitCode = checkedByCompiler.ExitCode != 0 ? checkedByCompiler.ExitCode : exitCode, Output = SolutionRunner.RestoreRoot(checkedByCompiler.Output, request.Root) + found,
                    IsPortable = isPortable, IsReanalyzed = true,
                };
            }
            // Ошибка компилятора не пропадает, даже если проход анализаторов её не увидел.
            var disagrees = exitCode == 0 && checkedByCompiler.ExitCode != 0;
            return checkedByCompiler with
            {
                ExitCode = disagrees ? checkedByCompiler.ExitCode : exitCode,
                Output = disagrees ? checkedByCompiler.Output + compiler.Output : compiler.Output,
                Unexplained = checkedByCompiler.Unexplained || exitCode != 0 && compiler.Output.Contains(" CS7038:", StringComparison.Ordinal),
                IsPortable = isPortable,
            };
        }
    }

    /// <summary>
    /// Файлы генераторов с путями этого worktree. null, если их нет или в самом тексте стоит чужой путь: тогда генераторы запускаются заново.
    /// </summary>
    private static GeneratedFiles? GeneratedOf(RoslynCompiler compiler, CSharpCommandLineArguments parsed, string root, string worktree)
    {
        // Свою подмену пути в тексте видно, а чужую из /pathmap было бы не отличить.
        if (compiler.Final is not { } final || !parsed.PathMap.IsEmpty || compiler.GeneratorReports.Any(report => report.Location.IsInSource))
            return null;
        var trees = final.SyntaxTrees.Skip(parsed.SourceFiles.Length).AsParallel().AsOrdered().Select(Take).ToArray();
        return trees.Contains(null) ? null : new GeneratedFiles([.. trees!], compiler.GeneratorReports);

        SyntaxTree? Take(SyntaxTree tree)
        {
            var path = WorktreeFiles.Move(tree.FilePath, root, worktree);
            var text = tree.GetText().ToString();
            if (root != worktree && text.Contains(root, StringComparison.Ordinal))
                return null;
            // Генератор записал путь исходника, который проверка подменила. Сборка подменять не станет.
            if (text.Contains(RoslynCompiler.BuiltRoot, StringComparison.Ordinal))
            {
                text = text.Replace(RoslynCompiler.BuiltRoot, worktree.TrimEnd('/', '\\') + Path.DirectorySeparatorChar, StringComparison.Ordinal);
                return SyntaxFactory.ParseSyntaxTree(Microsoft.CodeAnalysis.Text.SourceText.From(text, tree.Encoding, tree.GetText().ChecksumAlgorithm), tree.Options, path);
            }
            return root == worktree ? tree : RootTrees.At(tree, path);
        }
    }

    /// <summary>Сохранённые ответы анализаторов для этих входов. null, если входы не описать ключом.</summary>
    private AnalysisCache.Entry? OpenAnalysis(Request request, string[] args, CSharpCommandLineArguments parsed, AnalyzerStore.StoredLoader loader)
    {
        if (_results.GetAnalysisKey(args, parsed, request, out var moved) is not { } key)
            return null;
        return _analysis.Open(
            // Кроме таких ссылок, между worktree с одним ключом ничего не различается, и прочитать в обход символов нечего.
            key.Value, request.Root, canShare: moved.Count == 0 || !PortableReference.HasRawAccess(loader.Files, withAnalyzers: true),
            compilation => moved.Count > 0 && PortableReference.IsObserved(compilation, moved),
            () => _results.GetAnalysisKey(args, parsed, request with { Files = null }, out _) != key);
    }

    /// <param name="move">Возвращает путям корня вид, который они имеют в worktree.</param>
    private static CheckErrors ErrorsOf(RoslynCompiler compiler, Func<string, string> move)
    {
        var files = compiler.Errors.Select(error => error.Location.SourceTree?.FilePath).OfType<string>().Select(move).ToHashSet(StringComparer.Ordinal);
        return new CheckErrors(
            files, [.. compiler.Errors.Select(error => move(error.ToString())).Order(StringComparer.Ordinal)], compiler.HasDeclarationErrors,
            compiler.Errors.All(error => error.Location.SourceTree is not null)) { StopsAnalyzers = compiler.StopsAnalyzers };
    }

    /// <summary>Что положить в ответ вместо сборки, которую никто не ждал.</summary>
    private Lazy<string?>? Late(RoslynCompiler compiler, Root? root) =>
        compiler.LateReference is { } emit ? new(() => emit() is { } images ? _results.StoreReference(images.Image, images.Portable) : null)
        : compiler is { IsReferenceLate: true, SameReference: true } ? root!.Reference
        : null;

    /// <summary>
    /// Проверка по корню. Она ускоряет, но не обязана получиться: при любом отказе и сбое проект проверяется целиком,
    /// а причина видна в <c>sfah status</c>.
    /// </summary>
    private Response? CheckByRoot(Request request, string[] args, CheckInputs inputs, StageTrace? trace, Action<string>? publish, CancellationToken cancellationToken)
    {
        var refusal = Roots.Failure;
        try
        {
            if (_roots.Find(inputs, out refusal) is { } root && RunByRoot(request, args, inputs, root, trace, publish, out refusal, cancellationToken) is { } response)
                return response;
        }
        catch (Exception e) when (!VerifiesIncremental && e is not (OutOfMemoryException or OperationCanceledException or ForeignCodeException))
        {
            Console.Error.WriteLine($"проект проверен целиком из-за сбоя: {e}");
            refusal = Roots.Failure;
        }
        _roots.Refuse(refusal);
        return null;
    }

    private Response? RunByRoot(
        Request request, string[] args, CheckInputs inputs, Root root, StageTrace? trace, Action<string>? publish, out string refusal, CancellationToken cancellationToken)
    {
        refusal = "project paths are not relocatable";
        var files = new WorktreeFiles(request.Root, root.Worktree);
        // Анализаторы загружаются из хранилища по настоящим путям, а набор правил компилятор читает мимо файловой системы.
        string[] moved = [.. args.Select(arg => ProjectPlans.IsAnalyzer(arg) || arg.StartsWith("/ruleset:", StringComparison.OrdinalIgnoreCase) ? arg : files.ToRoot(arg))];
        var cwd = files.ToRoot(request.Cwd);
        if (files.IsAmbiguous)
            return null;
        var parsed = CSharpCommandLineParser.Default.Parse(moved, cwd, sdkDirectory: _roslyn, request.LibDir);
        // Шаблоны имён и относительные пути анализаторов Roslyn ищет на диске сам и нашёл бы файлы корня.
        if (parsed.AnalyzerReferences.Any(r => !Path.IsPathRooted(r.FilePath)) || parsed.SourceFiles.Any(f => !inputs.Files.ContainsKey(root.Inputs.Portable(f.Path))))
            return null;
        var compiler = new RoslynCompiler(
            moved, new BuildPaths(_roslyn, cwd, _roslyn, request.TempDir), request.LibDir, GetLoader(parsed, cwd),
            (path, properties) => _metadata.GetReference(path, properties, files.ToWorktree(path)), check: true, root.Worktree)
        {
            FileSystem = files, Trees = _trees, Base = root, Inputs = inputs, WantReference = request.WantReference, Trace = trace, Cores = _slots.Cores,
            IsReferenceLate = request.IsReferenceLate && !VerifiesIncremental, Ahead = VerifiesIncremental ? Ahead.Always : Ahead.Evident,
            Publish = publish is null ? null : images => publish(images is null ? root.Reference.Value! : _results.StoreReference(images.Image, images.Portable)), SourceRoot = request.Root,
        };
        var exitCode = compiler.Run(cancellationToken);
        trace?.Mark("rest");
        cancellationToken.ThrowIfCancellationRequested();
        if (compiler.Refusal is { } reason)
        {
            refusal = reason;
            return null;
        }
        if (files.IsAmbiguous)
            return null;
        // Без Final сообщения только об анализаторах, до исходников дело не дошло. Путь корня, который автор написал в исходнике, в готовом выводе стал бы путём этого worktree.
        if (root.Worktree != request.Root && ResultCache.MayNameRoot(compiler.Output, root.Worktree, parsed) && compiler.Final?.SyntaxTrees.Any(IsAuthored) == true)
            return null;
        _roots.Serve(root, inputs, compiler.Repeated);
        return new Response
        {
            ExitCode = exitCode,
            Output = files.ToWorktree(compiler.Output),
            Reference = Late(compiler, root) is not null ? null : compiler.SameReference ? root.Reference.Value : compiler.ReferenceImage is { } images ? _results.StoreReference(images.Image, images.Portable) : null,
            LateReference = Late(compiler, root),
            Errors = ErrorsOf(compiler, files.ToWorktree),
            Generated = GeneratedOf(compiler, parsed, root.Worktree, request.Root),
        };

        bool IsAuthored(SyntaxTree tree) =>
            inputs.Files.ContainsKey(root.Inputs.Portable(tree.FilePath)) && !ResultCache.IsIntermediate(tree.FilePath, root.Worktree)
            && ResultCache.IsAuthored(tree.GetText(cancellationToken).ToString(), tree.FilePath, root.Worktree);
    }

    private AnalyzerStore.StoredLoader GetLoader(CSharpCommandLineArguments parsed, string cwd) =>
        _analyzers.GetLoader(parsed.AnalyzerReferences.Select(r => Path.GetFullPath(r.FilePath, cwd)));

    /// <summary>Строки ответа для сравнения. В стеке исключения анализатора набор кадров зависит от того, что успел встроить JIT.</summary>
    private static IEnumerable<string> Lines(Response response) => response.Output.Split('\n')
        .Where(line => !line.StartsWith("   at ", StringComparison.Ordinal) && !line.StartsWith("   --- ", StringComparison.Ordinal))
        .Order(StringComparer.Ordinal);

    // Для тестов: каждая проверка правки сверяется с полной проверкой без кэша, а расхождение становится ошибкой.
    internal static readonly bool VerifiesIncremental = Environment.GetEnvironmentVariable("SFAH_VERIFY_INCREMENTAL") == "1";

    private static bool Same(Response quick, Response full) =>
        quick.ExitCode == full.ExitCode && quick.Reference == full.Reference && Lines(quick).SequenceEqual(Lines(full));

    /// <summary>Кэш в памяти разошёлся с полной проверкой, и верить ему больше нельзя.</summary>
    private void DropCaches()
    {
        Interlocked.Increment(ref _mismatches);
        // Ждущая запись положила бы на диск то, чему больше нет веры.
        _later.Clear();
        _trees.Forget();
        _roots.Clear();
        _analysis.Forget();
        _metadata.Forget();
        _hashes.Clear();
        _included.Clear();
        _places.Clear();
    }

    private static Response Difference(Response quick, Response full) => full with
    {
        ExitCode = 1,
        CacheMismatch = true,
        Output = $"incremental check differed from full check: exit code {quick.ExitCode} vs {full.ExitCode}, reference assembly {quick.Reference} vs {full.Reference}\n"
            + string.Concat(Lines(quick).Except(Lines(full)).Select(l => "only in incremental: " + l + "\n"))
            + string.Concat(Lines(full).Except(Lines(quick)).Select(l => "only in full: " + l + "\n")),
    };

    /// <param name="inputs">Не заданы, если проверка не станет корнем.</param>
    private Response Run(
        Request request, string[] args, CSharpCommandLineArguments parsed, CheckInputs? inputs, bool shared, StageTrace? trace, out Root? root, Action<string>? publish,
        CancellationToken cancellationToken, Relocation? relocation = null, Action<CSharpCompilation, int>? compiled = null, CheckErrors? suspects = null,
        IReadOnlySet<string>? moved = null, Action? emitted = null)
    {
        var (began, pauses) = (Stopwatch.GetTimestamp(), GC.GetTotalPauseDuration());
        // Память метаданных не видна сборщику мусора, и без явного освобождения она копится. После обычной компиляции
        // метаданные ещё могут читать потоки анализаторов, а проверка дожидается всех, кого запустила.
        var own = request.Check && !shared ? new OwnMetadata() : null;
        var loader = GetLoader(parsed, request.Cwd);
        var compiler = new RoslynCompiler(
            args, new BuildPaths(_roslyn, request.Cwd, _roslyn, request.TempDir), request.LibDir, loader,
            shared ? (path, properties) => _metadata.GetReference(path, properties, path) : own is not null ? own.GetReference : null, request.Check, request.Root)
        {
            Trees = shared ? _trees : null, Inputs = shared ? inputs : null, WantReference = request.WantReference && suspects is null, Trace = trace, Cores = _slots.Cores,
            IsReferenceLate = request.IsReferenceLate && !VerifiesIncremental, Suspects = suspects?.Files, SuspectsDeclarations = suspects?.IsDeclared == true,
            Publish = publish is null ? null : images => publish(_results.StoreReference(images!.Image, images.Portable)), SourceRoot = request.Root,
            Relocate = relocation?.Entry is null ? null : (compilation, sources) => _relocator.TryMove(relocation, parsed, compilation, sources),
            // Сверяются два ответа: в одном тела связаны заранее при первой возможности, в другом всё идёт как у csc.
            Analysis = shared && !request.Check && !parsed.AnalyzerReferences.IsEmpty ? OpenAnalysis(request, args, parsed, loader) : null,
            Compiled = compiled, Emitted = emitted, Ahead = !VerifiesIncremental ? Ahead.Evident : shared ? Ahead.Always : Ahead.Never,
            CompiledWithGenerators = (compilation, sources, generate) =>
            {
                if (!request.Check && FilesOf(parsed) is [var output, ..])
                    _weights.Learn(output, compilation, Heap > _memoryLimit ? (GC.GetTotalPauseDuration() - pauses) / Stopwatch.GetElapsedTime(began) : 0, Heap, _slots.Weight, FileBytes);
                if (relocation is not null)
                    _moves.Learn(relocation.Key.Movable!, relocation.Key.Place!, parsed, compilation, sources, generate);
            },
        };
        var exitCode = compiler.Run(cancellationToken);
        trace?.Mark("rest");
        // Прерванный csc сообщает об ошибке, а не бросает исключение. Дальше такой результат идти не должен.
        // После отмены и сбоя часть потоков Roslyn ещё работает, поэтому освобождать метаданные можно только здесь.
        cancellationToken.ThrowIfCancellationRequested();
        own?.Dispose();
        // Анализатору не хватило памяти, и Roslyn превратил это в сообщение о проекте. Ответ неполон, проект компилирует стоковый csc.
        if (compiler.Output.Contains("System.OutOfMemoryException", StringComparison.Ordinal))
            throw new InsufficientMemoryException("the compiler ran out of memory");
        if (relocation is { IsMoved: true, Entry: { } entry })
        {
            root = null;
            return new Response { ExitCode = exitCode, Output = relocation.Key.Place!.FromPortable(entry.Output), FromCache = true };
        }
        // Наблюдение возможно, только пока компиляция жива и генераторы уже отработали.
        var isPortable = moved is not null && shared && exitCode == 0 && compiler.Final is { } final
            && !PortableReference.IsObserved(final, moved) && !PortableReference.HasRawAccess(loader.Files);
        var reference = compiler.ReferenceImage is { } images ? _results.StoreReference(images.Image, images.Portable) : null;
        var late = Late(compiler, root: null);
        root = compiler.Checked is { } known ? known with { Reference = late ?? new(reference) } : null;
        if (shared && inputs is not null && root is null)
            _roots.Reject(inputs, compiler.Refusal ?? "compiler did not reach the check");
        return new Response
        {
            ExitCode = exitCode,
            Output = compiler.Output,
            Unexplained = exitCode != 0 && compiler.Output.Contains(" CS7038:", StringComparison.Ordinal),
            Reference = reference,
            LateReference = late,
            IsPortable = isPortable,
            Errors = ErrorsOf(compiler, static text => text),
            Generated = compiler.Deferred ?? (shared && suspects is null ? GeneratedOf(compiler, parsed, request.Root, request.Root) : null),
            IsDeferred = compiler.Deferred is not null,
        };
    }

    /// <summary>Файлы, которые запишет компиляция, или null, если их имена заранее не известны.</summary>
    private static string[]? FilesOf(CSharpCommandLineArguments parsed)
    {
        if (parsed.OutputFileName is not { } name)
            return null;
        var files = new List<string> { parsed.GetOutputFilePath(name) };
        if (parsed.EmitPdbFile)
            files.Add(parsed.GetPdbFilePath(name));
        if (parsed.OutputRefFilePath is { } reference)
            files.Add(reference);
        if (parsed.DocumentationPath is { } documentation)
            files.Add(documentation);
        return [.. files];
    }

    /// <summary>MSBuild передаёт аргументы через временный файл с новым именем, поэтому в ключ входит его содержимое.</summary>
    public static string[] ExpandResponseFiles(IEnumerable<string> args, string cwd)
    {
        var result = new List<string>();
        foreach (var arg in args)
        {
            if (!arg.StartsWith('@'))
            {
                result.Add(arg);
                continue;
            }
            var path = Path.GetFullPath(arg[1..].Trim('"'), cwd);
            var lines = File.ReadAllLines(path).Where(line => !line.TrimStart().StartsWith('#'));
            result.AddRange(ExpandResponseFiles(lines.SelectMany(line => CommandLineParser.SplitCommandLineIntoArguments(line, removeHashComments: true)), cwd));
        }
        return [.. result];
    }

    public Stats GetStats()
    {
        var (roots, users, served, refusals) = _roots.GetStats();
        var (busy, waiting) = _slots.Load;
        // Для демона помощник — часть этого воркера: память и ядра у них общие.
        var helper = _helper?.Ask("stats");
        return new()
        {
            IsNative = _helper is not null,
            Helped = _helper?.Reasons ?? new Dictionary<string, long>(),
            BusyCores = busy + (helper?.BusyCores ?? 0),
            WaitingProjects = waiting + (helper?.WaitingProjects ?? 0),
            ManagedBytes = GC.GetTotalMemory(forceFullCollection: false) + (helper?.ManagedBytes ?? 0),
            WorkingSetBytes = SystemMemory.Footprint() + (helper?.WorkingSetBytes ?? 0),
            TreeHits = _trees.Hits,
            TreeMisses = _trees.Misses,
            MetadataHits = _metadata.Hits,
            MetadataMisses = _metadata.Misses,
            // Перенос начинается с промаха: точно такого результата нет.
            ResultHits = _results.Hits + _relocator.Moved,
            ResultMisses = _results.Misses - _relocator.Moved,
            Mismatches = Interlocked.Read(ref _mismatches),
            Roots = roots,
            RootUsers = users,
            RootChecks = served,
            FullChecks = refusals,
        };
    }

    /// <summary>Возвращает системе свободную память, а кэши оставляет.</summary>
    public Response Release()
    {
        _helper?.Ask("collect");
        SystemMemory.Release();
        return new Response { Stats = GetStats() };
    }

    /// <summary>Выросшая куча — чаще всего мусор прошлых компиляций. Кэш вытесняется, только если занятого много и без него.</summary>
    private void Relieve()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        if (IsTight())
            Trim();
    }

    /// <summary>
    /// Сначала уходит то, что восстановит чтение файлов и запуск генераторов, затем половина корней, начиная с тех, что служат немногим.
    /// Все корни уходят, только если и этого мало.
    /// </summary>
    /// <param name="idle">Память просят у свободного воркера: он отдаёт половину корней, даже если сам укладывается в бюджет.</param>
    public Response Trim(bool idle = false)
    {
        // Свободный помощник не отдаёт память по частям, а уходит целиком: у него она почти вся своя.
        _helper?.Stop();
        _helper?.Ask(idle ? "shed" : "trim");
        _later.Clear();
        _trees.Clear();
        _metadata.Clear();
        _roots.ForgetGenerated();
        if (!idle)
            SystemMemory.Release();
        if (idle || IsTight())
        {
            _roots.Shrink();
            SystemMemory.Release();
        }
        if (IsTight())
        {
            _roots.Clear();
            _hashes.Clear();
            _places.Clear();
            SystemMemory.Release();
        }
        return new Response { Stats = GetStats() };
    }

    /// <summary>Осталось ли после уборки место для новых компиляций. Весь процесс демон остановит, если он не уместится в бюджет.</summary>
    private bool IsTight() => GC.GetTotalMemory(forceFullCollection: false) > _memoryLimit / 4 * 3 || SystemMemory.Footprint() > _budget;
}
