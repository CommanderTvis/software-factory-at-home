using System.Collections.Immutable;
using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Emit;
using Microsoft.CodeAnalysis.Emit;
using BindingDiagnosticBag = Microsoft.CodeAnalysis.CSharp.BindingDiagnosticBag;

namespace Sfah.Reuse.Meter;

/// <summary>Полная проверка компиляции: те же стадии, что у воркера. Диагностики хранятся до фильтрации.</summary>
internal sealed record Checked(
    CSharpCompilation Compilation, ImmutableArray<Diagnostic> Parsed, ImmutableArray<Diagnostic> Declared, ImmutableArray<Diagnostic> Bodies,
    ImmutableArray<Diagnostic> Documentation, CheckTrace Trace, TimeSpan Elapsed)
{
    public static Checked Run(CSharpCompilation compilation)
    {
        var clock = Stopwatch.StartNew();
        var trace = new CheckTrace();
        compilation.CheckTrace = trace;
        var parsed = Raw(compilation, CompilationStage.Parse);
        var declared = Raw(compilation, CompilationStage.Declare);
        var bodies = Bind(compilation, filter: null);
        var documentation = BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);
        DocumentationCommentCompiler.WriteDocumentationCommentXml(compilation, null, null, documentation, default);
        return new Checked(compilation, parsed, declared, bodies, Free(documentation), trace, clock.Elapsed);
    }

    public static ImmutableArray<Diagnostic> Raw(CSharpCompilation compilation, CompilationStage stage)
    {
        var bag = BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);
        compilation.GetDiagnosticsWithoutSeverityFiltering(stage, includeEarlierStages: false, bag, symbolFilter: null, default);
        return Free(bag);
    }

    public static ImmutableArray<Diagnostic> Bind(CSharpCompilation compilation, Predicate<Microsoft.CodeAnalysis.CSharp.Symbol>? filter)
    {
        var bodies = BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);
        var module = (PEModuleBuilder?)compilation.CreateModuleBuilder(
            EmitOptions.Default, debugEntryPoint: null, sourceLinkStream: null, embeddedTexts: null, manifestResources: null,
            testData: null, bodies.DiagnosticBag!, default);
        if (module is not null)
        {
            MethodCompiler.CompileMethodBodies(
                compilation, module, emittingPdb: false, hasDeclarationErrors: false, emitMethodBodies: false, bodies, filterOpt: filter, default);
            module.CompilationFinished();
        }
        return Free(bodies);
    }

    public static ImmutableArray<Diagnostic> Free(BindingDiagnosticBag bag)
    {
        var result = bag.DiagnosticBag!.ToReadOnly();
        bag.Free();
        return result;
    }

    /// <summary>Строки диагностик после фильтрации. По ним сравниваются две проверки.</summary>
    public string[] Report() => Report(Compilation, [.. Parsed, .. Declared, .. Bodies, .. Documentation]);

    public static string[] Report(CSharpCompilation compilation, ImmutableArray<Diagnostic> raw)
    {
        var bag = DiagnosticBag.GetInstance();
        compilation.FilterAndAppendDiagnostics(bag, raw, exclude: null, default);
        return [.. bag.ToReadOnlyAndFree().Select(d => d.ToString()).Distinct().Order(StringComparer.Ordinal)];
    }
}
