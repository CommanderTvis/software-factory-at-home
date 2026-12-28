using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Sfah.Reuse;

/// <summary>
/// Деревья корня для файлов worktree. Дерево берётся целиком, если текст тот же, а разница в параметрах разбора файлу безразлична.
/// Если параметры важны, но разбор дал то же самое, общим остаётся зелёное дерево.
/// </summary>
internal static class RootTrees
{
    public static ImmutableArray<SyntaxTree> Take(
        CSharpCompilation root, IReadOnlyList<(string Path, SourceText Text)> files, CSharpParseOptions options, CancellationToken cancellationToken)
    {
        var known = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
        foreach (var tree in root.SyntaxTrees)
            known.TryAdd(tree.FilePath, tree);
        var trees = new SyntaxTree[files.Count];
        Parallel.For(0, trees.Length, new ParallelOptions { CancellationToken = cancellationToken }, i =>
        {
            var (path, text) = files[i];
            trees[i] = known.TryGetValue(path, out var old) && old.GetText(cancellationToken).ContentEquals(text)
                ? Take(old, options, cancellationToken)
                : SyntaxFactory.ParseSyntaxTree(text, options, path, cancellationToken);
        });
        return ImmutableArray.Create(trees);
    }

    /// <summary>Дерево для того же текста: само дерево корня, если разница в параметрах файлу безразлична.</summary>
    public static SyntaxTree Take(SyntaxTree old, CSharpParseOptions options, CancellationToken cancellationToken)
    {
        var before = (CSharpParseOptions)old.Options;
        if (before.Equals(options))
            return old;
        if (before.WithPreprocessorSymbols(options.PreprocessorSymbols).Equals(options))
        {
            var changed = before.PreprocessorSymbols.ToHashSet(StringComparer.Ordinal);
            changed.SymmetricExceptWith(options.PreprocessorSymbols);
            if (!Asks((CSharpSyntaxTree)old, changed))
                return old;
        }
        var tree = SyntaxFactory.ParseSyntaxTree(old.GetText(cancellationToken), options, old.FilePath, cancellationToken);
        return Same(Green(old), Green(tree)) ? Wrap(old, options) : tree;
    }

    /// <summary>
    /// Дерево ровно с такими параметрами. Нужно всем, кто видит деревья сам: генераторам, подавителям, выпуску сборки и повторному связыванию.
    /// </summary>
    public static SyntaxTree Exact(SyntaxTree tree, CSharpParseOptions options) => tree.Options.Equals(options) ? tree : Wrap(tree, options);

    /// <summary>То же зелёное дерево и тот же текст с другими параметрами разбора.</summary>
    private static SyntaxTree Wrap(SyntaxTree tree, CSharpParseOptions options) => Wrap(tree, options, tree.FilePath);

    /// <summary>Тот же файл под другим путём.</summary>
    public static SyntaxTree At(SyntaxTree tree, string path) => Wrap(tree, (CSharpParseOptions)tree.Options, path);

    private static SyntaxTree Wrap(SyntaxTree tree, CSharpParseOptions options, string path) => new CSharpSyntaxTree.ParsedSyntaxTree(
        tree.GetText(), tree.Encoding, tree.GetText().ChecksumAlgorithm, path, options, (CSharpSyntaxNode)tree.GetRoot(),
        ((CSharpSyntaxTree)tree).GetDirectives(), diagnosticOptions: null, cloneRoot: true);

    /// <summary>Спрашивает ли файл про один из символов: в #if, #elif или через вызов члена с [Conditional].</summary>
    private static bool Asks(CSharpSyntaxTree tree, HashSet<string> symbols) =>
        tree.ConditionalSymbols.Overlaps(symbols)
        || tree.GetRoot().ContainsDirectives && AsksDirectly(Green(tree), symbols);

    private static bool AsksDirectly(GreenNode node, HashSet<string> symbols)
    {
        if (node.RawKind is (int)SyntaxKind.IfDirectiveTrivia or (int)SyntaxKind.ElifDirectiveTrivia)
            return Names.Mentions(node, symbols);
        if (node.IsToken)
        {
            return node.GetLeadingTriviaCore() is { ContainsDirectives: true } leading && AsksDirectly(leading, symbols)
                || node.GetTrailingTriviaCore() is { ContainsDirectives: true } trailing && AsksDirectly(trailing, symbols);
        }
        for (var i = 0; i < node.SlotCount; i++)
        {
            if (node.GetSlot(i) is { } child && (child.ContainsDirectives || child.IsDirective) && AsksDirectly(child, symbols))
                return true;
        }
        return false;
    }

    public static GreenNode Green(SyntaxTree tree) => ((CSharpSyntaxNode)tree.GetRoot()).Green;

    /// <summary>Совпадение до последнего признака узла и его диагностик, а не только текста.</summary>
    private static bool Same(GreenNode? a, GreenNode? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null || a.RawKind != b.RawKind || a.RawContextualKind != b.RawContextualKind || a.FullWidth != b.FullWidth
            || a.Flags != b.Flags || a.SlotCount != b.SlotCount || a.GetType() != b.GetType())
            return false;
        if (a.ContainsDiagnostics && !a.GetDiagnostics().Select(d => d.ToString()).SequenceEqual(b.GetDiagnostics().Select(d => d.ToString())))
            return false;
        if (a.IsToken)
        {
            return a.GetValueText() == b.GetValueText() && Equals(a.GetValue(), b.GetValue()) && a.ToString() == b.ToString()
                && Same(a.GetLeadingTriviaCore(), b.GetLeadingTriviaCore()) && Same(a.GetTrailingTriviaCore(), b.GetTrailingTriviaCore());
        }
        if (a.SlotCount == 0)
            return a.ToFullString() == b.ToFullString();
        for (var i = 0; i < a.SlotCount; i++)
        {
            if (!Same(a.GetSlot(i), b.GetSlot(i)))
                return false;
        }
        return true;
    }

    /// <summary>Одна и та же сборка всегда представлена одним объектом: это обеспечивает общий кэш метаданных.</summary>
    public static bool SameReferences(ImmutableArray<MetadataReference> a, ImmutableArray<MetadataReference> b) =>
        a.Length == b.Length && a.Zip(b).All(pair => ReferenceEquals(pair.First, pair.Second));

    /// <summary>Компиляция worktree: сохраняет от корня связанные метаданные и разобранные объявления файлов.</summary>
    public static CSharpCompilation Derive(
        CSharpCompilation root, ImmutableArray<SyntaxTree> trees, ImmutableArray<MetadataReference> references, CSharpCompilationOptions options)
    {
        var result = root;
        if (!SameReferences(references, root.ExternalReferences))
            result = result.WithReferences(references);
        if (!options.Equals(root.Options))
            result = result.WithOptions(options);
        var old = root.SyntaxTrees;
        var changed = old.Length == trees.Length ? Enumerable.Range(0, trees.Length).Where(i => old[i] != trees[i]).ToList() : null;
        if (changed is null || changed.Count > 1 + trees.Length / 8 || changed.Any(i => old[i].FilePath != trees[i].FilePath))
            return result.RemoveAllSyntaxTrees().AddSyntaxTrees(trees);
        foreach (var i in changed)
            result = result.ReplaceSyntaxTree(old[i], trees[i]);
        return result;
    }
}
