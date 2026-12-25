using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfah.Fuzz;

/// <summary>Вид правки. Функция возвращает false, если применить её здесь не к чему.</summary>
internal sealed record Edit(string Name, int Weight, Func<EditContext, bool> Apply);

/// <summary>Правки, похожие на те, что делают люди и агенты. Каждая знает синтаксис, но не типы: часть из них код ломает.</summary>
internal static partial class Edits
{
    public static readonly Edit[] All =
    [
        new("тело: оператор", 10, InsertStatement),
        new("тело: вызов другого проекта", 8, InsertCall),
        new("тело: литерал", 6, ChangeLiteral),
        new("тело: оператор удалён", 4, RemoveStatement),
        new("член: добавить", 7, AddMember),
        new("член: удалить", 4, RemoveMember),
        new("поле для соседнего файла", 6, ShareField),
        new("член: переименовать везде", 6, c => Rename(c, everywhere: true)),
        new("член: переименовать объявление", 3, c => Rename(c, everywhere: false)),
        new("член по шаблону", 7, AddPattern),
        new("член: другой тип", 5, ChangeType),
        new("член: модификатор", 5, ChangeModifier),
        new("член: параметр", 4, ChangeParameter),
        new("только для зависимых", 16, BreakDependents),
        new("перегрузка", 9, AddOverload),
        new("константа", 6, ChangeConstant),
        new("перечисление", 5, ChangeEnum),
        new("базовый тип", 4, ChangeBase),
        new("интерфейс: новый член", 3, ExtendInterface),
        new("атрибут", 7, ChangeAttribute),
        new("nullable", 5, ChangeNullability),
        new("using", 5, ChangeUsing),
        new("partial", 4, SplitType),
        new("метод расширения", 5, ChangeExtension),
        new("оператор типа", 4, ChangeOperator),
        new("запись", 4, ChangeRecord),
        new("обобщение", 4, ChangeGeneric),
        new("пустые строки и комментарии", 16, ChangeTrivia),
        new("директива", 3, ChangeDirective),
        new("синтаксис сломан", 5, BreakSyntax),
        new("файл: добавить", 3, AddFile),
        new("файл: удалить", 2, DeleteFile),
        new("файл: переместить", 2, MoveFile),
        new("файл: взять из соседнего worktree", 3, TakeFile),
        new("проект", 3, ChangeProject),
    ];

    private static bool InsertStatement(EditContext c)
    {
        var type = c.Random.Next(9);
        var name = c.Fresh("local");
        var text = type switch
        {
            0 => $"int {name} = {c.Random.Next(100)};",
            1 => $"int {name};",
            2 => $"string {name} = null; _ = {name}.Length;",
            3 => $"string {name} = {c.Random.Next(10)};",
            4 => $"var {name} = new List<int> {{ 1, 2 }}.Where(x => x > {c.Random.Next(3)}).ToList(); _ = {name}.Count;",
            5 => $"if (DateTime.Now.Year > {c.Random.Next(3000)}) throw new InvalidOperationException(\"{name}\");",
            6 => $"{name}();",
            7 => $"Func<int, int> {name} = x => x + 1; _ = {name}(2);",
            _ => $"_ = nameof({name[..^1]});",
        };
        return IntoBody(c, _ => text);
    }

    private static bool InsertCall(EditContext c)
    {
        return IntoBody(c, path => c.AnyCall(path) is not { } call ? null : c.Random.Next(3) switch
        {
            0 => $"{call};",
            1 => $"var {c.Fresh("result")} = {call};",
            _ => $"_ = {call}.ToString();",
        });
    }

    private static bool IntoBody(EditContext c, Func<string, string?> create)
    {
        if (c.PickNode<BaseMethodDeclarationSyntax>(m => m.Body is { OpenBraceToken.IsMissing: false } || m.ExpressionBody is not null) is not var (path, method)
            || create(path) is not { } statement)
            return false;
        var note = $"{NameOf(method)}: {statement}";
        if (method.Body is { } body)
        {
            // Почти всегда в начало: после return новый код был бы недостижим.
            var position = body.Statements.Count > 0 && c.Chance(0.2) ? c.Pick(body.Statements).Span.End : body.OpenBraceToken.Span.End;
            return c.Replace(path, position, 0, "\n        " + statement, note);
        }
        var arrow = method.ExpressionBody!;
        var isVoid = method is not MethodDeclarationSyntax { ReturnType: var type } || type.ToString() == "void";
        var end = method.SemicolonToken.IsMissing ? arrow.Span.End : method.SemicolonToken.Span.End;
        return c.Replace(path, arrow.SpanStart, end - arrow.SpanStart,
            $"\n    {{\n        {statement}\n        {(isVoid ? "" : "return ")}{arrow.Expression};\n    }}", note);
    }

    private static bool ChangeLiteral(EditContext c)
    {
        if (c.PickNode<LiteralExpressionSyntax>(l => l.FirstAncestorOrSelf<AttributeSyntax>() is null) is not var (path, literal))
            return false;
        var text = literal.Kind() switch
        {
            // Длина файла чаще всего не меняется: на это попадается кэш, который смотрит на размер.
            SyntaxKind.NumericLiteralExpression => c.Chance(0.8) ? c.Random.Next(10).ToString() : "3000000000",
            SyntaxKind.StringLiteralExpression => c.Chance(0.7) ? $"\"s{c.Random.Next(100)}\"" : c.Random.Next(10).ToString(),
            SyntaxKind.TrueLiteralExpression => "false",
            SyntaxKind.FalseLiteralExpression => "true",
            SyntaxKind.NullLiteralExpression => "default",
            _ => "null",
        };
        return c.Replace(path, literal, text, $"{literal} → {text}");
    }

    private static bool RemoveStatement(EditContext c) =>
        c.PickNode<StatementSyntax>(s => s.Parent is BlockSyntax or GlobalStatementSyntax) is var (path, statement)
        && c.Replace(path, statement, "", "удалён " + Short(statement));

