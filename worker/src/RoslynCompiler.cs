using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Sfah.Analysis;
using Sfah.Reuse;

namespace Sfah.Worker;

/// <summary>
/// Тот же csc, запущенный внутри воркера. Меняется только происхождение входов: деревья и метаданные берутся из общего кэша,
/// а у проверки по корню — ещё и проверенные символы. Проверки, ловеринг и генерация кода остаются в Roslyn.
/// </summary>
internal sealed class RoslynCompiler : CSharpCompiler
{
    private readonly Func<string, MetadataReferenceProperties, PortableExecutableReference>? _metadata;
    private readonly bool _check;
    private readonly string _worktree;
    private readonly string? _tempDirectory;
    private ImmutableArray<AnalyzerConfigOptionsResult> _sourceOptions;
    private AnalyzerDriver? _suppression;
    private readonly StringWriter _console = new(CultureInfo.InvariantCulture);
    private readonly AnalyzerStore.StoredLoader _loader;
    private bool _hasLoadFailures;

    /// <summary>Файлы проекта, где нетронутые представлены деревьями корня. У новой проверки не заданы.</summary>
    private ImmutableArray<SyntaxTree> _shared;

    /// <summary>Деревья созданы нами: у каждого файла один путь, и настройки находятся по нему.</summary>
    private bool _isPlain;

    /// <summary>Чем заменён путь worktree там, где он вошёл бы в сборку.</summary>
    public const string BuiltRoot = "/_sfah/";

    /// <param name="worktree">Корень worktree в тех путях, которые видит компиляция.</param>
    public RoslynCompiler(
        string[] args, BuildPaths paths, string? libDirectory, AnalyzerStore.StoredLoader loader,
        Func<string, MetadataReferenceProperties, PortableExecutableReference>? metadata, bool check, string worktree)
        : base(CSharpCommandLineParser.Default, responseFile: null, args, paths, libDirectory, loader)
    {
        _metadata = metadata;
        _check = check;
        _worktree = worktree;
        _tempDirectory = paths.TempDirectory;
        _loader = loader;
        // Ответ проверки состоит из одних диагностик.
        if (check)
            Arguments.DisplayLogo = false;
        // Имя file-типа содержит хеш пути к файлу. Без подмены корня метаданные одного и того же проекта различались бы
        // между worktree, и правка в нём перекомпилировала бы всех зависимых. В текст диагностик подмена попадает редко, её убирает SolutionRunner.
        if (check && worktree.Length > 0)
            Arguments.PathMap = CommandLineParser.SortPathMap(Arguments.PathMap.Add(new(worktree.TrimEnd('/', '\\') + Path.DirectorySeparatorChar, BuiltRoot)));
    }

    /// <summary>Общий кэш деревьев. Без него проверка ни с кем ничего не делит и корнем не станет.</summary>
    public TreeCache? Trees { get; init; }

    /// <summary>Корень, по которому проверяется проект, или null для полной проверки.</summary>
    public Root? Base { get; init; }

    /// <summary>Заданы, если проверка идёт по корню или может стать им.</summary>
    public CheckInputs? Inputs { get; init; }

    public bool WantReference { get; init; }

    /// <summary>
    /// Проход анализаторов: csc идёт своим обычным путём до конца, поэтому диагностики, подавители, severity и порядок стадий
    /// те же, что у <c>dotnet build</c>. Ничего из записанного им на диск не попадает.
    /// </summary>
    public bool Analyzes
    {
        get => _analyzes;
        init
        {
            _analyzes = value;
            if (!value)
                return;
            Arguments.DisplayLogo = false;
            Arguments.ReportAnalyzer = StageTrace.IsOn;
            FileSystem = new DiscardedOutputs();
        }
    }

    private readonly bool _analyzes;

    /// <summary>Кроме подавителей анализаторов нет: у проекта их не подключили или <c>RunAnalyzers</c> выключен.</summary>
    public bool HasNothingToAnalyze { get; private set; }

    /// <summary>Сборку никто не ждёт: вместо неё готовится <see cref="LateReference"/>.</summary>
    public bool IsReferenceLate { get; init; }

    /// <summary>Выпускает сборку уже после ответа. null, если подходит сборка корня или выпускать нечего.</summary>
    public Func<ReferenceImages?>? LateReference { get; private set; }

    /// <summary>Файлы, ошибки в которых нужно подтвердить. Остальные тела не связываются.</summary>
    public IReadOnlySet<string>? Suspects { get; init; }

    /// <summary>Подтвердить нужно ошибки объявлений.</summary>
    public bool SuspectsDeclarations { get; init; }

    /// <summary>Ошибки компилятора и файлы, к которым они относятся.</summary>
    public ImmutableArray<Diagnostic> Errors { get; private set; } = [];

    /// <summary>Ошибки появились уже в объявлениях.</summary>
    public bool HasDeclarationErrors { get; private set; }

    /// <summary>После таких ошибок csc анализаторы не запускает.</summary>
    public bool StopsAnalyzers { get; private set; }

    /// <summary>Читает проверку с диска вместо того, чтобы её выполнять.</summary>
    public Func<CSharpCompilation, CSharpParseOptions, RootCheck>? Saved { get; init; }

    /// <summary>Уже прочитанные ключи подписи по путям, которые видит компиляция.</summary>
    public IReadOnlyDictionary<string, byte[]> Keys { get; init; } = ImmutableDictionary<string, byte[]>.Empty;

    public StageTrace? Trace { get; init; }

    /// <summary>Сколько ядер у воркера.</summary>
    public int Cores { get; init; } = Environment.ProcessorCount;

    public Ahead Ahead { get; init; }

    /// <summary>
    /// Получает ссылочную сборку сразу после объявлений, до проверки тел, или null, если подходит сборка корня. Может быть вызвано
    /// ещё раз. Не задано, если сборки никто не ждёт.
    /// </summary>
    public Action<ReferenceImages?>? Publish { get; init; }

    /// <summary>
    /// Сборка: пробует обойтись переносом готового результата. Получает компиляцию вместе с созданными файлами и число исходников,
    /// возвращает, записаны ли выходные файлы.
    /// </summary>
    public Func<CSharpCompilation, int, bool>? Relocate { get; init; }

