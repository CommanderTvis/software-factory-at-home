using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Linq;
using System.Resources;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Rules;

internal static class Rule
{
    public static DiagnosticDescriptor Of(string id, string message, params string[] tags) =>
        new(id, id, message, "Tests", DiagnosticSeverity.Warning, isEnabledByDefault: true, customTags: tags);
}

/// <summary>Смотрит только на синтаксис: имя типа должно начинаться с заглавной буквы.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TypeNames : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Lower = Rule.Of("XX0001", "type '{0}' starts with a lower-case letter");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Lower);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(static node =>
        {
            var name = ((ClassDeclarationSyntax)node.Node).Identifier;
            if (char.IsLower(name.ValueText[0]))
                node.ReportDiagnostic(Diagnostic.Create(Lower, name.GetLocation(), name.ValueText));
        }, SyntaxKind.ClassDeclaration);
    }
}

/// <summary>Спрашивает символ из другого файла: вызов метода с атрибутом Slow.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SlowCalls : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Slow = Rule.Of(
        "XX0002", new ResourceManager("Rules.Messages", typeof(SlowCalls).Assembly).GetString("Slow")!);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Slow);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(static node =>
        {
            var method = node.SemanticModel.GetSymbolInfo(node.Node, node.CancellationToken).Symbol;
            if (method is not null && method.GetAttributes().Any(a => a.AttributeClass?.Name == "SlowAttribute"))
                node.ReportDiagnostic(Diagnostic.Create(Slow, node.Node.GetLocation(), method.Name));
        }, SyntaxKind.InvocationExpression);
    }
}

/// <summary>Сообщает в конце компиляции: одна и та же строка в двух местах проекта.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RepeatedText : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Repeated = Rule.Of("XX0003", "text '{0}' is repeated", WellKnownDiagnosticTags.CompilationEnd);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Repeated);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            var texts = new ConcurrentBag<SyntaxToken>();
            start.RegisterSyntaxNodeAction(node => texts.Add(((LiteralExpressionSyntax)node.Node).Token), SyntaxKind.StringLiteralExpression);
            start.RegisterCompilationEndAction(end =>
            {
                foreach (var group in texts.GroupBy(token => token.ValueText).Where(group => group.Count() > 1))
                {
                    var last = group.OrderBy(token => token.SyntaxTree!.FilePath, System.StringComparer.Ordinal).ThenBy(token => token.SpanStart).Last();
                    end.ReportDiagnostic(Diagnostic.Create(Repeated, last.GetLocation(), group.Key));
                }
            });
        });
    }
}

/// <summary>Отключает XX0001 для типов, имя которых начинается с legacy.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class LegacyNames : DiagnosticSuppressor
{
    private static readonly SuppressionDescriptor Legacy = new("XXS001", "XX0001", "legacy names stay");

    public override ImmutableArray<SuppressionDescriptor> SupportedSuppressions => ImmutableArray.Create(Legacy);

    public override void ReportSuppressions(SuppressionAnalysisContext context)
    {
        foreach (var diagnostic in context.ReportedDiagnostics)
        {
            if (diagnostic.GetMessage().StartsWith("type 'legacy", System.StringComparison.Ordinal))
                context.ReportSuppression(Suppression.Create(Legacy, diagnostic));
        }
    }
}
