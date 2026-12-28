using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfah.Worker.Engine;

namespace Sfah.Worker;

/// <summary>
/// Номера тегов Razor. Генератор составляет имя тега из хеша страницы и смещения в созданном коде, а перед этим местом стоят директивы
/// <c>#line</c> с полными путями. Поэтому в worktree с путём другой длины номера другие, хотя код тот же.
/// </summary>
internal static partial class RazorIds
{
    /// <summary>Только аргумент вызова <c>Begin</c>: такая строка попадает в сборку целиком и больше никуда.</summary>
    [GeneratedRegex("""(?<=global::Microsoft\.AspNetCore\.Razor\.TagHelpers\.TagMode\.\w+, ")([0-9a-f]{64})(0|[1-9][0-9]{0,8})(?=", async\(\) => \{)""")]
    public static partial Regex Pattern();

    [GeneratedRegex("[0-9a-f]{64}[0-9]{1,9}")]
    public static partial Regex Mention();

    public static (string Text, int[] Ids) Remove(string text)
    {
        var ids = new List<int>();
        var common = Pattern().Replace(text, match =>
        {
            ids.Add(int.Parse(match.Groups[2].ValueSpan));
            return match.Groups[1].Value + "{id}";
        });
        return (common, [.. ids]);
    }
}

/// <summary>
/// Файл генератора на новом месте. Если пути разной длины, сдвигается и текст после них, а PDB хранит номера колонок
/// и смещения переменных и лямбд от начала метода.
/// </summary>
internal sealed class MovedText
{
    /// <summary>Место, где длина изменилась: где оно стоит в новом тексте и какой длины было и стало.</summary>
    private readonly record struct Edit(int Position, int Old, int New);

    private readonly SyntaxTree _tree;
    private readonly List<Edit> _edits = [];
    private readonly List<(string Old, string New)> _strings = [];

    /// <param name="ids">Номера тегов Razor на прежнем месте.</param>
    /// <exception cref="NotMovableException">Сдвиг затронул то, что точно пересчитать нельзя.</exception>
    public MovedText(SyntaxTree tree, Places from, Places to, ReadOnlySpan<int> ids)
    {
        _tree = tree;
        var text = tree.GetText().ToString();
        var root = tree.GetRoot();
        // В таком файле одни атрибуты сборки: из него в результат попадают только строки, а разрезаны они в каждом worktree по-своему.
        if (root is CompilationUnitSyntax { Members.Count: 0 } && CodeFragment.Values(text) is { } values)
        {
            _strings.AddRange(values.Where(to.IsMentionedIn).Select(value => (to.MoveTo(from, value), value)).Where(pair => pair.Item1 != pair.value));
            return;
        }
        foreach (var (old, moved) in from.Folders.Zip(to.Folders))
        {
            for (var found = text.IndexOf(moved, StringComparison.Ordinal); found >= 0; found = text.IndexOf(moved, found + moved.Length, StringComparison.Ordinal))
            {
                // Путь другой длины сдвигает всё, что стоит на строке за ним. За директивой и комментарием до конца строки не стоит ничего.
                var trivia = root.FindTrivia(found);
                var isCode = !trivia.IsDirective && !trivia.IsKind(SyntaxKind.SingleLineCommentTrivia);
                if (isCode)
                {
                    // Дойдёт ли строка до сборки целиком, видно только по самой сборке.
                    var token = root.FindToken(found);
                    if (!token.IsKind(SyntaxKind.StringLiteralToken))
                        throw new NotMovableException("путь worktree посреди созданного кода");
                    _strings.Add((to.MoveTo(from, token.ValueText), token.ValueText));
                }
                Add(found, old.Length, moved.Length, isCode);
            }
        }
        var matches = RazorIds.Pattern().Matches(text);
        for (var index = 0; index < ids.Length; index++)
        {
            var (hash, id) = (matches[index].Groups[1], matches[index].Groups[2]);
            var old = ids[index].ToString();
            if (old == id.Value)
                continue;
            _strings.Add((hash.Value + old, hash.Value + id.Value));
            Add(id.Index, old.Length, id.Length, isCode: true);
        }
        _edits.Sort((x, y) => x.Position.CompareTo(y.Position));

        void Add(int position, int old, int moved, bool isCode)
        {
            if (old == moved)
                return;
            _edits.Add(new Edit(position, old, moved));
            HasMovedColumns |= isCode;
        }
    }

