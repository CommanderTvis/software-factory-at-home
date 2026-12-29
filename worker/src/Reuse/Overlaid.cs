using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Symbols.Metadata.PE;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfah.Reuse;

/// <summary>
/// Проверка worktree наложением на корень. Повторяемые файлы компиляция объявляет и связывает сама, остальные типы — обёртки
/// над символами корня. Набор повторяемых файлов растёт, пока их объявления меняют что-то видимое другим файлам.
/// Возвращает null, если влияние отличий не определить или оно слишком велико; причина — в <see cref="Refusal"/>.
/// </summary>
internal sealed class Overlaid(
    RootCheck root, CSharpCompilation next, CSharpParseOptions parse, Impact impact, Action<ProjectCheck>? declared, CancellationToken cancellationToken)
{
    private readonly HashSet<SyntaxTree> _rootTrees = [.. root.Compilation.SyntaxTrees];
    private readonly HashSet<SyntaxTree> _shared = [.. root.Compilation.SyntaxTrees.Intersect(next.SyntaxTrees)];

    /// <summary>Почему проект придётся проверить целиком.</summary>
    public string? Refusal { get; private set; }

    private int Limit => Math.Max(3, _rootTrees.Count / 2);

    public ProjectCheck? Run()
    {
        // Ошибки разбора скрывают все остальные, дальше csc не идёт.
        var parsed = ProjectCheck.Collect(next, CompilationStage.Parse, cancellationToken);
        if (parsed.Any(d => d.Severity == DiagnosticSeverity.Error))
            return new ProjectCheck(next, RawDiagnostics.Empty with { Parsed = parsed }, Repeated: 0, SameReference: false);
        if (!SameGlobals())
            return Refuse("global usings or assembly attributes changed");
        if (ReportsImports() && next.SyntaxTrees.Any(tree => ((CompilationUnitSyntax)tree.GetRoot()).Usings.Any(IsGlobal)))
            return Refuse("unused global using is only visible on a full check");
        if (impact == Impact.Unsafe)
            _shared.ExceptWith(_shared.Where(tree => Names.Contains(tree, SyntaxKind.UnsafeKeyword) || Names.Mentions(tree, ["SkipLocalsInit", "SkipLocalsInitAttribute"])).ToList());
        // Операторы верхнего уровня в библиотеке — ошибка, и сообщает о ней тоже поиск точки входа.
        var isApplication = next.Options.OutputKind.IsApplication();
        _shared.ExceptWith(_shared.Where(tree => HasStatements(tree) || isApplication && Names.Mentions(tree, ["Main"])).ToList());

        _shared.ExceptWith(root.Unshared);

        while (_rootTrees.Count - _shared.Count <= Limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddRootParts();
            var compilation = Compile();
            if (AddParts(compilation) || AddIntercepted(compilation))
                continue;
            if (Spread(compilation) is not { } surface)
                return Refuse("changes are visible to the whole project");
            if (surface.Dependents.Count > 0)
            {
                _shared.ExceptWith(surface.Dependents);
                continue;
            }
            if (Bind(compilation, parsed, surface.IsSame) is { } result)
                return result;
            if (!_grown)
                return Refuse("diagnostic without a source location cannot be attributed to a file");
            _grown = false;
        }
        return Refuse("changes affect more than half of the files");
    }

    private ProjectCheck? Refuse(string reason)
    {
        Refusal ??= reason;
        return null;
    }

    /// <summary>Компиляция с наложением. Дерево с чужими параметрами разбора годится, только пока его не связывают заново.</summary>
    private CSharpCompilation Compile()
    {
        var compilation = next.Clone();
        foreach (var tree in next.SyntaxTrees)
        {
            if (!_shared.Contains(tree) && !tree.Options.Equals(parse))
                compilation = compilation.ReplaceSyntaxTree(tree, RootTrees.Exact(tree, parse));
        }
        compilation.Overlay = new SymbolOverlay(compilation, root.Compilation, _shared);
        return compilation;
    }

    /// <summary>Части partial-типа делят члены и проверяются вместе.</summary>
    private void AddRootParts()
    {
        var pending = new Queue<SyntaxTree>(_rootTrees.Where(tree => !_shared.Contains(tree)));
        while (pending.TryDequeue(out var tree))
        {
            foreach (var part in root.Types.GetValueOrDefault(tree, []).SelectMany(Surface.Files))
            {
                if (_shared.Remove(part))
                    pending.Enqueue(part);
            }
        }
    }

    private bool AddParts(CSharpCompilation compilation)
    {
        var parts = Declared(compilation).SelectMany(Surface.Files).Where(_shared.Contains).ToList();
        _shared.ExceptWith(parts);
        return parts.Count > 0;
    }

    /// <summary>Файлы, вызовы в которых перехватывает worktree.</summary>
    private bool AddIntercepted(CSharpCompilation compilation)
    {
        ((SourceModuleSymbol)compilation.SourceModule).DiscoverInterceptorsIfNeeded();
        var trees = compilation.InterceptionTrees();
        trees.IntersectWith(_shared);
        _shared.ExceptWith(trees);
        return trees.Count > 0;
    }

    private static IEnumerable<SourceNamedTypeSymbol> Declared(CSharpCompilation compilation) => Surface.TopLevel(compilation).OfType<SourceNamedTypeSymbol>();

    /// <summary>Файлы, которые увидят разницу. null, если её видит весь проект.</summary>
    private (List<SyntaxTree> Dependents, bool IsSame)? Spread(CSharpCompilation compilation)
    {
        var before = _rootTrees.Where(tree => !_shared.Contains(tree)).SelectMany(tree => root.Types.GetValueOrDefault(tree, [])).Distinct();
        var surface = Surface.Compare(InOrder(root.Compilation, before), InOrder(compilation, Declared(compilation)));
        var sameReferences = root.SameReferences(next);
        IEnumerable<NamedTypeSymbol> outside = [];
        if (!sameReferences && !AddReferences(compilation, surface, out outside))
        {
            Refuse("base library changed or duplicate assembly names");
            return null;
        }

        var namespaces = Surface.Namespaces(root.Compilation.SourceModule.GlobalNamespace).ToHashSet(StringComparer.Ordinal);
        namespaces.SymmetricExceptWith(Surface.Namespaces(compilation.SourceModule.GlobalNamespace));
        surface.Names.UnionWith(namespaces.Select(name => name[(name.LastIndexOf('.') + 1)..]));

        // Статический конструктор по имени ищет только проверка его собственного типа, а части типа проверяются вместе.
        // Генераторы часто добавляют типы с ним, и без этой строки изменения видели бы почти все файлы.
        surface.Names.Remove(WellKnownMemberNames.StaticConstructorName);

        if (surface.HasAssemblyAttributes)
        {
            Refuse("referenced assembly attributes changed");
            return null;
        }
        if (surface.HasWellKnown)
        {
            Refuse("well-known compiler type changed");
            return null;
        }
        if (surface.HasNewNames && DiffersOnlyInCase(compilation))
        {
            Refuse("type names differ only in case");
            return null;
        }
        if (surface.Broad.Count > 0)
            new MentionGraph(Surface.TopLevel(root.Compilation).Concat(outside)).Close(surface);
        // Порядок файлов задаёт порядок типов в сборке, и переезд файла меняет её, даже когда объявления те же.
        var isSame = surface.IsSame && sameReferences
            && next.SyntaxTrees.Select(tree => tree.FilePath).SequenceEqual(root.Compilation.SyntaxTrees.Select(tree => tree.FilePath), StringComparer.Ordinal);
        if (surface.Names.Count == 0 && surface.Changed.Count == 0)
            return ([], isSame);

        var heirs = Heirs(surface);
        var dependents = _shared.AsParallel().WithCancellation(cancellationToken).Where(tree => heirs.Contains(tree) || Depends(tree, surface)).ToList();
        if (dependents.Any(HasGlobals))
        {
            Refuse("changes affect a file with global usings or assembly attributes");
            return null;
        }
        return (dependents, isSame);
    }

    private bool Depends(SyntaxTree tree, Surface surface) =>
        root.Traces.TryGetValue(tree, out var trace)
            && (trace.Names.Contains("*") && surface.Names.Count > 0 || trace.Names.Overlaps(surface.Names) || trace.Enumerated.Overlaps(surface.Changed))
        || Names.Mentions(tree, surface.Names)
        || root.Including.Contains(tree) && root.IncludedNames.Overlaps(surface.Names);

    private static List<NamedTypeSymbol> InOrder(CSharpCompilation compilation, IEnumerable<SourceNamedTypeSymbol> types) =>
        [.. types.OrderBy(type => type.GetFirstLocation(), Comparer<Location>.Create(compilation.CompareSourceLocations))];

    /// <summary>
    /// Файлы наследников, которых касается изменение члена: он добавил обязанность, сам реализует интерфейс наследника
    /// или участвует в проверке CLS, где имена сравниваются без учёта регистра.
    /// </summary>
    private HashSet<SyntaxTree> Heirs(Surface surface)
    {
        var files = new HashSet<SyntaxTree>();
        if (surface.Obliging.Count == 0 && surface.Inherited.Count == 0)
            return files;
        var isCompliant = root.Compilation.Assembly.GetAttributes().Any(a => a.AttributeClass?.Name == "CLSCompliantAttribute");
        foreach (var type in Surface.TopLevel(root.Compilation))
            Visit(type);
        return files;

        void Visit(NamedTypeSymbol type)
        {
            foreach (var nested in type.GetTypeMembers())
                Visit(nested);
            var names = new HashSet<string>(StringComparer.Ordinal);
            var isObliged = false;
            for (var parent = type.BaseTypeNoUseSiteDiagnostics; parent is not null; parent = parent.BaseTypeNoUseSiteDiagnostics)
                Note(parent);
            var interfaces = type.AllInterfacesNoUseSiteDiagnostics;
            foreach (var parent in interfaces)
                Note(parent);
            if (isObliged || names.Count > 0 && (isCompliant || interfaces.Any(i => names.Any(name => !i.GetMembers(name).IsEmpty))))
                files.UnionWith(Surface.Files(type));

            void Note(NamedTypeSymbol parent)
            {
                var key = FileTrace.Key(parent.OriginalDefinition);
                isObliged |= surface.Obliging.Contains(key);
                if (surface.Inherited.TryGetValue(key, out var changed))
                    names.UnionWith(changed);
            }
        }
    }

    /// <summary>
    /// Разница версий зависимостей. В <paramref name="outside"/> прежние типы изменённых сборок и тех, что на них ссылаются:
    /// тип, который изменился, приходит и через нетронутый член его же сборки.
    /// </summary>
    private bool AddReferences(CSharpCompilation compilation, Surface surface, out IEnumerable<NamedTypeSymbol> outside)
    {
        outside = [];
        var before = Assemblies(root.Compilation);
        var after = Assemblies(compilation);
        if (before is null || after is null || root.Compilation.Assembly.CorLibrary != compilation.Assembly.CorLibrary)
            return false;
        var changed = before.Keys.Union(after.Keys, StringComparer.OrdinalIgnoreCase)
            .Select(name => (Name: name, From: before.GetValueOrDefault(name) as PEAssemblySymbol, To: after.GetValueOrDefault(name) as PEAssemblySymbol))
            .Where(pair => !ReferenceEquals(before.GetValueOrDefault(pair.Name), after.GetValueOrDefault(pair.Name)))
            .ToLookup(pair => pair.From is null || pair.To is null || !ReferenceEquals(pair.From.Assembly, pair.To.Assembly));
        var replaced = changed[true].Select(pair => pair.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Сравнение загружает все символы сборок. Чтобы они не остались ни у корня, ни у worktree, сравниваются отдельные копии.
        var old = new Lazy<Dictionary<string, AssemblySymbol>>(() => Assemblies(Throwaway(root.Compilation, replaced))!);
        var current = new Lazy<Dictionary<string, AssemblySymbol>>(() => Assemblies(Throwaway(compilation, replaced))!);
        foreach (var (name, from, to) in changed[true])
        {
            surface.Add(AssemblySurfaces.Get(
                name, from?.Assembly, to?.Assembly, () => Surface.Compare(old.Value.GetValueOrDefault(name), current.Value.GetValueOrDefault(name))));
        }
        outside = before.Keys.Intersect(changed.SelectMany(group => group).Select(pair => pair.Name), StringComparer.OrdinalIgnoreCase)
            .SelectMany(name => Surface.TopLevel(old.Value[name].Modules[0].GlobalNamespace));
        return true;

        static CSharpCompilation Throwaway(CSharpCompilation compilation, HashSet<string> replaced) => CSharpCompilation.Create(
            "sfah-compare", references: compilation.ExternalReferences.Select(reference =>
                compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol assembly && replaced.Contains(assembly.Name)
                && reference is PortableExecutableReference { Properties: var properties } file && file.GetMetadataNoCopy() is AssemblyMetadata metadata
                    ? metadata.CopyWithoutSharingCachedSymbols().GetReference(aliases: properties.Aliases, embedInteropTypes: properties.EmbedInteropTypes)
                    : reference), options: compilation.Options.WithOutputKind(OutputKind.DynamicallyLinkedLibrary));

        // Несколько сборок с одним именем различает только псевдоним, такое не разбираем.
        static Dictionary<string, AssemblySymbol>? Assemblies(CSharpCompilation compilation)
        {
            var result = new Dictionary<string, AssemblySymbol>(StringComparer.OrdinalIgnoreCase);
            return compilation.SourceModule.ReferencedAssemblySymbols.All(a => a.Modules.Length == 1 && result.TryAdd(a.Name, a)) ? result : null;
        }
    }

    /// <summary>CS3005 сравнивает имена соседних типов без учёта регистра и видит только заново объявленные.</summary>
    private static bool DiffersOnlyInCase(CSharpCompilation compilation) =>
        Surface.TopLevel(compilation).Select(type => type.ContainingNamespace.ToDisplayString() + "." + type.Name).Distinct(StringComparer.Ordinal)
            .GroupBy(name => name, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1);

    private static bool HasStatements(SyntaxTree tree) =>
        ((CompilationUnitSyntax)tree.GetRoot()).Members.Any(SyntaxKind.GlobalStatement);

    /// <summary>Общие using и атрибуты сборки действуют на весь проект.</summary>
    private static bool HasGlobals(SyntaxTree tree) => Globals(tree).Any();

    private static IEnumerable<string> Globals(SyntaxTree tree)
    {
        var unit = (CompilationUnitSyntax)tree.GetRoot();
        return unit.Usings.Where(IsGlobal).Select(u => u.ToString()).Concat(unit.AttributeLists.Select(a => a.ToString()));
    }

    private static bool IsGlobal(UsingDirectiveSyntax directive) => directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword);

    /// <summary>По умолчанию подсказка о лишнем using скрыта и csc её не печатает.</summary>
    private bool ReportsImports()
    {
        const string Id = "CS8019";
        var severity = ReportDiagnostic.Default;
        return next.Options.SpecificDiagnosticOptions.TryGetValue(Id, out severity) && IsVisible(severity)
            || next.Options.SyntaxTreeOptionsProvider is { } provider
                && (provider.TryGetGlobalDiagnosticValue(Id, cancellationToken, out severity) && IsVisible(severity)
                    || next.SyntaxTrees.Any(tree => provider.TryGetDiagnosticValue(tree, Id, cancellationToken, out severity) && IsVisible(severity)));

        static bool IsVisible(ReportDiagnostic severity) => severity is ReportDiagnostic.Error or ReportDiagnostic.Warn or ReportDiagnostic.Info;
    }

    private bool SameGlobals() =>
        root.Compilation.SyntaxTrees.Where(tree => !_shared.Contains(tree)).SelectMany(Globals)
            .SequenceEqual(next.SyntaxTrees.Where(tree => !_shared.Contains(tree)).SelectMany(Globals));

    private bool _grown;

    /// <summary>null, если диагностики корня нельзя соединить с новыми. Если для этого достаточно добавить файлы, поднят <see cref="_grown"/>.</summary>
    private ProjectCheck? Bind(CSharpCompilation compilation, ImmutableArray<Diagnostic> parsed, bool isSame)
    {
        var trace = new CheckTrace { IsPartial = true };
        compilation.CheckTrace = trace;
        var fresh = ProjectCheck.Collect(compilation, CompilationStage.Declare, cancellationToken);
        if (Join(compilation, root.Raw.Declared, fresh) is not { } found)
            return null;
        var repeated = compilation.SyntaxTrees.Count(tree => !_shared.Contains(tree));
        if (found.Any(d => d.Severity == DiagnosticSeverity.Error))
            return Finish(RawDiagnostics.Empty with { Parsed = parsed, Declared = found }, hasReference: false);
        declared?.Invoke(new ProjectCheck(compilation, RawDiagnostics.Empty with { Parsed = parsed, Declared = found }, repeated, isSame && impact == Impact.Report));

        var bag = ProjectCheck.NewBag();
        bag.AddRange(compilation.GetEntryPointAndDiagnostics(cancellationToken).Diagnostics.Diagnostics);
        ProjectCheck.Bind(compilation, filter: static _ => true, bag, cancellationToken);
        if (!AddUnusedFields(compilation, trace, bag))
        {
            bag.Free();
            _grown = true;
            return null;
        }
        if (Join(compilation, root.Raw.Bodies, ProjectCheck.Free(bag)) is not { } bodies)
            return null;

        var comments = ProjectCheck.NewBag();
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (!_shared.Contains(tree))
                DocumentationCommentCompiler.WriteDocumentationCommentXml(compilation, null, null, comments, cancellationToken, filterTree: tree);
        }
        if (Join(compilation, root.Raw.Documentation, ProjectCheck.Free(comments)) is not { } documentation)
            return null;
        // Использование using в нетронутых файлах эта компиляция не видит, там решает корень.
        var imports = root.Raw.Imports.WhereAsArray(IsShared)
            .AddRange(ProjectCheck.CollectImports(compilation, cancellationToken).WhereAsArray(d => !IsShared(d)));
        return Finish(new RawDiagnostics(parsed, found, bodies, imports, documentation), hasReference: true);

        ProjectCheck Finish(RawDiagnostics raw, bool hasReference)
        {
            compilation.CheckTrace = null;
            return new ProjectCheck(compilation, raw, repeated, hasReference && isSame && impact == Impact.Report);
        }
    }

    private bool IsShared(Diagnostic diagnostic) => diagnostic.Location.SourceTree is { } tree && _shared.Contains(tree);

    /// <summary>
    /// Диагностики нетронутых файлов берутся у корня, остальные — новые. Диагностика без места могла относиться к любому файлу:
    /// если новая проверка её не повторила, судить о ней нельзя.
    /// </summary>
    private ImmutableArray<Diagnostic>? Join(CSharpCompilation compilation, ImmutableArray<Diagnostic> known, ImmutableArray<Diagnostic> fresh)
    {
        var kept = known.WhereAsArray(IsShared);
        var located = kept.Where(NamesPlace).Select(d => d.Location.SourceTree!).ToList();
        if (located.Count > 0)
        {
            _shared.ExceptWith(located);
            _grown = true;
            return null;
        }
        var unplaced = known.WhereAsArray(d => d.Location.SourceTree is null);
        var found = fresh.Where(d => d.Location.SourceTree is null).Select(d => d.ToString()).ToHashSet(StringComparer.Ordinal);
        var lost = unplaced.WhereAsArray(d => !found.Contains(d.ToString()));
        if (IsVisible(compilation, lost))
            return null;

        // Новая диагностика в нетронутом файле значит, что файл всё-таки зависел от отличий.
        var strangers = fresh.WhereAsArray(IsShared);
        if (!strangers.IsEmpty)
        {
            var expected = kept.Select(d => d.ToString()).ToHashSet(StringComparer.Ordinal);
            var files = strangers.Where(d => !expected.Contains(d.ToString())).Select(d => d.Location.SourceTree!).ToList();
            if (files.Count > 0)
            {
                _shared.ExceptWith(files);
                _grown = true;
                return null;
            }
        }
        return [.. kept, .. lost, .. fresh.Where(d => !IsShared(d))];
    }

    /// <summary>
    /// Одинаковые имена сообщение различает местом: строкой объявления или файлом сборки. Место могло сдвинуться, хотя объявление прежнее.
    /// </summary>
    private bool NamesPlace(Diagnostic diagnostic)
    {
        var text = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        return text.Contains('[' + Worker.RoslynCompiler.BuiltRoot, StringComparison.Ordinal) || _gone.Value.Any(path => text.Contains(path, StringComparison.Ordinal));
    }

    /// <summary>Файлы сборок, на которые ссылался корень, а worktree уже нет.</summary>
    private readonly Lazy<string[]> _gone = new(() => [.. Files(root.Compilation).Except(Files(next), StringComparer.Ordinal)]);

    private static IEnumerable<string> Files(CSharpCompilation compilation) =>
        compilation.ExternalReferences.OfType<PortableExecutableReference>().Select(reference => reference.FilePath).OfType<string>();

    private bool IsVisible(CSharpCompilation compilation, ImmutableArray<Diagnostic> diagnostics)
    {
        if (diagnostics.IsEmpty)
            return false;
        var bag = DiagnosticBag.GetInstance();
        compilation.FilterAndAppendDiagnostics(bag, diagnostics, exclude: null, cancellationToken);
        return !bag.ToReadOnlyAndFree().IsEmpty;
    }

    /// <summary>
    /// Предупреждения о неиспользуемых полях зависят от всех обращений в проекте. Если отличия изменили судьбу поля
    /// из нетронутого файла, этот файл тоже проверяется заново, тогда результат false.
    /// </summary>
    private bool AddUnusedFields(CSharpCompilation compilation, CheckTrace trace, Microsoft.CodeAnalysis.CSharp.BindingDiagnosticBag bodies)
    {
        var elsewhere = new FileTrace();
        elsewhere.AddFields(root.Declarations);
        var before = new FileTrace();
        foreach (var (tree, file) in root.Traces)
            (_shared.Contains(tree) ? elsewhere : before).AddFields(file);
        var after = new FileTrace();
        foreach (var file in FileTrace.ByFile(trace).Values)
            after.AddFields(file);

        var owners = new HashSet<SyntaxTree>();
        foreach (var key in before.Fields.Keys.Union(after.Fields.Keys))
        {
            var (old, current, rest) = (before.Fields.GetValueOrDefault(key), after.Fields.GetValueOrDefault(key), elsewhere.Fields.GetValueOrDefault(key));
            if ((old.Owner ?? current.Owner) is { } owner && _shared.Contains(owner)
                && ((old.Read || rest.Read) != (current.Read || rest.Read) || (old.Written || rest.Written) != (current.Written || rest.Written)))
                owners.Add(owner);
        }
        if (owners.Count > 0)
        {
            _shared.ExceptWith(owners);
            return false;
        }

        var types = new HashSet<SourceMemberContainerTypeSymbol>();
        foreach (var type in Declared(compilation))
            AddNested(type);
        var assembly = (SourceAssemblySymbol)compilation.Assembly;
        assembly.LimitUnusedFields(types, field =>
        {
            var access = elsewhere.Fields.GetValueOrDefault(FileTrace.Key(field));
            return (access.Read, access.Written);
        });
        bodies.AddRange(assembly.GetUnusedFieldWarnings(cancellationToken));
        return true;

        void AddNested(SourceMemberContainerTypeSymbol type)
        {
            types.Add(type);
            foreach (var nested in type.GetTypeMembers().OfType<SourceMemberContainerTypeSymbol>())
                AddNested(nested);
        }
    }
}
