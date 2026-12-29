using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Sfah.Worker;

/// <summary>
/// Файлы, которые компилятор читает из-за элементов <c>&lt;include&gt;</c> в документации. В аргументах их нет, а от них зависят
/// предупреждения и файл документации, поэтому это такие же входы, как исходники.
/// </summary>
internal sealed class IncludedFiles(FileHashes hashes)
{
    /// <param name="Files">Все места, где файл искали: появись он там, ответ был бы другим. Хеш null, если файла нет, а время тогда берётся у папки.</param>
    /// <param name="Names">Слова из атрибутов: среди них имена, на которые ссылается cref.</param>
    public sealed record Result(ImmutableArray<(string Path, string? Hash, long Changed)> Files, ImmutableHashSet<string> Names)
    {
        public static readonly Result Empty = new([], []);
    }

    private sealed record Document(ImmutableArray<string> Includes, ImmutableHashSet<string> Names);

    private readonly ConcurrentDictionary<(string Hash, CSharpParseOptions Options), ImmutableArray<string>> _sources = new();
    private readonly ConcurrentDictionary<string, Document> _documents = new(StringComparer.Ordinal);

    /// <exception cref="IOException">Файл не читается или изменился во время чтения.</exception>
    public Result Get(CSharpCommandLineArguments parsed, CheckedFiles? checkedFiles)
    {
        // Без /doc документация для компилятора — обычные комментарии.
        if (parsed.ParseOptions.DocumentationMode == DocumentationMode.None)
            return Result.Empty;
        Resolver? resolver = null;
        var pending = new Stack<(string Reference, string From)>();
        foreach (var file in parsed.SourceFiles)
        {
            if ((checkedFiles?.Get(file.Path) ?? hashes.Get(file.Path)) is not { MayInclude: true } content)
                continue;
            foreach (var reference in _sources.GetOrAdd((content.Hash, parsed.ParseOptions), _ => FindInSource(file.Path, content.Hash, parsed)))
                pending.Push((reference, file.Path));
        }
        if (pending.Count == 0)
            return Result.Empty;

        resolver = new Resolver(parsed.BaseDirectory);
        var files = new SortedDictionary<string, (string? Hash, long Changed)>(StringComparer.Ordinal);
        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        while (pending.TryPop(out var next))
        {
            resolver.Probed.Clear();
            var found = resolver.ResolveReference(next.Reference, next.From);
            foreach (var probed in resolver.Probed)
                files.TryAdd(probed, (null, Engine.FileState.ChangedAround(probed)));
            if (found is null || files.GetValueOrDefault(found).Hash is not null)
                continue;
            var content = hashes.Get(found);
            files[found] = (content.Hash, content.Changed);
            // Включённый файл может включать другие.
            var document = _documents.GetOrAdd(content.Hash, _ => ReadDocument(found, content.Hash));
            names.UnionWith(document.Names);
            foreach (var reference in document.Includes)
                pending.Push((reference, found));
        }
        return new Result([.. files.Select(file => (file.Key, file.Value.Hash, file.Value.Changed))], names.ToImmutable());
    }

    private readonly ConcurrentDictionary<string, ImmutableArray<string>> _ruleSets = new(StringComparer.Ordinal);