    public string Path => _tree.FilePath;

    /// <summary>Назван ли в этом тексте worktree, пусть и по частям.</summary>
    public static bool Mentions(string text, Places place) => place.IsMentionedIn(text) || CodeFragment.Values(text) is { } values && values.Any(place.IsMentionedIn);

    /// <summary>Строки, которые стали другими: прежняя и новая.</summary>
    public IReadOnlyList<(string Old, string New)> Strings => _strings;

    public ImmutableArray<byte> Checksum => _tree.GetText().GetChecksum();

    /// <summary>Сдвинулись ли колонки кода. Путь в директиве и комментарии их не двигает.</summary>
    public bool HasMovedColumns { get; private set; }

    /// <summary>Место в новом тексте по месту в прежнем.</summary>
    private int Move(int old)
    {
        var shift = 0;
        foreach (var edit in _edits)
        {
            var start = edit.Position - shift;
            if (old <= start)
                break;
            if (old < start + edit.Old)
                throw new NotMovableException("запись PDB указывает внутрь изменённого текста");
            shift += edit.New - edit.Old;
        }
        return old + shift;
    }

    private int MoveBack(int moved) => moved - _edits.TakeWhile(edit => edit.Position < moved).Sum(edit => edit.New - edit.Old);

    /// <summary>Номера строк и колонок здесь — как в PDB, с единицы.</summary>
    public int MoveColumn(int line, int column)
    {
        var start = _tree.GetText().Lines[line - 1].Start;
        return Move(MoveBack(start) + column - 1) - start + 1;
    }

    /// <summary>Методы, внутри которых изменилась длина текста: имя типа в метаданных, имя метода и новое смещение по прежнему.</summary>
    public IEnumerable<((string Type, string Method) Key, Func<int, int> Offset)> FindBodies(CSharpCompilation compilation)
    {
        if (_edits.Count == 0)
            yield break;
        var root = _tree.GetRoot();
        if (root.DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax or BaseListSyntax)
            .OfType<PrimaryConstructorBaseTypeSyntax>().Any(node => Contains(node.ArgumentList.Span)))
            throw new NotMovableException("путь или номер в вызове базового конструктора");
        foreach (var member in root.DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax).OfType<MemberDeclarationSyntax>())
        {
            if (member is BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax || !Contains(member.Span))
                continue;
            SyntaxNode? body = member is MethodDeclarationSyntax { ExplicitInterfaceSpecifier: null } declaration ? declaration.Body ?? (SyntaxNode?)declaration.ExpressionBody : null;
            // Путь в самом объявлении, например у типа свойства из @inject, смещений внутри кода не меняет.
            if (member.DescendantNodesAndSelf(node => node == member || !IsCode(node)).Any(node => IsCode(node) && node != body && Contains(node.Span)))
                throw new NotMovableException("путь или номер внутри члена, который не обычный метод");
            if (body is null || !Contains(body.Span))
                continue;
            var method = (IMethodSymbol)compilation.GetSemanticModel(_tree).GetDeclaredSymbol(member)!;
            // Созданный код метода узнаётся в метаданных по имени, а у перегрузок оно одно.
            if (method.ContainingType.IsFileLocal || method.ContainingType.GetMembers(method.Name).Length != 1 || method.PartialDefinitionPart is not null || method.PartialImplementationPart is not null)
                throw new NotMovableException("путь или номер внутри метода, который не найти по имени");
            var start = body.SpanStart;
            var old = MoveBack(start);
            yield return ((MetadataName(method.ContainingType), method.MetadataName), offset => offset < 0 ? offset : Move(old + offset) - start);
        }

        static bool IsCode(SyntaxNode node) =>
            node is BlockSyntax or ArrowExpressionClauseSyntax or EqualsValueClauseSyntax or ConstructorInitializerSyntax or GlobalStatementSyntax;

        bool Contains(Microsoft.CodeAnalysis.Text.TextSpan span) => _edits.Any(edit => span.Contains(edit.Position));
    }

    private static string MetadataName(INamedTypeSymbol type) => type.ContainingType is { } outer ? MetadataName(outer) + "+" + type.MetadataName
        : type.ContainingNamespace is { IsGlobalNamespace: false } space ? space.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None)) + "." + type.MetadataName
        : type.MetadataName;
}
