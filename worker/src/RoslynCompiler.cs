using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Emit;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using BindingDiagnosticBag = Microsoft.CodeAnalysis.CSharp.BindingDiagnosticBag;

namespace Sfah.Worker;

/// <summary>
/// Тот же csc, запущенный внутри воркера. Меняется только происхождение входов: деревья и метаданные берутся
/// из общего кэша. Проверки, ловеринг и генерация кода остаются в Roslyn.
/// </summary>
internal sealed class RoslynCompiler : CSharpCompiler
{
    private readonly TreeCache? trees;
    private readonly Func<string, MetadataReferenceProperties, PortableExecutableReference>? metadata;
    private readonly bool check, wantReference;
    private readonly string? _tempDirectory;
    private readonly string _root;
    private ImmutableArray<AnalyzerConfigOptionsResult> _sourceOptions;
    private AnalyzerDriver? _suppression;

    public RoslynCompiler(
        string[] args, BuildPaths paths, string? libDirectory, IAnalyzerAssemblyLoader loader,
        TreeCache? trees, Func<string, MetadataReferenceProperties, PortableExecutableReference>? metadata, bool check, bool wantReference, string root)
        : base(CSharpCommandLineParser.Default, responseFile: null, args, paths, libDirectory, loader)
    {
        this.trees = trees;
        this.metadata = metadata;
        this.check = check;
        this.wantReference = wantReference;
        _root = root;
        _tempDirectory = paths.TempDirectory;
        // Имя file-типа содержит хеш пути к файлу. Без подмены корня метаданные одного и того же проекта различались бы
        // между worktree, и правка в нём перекомпилировала бы всех зависимых. На пути в диагностиках PathMap не влияет.
        if (check && root.Length > 0)
            Arguments.PathMap = CommandLineParser.SortPathMap(Arguments.PathMap.Add(new(root.TrimEnd('/', '\\') + Path.DirectorySeparatorChar, "/_sfah/")));
    }

    /// <summary>Вывод проверки без генерации кода. Не задан, если компиляция завершилась раньше неё.</summary>
    public string? CheckOutput { get; private set; }

    /// <summary>Сборка без тел методов, на которую смогут сослаться зависимые проекты.</summary>
    public byte[]? ReferenceImage { get; private set; }

    /// <summary>Проверенный проект для следующих правок. Не задан при ошибках в объявлениях и при проверке без общего кэша.</summary>
    public CheckedProject? Checked { get; private set; }

    public SourceText? ReadText(string path) =>
        TryReadFileContent(new CommandLineSourceFile(path, isScript: false), new List<DiagnosticInfo>(), out _);

