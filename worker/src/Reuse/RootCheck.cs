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
    CSharpCompilation Compilation, RawDiagnostics Raw, Lazy<ImmutableDictionary<SyntaxTree, FileTrace>> LazyTraces, Lazy<FileTrace> LazyDeclarations)
    : ProjectCheck(Compilation, Raw, Compilation.SyntaxTrees.Length, SameReference: false)
{
    private ImmutableDictionary<SyntaxTree, ImmutableArray<SourceNamedTypeSymbol>>? _types;
    private string? _unfit;
    private ImmutableArray<SyntaxTree> _unshared;
    private HashSet<SyntaxTree>? _including;

    /// <summary>Имена из файлов, которые включает документация: cref в них ссылается на символы проекта.</summary>
    public ImmutableHashSet<string> IncludedNames { get; init; } = [];

    /// <summary>Файлы с элементом <c>include</c>. Их диагностики зависят и от <see cref="IncludedNames"/>.</summary>
    internal HashSet<SyntaxTree> Including =>
        _including ??= IncludedNames.IsEmpty ? [] : [.. Compilation.SyntaxTrees.Where(Names.HasInclude)];

    private static readonly Lazy<ImmutableDictionary<SyntaxTree, FileTrace>> s_noTraces = new(ImmutableDictionary<SyntaxTree, FileTrace>.Empty);
    private static readonly Lazy<FileTrace> s_noTrace = new(new FileTrace());

    /// <summary>Записи по файлам. Собираются при первом обращении: самой проверке они не нужны.</summary>
    public ImmutableDictionary<SyntaxTree, FileTrace> Traces => LazyTraces.Value;

    public FileTrace Declarations => LazyDeclarations.Value;

    /// <summary>Какие служебные атрибуты понадобились объявлениям.</summary>
    private (int Needed, bool Nullable) _attributes;

    /// <param name="isRoot">false, если по этой проверке никто не будет проверять другие: записи зависимостей тогда не нужны.</param>
    /// <param name="declared">Вызывается, когда объявления проверены и в них нет ошибок, до проверки тел.</param>
    /// <param name="generated">Деревья генераторов. Их ошибки разбора, как и у csc, не отменяют проверку тел.</param>
    public static RootCheck Run(
        CSharpCompilation compilation, bool isRoot = true, Action<ProjectCheck>? declared = null, CancellationToken cancellationToken = default,
        ImmutableArray<SyntaxTree> generated = default)
    {
        var trace = isRoot ? new CheckTrace() : null;
        compilation.CheckTrace = trace;
        var parsed = Collect(compilation, CompilationStage.Parse, cancellationToken);
        var found = Collect(compilation, CompilationStage.Declare, cancellationToken);
        var isBroken = HasErrors(parsed);
        var isWritten = isBroken && HasErrors(parsed.WhereAsArray(d => generated.IsDefault || d.Location.SourceTree is not { } tree || !generated.Contains(tree)));
        if (isWritten || HasErrors(found))
        {
            // Дальше csc не идёт, а понижение тел рассчитывает на верные объявления. Корнем такая проверка не станет.
            compilation.CheckTrace = null;
            return new RootCheck(compilation, RawDiagnostics.Empty with { Parsed = parsed, Declared = found }, s_noTraces, s_noTrace);
        }
        var attributes = (Hidden.NeededAttributes(compilation), Hidden.UsesNullable(compilation));
        // Проект с ошибкой разбора сборки для зависимых не даст.
        if (!isBroken)
            declared?.Invoke(new RootCheck(compilation, RawDiagnostics.Empty with { Parsed = parsed, Declared = found }, s_noTraces, s_noTrace) { _attributes = attributes });
        var bodies = NewBag();
        Bind(compilation, filter: null, bodies, cancellationToken);
        // Дальше хватает имён, а запись держит символы. Обращения из документации к телам не относятся.
        compilation.CheckTrace = null;
        var raw = new RawDiagnostics(parsed, found, Free(bodies), default, default);
        if (trace is null)
            return new RootCheck(compilation, raw, s_noTraces, s_noTrace) { _attributes = attributes };
        // using, нужный только ссылке cref, лишним не считается, поэтому порядок важен.
        var documentation = CollectDocumentation(compilation, cancellationToken);
        raw = raw with { Documentation = documentation, Imports = CollectImports(compilation, cancellationToken) };
        return new RootCheck(compilation, raw, new(() => FileTrace.ByFile(trace)), new(() =>
        {
            var declarations = new FileTrace();
            declarations.Add(trace.Declarations);
            return declarations;
        })) { _attributes = attributes };
    }

    /// <summary>Корень из записи на диске. Символы его компиляции ещё не построены и появятся по мере обращения.</summary>
    public static RootCheck Restore(
        CSharpCompilation compilation, RawDiagnostics raw, ImmutableDictionary<SyntaxTree, FileTrace> traces, FileTrace declarations, ImmutableArray<SyntaxTree> unshared) =>
        new(compilation, raw, new(traces), new(declarations)) { _unshared = unshared };

    /// <summary>
    /// Повторяет только то, в чём нашлись ошибки: объявления целиком или тела типов из названных файлов.
    /// Остальное не проверено, поэтому сказать по ответу можно одно: настоящие ли эти ошибки.
    /// </summary>
    public static ProjectCheck Repeat(CSharpCompilation compilation, IReadOnlySet<string> files, bool isDeclared, CancellationToken cancellationToken)
    {
        var raw = RawDiagnostics.Empty with { Parsed = Collect(compilation, CompilationStage.Parse, cancellationToken) };
        if (HasErrors(raw.Parsed))
            return new ProjectCheck(compilation, raw, Repeated: 0, SameReference: false);
        if (isDeclared)
            return new ProjectCheck(compilation, raw with { Declared = Collect(compilation, CompilationStage.Declare, cancellationToken) }, Repeated: 0, SameReference: false);
        var bodies = NewBag();
        Bind(compilation, symbol => symbol is not NamedTypeSymbol type || type.ContainingType is not null || Surface.Files(type).Any(tree => files.Contains(tree.FilePath)),
            bodies, cancellationToken);
        return new ProjectCheck(compilation, raw with { Bodies = Free(bodies) }, files.Count, SameReference: false);
    }

    /// <summary>
    /// Ссылочная сборка той же компиляции: объявлять проект второй раз не нужно. Тела могли попросить служебные атрибуты для себя,
    /// и сборка не должна от них зависеть, поэтому берётся то, что было нужно объявлениям.
    /// </summary>
    public override byte[]? EmitReference(CancellationToken cancellationToken = default)
    {
        var trace = Compilation.CheckTrace;
        Compilation.CheckTrace = null;
        (Hidden.NeededAttributes(Compilation), Hidden.UsesNullable(Compilation)) = _attributes;
        try
        {
            var image = EmitReference(Compilation, cancellationToken);
            // Проверенная компиляция уже связала тела, и на сборке это сказаться не должно.
            if (Sfah.Worker.CompilerHost.VerifiesIncremental && !(image ?? []).AsSpan().SequenceEqual(EmitReference(Compilation.Clone(), cancellationToken)))
                throw new InvalidOperationException($"ссылочная сборка {Compilation.AssemblyName} разошлась с выпущенной отдельно");
            return image;
        }
        finally
        {
            Compilation.CheckTrace = trace;
        }
    }

    /// <summary>
    /// Почему корень не годится в основу, или пустая строка. Обёртки опираются на законченные символы.
    /// </summary>
    public string Unfit => _unfit ??= FindUnfit() ?? "";

    private string? FindUnfit()
    {
        if (HasErrors(Raw.Parsed) || HasErrors(Raw.Declared))
            return "в корне ошибки в объявлениях";
        return Compilation.IsSubmission || Compilation.Options.OutputKind.IsNetModule() || Compilation.Assembly.Modules.Length > 1
            || Compilation.SourceModule.ReferencedAssemblySymbols.Any(assembly => assembly.IsLinked)
            ? "сценарий, модуль или /link" : null;
    }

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
        if (TryReuse(next, parse, declared: null, out var refusal, cancellationToken) is { } result)
            return result;
        // Дерево с чужими параметрами разбора годится, только пока его не связывают.
        var whole = Run(RootTrees.Derive(next, [.. next.SyntaxTrees.Select(tree => RootTrees.Exact(tree, parse))], next.ExternalReferences, next.Options).Clone(),
            isRoot: false, declared: null, cancellationToken);
        return new ProjectCheck(whole.Compilation, whole.Raw, whole.Repeated, SameReference: false) { Refusal = refusal };
    }

    /// <param name="parse">Параметры разбора worktree. У общих деревьев они могут отличаться тем, что файлу безразлично.</param>
    /// <param name="declared">Вызывается до проверки тел. Ответ может ещё смениться: тогда вызов повторится или проверка не удастся.</param>
    /// <param name="refusal">Почему проект придётся проверить целиком.</param>
    public ProjectCheck? TryReuse(
        CSharpCompilation next, CSharpParseOptions parse, Action<ProjectCheck>? declared, out string? refusal, CancellationToken cancellationToken = default)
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
        var overlaid = new Overlaid(this, next, parse, impact, declared, cancellationToken);
        var result = overlaid.Run();
        refusal = overlaid.Refusal;
        return result;
    }

    internal bool SameReferences(CSharpCompilation next) => RootTrees.SameReferences(next.ExternalReferences, Compilation.ExternalReferences);

    /// <summary>
    /// Файлы, которые всегда объявляются заново: обязательное свойство с ключевым словом field анализ nullable в конструкторе
    /// наследника узнаёт только по классу исходного символа. Перехватчик привязан к месту в тексте другого файла, а вызов узнаёт о нём
    /// только от своей компиляции, поэтому обе стороны проверяются вместе.
    /// </summary>
    internal ImmutableArray<SyntaxTree> Unshared
    {
        get
        {
            if (_unshared.IsDefault)
                _unshared = [.. Types.SelectMany(pair => pair.Value).Distinct().Where(HasRequiredField).SelectMany(Surface.Files), .. Compilation.InterceptionTrees()];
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
