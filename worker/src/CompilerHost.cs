using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Worker;

/// <summary>Выполняет запросы на компиляцию и владеет общими кэшами воркера.</summary>
internal sealed partial class CompilerHost
{
    // Глубоко вложенные выражения компилируются рекурсивно. Стек как у главного потока csc, чтобы совпадали и отказы.
    private const int CompilerStackBytes = 8 * 1024 * 1024;

    private const long TrimPauseMilliseconds = 10_000;
    private const long TreeCacheChars = 200_000_000;
    private const long MetadataCacheBytes = 1_000_000_000;

    // Корень тяжелее дерева из общего кэша: у него связанные символы. OrchardCore целиком — около 12 миллионов символов.
    private const long RootChars = 40_000_000;

    private readonly string _roslyn;
    private readonly FileHashes _hashes = new();
    private readonly TreeCache _trees = new(TreeCacheChars);
    private readonly Roots _roots = new(RootChars);
    private readonly MetadataCache _metadata;
    private readonly AnalyzerStore _analyzers;
    private readonly ResultCache _results;
    private readonly SolutionRunner _solutions;
    private readonly Slots _slots;
    private readonly long _memoryLimit;
    private int _running;
    private long _trimmed = long.MinValue / 2;
    private long _mismatches;

    public CompilerHost(string roslyn, string cacheDirectory, string dotnet, string sdkVersion, int parallelism, long memoryLimit)
    {
        _slots = new Slots(parallelism);
        // Жёсткий потолок кучи равен всему бюджету (его задаёт демон), поэтому вытеснение начинается заметно раньше.
        _memoryLimit = memoryLimit / 3 * 2;
        _solutions = new SolutionRunner(this, new ProjectPlans(cacheDirectory, dotnet, sdkVersion, _hashes, parallelism), cacheDirectory, dotnet, roslyn);
        _roslyn = roslyn;
        _metadata = new MetadataCache(_hashes, MetadataCacheBytes);
        _analyzers = new AnalyzerStore(Path.Combine(cacheDirectory, "analyzers"), _hashes);
        // На результат влияют обе сборки Roslyn с патчами и сам воркер: он решает, что связывать заново.
        var version = CommonCompiler.GetProductVersion(typeof(CSharpCompiler))
            + string.Concat(new[] { typeof(CSharpCompiler), typeof(Compilation), typeof(CompilerHost) }.Select(MvidOf));
        _results = new ResultCache(cacheDirectory, version, _hashes);
    }

    public string StoreAnalyzer(string path) => _analyzers.Store(path);

    private static string MvidOf(Type type) => type.Module.ModuleVersionId.ToString("N");

    public Response Check(Request request, CancellationToken cancellationToken) => _solutions.Check(request, cancellationToken);

    public Response Verify(Request request, CancellationToken cancellationToken) => _solutions.Verify(request, cancellationToken);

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

