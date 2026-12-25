using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Emit;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using BindingDiagnosticBag = Microsoft.CodeAnalysis.CSharp.BindingDiagnosticBag;

namespace Sfah.Worker;

/// <summary>Что прочитали тела методов, объявленных в одном файле. Записывает патченый Roslyn.</summary>
internal sealed class BodyTrace
{
    public HashSet<string> Names { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Enumerated { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, (bool Read, bool Written)> Fields { get; } = new(StringComparer.Ordinal);

    public void Add(CheckTrace.TypeTrace trace)
    {
        Names.UnionWith(trace.Names);
        Enumerated.UnionWith(trace.Enumerated.Select(Key));
        Add(trace.Fields.Select(pair => (Key(pair.Key), pair.Value)));
    }

    public void Add(IEnumerable<(string Key, (bool Read, bool Written) Access)> fields)
    {
        foreach (var (key, access) in fields)
        {
            Fields.TryGetValue(key, out var known);
            Fields[key] = (known.Read || access.Read, known.Written || access.Written);
        }
    }

    /// <summary>Имя, одинаковое для одного и того же символа в разных компиляциях проекта.</summary>
    public static string Key(Symbol symbol)
    {
        var type = symbol as NamedTypeSymbol ?? symbol.ContainingType;
        while (type?.ContainingType is { } outer)
            type = outer;
        return symbol.GetDocumentationCommentId() + "|" + type?.AssociatedFileIdentifier?.DisplayFilePath;
    }

    public static Dictionary<SyntaxTree, BodyTrace> ByFile(CheckTrace trace)
    {
        var result = new Dictionary<SyntaxTree, BodyTrace>();
        foreach (var type in trace.Types)
        {
            if (type.Tree is null)
                continue;
            if (!result.TryGetValue(type.Tree, out var file))
                result[type.Tree] = file = new BodyTrace();
            file.Add(type);
        }
        return result;
    }
}

/// <summary>Проверенный проект без ошибок в объявлениях, который остаётся в памяти. Любой worktree описывается как он плюс изменённые файлы.</summary>
/// <param name="Input">Компиляция до генераторов.</param>
/// <param name="Final">Компиляция вместе с кодом генераторов.</param>
/// <param name="Bodies">Диагностики из тел методов.</param>
/// <param name="Documentation">Предупреждения документации. Сообщаются, только если ошибок нет.</param>
/// <param name="Traces">Зависимости тел по файлам.</param>
/// <param name="Declarations">Обращения к полям из объявлений.</param>
internal sealed record CheckedProject(
    RoslynCompiler Compiler, string Root, int SourceCount, CSharpCompilation Input, CSharpCompilation Final,
    GeneratorDriver? Driver, AnalyzerConfigOptionsProvider Options, bool HasSuppressors,
    ImmutableArray<Diagnostic> Parsed, ImmutableArray<Diagnostic> Generated, ImmutableArray<Diagnostic> Declared,
    ImmutableArray<Diagnostic> Bodies, ImmutableArray<Diagnostic> Documentation,
    IReadOnlyDictionary<SyntaxTree, BodyTrace> Traces, BodyTrace Declarations)
{
    /// <summary>Ссылочная сборка. От тел методов она не зависит.</summary>
    public string? Reference { get; set; }

    public long Weight { get; } = Final.SyntaxTrees.Sum(tree => (long)tree.Length);
}

/// <summary>
/// Проверяет правку относительно уже проверенного проекта. Заново связываются тела в изменённых файлах и в тех, которые искали
/// изменившиеся имена. От базы берутся диагностики остальных файлов. Если среди них есть ошибки, то база попала сюда только
/// после того, как их подтвердила полная проверка без кэша. Если влияние правки не определить, возвращается null.
/// </summary>
internal sealed class IncrementalChecks(TreeCache trees, Func<byte[], string> store)
{
    private const long Capacity = 40_000_000;
    private const int BasesPerProject = 4;

    // Предупреждения о точке входа сообщает только полная компиляция.
    private static readonly HashSet<string> WholeProgram = ["CS0028", "CS0402", "CS7022", "CS8892"];

    private readonly Lock _guard = new();
    private readonly LinkedList<(string Key, CheckedProject Project)> _bases = new();

    public void Add(string key, CheckedProject project)
    {
        if (project.Bodies.Any(d => WholeProgram.Contains(d.Id)) || project.Final.SyntaxTrees.Skip(project.SourceCount).Any(HasInterceptors))
            return;
        lock (_guard)
        {
            _bases.AddFirst((key, project));
            var same = 0;
            long weight = 0;
            for (var node = _bases.First; node is not null;)
            {
                var next = node.Next;
                weight += node.Value.Project.Weight;
                if (node.Value.Key == key && ++same > BasesPerProject || weight > Capacity && node != _bases.First)
                {
                    weight -= node.Value.Project.Weight;
                    _bases.Remove(node);
                }
                node = next;
            }
        }
    }

    public void Clear()
    {
        lock (_guard)
            _bases.Clear();
    }

    public Response? TryCheck(string key, string[] files, string root, bool wantReference, CancellationToken cancellationToken)
    {
        CheckedProject[] candidates;
        lock (_guard)
            candidates = [.. _bases.Where(b => b.Key == key).Select(b => b.Project)];

        // Ближе та база, от которой отличается меньше файлов.
        var ordered = candidates.Where(c => c.SourceCount == files.Length)
            .Select(c => (Project: c, Changed: FindChanges(c, files, cancellationToken)))
            .Where(c => c.Changed is not null).OrderBy(c => c.Changed!.Count);
        foreach (var (known, changed) in ordered)
        {
            if (new Attempt(known, changed!, root, wantReference, store, cancellationToken).Run() is not { } result)
                continue;
            if (result.Next is not null)
                Add(key, result.Next);
            else
                Touch(known);
            return result.Response;
        }
        return null;
    }

    private void Touch(CheckedProject project)
    {
        lock (_guard)
        {
            for (var node = _bases.First; node is not null; node = node.Next)
            {
                if (node.Value.Project != project)
                    continue;
                _bases.Remove(node);
                _bases.AddFirst(node);
                return;
            }
        }
    }

    /// <summary>Изменённые деревья: новое → старое. Новые получают пути базы, будто правка сделана в её worktree.</summary>
    private Dictionary<SyntaxTree, SyntaxTree>? FindChanges(CheckedProject known, string[] files, CancellationToken cancellationToken)
    {
        var changed = new Dictionary<SyntaxTree, SyntaxTree>();
        var sources = known.Input.SyntaxTrees;
        for (var i = 0; i < files.Length; i++)
        {
            var old = sources[i];
            if (known.Compiler.ReadText(files[i]) is not { } text)
                return null;
            var before = old.GetText(cancellationToken);
            if (before.ContentEquals(text)
                || ResultCache.IsAssemblyInfo(files[i])
                && ResultCache.WithoutRevision(files[i], before.ToString()) == ResultCache.WithoutRevision(files[i], text.ToString()))
                continue;
            changed.Add(trees.Get(text, (CSharpParseOptions)old.Options, old.FilePath), old);
        }
        return changed;
    }

    // Перехватчики привязаны к позициям в тексте: правка в одном файле меняет смысл вызова в другом.
    private static bool HasInterceptors(SyntaxTree tree) => tree.ToString().Contains("InterceptsLocation", StringComparison.Ordinal);

    private sealed class Attempt(
        CheckedProject known, Dictionary<SyntaxTree, SyntaxTree> changed, string root, bool wantReference, Func<byte[], string> store,
        CancellationToken cancellationToken)
    {
        private readonly HashSet<string> _names = new(StringComparer.Ordinal);
        private readonly List<TypeDeclarationSyntax> _types = [];

        public (Response Response, CheckedProject? Next)? Run()
        {
            if (changed.Count == 0)
                return (Finish(known.Final, known.Parsed, known.Generated, known.Declared, known.Bodies, known.Documentation, known.Reference), null);

            // Ошибки разбора скрывают все остальные, дальше csc не идёт.
            var parsed = Outside(known.Parsed, changed.Values).AddRange(
                changed.Keys.SelectMany(tree => Collect(known.Final.ReplaceSyntaxTree(changed[tree], tree), CompilationStage.Parse, tree)));
            if (HasErrors(parsed))
                return (Finish(known.Final, parsed, [], [], [], [], reference: null), null);

            if (!changed.All(pair => AddDifference(pair.Value, pair.Key)))
                return null;
            var generated = known.Generated;
            GeneratorDriver? driver = known.Driver;
            var input = Replace(known.Input);
            if (driver is not null)
            {
                driver = driver.WithUpdatedAnalyzerConfigOptions(new MovedOptions(known.Options, Origins())).RunGenerators(input, cancellationToken);
                var result = driver.GetRunResult();
                generated = result.Diagnostics;
                if (!AddGeneratedChanges(result.GeneratedTrees))
                    return null;
            }

            var compilation = Replace(known.Final);
            if (changed.Keys.Any(tree => ReportsUnusedImports(compilation, tree)))
                return null;
            var trace = new CheckTrace { IsPartial = true };
            compilation.CheckTrace = trace;

            // Объявления зависят друг от друга неявно, поэтому после изменения сигнатур проверяются все.
            var sameSignatures = _types.Count == 0;
            var declared = sameSignatures
                ? Outside(known.Declared, changed.Values).AddRange(changed.Keys.SelectMany(tree => Collect(compilation, CompilationStage.Declare, tree)))
                : Collect(compilation, CompilationStage.Declare, tree: null);
            if (HasErrors(generated) || HasErrors(declared))
                return (Finish(compilation, parsed, generated, declared, [], [], reference: null), null);

            var affected = FindAffected(compilation);
            var replaced = affected.Select(tree => changed.GetValueOrDefault(tree, tree)).ToHashSet();
            var bag = Bind(compilation, affected);
            var traces = BodyTrace.ByFile(trace);
            var declarations = new BodyTrace();
            declarations.Add(trace.Declarations);
            if (sameSignatures)
                declarations.Add(known.Declarations.Fields.Select(pair => (pair.Key, pair.Value)));
            if (!AddUnusedFields(compilation, affected, replaced, traces, declarations, bag))
            {
                bag.Free();
                return null;
            }
            var fresh = Filter(compilation, bag);
            var bodies = Outside(known.Bodies, replaced).AddRange(fresh);

            // Ссылка cref на изменившийся член может стоять в любом файле.
            var documented = compilation.SyntaxTrees
                .Where(tree => changed.ContainsKey(tree) || !sameSignatures && _names.Any(name => tree.ToString().Contains(name, StringComparison.Ordinal))).ToList();
            var comments = BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);
            foreach (var tree in documented)
                DocumentationCommentCompiler.WriteDocumentationCommentXml(compilation, null, null, comments, cancellationToken, filterTree: tree);
            var freshDocumentation = Filter(compilation, comments);
            var documentation = Outside(known.Documentation, documented.Select(tree => changed.GetValueOrDefault(tree, tree))).AddRange(freshDocumentation);

            // Подавители смотрят на всю компиляцию, их запускает только полная проверка.
            if (known.HasSuppressors && fresh.Concat(freshDocumentation).Concat(declared.Except(known.Declared)).Any(IsSuppressable))
                return null;

            string? reference = known.Reference;
            if (!sameSignatures && wantReference)
                reference = RoslynCompiler.EmitReference(compilation, cancellationToken) is { } image ? store(image) : null;

            CheckedProject? next = null;
            if (!sameSignatures)
            {
                foreach (var (tree, file) in known.Traces)
                {
                    if (!replaced.Contains(tree))
                        traces.TryAdd(tree, file);
                }
                next = known with
                {
                    Input = input, Final = compilation, Driver = driver, Options = new MovedOptions(known.Options, Origins()),
                    Parsed = parsed, Generated = generated, Declared = declared, Bodies = bodies, Documentation = documentation,
                    Traces = traces, Declarations = declarations, Reference = reference,
                };
            }
            return (Finish(compilation, parsed, generated, declared, bodies, documentation, reference), next);
        }

        private bool AddDifference(SyntaxTree before, SyntaxTree after)
        {
            if (SignatureDiff.Compute(before, after, cancellationToken) is not { } diff)
                return false;
            _names.UnionWith(diff.Names);
            _types.AddRange(diff.Types);
            return true;
        }

        private bool AddGeneratedChanges(ImmutableArray<SyntaxTree> generated)
        {
            var previous = known.Final.SyntaxTrees.Skip(known.SourceCount).ToDictionary(t => t.FilePath, StringComparer.Ordinal);
            if (generated.Length != previous.Count)
                return false;
            foreach (var tree in generated)
            {
                if (!previous.TryGetValue(tree.FilePath, out var old))
                    return false;
                if (tree == old || tree.GetText(cancellationToken).ContentEquals(old.GetText(cancellationToken)))
                    continue;
                if (HasInterceptors(tree) || !AddDifference(old, tree))
                    return false;
                changed.Add(tree, old);
            }
            return true;
        }

        /// <summary>Файлы, чьи тела нужно связать заново.</summary>
        private HashSet<SyntaxTree> FindAffected(CSharpCompilation compilation)
        {
            var affected = changed.Keys.ToHashSet();
            if (_types.Count > 0)
            {
                var types = _types.Select(type => BodyTrace.Key(compilation.GetSemanticModel(type.SyntaxTree).GetDeclaredSymbol(type, cancellationToken).GetSymbol()!)).ToList();
                var known = this.Known();
                affected.UnionWith(known.Traces
                    .Where(pair => pair.Value.Names.Contains("*") || pair.Value.Names.Overlaps(_names) || pair.Value.Enumerated.Overlaps(types))
                    .Select(pair => pair.Key).Where(tree => !changed.ContainsValue(tree)));
            }

            // Части partial-типа делят поля и конструкторы, поэтому проверяются вместе.
            var pending = new Queue<SyntaxTree>(affected);
            while (pending.TryDequeue(out var tree))
            {
                foreach (var part in Types(compilation, tree).SelectMany(type => type.DeclaringSyntaxReferences).Select(r => r.SyntaxTree))
                {
                    if (affected.Add(part))
                        pending.Enqueue(part);
                }
            }
            return affected;
        }

        private CheckedProject Known() => known;

        private BindingDiagnosticBag Bind(CSharpCompilation compilation, HashSet<SyntaxTree> affected)
        {
            var bodies = BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);
            var module = (PEModuleBuilder?)compilation.CreateModuleBuilder(
                EmitOptions.Default, debugEntryPoint: null, sourceLinkStream: null, embeddedTexts: null, manifestResources: null,
                testData: null, bodies.DiagnosticBag!, cancellationToken);
            if (module is not null)
            {
                MethodCompiler.CompileMethodBodies(
                    compilation, module, emittingPdb: false, hasDeclarationErrors: false, emitMethodBodies: false, bodies,
                    filterOpt: symbol => affected.Any(tree => symbol.IsDefinedInSourceTree(tree, null, cancellationToken)), cancellationToken);
                module.CompilationFinished();
            }
            return bodies;
        }

        /// <summary>false, если изменилось отношение к полю из файла, который заново не проверялся.</summary>
        private bool AddUnusedFields(
            CSharpCompilation compilation, HashSet<SyntaxTree> affected, HashSet<SyntaxTree> replaced, Dictionary<SyntaxTree, BodyTrace> fresh,
            BodyTrace declarations, BindingDiagnosticBag bodies)
        {
            var elsewhere = new BodyTrace();
            elsewhere.Add(declarations.Fields.Select(pair => (pair.Key, pair.Value)));
            foreach (var (tree, file) in known.Traces)
            {
                if (!replaced.Contains(tree))
                    elsewhere.Add(file.Fields.Select(pair => (pair.Key, pair.Value)));
            }

            var types = affected.SelectMany(tree => Types(compilation, tree)).ToHashSet();
            var assembly = (SourceAssemblySymbol)compilation.Assembly;
            if (!assembly.InternalsAreVisible && !compilation.Options.OutputKind.IsNetModule())
            {
                var judged = types.SelectMany(type => type.GetMembers().OfType<FieldSymbol>()).Select(BodyTrace.Key).ToHashSet(StringComparer.Ordinal);
                var before = Merge(known.Traces.Where(pair => replaced.Contains(pair.Key)).Select(pair => pair.Value));
                var after = Merge(fresh.Values);
                foreach (var key in before.Fields.Keys.Union(after.Fields.Keys).Where(key => !judged.Contains(key)))
                {
                    var written = elsewhere.Fields.GetValueOrDefault(key).Written;
                    if (!written && before.Fields.GetValueOrDefault(key).Written != after.Fields.GetValueOrDefault(key).Written)
                        return false;
                }
            }

            assembly.LimitUnusedFields(types, field => elsewhere.Fields.GetValueOrDefault(BodyTrace.Key(field)));
            bodies.AddRange(assembly.GetUnusedFieldWarnings(cancellationToken));
            return true;

            static BodyTrace Merge(IEnumerable<BodyTrace> files)
            {
                var result = new BodyTrace();
                foreach (var file in files)
                    result.Add(file.Fields.Select(pair => (pair.Key, pair.Value)));
                return result;
            }
        }

        private Response Finish(
            CSharpCompilation compilation, ImmutableArray<Diagnostic> parsed, ImmutableArray<Diagnostic> generated, ImmutableArray<Diagnostic> declared,
            ImmutableArray<Diagnostic> bodies, ImmutableArray<Diagnostic> documentation, string? reference)
        {
            ImmutableArray<Diagnostic> all = [.. parsed, .. generated, .. declared, .. bodies];
            if (!HasErrors(all))
                all = all.AddRange(documentation);
            var (failed, output) = known.Compiler.Format(all, compilation);
            return new Response
            {
                ExitCode = failed ? 1 : 0,
                Output = known.Root.Length > 0 ? output.Replace(known.Root, root, StringComparison.Ordinal) : output,
                Reference = reference,
            };
        }

        private ImmutableDictionary<SyntaxTree, SyntaxTree> Origins() => changed.ToImmutableDictionary();

        private CSharpCompilation Replace(CSharpCompilation compilation)
        {
            var present = compilation.SyntaxTrees.ToHashSet();
            foreach (var (tree, old) in changed)
            {
                if (present.Contains(old))
                    compilation = compilation.ReplaceSyntaxTree(old, tree);
            }
            return compilation.Options.SyntaxTreeOptionsProvider is { } provider
                ? compilation.WithOptions(compilation.Options.WithSyntaxTreeOptionsProvider(new MovedTreeOptions(provider, Origins())))
                : compilation;
        }

        private ImmutableArray<Diagnostic> Collect(CSharpCompilation compilation, CompilationStage stage, SyntaxTree? tree)
        {
            if (tree is not null)
                return compilation.GetDiagnosticsForSyntaxTree(stage, tree, null, includeEarlierStages: false, cancellationToken);
            var bag = DiagnosticBag.GetInstance();
            compilation.GetDiagnostics(stage, includeEarlierStages: false, bag, cancellationToken);
            return bag.ToReadOnlyAndFree();
        }

        private ImmutableArray<Diagnostic> Filter(CSharpCompilation compilation, BindingDiagnosticBag found)
        {
            var bag = DiagnosticBag.GetInstance();
            compilation.FilterAndAppendDiagnostics(bag, found.DiagnosticBag!, cancellationToken);
            found.Free();
            return bag.ToReadOnlyAndFree();
        }

        private bool ReportsUnusedImports(CSharpCompilation compilation, SyntaxTree tree)
        {
            const string Id = "CS8019";
            return compilation.Options.SpecificDiagnosticOptions.ContainsKey(Id)
                || compilation.Options.SyntaxTreeOptionsProvider is { } provider
                && (provider.TryGetDiagnosticValue(tree, Id, cancellationToken, out var severity) || provider.TryGetGlobalDiagnosticValue(Id, cancellationToken, out severity))
                && severity is ReportDiagnostic.Warn or ReportDiagnostic.Error;
        }

        private IEnumerable<SourceMemberContainerTypeSymbol> Types(CSharpCompilation compilation, SyntaxTree tree)
        {
            var model = compilation.GetSemanticModel(tree);
            return tree.GetRoot(cancellationToken).DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax)
                .OfType<TypeDeclarationSyntax>()
                .Select(node => model.GetDeclaredSymbol(node, cancellationToken).GetSymbol())
                .OfType<SourceMemberContainerTypeSymbol>();
        }
    }

    private static ImmutableArray<Diagnostic> Outside(ImmutableArray<Diagnostic> diagnostics, IEnumerable<SyntaxTree> trees)
    {
        var excluded = trees.ToHashSet();
        return diagnostics.WhereAsArray(d => d.Location.SourceTree is not { } tree || !excluded.Contains(tree));
    }

    private static bool HasErrors(ImmutableArray<Diagnostic> diagnostics) => diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error && !d.IsSuppressed);

    private static bool IsSuppressable(Diagnostic diagnostic) => !diagnostic.IsUnsuppressableError() && !diagnostic.IsSuppressed && diagnostic.Severity >= DiagnosticSeverity.Warning;

    private sealed class MovedTreeOptions(SyntaxTreeOptionsProvider inner, ImmutableDictionary<SyntaxTree, SyntaxTree> origins) : SyntaxTreeOptionsProvider
    {
        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken) =>
            inner.IsGenerated(origins.GetValueOrDefault(tree, tree), cancellationToken);

        public override bool TryGetDiagnosticValue(SyntaxTree tree, string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity) =>
            inner.TryGetDiagnosticValue(origins.GetValueOrDefault(tree, tree), diagnosticId, cancellationToken, out severity);

        public override bool TryGetGlobalDiagnosticValue(string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity) =>
            inner.TryGetGlobalDiagnosticValue(diagnosticId, cancellationToken, out severity);
    }

    private sealed class MovedOptions(AnalyzerConfigOptionsProvider inner, ImmutableDictionary<SyntaxTree, SyntaxTree> origins) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions => inner.GlobalOptions;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => inner.GetOptions(origins.GetValueOrDefault(tree, tree));

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => inner.GetOptions(textFile);
    }
}
