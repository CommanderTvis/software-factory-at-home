using System.Text;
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

    /// <summary>Изменился набор using, и сигнатуры файла могли перестать связываться.</summary>
    public bool ChangesUsings { get; private set; }

    private bool _tooBroad;

    private SignatureDiff()
    {
    }

    /// <summary>Разница или null, если её влияние по именам членов не определить: изменились сами типы, базы, структуры, константы.</summary>
    public static SignatureDiff? Compute(SyntaxTree before, SyntaxTree after, CancellationToken cancellationToken)
    {
        var (old, current) = ((CompilationUnitSyntax)before.GetRoot(cancellationToken), (CompilationUnitSyntax)after.GetRoot(cancellationToken));
        var diff = new SignatureDiff();
        if (!IsPlain(old) || !IsPlain(current) || NullableHeader(old) != NullableHeader(current) || FieldBackedMembers(old) != FieldBackedMembers(current)
            || Signature(old.Externs) != Signature(current.Externs) || Signature(old.AttributeLists) != Signature(current.AttributeLists))
            return null;
        diff.CompareUsings(old.Usings, current.Usings);
        diff.CompareMembers(old.Members, current.Members, scope: "");
        return diff._tooBroad ? null : diff;
    }

    // Действие этих директив зависит от их места, а сравнение сигнатур его не учитывает.
    // Захват параметра в теле добавляет структуре поле и меняет её для остальных файлов.
    private static bool IsPlain(CompilationUnitSyntax root)
    {
        var start = root.GetFirstToken(includeZeroWidth: true).SpanStart;
        return !root.DescendantTrivia().Any(t => t.IsKind(SyntaxKind.NullableDirectiveTrivia) && t.SpanStart > start
                || t.IsKind(SyntaxKind.LineDirectiveTrivia) || t.IsKind(SyntaxKind.LineSpanDirectiveTrivia))
            && !root.DescendantNodes().OfType<TypeDeclarationSyntax>().Any(s =>
                s.ParameterList is not null && (s.IsKind(SyntaxKind.StructDeclaration) || s.IsKind(SyntaxKind.RecordStructDeclaration)));
    }

    private static string NullableHeader(CompilationUnitSyntax root) =>
        string.Join('\n', root.GetFirstToken(includeZeroWidth: true).LeadingTrivia
            .Where(t => t.IsKind(SyntaxKind.NullableDirectiveTrivia)).Select(t => Signature(t.GetStructure()!)));

    // Слово field в теле аксессора создаёт поле.
    private static string FieldBackedMembers(SyntaxNode root) =>
        string.Join('\n', root.DescendantNodes().OfType<BasePropertyDeclarationSyntax>()
            .Where(p => p.DescendantTokens().Any(t => t.ValueText == "field"))
            .Select(p => string.Join('.', p.AncestorsAndSelf().Select(n => n switch
            {
                TypeDeclarationSyntax type => type.Identifier.ValueText,
                PropertyDeclarationSyntax property => property.Identifier.ValueText,
                BaseNamespaceDeclarationSyntax space => space.Name.ToString(),
                _ => "",
            }))));

    private static string Signature<T>(SyntaxList<T> nodes) where T : SyntaxNode => string.Join('\n', nodes.Select(Signature));

    /// <summary>
    /// Лексемы объявления без пробелов и комментариев. Вместо тел и инициализаторов стоят метки: остальные файлы видят только,
    /// что они есть. Значения констант, перечислений и параметров по умолчанию остаются.
    /// </summary>
    private static string Signature(SyntaxNode node)
    {
        var text = new StringBuilder();
        Append(node);
        return text.ToString();

        void Append(SyntaxNode parent)
        {
            foreach (var child in parent.ChildNodesAndTokens())
            {
                if (child.AsNode() is not { } inner)
                    text.Append(child.AsToken().Text).Append(' ');
                else if (inner is BlockSyntax)
                    text.Append("{} ");
                else if (inner is ArrowExpressionClauseSyntax)
                    text.Append("=> ");
                else if (inner is ConstructorInitializerSyntax)
                    text.Append(": ");
                else if (inner is EqualsValueClauseSyntax && IsHiddenInitializer(inner))
                    text.Append("= ");
                else
                    Append(inner);
            }
        }

        static bool IsHiddenInitializer(SyntaxNode clause) => clause.Parent is PropertyDeclarationSyntax
            || clause.Parent is VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax field } && !field.Modifiers.Any(SyntaxKind.ConstKeyword);
    }

    /// <summary>
    /// Обычный using действует только в своём файле. Если его лишь добавили или лишь убрали, сигнатуры в файле значат то же самое
    /// либо содержат ошибку. Замена одного другим может молча поменять тип в сигнатуре.
    /// </summary>
    private void CompareUsings(SyntaxList<UsingDirectiveSyntax> before, SyntaxList<UsingDirectiveSyntax> after)
    {
        var (old, current) = (before.ToLookup(Signature), after.ToLookup(Signature));
        var added = current.Where(u => !old.Contains(u.Key)).SelectMany(u => u).ToList();
        var removed = old.Where(u => !current.Contains(u.Key)).SelectMany(u => u).ToList();
        ChangesUsings = Signature(before) != Signature(after);
        if (added.Count > 0 && removed.Count > 0 || added.Concat(removed).Any(u => u.Alias is not null || !u.GlobalKeyword.IsKind(SyntaxKind.None)))
            _tooBroad = true;
    }

    private void CompareMembers(SyntaxList<MemberDeclarationSyntax> before, SyntaxList<MemberDeclarationSyntax> after, string scope)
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
                    // Внешнее пространство имён ищется раньше вложенных using, поэтому здесь их состав меняться не должен.
                    if (a.RawKind != b.RawKind || Signature(a.Name) != Signature(b.Name) || Signature(a.Externs) != Signature(b.Externs) || Signature(a.Usings) != Signature(b.Usings))
                        _tooBroad = true;
                    else
                        CompareMembers(a.Members, b.Members, scope + string.Concat(a.Name.DescendantTokens().Select(t => t.ValueText)) + ".");
                    break;
                case (TypeDeclarationSyntax a, TypeDeclarationSyntax b):
                    CompareType(a, b, scope);
                    break;
                default:
                    _tooBroad = Signature(old[i]) != Signature(current[i]) || old[i].RawKind != current[i].RawKind;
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

    private void CompareType(TypeDeclarationSyntax before, TypeDeclarationSyntax after, string scope)
    {
        if (before.RawKind == after.RawKind && Signature(before) == Signature(after))
            return;
        var (old, current) = (before.Members.Where(IsType).ToList(), after.Members.Where(IsType).ToList());
        var isOrdinary = before is ClassDeclarationSyntax or InterfaceDeclarationSyntax or StructDeclarationSyntax;
        if (!isOrdinary || before.RawKind != after.RawKind || old.Count != current.Count
            || Signature(before.WithMembers(default)) != Signature(after.WithMembers(default)))
        {
            _tooBroad = true;
            return;
        }

        var name = scope + after.Identifier.ValueText + (after.Arity > 0 ? "`" + after.Arity : "");
        for (var i = 0; i < old.Count && !_tooBroad; i++)
        {
            if (old[i] is TypeDeclarationSyntax a && current[i] is TypeDeclarationSyntax b)
                CompareType(a, b, name + "+");
            else
                _tooBroad = old[i].RawKind != current[i].RawKind || Signature(old[i]) != Signature(current[i]);
        }

        // Порядок членов виден только в их списке и среди одноимённых: в нём перечисляются перегрузки в тексте ошибки.
        var (oldMembers, members) = (Members(before), Members(after));
        if (oldMembers.Select(m => m.Text).SequenceEqual(members.Select(m => m.Text)))
            return;
        if (IsKnownToCompiler(name))
        {
            _tooBroad = true;
            return;
        }
        Types.Add(after);
        var (oldNames, names) = (ByName(oldMembers), ByName(members));
        foreach (var changed in oldNames.Select(g => g.Key).Union(names.Select(g => g.Key), StringComparer.Ordinal))
        {
            if (oldNames[changed].Select(m => m.Text).SequenceEqual(names[changed].Select(m => m.Text)))
                continue;
            Names.Add(changed);
            var kept = names[changed].Select(m => m.Text).Intersect(oldNames[changed].Select(m => m.Text)).ToHashSet(StringComparer.Ordinal);
            _tooBroad |= oldNames[changed].Concat(names[changed]).Any(m => !kept.Contains(m.Text) && IsBroad(m.Node, before));
        }

        static List<(MemberDeclarationSyntax Node, string Text)> Members(TypeDeclarationSyntax type) =>
            [.. type.Members.Where(m => !IsType(m)).Select(m => (m, m.RawKind + " " + Signature(m)))];
        static ILookup<string, (MemberDeclarationSyntax Node, string Text)> ByName(List<(MemberDeclarationSyntax Node, string Text)> members) =>
            members.SelectMany(m => NamesOf(m.Node).Select(name => (name, m))).ToLookup(p => p.name, p => p.m, StringComparer.Ordinal);
        static bool IsType(MemberDeclarationSyntax member) => member is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax;
    }

    /// <summary>Члены таких типов компилятор берёт в обход поиска по имени и запоминает на всю компиляцию.</summary>
    public static bool IsKnownToCompiler(string metadataName) =>
        WellKnownTypes.GetTypeFromMetadataName(metadataName) != WellKnownType.Unknown
        || !SpecialTypes.GetTypeFromMetadataName(metadataName).Equals(default(ExtendedSpecialType));

    /// <summary>Изменение не описать именем: поля структуры влияют на анализ присваиваний, константы — на значения других констант, required — на все new.</summary>
    private static bool IsBroad(MemberDeclarationSyntax member, TypeDeclarationSyntax type)
    {
        var modifiers = member.Modifiers;
        if (modifiers.Any(SyntaxKind.RequiredKeyword) || modifiers.Any(SyntaxKind.ConstKeyword) || modifiers.Any(SyntaxKind.PartialKeyword))
            return true;
        // Интерфейс со статическим абстрактным членом нельзя подставить аргументом типа.
        if (type is InterfaceDeclarationSyntax && modifiers.Any(SyntaxKind.StaticKeyword))
            return true;
        return member switch
        {
            MethodDeclarationSyntax method => method.Identifier.ValueText == "Main",
            ConstructorDeclarationSyntax => false,
            PropertyDeclarationSyntax or IndexerDeclarationSyntax or EventDeclarationSyntax or BaseFieldDeclarationSyntax => type is StructDeclarationSyntax,
            _ => true,
        };
    }

    private static IEnumerable<string> NamesOf(MemberDeclarationSyntax member)
    {
        switch (member)
        {
            case MethodDeclarationSyntax method:
                return [method.Identifier.ValueText];
            case ConstructorDeclarationSyntax:
                return [WellKnownMemberNames.InstanceConstructorName];
            case PropertyDeclarationSyntax property:
                return [property.Identifier.ValueText, "get_" + property.Identifier.ValueText, "set_" + property.Identifier.ValueText];
            case IndexerDeclarationSyntax:
                return [WellKnownMemberNames.Indexer, "Item", "get_Item", "set_Item"];
            case EventDeclarationSyntax declaration:
                return Event(declaration.Identifier.ValueText);
            case EventFieldDeclarationSyntax events:
                return events.Declaration.Variables.SelectMany(v => Event(v.Identifier.ValueText));
            case BaseFieldDeclarationSyntax field:
                return field.Declaration.Variables.Select(v => v.Identifier.ValueText);
            default:
                // Операторы, деструкторы и всё незнакомое: для них решает IsBroad.
                return ["?"];
        }

        static IEnumerable<string> Event(string name) => [name, "add_" + name, "remove_" + name];
    }
}
