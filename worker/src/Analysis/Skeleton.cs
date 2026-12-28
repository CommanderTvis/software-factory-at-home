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
/// То, что в файле видно через символы из других файлов: всё, кроме тел методов, пробелов и обычных комментариев. Пока скелет тот же,
/// символы проекта для остальных файлов не изменились. Места символов в скелет не входят: кто их читал, запоминает <see cref="AnalyzerWatch"/>.
/// </summary>
internal static class Skeleton
{
    private static readonly ConditionalWeakTable<GreenNode, byte[]> s_hashes = [];
    private static readonly ConditionalWeakTable<SyntaxTree, TextSpan[]> s_bodies = [];

    /// <summary>Хеш скелета. У одного текста с одними параметрами разбора он один, поэтому считается один раз.</summary>
    public static byte[] Hash(SyntaxTree tree, CancellationToken cancellationToken) =>
        s_hashes.GetValue(((CSharpSyntaxNode)tree.GetRoot(cancellationToken)).Green, static root => new Writer().Write(root));

    /// <summary>Хеш скелета одного объявления.</summary>
    public static byte[] HashOf(GreenNode declaration) => new Writer().Write(declaration);

    /// <summary>Лежит ли место внутри тела: объявленное там не видно ни одному другому файлу.</summary>
    public static bool IsInBody(SyntaxTree tree, TextSpan span)
    {
        var bodies = s_bodies.GetValue(tree, static tree => FindBodies(tree));
        var index = Array.BinarySearch(bodies, span, Comparer<TextSpan>.Create((a, b) => a.Start.CompareTo(b.Start)));
        index = index >= 0 ? index : ~index - 1;
        return index >= 0 && bodies[index].Contains(span);
    }

    private static TextSpan[] FindBodies(SyntaxTree tree)
    {
        var bodies = new List<TextSpan>();
        foreach (var node in tree.GetRoot().DescendantNodes(node => !IsBody(node.Kind(), node.Parent?.Kind() ?? default)))
        {
            if (IsBody(node.Kind(), node.Parent?.Kind() ?? default))
                bodies.Add(node.Span);
        }
        return [.. bodies];
    }

    /// <summary>Тело объявления. Инициализаторы полей и вызов другого конструктора остаются в скелете.</summary>
    private static bool IsBody(SyntaxKind kind, SyntaxKind parent) => kind is SyntaxKind.Block or SyntaxKind.ArrowExpressionClause && parent is
        SyntaxKind.MethodDeclaration or SyntaxKind.ConstructorDeclaration or SyntaxKind.DestructorDeclaration or SyntaxKind.OperatorDeclaration
        or SyntaxKind.ConversionOperatorDeclaration or SyntaxKind.PropertyDeclaration or SyntaxKind.IndexerDeclaration
        or SyntaxKind.GetAccessorDeclaration or SyntaxKind.SetAccessorDeclaration or SyntaxKind.InitAccessorDeclaration
        or SyntaxKind.AddAccessorDeclaration or SyntaxKind.RemoveAccessorDeclaration;

    private sealed class Writer
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        /// <summary>Параметры основных конструкторов вокруг. Тело, которое их называет, добавляет типу поле.</summary>
        private ImmutableHashSet<string> _captured = [];

        public byte[] Write(GreenNode root)
        {
            using (_hash)
            {
                Visit(root, default);
                return _hash.GetHashAndReset();
            }
        }

        private void Visit(GreenNode node, SyntaxKind parent)
        {
            var kind = (SyntaxKind)node.RawKind;
            Add(node.RawKind);
            if (node.IsToken)
            {
                Add(node.ToString());
                AddTrivia(node);
                return;
            }
            if (IsBody(kind, parent))
            {
                AddBody(node);
                return;
            }
            var outer = _captured;
            if (kind is SyntaxKind.ClassDeclaration or SyntaxKind.StructDeclaration or SyntaxKind.RecordDeclaration or SyntaxKind.RecordStructDeclaration)
                AddParameters(node);
            Add(node.SlotCount);
            for (var i = 0; i < node.SlotCount; i++)
            {
                if (node.GetSlot(i) is { } child)
                    // Список узла не заслоняет: у тела родитель — само объявление.
                    Visit(child, node.IsList ? parent : kind);
                else
                    Add(-1);
            }
            _captured = outer;
        }

        /// <summary>
        /// От тела снаружи видно, итератор ли это, есть ли у свойства своё поле, захвачен ли параметр основного конструктора и директивы:
        /// <c>#nullable</c> и <c>#pragma</c> действуют и на объявления ниже.
        /// </summary>
        private void AddBody(GreenNode body)
        {
            var (isIterator, hasField) = (false, false);
            var names = new SortedSet<string>(StringComparer.Ordinal);
            var pending = new Stack<GreenNode>();
            pending.Push(body);
            while (pending.TryPop(out var node))
            {
                if (node.IsToken)
                {
                    AddTrivia(node);
                    if (_captured.Count > 0 && node.RawKind == (int)SyntaxKind.IdentifierToken && node.GetValueText() is { } name && _captured.Contains(name))
                        names.Add(name);
                    continue;
                }
                isIterator |= node.RawKind is (int)SyntaxKind.YieldReturnStatement or (int)SyntaxKind.YieldBreakStatement;
                hasField |= node.RawKind == (int)SyntaxKind.FieldExpression;
                for (var i = node.SlotCount - 1; i >= 0; i--)
                {
                    if (node.GetSlot(i) is { } child)
                        pending.Push(child);
                }
            }
            Add(isIterator ? 1 : 0);
            // По телу с field компилятор решает, может ли поле быть null, а это видно и снаружи.
            Add(hasField ? body.ToFullString() : "");
            foreach (var name in names)
                Add(name);
        }

        private void AddParameters(GreenNode type)
        {
            for (var i = 0; i < type.SlotCount; i++)
            {
                if (type.GetSlot(i) is { RawKind: (int)SyntaxKind.ParameterList } list)
                    _captured = _captured.Union(((ParameterListSyntax)list.CreateRed()).Parameters.Select(parameter => parameter.Identifier.ValueText));
            }
        }

        private void AddTrivia(GreenNode token)
        {
            AddStructured(token.GetLeadingTriviaCore());
            AddStructured(token.GetTrailingTriviaCore());
        }

        private void AddStructured(GreenNode? trivia)
        {
            if (trivia is null || !trivia.ContainsStructuredTrivia && !trivia.IsStructuredTrivia)
                return;
            if (trivia.IsStructuredTrivia)
            {
                Add(trivia.ToFullString());
                return;
            }
            for (var i = 0; i < trivia.SlotCount; i++)
                AddStructured(trivia.GetSlot(i));
        }

        private void Add(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BitConverter.TryWriteBytes(bytes, value);
            _hash.AppendData(bytes);
        }

        private void Add(string value)
        {
            Add(value.Length);
            _hash.AppendData(Encoding.Unicode.GetBytes(value));
        }
    }
}