    /// <summary>Сборка: выходные файлы записаны. Получает то же, что <see cref="Relocate"/>.</summary>
    public Action<CSharpCompilation, int>? Compiled { get; init; }

    /// <summary>Сборка: выходные файлы записаны, а анализаторы ещё работают. Ошибку они найти ещё могут.</summary>
    public Action? Emitted { get; init; }

    /// <summary>Первое исключение анализатора или генератора. Наблюдает только воркер в машинном коде.</summary>
    private System.Runtime.CompilerServices.StrongBox<Exception?>? _failure;

    protected override Action? EmittedBeforeAnalyzers => Emitted is null || Deferred is not null ? null : () =>
    {
        if (_failure?.Value is not null)
            return;
        Trace?.Mark("emit");
        Emitted();
    };

    /// <summary>
    /// То же, но ещё умеет выполнить часть генераторов так, будто файлы лежат в другом месте. Аргументы: какие генераторы и новый путь по прежнему.
    /// </summary>
    public Action<CSharpCompilation, int, Func<Func<ISourceGenerator, bool>, Func<string, string>, SyntaxTree[]>>? CompiledWithGenerators { get; init; }

    private bool _hasReference;

    /// <summary>То же, что напечатал бы csc.</summary>
    public string Output => _checkOutput ?? _console.ToString();

    private string? _checkOutput;

    /// <summary>Сборка без тел методов, на которую смогут сослаться зависимые проекты.</summary>
    public ReferenceImages? ReferenceImage { get; private set; }

    /// <summary>Корень worktree, чьи исходники проверяются: проверка по корню идёт в чужих путях.</summary>
    public string SourceRoot { get; init; } = "";

    /// <summary>Проверенная компиляция. По ней видно, о чём спрашивали символы ссылок.</summary>
    public CSharpCompilation? Final { get; private set; }

    /// <summary>Подходит ссылочная сборка корня.</summary>
    public bool SameReference { get; private set; }

    /// <summary>Почему проверка по корню не получилась или почему сама проверка корнем не станет.</summary>
    public string? Refusal { get; private set; }

    /// <summary>Новый корень.</summary>
    public Root? Checked { get; private set; }

    /// <summary>Сколько файлов связано заново.</summary>
    public int Repeated { get; private set; }

    public int Run(CancellationToken cancellationToken)
    {
        using var files = FileSystem is WorktreeFiles ? null : new Engine.TrackedFiles(FileSystem);
        if (files is not null)
            FileSystem = files;
        var failure = NativeCode.Known is null ? null : ForeignFailure.Watch();
        _failure = failure;
        if (failure is not null && NativeCode.IsFaulty)
            ForeignFailure.Report(new InvalidOperationException("SFAH_NATIVE_FAULT"));
        var exitCode = Run(_console, cancellationToken);
        // Исключение чужого кода и отмена приходят вместе: отменённому ответа не нужно вовсе.
        if (failure?.Value is { } exception && !cancellationToken.IsCancellationRequested)
            throw new ForeignCodeException(exception);
        Trace?.Mark("compiled");
        SaveAnalysis(cancellationToken);
        if (Analyzes && StageTrace.IsOn)
        {
            // Таблица времени идёт последней и нужна только записи стадий.
            var text = _console.ToString();
            if (text.IndexOf(CodeAnalysisResources.MultithreadedAnalyzerExecutionNote, StringComparison.Ordinal) is >= 0 and var at)
            {
                Trace?.Analyzers(text[at..]);
                _console.GetStringBuilder().Length = at;
            }
        }
        return exitCode;
    }

    public override Func<string, MetadataReferenceProperties, PortableExecutableReference> GetMetadataProvider() =>
        _metadata ?? base.GetMetadataProvider();

    public override Compilation? CreateCompilation(
        TextWriter consoleOutput, TouchedFileLogger? touchedFilesLogger, ErrorLogger? errorLogger,
        ImmutableArray<AnalyzerConfigOptionsResult> analyzerConfigOptions, AnalyzerConfigOptionsResult globalConfigOptions)
    {
        _sourceOptions = analyzerConfigOptions;
        if (Trees is not null && TryParseSources(Trees) is { } parsed)
        {
            _isPlain = true;
            return CreateFromTrees(parsed, consoleOutput, touchedFilesLogger, errorLogger, analyzerConfigOptions, globalConfigOptions);
        }
        Refusal = "duplicate files, app.config, or unreadable file";
        // Особые случаи (скрипты, повторы файлов, файлы, которые не читаются, app.config) отдаются стоковому пути целиком.
        return Base is not null ? null : base.CreateCompilation(consoleOutput, touchedFilesLogger, errorLogger, analyzerConfigOptions, globalConfigOptions);
    }

