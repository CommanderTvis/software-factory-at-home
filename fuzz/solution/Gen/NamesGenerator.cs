using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Gen;

/// <summary>
/// Для каждого класса с базовым типом создаёт константу с его именем: вывод зависит от исходников проекта. О каждом вызове спрашивает,
/// в каком типе вызванный метод: для этого тела связываются ещё до проверки, как у генераторов перехватчиков.
/// </summary>
[Generator]
public sealed class NamesGenerator : IIncrementalGenerator
{
    private const string Prefix = "Name";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var names = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
            static (item, _) => ((ClassDeclarationSyntax)item.Node).Identifier.ValueText).Collect();
        var called = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is InvocationExpressionSyntax,
            static (item, token) => item.SemanticModel.GetSymbolInfo(item.Node, token).Symbol?.ContainingType?.Name ?? "?").Collect();
        context.RegisterSourceOutput(names.Combine(called), static (output, pair) =>
        {
            var (found, types) = pair;
            var text = new StringBuilder("namespace Shop.Core;\ninternal static class Names\n{\n    public const int Version = 1;\n");
            foreach (var name in found.Distinct().Order(StringComparer.Ordinal))
                text.Append("    public const string ").Append(Prefix).Append(name).Append(" = \"").Append(name).Append("\";\n");
            text.Append("    public const string Called = \"").Append(string.Join(" ", types.Distinct().Order(StringComparer.Ordinal))).Append("\";\n");
            output.AddSource("Names.g.cs", text.Append("}\n").ToString());
        });
    }
}
