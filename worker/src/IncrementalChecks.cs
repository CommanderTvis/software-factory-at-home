using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Emit;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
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
        Enumerated.UnionWith(trace.Enumerated.Select(TypeKey));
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

    /// <summary>Тип из другой сборки обозначается именем в метаданных: по нему его находит и <see cref="ReferenceDiff"/>.</summary>
    public static string TypeKey(Symbol symbol)
    {
        if (symbol is not NamedTypeSymbol type || type.ContainingAssembly is null or SourceAssemblySymbol)
            return Key(symbol);
        var name = type.MetadataName;
        while (type.ContainingType is { } outer)
        {
            type = outer;
            name = type.MetadataName + "+" + name;
        }
        for (var space = type.ContainingNamespace; space is { IsGlobalNamespace: false }; space = space.ContainingNamespace)
            name = space.Name + "." + name;
        return MetadataKey(name);
    }

    public static string MetadataKey(string name) => "@" + name;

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
/// <param name="Suppressable">Диагностики, которые могут отключить подавители из анализаторов.</param>
/// <param name="Bodies">Диагностики из тел методов.</param>
/// <param name="Documentation">Предупреждения документации. Сообщаются, только если ошибок нет.</param>
/// <param name="Traces">Зависимости тел по файлам.</param>
/// <param name="Declarations">Обращения к полям из объявлений.</param>
internal sealed record CheckedProject(
    RoslynCompiler Compiler, string Root, int SourceCount, CSharpCompilation Input, CSharpCompilation Final,
    GeneratorDriver? Driver, AnalyzerConfigOptionsProvider Options, ImmutableHashSet<string> Suppressable,
    ImmutableArray<Diagnostic> Parsed, ImmutableArray<Diagnostic> Generated, ImmutableArray<Diagnostic> Declared,
    ImmutableArray<Diagnostic> Bodies, ImmutableArray<Diagnostic> Documentation,
    IReadOnlyDictionary<SyntaxTree, BodyTrace> Traces, BodyTrace Declarations)
{
    /// <summary>Ссылочная сборка. От тел методов она не зависит.</summary>
    public string? Reference { get; set; }

    /// <summary>Ссылочные сборки других проектов решения, в порядке аргументов.</summary>
    public ImmutableArray<string> References { get; set; } = [];

    public long Weight { get; } = Final.SyntaxTrees.Sum(tree => (long)tree.Length);
}

/// <summary>
/// Проверяет правку относительно уже проверенного проекта. Заново связываются тела в изменённых файлах и в тех, которые искали
/// изменившиеся имена, будь они объявлены в самом проекте или в тех, на которые он ссылается. От базы берутся диагностики
/// остальных файлов, а файлы с ошибками связываются всегда. Если влияние правки не определить, возвращается null.
/// </summary>
internal sealed class IncrementalChecks(TreeCache trees, MetadataCache metadata, FileHashes hashes, Func<byte[], string> store)
{
    private const long Capacity = 40_000_000;
    private const int BasesPerProject = 4;

    private readonly Lock _guard = new();
    private readonly LinkedList<(string Key, CheckedProject Project)> _bases = new();

