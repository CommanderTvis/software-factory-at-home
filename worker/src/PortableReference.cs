using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Symbols.Metadata.PE;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sfah.Reuse;

namespace Sfah.Worker;

/// <param name="Image">Ссылочная сборка.</param>
/// <param name="Portable">Она же без пути worktree, см. <see cref="PortableReference"/>.</param>
internal sealed record ReferenceImages(byte[] Image, byte[]? Portable);

/// <summary>
/// Некоторые пакеты записывают путь проекта в <c>[assembly: AssemblyMetadata]</c>. Ссылочная сборка тогда своя у каждого worktree,
/// и готовые ответы зависимых проектов не подходили бы. Сам компилятор этот атрибут у ссылок не читает, прочесть его может только
/// генератор или подавитель. Поэтому ответ годится другому worktree, когда ссылки отличаются лишь путём в этом атрибуте,
/// а при проверке атрибутов таких сборок никто не спрашивал. Любое сомнение оставляет всё как было: каждый worktree считает сам.
/// </summary>
internal static class PortableReference
{
    /// <summary>
    /// Та же ссылочная сборка, где вместо корня worktree стоит метка. Меняются только строки внутри атрибута: путь в любом другом
    /// месте, например в константе, зависимым виден, и сборки остаются разными. null, если менять нечего.
    /// </summary>
    public static byte[]? Emit(CSharpCompilation compilation, string root, CancellationToken cancellationToken)
    {
        if (root.Length == 0)
            return null;
        var literals = new List<LiteralExpressionSyntax>();
        foreach (var attribute in compilation.Assembly.GetAttributes())
        {
            if (attribute.AttributeClass is not { Name: "AssemblyMetadataAttribute" } type || type.ContainingAssembly is SourceAssemblySymbol
                || type.ToDisplayString() != "System.Reflection.AssemblyMetadataAttribute"
                || attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken) is not AttributeSyntax { ArgumentList: { } list })
                continue;
            foreach (var argument in list.Arguments)
            {
                if (argument.Expression is not LiteralExpressionSyntax { Token.Value: string text } literal || !text.Contains(root, StringComparison.Ordinal))
                    continue;
                if (text.Contains(ResultCache.RootMark, StringComparison.Ordinal))
                    return null;
                literals.Add(literal);
            }
        }
        if (literals.Count == 0)
            return null;
        var portable = compilation.Clone();
        foreach (var group in literals.GroupBy(literal => literal.SyntaxTree))
        {
            var changed = group.Key.GetRoot(cancellationToken).ReplaceNodes(group, (literal, _) => SyntaxFactory.LiteralExpression(
                SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(((string)literal.Token.Value!).Replace(root, ResultCache.RootMark, StringComparison.Ordinal))));
            portable = portable.ReplaceSyntaxTree(group.Key, group.Key.WithRootAndOptions(changed, group.Key.Options));
        }
        return ProjectCheck.EmitReference(portable, cancellationToken);
    }

    // Генератор мог запомнить увиденное сам, поэтому однажды прочитанная сборка остаётся прочитанной до конца процесса.
    private static readonly ConcurrentDictionary<string, bool> s_observed = new(StringComparer.Ordinal);

    /// <summary>
    /// Спрашивал ли кто-нибудь атрибуты этих сборок. Roslyn загружает их при первом обращении, и это видно по символу. Символы
    /// у компиляций общие, так что ответ может быть вызван и чужой проверкой: тогда ответ просто не станет общим.
    /// </summary>
    public static bool IsObserved(CSharpCompilation compilation, IReadOnlySet<string> paths)
    {
        var isObserved = false;
        foreach (var reference in compilation.ExternalReferences.OfType<PortableExecutableReference>())
        {
            if (reference.FilePath is not { } path || !paths.Contains(path))
                continue;
            var symbols = new List<object?> { compilation.GetAssemblyOrModuleSymbol(reference) };
            if (reference.GetMetadataNoCopy() is AssemblyMetadata metadata)
            {
                lock (CommonReferenceManager.SymbolCacheAndReferenceManagerStateGuard)
                {
                    symbols.AddRange(metadata.CachedSymbols);
                }
            }
            if (symbols.OfType<PEAssemblySymbol>().Any(symbol => !Hidden.ReadAttributes(symbol).IsDefault))
                s_observed[path] = true;
            isObserved |= s_observed.ContainsKey(path);
        }
        return isObserved;
    }

    /// <param name="Name">Имя сборки.</param>
    /// <param name="Uses">На какие сборки она ссылается.</param>
    /// <param name="Runs">В ней может быть генератор или подавитель. Их запускает и проверка компилятором.</param>
    /// <param name="Analyzes">В ней может быть анализатор. Его запускает только проход анализаторов.</param>
    /// <param name="ReadsRaw">Она умеет читать ссылки в обход символов.</param>
    private sealed record Tool(string Name, string[] Uses, bool Runs, bool Analyzes, bool ReadsRaw);

    private static readonly ConcurrentDictionary<string, Tool?> s_tools = new(StringComparer.Ordinal);

    /// <summary>
    /// Может ли генератор, подавитель или анализатор добраться до ссылки в обход символов: узнать путь, номер модуля, прочитать метаданные
    /// или построить свою компиляцию. Видно это по именам, на которые ссылаются он сам и сборки, которые он зовёт.
    /// Сборка, которую не удалось прочитать, считается такой же.
    /// </summary>
    /// <param name="files">Копии анализаторов в хранилище: они названы по содержимому.</param>
    public static bool HasRawAccess(IEnumerable<string> files, bool withAnalyzers = false)
    {
        var tools = files.Select(file => s_tools.GetOrAdd(file, Read)).ToArray();
        if (tools.Contains(null))
            return true;
        var reached = tools.Where(tool => tool!.Runs || withAnalyzers && tool.Analyzes).ToHashSet();
        for (var pending = new Queue<Tool?>(reached); pending.TryDequeue(out var tool);)
        {
            foreach (var used in tools.Where(other => tool!.Uses.Contains(other!.Name, StringComparer.OrdinalIgnoreCase)))
            {
                if (reached.Add(used))
                    pending.Enqueue(used);
            }
        }
        return reached.Any(tool => tool!.ReadsRaw);
    }

    private static Tool? Read(string file)
    {
        try
        {
            using var image = new PEReader(File.OpenRead(file));
            if (!image.HasMetadata)
                return new Tool("", [], Runs: false, Analyzes: false, ReadsRaw: false);
            var metadata = image.GetMetadataReader();
            var types = metadata.TypeReferences.Select(handle => metadata.GetString(metadata.GetTypeReference(handle).Name)).ToHashSet(StringComparer.Ordinal);
            var isRaw = types.Overlaps(["PEReader", "MetadataReader", "MetadataReaderProvider", "PEReaderExtensions"]);
            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                if (member.Parent.Kind != HandleKind.TypeReference)
                    continue;
                var type = metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)member.Parent).Name);
                var name = metadata.GetString(member.Name);
                isRaw |= type is "PortableExecutableReference" or "AssemblyMetadata" or "ModuleMetadata" or "Metadata"
                    || type is "MetadataReference" && name != "get_Properties"
                    // Перечислить ссылки можно: их символы под присмотром. А вот у новой компиляции символы были бы свои.
                    || type is "Compilation" or "CSharpCompilation" && !name.StartsWith("get_", StringComparison.Ordinal)
                        && (name == "Create" || name.EndsWith("Reference", StringComparison.Ordinal) || name.EndsWith("References", StringComparison.Ordinal));
            }
            return new Tool(
                metadata.IsAssembly ? metadata.GetString(metadata.GetAssemblyDefinition().Name) : "",
                [.. metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))],
                Runs: types.Overlaps(["GeneratorAttribute", "ISourceGenerator", "IIncrementalGenerator", "DiagnosticSuppressor"]),
                types.Overlaps(["DiagnosticAnalyzer", "DiagnosticAnalyzerAttribute"]), isRaw);
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