    private static bool AddMember(EditContext c)
    {
        if (c.PickType(t => t is not InterfaceDeclarationSyntax) is not var (path, type))
            return false;
        var name = c.Fresh("Member");
        var modifier = type.Modifiers.Any(SyntaxKind.StaticKeyword) ? "static " : c.Chance(0.3) ? "static " : "";
        var kind = c.AnyType(path);
        var member = c.Random.Next(8) switch
        {
            0 => $"public {modifier}{kind} {name}() => default!;",
            1 => $"public {modifier}{kind} {name}({c.AnyType(path)} value) => default!;",
            2 => $"public {modifier}{kind} {name} {{ get; set; }} = default!;",
            3 => $"private {modifier}{kind} {name.ToLowerInvariant()};",
            4 => $"public const int {name} = {c.Random.Next(50)};",
            5 => $"public {modifier}event Action? {name};",
            6 => $"public enum {name} {{ One, Two = One + {c.Random.Next(3)} }}",
            _ => $"public sealed class {name} {{ public {c.AnyType(path)} Value = default!; }}",
        };
        return c.AddMember(path, type, member, $"{type.Identifier.ValueText}: {member}");
    }

    /// <summary>Члены, которые компилятор ищет сам: из-за нового меняется смысл foreach, await, using, индексов и строк, где его имени нет.</summary>
    private static bool AddPattern(EditContext c)
    {
        if (c.PickType(t => t is ClassDeclarationSyntax or StructDeclarationSyntax or InterfaceDeclarationSyntax) is not var (path, type))
            return false;
        var kind = c.AnyType(path);
        var self = type.Identifier.ValueText + type.TypeParameterList;
        string[] forms =
        [
            "public IEnumerator<int> GetEnumerator() => default!;", "public IEnumerator<string> GetEnumerator(int start = 0) => default!;",
            "public IAsyncEnumerator<int> GetAsyncEnumerator() => default!;", "public System.Runtime.CompilerServices.TaskAwaiter GetAwaiter() => default;",
            "public System.Runtime.CompilerServices.TaskAwaiter<int> GetAwaiter() => default;", "public void Dispose() { }", "public ValueTask DisposeAsync() => default;",
            "public void Deconstruct(out int first, out string second) => (first, second) = (0, \"\");", $"public void Deconstruct(out int first, out {kind} second, out int third) => (first, second, third) = (0, default!, 0);",
            "public int Length => 0;", "public int Count => 0;", "public long Length => 0;", $"public {self} Slice(int start, int length) => this;", "public string Slice(int start, int length) => \"\";",
            $"public {kind} this[int index] => default!;", $"public {kind} this[Index index] => default!;", $"public {kind} this[Range range] => default!;", $"public void Add({kind} item) {{ }}",
            "public void AppendLiteral(object value) { }", $"public void AppendFormatted({kind} value) {{ }}", "public void AppendFormatted<T>(T value) { }", "public bool AppendFormatted(string value) => true;",
            "public ref int GetPinnableReference() => throw null!;", "public ref readonly byte GetPinnableReference() => throw null!;", $"public {kind} Current => default!;", "public bool MoveNext() => false;",
            $"public {self} Where(Func<int, bool> filter) => this;", $"public {kind} Select(Func<int, int> map) => default!;", "public override string ToString() => \"\";", $"public bool Equals({self} other) => false;",
            $"public {type.Identifier.ValueText}() {{ }}", $"private {type.Identifier.ValueText}(int hidden) {{ }}", $"internal {type.Identifier.ValueText}({kind} value) {{ }}",
        ];
        var member = c.Pick(forms);
        if (type is InterfaceDeclarationSyntax && member.Contains($" {type.Identifier.ValueText}(", StringComparison.Ordinal))
            return false;
        return c.AddMember(path, type, member, $"{type.Identifier.ValueText}: {member}");
    }

    private static bool RemoveMember(EditContext c) =>
        c.PickMember() is var (path, member) && c.Replace(path, member, "", "удалён " + Short(member));