    private SyntaxTree[]? TryParseSources(TreeCache cache)
    {
        var files = Arguments.SourceFiles;
        if (Arguments.AppConfigPath is not null || files.Any(f => f.IsScript || f.IsInputRedirected))
            return null;

        var parsed = new SyntaxTree?[files.Length];
        var shared = new SyntaxTree[files.Length];
        var normalized = new string?[files.Length];
        Parallel.For(0, files.Length, (i, state) =>
        {
            if (FindInRoot(files[i].Path) is { } known)
            {
                shared[i] = RootTrees.Take(known, Arguments.ParseOptions, default);
                parsed[i] = RootTrees.Exact(shared[i], Arguments.ParseOptions);
                normalized[i] = Path.GetFullPath(files[i].Path);
                return;
            }
            var text = TryReadFileContent(files[i], new List<DiagnosticInfo>(), out normalized[i]);
            if (text is null)
            {
                state.Stop();
                return;
            }
            // Файлы, которыми worktree отличается от корня, нужны только ему, и держать их после проверки незачем.
            parsed[i] = shared[i] = Base is null
                ? cache.Get(text, Arguments.ParseOptions, files[i].Path)
                : SyntaxFactory.ParseSyntaxTree(text, Arguments.ParseOptions, files[i].Path);
        });
        if (parsed.Contains(null) || normalized.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
            return null;
        if (Base is not null)
            _shared = ImmutableArray.Create(shared);
        return parsed!;
    }

    /// <summary>Дерево корня, если файл с тех пор не изменился.</summary>
    private SyntaxTree? FindInRoot(string path) => IsUnchanged(path) ? Base!.Trees.GetValueOrDefault(path) : null;

    private bool IsUnchanged(string path)
    {
        if (Base is null)
            return false;
        // Пути компиляции уже переписаны на пути корня, а у входов они без worktree.
        var key = Base.Inputs.Portable(path);
        return Inputs!.Files.TryGetValue(key, out var hash) && Base.Inputs.Files.TryGetValue(key, out var known) && hash == known;
    }

    /// <summary>Вторая половина <c>CSharpCompiler.CreateCompilation</c>: всё, что следует за разбором файлов.</summary>
    private CSharpCompilation? CreateFromTrees(
        SyntaxTree[] parsed, TextWriter consoleOutput, TouchedFileLogger? touchedFilesLogger, ErrorLogger? errorLogger,
        ImmutableArray<AnalyzerConfigOptionsResult> analyzerConfigOptions, AnalyzerConfigOptionsResult globalConfigOptions)
    {
        foreach (var tree in parsed)
            touchedFilesLogger?.AddRead(tree.FilePath);

        var diagnostics = new List<DiagnosticInfo>();
        var references = ResolveMetadataReferences(diagnostics, touchedFilesLogger, out var directiveResolver);
        if (ReportDiagnostics(diagnostics, consoleOutput, errorLogger, compilation: null))
            return null;

        var provider = new PathOptionsProvider(new CompilerSyntaxTreeOptionsProvider(parsed, analyzerConfigOptions, globalConfigOptions), parsed);
        if (Base is { Input: var input })
        {
            // Компиляция сравнивает эти объекты по ссылке. Всё, от чего они зависят, у корня такое же.
            return RootTrees.Derive(input, ImmutableArray.Create(parsed), [.. references], Arguments.CompilationOptions
                .WithMetadataReferenceResolver(input.Options.MetadataReferenceResolver)
                .WithAssemblyIdentityComparer(input.Options.AssemblyIdentityComparer)
                .WithXmlReferenceResolver(new CheckedDocuments(Arguments.BaseDirectory, FileSystem as WorktreeFiles))
                .WithStrongNameProvider(input.Options.StrongNameProvider)
                .WithSourceReferenceResolver(input.Options.SourceReferenceResolver)
                .WithSyntaxTreeOptionsProvider(provider));
        }
        return CSharpCompilation.Create(
            Arguments.CompilationName,
            parsed,
            references,
            Arguments.CompilationOptions
                .WithMetadataReferenceResolver(directiveResolver)
                .WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default)
                .WithXmlReferenceResolver(
                    _check ? new CheckedDocuments(Arguments.BaseDirectory, files: null) : new LoggingXmlFileResolver(Arguments.BaseDirectory, touchedFilesLogger))
                .WithStrongNameProvider(Arguments.GetStrongNameProvider(
                    _check ? new KeyFiles(_tempDirectory, Keys) : new LoggingStrongNameFileSystem(touchedFilesLogger, _tempDirectory)))
                .WithSourceReferenceResolver(new LoggingSourceFileResolver([], Arguments.BaseDirectory, Arguments.PathMap, touchedFilesLogger))
                .WithSyntaxTreeOptionsProvider(provider));
    }

