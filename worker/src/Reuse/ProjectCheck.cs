using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Emit;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using BindingDiagnosticBag = Microsoft.CodeAnalysis.CSharp.BindingDiagnosticBag;
using Symbol = Microsoft.CodeAnalysis.CSharp.Symbol;

namespace Sfah.Reuse;

/// <summary>
/// Диагностики по стадиям csc до фильтрации по настройкам. Стадия после ошибки пустая: csc до неё не доходит. Две последние
/// не заданы, если проверка не станет корнем: они нужны только коду без ошибок и считаются при выводе.
/// </summary>
internal sealed record RawDiagnostics(
    ImmutableArray<Diagnostic> Parsed, ImmutableArray<Diagnostic> Declared, ImmutableArray<Diagnostic> Bodies,
    ImmutableArray<Diagnostic> Imports, ImmutableArray<Diagnostic> Documentation)
{
    public static readonly RawDiagnostics Empty = new([], [], [], [], []);
}

/// <summary>Проверенный проект.</summary>
/// <param name="Compilation">Компиляция с настройками проекта. Символы нетронутых файлов могут принадлежать корню.</param>
/// <param name="Repeated">Сколько файлов связано заново.</param>
/// <param name="SameReference">Ссылочная сборка не отличается от сборки корня.</param>
internal record ProjectCheck(CSharpCompilation Compilation, RawDiagnostics Raw, int Repeated, bool SameReference)
{
    /// <summary>Почему проект проверен целиком, а не по корню.</summary>
    public string? Refusal { get; init; }

    /// <summary>
    /// То, что сообщил бы csc: фильтр по настройкам компиляции и правила остановки. Ошибки разбора скрывают ошибки объявлений,
    /// ошибки объявлений — ошибки в телах, любая ошибка — предупреждения документации и лишние using. Предупреждение, ставшее ошибкой,
    /// следующую стадию не отменяет.
    /// </summary>
    /// <param name="early">Диагностики настроек анализаторов: csc сообщает их вместе с ошибками разбора.</param>
    /// <param name="generated">Файлы, созданные генераторами. Об ошибках разбора в них csc узнаёт только перед выпуском сборки.</param>
    /// <param name="outside">Диагностики генераторов.</param>
    /// <param name="suppress">Подавители из анализаторов. Их решение может превратить ошибку в тишину.</param>
    public ImmutableArray<Diagnostic> Report(
        ImmutableArray<Diagnostic> early = default, IReadOnlySet<string>? generated = null, ImmutableArray<Diagnostic> outside = default,
        Action<DiagnosticBag>? suppress = null, CancellationToken cancellationToken = default)
    {
        bool IsGenerated(Diagnostic diagnostic) => generated is not null && diagnostic.Location.SourceTree is { } tree && generated.Contains(tree.FilePath);

        var bag = DiagnosticBag.GetInstance();
        bag.AddRange(early.NullToEmpty());
        Add(Raw.Parsed.WhereAsArray(d => !IsGenerated(d)));
        if (!CommonCompiler.HasUnsuppressableErrors(bag))
        {
            bag.AddRange(outside.NullToEmpty());
            Add(Raw.Declared);
            if (!CommonCompiler.HasUnsuppressableErrors(bag))
            {
                Add(Raw.Parsed.WhereAsArray(IsGenerated));
                Add(Raw.Bodies);
                suppress?.Invoke(bag);
                if (CommonCompiler.HasUnsuppressedErrors(bag))
                    return Visible();
                Add(Raw.Documentation.IsDefault ? CollectDocumentation(Compilation, cancellationToken) : Raw.Documentation);
                Add(Raw.Imports.IsDefault ? CollectImports(Compilation, cancellationToken) : Raw.Imports);
            }
        }
        suppress?.Invoke(bag);
        return Visible();

        // Скрытые диагностики csc не печатает.
        ImmutableArray<Diagnostic> Visible() => bag.ToReadOnlyAndFree().WhereAsArray(d => d.Severity != DiagnosticSeverity.Hidden);

        void Add(ImmutableArray<Diagnostic> raw) => Compilation.FilterAndAppendDiagnostics(bag, raw, exclude: null, cancellationToken);
    }

    /// <summary>
    /// Запишет ли компилятор ссылочную сборку. Ей мешает и предупреждение, ставшее ошибкой, а настройки у корня и worktree разные.
    /// </summary>
    public bool CanEmitReference(CancellationToken cancellationToken = default)
    {
        var bag = DiagnosticBag.GetInstance();
        var isClean = Compilation.FilterAndAppendDiagnostics(bag, Raw.Parsed.AddRange(Raw.Declared), exclude: null, cancellationToken);
        bag.Free();
        return isClean;
    }

