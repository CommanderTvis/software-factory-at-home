using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Symbols;

namespace Sfah.Reuse;

/// <summary>
/// Полностью проверенная корневая компиляция. По ней проверяются worktree: каждый описан как корень плюс отличия, и всегда
/// относительно корня, а не другого worktree. О worktree корень ничего не знает, сам worktree корень держит.
/// </summary>
internal sealed record RootCheck(
    CSharpCompilation Compilation, RawDiagnostics Raw, ImmutableDictionary<SyntaxTree, FileTrace> Traces, FileTrace Declarations)
    : ProjectCheck(Compilation, Raw, Compilation.SyntaxTrees.Length, SameReference: false)
{
    private ImmutableDictionary<SyntaxTree, ImmutableArray<SourceNamedTypeSymbol>>? _types;
    private bool? _canBeBase;
    private ImmutableArray<SyntaxTree> _unshared;

    /// <summary>Для worktree, проверенного целиком: почему он не взял работу у корня.</summary>
    public string? Refusal { get; init; }

    public static RootCheck Run(CSharpCompilation compilation, CancellationToken cancellationToken = default)
    {
        var trace = new CheckTrace();
        compilation.CheckTrace = trace;
        var parsed = Collect(compilation, CompilationStage.Parse, cancellationToken);
        var declared = Collect(compilation, CompilationStage.Declare, cancellationToken);
        var bodies = NewBag();
        Bind(compilation, filter: null, bodies, cancellationToken);
        var imports = CollectImports(compilation, cancellationToken);
        var documentation = NewBag();
        DocumentationCommentCompiler.WriteDocumentationCommentXml(compilation, null, null, documentation, cancellationToken);
        var declarations = new FileTrace();
        declarations.Add(trace.Declarations);
        // Дальше хватает имён, а запись держит символы.
        compilation.CheckTrace = null;
        return new RootCheck(
            compilation, new RawDiagnostics(parsed, declared, Free(bodies), imports, Free(documentation)), FileTrace.ByFile(trace), declarations);
    }

    /// <summary>Обёртки опираются на законченные символы, поэтому корень с ошибками в объявлениях основой не служит.</summary>
    public bool CanBeBase => _canBeBase ??=
        !Compilation.IsSubmission && !Compilation.Options.OutputKind.IsNetModule() && Compilation.Assembly.Modules.Length == 1
        && !Compilation.SourceModule.ReferencedAssemblySymbols.Any(assembly => assembly.IsLinked)
        && !Raw.Parsed.Concat(Raw.Declared).Any(d => d.Severity == DiagnosticSeverity.Error)
        && !Compilation.SyntaxTrees.Any(tree => tree.GetText().ToString().Contains("InterceptsLocation", StringComparison.Ordinal));

    /// <summary>
    /// Проверяет worktree. От корня берётся всё, что отличия не затронули. Если влияние отличий не определить, проект проверяется
    /// целиком, но общие деревья и метаданные остаются общими.
    /// </summary>
    /// <param name="files">Файлы worktree в порядке компиляции, с путями корня.</param>
    public ProjectCheck Check(
        IReadOnlyList<(string Path, Microsoft.CodeAnalysis.Text.SourceText Text)> files, CSharpParseOptions parse, CSharpCompilationOptions options,
        ImmutableArray<MetadataReference> references, CancellationToken cancellationToken = default)
    {
        var trees = RootTrees.Take(Compilation, files, parse, cancellationToken);
        return Check(RootTrees.Derive(Compilation, trees, references, options), cancellationToken);
    }

    /// <param name="next">Компиляция worktree: нетронутые файлы представлены деревьями корня.</param>
    public ProjectCheck Check(CSharpCompilation next, CancellationToken cancellationToken = default) =>
        TryReuse(next, out var refusal, cancellationToken) ?? Run(next.Clone(), cancellationToken) with { Refusal = refusal };

    /// <param name="refusal">Почему проект придётся проверить целиком.</param>
    public ProjectCheck? TryReuse(CSharpCompilation next, out string? refusal, CancellationToken cancellationToken = default)
    {
        refusal = "корень с ошибками в объявлениях";
        if (!CanBeBase)
            return null;
        refusal = "другие настройки компиляции";
        var impact = OptionsImpact.Compare(Compilation, next);
        if (impact == Impact.Everything)
            return null;
        if (impact <= Impact.Reference && next.SyntaxTrees.AsSpan().SequenceEqual(Compilation.SyntaxTrees.AsSpan()) && SameReferences(next))
            return new ProjectCheck(next, Raw, Repeated: 0, SameReference: impact == Impact.Report);
        var overlaid = new Overlaid(this, next, impact, cancellationToken);
        var result = overlaid.Run();
        refusal = overlaid.Refusal;
        return result;
    }

    internal bool SameReferences(CSharpCompilation next) => RootTrees.SameReferences(next.ExternalReferences, Compilation.ExternalReferences);

    /// <summary>
    /// Файлы, которые всегда объявляются заново: обязательное свойство с ключевым словом field анализ nullable в конструкторе
    /// наследника узнаёт только по классу исходного символа.
    /// </summary>
    internal ImmutableArray<SyntaxTree> Unshared
    {
        get
        {
            if (_unshared.IsDefault)
                _unshared = [.. Types.SelectMany(pair => pair.Value).Distinct().Where(HasRequiredField).SelectMany(Surface.Files).Distinct()];
            return _unshared;
        }
    }

    private static bool HasRequiredField(NamedTypeSymbol type) =>
        type.GetMembersUnordered().Any(m => m is SourcePropertySymbolBase { IsRequired: true, UsesFieldKeyword: true }) || type.GetTypeMembers().Any(HasRequiredField);

    /// <summary>Типы верхнего уровня по файлам, где объявлена хотя бы одна их часть.</summary>
    internal ImmutableDictionary<SyntaxTree, ImmutableArray<SourceNamedTypeSymbol>> Types => _types ??=
        Surface.TopLevel(Compilation).OfType<SourceNamedTypeSymbol>()
            .SelectMany(type => Surface.Files(type).Select(tree => (tree, type))).GroupBy(pair => pair.tree, pair => pair.type)
            .ToImmutableDictionary(group => group.Key, group => group.ToImmutableArray());
}
