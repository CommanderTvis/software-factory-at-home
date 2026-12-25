using System.Collections.Immutable;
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

    /// <summary>Одна-три случайные правки. Большинство меняет объявления: именно они опасны.</summary>
    public static (ImmutableArray<(string Path, SourceText Text)> Files, string Description) Random(
        ImmutableArray<(string Path, SourceText Text)> files, CSharpCompilation known, Random random)
    {
        var steps = new List<string>();
        for (var left = random.Next(1, 4); left > 0; left--)
        {
            var i = random.Next(files.Length);
            var (path, text) = files[i];
            if (random.Next(40) == 0)
            {
                files = files.RemoveAt(i);
                steps.Add($"удалён {Path.GetFileName(path)}");
                continue;
            }
            var unit = SyntaxFactory.ParseSyntaxTree(text, (CSharpParseOptions)known.SyntaxTrees[0].Options).GetRoot();
            if (random.Next(40) == 0)
            {
                files = files.Insert(random.Next(files.Length), (path + ".copy.cs", text));
                steps.Add($"копия {Path.GetFileName(path)}");
                continue;
            }
            if (Change(unit, known, random) is not var (span, replacement, what))
                continue;
            files = files.SetItem(i, (path, text.WithChanges(new TextChange(span, replacement))));
            steps.Add($"{Path.GetFileName(path)}:{text.Lines.GetLinePosition(span.Start).Line + 1} {what}");
        }
        return (files, string.Join(", ", steps));
    }

    private static (TextSpan Span, string Text, string What)? Change(SyntaxNode root, CSharpCompilation known, Random random)
    {
        T? Pick<T>(Func<T, bool>? filter = null) where T : SyntaxNode
        {
            var nodes = root.DescendantNodes().OfType<T>().Where(filter ?? (_ => true)).ToList();
            return nodes.Count == 0 ? null : nodes[random.Next(nodes.Count)];
        }
        string TypeName()
        {
            string[] simple = ["int", "string", "object", "long?", "System.Guid", "bool", "dynamic", "System.Span<int>", "int*"];
            var names = known.SyntaxTrees[random.Next(known.SyntaxTrees.Length)].GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>().ToList();
            return random.Next(3) == 0 || names.Count == 0 ? simple[random.Next(simple.Length)] : names[random.Next(names.Count)].Identifier.ValueText;
        }
        var kind = random.Next(24);
        switch (kind)
        {
            case 0 when Pick<StatementSyntax>(s => s.Parent is BlockSyntax) is { } statement:
                return (statement.Span, "", "удалён оператор");
            case 1 when Pick<StatementSyntax>(s => s.Parent is BlockSyntax) is { } statement:
                return (new TextSpan(statement.SpanStart, 0), "int unused = 1; ", "новая переменная");
            case 2 when Pick<IdentifierNameSyntax>() is { } name:
                return (name.Span, TypeName(), "другое имя в выражении");
            case 3 or 4 when Pick<MemberDeclarationSyntax>(m => m.Parent is BaseTypeDeclarationSyntax) is { } member:
                return (member.FullSpan, "", "удалён член");
            case 5 when Pick<MemberDeclarationSyntax>(m => m.Parent is BaseTypeDeclarationSyntax) is { } member:
                return (new TextSpan(member.FullSpan.End, 0), member.ToFullString(), "член повторён");
            case 6 or 7 when Pick<MethodDeclarationSyntax>() is { } method:
                return (method.Identifier.Span, method.Identifier.ValueText + "Renamed", "метод переименован");
            case 8 when Pick<ParameterSyntax>(p => p.Type is not null) is { } parameter:
                return (parameter.Type!.Span, TypeName(), "другой тип параметра");
            case 9 when Pick<MethodDeclarationSyntax>() is { } method:
                return (method.ReturnType.Span, TypeName(), "другой тип результата");
            case 10 when Pick<MemberDeclarationSyntax>(m => m.Modifiers.Count > 0) is { } member:
                string[] modifiers = ["", "private", "public", "internal", "static", "public abstract", "public virtual", "protected", "public sealed", "public partial", "public new", "public unsafe"];
                var modifier = modifiers[random.Next(modifiers.Length)];
                return (member.Modifiers.Span, modifier, $"модификаторы «{modifier}»");
            case 11 when Pick<BaseTypeSyntax>() is { } type:
                return (type.Span, TypeName(), "другой базовый тип");
            case 12 when Pick<TypeDeclarationSyntax>(t => t.BaseList is null && t.OpenBraceToken.Span.Length > 0) is { } type:
                return (new TextSpan(type.OpenBraceToken.SpanStart, 0), $": {TypeName()} ", "новый базовый тип");
            case 13 when Pick<LiteralExpressionSyntax>() is { } literal:
                return (literal.Span, literal.IsKind(SyntaxKind.NumericLiteralExpression) ? "7" : "null", "другой литерал");
            case 14 when Pick<TypeDeclarationSyntax>(t => t.OpenBraceToken.Span.Length > 0) is { } type:
                string[] members =
                [
                    "public abstract int Probe();", "internal int Probe;", "public static implicit operator int(TYPE x) => 0;", "private int _probe;",
                    "public int Probe { get; set; }", "public required int Probe { get; set; }", "public static bool operator +(TYPE a, TYPE b) => true;",
                    "public override string ToString() => null;", "public override bool Equals(object o) => true;", "internal class Probe { }",
                    "[System.Obsolete(\"probe\")] public void Dispose() { }", "internal TYPE(int a, int b, int c, int d) { }", "public int this[int probe] => 1;",
                    "[System.Diagnostics.Conditional(\"DEBUG\")] public void Probe() { }", "public event System.Action Probe;", "int GetHashCode;",
                ];
                return (new TextSpan(type.OpenBraceToken.Span.End, 0), " " + members[random.Next(members.Length)].Replace("TYPE", type.Identifier.ValueText) + " ", "новый член");
            case 15 when Pick<EnumMemberDeclarationSyntax>() is { } member:
                return (new TextSpan(member.SpanStart, 0), "Probe, ", "новое значение enum");
            case 16 when Pick<UsingDirectiveSyntax>() is { } directive:
                return (directive.Span, "", "удалён using");
            case 17 when Pick<AttributeListSyntax>() is { } attribute:
                return (attribute.Span, "", "удалён атрибут");
            case 18 when Pick<MemberDeclarationSyntax>(m => m.Parent is BaseTypeDeclarationSyntax && m is not EnumMemberDeclarationSyntax) is { } member:
                return (new TextSpan(member.SpanStart, 0), "[System.Obsolete] ", "член устарел");
            case 19 when Pick<BaseTypeDeclarationSyntax>() is { } type:
                return (type.Identifier.Span, random.Next(2) == 0 ? type.Identifier.ValueText + "Renamed" : TypeName().Replace("?", "").Replace("*", ""), "тип переименован");
            case 20 when Pick<BaseNamespaceDeclarationSyntax>() is { } space:
                return (space.Name.Span, space.Name + ".Probe", "другое пространство имён");
            case 21 when Pick<MemberDeclarationSyntax>(m => m.Parent is BaseNamespaceDeclarationSyntax) is { } type:
                string[] types = ["public class Probe { }", "internal static class ProbeExtensions { public static int Count(this object o) => 1; public static void Add(this object o, object x) { } }",
                    "internal class var { }", "public interface IDisposable { }", "public enum Type { A }", "namespace Linq { }", "public class String { }"];
                return (new TextSpan(type.FullSpan.End, 0), types[random.Next(types.Length)] + " ", "новый тип");
            case 22 when Pick<FieldDeclarationSyntax>() is { } field:
                return (field.Declaration.Type.Span, TypeName(), "другой тип поля");
            default:
                return (new TextSpan(root.FullSpan.End, 0), "\n// probe", "комментарий");
        }
    }
}
