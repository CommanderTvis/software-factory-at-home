using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.Diagnostics;
using Sfah.Reuse;
using Green = Microsoft.CodeAnalysis.CSharp.Syntax.InternalSyntax;

namespace Sfah.Analysis;

/// <summary>
/// Анализаторы, которые по своим действиям требуют всех файлов, а на деле обходятся меньшим. Это проверено чтением исходников, поэтому у каждого
/// назван коммит из версии сборки: анализатор из другой сборки считается обычным и повторяется целиком. Сюда попадает только то, что
/// по замерам дорого после правки.
/// </summary>
internal static class Reviewed
{
    private const string Sdk10 = "2ab2854867733112c84ac12c4273d7970ac3afdf";
    private const string Sdk11 = "297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f";
    private const string Sdk11Patch1 = "d203efbcc95e6e682202de9bfe890a1bfd20a3f9";
    private const string Meziantou3 = "57c6d2ed502a5cbbe9e389d58db2ca611c051009";

    /// <param name="IgnoresPlaces">Из чужих файлов берёт только символы, а не их места и не текст, поэтому чтения можно не помнить.</param>
    /// <param name="Words">Слова из <see cref="WordsOf"/>, без которых в проекте анализатору не о чем сообщить.</param>
    private sealed record Rule(string Assembly, string[] Commits, Func<CSharpCompilation, bool, Scope> Scope, bool IgnoresPlaces, params string[] Words);

    private static readonly Dictionary<string, Rule> s_rules = new(StringComparer.Ordinal)
    {
        // CA1418: в конце смотрит только атрибуты сборки, а список платформ получает в начале.
        ["Microsoft.NetCore.Analyzers.InteropServices.UseValidPlatformString"] =
            new("Microsoft.CodeAnalysis.NetAnalyzers", [Sdk10, Sdk11], static (_, _) => Scope.Files, IgnoresPlaces: false),

        // CA1859: без api_surface собирает только о закрытых членах, а их называют лишь файлы того же типа.
        ["Microsoft.NetCore.Analyzers.Performance.UseConcreteTypeAnalyzer"] =
            new("Microsoft.CodeAnalysis.NetAnalyzers", [Sdk10, Sdk11], static (_, hasApiSurface) => hasApiSurface ? Scope.Everything : Scope.Closed, IgnoresPlaces: true),

        // CA5360: молчит, пока в проекте нет вызова одного из опасных методов. Copy и Move есть у многих типов, поэтому важно, что они вызваны у File.
        ["Microsoft.NetCore.Analyzers.Security.DoNotCallDangerousMethodsInDeserialization"] =
            new("Microsoft.CodeAnalysis.NetAnalyzers", [Sdk10, Sdk11], static (_, _) => Scope.Quiet, IgnoresPlaces: true,
                "using File", "File.Copy(", "File.Move(", "WriteAllBytes(", "WriteAllLines(", "WriteAllText(", "AppendAllLines(", "AppendAllText(", "AppendText(", "Delete(",
                "GetLoadedModules(", "Load(", "LoadFile(", "LoadFrom(", "LoadModule(", "LoadWithPartialName(", "ReflectionOnlyLoad(", "ReflectionOnlyLoadFrom(", "UnsafeLoadFrom("),

        // MA0100: действие одно, на return. Чужие файлы нужны, только чтобы найти методы GetAwaiter, то есть символы.
        ["Meziantou.Analyzer.Rules.AwaitTaskBeforeDisposingResourcesAnalyzer"] =
            new("Meziantou.Analyzer", [Meziantou3], static (_, _) => Scope.Files, IgnoresPlaces: true),

        // MA0158: в конце сообщает о полях типа object, не видных из других сборок. Закрытое поле называют лишь файлы того же типа.
        ["Meziantou.Analyzer.Rules.UseSystemThreadingLockInsteadOfObjectAnalyzer"] =
            new("Meziantou.Analyzer", [Meziantou3], static (compilation, _) => HasSharedObjects(compilation) ? Scope.Everything : Scope.Closed, IgnoresPlaces: true),

        // ASP0033–ASP0038: до вызова AddValidation и атрибута [ValidatableType] ничего не сообщает.
        ["Microsoft.Extensions.Validation.ValidationsDiagnosticAnalyzer"] =
            new("Microsoft.Extensions.Validation.ValidationsGenerator", [Sdk11, Sdk11Patch1], static (_, _) => Scope.Quiet, IgnoresPlaces: true,
                "AddValidation", "ValidatableType", "ValidatableTypeAttribute"),
    };

    private static readonly ConditionalWeakTable<GreenNode, HashSet<string>> s_words = [];
    private static readonly HashSet<string> s_asked = [.. s_rules.Values.SelectMany(rule => rule.Words)];

