using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Sfah.Reuse.Meter;

/// <summary>Правки текста, похожие на работу агента. Случайные правки воспроизводятся по номеру.</summary>
internal static class Edits
{
    /// <summary>Файл средней длины, в котором есть класс с обычным методом.</summary>
    public static SyntaxTree Typical(CSharpCompilation compilation)
    {
        var trees = compilation.SyntaxTrees.Where(tree => Methods(tree).Any()).OrderBy(tree => tree.Length).ThenBy(tree => tree.FilePath, StringComparer.Ordinal).ToList();
        return trees[trees.Count / 2];
    }

    public static IEnumerable<MethodDeclarationSyntax> Methods(SyntaxTree tree) =>
        tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.Body is not null && m.Parent is ClassDeclarationSyntax { Modifiers: var type } && !type.Any(SyntaxKind.PartialKeyword) && !type.Any(SyntaxKind.FileKeyword));

    public static SyntaxTree ChangeBody(SyntaxTree tree)
    {
        var method = Methods(tree).First();
        return Insert(tree, method.Body!.OpenBraceToken.Span.End, " if (\"\".Length > 1) { } ");
    }

    /// <summary>Новая перегрузка существующего метода: имя старое, а набор членов типа меняется.</summary>
    public static SyntaxTree ChangeSignature(SyntaxTree tree)
    {
        var method = Methods(tree).First();
        return Insert(tree, method.SpanStart, $"internal static void {method.Identifier.ValueText}(System.IntPtr a, System.Guid b, int c, long d, short e) {{ }} ");
    }

    public static SyntaxTree Insert(SyntaxTree tree, int position, string text) => Replace(tree, new TextSpan(position, 0), text);

    public static SyntaxTree Replace(SyntaxTree tree, TextSpan span, string text) =>
        tree.WithChangedText(tree.GetText().WithChanges(new TextChange(span, text)));
}
