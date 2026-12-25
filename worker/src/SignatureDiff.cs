using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfah.Worker;

/// <summary>
/// Что в новой версии файла изменилось для остальных файлов проекта. Тела методов сюда не входят: их видит только сам файл.
/// </summary>
internal sealed class SignatureDiff
{
    /// <summary>Имена добавленных, удалённых и изменённых членов.</summary>
    public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

    /// <summary>Типы (из новой версии файла), у которых изменился список членов.</summary>
    public List<TypeDeclarationSyntax> Types { get; } = [];

    public bool IsEmpty => Types.Count == 0;

    private bool _tooBroad;

    private SignatureDiff()
    {
    }

    /// <summary>Разница или null, если её влияние по именам членов не определить: изменились сами типы, базы, структуры, константы.</summary>
    public static SignatureDiff? Compute(SyntaxTree before, SyntaxTree after, CancellationToken cancellationToken)
    {
        var (old, current) = ((CompilationUnitSyntax)before.GetRoot(cancellationToken), (CompilationUnitSyntax)after.GetRoot(cancellationToken));
        var diff = new SignatureDiff();
        if (!IsPlain(old) || !IsPlain(current) || UsesOfField(old) != UsesOfField(current)
            || !Same(old.Externs, current.Externs) || !Same(old.AttributeLists, current.AttributeLists) || !SameUsings(old.Usings, current.Usings))
            return null;
        diff.CompareMembers(old.Members, current.Members);
        return diff._tooBroad ? null : diff;
    }

    // Действие этих директив зависит от их места, а сравнение деревьев его не учитывает.
    // Захват параметра в теле добавляет структуре поле и меняет её для остальных файлов.
    private static bool IsPlain(CompilationUnitSyntax root)
    {
        var start = root.GetFirstToken().SpanStart;
        return !root.DescendantTrivia().Any(t => t.IsKind(SyntaxKind.NullableDirectiveTrivia) && t.SpanStart > start
                || t.IsKind(SyntaxKind.LineDirectiveTrivia) || t.IsKind(SyntaxKind.LineSpanDirectiveTrivia))
            && !root.DescendantNodes().OfType<StructDeclarationSyntax>().Any(s => s.ParameterList is not null);
    }

    // Слово field в теле аксессора создаёт поле.
    private static int UsesOfField(SyntaxNode root) =>
        root.DescendantNodes().OfType<BasePropertyDeclarationSyntax>().Count(p => p.DescendantTokens().Any(t => t.Text == "field"));

    private static bool Same<T>(SyntaxList<T> before, SyntaxList<T> after) where T : SyntaxNode =>
        before.Count == after.Count && before.Zip(after).All(pair => SyntaxFactory.AreEquivalent(pair.First, pair.Second, topLevel: true));

    /// <summary>
    /// Обычный using действует только в своём файле. Если его лишь добавили или лишь убрали, сигнатуры в файле значат то же самое
    /// либо содержат ошибку. Замена одного другим может молча поменять тип в сигнатуре.
    /// </summary>
    private static bool SameUsings(SyntaxList<UsingDirectiveSyntax> before, SyntaxList<UsingDirectiveSyntax> after)
    {
        var old = before.Select(u => u.NormalizeWhitespace().ToString()).ToHashSet(StringComparer.Ordinal);
        var current = after.Select(u => u.NormalizeWhitespace().ToString()).ToHashSet(StringComparer.Ordinal);
        var changed = before.Where(u => !current.Contains(u.NormalizeWhitespace().ToString()))
            .Concat(after.Where(u => !old.Contains(u.NormalizeWhitespace().ToString()))).ToList();
        return changed.All(u => u.Alias is null && u.GlobalKeyword.IsKind(SyntaxKind.None)) && (old.IsSubsetOf(current) || current.IsSubsetOf(old));
    }

    private void CompareMembers(SyntaxList<MemberDeclarationSyntax> before, SyntaxList<MemberDeclarationSyntax> after)
    {
        var (old, current) = (before.Where(m => m is not GlobalStatementSyntax).ToList(), after.Where(m => m is not GlobalStatementSyntax).ToList());
        if (old.Count != current.Count || !SameEntryPoint(before, after))
        {
            _tooBroad = true;
            return;
        }
        for (var i = 0; i < old.Count && !_tooBroad; i++)
        {
            switch (old[i], current[i])
            {
                case (BaseNamespaceDeclarationSyntax a, BaseNamespaceDeclarationSyntax b):
                    if (a.RawKind != b.RawKind || a.Name.ToString() != b.Name.ToString() || !Same(a.Externs, b.Externs) || !SameUsings(a.Usings, b.Usings))
                        _tooBroad = true;
                    else
                        CompareMembers(a.Members, b.Members);
                    break;
                case (TypeDeclarationSyntax a, TypeDeclarationSyntax b):
                    CompareType(a, b);
                    break;
                default:
                    _tooBroad = !SyntaxFactory.AreEquivalent(old[i], current[i], topLevel: true);
                    break;
            }
        }
    }

