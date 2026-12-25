using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Worker;

/// <summary>Выполняет запросы на компиляцию и владеет общими кэшами воркера.</summary>
internal sealed class CompilerHost
{
    // Глубоко вложенные выражения компилируются рекурсивно. Стек как у главного потока csc, чтобы совпадали и отказы.
    private const int CompilerStackBytes = 8 * 1024 * 1024;

    private const long TreeCacheChars = 200_000_000;
    private const long MetadataCacheBytes = 1_000_000_000;

    private readonly string _roslyn;
    private readonly FileHashes _hashes = new();
    private readonly TreeCache _trees = new(TreeCacheChars);
    private readonly IncrementalChecks _incremental;
    private readonly MetadataCache _metadata;
    private readonly AnalyzerStore _analyzers;
    private readonly ResultCache _results;
    private readonly SolutionRunner _solutions;
    private readonly SemaphoreSlim _slots;
    private readonly long _memoryLimit;
    private int _running;
    private long _mismatches;

    public CompilerHost(string roslyn, string cacheDirectory, string dotnet, string sdkVersion, int parallelism, long memoryLimit)
    {
        _slots = new SemaphoreSlim(parallelism);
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
        _incremental = new IncrementalChecks(_trees, _metadata, _hashes, image => _results.StoreObject(image));
    }

    public string StoreAnalyzer(string path) => _analyzers.Store(path);

    private static string MvidOf(Type type) => type.Module.ModuleVersionId.ToString("N");

    public Response Check(Request request) => _solutions.Check(request);

    public Response Verify(Request request) => _solutions.Verify(request);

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
    private void Enter()
    {
        _slots.Wait();
        if (GC.GetTotalMemory(forceFullCollection: false) > _memoryLimit)
        {
            Trim();
            while (GC.GetTotalMemory(forceFullCollection: false) > _memoryLimit && Volatile.Read(ref _running) > 0)
                Thread.Sleep(50);
        }
        Interlocked.Increment(ref _running);
    }

    /// <summary>Запуск стороннего процесса. Потолок кучи задан только воркеру и по наследству перейти не должен.</summary>
    public static ProcessStartInfo Tool(string program, string cwd)
    {
        var start = new ProcessStartInfo(program) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment.Remove("DOTNET_GCHeapHardLimit");
        return start;
    }

    /// <summary>Работа вне воркера, которая занимает машину так же, как компиляция.</summary>
    public T InQueue<T>(Func<T> work)
    {
        Enter();
        try
        {
            return work();
        }
        finally
        {
            Leave();
        }
    }

    private void Leave()
    {
        Interlocked.Decrement(ref _running);
        _slots.Release();
    }

    public Response Compile(Request request)
    {
        var watch = Stopwatch.StartNew();
        var args = ExpandResponseFiles(request.Args, request.Cwd);
        var parsed = CSharpCommandLineParser.Default.Parse(args, request.Cwd, sdkDirectory: _roslyn, request.LibDir);
        var outputs = request.Check ? [] : Outputs(parsed);

        var key = request.NoCache || outputs is null ? null : _results.GetKey(args, parsed, request);
        if (key is not null && _results.TryRestore(key, request, outputs!) is { } restored)
            return restored with { Milliseconds = watch.Elapsed.TotalMilliseconds };

        return InQueue(() =>
        {
            watch.Restart();
            return CompileNow(request, args, parsed, key, outputs) with { Milliseconds = watch.Elapsed.TotalMilliseconds };
        });
    }

