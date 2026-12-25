using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Emit;
using Microsoft.CodeAnalysis.Emit;
using BindingDiagnosticBag = Microsoft.CodeAnalysis.CSharp.BindingDiagnosticBag;
using Symbol = Microsoft.CodeAnalysis.CSharp.Symbol;

namespace Sfah.Reuse;

/// <summary>Диагностики по стадиям csc до фильтрации по настройкам. Стадия после ошибки может быть пустой: csc до неё не доходит.</summary>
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
    /// ошибки объявлений — ошибки в телах, любая ошибка — предупреждения документации и лишние using. Скрытые диагностики csc не печатает.
    /// </summary>
    public ImmutableArray<Diagnostic> Report(CancellationToken cancellationToken = default)
    {
        var bag = DiagnosticBag.GetInstance();
        Compilation.FilterAndAppendDiagnostics(bag, Raw.Parsed, exclude: null, cancellationToken);
        if (!HasErrors(bag))
        {
            Compilation.FilterAndAppendDiagnostics(bag, Raw.Declared, exclude: null, cancellationToken);
            if (!HasErrors(bag))
                Compilation.FilterAndAppendDiagnostics(bag, Raw.Bodies, exclude: null, cancellationToken);
            if (!HasErrors(bag))
            {
                Compilation.FilterAndAppendDiagnostics(bag, Raw.Imports, exclude: null, cancellationToken);
                Compilation.FilterAndAppendDiagnostics(bag, Raw.Documentation, exclude: null, cancellationToken);
            }
        }
        return bag.ToReadOnlyAndFree().WhereAsArray(d => d.Severity != DiagnosticSeverity.Hidden);
    }

    /// <summary>
    /// Ссылочная сборка. Символы корня для выпуска не годятся, поэтому работает временная компиляция без наложения: после вызова
    /// её никто не держит. При <see cref="SameReference"/> вызывать не нужно, подходит сборка корня.
    /// </summary>
    public byte[]? EmitReference(CancellationToken cancellationToken = default)
    {
        using var stream = new MemoryStream();
        var emitted = Compilation.Clone().Emit(
            stream, options: new EmitOptions(metadataOnly: true, includePrivateMembers: false), cancellationToken: cancellationToken);
        return emitted.Success ? stream.ToArray() : null;
    }

    private static bool HasErrors(DiagnosticBag bag) =>
        bag.AsEnumerableWithoutResolution().Any(d => d.Severity == DiagnosticSeverity.Error && !d.IsSuppressed);

    protected internal static ImmutableArray<Diagnostic> Collect(CSharpCompilation compilation, CompilationStage stage, CancellationToken cancellationToken)
    {
        var bag = NewBag();
        compilation.GetDiagnosticsWithoutSeverityFiltering(stage, includeEarlierStages: false, bag, symbolFilter: null, cancellationToken);
        return Free(bag);
    }

    /// <param name="filter">null — весь проект вместе с точкой входа и неиспользуемыми полями.</param>
    protected internal static void Bind(CSharpCompilation compilation, Predicate<Symbol>? filter, BindingDiagnosticBag bodies, CancellationToken cancellationToken)
    {
        var module = (PEModuleBuilder?)compilation.CreateModuleBuilder(
            EmitOptions.Default, debugEntryPoint: null, sourceLinkStream: null, embeddedTexts: null, manifestResources: null,
            testData: null, bodies.DiagnosticBag!, cancellationToken);
        if (module is null)
            return;
        MethodCompiler.CompileMethodBodies(
            compilation, module, emittingPdb: false, hasDeclarationErrors: false, emitMethodBodies: false, bodies, filterOpt: filter, cancellationToken);
        module.CompilationFinished();
    }

    protected internal static ImmutableArray<Diagnostic> CollectImports(CSharpCompilation compilation, CancellationToken cancellationToken)
    {
        var bag = NewBag();
        compilation.ReportUnusedImports(filterTree: null, bag, cancellationToken);
        return Free(bag);
    }

    protected internal static BindingDiagnosticBag NewBag() => BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);

    protected internal static ImmutableArray<Diagnostic> Free(BindingDiagnosticBag bag)
    {
        // Обращение к Info решает отложенную диагностику. Большинство таких (проверка на устаревший тип) оказывается пустыми.
        var result = bag.DiagnosticBag!.ToReadOnly().WhereAsArray(d => d is not DiagnosticWithInfo { Info.Code: (int)ErrorCode.Void });
        bag.Free();
        return result;
    }
}