    /// <summary>Что повторять у проверенного анализатора. null, если он не проверен.</summary>
    /// <param name="hasApiSurface">Меняют ли настройки проекта круг членов, о которых сообщают правила CA.</param>
    public static Scope? ScopeOf(DiagnosticAnalyzer analyzer, CSharpCompilation compilation, bool hasApiSurface)
    {
        if (RuleOf(analyzer) is not { } rule)
            return null;
        var scope = rule.Scope(compilation, hasApiSurface);
        return scope == Scope.Quiet && !StaysQuiet(rule, compilation.SyntaxTrees) ? Scope.Everything : scope;
    }

    public static bool IgnoresPlaces(DiagnosticAnalyzer analyzer) => RuleOf(analyzer) is { IgnoresPlaces: true };

    /// <summary>Нечего ли по-прежнему сообщать анализатору, если скелеты прежние, а изменились эти файлы.</summary>
    public static bool StaysQuiet(DiagnosticAnalyzer analyzer, IEnumerable<SyntaxTree> changed) => RuleOf(analyzer) is { } rule && StaysQuiet(rule, changed);

    private static bool StaysQuiet(Rule rule, IEnumerable<SyntaxTree> trees) => trees.AsParallel().All(tree => !WordsOf(tree).Overlaps(rule.Words));

    private static Rule? RuleOf(DiagnosticAnalyzer analyzer) =>
        s_rules.TryGetValue(analyzer.GetType().FullName!, out var rule) && analyzer.GetType().Assembly is { } assembly && assembly.GetName().Name == rule.Assembly
        && assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+') is [_, var commit] && rule.Commits.Contains(commit)
            ? rule : null;

    /// <summary>
    /// Имена из файла, которые нужны правилам. Кроме самого имени: «Имя(» — имя, которое может быть вызвано, «Тип.Имя(» — оно же после имени типа,
    /// «using Имя» — имя в using static или в псевдониме.
    /// </summary>
    private static HashSet<string> WordsOf(SyntaxTree tree) => s_words.GetValue(((CSharpSyntaxNode)tree.GetRoot()).Green, static root =>
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        string? name = null, owner = null;
        var hasDot = false;
        var left = new Stack<(GreenNode Node, bool IsShortcut)>([(root, false)]);
        while (left.TryPop(out var next))
        {
            var (node, isShortcut) = next;
            if (node.IsToken)
            {
                See(node, isShortcut);
                continue;
            }
            isShortcut |= node is Green.UsingDirectiveSyntax { StaticKeyword: not null } or Green.UsingDirectiveSyntax { Alias: not null };
            for (var index = node.SlotCount - 1; index >= 0; index--)
            {
                if (node.GetSlot(index) is { } child)
                    left.Push((child, isShortcut));
            }
        }
        return words;

        void See(GreenNode token, bool isShortcut)
        {
            var kind = (SyntaxKind)token.RawKind;
            if (kind == SyntaxKind.IdentifierToken)
            {
                owner = hasDot ? name : null;
                name = token.GetValueText();
                Add(name);
                if (isShortcut)
                    Add("using " + name);
                hasDot = false;
                return;
            }
            // После имени без вызова стоит что-то другое: запятая, точка, знак действия.
            if (name is not null && kind is (SyntaxKind.OpenParenToken or SyntaxKind.LessThanToken or SyntaxKind.CloseParenToken or SyntaxKind.ExclamationToken))
            {
                Add(name + "(");
                Add(owner + "." + name + "(");
            }
            hasDot = kind == SyntaxKind.DotToken;
            if (!hasDot)
                name = null;
        }

        void Add(string? word)
        {
            if (word is not null && s_asked.Contains(word))
                words.Add(word);
        }
    });

    private static IEnumerable<NamedTypeSymbol> Types(CSharpCompilation compilation)
    {
        var left = new Stack<NamedTypeSymbol>(Surface.TopLevel(compilation));
        while (left.TryPop(out var type))
        {
            yield return type;
            foreach (var inner in type.GetTypeMembers())
                left.Push(inner);
        }
    }

    private static bool HasSharedObjects(CSharpCompilation compilation) => Types(compilation).Any(type =>
        type.GetMembers().OfType<FieldSymbol>().Any(field => field.Type.SpecialType == SpecialType.System_Object && !IsPrivate(field)));

    private static bool IsPrivate(Symbol symbol)
    {
        for (var current = symbol; current is not null and not NamespaceSymbol; current = current.ContainingSymbol)
        {
            if (current.DeclaredAccessibility == Accessibility.Private)
                return true;
        }
        return false;
    }
}
