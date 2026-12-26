using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace App.Analyzers;

/// <summary>An empty catch hides errors: warning APP001. A method called Forbidden is an error: APP002.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NoEmptyCatch : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor s_empty = new("APP001", "Empty catch", "This catch hides an error", "App", DiagnosticSeverity.Warning, true);
    private static readonly DiagnosticDescriptor s_forbidden = new("APP002", "Forbidden name", "The name {0} is forbidden", "App", DiagnosticSeverity.Error, true);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [s_empty, s_forbidden];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterSyntaxNodeAction(node =>
        {
            if (((CatchClauseSyntax)node.Node).Block.Statements.Count == 0)
                node.ReportDiagnostic(Diagnostic.Create(s_empty, node.Node.GetLocation()));
        }, SyntaxKind.CatchClause);
        context.RegisterSymbolAction(symbol =>
        {
            if (symbol.Symbol.Name == "Forbidden")
                symbol.ReportDiagnostic(Diagnostic.Create(s_forbidden, symbol.Symbol.Locations[0], symbol.Symbol.Name));
        }, SymbolKind.Method);
    }
}