    /// <summary>
    /// То же, что <c>CommonCompiler.ReportDiagnostics</c>, но без памяти о прошлых вызовах: тот не печатает повторно диагностику,
    /// о которой уже сообщал, и вторая проверка той же ошибки оказалась бы зелёной.
    /// </summary>
    public (bool Failed, string Output) Format(ImmutableArray<Diagnostic> diagnostics)
    {
        var output = new StringWriter();
        var reported = new HashSet<Diagnostic>();
        var failed = false;
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Hidden || diagnostic.IsSuppressed || !reported.Add(diagnostic))
                continue;
            failed |= diagnostic.Severity == DiagnosticSeverity.Error;
            output.WriteLine(DiagnosticFormatter.Format(diagnostic, Culture));
        }
        return (failed, output.ToString());
    }

    public override Func<string, MetadataReferenceProperties, PortableExecutableReference> GetMetadataProvider() =>
        metadata ?? base.GetMetadataProvider();

    public override Compilation? CreateCompilation(
        TextWriter consoleOutput, TouchedFileLogger? touchedFilesLogger, ErrorLogger? errorLogger,
        ImmutableArray<AnalyzerConfigOptionsResult> analyzerConfigOptions, AnalyzerConfigOptionsResult globalConfigOptions)
    {
        _sourceOptions = analyzerConfigOptions;
        // Особые случаи (скрипты, повторы файлов, файлы, которые не читаются, app.config) отдаются стоковому пути целиком.
        return trees is not null && TryParseSources(trees) is { } parsed
            ? CreateFromTrees(parsed, consoleOutput, touchedFilesLogger, errorLogger, analyzerConfigOptions, globalConfigOptions)
            : base.CreateCompilation(consoleOutput, touchedFilesLogger, errorLogger, analyzerConfigOptions, globalConfigOptions);
    }

    private SyntaxTree[]? TryParseSources(TreeCache cache)
    {
        var files = Arguments.SourceFiles;
        if (Arguments.AppConfigPath is not null || files.Any(f => f.IsScript || f.IsInputRedirected))
            return null;

        var parsed = new SyntaxTree?[files.Length];
        var normalized = new string?[files.Length];
        Parallel.For(0, files.Length, (i, state) =>
        {
            var text = TryReadFileContent(files[i], new List<DiagnosticInfo>(), out normalized[i]);
            if (text is null)
            {
                state.Stop();
                return;
            }
            parsed[i] = cache.Get(text, Arguments.ParseOptions, files[i].Path);
        });
        if (parsed.Contains(null) || normalized.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
            return null;
        return parsed!;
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

        return CSharpCompilation.Create(
            Arguments.CompilationName,
            parsed,
            references,
            Arguments.CompilationOptions
                .WithMetadataReferenceResolver(directiveResolver)
                .WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default)
                .WithXmlReferenceResolver(new LoggingXmlFileResolver(Arguments.BaseDirectory, touchedFilesLogger))
                .WithStrongNameProvider(Arguments.GetStrongNameProvider(new LoggingStrongNameFileSystem(touchedFilesLogger, _tempDirectory)))
                .WithSourceReferenceResolver(new LoggingSourceFileResolver([], Arguments.BaseDirectory, Arguments.PathMap, touchedFilesLogger))
                .WithSyntaxTreeOptionsProvider(new CompilerSyntaxTreeOptionsProvider(parsed, analyzerConfigOptions, globalConfigOptions)));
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
        if (!check)
            return null;

        var output = new StringWriter();
        var diagnostics = DiagnosticBag.GetInstance();
        using (var background = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            try
            {
                CheckFrontend(ref compilation, analyzers, generators, additionalTexts, diagnostics, background.Token, cancellationToken);
            }
            finally
            {
                StopSuppressors(background);
            }
        }
        var failed = ReportDiagnostics(diagnostics.ToReadOnlyAndFree(), output, errorLoggerOpt: null, compilation);
        foreach (var text in additionalTexts.OfType<AdditionalTextFile>())
            failed |= ReportDiagnostics(text.Diagnostics, output, errorLoggerOpt: null, compilation);
        CheckOutput = output.ToString();
        if (wantReference)
            ReferenceImage = EmitReference(compilation, cancellationToken);
        return failed ? Failed : Succeeded;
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

    /// <summary>Сборка нужна и тогда, когда ошибки только в телах методов: зависимые проекты всё равно можно проверить.</summary>
    internal static byte[]? EmitReference(Compilation compilation, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(
            stream, options: new EmitOptions(metadataOnly: true, includePrivateMembers: false), cancellationToken: cancellationToken);
        return emitted.Success ? stream.ToArray() : null;
    }

    /// <summary>
    /// Стадии <c>CommonCompiler.CompileAndEmit</c> до генерации IL, с теми же правилами остановки:
    /// ошибки разбора скрывают ошибки объявлений, ошибки объявлений скрывают ошибки в телах методов.
    /// </summary>
    private void CheckFrontend(
        ref Compilation compilation, ImmutableArray<DiagnosticAnalyzer> analyzers, ImmutableArray<ISourceGenerator> generators,
        ImmutableArray<AdditionalText> additionalTexts, DiagnosticBag diagnostics, CancellationToken background, CancellationToken cancellationToken)
    {
        var suppressors = analyzers.WhereAsArray(a => a is DiagnosticSuppressor);

        compilation.GetDiagnostics(CompilationStage.Parse, includeEarlierStages: false, diagnostics, cancellationToken);

        AnalyzerConfigSet? configs = null;
        if (!Arguments.AnalyzerConfigPaths.IsEmpty)
        {
            // Файлы уже разобраны один раз в RunCore, и об ошибках в них там уже сообщено.
            var repeated = DiagnosticBag.GetInstance();
            TryGetAnalyzerConfigSet(Arguments.AnalyzerConfigPaths, repeated, out configs);
            repeated.Free();
        }
        var input = (CSharpCompilation)compilation;
        GeneratorDriver? driver = null;
        ImmutableArray<Diagnostic> generatorDiagnostics = [];
        var options = GetCompilerAnalyzerConfigOptionsProvider(configs, additionalTexts, diagnostics, compilation, _sourceOptions);
        var parsed = diagnostics.ToReadOnly();

        if (HasUnsuppressableErrors(diagnostics))
        {
            Suppress(ref compilation);
            return;
        }

        var generatorOptions = options;
        if (!generators.IsEmpty)
        {
            var directory = string.IsNullOrWhiteSpace(Arguments.GeneratedFilesOutputDirectory)
                ? Arguments.OutputDirectory
                : Arguments.GeneratedFilesOutputDirectory;
            driver = CreateGeneratorDriver(directory, Arguments.ParseOptions, generators, options, additionalTexts, Arguments.ChecksumAlgorithm)
                .RunGeneratorsAndUpdateCompilation(compilation, out compilation, out generatorDiagnostics, cancellationToken);
            diagnostics.AddRange(generatorDiagnostics);
            if (configs is not null)
            {
                var generated = compilation.SyntaxTrees.Skip(Arguments.SourceFiles.Length).ToList();
                options = UpdateAnalyzerConfigOptionsProvider(
                    options, generated, [.. generated.Select(tree => configs.GetOptionsForSourcePath(tree.FilePath))]);
            }
        }

        if (!suppressors.IsEmpty)
            AttachSuppressors(ref compilation);

        // Запись нужна только следующим правкам, а они опираются на проверку с общим кэшем.
        var trace = trees is null ? null : new CheckTrace();
        ((CSharpCompilation)compilation).CheckTrace = trace;
        compilation.GetDiagnostics(CompilationStage.Declare, includeEarlierStages: false, diagnostics, cancellationToken);
        if (HasUnsuppressableErrors(diagnostics))
        {
            Suppress(ref compilation);
            return;
        }

        var source = (CSharpCompilation)compilation;
        var declared = diagnostics.ToReadOnly();
        var bodies = BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);
        // Ловеринг нужен и без генерации кода. Часть ошибок находит только он, а часть предупреждений, наоборот, снимает:
        // после разворачивания async-методов csc повторяет анализ присваиваний и не сообщает CS0414 там, где сообщил бы фронтенд.
        var module = (PEModuleBuilder?)source.CreateModuleBuilder(
            EmitOptions.Default, debugEntryPoint: null, sourceLinkStream: null, embeddedTexts: null, manifestResources: null,
            testData: null, bodies.DiagnosticBag!, cancellationToken);
        if (module is not null)
        {
            MethodCompiler.CompileMethodBodies(
                source, module, emittingPdb: false, hasDeclarationErrors: false, emitMethodBodies: false,
                bodies, filterOpt: null, cancellationToken);
            module.CompilationFinished();
        }
        source.FilterAndAppendDiagnostics(diagnostics, bodies.DiagnosticBag!, cancellationToken);
        bodies.Free();
        // Документация и ссылочная сборка в запись не попадают: иначе в неё вошли бы обращения, которых нет в телах методов.
        source.CheckTrace = null;
        Suppress(ref compilation);

        // Как и в csc, документация и лишние using проверяются только у кода без ошибок.
        // Для следующих правок их предупреждения считаются и тогда, когда сообщать о них рано.
        var clean = !HasUnsuppressedErrors(diagnostics);
        if (!clean && trees is null)
            return;
        source = (CSharpCompilation)compilation;
        var rest = BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);
        DocumentationCommentCompiler.WriteDocumentationCommentXml(source, null, null, rest, cancellationToken);
        var documentation = DiagnosticBag.GetInstance();
        source.FilterAndAppendDiagnostics(documentation, rest.DiagnosticBag!, cancellationToken);
        rest.Free();

        if (trace is not null)
        {
            var early = declared.ToHashSet<object>(ReferenceEqualityComparer.Instance);
            var known = parsed.Concat(generatorDiagnostics).ToHashSet<object>(ReferenceEqualityComparer.Instance);
            var declarations = new BodyTrace();
            declarations.Add(trace.Declarations);
            var suppressable = suppressors.Cast<DiagnosticSuppressor>().SelectMany(s => s.SupportedSuppressions).Select(s => s.SuppressedDiagnosticId);
            Checked = new CheckedProject(
                this, _root, Arguments.SourceFiles.Length, input, source, driver, generatorOptions, suppressable.ToImmutableHashSet(StringComparer.Ordinal),
                parsed, generatorDiagnostics, declared.WhereAsArray(d => !known.Contains(d)),
                diagnostics.ToReadOnly().WhereAsArray(d => !early.Contains(d)), documentation.ToReadOnly(),
                BodyTrace.ByFile(trace), declarations);
        }
        if (clean)
        {
            diagnostics.AddRange(documentation);
            source.ReportUnusedImports(diagnostics, cancellationToken);
            Suppress(ref compilation);
        }
        documentation.Free();

        void AttachSuppressors(ref Compilation target) =>
            _suppression = AnalyzerDriver.CreateAndAttachToCompilation(
                target, suppressors, CreateAnalyzerOptions(additionalTexts, options), new AnalyzerManager(suppressors),
                static _ => { }, reportAnalyzer: false, SeverityFilter.Hidden | SeverityFilter.Info,
                trackSuppressedDiagnosticIds: false, out target, background);

        // Подавители отключают предупреждения компилятора. Без них warnings as errors дали бы ложную ошибку.
        void Suppress(ref Compilation target)
        {
            if (suppressors.IsEmpty || !HasSuppressableWarningsOrErrors(diagnostics))
                return;
            if (_suppression is null)
                AttachSuppressors(ref target);
            _suppression!.ApplyProgrammaticSuppressions(diagnostics, target, cancellationToken);
        }
    }
}
