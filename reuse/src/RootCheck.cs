using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Emit;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.Emit;
using BindingDiagnosticBag = Microsoft.CodeAnalysis.CSharp.BindingDiagnosticBag;
using Symbol = Microsoft.CodeAnalysis.CSharp.Symbol;

namespace Sfah.Reuse;

/// <summary>Что прочитали тела типов, объявленных в одном файле.</summary>
internal sealed class FileTrace
{
    public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

    /// <summary>Типы, у которых прочитан весь список членов.</summary>
    public HashSet<string> Enumerated { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, (bool Read, bool Written)> Fields { get; } = new(StringComparer.Ordinal);

    public void AddFields(IEnumerable<KeyValuePair<string, (bool Read, bool Written)>> fields)
    {
        foreach (var (key, access) in fields)
        {
            var known = Fields.GetValueOrDefault(key);
            Fields[key] = (known.Read || access.Read, known.Written || access.Written);
        }
    }

    public void Add(CheckTrace.TypeTrace trace)
    {
        Names.UnionWith(trace.Names);
        Enumerated.UnionWith(trace.Enumerated.Select(Key));
        AddFields(trace.Fields.Select(pair => KeyValuePair.Create(Key(pair.Key), pair.Value)));
    }

    /// <summary>Имя, одинаковое для одного символа во всех компиляциях проекта.</summary>
    public static string Key(Symbol symbol)
    {
        var type = symbol as NamedTypeSymbol ?? symbol.ContainingType;
        while (type?.ContainingType is { } outer)
            type = outer;
        return symbol.OriginalDefinition.GetDocumentationCommentId() + "|" + type?.AssociatedFileIdentifier?.DisplayFilePath;
    }

    public static ImmutableDictionary<SyntaxTree, FileTrace> ByFile(CheckTrace trace)
    {
        var files = ImmutableDictionary.CreateBuilder<SyntaxTree, FileTrace>();
        foreach (var type in trace.Types)
        {
            if (type.Tree is null)
                continue;
            if (!files.TryGetValue(type.Tree, out var file))
                files[type.Tree] = file = new FileTrace();
            file.Add(type);
        }
        return files.ToImmutable();
    }
}

/// <summary>
/// Полная проверка корневой компиляции. Диагностики хранятся до фильтрации, поэтому NoWarn, серьёзности, warnings as errors
/// и .editorconfig применяются к готовому списку. Ссылок на worktree здесь нет.
/// </summary>
internal sealed record RootCheck(
    CSharpCompilation Compilation, ImmutableArray<Diagnostic> Parsed, ImmutableArray<Diagnostic> Declared, ImmutableArray<Diagnostic> Bodies,
    ImmutableArray<Diagnostic> Documentation, ImmutableDictionary<SyntaxTree, FileTrace> Traces, FileTrace Declarations)
{
    public static RootCheck Run(CSharpCompilation compilation, CancellationToken cancellationToken = default)
    {
        var trace = new CheckTrace();
        compilation.CheckTrace = trace;
        var parsed = Collect(compilation, CompilationStage.Parse, cancellationToken);
        var declared = Collect(compilation, CompilationStage.Declare, cancellationToken);
        var bodies = Bind(compilation, filter: null, cancellationToken);
        var documentation = BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);
        DocumentationCommentCompiler.WriteDocumentationCommentXml(compilation, null, null, documentation, cancellationToken);
        var declarations = new FileTrace();
        declarations.Add(trace.Declarations);
        // Запись нужна только здесь: она держит символы, а дальше хватает имён.
        compilation.CheckTrace = null;
        return new RootCheck(compilation, parsed, declared, bodies, Free(documentation), FileTrace.ByFile(trace), declarations);
    }

    /// <summary>Ошибка в объявлениях скрывает ошибки в телах, а наложение опирается на законченные символы.</summary>
    public bool CanBeBase =>
        Compilation.PreviousSubmission is null && !Compilation.Options.OutputKind.IsNetModule()
        && Compilation.Assembly.Modules.Length == 1
        && !Compilation.SourceModule.ReferencedAssemblySymbols.Any(assembly => assembly.IsLinked)
        && !Parsed.Concat(Declared).Any(d => d.Severity == DiagnosticSeverity.Error);

    internal static ImmutableArray<Diagnostic> Collect(CSharpCompilation compilation, CompilationStage stage, CancellationToken cancellationToken)
    {
        var bag = BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);
        compilation.GetDiagnosticsWithoutSeverityFiltering(stage, includeEarlierStages: false, bag, symbolFilter: null, cancellationToken);
        return Free(bag);
    }

    internal static ImmutableArray<Diagnostic> Bind(CSharpCompilation compilation, Predicate<Symbol>? filter, CancellationToken cancellationToken)
    {
        var bodies = BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);
        var module = (PEModuleBuilder?)compilation.CreateModuleBuilder(
            EmitOptions.Default, debugEntryPoint: null, sourceLinkStream: null, embeddedTexts: null, manifestResources: null,
            testData: null, bodies.DiagnosticBag!, cancellationToken);
        if (module is not null)
        {
            MethodCompiler.CompileMethodBodies(
                compilation, module, emittingPdb: false, hasDeclarationErrors: false, emitMethodBodies: false, bodies, filterOpt: filter, cancellationToken);
            module.CompilationFinished();
        }
        return Free(bodies);
    }

    internal static ImmutableArray<Diagnostic> Free(BindingDiagnosticBag bag)
    {
        var result = bag.DiagnosticBag!.ToReadOnly();
        bag.Free();
        return result;
    }

    /// <summary>
    /// То, что сообщил бы csc: фильтр по настройкам компиляции и правила остановки. Ошибки разбора скрывают ошибки объявлений,
    /// ошибки объявлений — ошибки в телах, любая ошибка — предупреждения документации.
    /// </summary>
    public static ImmutableArray<Diagnostic> Report(
        CSharpCompilation compilation, ImmutableArray<Diagnostic> parsed, ImmutableArray<Diagnostic> declared, ImmutableArray<Diagnostic> bodies,
        ImmutableArray<Diagnostic> documentation, CancellationToken cancellationToken = default)
    {
        var bag = DiagnosticBag.GetInstance();
        foreach (var stage in (ReadOnlySpan<ImmutableArray<Diagnostic>>)[parsed, declared, bodies, documentation])
        {
            if (stage != documentation || !bag.AsEnumerableWithoutResolution().Any(d => d.Severity == DiagnosticSeverity.Error && !d.IsSuppressed))
                compilation.FilterAndAppendDiagnostics(bag, stage, exclude: null, cancellationToken);
            if (stage != bodies && bag.AsEnumerableWithoutResolution().Any(d => d.IsUnsuppressableError()))
                break;
        }
        return bag.ToReadOnlyAndFree();
    }

    public ImmutableArray<Diagnostic> Report(CancellationToken cancellationToken = default) =>
        Report(Compilation, Parsed, Declared, Bodies, Documentation, cancellationToken);

    /// <summary>
    /// Та же проверка с другими настройками вывода: заново ничего не связывается. Настройки подходят, если <see cref="OptionsImpact"/>
    /// отнёс разницу к <see cref="Impact.Report"/>.
    /// </summary>
    public ImmutableArray<Diagnostic> ReportWith(CSharpCompilationOptions options, CancellationToken cancellationToken = default) =>
        Report(Compilation.WithOptions(options), Parsed, Declared, Bodies, Documentation, cancellationToken);
}
