using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Reuse;

/// <summary>Поиск имён в тексте файла по зелёному дереву: красные узлы для этого не создаются.</summary>
internal static class Names
{
    /// <summary>Есть ли в файле идентификатор или строка из набора, считая документацию и директивы. Строками члены называют атрибуты.</summary>
    public static bool Mentions(SyntaxTree tree, HashSet<string> names) => Mentions(RootTrees.Green(tree), names);

    public static bool Mentions(GreenNode root, HashSet<string> names) =>
        Any(root, token => token.RawKind is (int)SyntaxKind.IdentifierToken or (int)SyntaxKind.StringLiteralToken && names.Contains(token.GetValueText()));

    /// <summary>Есть ли в документации элемент с именем include. Лишний ответ «да» не вредит.</summary>
    public static bool HasInclude(SyntaxTree tree) => Mentions(tree, ["include"]);

    public static bool Contains(SyntaxTree tree, SyntaxKind kind) => Any(RootTrees.Green(tree), token => token.RawKind == (int)kind);

    private static bool Any(GreenNode root, Func<GreenNode, bool> matches)
    {
        var pending = new Stack<GreenNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            if (node.IsToken)
            {
                if (matches(node))
                    return true;
                // Внутри комментариев и директив тоже бывают имена: cref, nameof в документации.
                if (node.ContainsStructuredTrivia)
                {
                    if (node.GetLeadingTriviaCore() is { } leading)
                        pending.Push(leading);
                    if (node.GetTrailingTriviaCore() is { } trailing)
                        pending.Push(trailing);
                }
                continue;
            }
            for (var i = 0; i < node.SlotCount; i++)
            {
                if (node.GetSlot(i) is { } child)
                    pending.Push(child);
            }
        }
        return false;
    }

    /// <summary>В исходнике атрибут называют и без окончания Attribute.</summary>
    public static void AddType(HashSet<string> names, string type)
    {
        names.Add(type);
        if (type.EndsWith("Attribute", StringComparison.Ordinal) && type.Length > "Attribute".Length)
            names.Add(type[..^"Attribute".Length]);
    }
}
