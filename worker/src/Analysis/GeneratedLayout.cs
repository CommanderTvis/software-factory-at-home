using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Sfah.Analysis;

/// <summary>
/// Порядок верхних объявлений в созданном файле. Генератор LoggerMessage из SDK перебирает типы в порядке хешей, которые у каждого процесса
/// свои, и один и тот же код даёт файлы, где те же пространства имён переставлены. Любой из них — законный ответ генератора, поэтому
/// объявления возвращаются в сохранённый порядок. Без этого после перезапуска демона и в новом worktree всё считалось бы заново.
/// </summary>
/// <param name="Members">Скелеты объявлений по порядку.</param>
internal sealed record GeneratedLayout(string[] Members)
{
    private sealed record Parts(string Head, string Tail, ImmutableArray<(string Skeleton, TextSpan Span)> Members);

    private static readonly ConditionalWeakTable<GreenNode, StrongBox<Parts?>> s_parts = [];

    /// <summary>Хеш скелета, который от порядка объявлений не зависит. null, если переставлять в этом файле нечего или нельзя.</summary>
    public static byte[]? Hash(SyntaxTree tree) => PartsOf(tree) is not { } parts ? null
        : SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts.Members.Select(member => member.Skeleton).Order(StringComparer.Ordinal).Prepend(parts.Tail).Prepend(parts.Head))));

    public static GeneratedLayout? Of(SyntaxTree tree) => PartsOf(tree) is { } parts ? new([.. parts.Members.Select(member => member.Skeleton)]) : null;

    /// <summary>Тот же файл с объявлениями в сохранённом порядке. null, если набор объявлений другой.</summary>
    public SyntaxTree? Restore(SyntaxTree tree)
    {
        if (PartsOf(tree) is not { } parts || parts.Members.Length != Members.Length)
            return null;
        if (parts.Members.Select(member => member.Skeleton).SequenceEqual(Members, StringComparer.Ordinal))
            return tree;
        var left = parts.Members.GroupBy(member => member.Skeleton).ToDictionary(group => group.Key, group => new Queue<TextSpan>(group.Select(member => member.Span)));
        var source = tree.GetText().ToString();
        var text = new StringBuilder(source.Length).Append(source, 0, parts.Members[0].Span.Start);
        for (var index = 0; index < Members.Length; index++)
        {
            if (!left.TryGetValue(Members[index], out var same) || !same.TryDequeue(out var span))
                return null;
            text.Append(source, span.Start, span.Length);
            // Промежутки между объявлениями остаются на своих местах.
            var end = parts.Members[index].Span.End;
            text.Append(source, end, (index + 1 < Members.Length ? parts.Members[index + 1].Span.Start : source.Length) - end);
        }
        return CSharpSyntaxTree.ParseText(SourceText.From(text.ToString(), tree.Encoding, tree.GetText().ChecksumAlgorithm), (CSharpParseOptions)tree.Options, tree.FilePath);
    }

    private static Parts? PartsOf(SyntaxTree tree) => s_parts.GetValue(((CSharpSyntaxNode)tree.GetRoot()).Green, _ => new(Split(tree))).Value;

    private static Parts? Split(SyntaxTree tree)
    {
        var root = (CompilationUnitSyntax)tree.GetRoot();
        if (root.Members.Count < 2 || root.ContainsDiagnostics || root.Members.Any(member => member is GlobalStatementSyntax or FileScopedNamespaceDeclarationSyntax))
            return null;
        // Директива действует на всё ниже себя, поэтому может стоять только до первого объявления.
        for (var directive = root.GetFirstDirective(); directive is not null; directive = directive.GetNextDirective())
        {
            if (directive.SpanStart > root.Members[0].SpanStart)
                return null;
        }
        var text = tree.GetText().ToString();
        return new Parts(
            text[..root.Members[0].SpanStart], text[root.Members[^1].Span.End..],
            [.. root.Members.Select(member => (Convert.ToHexString(Skeleton.HashOf(member.WithoutLeadingTrivia().Green)), member.Span))]);
    }
}
