using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Syntax;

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
    private string? _unfit;
    private ImmutableArray<SyntaxTree> _unshared;

    /// <param name="isRoot">false, если по этой проверке никто не будет проверять другие: записи зависимостей тогда не нужны.</param>
    public static RootCheck Run(CSharpCompilation compilation, bool isRoot = true, CancellationToken cancellationToken = default)
    {
        var trace = isRoot ? new CheckTrace() : null;
        compilation.CheckTrace = trace;
        var parsed = Collect(compilation, CompilationStage.Parse, cancellationToken);
        var declared = Collect(compilation, CompilationStage.Declare, cancellationToken);
        if (HasErrors(parsed) || HasErrors(declared))
        {
            // Дальше csc не идёт, а понижение тел рассчитывает на верные объявления. Корнем такая проверка не станет.
            compilation.CheckTrace = null;
            return new RootCheck(
                compilation, RawDiagnostics.Empty with { Parsed = parsed, Declared = declared }, ImmutableDictionary<SyntaxTree, FileTrace>.Empty, new FileTrace());
        }
        var bodies = NewBag();
        Bind(compilation, filter: null, bodies, cancellationToken);
        // Дальше хватает имён, а запись держит символы. Обращения из документации к телам не относятся.
        compilation.CheckTrace = null;
        var raw = new RawDiagnostics(parsed, declared, Free(bodies), default, default);
        var declarations = new FileTrace();
        if (trace is null)
            return new RootCheck(compilation, raw, ImmutableDictionary<SyntaxTree, FileTrace>.Empty, declarations);
        declarations.Add(trace.Declarations);
        // using, нужный только ссылке cref, лишним не считается, поэтому порядок важен.
        var documentation = CollectDocumentation(compilation, cancellationToken);
        raw = raw with { Documentation = documentation, Imports = CollectImports(compilation, cancellationToken) };
        return new RootCheck(compilation, raw, FileTrace.ByFile(trace), declarations);
    }

    /// <summary>
    /// Почему корень не годится в основу, или пустая строка. Обёртки опираются на законченные символы, а перехватчики привязаны к позициям
    /// в тексте других файлов.
    /// </summary>
    public string Unfit => _unfit ??= FindUnfit() ?? "";

    private string? FindUnfit()
    {
        if (HasErrors(Raw.Parsed) || HasErrors(Raw.Declared))
            return "в корне ошибки в объявлениях";
        if (Compilation.SyntaxTrees.Any(HasInterceptors))
            return "в корне есть перехватчики";
        return Compilation.IsSubmission || Compilation.Options.OutputKind.IsNetModule() || Compilation.Assembly.Modules.Length > 1
            || Compilation.SourceModule.ReferencedAssemblySymbols.Any(assembly => assembly.IsLinked)
            ? "сценарий, модуль или /link" : null;
    }

    /// <summary>Имя атрибута может стоять и в псевдониме, поэтому смотрим ещё и using.</summary>
    internal static bool HasInterceptors(SyntaxTree tree) =>
        Names.Mentions(tree, s_interceptors) && tree.GetRoot().DescendantNodes()
            .Any(node => node is AttributeSyntax or UsingDirectiveSyntax && Names.Mentions(((CSharpSyntaxNode)node).Green, s_interceptors));

    private static readonly HashSet<string> s_interceptors = ["InterceptsLocation", "InterceptsLocationAttribute"];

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
        return Check(RootTrees.Derive(Compilation, trees, references, options), parse, cancellationToken);
    }

    /// <param name="next">Компиляция worktree: нетронутые файлы представлены деревьями корня.</param>
    public ProjectCheck Check(CSharpCompilation next, CSharpParseOptions parse, CancellationToken cancellationToken = default)
    {
        if (TryReuse(next, parse, out var refusal, cancellationToken) is { } result)
            return result;
        // Дерево с чужими параметрами разбора годится, только пока его не связывают.
        var whole = Run(RootTrees.Derive(next, [.. next.SyntaxTrees.Select(tree => RootTrees.Exact(tree, parse))], next.ExternalReferences, next.Options).Clone(),
            isRoot: false, cancellationToken);
        return new ProjectCheck(whole.Compilation, whole.Raw, whole.Repeated, SameReference: false) { Refusal = refusal };
    }

    /// <param name="parse">Параметры разбора worktree. У общих деревьев они могут отличаться тем, что файлу безразлично.</param>
    /// <param name="refusal">Почему проект придётся проверить целиком.</param>
    public ProjectCheck? TryReuse(CSharpCompilation next, CSharpParseOptions parse, out string? refusal, CancellationToken cancellationToken = default)
    {
        refusal = Unfit;
        if (refusal != "")
            return null;
        refusal = "другие настройки компиляции";
        var impact = OptionsImpact.Compare(Compilation, next);
        if (impact == Impact.Everything)
            return null;
        if (impact <= Impact.Reference && next.SyntaxTrees.AsSpan().SequenceEqual(Compilation.SyntaxTrees.AsSpan()) && SameReferences(next))
            return new ProjectCheck(next, Raw, Repeated: 0, SameReference: impact == Impact.Report);
        var overlaid = new Overlaid(this, next, parse, impact, cancellationToken);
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