    private Response CompileNow(Request request, string[] args, CSharpCommandLineArguments parsed, string? key, string[]? outputs)
    {
        var project = request.Check && key is not null ? _results.GetKey(args, parsed, request, project: true) : null;
        string[] references = [.. parsed.MetadataReferences.Select(r => r.Reference).Where(_results.IsObject)];
        if (project is not null
            && CheckEdit(project, [.. parsed.SourceFiles.Select(f => f.Path)], references, request) is { } quick)
        {
            if (VerifiesIncremental && Compare(quick, Run(request, args, parsed, shared: false, out _)) is { } difference)
                return difference;
            if (quick.ExitCode == 0 && key == _results.GetKey(args, parsed, request))
                _results.Store(key!, request, quick, outputs!);
            return quick with { Incremental = true };
        }

        var response = Run(request, args, parsed, shared: !request.NoCache, out var known);
        if (response.ExitCode != 0 && !request.NoCache)
        {
            // Ложная ошибка заставит агента чинить правильный код, поэтому она подтверждается без кэша.
            var confirmed = Run(request, args, parsed, shared: false, out _);
            if (confirmed.ExitCode == 0)
            {
                Interlocked.Increment(ref _mismatches);
                confirmed = confirmed with { CacheMismatch = true };
                _trees.Clear();
                _incremental.Clear();
                _metadata.Clear();
                _hashes.Clear();
            }
            else if (project is not null && known is not null && Lines(confirmed).SequenceEqual(Lines(response)))
            {
                _incremental.Add(project, known);
            }
            response = confirmed;
        }
        else if (key is not null && key == _results.GetKey(args, parsed, request))
        {
            // Ключ пересчитан: если входы изменились во время компиляции, результат к ним не относится.
            _results.Store(key, request, response, outputs!);
            if (project is not null && known is not null)
                _incremental.Add(project, known);
        }
        return response;
    }

    /// <summary>Проверка правки ускоряет, но не обязана получиться: при любом сбое в ней проект проверяется целиком.</summary>
    private Response? CheckEdit(string project, string[] files, string[] references, Request request)
    {
        try
        {
            return _incremental.TryCheck(project, files, references, request.Root, request.WantReference, CancellationToken.None);
        }
        catch (Exception e) when (!VerifiesIncremental && e is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"правка проверена целиком из-за сбоя: {e}");
            return null;
        }
    }

    private static IEnumerable<string> Lines(Response response) => response.Output.Split('\n').Order(StringComparer.Ordinal);

    // Для тестов: каждая проверка правки сверяется с полной проверкой без кэша, а расхождение становится ошибкой.
    private static readonly bool VerifiesIncremental = Environment.GetEnvironmentVariable("SFAH_VERIFY_INCREMENTAL") == "1";

    private Response? Compare(Response quick, Response full)
    {
        if (quick.ExitCode == full.ExitCode && quick.Reference == full.Reference && Lines(quick).SequenceEqual(Lines(full)))
            return null;
        Interlocked.Increment(ref _mismatches);
        return full with
        {
            ExitCode = 1,
            CacheMismatch = true,
            Output = $"проверка правки разошлась с полной: код {quick.ExitCode} и {full.ExitCode}, ссылочная сборка {quick.Reference} и {full.Reference}\n"
                + string.Concat(Lines(quick).Except(Lines(full)).Select(l => "только при правке: " + l + "\n"))
                + string.Concat(Lines(full).Except(Lines(quick)).Select(l => "только в полной: " + l + "\n")),
        };
    }

    private Response Run(Request request, string[] args, CSharpCommandLineArguments parsed, bool shared, out CheckedProject? known)
    {
        var directory = request.Cwd;
        var loader = _analyzers.GetLoader(parsed.AnalyzerReferences.Select(r => Path.GetFullPath(r.FilePath, directory)));
        var compiler = new RoslynCompiler(
            args, new BuildPaths(_roslyn, directory, _roslyn, request.TempDir), request.LibDir, loader,
            shared ? _trees : null, shared ? _metadata : null, request.Check, request.WantReference, request.Root);
        var output = new StringWriter(CultureInfo.InvariantCulture);
        var exitCode = compiler.Run(output);
        var reference = compiler.ReferenceImage is { } image ? _results.StoreObject(image) : null;
        known = compiler.Checked;
        if (known is not null)
        {
            known.Reference = reference;
            known.References = [.. parsed.MetadataReferences.Select(r => r.Reference).Where(_results.IsObject)];
        }
        return new Response
        {
            ExitCode = exitCode,
            Output = compiler.CheckOutput ?? output.ToString(),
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

    public Stats GetStats() => new()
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
    };

    public Response Trim()
    {
        _trees.Clear();
        _incremental.Clear();
        _metadata.Clear();
        _hashes.Clear();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        return new Response { Stats = GetStats() };
    }
}