    /// <summary>
    /// Очередь на компиляцию. Когда память воркера подходит к пределу, сначала вытесняется кэш,
    /// а затем новые компиляции ждут, пока закончатся начатые.
    /// </summary>
    private void Enter(string root, CancellationToken cancellationToken)
    {
        _slots.Enter(root, cancellationToken);
        if (GC.GetTotalMemory(forceFullCollection: false) > _memoryLimit)
        {
            // Если память заняли сами компиляции, вытеснять нечего, а каждая такая попытка останавливает всех.
            var last = Interlocked.Read(ref _trimmed);
            if (Environment.TickCount64 - last > TrimPauseMilliseconds && Interlocked.CompareExchange(ref _trimmed, Environment.TickCount64, last) == last)
                Trim();
            while (GC.GetTotalMemory(forceFullCollection: false) > _memoryLimit && Volatile.Read(ref _running) > 0 && !cancellationToken.IsCancellationRequested)
                Thread.Sleep(50);
        }
        Interlocked.Increment(ref _running);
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
    public T InQueue<T>(string root, Func<T> work, CancellationToken cancellationToken)
    {
        Enter(root, cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return work();
        }
        finally
        {
            Leave(root);
        }
    }

    private void Leave(string root)
    {
        Interlocked.Decrement(ref _running);
        _slots.Leave(root);
    }

    /// <exception cref="OperationCanceledException">Запрос отменён. Ни в кэш, ни в корни его результат не попал.</exception>
    public Response Compile(Request request, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var args = ExpandResponseFiles(request.Args, request.Cwd);
        var parsed = CSharpCommandLineParser.Default.Parse(args, request.Cwd, sdkDirectory: _roslyn, request.LibDir);
        var outputs = request.Check ? [] : Outputs(parsed);
        while (true)
        {
            var key = request.NoCache || outputs is null ? null : _results.GetKey(args, parsed, request);
            if (key is not null && _results.TryRestore(key, request, outputs!) is { } restored)
                return restored with { Milliseconds = watch.Elapsed.TotalMilliseconds };

            var inputs = request.Check && key is not null ? ReadInputs(request, parsed) : null;
            using var building = inputs is null ? null : _roots.Build(inputs, cancellationToken);
            // Пока проверка ждала чужой корень, мог появиться и готовый ответ.
            if (inputs is not null && building is null)
                continue;
            return InQueue(request.Root, () =>
            {
                watch.Restart();
                return CompileNow(request, args, parsed, key, inputs, outputs, cancellationToken) with { Milliseconds = watch.Elapsed.TotalMilliseconds };
            }, cancellationToken);
        }
    }

    private ProjectInputs? ReadInputs(Request request, CSharpCommandLineArguments parsed)
    {
        try
        {
            var analyzers = parsed.AnalyzerReferences.Select(r => Path.GetFullPath(r.FilePath, request.Cwd));
            return ProjectInputs.Read(request, parsed, _hashes, _analyzers.GetIdentity(analyzers));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private Response CompileNow(
        Request request, string[] args, CSharpCommandLineArguments parsed, string? key, ProjectInputs? inputs, string[]? outputs, CancellationToken requested)
    {
        // Roslyn регистрируется в токене и держит через него всю компиляцию. csc живёт одну компиляцию, а запрос — сотни проектов,
        // поэтому у каждой токен свой.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(requested);
        var cancellationToken = cancellation.Token;
        if (inputs is not null && CheckByRoot(request, args, inputs, cancellationToken) is { } quick)
        {
            // Зелёный ответ отдаётся сразу, а ложная ошибка хуже ожидания: красный подтверждается полной проверкой без кэша.
            if (VerifiesIncremental || quick.ExitCode != 0)
            {
                var full = Run(request, args, parsed, inputs: null, shared: false, out _, cancellationToken);
                if (!Same(quick, full))
                {
                    if (Moved())
                        return full;
                    DropCaches();
                    return VerifiesIncremental ? Difference(quick, full) : full with { CacheMismatch = true };
                }
            }
            if (quick.ExitCode == 0 && !Moved())
                _results.Store(key!, request, quick, outputs!);
            return quick with { Incremental = true };
        }

        var response = Run(request, args, parsed, inputs, shared: !request.NoCache, out var root, cancellationToken);
        if (response.ExitCode != 0 && !request.NoCache)
        {
            // Ложная ошибка заставит агента чинить правильный код, поэтому она подтверждается без кэша.
            var confirmed = Run(request, args, parsed, inputs: null, shared: false, out _, cancellationToken);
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
        else if (key is not null && !Moved())
        {
            _results.Store(key, request, response, outputs!);
            if (root is not null)
                Add(root);
        }
        return response;

        // Входы изменились во время компиляции: результат к ним не относится, а два прохода могли разойтись и без вины кэша.
        bool Moved() => key != _results.GetKey(args, parsed, request);

        void Add(Root added)
        {
            _trees.Remember(added.Trees.Values);
            _roots.Add(added);
        }
    }

    /// <summary>
    /// Проверка по корню. Она ускоряет, но не обязана получиться: при любом отказе и сбое проект проверяется целиком,
    /// а причина видна в <c>sfah status</c>.
    /// </summary>
    private Response? CheckByRoot(Request request, string[] args, ProjectInputs inputs, CancellationToken cancellationToken)
    {
        var refusal = Roots.Failure;
        try
        {
            if (_roots.Find(inputs, out refusal) is { } root && RunByRoot(request, args, inputs, root, out refusal, cancellationToken) is { } response)
                return response;
        }
        catch (Exception e) when (!VerifiesIncremental && e is not (OutOfMemoryException or OperationCanceledException))
        {
            Console.Error.WriteLine($"проект проверен целиком из-за сбоя: {e}");
            refusal = Roots.Failure;
        }
        _roots.Refuse(refusal);
        return null;
    }

    private Response? RunByRoot(Request request, string[] args, ProjectInputs inputs, Root root, out string refusal, CancellationToken cancellationToken)
    {
        refusal = "пути проекта не переносятся";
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
            FileSystem = files, Trees = _trees, Base = root, Inputs = inputs, WantReference = request.WantReference,
        };
        var exitCode = compiler.Run(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (compiler.Refusal is { } reason)
        {
            refusal = reason;
            return null;
        }
        if (files.IsAmbiguous)
            return null;
        _roots.Serve(root, inputs, compiler.Repeated);
        return new Response
        {
            ExitCode = exitCode,
            Output = files.ToWorktree(compiler.Output),
            Reference = compiler.SameReference ? root.Reference : compiler.ReferenceImage is { } image ? _results.StoreObject(image) : null,
        };
    }

    private AnalyzerStore.StoredLoader GetLoader(CSharpCommandLineArguments parsed, string cwd) =>
        _analyzers.GetLoader(parsed.AnalyzerReferences.Select(r => Path.GetFullPath(r.FilePath, cwd)));

    /// <summary>Строки ответа для сравнения. В стеке исключения анализатора набор кадров зависит от того, что успел встроить JIT.</summary>
    private static IEnumerable<string> Lines(Response response) => response.Output.Split('\n')
        .Where(line => !line.StartsWith("   at ", StringComparison.Ordinal) && !line.StartsWith("   --- ", StringComparison.Ordinal))
        .Order(StringComparer.Ordinal);

    // Для тестов: каждая проверка правки сверяется с полной проверкой без кэша, а расхождение становится ошибкой.
    private static readonly bool VerifiesIncremental = Environment.GetEnvironmentVariable("SFAH_VERIFY_INCREMENTAL") == "1";

    private static bool Same(Response quick, Response full) =>
        quick.ExitCode == full.ExitCode && quick.Reference == full.Reference && Lines(quick).SequenceEqual(Lines(full));

    /// <summary>Кэш в памяти разошёлся с полной проверкой, и верить ему больше нельзя.</summary>
    private void DropCaches()
    {
        Interlocked.Increment(ref _mismatches);
        _trees.Forget();
        _roots.Clear();
        _metadata.Forget();
        _hashes.Clear();
    }

    private static Response Difference(Response quick, Response full) => full with
    {
        ExitCode = 1,
        CacheMismatch = true,
        Output = $"проверка правки разошлась с полной: код {quick.ExitCode} и {full.ExitCode}, ссылочная сборка {quick.Reference} и {full.Reference}\n"
            + string.Concat(Lines(quick).Except(Lines(full)).Select(l => "только при правке: " + l + "\n"))
            + string.Concat(Lines(full).Except(Lines(quick)).Select(l => "только в полной: " + l + "\n")),
    };

    /// <param name="inputs">Не заданы, если проверка не станет корнем.</param>
    private Response Run(
        Request request, string[] args, CSharpCommandLineArguments parsed, ProjectInputs? inputs, bool shared, out Root? root, CancellationToken cancellationToken)
    {
        // Память метаданных не видна сборщику мусора, и без явного освобождения она копится. После обычной компиляции
        // метаданные ещё могут читать потоки анализаторов, а проверка дожидается всех, кого запустила.
        var own = request.Check && !shared ? new OwnMetadata() : null;
        var compiler = new RoslynCompiler(
            args, new BuildPaths(_roslyn, request.Cwd, _roslyn, request.TempDir), request.LibDir, GetLoader(parsed, request.Cwd),
            shared ? (path, properties) => _metadata.GetReference(path, properties, path) : own is not null ? own.GetReference : null, request.Check, request.Root)
        {
            Trees = shared ? _trees : null, Inputs = shared ? inputs : null, WantReference = request.WantReference,
        };
        var exitCode = compiler.Run(cancellationToken);
        // Прерванный csc сообщает об ошибке, а не бросает исключение. Дальше такой результат идти не должен.
        // После отмены и сбоя часть потоков Roslyn ещё работает, поэтому освобождать метаданные можно только здесь.
        cancellationToken.ThrowIfCancellationRequested();
        own?.Dispose();
        var reference = compiler.ReferenceImage is { } image ? _results.StoreObject(image) : null;
        root = compiler.Checked is { } known ? known with { Reference = reference } : null;
        if (shared && inputs is not null && root is null)
            _roots.Reject(inputs, compiler.Refusal ?? "компилятор не дошёл до проверки");
        return new Response
        {
            ExitCode = exitCode,
            Output = compiler.Output,
            Unexplained = exitCode != 0 && compiler.Output.Contains(" CS7038:", StringComparison.Ordinal),
            Reference = reference,
        };
    }

    /// <summary>Файлы, которые запишет компиляция, или null, если их имена заранее не известны.</summary>
    private static string[]? Outputs(CSharpCommandLineArguments parsed)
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
    private static string[] ExpandResponseFiles(IEnumerable<string> args, string cwd)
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
        return new()
        {
            ManagedBytes = GC.GetTotalMemory(forceFullCollection: false),
            WorkingSetBytes = Process.GetCurrentProcess().WorkingSet64,
            TreeHits = _trees.Hits,
            TreeMisses = _trees.Misses,
            MetadataHits = _metadata.Hits,
            MetadataMisses = _metadata.Misses,
            ResultHits = _results.Hits,
            ResultMisses = _results.Misses,
            Mismatches = Interlocked.Read(ref _mismatches),
            Roots = roots,
            RootUsers = users,
            RootChecks = served,
            FullChecks = refusals,
        };
    }

    /// <summary>
    /// Сначала уходит то, что восстановит чтение файлов, затем половина корней, начиная с тех, что служат немногим.
    /// Все корни уходят, только если и этого мало.
    /// </summary>
    public Response Trim()
    {
        _trees.Clear();
        _metadata.Clear();
        _roots.Shrink();
        Collect();
        if (GC.GetTotalMemory(forceFullCollection: false) > _memoryLimit / 2)
        {
            _roots.Clear();
            _hashes.Clear();
            Collect();
        }
        return new Response { Stats = GetStats() };
    }

    private static void Collect()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        if (!OperatingSystem.IsLinux())
            return;
        try
        {
            ReturnFreeMemory(0);
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            // В musl такой функции нет.
        }
    }

    /// <summary>glibc сам не возвращает системе память, освобождённую внутри его арен.</summary>
    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    private static partial int ReturnFreeMemory(nint keep);
}