    /// <summary>Инструкции верхнего уровня — тело Main. Его сигнатуру определяют await и return со значением.</summary>
    private static bool SameEntryPoint(SyntaxList<MemberDeclarationSyntax> before, SyntaxList<MemberDeclarationSyntax> after)
    {
        return Shape(before) == Shape(after);

        static (bool, bool, bool) Shape(SyntaxList<MemberDeclarationSyntax> members)
        {
            var nodes = members.OfType<GlobalStatementSyntax>()
                .SelectMany(s => s.DescendantNodesAndSelf(n => n is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))).ToList();
            return (nodes.Count > 0,
                nodes.Any(n => n is AwaitExpressionSyntax || n is ForEachStatementSyntax { AwaitKeyword.RawKind: not 0 }
                    or ForEachVariableStatementSyntax { AwaitKeyword.RawKind: not 0 } or UsingStatementSyntax { AwaitKeyword.RawKind: not 0 }
                    or LocalDeclarationStatementSyntax { AwaitKeyword.RawKind: not 0 }),
                nodes.Any(n => n is ReturnStatementSyntax { Expression: not null }));
        }
    }

    private void CompareType(TypeDeclarationSyntax before, TypeDeclarationSyntax after)
    {
        if (SyntaxFactory.AreEquivalent(before, after, topLevel: true))
            return;
        var isOrdinary = before is ClassDeclarationSyntax or InterfaceDeclarationSyntax or StructDeclarationSyntax;
        if (!isOrdinary || !SyntaxFactory.AreEquivalent(before.WithMembers(default), after.WithMembers(default), topLevel: true))
        {
            _tooBroad = true;
            return;
        }

        var (oldTypes, types) = (Nested(before), Nested(after));
        if (oldTypes.Count != types.Count)
        {
            _tooBroad = true;
            return;
        }
        for (var i = 0; i < types.Count && !_tooBroad; i++)
        {
            if (oldTypes[i] is TypeDeclarationSyntax a && types[i] is TypeDeclarationSyntax b)
                CompareType(a, b);
            else
                _tooBroad = !SyntaxFactory.AreEquivalent(oldTypes[i], types[i], topLevel: true);
        }

        var added = Members(after);
        var removed = Members(before).Where(m =>
        {
            var match = added.FindIndex(n => SyntaxFactory.AreEquivalent(m, n, topLevel: true));
            if (match >= 0)
                added.RemoveAt(match);
            return match < 0;
        }).ToList();
        if (removed.Count + added.Count == 0)
            return;
        Types.Add(after);
        foreach (var member in removed.Concat(added))
            AddNames(member, before is StructDeclarationSyntax);

        static List<MemberDeclarationSyntax> Nested(TypeDeclarationSyntax type) => [.. type.Members.Where(IsType)];
        static List<MemberDeclarationSyntax> Members(TypeDeclarationSyntax type) => [.. type.Members.Where(m => !IsType(m))];
        static bool IsType(MemberDeclarationSyntax member) => member is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax;
    }

    private void AddNames(MemberDeclarationSyntax member, bool inStruct)
    {
        // Поля структуры влияют на анализ присваиваний, константы — на значения других констант, required — на все new.
        if (member.Modifiers.Any(SyntaxKind.RequiredKeyword) || member.Modifiers.Any(SyntaxKind.ConstKeyword) || member.Modifiers.Any(SyntaxKind.PartialKeyword)
            || inStruct && member is not (MethodDeclarationSyntax or ConstructorDeclarationSyntax))
        {
            _tooBroad = true;
            return;
        }
        switch (member)
        {
            case MethodDeclarationSyntax { Identifier.ValueText: not "Main" } method:
                Names.Add(method.Identifier.ValueText);
                break;
            case ConstructorDeclarationSyntax:
                Names.Add(WellKnownMemberNames.InstanceConstructorName);
                break;
            case PropertyDeclarationSyntax property:
                Names.Add(property.Identifier.ValueText);
                break;
            case IndexerDeclarationSyntax:
                Names.Add(WellKnownMemberNames.Indexer);
                break;
            case EventDeclarationSyntax declaration:
                Names.Add(declaration.Identifier.ValueText);
                break;
            case BaseFieldDeclarationSyntax field:
                Names.UnionWith(field.Declaration.Variables.Select(v => v.Identifier.ValueText));
                break;
            default:
                _tooBroad = true;
                break;
        }
    }
}