    /// <summary>
    /// Поле, которое объявлено в одном файле, а пишется и читается в другом: предупреждение о нём (CS0649, CS0414)
    /// зависит от тел в обоих файлах.
    /// </summary>
    private static bool ShareField(EditContext c)
    {
        static bool IsShared(MemberDeclarationSyntax m) => m is FieldDeclarationSyntax && m.Modifiers.Any(SyntaxKind.InternalKeyword) && m.Modifiers.Any(SyntaxKind.StaticKeyword)
            && m.Parent is TypeDeclarationSyntax { TypeParameterList: null, Parent: BaseNamespaceDeclarationSyntax };
        string file, type, field;
        if (c.Chance(0.6) && c.PickNode<MemberDeclarationSyntax>(IsShared) is var (known, declared))
        {
            (file, type, field) = (known, ((TypeDeclarationSyntax)declared.Parent!).Identifier.ValueText, IdentifierOf(declared).ValueText);
            if (c.Chance(0.2))
                return c.Replace(known, declared, "", "удалён " + Short(declared));
        }
        else
        {
            if (c.PickType(t => t is ClassDeclarationSyntax { TypeParameterList: null, Parent: BaseNamespaceDeclarationSyntax } && !t.Modifiers.Any(SyntaxKind.FileKeyword)) is not var (path, owner))
                return false;
            (file, type, field) = (path, owner.Identifier.ValueText, c.Fresh("Shared"));
            var text = c.Pick(new[] { $"internal static int {field};", $"internal static object? {field};", $"internal static int {field} = 1;" });
            c.AddMember(path, owner, text, $"{type}: {text}");
            if (c.Chance(0.3))
                return true;
        }
        var project = c.State.Projects.Owner(file);
        var methods = c.State.Sources.Where(p => p != file && c.State.Projects.Owner(p) == project)
            .SelectMany(p => c.Tree(p).DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Body is { OpenBraceToken.IsMissing: false }).Select(m => (Path: p, Method: m))).ToList();
        if (methods.Count == 0)
            return c.Note.Length > 0;
        var (target, method) = c.Pick(methods);
        var use = c.Chance(0.6) ? $"{type}.{field} = default!;" : $"_ = {type}.{field};";
        var note = $"{target}: {NameOf(method)}: {use}";
        c.Replace(target, method.Body!.OpenBraceToken.Span.End, 0, "\n        " + use, note);
        return true;
    }

    private static bool Rename(EditContext c, bool everywhere)
    {
        var target = c.Chance(0.75)
            ? c.PickNode<MemberDeclarationSyntax>(m => IdentifierOf(m).ValueText is { Length: > 1 })
            : c.PickNode<MemberDeclarationSyntax>(m => m is BaseTypeDeclarationSyntax && IdentifierOf(m).ValueText.Length > 1);
        if (target is not var (path, node))
            return false;
        var identifier = IdentifierOf(node);
        var (old, name) = (identifier.ValueText, NewName(c, identifier.ValueText));
        if (!everywhere)
            return c.Replace(path, identifier, name, $"{old} → {name} только в объявлении");

        var forgotten = c.Chance(0.15) ? c.TryPick(c.State.Sources.Where(p => p != path)) : null;
        foreach (var file in c.State.Sources.Where(p => p != forgotten).ToList())
        {
            var text = c.State.Files[file];
            if (!text.Contains(old, StringComparison.Ordinal))
                continue;
            foreach (var token in c.Tree(file).DescendantTokens(descendIntoTrivia: true).Where(t => t.IsKind(SyntaxKind.IdentifierToken) && t.ValueText == old).Reverse())
                text = string.Concat(text.AsSpan(0, token.SpanStart), name, text.AsSpan(token.Span.End));
            c.Set(file, text, "");
        }
        c.Note = $"{path}: {old} → {name} везде{(forgotten is null ? "" : ", кроме " + forgotten)}";
        return true;
    }

    /// <summary>
    /// Меняет то, чем пользуются только зависимые проекты: свой проект остаётся целым, а ошибка или предупреждение
    /// должны появиться у зависимых. Если сломать сам проект, до зависимых проверка не дойдёт вовсе.
    /// </summary>
    private static bool BreakDependents(EditContext c)
    {
        var projects = c.State.Projects;
        var roots = projects.All.Where(p => projects.Dependents[p].Length > 0).ToList();
        if (roots.Count == 0)
            return false;
        var project = c.Pick(roots);
        // Половина правок достаётся тому, чем пользуются только транзитивные зависимые: их забыть легче всего.
        var distant = projects.Dependents[project].Where(p => !projects.IsDirect(p, project)).ToList();
        var transitive = distant.Count > 0 && c.Chance(0.5);
        Dictionary<string, int> Names(Func<string?, bool> owner) =>
            c.State.Sources.Where(p => owner(projects.Owner(p))).SelectMany(p => c.Tree(p).DescendantTokens()).Where(t => t.IsKind(SyntaxKind.IdentifierToken))
                .GroupBy(t => t.ValueText).ToDictionary(g => g.Key, g => g.Count());
        var own = Names(owner => owner == project);
        var near = Names(owner => owner is not null && projects.Dependents[project].Contains(owner) && projects.IsDirect(owner, project));
        var used = transitive ? Names(owner => owner is not null && distant.Contains(owner)) : near;
        var targets = c.State.Sources.Where(p => projects.Owner(p) == project)
            .SelectMany(p => c.Tree(p).DescendantNodes().OfType<MemberDeclarationSyntax>().Select(node => (Path: p, Node: node)))
            .Where(m => IdentifierOf(m.Node).ValueText is { Length: > 0 } name && own[name] == 1 && used.ContainsKey(name) && !(transitive && near.ContainsKey(name))).ToList();
        if (targets.Count == 0)
            return false;
        var (path, member) = c.Pick(targets);
        var identifier = IdentifierOf(member);
        switch (c.Random.Next(6))
        {
            case 0:
                return c.Replace(path, member, "", $"удалён {Short(member)}");
            case 1:
                var name = NewName(c, identifier.ValueText);
                return c.Replace(path, identifier, name, $"{identifier} → {name} только в своём проекте");
            case 2 when member.Modifiers.FirstOrDefault(m => m.IsKind(SyntaxKind.PublicKeyword)) is { Span.Length: > 0 } access:
                return c.Replace(path, access, "internal", $"{Short(member)}: internal");
            case 3 when member is MethodDeclarationSyntax { ParameterList: { CloseParenToken.IsMissing: false } list }:
                var parameter = (list.Parameters.Count > 0 ? "int added, " : "int added");
                return c.Replace(path, list.OpenParenToken.Span.End, 0, list.Parameters.FirstOrDefault()?.Modifiers.Any(SyntaxKind.ThisKeyword) == true ? "" : parameter, $"{Short(member)}: параметр added");
            case 4 when member is MethodDeclarationSyntax { ReturnType: var type } && type.ToString() != "void":
                return c.Replace(path, type, type is NullableTypeSyntax nullable ? nullable.ElementType.ToString() : type + "?", $"{Short(member)}: {type} с другим nullable");
            default:
                var attribute = c.Chance(0.5) ? "[Obsolete]" : "[Obsolete(\"нельзя\", true)]";
                return c.Replace(path, member.SpanStart, 0, attribute + " ", $"{Short(member)}: {attribute}");
        }
    }

    /// <summary>В половине случаев имя той же длины: размер файла не меняется, и кэш, который смотрит на размер, ошибётся.</summary>
    private static string NewName(EditContext c, string old) =>
        c.Chance(0.5) ? old[..^1] + (old[^1] == 'x' ? 'z' : 'x') : c.Fresh("Renamed");

    private static bool ChangeType(EditContext c)
    {
        if (c.PickNode<TypeSyntax>(t => t.Parent is MethodDeclarationSyntax or PropertyDeclarationSyntax or ParameterSyntax or DelegateDeclarationSyntax or IndexerDeclarationSyntax
                || t.Parent is VariableDeclarationSyntax { Parent: FieldDeclarationSyntax }) is not var (path, type))
            return false;
        var text = c.AnyType(path);
        return c.Replace(path, type, text, $"{Short(type.Parent!)}: {type} → {text}");
    }

    private static bool ChangeModifier(EditContext c)
    {
        if (c.PickNode<MemberDeclarationSyntax>(m => m.Modifiers.Count > 0) is not var (path, member))
            return false;
        if (c.Chance(0.55) && member.Modifiers.FirstOrDefault(m => m.Kind() is SyntaxKind.PublicKeyword or SyntaxKind.InternalKeyword or SyntaxKind.PrivateKeyword or SyntaxKind.ProtectedKeyword) is { Span.Length: > 0 } access)
        {
            string[] levels = ["public", "internal", "private", "protected", "protected internal"];
            var level = c.Pick(levels);
            return c.Replace(path, access, level, $"{Short(member)}: {access} → {level}");
        }
        string[] others = ["static", "virtual", "abstract", "override", "sealed", "readonly", "async", "new", "partial", "unsafe", "required"];
        var modifier = c.Pick(others);
        if (member.Modifiers.FirstOrDefault(m => m.ValueText == modifier) is { Span.Length: > 0 } present)
            return c.Replace(path, present, "", $"{Short(member)}: без {modifier}");
        return c.Replace(path, member.Modifiers.Last().Span.End, 0, " " + modifier, $"{Short(member)}: {modifier}");
    }

    private static bool ChangeParameter(EditContext c)
    {
        if (c.PickNode<ParameterListSyntax>(l => l.Parent is MemberDeclarationSyntax && !l.CloseParenToken.IsMissing) is not var (path, list))
            return false;
        if (list.Parameters.Count > 0 && c.Chance(0.4))
        {
            var kept = list.Parameters.RemoveAt(c.Random.Next(list.Parameters.Count));
            return c.Replace(path, list, $"({string.Join(", ", kept.Select(p => p.ToString()))})", $"{NameOf(list.Parent!)}: параметров {list.Parameters.Count} → {kept.Count}");
        }
        string[] forms = [$"int {c.Fresh("extra")} = {c.Random.Next(9)}", $"{c.AnyType(path)} {c.Fresh("extra")}", $"params int[] {c.Fresh("extra")}", $"out int {c.Fresh("extra")}"];
        var parameter = c.Pick(forms);
        return c.Replace(path, list.CloseParenToken.SpanStart, 0, (list.Parameters.Count > 0 ? ", " : "") + parameter, $"{NameOf(list.Parent!)}: параметр {parameter}");
    }

    /// <summary>Перегрузка с другими типами параметров и часто с другим результатом: вызовы молча переходят на неё.</summary>
    private static bool AddOverload(EditContext c)
    {
        if (c.PickNode<MethodDeclarationSyntax>(m => m.ParameterList.Parameters.Count > 0 && m.Parent is TypeDeclarationSyntax and not InterfaceDeclarationSyntax && !m.Modifiers.Any(SyntaxKind.OverrideKeyword)) is not var (path, method))
            return false;
        var parameters = method.ParameterList.Parameters.Select(p => p.ToString()).ToArray();
        var index = c.Random.Next(parameters.Length);
        var changed = method.ParameterList.Parameters[index];
        var type = Neighbour(c, changed.Type?.ToString() ?? "object");
        var self = changed.Modifiers.Any(SyntaxKind.ThisKeyword) ? "this " : "";
        parameters[index] = $"{self}{type} {changed.Identifier.ValueText}";
        if (c.Chance(0.2))
            parameters[^1] += parameters[^1].Contains('=') ? "" : " = default!";
        var result = c.Chance(0.5) ? method.ReturnType.ToString() : c.AnyType(path);
        var modifiers = string.Join(' ', method.Modifiers.Where(m => m.Kind() is not (SyntaxKind.PartialKeyword or SyntaxKind.AbstractKeyword or SyntaxKind.AsyncKeyword)).Select(m => m.ValueText));
        var body = result == "void" ? "{ }" : "=> default!;";
        var text = $"{modifiers} {result} {method.Identifier.ValueText}{method.TypeParameterList}({string.Join(", ", parameters)}) {method.ConstraintClauses} {body}";
        return c.Replace(path, method.Span.End, 0, $"\n\n    {text.Trim()}", text.Trim());
    }

    private static string Neighbour(EditContext c, string type)
    {
        string[] near = type switch
        {
            "object" => ["int", "string", "long", "IComparable", "T"],
            "long" => ["int", "byte", "object", "double"],
            "double" => ["int", "float", "decimal", "long"],
            "int" => ["byte", "long", "object", "short", "int?"],
            "string" => ["object", "ReadOnlySpan<char>", "string?", "IEnumerable<char>"],
            "Action" => ["Func<object>", "Func<Task>", "Func<int, int>"],
            "Func<int>" => ["Func<long>", "Func<object>", "Func<byte>", "System.Linq.Expressions.Expression<Func<int>>"],
            _ => type.StartsWith("IEnumerable<", StringComparison.Ordinal) ? ["List" + type[11..], "IReadOnlyList" + type[11..], "ReadOnlySpan" + type[11..], "object"] : ["object", type + "?", "int", "IComparable"],
        };
        return c.Pick(near);
    }

    private static bool ChangeConstant(EditContext c)
    {
        if (c.PickNode<VariableDeclaratorSyntax>(v => v is { Initializer: not null, Parent.Parent: FieldDeclarationSyntax field } && field.Modifiers.Any(SyntaxKind.ConstKeyword)) is not var (path, variable))
            return false;
        var type = ((VariableDeclarationSyntax)variable.Parent!).Type.ToString();
        string[] values = type switch
        {
            "string" => ["\"\"", "null", $"\"p{c.Random.Next(100)}\""],
            "bool" => ["true", "false", "!true"],
            _ => ["0", "1", "10", "100", "200", "300", "-1", "int.MaxValue", "1 + 1", "1 / 0"],
        };
        var value = c.Pick(values);
        return c.Replace(path, variable.Initializer!.Value, value, $"{variable.Identifier.ValueText} = {value}");
    }

    private static bool ChangeEnum(EditContext c)
    {
        if (c.PickNode<EnumDeclarationSyntax>(e => !e.CloseBraceToken.IsMissing) is not var (path, type))
            return false;
        var name = type.Identifier.ValueText;
        var member = type.Members.Count > 0 ? c.Pick(type.Members) : null;
        switch (c.Random.Next(member is null ? 1 : 5))
        {
            case 0:
                var added = c.Fresh("Value");
                return c.Replace(path, type.CloseBraceToken.SpanStart, 0, $"{(type.Members.Count > 0 && type.Members.SeparatorCount < type.Members.Count ? ", " : "")}{added}{(c.Chance(0.3) ? " = 1" : "")},\n", $"{name}: {added}");
            case 1:
                return c.Replace(path, member!.SpanStart, NextStart(type, member) - member.SpanStart, "", $"{name}: без {member}");
            case 2:
                var renamed = c.Fresh("Value");
                return c.Replace(path, member!.Identifier, renamed, $"{name}: {member.Identifier} → {renamed}");
            case 3:
                var value = c.Random.Next(4).ToString();
                return c.Replace(path, member!, $"{member!.Identifier.ValueText} = {value}", $"{name}: {member.Identifier} = {value}");
            default:
                string[] bases = [" : byte", " : long", " : string"];
                return type.BaseList is { } list ? c.Replace(path, list, "", $"{name}: без базового типа")
                    : c.Replace(path, type.Identifier.Span.End, 0, c.Pick(bases), $"{name}: другой базовый тип");
        }

        static int NextStart(EnumDeclarationSyntax type, EnumMemberDeclarationSyntax member)
        {
            var next = type.Members.IndexOf(member) + 1;
            return next < type.Members.Count ? type.Members[next].SpanStart : type.CloseBraceToken.SpanStart;
        }
    }

    private static bool ChangeBase(EditContext c)
    {
        if (c.PickType(t => t.Identifier.Span.Length > 0) is not var (path, type))
            return false;
        var name = type.Identifier.ValueText;
        if (type.BaseList is { Types.Count: > 0 } list)
        {
            if (list.Types.Count == 1 || c.Chance(0.3))
                return c.Replace(path, list, "", $"{name}: без базовых типов");
            var kept = list.Types.RemoveAt(c.Random.Next(list.Types.Count));
            return c.Replace(path, list, $": {string.Join(", ", kept.Select(t => t.ToString()))}", $"{name}: {kept}");
        }
        var declared = c.VisibleTypes(path);
        var added = declared.Count > 0 && c.Chance(0.6) ? c.Pick(declared) : c.Pick(new[] { "IDisposable", "IComparable", "IEquatable<int>", "Exception", "object", "ICloneable" });
        var position = type.ParameterList?.Span.End ?? type.TypeParameterList?.Span.End ?? type.Identifier.Span.End;
        return c.Replace(path, position, 0, " : " + added, $"{name}: {added}");
    }

    private static bool ExtendInterface(EditContext c)
    {
        if (c.PickType(t => t is InterfaceDeclarationSyntax) is not var (path, type))
            return false;
        var name = c.Fresh("Member");
        var kind = c.AnyType(path);
        var member = c.Random.Next(4) switch
        {
            0 => $"{kind} {name}();",
            1 => $"{kind} {name} {{ get; }}",
            2 => $"{kind} {name}() => default!;",
            _ => $"static abstract {kind} {name}();",
        };
        return c.AddMember(path, type, member, $"{type.Identifier.ValueText}: {member}");
    }

    private static bool ChangeAttribute(EditContext c)
    {
        if (c.Chance(0.3) && c.PickNode<AttributeListSyntax>() is var (from, list))
            return c.Replace(from, list, "", "удалён " + list);
        if (c.Chance(0.1) && c.State.Projects.All.Length > 0)
        {
            var project = c.Pick(c.State.Projects.All);
            var friend = Path.GetFileNameWithoutExtension(c.Pick(c.State.Projects.All));
            var file = Projects.Folder(project) + "Friends.cs";
            var line = c.Chance(0.8) ? $"[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"{friend}\")]\n" : "[assembly: CLSCompliant(true)]\n";
            return c.Set(file, line, line.Trim());
        }
        if (c.PickNode<MemberDeclarationSyntax>(m => m is BaseTypeDeclarationSyntax || m.Parent is TypeDeclarationSyntax) is not var (path, member))
            return false;
        string[] any = ["[Obsolete]", $"[Obsolete(\"{c.Fresh("why")}\")]", "[Obsolete(\"нельзя\", true)]", $"[System.Diagnostics.CodeAnalysis.Experimental(\"EXP{c.Random.Next(9)}\")]"];
        string[] type = [.. any, "[Flags]", "[AttributeUsage(AttributeTargets.Class)]", "[System.Runtime.CompilerServices.InlineArray(4)]", "[Serializable]"];
        string[] method = [.. any, "[System.Diagnostics.Conditional(\"DEBUG\")]", "[System.Diagnostics.Conditional(\"NEVER\")]", "[System.Diagnostics.CodeAnalysis.DoesNotReturn]",
            "[return: System.Diagnostics.CodeAnalysis.MaybeNull]", "[return: System.Diagnostics.CodeAnalysis.NotNull]", "[System.Runtime.CompilerServices.OverloadResolutionPriority(1)]"];
        var attribute = c.Pick(member switch { BaseTypeDeclarationSyntax => type, MethodDeclarationSyntax => method, _ => any });
        return c.Replace(path, member.SpanStart, 0, attribute + "\n    ", $"{Short(member)}: {attribute}");
    }

    private static bool ChangeNullability(EditContext c)
    {
        if (c.Chance(0.25))
        {
            if (c.PickFile() is not { } file)
                return false;
            string[] forms = ["#nullable disable", "#nullable enable", "#nullable restore", "#nullable enable annotations", "#nullable disable warnings"];
            var form = c.Pick(forms);
            return c.Replace(file, 0, 0, form + "\n", form);
        }
        if (c.PickNode<TypeSyntax>(t => t.Parent is MethodDeclarationSyntax or PropertyDeclarationSyntax or ParameterSyntax or NullableTypeSyntax or TypeArgumentListSyntax && t.ToString() != "void") is not var (path, type))
            return false;
        return type.Parent is NullableTypeSyntax nullable ? c.Replace(path, nullable, type.ToString(), $"{nullable} → {type}")
            : type is NullableTypeSyntax inner ? c.Replace(path, inner, inner.ElementType.ToString(), $"{inner} → {inner.ElementType}")
            : c.Replace(path, type, type + "?", $"{type} → {type}?");
    }

    private static bool ChangeUsing(EditContext c)
    {
        if (c.PickFile() is not { } path)
            return false;
        var root = c.Tree(path);
        if (root.Usings.Count > 0 && c.Chance(0.4))
        {
            var removed = c.Pick(root.Usings);
            return c.Replace(path, removed, "", "без " + removed);
        }
        var names = c.State.Sources.SelectMany(p => c.Tree(p).DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>()).Select(n => n.Name.ToString()).Distinct().Order(StringComparer.Ordinal).ToList();
        var space = names.Count > 0 && c.Chance(0.6) ? c.Pick(names) : c.Pick(new[] { "System.Text", "System.Globalization", "System.Numerics", "System.Collections" });
        var types = c.VisibleTypes(path);
        var text = c.Random.Next(4) switch
        {
            0 => $"global using {space};",
            1 when types.Count > 0 && names.Count > 0 => $"using static {c.Pick(names)}.{c.Pick(types)};",
            2 => $"using {c.Pick(new[] { "List", "Order", "Money", "Text", "Status" })} = {c.Pick(new[] { "System.Text.StringBuilder", "System.Int32", "System.Collections.ArrayList" })};",
            _ => $"using {space};",
        };
        return c.Replace(path, root.Usings.Count > 0 ? root.Usings[0].SpanStart : root.Members.FirstOrDefault()?.SpanStart ?? 0, 0, text + "\n", text);
    }

    /// <summary>Переносит член в новый файл с частью того же типа, а иногда портит уже разделённый тип.</summary>
    private static bool SplitType(EditContext c)
    {
        if (c.Chance(0.3) && c.PickType(t => t.Modifiers.Any(SyntaxKind.PartialKeyword)) is var (other, part))
            return c.Replace(other, part.Modifiers.First(m => m.IsKind(SyntaxKind.PartialKeyword)), "", $"{part.Identifier.ValueText}: без partial");
        if (c.PickMember(m => m.Parent!.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax) is not var (path, member))
            return false;
        var type = (TypeDeclarationSyntax)member.Parent!;
        var root = c.Tree(path);
        var space = type.FirstAncestorOrSelf<BaseNamespaceDeclarationSyntax>()?.Name.ToString();
        var keyword = type is RecordDeclarationSyntax record ? $"record {record.ClassOrStructKeyword.ValueText}".TrimEnd() : type.Keyword.ValueText;
        var shared = string.Join(' ', type.Modifiers.Where(m => m.Kind() is not SyntaxKind.PartialKeyword).Select(m => m.ValueText));
        var file = $"{path[..^3]}.Part{c.Random.Next(10)}.cs";
        var content = $"{string.Concat(root.Usings.Select(u => u + "\n"))}\n{(space is null ? "" : $"namespace {space};\n\n")}{shared} partial {keyword} {type.Identifier.ValueText}{type.TypeParameterList}\n{{\n    {member}\n}}\n";
        c.Replace(path, member, "", $"{Short(member)} → {file}");
        if (!type.Modifiers.Any(SyntaxKind.PartialKeyword))
            c.Replace(path, type.Modifiers.Count > 0 ? type.Modifiers.Last().Span.End : type.Keyword.SpanStart, 0, type.Modifiers.Count > 0 ? " partial" : "partial ", "");
        return c.Set(file, content, "");
    }

    private static bool ChangeExtension(EditContext c)
    {
        if (c.Chance(0.3) && c.PickNode<ParameterSyntax>(p => p.Modifiers.Any(SyntaxKind.ThisKeyword)) is var (from, self))
            return c.Replace(from, self.Modifiers.First(m => m.IsKind(SyntaxKind.ThisKeyword)), "", $"{self}: без this");
        if (c.PickType(t => t is ClassDeclarationSyntax { TypeParameterList: null, Parent: BaseNamespaceDeclarationSyntax } && t.Modifiers.Any(SyntaxKind.StaticKeyword)) is not var (path, type))
            return false;
        // Имя существующего метода: новое расширение спорит с ним за вызовы.
        var known = c.VisibleTrees(path).SelectMany(t => t.DescendantNodes().OfType<MethodDeclarationSyntax>()).Select(m => m.Identifier.ValueText).Where(n => n.Length > 0).Distinct().ToList();
        var name = known.Count > 0 && c.Chance(0.75) ? c.Pick(known) : c.Pick(new[] { "Select", "Where", "ToString", "Take" });
        var result = c.AnyType(path);
        var receiver = c.AnyType(path);
        var member = c.Chance(0.25)
            ? $"extension({receiver} self) {{ public {result} {name}() => default!; }}"
            : $"public static {result} {name}(this {receiver} self) => default!;";
        return c.AddMember(path, type, member, $"{type.Identifier.ValueText}: {member}");
    }

    private static bool ChangeOperator(EditContext c)
    {
        if (c.Chance(0.35) && c.PickNode<MemberDeclarationSyntax>(m => m is OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax) is var (from, old))
        {
            if (old is ConversionOperatorDeclarationSyntax conversion && c.Chance(0.6))
            {
                var kind = conversion.ImplicitOrExplicitKeyword.IsKind(SyntaxKind.ImplicitKeyword) ? "explicit" : "implicit";
                return c.Replace(from, conversion.ImplicitOrExplicitKeyword, kind, $"{Short(old)}: {kind}");
            }
            return c.Replace(from, old, "", "удалён " + Short(old));
        }
        if (c.PickType(t => t is ClassDeclarationSyntax or StructDeclarationSyntax or RecordDeclarationSyntax && !t.Modifiers.Any(SyntaxKind.StaticKeyword)) is not var (path, type))
            return false;
        var name = type.Identifier.ValueText + type.TypeParameterList;
        var other = c.Pick(new[] { "int", "string", "decimal", "bool", "double" });
        var member = c.Random.Next(5) switch
        {
            0 => $"public static implicit operator {other}({name} value) => default!;",
            1 => $"public static implicit operator {name}({other} value) => default!;",
            2 => $"public static {name} operator +({name} left, {other} right) => left;",
            3 => $"public static bool operator true({name} value) => true; public static bool operator false({name} value) => false;",
            _ => $"public static bool operator <({name} left, {name} right) => false; public static bool operator >({name} left, {name} right) => false;",
        };
        return c.AddMember(path, type, member, $"{name}: {member}");
    }

    private static bool ChangeRecord(EditContext c)
    {
        if (c.PickType(t => t is RecordDeclarationSyntax or ClassDeclarationSyntax && !t.Modifiers.Any(SyntaxKind.StaticKeyword)) is not var (path, type))
            return false;
        var name = type.Identifier.ValueText;
        if (type is not RecordDeclarationSyntax record)
            return c.Replace(path, type.Keyword, "record", $"{name}: class → record");
        if (record.ParameterList is { } list && c.Chance(0.6))
        {
            var parameter = $"{c.AnyType(path)} {c.Fresh("Part")}{(c.Chance(0.4) ? " = default!" : "")}";
            return list.Parameters.Count > 1 && c.Chance(0.35)
                ? c.Replace(path, list, $"({string.Join(", ", list.Parameters.Reverse().Select(p => p.ToString()))})", $"{name}: параметры в обратном порядке")
                : c.Replace(path, list.CloseParenToken.SpanStart, 0, (list.Parameters.Count > 0 ? ", " : "") + parameter, $"{name}: {parameter}");
        }
        return record.ClassOrStructKeyword.Span.Length > 0
            ? c.Replace(path, record.ClassOrStructKeyword, "", $"{name}: record")
            : c.Replace(path, record.Keyword, c.Chance(0.5) ? "class" : "record struct", $"{name}: больше не record");
    }

    private static bool ChangeGeneric(EditContext c)
    {
        switch (c.Random.Next(4))
        {
            case 0 when c.PickNode<TypeParameterConstraintClauseSyntax>() is var (path, clause):
                return c.Replace(path, clause, "", "без " + clause);
            case 1 when c.PickNode<TypeParameterConstraintClauseSyntax>() is var (path, clause):
                var kind = c.Pick(new[] { "struct", "class", "notnull", "unmanaged", "new()", "IDisposable", "Enum" });
                return c.Replace(path, clause, $"where {clause.Name} : {kind}", $"where {clause.Name} : {kind}");
            case 2 when c.PickNode<TypeParameterSyntax>(p => p.VarianceKeyword.Span.Length > 0) is var (path, parameter):
                var variance = parameter.VarianceKeyword.IsKind(SyntaxKind.InKeyword) ? "out" : "in";
                return c.Chance(0.5) ? c.Replace(path, parameter, parameter.Identifier.ValueText, $"{parameter}: без вариантности") : c.Replace(path, parameter.VarianceKeyword, variance, $"{parameter} → {variance}");
            default:
                if (c.PickNode<TypeParameterListSyntax>(l => !l.GreaterThanToken.IsMissing) is not var (file, list))
                    return false;
                return c.Replace(file, list.GreaterThanToken.SpanStart, 0, ", TExtra", $"{NameOf(list.Parent!)}: лишний параметр типа");
        }
    }

    /// <summary>Смысл кода прежний, но диагностики переезжают на другие строки.</summary>
    private static bool ChangeTrivia(EditContext c)
    {
        if (c.PickFile() is not { } path)
            return false;
        var text = c.State.Files[path];
        if (c.Chance(0.1))
            return text.Contains("\r\n", StringComparison.Ordinal)
                ? c.Set(path, text.Replace("\r\n", "\n", StringComparison.Ordinal), "концы строк LF")
                : c.Set(path, text.Replace("\n", "\r\n", StringComparison.Ordinal), "концы строк CRLF");
        var nodes = c.Tree(path).DescendantNodes().Where(n => n is MemberDeclarationSyntax or StatementSyntax && n.Span.Length > 0).ToList();
        var position = nodes.Count == 0 ? 0 : c.Pick(nodes).SpanStart;
        string[] forms = ["\n\n", "\n", "\n\n\n", "  ", $"// {c.Fresh("note")}\n", $"/* {c.Fresh("note")} */ ", $"/// <summary><see cref=\"{c.Fresh("Missing")}\"/></summary>\n"];
        var form = c.Pick(forms);
        // Пустая строка встаёт перед строкой целиком и не трогает её отступ, как при обычной правке.
        if (form.Trim().Length == 0 && form.Contains('\n', StringComparison.Ordinal) && position > 0)
            position = text.LastIndexOf('\n', position - 1) + 1;
        return c.Replace(path, position, 0, form, "вставлено " + form.Replace("\n", "⏎", StringComparison.Ordinal));
    }

    private static bool ChangeDirective(EditContext c)
    {
        if (c.PickNode<MemberDeclarationSyntax>() is not var (path, member))
            return false;
        var (before, after) = c.Pick(new[]
        {
            ("\n#pragma warning disable CS0618, CS8600, CS8602, CS0219\n", ""), ("\n#if NEVER\n", "\n#endif\n"), ("\n#if DEBUG\n", "\n#endif\n"),
            ("\n#warning проверка\n", ""), ("\n#line 500 \"other.cs\"\n", "\n#line default\n"), ("\n#region part\n", "\n#endregion\n"),
        });
        var (start, end) = (member.SpanStart, member.Span.End);
        c.Replace(path, end, 0, after, $"{before.Trim()} вокруг {Short(member)}");
        return c.Replace(path, start, 0, before, "");
    }

    private static bool BreakSyntax(EditContext c)
    {
        if (c.PickFile() is not { } path)
            return false;
        var tokens = c.Tree(path).DescendantTokens().Where(t => t.Span.Length > 0).ToList();
        if (tokens.Count == 0)
            return false;
        var marks = tokens.Where(t => t.Kind() is SyntaxKind.SemicolonToken or SyntaxKind.CloseBraceToken or SyntaxKind.CloseParenToken or SyntaxKind.OpenBraceToken).ToList();
        var token = marks.Count > 0 && c.Chance(0.7) ? c.Pick(marks) : c.Pick(tokens);
        return c.Chance(0.75)
            ? c.Replace(path, token, "", $"удалён токен {token}, позиция {token.SpanStart}")
            : c.Replace(path, token.SpanStart, 0, c.Pick(new[] { "}", "{", ")", "class ", "\"", "<<<<<<< HEAD\n", "/*" }), $"мусор перед {token}, позиция {token.SpanStart}");
    }

    private static bool AddFile(EditContext c)
    {
        if (c.PickFile() is not { } near)
            return false;
        var name = c.Fresh("Extra");
        var path = Projects.Folder(near) + name + ".cs";
        var space = c.Tree(near).DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString() ?? "Extra";
        var call = c.AnyCall(near) ?? "0";
        var usings = string.Concat(c.Tree(near).Usings.Select(u => u + "\n"));
        return c.Set(path, $"{usings}\nnamespace {space};\n\npublic static class {name}\n{{\n    public static object? Value() => {(call.Contains('(') && c.Chance(0.6) ? $"nameof({call[..call.IndexOf('(')]})" : c.Random.Next(9))};\n\n    public static {c.AnyType(near)} Make({c.AnyType(near)} value) => default!;\n}}\n", "новый файл");
    }

    private static bool DeleteFile(EditContext c) => c.PickFile() is { } path && c.Set(path, null, "удалён");

    private static bool MoveFile(EditContext c)
    {
        if (c.PickFile() is not { } path || c.State.Projects.All.Length == 0)
            return false;
        var text = c.State.Files[path];
        var folder = c.Chance(0.5) ? Projects.Folder(path) + "Moved/" : Projects.Folder(c.Pick(c.State.Projects.All));
        var target = folder + Path.GetFileName(path);
        if (c.State.Files.ContainsKey(target))
            target = folder + c.Fresh("Moved") + ".cs";
        if (c.Chance(0.8))
            c.Set(path, null, $"→ {target}");
        return c.Set(target, text, $"копия {path}");
    }

    private static bool TakeFile(EditContext c)
    {
        if (c.Others.Count == 0)
            return false;
        var other = c.Pick(c.Others);
        var path = c.TryPick(other.Sources.Where(p => !c.State.Files.TryGetValue(p, out var own) || own != other.Files[p]));
        return path is not null && c.Set(path, other.Files[path], "взят из соседнего worktree");
    }

    private static bool ChangeProject(EditContext c)
    {
        if (c.State.Projects.All.Length == 0)
            return false;
        var path = c.Pick(c.State.Projects.All);
        var text = c.State.Files[path];
        if (c.Chance(0.2) && c.State.Files.TryGetValue(".editorconfig", out var config))
        {
            var line = $"dotnet_diagnostic.{c.Pick(new[] { "CS0219", "CS0168", "CS0618", "CS8600", "CS8602", "CS0414" })}.severity = {c.Pick(new[] { "error", "none", "warning" })}\n";
            return c.Set(".editorconfig", config + "\n[*.cs]\n" + line, line.Trim());
        }
        var references = State.ProjectReference().Matches(text);
        if (references.Count > 0 && c.Chance(0.2))
        {
            var match = references[c.Random.Next(references.Count)];
            return match.Value.EndsWith("/>", StringComparison.Ordinal) && c.Replace(path, match.Index, match.Length, "", "без " + match.Value);
        }
        var end = text.LastIndexOf("</Project>", StringComparison.Ordinal);
        string[] options =
        [
            "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>", "<Nullable>disable</Nullable>", "<Nullable>warnings</Nullable>", "<DefineConstants>$(DefineConstants);NEVER</DefineConstants>",
            "<NoWarn>$(NoWarn);CS0618;CS8602</NoWarn>", "<LangVersion>12</LangVersion>", "<ImplicitUsings>disable</ImplicitUsings>", "<WarningsAsErrors>nullable</WarningsAsErrors>", "<CheckForOverflowUnderflow>true</CheckForOverflowUnderflow>",
        ];
        var option = c.Pick(options);
        return end >= 0 && c.Replace(path, end, 0, $"  <PropertyGroup>{option}</PropertyGroup>\n", option);
    }

    public static SyntaxToken IdentifierOf(SyntaxNode node) => node switch
    {
        BaseTypeDeclarationSyntax type => type.Identifier,
        MethodDeclarationSyntax method => method.Identifier,
        PropertyDeclarationSyntax property => property.Identifier,
        EventDeclarationSyntax declaration => declaration.Identifier,
        DelegateDeclarationSyntax type => type.Identifier,
        EnumMemberDeclarationSyntax member => member.Identifier,
        BaseFieldDeclarationSyntax { Declaration.Variables: [var variable, ..] } => variable.Identifier,
        _ => default,
    };

    public static string NameOf(SyntaxNode node) => IdentifierOf(node).ValueText is { Length: > 0 } name ? name : node.Kind().ToString();

    private static string Short(SyntaxNode node)
    {
        var line = string.Join(' ', node.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 60 ? line[..60] + "…" : line;
    }
}
