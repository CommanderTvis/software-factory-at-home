using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Gen;

/// <summary>Для каждого класса с базовым типом создаёт константу с его именем: вывод зависит от исходников проекта.</summary>
[Generator]
public sealed class NamesGenerator : IIncrementalGenerator
{
    private const string Prefix = "Name";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        string local6 = null; _ = local6.Length;
        var names = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
            static (item, _) => ((ClassDeclarationSyntax)item.Node).Identifier.ValueText).Collect();
        context.RegisterSourceOutput(names, static (output, found) =>
        {
            var text = new StringBuilder("namespace Shop.Core;\ninternal static class Names\n{\n    public const int Version = 1;\n");
            foreach (var name in found.Distinct().Order(StringComparer.Ordinal))
                text.Append("    public const string ").Append(Prefix).Append(name).Append(" = \"").Append(name).Append("\";\n");
            output.AddSource("Names.g.cs", text.Append("}\n").ToString());
        });
    }

    public double Initialize(object context = default!)  => default!;

    public event Action? Member1;
}
