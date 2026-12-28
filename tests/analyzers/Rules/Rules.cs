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

/// <summary>Читает тело вызванного метода, где бы оно ни лежало. Прочитанное дерево помнит, как и многие настоящие анализаторы.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ThrowingCalls : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Throws = Rule.Of("XX0004", "'{0}' throws");
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SyntaxTree, ImmutableHashSet<string>> Known = new();

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Throws);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(static operation =>
        {
            var method = ((Microsoft.CodeAnalysis.Operations.IInvocationOperation)operation.Operation).TargetMethod;
            foreach (var part in method.DeclaringSyntaxReferences)
            {
                if (Known.GetValue(part.SyntaxTree, Throwing).Contains(method.Name))
                    operation.ReportDiagnostic(Diagnostic.Create(Throws, operation.Operation.Syntax.GetLocation(), method.Name));
            }
        }, OperationKind.Invocation);
    }

    private static ImmutableHashSet<string> Throwing(SyntaxTree tree) => tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
        .Where(method => method.DescendantNodes().Any(node => node is ThrowExpressionSyntax or ThrowStatementSyntax)).Select(method => method.Identifier.ValueText).ToImmutableHashSet();
}

/// <summary>Называет строку, где объявлен базовый тип: она сдвигается от правки в чужом файле.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class BaseLines : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Base = Rule.Of("XX0005", "base of '{0}' is on line {1}");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Base);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(static symbol =>
        {
            if (symbol.Symbol is INamedTypeSymbol { BaseType: { } parent } && parent.Locations[0] is { IsInSource: true } place)
                symbol.ReportDiagnostic(Diagnostic.Create(Base, symbol.Symbol.Locations[0], symbol.Symbol.Name, place.GetLineSpan().StartLinePosition.Line + 1));
        }, SymbolKind.NamedType);
    }
}

/// <summary>Приватное поле, которого нет ни в одной части типа.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UnusedFields : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Unused = Rule.Of("XX0006", "field '{0}' is not used in any part");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Unused);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolStartAction(static start =>
        {
            var used = new ConcurrentDictionary<ISymbol, bool>(SymbolEqualityComparer.Default);
            start.RegisterOperationAction(operation => used[((Microsoft.CodeAnalysis.Operations.IFieldReferenceOperation)operation.Operation).Field] = true, OperationKind.FieldReference);
            start.RegisterSymbolEndAction(end =>
            {
                foreach (var field in ((INamedTypeSymbol)end.Symbol).GetMembers().OfType<IFieldSymbol>())
                {
                    if (field is { DeclaredAccessibility: Accessibility.Private, IsImplicitlyDeclared: false } && !used.ContainsKey(field))
                        end.ReportDiagnostic(Diagnostic.Create(Unused, field.Locations[0], field.Name));
                }
            });
        }, SymbolKind.NamedType);
    }
}

/// <summary>Итог по одним символам: тела для него ничего не меняют, а место сообщения сдвигают.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ManyTypes : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Many = Rule.Of("XX0007", "{0} types, the last is '{1}'", WellKnownDiagnosticTags.CompilationEnd);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Many);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            var types = new ConcurrentBag<ISymbol>();
            start.RegisterSymbolAction(symbol => types.Add(symbol.Symbol), SymbolKind.NamedType);
            start.RegisterCompilationEndAction(end =>
            {
                if (types.Count > 5)
                {
                    var last = types.OrderBy(type => type.Name, System.StringComparer.Ordinal).Last();
                    end.ReportDiagnostic(Diagnostic.Create(Many, last.Locations[0], types.Count, last.Name));
                }
            });
        });
    }
}

/// <summary>Падает на методе Crash: csc сообщает об этом предупреждением AD0001 и продолжает.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class Crashes : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Never = Rule.Of("XX0008", "never");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Never);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterSyntaxNodeAction(static node =>
        {
            if (((IdentifierNameSyntax)node.Node).Identifier.ValueText == "Crash")
                throw new System.InvalidOperationException("crashed");
        }, SyntaxKind.IdentifierName);
    }
}

/// <summary>Смотрит на пространство имён, которое объявлено в нескольких файлах.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SpaceNames : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Lower = Rule.Of("XX0009", "namespace '{0}' starts with a lower-case letter");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Lower);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(static symbol =>
        {
            foreach (var place in symbol.Symbol.Locations.Where(_ => char.IsLower(symbol.Symbol.Name.FirstOrDefault())))
                symbol.ReportDiagnostic(Diagnostic.Create(Lower, place, symbol.Symbol.Name));
        }, SymbolKind.Namespace);
    }
}

/// <summary>Пишет те же пространства имён, но в каждом процессе в своём порядке, как LoggerMessage из SDK.</summary>
[Generator(LanguageNames.CSharp)]
public sealed class Shuffled : IIncrementalGenerator
{
    private static readonly int[] s_order = [.. Enumerable.Range(0, 6).OrderBy(static _ => System.Guid.NewGuid())];

    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(context.CompilationProvider.Select(static (compilation, _) => compilation.GetTypeByMetadataName("Lib.WantsShuffled") is not null), static (output, isWanted) =>
        {
            if (isWanted)
                output.AddSource("Shuffled.g.cs", "// <auto-generated/>\n" + string.Concat(s_order.Select(static number => $"namespace Made{number}\n{{\n    public static class Made {{ public static int Get() => {number}; }}\n}}\n")));
        });
}