    /// <summary>Одинаковые анализаторы и генераторы остаются теми же объектами: так генераторы узнают свои прошлые результаты.</summary>
    protected override void ResolveAnalyzersFromArguments(
        List<DiagnosticInfo> diagnostics, CommonMessageProvider messageProvider, CompilationOptions compilationOptions, bool skipAnalyzers,
        out ImmutableArray<DiagnosticAnalyzer> analyzers, out ImmutableArray<ISourceGenerator> generators)
    {
        analyzers = [];
        generators = [];
        if (Saved is not null)
            return;
        if (!HasRootAnalyzers || Tools!.HasLoadFailures)
        {
            // Корень запоминает и те сообщения, которые отключил NoWarn: у другого worktree настройки другие.
            var failures = new List<DiagnosticInfo>();
            base.ResolveAnalyzersFromArguments(
                failures, messageProvider, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary), skipAnalyzers, out analyzers, out generators);
            _hasLoadFailures = failures.Count > 0;
            foreach (var failure in failures)
            {
                var restored = _loader.Restore(failure, messageProvider, path => FileSystem is WorktreeFiles files ? files.ToRoot(path) : path);
                if (restored.Severity == DiagnosticSeverity.Error)
                    diagnostics.Add(restored);
                else if (messageProvider.FilterDiagnosticInfo(restored, compilationOptions) is { } visible)
                    diagnostics.Add(visible);
            }
        }
        if (HasRootAnalyzers)
            (analyzers, generators) = (Tools!.Analyzers, Tools.Generators);
    }

    /// <summary>Берутся у корня один раз: другая проверка могла бы дополнить его посередине этой.</summary>
    private RootTools? Tools => _tools ??= Base?.Tools;

    private RootTools? _tools;

    private bool HasRootAnalyzers => Base is not null && Base.Inputs.Analyzers == Inputs!.Analyzers && Tools is not null;

    protected override ImmutableArray<AdditionalTextFile> ResolveAdditionalFilesFromArguments(
        List<DiagnosticInfo> diagnostics, CommonMessageProvider messageProvider, TouchedFileLogger? touchedFilesLogger)
    {
        var texts = base.ResolveAdditionalFilesFromArguments(diagnostics, messageProvider, touchedFilesLogger);
        if (Tools is not { Texts.IsEmpty: false } tools)
            return texts;
        var known = tools.Texts.ToDictionary(text => text.Path, StringComparer.Ordinal);
        return texts.SelectAsArray(text => IsUnchanged(text.Path) ? known.GetValueOrDefault(text.Path, text) : text);
    }

    /// <summary>
    /// Точка, в которой csc смотрит в собственный кэш результатов. Все входы уже прочитаны, а связывание не начато.
    /// Проверка выполняется здесь и завершает компиляцию.
    /// </summary>
    protected override int? CheckCache(
        Compilation compilation, ImmutableArray<DiagnosticAnalyzer> analyzers, ImmutableArray<ISourceGenerator> generators,
        ImmutableArray<AdditionalText> additionalTexts, CancellationToken cancellationToken, out object? cacheState)
    {
        cacheState = null;
        if (Analyzes)
        {
            HasNothingToAnalyze = analyzers.All(analyzer => analyzer is DiagnosticSuppressor);
            if (HasNothingToAnalyze)
                return Succeeded;
            // Анализаторам, которых правка не касается, хватит сохранённого ответа. Если его нет или что-то не сошлось, csc идёт дальше сам.
            return Analysis is { } analysis ? Reanalyze(analysis, (CSharpCompilation)compilation, analyzers, generators, additionalTexts, cancellationToken) : null;
        }
        if (!_check)
            Trace?.Mark("read");
        if (!_check)
        {
            if (Relocate is null)
                return null;
            var generated = Generate((CSharpCompilation)compilation, generators, additionalTexts, cancellationToken);
            Trace?.Mark("generate");
            var isMoved = Relocate(generated, Arguments.SourceFiles.Length);
            Trace?.Mark("move");
            return isMoved ? Succeeded : null;
        }

        Trace?.Mark("read");
        if (Saved is not null)
        {
            if (_isPlain && Inputs is not null)
            {
                var saved = Saved((CSharpCompilation)compilation, Arguments.ParseOptions) with { IncludedNames = Inputs.IncludedNames };
                Checked = new Root(_worktree, Inputs, saved, (CSharpCompilation)compilation, new((string?)null));
            }
            return Succeeded;
        }
        using var background = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            return CheckProject((CSharpCompilation)compilation, analyzers, generators, additionalTexts, background.Token, cancellationToken) ? Succeeded : Failed;
        }
        finally
        {
            StopSuppressors(background);
        }
    }

    /// <summary>Та же компиляция с файлами генераторов. Их сообщения уже есть в готовом результате.</summary>
    private CSharpCompilation Generate(
        CSharpCompilation input, ImmutableArray<ISourceGenerator> generators, ImmutableArray<AdditionalText> additionalTexts, CancellationToken cancellationToken)
    {
        if (generators.IsEmpty)
            return input;
        var bag = DiagnosticBag.GetInstance();
        AnalyzerConfigSet? configs = null;
        if (!Arguments.AnalyzerConfigPaths.IsEmpty)
            TryGetAnalyzerConfigSet(Arguments.AnalyzerConfigPaths, bag, out configs);
        var options = GetCompilerAnalyzerConfigOptionsProvider(configs, additionalTexts, bag, input, _sourceOptions);
        bag.Free();
        RunGenerators(input, generators, options, additionalTexts, out var final, out _, cancellationToken);
        return final;
    }

    protected override void OnCompilationSucceeded(
        Compilation compilation, ImmutableArray<DiagnosticAnalyzer> analyzers, ImmutableArray<ISourceGenerator> generators,
        ImmutableArray<AdditionalText> additionalTexts, object? cacheState, CancellationToken cancellationToken)
    {
        var (final, sources) = ((CSharpCompilation)compilation, Arguments.SourceFiles.Length);
        Compiled?.Invoke(final, sources);
        CompiledWithGenerators?.Invoke(final, sources, (isChosen, move) => GenerateElsewhere(final, sources, [.. generators.Where(isChosen)], additionalTexts, move, cancellationToken));
    }

    /// <summary>Сохранённый ответ анализаторов. Задан, если его можно искать и обновлять.</summary>
    public AnalysisCache.Entry? Analysis { get; init; }

    /// <summary>Ответ собран из сохранённого и повторённого, а csc не понадобился. Сообщений самого компилятора в нём нет.</summary>
    public string? AnalyzerOutput { get; private set; }

    /// <summary>Файлы генераторов, созданные проверкой этих же исходников, с путями этого worktree.</summary>
    public GeneratedFiles? Generated { get; init; }

    /// <summary>Сообщения генераторов этой проверки.</summary>
    public ImmutableArray<Diagnostic> GeneratorReports { get; private set; } = [];

    /// <summary>Генераторы уже отработали. Повторный запуск стоит секунды, а некоторые к тому же каждый раз меняют порядок в файле.</summary>
    protected override Compilation? TakeGenerated(Compilation compilation, DiagnosticBag diagnostics)
    {
        if (!Analyzes || Generated is null)
            return null;
        diagnostics.AddRange(Generated.Reports);
        return AddGenerated((CSharpCompilation)compilation, Generated);
    }

    private CSharpCompilation AddGenerated(CSharpCompilation input, GeneratedFiles generated) =>
        generated.Trees.IsEmpty ? input : input.AddSyntaxTrees(generated.Trees.Select(tree => RootTrees.Exact(tree, Arguments.ParseOptions)));

    /// <summary>Сборка прошла без анализаторов: их ответ есть в сохранённом, и после записи файлов его осталось обновить.</summary>
    public GeneratedFiles? Deferred { get; private set; }

    /// <summary>Подавители остаются: их решение нужно предупреждениям компилятора.</summary>
    protected override ImmutableArray<DiagnosticAnalyzer> SelectAnalyzers(Compilation compilation, ImmutableArray<DiagnosticAnalyzer> analyzers)
    {
        if (Analyzes || Analysis is not { IsKnown: true } analysis || !_isPlain || !Covers(analysis.Find([.. compilation.SyntaxTrees], Arguments.SourceFiles.Length, CancellationToken.None), analyzers))
            return analyzers;
        Deferred = new GeneratedFiles([.. compilation.SyntaxTrees.Skip(Arguments.SourceFiles.Length)], []);
        return analyzers.WhereAsArray(analyzer => analyzer is DiagnosticSuppressor);
    }

    private static bool Covers([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] SavedAnalysis? saved, ImmutableArray<DiagnosticAnalyzer> analyzers) =>
        saved is not null && saved.Analyzers.Select(known => known.Name).SequenceEqual(analyzers.Select(analyzer => analyzer.GetType().FullName!));

    private AnalyzerWatch? _watch;
    private ImmutableArray<DiagnosticAnalyzer> _watched;

    protected override AnalyzerObserver? CreateAnalyzerObserver(Compilation compilation, ImmutableArray<DiagnosticAnalyzer> analyzers)
    {
        if (Analysis is null || !_isPlain || Deferred is not null)
            return null;
        _watched = analyzers;
        return _watch = new AnalyzerWatch(AnalysisCache.Number(compilation.SyntaxTrees));
    }

    /// <summary>Сохраняет ответ полного прохода, чтобы следующая правка повторила только своё.</summary>
    private void SaveAnalysis(CancellationToken cancellationToken)
    {
        if (_watch is not { Driver: { } driver } watch)
            return;
        if (StageTrace.IsOn)
            TraceKinds(driver, cancellationToken);
        var trees = driver.Analyzed.SyntaxTrees.ToImmutableArray();
        if (SavedAnalysis.Take(watch, AnalysisCache.Number(trees), _watched, HasApiSurface(), cancellationToken) is { } saved)
            Analysis!.Store(saved, trees, Arguments.SourceFiles.Length, (CSharpCompilation)driver.Analyzed, cancellationToken);
        watch.Dispose();
        Trace?.Mark("analysis saved");
    }

    /// <summary>Настройка api_surface расширяет круг членов, о которых сообщают правила CA. Непрочитанный файл считается таким, где она есть.</summary>
    private bool HasApiSurface()
    {
        try
        {
            return Arguments.AnalyzerConfigPaths.Any(path => File.ReadAllText(path).Contains("api_surface", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private int? Reanalyze(
        AnalysisCache.Entry analysis, CSharpCompilation input, ImmutableArray<DiagnosticAnalyzer> analyzers, ImmutableArray<ISourceGenerator> generators,
        ImmutableArray<AdditionalText> additionalTexts, CancellationToken cancellationToken)
    {
        if (!_isPlain || !analysis.IsKnown)
            return null;
        var final = Generated is null ? Generate(input, generators, additionalTexts, cancellationToken) : AddGenerated(input, Generated);
        Trace?.Mark("analysis generate");
        var trees = final.SyntaxTrees;
        // Ошибки разбора останавливают csc до анализаторов.
        if (trees.Any(tree => RootTrees.Green(tree).ContainsDiagnostics && tree.GetDiagnostics(cancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error)))
            return null;
        var saved = analysis.Find(trees, Arguments.SourceFiles.Length, cancellationToken);
        if (!Covers(saved, analyzers) || saved.Arrange(final) is not { } arranged)
            return null;
        (final, trees) = (arranged, arranged.SyntaxTrees);
        string[] texts = [.. trees.AsParallel().AsOrdered().Select(SavedAnalysis.HashOf)];
        var numbers = AnalysisCache.Number(trees);
        var changed = trees.Where((_, index) => texts[index] != saved.Texts[index]).ToList();
        Trace?.Mark("analysis find");
        var options = OptionsFor(input, final, additionalTexts);
        if (changed.Count > 0)
        {
            var (whole, partial, closed) = saved.Plan(changed.Select(tree => numbers[tree]).ToHashSet(), index => Reviewed.StaysQuiet(analyzers[index], changed));
            var redone = PartialAnalysis.WithParts(final, changed);
            using var watch = new AnalyzerWatch(numbers, analyzer => analyzers.IndexOf(analyzer) is var index && saved.Analyzers[index].Scope == Scope.Symbols);
            Trace?.Redone(whole.Select(index => saved.Analyzers[index].Name), redone.Count);
            if (!PartialAnalysis.Run(final, options, watch, whole.SelectAsArray(index => analyzers[index]), partial.SelectAsArray(index => analyzers[index]),
                closed.SelectAsArray(index => analyzers[index]), redone, Trace, cancellationToken))
                return null;
            var updated = saved.Update(watch, numbers, analyzers, texts, final, redone.Select(tree => numbers[tree]).ToHashSet(), whole.ToHashSet().Contains);
            if (updated is null || !analysis.Store(updated, trees, Arguments.SourceFiles.Length, final, cancellationToken))
                return null;
            saved = updated;
            Trace?.Mark("analysis saved");
        }

        var found = saved.Restore(trees);
        if (Suppress(found) is not { } visible)
            return null;
        var output = new StringWriter(CultureInfo.InvariantCulture);
        var failed = ReportDiagnostics(visible, output, errorLoggerOpt: null, compilation: null);
        AnalyzerOutput = output.ToString();
        Compiled?.Invoke(final, Arguments.SourceFiles.Length);
        return failed ? Failed : Succeeded;

        // Подавитель смотрит на код сам, поэтому работает каждый раз. null, если он мог бы связать сообщения анализаторов с сообщениями компилятора.
        ImmutableArray<Diagnostic>? Suppress(ImmutableArray<Diagnostic> diagnostics)
        {
            var ids = diagnostics.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
            var suppressors = analyzers.WhereAsArray(a => a is DiagnosticSuppressor suppressor && suppressor.SupportedSuppressions.Any(s => ids.Contains(s.SuppressedDiagnosticId)));
            if (suppressors.IsEmpty)
                return diagnostics;
            if (suppressors.Cast<DiagnosticSuppressor>().Any(suppressor => suppressor.SupportedSuppressions.Any(s => s.SuppressedDiagnosticId.StartsWith("CS", StringComparison.Ordinal))))
                return null;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var hasFailed = false;
            var driver = AnalyzerDriver.CreateAndAttachToCompilation(
                final.Clone(), suppressors, options, new AnalyzerManager(suppressors), _ => hasFailed = true, reportAnalyzer: false,
                SeverityFilter.Hidden | SeverityFilter.Info, trackSuppressedDiagnosticIds: false, out var attached, stop.Token);
            try
            {
                var bag = DiagnosticBag.GetInstance();
                bag.AddRange(diagnostics);
                driver.ApplyProgrammaticSuppressions(bag, attached, cancellationToken);
                var result = bag.ToReadOnlyAndFree();
                return hasFailed ? null : result;
            }
            finally
            {
                stop.Cancel();
                Task.WhenAny(driver.WhenCompletedTask).Wait(CancellationToken.None);
            }
        }
    }

    /// <summary>Настройки, которые csc передал бы анализаторам.</summary>
    private AnalyzerOptions OptionsFor(CSharpCompilation input, CSharpCompilation final, ImmutableArray<AdditionalText> additionalTexts)
    {
        var bag = DiagnosticBag.GetInstance();
        AnalyzerConfigSet? configs = null;
        if (!Arguments.AnalyzerConfigPaths.IsEmpty)
            TryGetAnalyzerConfigSet(Arguments.AnalyzerConfigPaths, bag, out configs);
        var options = GetCompilerAnalyzerConfigOptionsProvider(configs, additionalTexts, bag, input, _sourceOptions);
        bag.Free();
        var generated = final.SyntaxTrees.Skip(input.SyntaxTrees.Length).ToImmutableArray();
        if (configs is not null)
            options = UpdateAnalyzerConfigOptionsProvider(options, generated, [.. generated.Select(tree => configs.GetOptionsForSourcePath(tree.FilePath))]);
        return CreateAnalyzerOptions(additionalTexts, options);
    }

    /// <summary>Какие действия регистрирует каждый анализатор: от этого зависит, что можно не повторять.</summary>
    private void TraceKinds(AnalyzerDriver driver, CancellationToken cancellationToken)
    {
        var scope = AnalysisScope.CreateForBatchCompile(driver.Analyzed, [], _watched);
        foreach (var analyzer in _watched.Where(driver.Running.Contains))
            Trace?.Kinds(analyzer.GetType().FullName!, driver.GetAnalyzerActionCountsAsync(analyzer, driver.Analyzed.Options, scope, cancellationToken).GetAwaiter().GetResult());
    }

    private SyntaxTree[] GenerateElsewhere(
        CSharpCompilation final, int sources, ImmutableArray<ISourceGenerator> generators, ImmutableArray<AdditionalText> additionalTexts, Func<string, string> move, CancellationToken cancellationToken)
    {
        var bag = DiagnosticBag.GetInstance();
        AnalyzerConfigSet? configs = null;
        if (!Arguments.AnalyzerConfigPaths.IsEmpty)
            TryGetAnalyzerConfigSet(Arguments.AnalyzerConfigPaths, bag, out configs);
        var known = final.SyntaxTrees.Take(sources).ToArray();
        var original = final.RemoveSyntaxTrees(final.SyntaxTrees.Skip(sources));
        var options = GetCompilerAnalyzerConfigOptionsProvider(configs, additionalTexts, bag, original, _sourceOptions);
        bag.Free();
        var moved = known.Select(tree => tree.WithFilePath(move(tree.FilePath))).ToArray();
        var texts = additionalTexts.SelectAsArray(text => (AdditionalText)new MovedAdditionalText(move(text.Path), text));
        var trees = moved.Zip(known).ToDictionary(pair => pair.First, pair => pair.Second);
        var input = original.WithOptions(original.Options.WithSyntaxTreeOptionsProvider(null)).RemoveAllSyntaxTrees().AddSyntaxTrees(moved);
        var driver = CreateGeneratorDriver(move(Arguments.OutputDirectory), Arguments.ParseOptions, generators, new MovedOptions(options, trees, move), texts, Arguments.ChecksumAlgorithm);
        driver.RunGeneratorsAndUpdateCompilation(input, out var output, out _, cancellationToken);
        return [.. output.SyntaxTrees.Skip(sources)];
    }

    private sealed class MovedAdditionalText(string path, AdditionalText text) : AdditionalText
    {
        public AdditionalText Original => text;

        public override string Path => path;

        public override Microsoft.CodeAnalysis.Text.SourceText? GetText(CancellationToken cancellationToken = default) => text.GetText(cancellationToken);
    }

    private sealed class MovedOptions(AnalyzerConfigOptionsProvider inner, Dictionary<SyntaxTree, SyntaxTree> trees, Func<string, string> move) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions => new Values(inner.GlobalOptions, move);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Values(inner.GetOptions(trees.GetValueOrDefault(tree, tree)), move);

        public override AnalyzerConfigOptions GetOptions(AdditionalText text) => new Values(inner.GetOptions(text is MovedAdditionalText moved ? moved.Original : text), move);

        private sealed class Values(AnalyzerConfigOptions inner, Func<string, string> move) : AnalyzerConfigOptions
        {
            public override IEnumerable<string> Keys => inner.Keys;

            public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value)
            {
                var isFound = inner.TryGetValue(key, out value);
                value = value is null ? null : move(value);
                return isFound;
            }
        }
    }

    /// <summary>
    /// Вместе с подавителями Roslyn запускает фоновый обход всей компиляции. csc завершается и обрывает его, а воркер живёт дальше:
    /// без остановки обход занимал бы ядра и читал бы метаданные, которые проверка уже освободила.
    /// </summary>
    private void StopSuppressors(CancellationTokenSource background)
    {
        if (_suppression is null)
            return;
        background.Cancel();
        Task.WhenAny(_suppression.WhenCompletedTask).Wait();
        _suppression = null;
    }

    /// <summary>Стадии <c>CommonCompiler.CompileAndEmit</c> до генерации IL. Правила остановки описаны в <see cref="ProjectCheck.Report"/>.</summary>
    private bool CheckProject(
        CSharpCompilation input, ImmutableArray<DiagnosticAnalyzer> analyzers, ImmutableArray<ISourceGenerator> generators,
        ImmutableArray<AdditionalText> additionalTexts, CancellationToken background, CancellationToken cancellationToken)
    {
        AnalyzerConfigSet? configs = null;
        if (!Arguments.AnalyzerConfigPaths.IsEmpty)
        {
            // Файлы уже разобраны один раз в RunCore, и сообщения о них уже в _console.
            var repeated = DiagnosticBag.GetInstance();
            TryGetAnalyzerConfigSet(Arguments.AnalyzerConfigPaths, repeated, out configs);
            repeated.Free();
        }
        var parse = Arguments.ParseOptions;
        var bag = DiagnosticBag.GetInstance();
        var options = GetCompilerAnalyzerConfigOptionsProvider(configs, additionalTexts, bag, input, _sourceOptions);
        var early = bag.ToReadOnly();
        var parsed = ProjectCheck.Collect(input, CompilationStage.Parse, cancellationToken);
        input.FilterAndAppendDiagnostics(bag, parsed, exclude: null, cancellationToken);
        var isStopped = HasUnsuppressableErrors(bag);
        bag.Free();

        GeneratorDriver? driver = null;
        ImmutableArray<Diagnostic> outside = [];
        ImmutableArray<SyntaxTree> generated = [];
        var final = input;
        if (!isStopped && !generators.IsEmpty)
        {
            driver = RunGenerators(input, generators, options, additionalTexts, out final, out outside, cancellationToken);
            generated = [.. final.SyntaxTrees.Skip(input.SyntaxTrees.Length)];
            Trace?.Generators(driver);
            GeneratorReports = outside;
        }

        Trace?.Mark("generate");
        ProjectCheck result;
        if (isStopped)
        {
            result = new ProjectCheck(input, RawDiagnostics.Empty with { Parsed = parsed }, Repeated: 0, SameReference: false);
            Refusal = Base is null ? "parse errors" : null;
        }
        else if (Suspects is not null)
        {
            result = RootCheck.Repeat(final, Suspects, SuspectsDeclarations, cancellationToken);
        }
        else if (Base is null)
        {
            var root = RootCheck.Run(final, isRoot: _isPlain && Inputs is not null, Declared, cancellationToken);
            Refusal ??= root.Unfit is "" ? null : root.Unfit;
            result = root with { IncludedNames = Inputs?.IncludedNames ?? [] };
        }
        else if (generated.Any(tree => tree.GetDiagnostics(cancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error)))
        {
            Refusal = "parse errors in generated file";
            return false;
        }
        else
        {
            var next = RootTrees.Derive(
                Base.Check.Compilation, _shared.AddRange(generated.Select(Shared)), final.ExternalReferences, final.Options);
            var reused = Base.Check.TryReuse(next, parse, Declared, out var refusal, cancellationToken);
            Refusal = refusal;
            if (reused is null)
                return false;
            Refusal = null;
            result = reused;
        }
        Repeated = result.Repeated;
        Final = result.Compilation;
        Trace?.Mark("bodies");

        var suppressors = analyzers.WhereAsArray(a => a is DiagnosticSuppressor);
        var suppressable = suppressors.Cast<DiagnosticSuppressor>().SelectMany(s => s.SupportedSuppressions)
            .Select(s => s.SuppressedDiagnosticId).ToHashSet(StringComparer.Ordinal);
        var suppressed = result.Compilation;
        var diagnostics = result.Report(early, generated.Select(tree => tree.FilePath).ToHashSet(StringComparer.Ordinal), outside, Suppress, cancellationToken);
        // csc печатает сообщения о настройках, ссылках и загрузке анализаторов ещё до проверки.
        var output = new StringWriter(CultureInfo.InvariantCulture);
        output.Write(_console);
        var failed = ReportDiagnostics(diagnostics, output, errorLoggerOpt: null, compilation: null);
        foreach (var text in additionalTexts.OfType<AdditionalTextFile>())
            failed |= ReportDiagnostics(text.Diagnostics, output, errorLoggerOpt: null, compilation: null);
        _checkOutput = output.ToString();
        Errors = diagnostics.WhereAsArray(d => d is { Severity: DiagnosticSeverity.Error, IsSuppressed: false });
        HasDeclarationErrors = ProjectCheck.HasErrors(result.Raw.Declared);
        StopsAnalyzers = isStopped || HasDeclarationErrors;

        Trace?.Mark("rest");
        // Сборка нужна и тогда, когда ошибки только в телах методов: зависимые проекты всё равно можно проверить.
        TakeReference(result, cancellationToken);
        Trace?.Mark("reference");
        if (result is RootCheck { Unfit: "" } fit && _isPlain && Inputs is not null)
        {
            Checked = new Root(_worktree, Inputs, fit, driver is null ? fit.Compilation : input.Clone(), new((string?)null)) { Tools = NewTools() };
        }
        else if (Base is { Tools: null } && Base.Inputs.Analyzers == Inputs!.Analyzers)
        {
            // Дополнительные файлы здесь этого worktree, а корню годятся только те, что у него такие же.
            var own = NewTools();
            Base.Tools = own with { Texts = own.Texts.WhereAsArray(text => IsUnchanged(text.Path)) };
        }
        return !failed;

        RootTools NewTools() => new(driver, analyzers, generators, _hasLoadFailures, generators.IsEmpty ? [] : ReadTexts(additionalTexts));

        // Зависимым проектам тела не нужны: они начинаются, пока эти тела проверяются.
        void Declared(ProjectCheck check)
        {
            Trace?.Mark("declare");
            if (Publish is null)
                return;
            TakeReference(check, cancellationToken);
            Trace?.Mark("reference");
            if (SameReference || ReferenceImage is not null)
                Publish(ReferenceImage);
            Trace?.Mark("wait");
        }

        SyntaxTree Shared(SyntaxTree tree) =>
            Base!.Trees.TryGetValue(tree.FilePath, out var old) && (old == tree || old.GetText(cancellationToken).ContentEquals(tree.GetText(cancellationToken)))
                ? RootTrees.Take(old, parse, cancellationToken) : tree;

        // Подавители отключают предупреждения компилятора. Без них warnings as errors дали бы ложную ошибку.
        void Suppress(DiagnosticBag bag)
        {
            if (suppressors.IsEmpty || !HasSuppressableWarningsOrErrors(bag) || !bag.AsEnumerable().Any(d => suppressable.Contains(d.Id)))
                return;
            if (Base is not null && !Base.Inputs.Parse.Equals(parse))
            {
                // Подавитель увидел бы у общих деревьев параметры разбора корня.
                Refusal = "suppressors and different preprocessor symbols";
                return;
            }
            if (_suppression is null)
            {
                if (configs is not null)
                    options = UpdateAnalyzerConfigOptionsProvider(options, generated, [.. generated.Select(tree => configs.GetOptionsForSourcePath(tree.FilePath))]);
                // Подавители обходят символы сами, поэтому получают обычную компиляцию без символов корня.
                _suppression = AnalyzerDriver.CreateAndAttachToCompilation(
                    result.Compilation.Clone(), suppressors, CreateAnalyzerOptions(additionalTexts, options), new AnalyzerManager(suppressors),
                    static _ => { }, reportAnalyzer: false, SeverityFilter.Hidden | SeverityFilter.Info,
                    trackSuppressedDiagnosticIds: false, out var attached, background);
                suppressed = (CSharpCompilation)attached;
            }
            _suppression.ApplyProgrammaticSuppressions(bag, suppressed, cancellationToken);
        }
    }

    /// <summary>Сборка, взятая до проверки тел, остаётся, если проверка не изменила мнения о том, та же ли она, что у корня.</summary>
    private void TakeReference(ProjectCheck check, CancellationToken cancellationToken)
    {
        if (!WantReference || !check.CanEmitReference(cancellationToken))
        {
            (_hasReference, SameReference, ReferenceImage) = (false, false, null);
            return;
        }
        if (IsReferenceLate)
        {
            SameReference = check.SameReference;
            LateReference = SameReference ? null : () => Emit(check, default);
            return;
        }
        var same = check.SameReference && Base?.Reference.Value is not null;
        if (_hasReference && same == SameReference)
            return;
        (_hasReference, SameReference) = (true, same);
        ReferenceImage = same ? null : Emit(check, cancellationToken);
    }

    private ReferenceImages? Emit(ProjectCheck check, CancellationToken cancellationToken) =>
        check.EmitReference(cancellationToken) is { } image ? new(image, PortableReference.Emit(check.Compilation, SourceRoot, cancellationToken)) : null;

    private GeneratorDriver RunGenerators(
        CSharpCompilation input, ImmutableArray<ISourceGenerator> generators, AnalyzerConfigOptionsProvider options, ImmutableArray<AdditionalText> additionalTexts,
        out CSharpCompilation final, out ImmutableArray<Diagnostic> diagnostics, CancellationToken cancellationToken)
    {
        if (!HasRootAnalyzers)
            return Run(Create(), out final, out diagnostics);
        lock (Base!.GeneratorGate)
        {
            // Прошлые результаты генератор сравнивает со входами сам, поэтому смена параметров ему не страшна.
            // О генераторе, упавшем при запуске, Roslyn сообщает один раз, поэтому такой запускается заново.
            if (Tools!.Driver is { } known && known.GetRunResult().Results.All(result => result.Exception is null))
            {
                known = known.WithUpdatedAnalyzerConfigOptions(options).ReplaceAdditionalTexts(additionalTexts).WithUpdatedParseOptions(Arguments.ParseOptions);
                return Run(known, out final, out diagnostics);
            }
            // Корень отдал их при нехватке памяти. Следующим правкам пригодятся и результаты этого worktree.
            return Tools.Driver = Run(Create(), out final, out diagnostics);
        }

        GeneratorDriver Create()
        {
            var directory = string.IsNullOrWhiteSpace(Arguments.GeneratedFilesOutputDirectory)
                ? Arguments.OutputDirectory
                : Arguments.GeneratedFilesOutputDirectory;
            return CreateGeneratorDriver(directory, Arguments.ParseOptions, generators, options, additionalTexts, Arguments.ChecksumAlgorithm);
        }

        GeneratorDriver Run(GeneratorDriver driver, out CSharpCompilation final, out ImmutableArray<Diagnostic> diagnostics)
        {
            using var models = new ModelsAhead(Cores, Ahead, cancellationToken);
            var watched = input.WithSemanticModelProvider(models);
            driver = driver.RunGeneratorsAndUpdateCompilation(watched, out var output, out diagnostics, cancellationToken);
            // Без новых файлов дальше пошла бы та же компиляция, а работа впрок могла спросить у неё лишнее.
            final = output == watched && models.HasWorked ? input : (CSharpCompilation)output;
            return driver;
        }
    }

    /// <summary>
    /// Дополнительные файлы для следующих проверок. Они читаются при первом обращении, а папки к тому времени может не быть.
    /// Файл, который не прочитался, не запоминается: ошибку о нём сообщает тот, кому он понадобился.
    /// </summary>
    private static ImmutableArray<AdditionalTextFile> ReadTexts(ImmutableArray<AdditionalText> texts) =>
        [.. texts.OfType<AdditionalTextFile>().Where(text => text.GetText() is not null && text.Diagnostics.Count == 0)];

    /// <summary>
    /// Настройки .editorconfig по пути файла. Одно и то же дерево переходит между проверками, а с другими параметрами разбора
    /// становится другим объектом, путь же у файла один.
    /// </summary>
    private sealed class PathOptionsProvider(SyntaxTreeOptionsProvider inner, SyntaxTree[] trees) : SyntaxTreeOptionsProvider
    {
        private readonly Dictionary<string, SyntaxTree> _trees = trees.ToDictionary(tree => tree.FilePath, StringComparer.Ordinal);

        private SyntaxTree Known(SyntaxTree tree) => _trees.GetValueOrDefault(tree.FilePath, tree);

        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken) => inner.IsGenerated(Known(tree), cancellationToken);

        public override bool TryGetDiagnosticValue(SyntaxTree tree, string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity) =>
            inner.TryGetDiagnosticValue(Known(tree), diagnosticId, cancellationToken, out severity);

        public override bool TryGetGlobalDiagnosticValue(string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity) =>
            inner.TryGetGlobalDiagnosticValue(diagnosticId, cancellationToken, out severity);
    }
}