    public void Add(string key, CheckedProject project)
    {
        if (!CanBeBase(project))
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

    private static bool CanBeBase(CheckedProject project)
    {
        ImmutableArray<Diagnostic> found = [.. project.Parsed, .. project.Generated, .. project.Declared, .. project.Bodies, .. project.Documentation];
        return !found.Any(d => project.Suppressable.Contains(d.Id))
            && !HasEntryPointProblems(project.Final)
            // Такую ошибку не к чему привязать, чтобы найти её заново.
            && !project.Parsed.Concat(project.Bodies).Concat(project.Documentation).Any(d => IsError(d) && d.Location.SourceTree is null)
            && !project.Final.HasInterceptions
            && !ReportsUnusedImports(project.Final);
    }

    /// <summary>О точке входа сообщает только полная компиляция: среди диагностик тел есть и эти.</summary>
    private static bool HasEntryPointProblems(CSharpCompilation compilation) =>
        !compilation.GetEntryPointAndDiagnostics(default).Diagnostics.Diagnostics.IsDefaultOrEmpty;

    // Лишние using видны только после связывания всего файла. Обычно о них не сообщается, и проверять их незачем.
    private static bool ReportsUnusedImports(CSharpCompilation compilation)
    {
        var provider = compilation.Options.SyntaxTreeOptionsProvider;
        return new[] { "CS8019", "CS8020" }.Any(id =>
            compilation.Options.SpecificDiagnosticOptions.TryGetValue(id, out var severity) && IsReported(severity)
            || provider is not null && provider.TryGetGlobalDiagnosticValue(id, default, out severity) && IsReported(severity)
            || provider is not null && compilation.SyntaxTrees.Any(tree => provider.TryGetDiagnosticValue(tree, id, default, out var own) && IsReported(own)));

        static bool IsReported(ReportDiagnostic severity) => severity is ReportDiagnostic.Info or ReportDiagnostic.Warn or ReportDiagnostic.Error;
    }

    public void Clear()
    {
        lock (_guard)
            _bases.Clear();
    }

    public Response? TryCheck(string key, string[] files, string[] references, string root, bool wantReference, CancellationToken cancellationToken)
    {
        CheckedProject[] candidates;
        lock (_guard)
            candidates = [.. _bases.Where(b => b.Key == key).Select(b => b.Project)];

        // Ближе та база, от которой отличается меньше файлов.
        var ordered = candidates.Where(c => c.SourceCount == files.Length)
            .Select(c => (Project: c, Changed: FindChanges(c, files, cancellationToken), References: FindChanges(c, references)))
            .Where(c => c.Changed is not null && c.References is not null).OrderBy(c => c.References!.Count).ThenBy(c => c.Changed!.Count);
        foreach (var (known, changed, replaced) in ordered)
        {
            if (new Attempt(known, changed!, replaced!, metadata, root, wantReference, store, cancellationToken).Run() is not { } result)
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            Touch(known);
            if (result.Next is not null)
                Add(key, result.Next);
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

    /// <summary>Изменённые ссылочные сборки: старая → новая.</summary>
    private static Dictionary<string, string>? FindChanges(CheckedProject known, string[] references)
    {
        if (known.References.Length != references.Length)
            return null;
        var changed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (old, current) in known.References.Zip(references))
        {
            // Одинаковые сборки двух проектов лежат в одном файле, и разойтись они могут по-разному.
            if (changed.TryGetValue(old, out var other) && other != current)
                return null;
            changed[old] = current;
        }
        return changed.Where(pair => pair.Key != pair.Value).ToDictionary(StringComparer.Ordinal);
    }

    /// <summary>Изменённые деревья: новое → старое. Новые получают пути базы, будто правка сделана в её worktree.</summary>
    private Dictionary<SyntaxTree, SyntaxTree>? FindChanges(CheckedProject known, string[] files, CancellationToken cancellationToken)
    {
        var changed = new Dictionary<SyntaxTree, SyntaxTree>();
        var sources = known.Input.SyntaxTrees;
        for (var i = 0; i < files.Length; i++)
        {
            var old = sources[i];
            if (IsSame(old.GetText(cancellationToken), files[i]))
                continue;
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

    private bool IsSame(SourceText known, string path)
    {
        try
        {
            return known.ChecksumAlgorithm == SourceHashAlgorithm.Sha256 && Convert.ToHexStringLower(known.GetChecksum().AsSpan()) == hashes.Get(path).Hash;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Перехватчики привязаны к позициям в тексте: правка в одном файле меняет смысл вызова в другом.
    private static bool HasInterceptors(SyntaxTree tree) => tree.ToString().Contains("InterceptsLocation", StringComparison.Ordinal);

    private sealed class Attempt(
        CheckedProject known, Dictionary<SyntaxTree, SyntaxTree> changed, Dictionary<string, string> references, MetadataCache metadata,
        string root, bool wantReference, Func<byte[], string> store, CancellationToken cancellationToken)
    {
        // База, которая отличается от проекта многими файлами, заменяется его новой проверкой.
        private const int MaxChanges = 8;

        private readonly HashSet<string> _names = new(StringComparer.Ordinal);
        private readonly HashSet<string> _typeKeys = new(StringComparer.Ordinal);
        private readonly List<TypeDeclarationSyntax> _types = [];
        private bool _changesUsings;

        public (Response Response, CheckedProject? Next)? Run()
        {
            // Ошибка из базы сообщается, только если её снова нашло связывание.
            var failed = Failed(known.Bodies).Concat(Failed(known.Parsed)).Concat(Failed(known.Documentation)).ToHashSet();
            if (changed.Count + references.Count + failed.Count == 0 && !HasErrors(known.Declared))
                return With(Finish(known.Parsed, known.Generated, known.Declared, known.Bodies, known.Documentation, known.Reference), null);

            // Ошибки разбора скрывают все остальные, дальше csc не идёт.
            var input = Replace(known.Input);
            var reparsed = changed.Keys.Concat(failed.Where(tree => !changed.ContainsValue(tree) && input.ContainsSyntaxTree(tree))).ToList();
            var parsed = Outside(known.Parsed, reparsed.Select(Old)).AddRange(reparsed.SelectMany(tree => Collect(input, CompilationStage.Parse, tree)));
            if (StopsCompiler(parsed))
                return With(Finish(parsed, [], [], [], [], reference: null), null);

            if (!references.All(pair => AddReferenceDifference(pair.Key, pair.Value)) || !changed.All(pair => AddDifference(pair.Value, pair.Key)))
                return null;
            var generated = known.Generated;
            GeneratorDriver? driver = known.Driver;
            var options = MovedOptions.Create(known.Options, changed);
            if (driver is not null)
            {
                driver = driver.WithUpdatedAnalyzerConfigOptions(options).RunGenerators(input, cancellationToken);
                var result = driver.GetRunResult();
                generated = result.Diagnostics;
                if (!AddGeneratedChanges(result.GeneratedTrees))
                    return null;
            }

            var compilation = Replace(known.Final);
            var trace = new CheckTrace { IsPartial = true };
            compilation.CheckTrace = trace;

            // Объявления зависят друг от друга неявно, поэтому после изменения сигнатур проверяются все.
            var sameSignatures = _types.Count == 0 && references.Count == 0;
            var declaresAgain = !sameSignatures || _changesUsings || HasErrors(known.Declared);
            var changedParts = WithParts(compilation, changed.Keys);
            var declared = declaresAgain
                ? Collect(compilation, CompilationStage.Declare, tree: null)
                : Outside(known.Declared, changedParts.Select(Old)).AddRange(changedParts.SelectMany(tree => Collect(compilation, CompilationStage.Declare, tree)));
            if (StopsCompiler(parsed) || StopsCompiler(generated) || StopsCompiler(declared))
                return With(Finish(parsed, generated, declared, [], [], reference: null), null);

            var affected = FindAffected(compilation, failed);
            var replaced = affected.Select(Old).ToHashSet();
            var bag = Bind(compilation, affected);
            var traces = BodyTrace.ByFile(trace);
            var declarations = new BodyTrace();
            declarations.Add(trace.Declarations);
            if (!declaresAgain)
                declarations.Add(known.Declarations.Fields.Select(pair => (pair.Key, pair.Value)));
            if (!sameSignatures && HasEntryPointProblems(compilation) || !AddUnusedFields(compilation, affected, replaced, traces, declarations, bag))
            {
                bag.Free();
                return null;
            }
            var bodies = Outside(known.Bodies, replaced).AddRange(Filter(compilation, bag));
            // Дальше как в полной проверке: обращения из документации и ссылочной сборки к телам не относятся.
            compilation.CheckTrace = null;

            // Ссылка cref на изменившийся член может стоять в любом файле.
            var mentioned = MentionedNames();
            var documented = compilation.SyntaxTrees
                .Where(tree => changedParts.Contains(tree) || failed.Contains(tree)
                    || mentioned.Count > 0 && tree.Options.DocumentationMode >= DocumentationMode.Diagnose && Mentions(tree.ToString())).ToList();
            var comments = BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);
            foreach (var tree in documented)
                DocumentationCommentCompiler.WriteDocumentationCommentXml(compilation, null, null, comments, cancellationToken, filterTree: tree);
            var documentation = Outside(known.Documentation, documented.Select(Old)).AddRange(Filter(compilation, comments));

            // Предупреждение, ставшее ошибкой, тоже не даёт записать ссылочную сборку.
            var reference = known.Reference;
            if (declaresAgain || reference is null || HasErrors(parsed) || HasErrors(declared))
                reference = wantReference && RoslynCompiler.EmitReference(compilation, cancellationToken) is { } image ? store(image) : null;

            CheckedProject? next = null;
            if (!sameSignatures || changed.Count > MaxChanges)
            {
                foreach (var (tree, file) in known.Traces)
                {
                    if (!replaced.Contains(tree))
                        traces.TryAdd(tree, file);
                }
                next = known with
                {
                    Input = input, Final = compilation, Driver = driver, Options = options,
                    Parsed = parsed, Generated = generated, Declared = declared, Bodies = bodies, Documentation = documentation,
                    Traces = traces, Declarations = declarations, Reference = reference,
                    References = [.. known.References.Select(path => references.GetValueOrDefault(path, path))],
                };
            }
            return With(Finish(parsed, generated, declared, bodies, documentation, reference), next);

            bool Mentions(string text) => mentioned.Any(name => text.Contains(name, StringComparison.Ordinal));
        }

        private static (Response, CheckedProject?)? With(Response? response, CheckedProject? next) => response is null ? null : (response, next);

        private SyntaxTree Old(SyntaxTree tree) => changed.GetValueOrDefault(tree, tree);

        private static IEnumerable<SyntaxTree> Failed(ImmutableArray<Diagnostic> diagnostics) =>
            diagnostics.Where(IsError).Select(d => d.Location.SourceTree!);

        private bool AddDifference(SyntaxTree before, SyntaxTree after)
        {
            if (HasInterceptors(after) || SignatureDiff.Compute(before, after, cancellationToken) is not { } diff)
                return false;
            _names.UnionWith(diff.Names);
            _types.AddRange(diff.Types);
            _changesUsings |= diff.ChangesUsings;
            return true;
        }

        private bool AddReferenceDifference(string before, string after)
        {
            if (ReferenceDiff.Get(before, after) is not { } diff)
                return false;
            _names.UnionWith(diff.Names);
            _typeKeys.UnionWith(diff.Types.Select(BodyTrace.MetadataKey));
            return true;
        }

        /// <summary>Как изменившиеся члены могут быть названы в cref.</summary>
        private HashSet<string> MentionedNames()
        {
            var result = _names.Where(name => name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_')).ToHashSet(StringComparer.Ordinal);
            if (_names.Contains(WellKnownMemberNames.Indexer))
                result.Add("this");
            if (_names.Contains(WellKnownMemberNames.InstanceConstructorName))
            {
                result.UnionWith(_types.Select(type => type.Identifier.ValueText));
                result.UnionWith(_typeKeys.Select(key => key[(key.LastIndexOfAny(['.', '+', '@']) + 1)..].Split('`')[0]));
            }
            return result;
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
        private HashSet<SyntaxTree> FindAffected(CSharpCompilation compilation, HashSet<SyntaxTree> failed)
        {
            var replaced = changed.Values.ToHashSet();
            var affected = changed.Keys.Concat(failed.Where(tree => !replaced.Contains(tree))).ToHashSet();
            var types = _types.Select(type => BodyTrace.TypeKey(compilation.GetSemanticModel(type.SyntaxTree).GetDeclaredSymbol(type, cancellationToken).GetSymbol()!))
                .Concat(_typeKeys).ToList();
            if (types.Count > 0)
            {
                affected.UnionWith(known.Traces
                    .Where(pair => pair.Value.Names.Contains("*") || pair.Value.Names.Overlaps(_names) || pair.Value.Enumerated.Overlaps(types))
                    .Select(pair => pair.Key).Where(tree => !replaced.Contains(tree)));
            }
            return WithParts(compilation, affected);
        }

        /// <summary>Файлы вместе с остальными частями их partial-типов: части делят поля и конструкторы, поэтому проверяются вместе.</summary>
        private HashSet<SyntaxTree> WithParts(CSharpCompilation compilation, IEnumerable<SyntaxTree> trees)
        {
            var result = trees.ToHashSet();
            var pending = new Queue<SyntaxTree>(result);
            while (pending.TryDequeue(out var tree))
            {
                foreach (var part in Types(compilation, tree).SelectMany(type => type.DeclaringSyntaxReferences).Select(r => r.SyntaxTree))
                {
                    if (result.Add(part))
                        pending.Enqueue(part);
                }
            }
            return result;
        }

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

        /// <summary>null, если о диагностике ещё должны высказаться подавители: они смотрят на всю компиляцию, их запускает полная проверка.</summary>
        private Response? Finish(
            ImmutableArray<Diagnostic> parsed, ImmutableArray<Diagnostic> generated, ImmutableArray<Diagnostic> declared,
            ImmutableArray<Diagnostic> bodies, ImmutableArray<Diagnostic> documentation, string? reference)
        {
            ImmutableArray<Diagnostic> all = [.. parsed, .. generated, .. declared, .. bodies];
            if (!all.Any(d => d.IsUnsuppressedError))
                all = all.AddRange(documentation);
            if (all.Any(d => known.Suppressable.Contains(d.Id)))
                return null;
            var (failed, output) = known.Compiler.Format(all);
            return new Response
            {
                ExitCode = failed ? 1 : 0,
                Output = known.Root.Length > 0 ? output.Replace(known.Root, root, StringComparison.Ordinal) : output,
                Reference = reference,
            };
        }

        private CSharpCompilation Replace(CSharpCompilation compilation)
        {
            foreach (var (tree, old) in changed)
            {
                if (compilation.ContainsSyntaxTree(old))
                    compilation = compilation.ReplaceSyntaxTree(old, tree);
            }
            // Неизменённые ссылки остаются теми же объектами, поэтому и символы их сборок у компиляций общие.
            if (references.Count > 0)
            {
                compilation = compilation.WithReferences(compilation.ExternalReferences.Select(reference =>
                    reference is PortableExecutableReference { FilePath: { } path } && references.TryGetValue(path, out var current)
                        ? metadata.GetReference(current, reference.Properties)
                        : reference));
            }
            return compilation.Options.SyntaxTreeOptionsProvider is { } provider && changed.Count > 0
                ? compilation.WithOptions(compilation.Options.WithSyntaxTreeOptionsProvider(MovedTreeOptions.Create(provider, changed)))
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

    private static bool IsError(Diagnostic diagnostic) => diagnostic.Severity == DiagnosticSeverity.Error && !diagnostic.IsSuppressed;

    private static bool HasErrors(ImmutableArray<Diagnostic> diagnostics) => diagnostics.Any(IsError);

    /// <summary>После таких ошибок csc не переходит к следующей стадии. Предупреждение, ставшее ошибкой, его не останавливает.</summary>
    private static bool StopsCompiler(ImmutableArray<Diagnostic> diagnostics) => diagnostics.Any(d => d.IsUnsuppressableError());

    /// <summary>Новые деревья → те, для которых заданы настройки. Правка поверх правки не удлиняет цепочку.</summary>
    private static ImmutableDictionary<SyntaxTree, SyntaxTree> Move(ImmutableDictionary<SyntaxTree, SyntaxTree> origins, Dictionary<SyntaxTree, SyntaxTree> changed)
    {
        var result = origins.ToBuilder();
        foreach (var (tree, old) in changed)
        {
            result[tree] = origins.GetValueOrDefault(old, old);
            result.Remove(old);
        }
        return result.ToImmutable();
    }

    private sealed class MovedTreeOptions(SyntaxTreeOptionsProvider inner, ImmutableDictionary<SyntaxTree, SyntaxTree> origins) : SyntaxTreeOptionsProvider
    {
        public static MovedTreeOptions Create(SyntaxTreeOptionsProvider provider, Dictionary<SyntaxTree, SyntaxTree> changed) =>
            provider is MovedTreeOptions moved ? new(moved.Inner, Move(moved.Origins, changed)) : new(provider, Move(ImmutableDictionary<SyntaxTree, SyntaxTree>.Empty, changed));

        private SyntaxTreeOptionsProvider Inner => inner;
        private ImmutableDictionary<SyntaxTree, SyntaxTree> Origins => origins;

        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken) =>
            inner.IsGenerated(origins.GetValueOrDefault(tree, tree), cancellationToken);

        public override bool TryGetDiagnosticValue(SyntaxTree tree, string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity) =>
            inner.TryGetDiagnosticValue(origins.GetValueOrDefault(tree, tree), diagnosticId, cancellationToken, out severity);

        public override bool TryGetGlobalDiagnosticValue(string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity) =>
            inner.TryGetGlobalDiagnosticValue(diagnosticId, cancellationToken, out severity);
    }

    private sealed class MovedOptions(AnalyzerConfigOptionsProvider inner, ImmutableDictionary<SyntaxTree, SyntaxTree> origins) : AnalyzerConfigOptionsProvider
    {
        public static MovedOptions Create(AnalyzerConfigOptionsProvider provider, Dictionary<SyntaxTree, SyntaxTree> changed) =>
            provider is MovedOptions moved ? new(moved.Inner, Move(moved.Origins, changed)) : new(provider, Move(ImmutableDictionary<SyntaxTree, SyntaxTree>.Empty, changed));

        private AnalyzerConfigOptionsProvider Inner => inner;
        private ImmutableDictionary<SyntaxTree, SyntaxTree> Origins => origins;

        public override AnalyzerConfigOptions GlobalOptions => inner.GlobalOptions;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => inner.GetOptions(origins.GetValueOrDefault(tree, tree));

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => inner.GetOptions(textFile);
    }
}
