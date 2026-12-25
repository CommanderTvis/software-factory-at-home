using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sfah.Fuzz;

/// <summary>Что видит правка: состояние своего worktree, соседние worktree и источник случайности.</summary>
/// <param name="noisy">Файлы, в которых сейчас есть диагностики.</param>
internal sealed class EditContext(Random random, State state, IReadOnlyList<State> others, IReadOnlyList<string> noisy)
{
    private static readonly CSharpParseOptions Options = new(LanguageVersion.Preview, DocumentationMode.Parse);
    private static readonly ConcurrentDictionary<string, CompilationUnitSyntax> Parsed = new(StringComparer.Ordinal);

    public Random Random => random;

    public State State { get; private set; } = state;

    public IReadOnlyList<State> Others => others;

    public string Note { get; set; } = "";

    public static CompilationUnitSyntax Parse(string text)
    {
        if (Parsed.Count > 5000)
            Parsed.Clear();
        return Parsed.GetOrAdd(text, static text => CSharpSyntaxTree.ParseText(text, Options).GetCompilationUnitRoot());
    }

    public CompilationUnitSyntax Tree(string path) => Parse(State.Files[path]);

    public bool Chance(double probability) => random.NextDouble() < probability;

    public T Pick<T>(IReadOnlyList<T> items) => items[random.Next(items.Count)];

    public T? TryPick<T>(IEnumerable<T> items) where T : class
    {
        var list = items.ToList();
        return list.Count == 0 ? null : Pick(list);
    }

    public string Fresh(string prefix) => prefix + random.Next(40);

    /// <summary>
    /// Файл для правки. В половине случаев проект выбирается по числу зависимых: правка в корне графа должна дойти
    /// до прямых и транзитивных зависимых, и чаще всего ошибаются именно там.
    /// </summary>
    public string? PickFile()
    {
        var sources = State.Sources.ToList();
        // Правка рядом с диагностикой сдвигает или отменяет её: тут и видна диагностика, застрявшая в кэше.
        if (Chance(0.25) && noisy.Where(State.Files.ContainsKey).ToList() is { Count: > 0 } files)
            return Pick(files);
        if (Chance(0.5))
        {
            var projects = State.Projects;
            var weighted = projects.All.SelectMany(p => Enumerable.Repeat(p, projects.Dependents[p].Length)).ToList();
            if (weighted.Count > 0)
            {
                var project = Pick(weighted);
                var own = sources.Where(path => projects.Owner(path) == project).ToList();
                if (own.Count > 0)
                    return Pick(own);
            }
        }
        return sources.Count == 0 ? null : Pick(sources);
    }

    /// <summary>Случайный узел нужного вида из случайного файла. Если в файле таких нет, пробует другие файлы.</summary>
    public (string Path, T Node)? PickNode<T>(Func<T, bool>? filter = null) where T : SyntaxNode
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            if (PickFile() is not { } path)
                return null;
            var nodes = Tree(path).DescendantNodes(descendIntoTrivia: false).OfType<T>().Where(n => n.Span.Length > 0 && (filter is null || filter(n))).ToList();
            if (nodes.Count > 0)
                return (path, Pick(nodes));
        }
        return null;
    }

    public (string Path, MemberDeclarationSyntax Node)? PickMember(Func<MemberDeclarationSyntax, bool>? filter = null) =>
        PickNode<MemberDeclarationSyntax>(node => node.Parent is TypeDeclarationSyntax && (filter is null || filter(node)));

    public (string Path, TypeDeclarationSyntax Node)? PickType(Func<TypeDeclarationSyntax, bool>? filter = null) => PickNode(filter);

    public bool Replace(string path, int start, int length, string text, string note)
    {
        var old = State.Files[path];
        return Set(path, string.Concat(old.AsSpan(0, start), text, old.AsSpan(start + length)), note);
    }

    public bool Replace(string path, SyntaxNodeOrToken node, string text, string note) =>
        Replace(path, node.SpanStart, node.Span.Length, text, note);

    public bool Set(string path, string? text, string note)
    {
        State = State.With(path, text);
        if (Note.Length == 0)
            Note = $"{path}: {note}";
        return true;
    }

    public void Become(State next, string note)
    {
        State = next;
        Note = note;
    }

    /// <summary>Добавляет член в конец типа. У записи без тела тело появляется.</summary>
    public bool AddMember(string path, TypeDeclarationSyntax type, string member, string note)
    {
        if (type.CloseBraceToken is { IsMissing: false, Span.Length: > 0 } brace)
            return Replace(path, brace.SpanStart, 0, $"\n    {member}\n", note);
        return type.SemicolonToken is { IsMissing: false, Span.Length: > 0 } semicolon
            && Replace(path, semicolon, $"\n{{\n    {member}\n}}", note);
    }

    /// <summary>Типы, объявленные в видимых отсюда проектах и не требующие аргументов.</summary>
    public List<string> VisibleTypes(string path) =>
        [.. VisibleTrees(path).SelectMany(tree => tree.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            .Where(type => type is not TypeDeclarationSyntax { TypeParameterList: not null } && type.Parent is not TypeDeclarationSyntax && !type.Modifiers.Any(SyntaxKind.FileKeyword))
            .Select(type => type.Identifier.ValueText).Where(name => name.Length > 0).Distinct().Order(StringComparer.Ordinal)];

    public IEnumerable<CompilationUnitSyntax> VisibleTrees(string path)
    {
        var projects = State.Projects;
        var owner = projects.Owner(path);
        var visible = owner is null ? [] : projects.Dependencies(owner);
        return State.Sources.Where(source => projects.Owner(source) is var other && (other == owner || other is not null && visible.Contains(other))).Select(Tree);
    }

    public string AnyType(string path)
    {
        string[] common = ["int", "long", "string", "object", "double", "bool", "decimal", "string?", "int?", "byte", "IEnumerable<int>", "List<string>", "int[]", "Func<int>", "Action", "(int, string)"];
        var declared = VisibleTypes(path);
        return declared.Count > 0 && Chance(0.35) ? Pick(declared) + (Chance(0.2) ? "?" : "") : Pick(common);
    }

    /// <summary>Вызов статического метода из видимых проектов: такие вызовы и связывают проекты между собой.</summary>
    public string? AnyCall(string path)
    {
        var methods = VisibleTrees(path).SelectMany(tree => tree.DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Where(m => m.Modifiers.Any(SyntaxKind.StaticKeyword) && m.Parent is ClassDeclarationSyntax { TypeParameterList: null } type && !type.Modifiers.Any(SyntaxKind.FileKeyword))
            .ToList();
        if (methods.Count == 0)
            return null;
        var method = Pick(methods);
        var generic = (method.TypeParameterList?.Parameters.Select(p => p.Identifier.ValueText) ?? []).ToHashSet(StringComparer.Ordinal);
        var arguments = method.ParameterList.Parameters.Where(p => p.Default is null && !p.Modifiers.Any(SyntaxKind.ParamsKeyword))
            .Select(p => p.Type is { } type && !type.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(n => generic.Contains(n.Identifier.ValueText))
                ? $"default({type.ToString().TrimEnd('?')})!" : "default(object)!");
        return $"{((ClassDeclarationSyntax)method.Parent!).Identifier.ValueText}.{method.Identifier.ValueText}({string.Join(", ", arguments)})";
    }
}
