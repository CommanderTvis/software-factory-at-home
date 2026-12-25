using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Reuse;

/// <summary>Поиск имён в тексте файла по зелёному дереву: красные узлы для этого не создаются.</summary>
internal static class Names
{
    /// <summary>Есть ли в файле идентификатор из набора, считая документацию и директивы.</summary>
    public static bool Mentions(SyntaxTree tree, HashSet<string> names)
    {
        var pending = new Stack<GreenNode>();
        pending.Push(((CSharpSyntaxNode)tree.GetRoot()).Green);
        while (pending.TryPop(out var node))
        {
            if (node.IsToken)
            {
                if (node.RawKind == (int)SyntaxKind.IdentifierToken && names.Contains(node.GetValueText()))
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