    /// <summary>
    /// Ссылочная сборка. Символы корня для выпуска не годятся, поэтому работает временная компиляция без наложения: после вызова
    /// её никто не держит. При <see cref="SameReference"/> вызывать не нужно, подходит сборка корня.
    /// </summary>
    public virtual byte[]? EmitReference(CancellationToken cancellationToken = default) => EmitReference(Compilation.Clone(), cancellationToken);

    public static byte[]? EmitReference(CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        var emitted = WithoutFileTypes(compilation).Emit(
            stream, options: new EmitOptions(metadataOnly: true, includePrivateMembers: false), cancellationToken: cancellationToken);
        return emitted.Success ? stream.ToArray() : null;
    }

    /// <summary>
    /// Типы с модификатором file другим сборкам не видны, а генераторы дают им случайные имена, и каждая проверка меняла бы ссылочную
    /// сборку. Файл, где других типов нет, заменяется заглушкой: видны остаются только его пространства имён.
    /// </summary>
    private static CSharpCompilation WithoutFileTypes(CSharpCompilation compilation)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            var unit = (CompilationUnitSyntax)tree.GetRoot();
            var spaces = new SortedSet<string>(StringComparer.Ordinal);
            if (unit.AttributeLists.Count > 0 || unit.Usings.Any(directive => directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))
                || !AreFileTypes(unit.Members, "", spaces) || spaces.Count == 0)
                continue;
            var stub = string.Concat(spaces.Select(name => name.Length > 0 ? $"namespace {name} {{ file static class Hidden {{ }} }}\n" : "file static class Hidden { }\n"));
            compilation = compilation.ReplaceSyntaxTree(tree, tree.WithChangedText(SourceText.From(stub, tree.Encoding, tree.GetText().ChecksumAlgorithm)));
        }
        return compilation;

        static bool AreFileTypes(SyntaxList<MemberDeclarationSyntax> members, string space, SortedSet<string> spaces)
        {
            foreach (var member in members)
            {
                if (member is BaseNamespaceDeclarationSyntax inner)
                {
                    if (!AreFileTypes(inner.Members, space.Length > 0 ? $"{space}.{inner.Name}" : inner.Name.ToString(), spaces))
                        return false;
                }
                else if (member is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax && member.Modifiers.Any(SyntaxKind.FileKeyword))
                {
                    spaces.Add(space);
                }
                else
                {
                    return false;
                }
            }
            return true;
        }
    }

    internal static bool HasErrors(ImmutableArray<Diagnostic> raw) => raw.Any(d => d.Severity == DiagnosticSeverity.Error);

    internal static ImmutableArray<Diagnostic> Collect(CSharpCompilation compilation, CompilationStage stage, CancellationToken cancellationToken)
    {
        var bag = NewBag();
        compilation.GetDiagnosticsWithoutSeverityFiltering(stage, includeEarlierStages: false, bag, symbolFilter: null, cancellationToken);
        return Free(bag);
    }

    /// <param name="filter">null — весь проект вместе с точкой входа и неиспользуемыми полями.</param>
    /// <param name="isBroken">В созданных файлах есть ошибки разбора: тела связываются, но не понижаются, как у csc.</param>
    internal static void Bind(
        CSharpCompilation compilation, Predicate<Symbol>? filter, BindingDiagnosticBag bodies, CancellationToken cancellationToken, bool isBroken = false)
    {
        var module = (PEModuleBuilder?)compilation.CreateModuleBuilder(
            EmitOptions.Default, debugEntryPoint: null, sourceLinkStream: null, embeddedTexts: null, manifestResources: null,
            testData: null, bodies.DiagnosticBag!, cancellationToken);
        if (module is null)
            return;
        MethodCompiler.CompileMethodBodies(
            compilation, module, emittingPdb: false, hasDeclarationErrors: isBroken, emitMethodBodies: false, bodies, filterOpt: filter, cancellationToken);
        module.CompilationFinished();
    }

    internal static ImmutableArray<Diagnostic> CollectImports(CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        var bag = NewBag();
        compilation.ReportUnusedImports(filterTree: null, bag, cancellationToken);
        return Free(bag);
    }

    internal static ImmutableArray<Diagnostic> CollectDocumentation(CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        var bag = NewBag();
        DocumentationCommentCompiler.WriteDocumentationCommentXml(compilation, null, null, bag, cancellationToken);
        return Free(bag);
    }

    internal static BindingDiagnosticBag NewBag() => BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);

    internal static ImmutableArray<Diagnostic> Free(BindingDiagnosticBag bag)
    {
        // Обращение к Info решает отложенную диагностику. Большинство таких (проверка на устаревший тип) оказывается пустыми.
        var result = bag.DiagnosticBag!.ToReadOnly().WhereAsArray(d => d is not DiagnosticWithInfo { Info.Code: (int)ErrorCode.Void });
        bag.Free();
        return result;
    }
}