    /// <summary>
    /// Наборы правил, которые включает набор из командной строки, и те, что включают они. Уровни диагностик компилятор берёт из всех, а в аргументах
    /// назван только первый. О наборе, которого нет, он молчит, поэтому и такие места здесь есть.
    /// </summary>
    /// <exception cref="IOException">Файл не читается или изменился во время чтения.</exception>
    public IEnumerable<(string Path, string? Hash, long Changed)> GetRuleSets(string ruleSet)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { ruleSet };
        var pending = new Queue<string>(seen);
        while (pending.TryDequeue(out var path))
        {
            if (!File.Exists(path))
            {
                yield return (path, null, Engine.FileState.ChangedAround(path));
                continue;
            }
            var content = hashes.Get(path);
            yield return (path, content.Hash, content.Changed);
            foreach (var include in _ruleSets.GetOrAdd(content.Hash, _ => ReadRuleSet(path, content.Hash)))
            {
                // Косую черту Windows Roslyn заменяет, только если с ней файла нет.
                foreach (var name in new[] { include, include.Replace('\\', Path.DirectorySeparatorChar) })
                {
                    var next = Path.GetFullPath(Environment.ExpandEnvironmentVariables(name), Path.GetDirectoryName(path)!);
                    if (seen.Add(next))
                        pending.Enqueue(next);
                }
            }
        }
    }

    private static ImmutableArray<string> ReadRuleSet(string path, string hash)
    {
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(ReadExact(path, hash)), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            return [.. XDocument.Load(reader).Descendants().Where(e => e.Name.LocalName == "Include").Select(e => e.Attribute("Path")?.Value).OfType<string>().Where(name => name.Length > 0)];
        }
        catch (XmlException)
        {
            // О таком наборе компилятор сообщит ошибкой, а ошибки не запоминаются.
            return [];
        }
    }

    /// <summary>
    /// Все места, где компилятор ищет ключ подписи, который назвал атрибут <c>AssemblyKeyFile</c>. Пусто, если ключ назван в аргументах или не назван.
    /// </summary>
    /// <returns>null, если имя ключа в исходнике не написано прямо.</returns>
    /// <exception cref="IOException">Файл не читается или изменился во время чтения.</exception>
    public string[]? GetKeyFiles(CSharpCommandLineArguments parsed)
    {
        if (!string.IsNullOrEmpty(parsed.CompilationOptions.CryptoKeyFile))
            return [];
        var names = new List<string>();
        foreach (var file in parsed.SourceFiles)
        {
            if (hashes.Get(file.Path) is not { MayNameKey: true } content)
                continue;
            var tokens = Parse(file.Path, content.Hash, parsed).DescendantTokens().Where(token => token.ValueText is "AssemblyKeyFile" or "AssemblyKeyFileAttribute" && token.IsKind(SyntaxKind.IdentifierToken));
            foreach (var token in tokens)
            {
                // Псевдоним или константа: чтобы узнать имя, нужна вся компиляция.
                if (token.Parent!.FirstAncestorOrSelf<AttributeSyntax>() is not { ArgumentList.Arguments: [{ Expression: LiteralExpressionSyntax { Token.Value: string name } }] } attribute || !attribute.Name.Span.Contains(token.Span))
                    return null;
                names.Add(name);
            }
        }
        return [.. names.Where(name => name.Length > 0).SelectMany(name => parsed.KeyFileSearchPaths.Prepend(parsed.BaseDirectory ?? "/").Select(directory => Path.GetFullPath(name, directory))).Distinct(StringComparer.Ordinal)];
    }

    public void Clear()
    {
        _sources.Clear();
        _documents.Clear();
        _ruleSets.Clear();
    }

    private static ImmutableArray<string> FindInSource(string path, string hash, CSharpCommandLineArguments parsed) =>
        [.. Parse(path, hash, parsed).DescendantNodes(descendIntoTrivia: true)
            .Select(Reference).OfType<string>().Distinct(StringComparer.Ordinal)];

    private static SyntaxNode Parse(string path, string hash, CSharpCommandLineArguments parsed)
    {
        using var stream = new MemoryStream(ReadExact(path, hash));
        SourceText text;
        try
        {
            text = EncodedStringText.Create(stream, parsed.Encoding);
        }
        catch (InvalidDataException e)
        {
            throw new IOException(e.Message, e);
        }
        return SyntaxFactory.ParseSyntaxTree(text, parsed.ParseOptions, path).GetRoot();
    }

    /// <summary>Значение <c>file</c>, если это элемент <c>include</c> в документации.</summary>
    private static string? Reference(SyntaxNode node)
    {
        var (name, attributes) = node switch
        {
            XmlEmptyElementSyntax element => (element.Name, element.Attributes),
            XmlElementStartTagSyntax element => (element.Name, element.Attributes),
            _ => default,
        };
        if (name is null || name.Prefix is not null || name.LocalName.ValueText != "include")
            return null;
        return attributes.OfType<XmlTextAttributeSyntax>().Where(a => a.Name.Prefix is null && a.Name.LocalName.ValueText == "file")
            .Select(a => string.Concat(a.TextTokens.Select(token => token.ValueText))).FirstOrDefault();
    }

    private static Document ReadDocument(string path, string hash)
    {
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(ReadExact(path, hash)), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var elements = XDocument.Load(reader).Descendants().ToList();
            return new Document(
                [.. elements.Where(e => e.Name == "include").Select(e => e.Attribute("file")?.Value).OfType<string>().Distinct(StringComparer.Ordinal)],
                [.. elements.SelectMany(e => e.Attributes()).SelectMany(a => Words(a.Value))]);
        }
        catch (XmlException)
        {
            // Компилятор такой файл не разберёт и ничего из него не возьмёт.
            return new Document([], []);
        }
    }

    private static IEnumerable<string> Words(string text)
    {
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && SyntaxFacts.IsIdentifierPartCharacter(text[i]))
                continue;
            if (i > start)
                yield return text[start..i];
            start = i + 1;
        }
    }

    private static byte[] ReadExact(string path, string hash)
    {
        var bytes = File.ReadAllBytes(path);
        return Convert.ToHexStringLower(SHA256.HashData(bytes)) == hash ? bytes : throw new IOException($"{path} изменился во время чтения");
    }

    /// <summary>Ищет файлы по правилам компилятора и запоминает, где искал.</summary>
    private sealed class Resolver(string? directory) : XmlFileResolver(directory)
    {
        public List<string> Probed { get; } = [];

        protected override bool FileExists(string? resolvedPath)
        {
            if (resolvedPath is null)
                return false;
            var path = Path.GetFullPath(resolvedPath);
            Probed.Add(path);
            return File.Exists(path);
        }
    }
}

/// <summary>
/// Документы для проверки. У проверки по корню пути корня, а файлы свои: по тем же путям на диске лежат файлы другого worktree.
/// </summary>
internal sealed class CheckedDocuments(string? directory, WorktreeFiles? files) : XmlFileResolver(directory)
{
    protected override bool FileExists(string? resolvedPath) => resolvedPath is not null && File.Exists(Own(resolvedPath));

    public override Stream OpenRead(string resolvedPath) => base.OpenRead(Own(resolvedPath));

    private string Own(string path) => files?.ToWorktree(path) ?? path;
}
