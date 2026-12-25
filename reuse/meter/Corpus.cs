using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Roslyn.Utilities;

namespace Sfah.Reuse.Meter;

/// <summary>Проект, заданный файлом с аргументами csc. Анализаторы и генераторы не запускаются.</summary>
internal sealed class Corpus
{
    private readonly Dictionary<string, MetadataReference> _references = new(StringComparer.Ordinal);

    public required CSharpCommandLineArguments Arguments { get; init; }
    public required ImmutableArray<(string Path, SourceText Text)> Files { get; init; }
    public required SyntaxTreeOptionsProvider? TreeOptions { get; init; }

    /// <summary>Следующая версия одной из зависимостей. Заменяет ссылку с тем же именем файла.</summary>
    public string? Next { get; init; }

    public CSharpParseOptions ParseOptions => Arguments.ParseOptions;

    /// <param name="plan">Файл, где каждая строка — один аргумент csc.</param>
    public static Corpus Load(string plan, string directory, IEnumerable<string> extra, string? next = null)
    {
        var arguments = CSharpCommandLineParser.Default.Parse([.. File.ReadAllLines(plan), .. extra], directory, sdkDirectory: null);
        var files = arguments.SourceFiles.Select(file =>
        {
            using var stream = File.OpenRead(file.Path);
            return (file.Path, SourceText.From(stream, arguments.Encoding, arguments.ChecksumAlgorithm, canBeEmbedded: false));
        }).ToImmutableArray();

        var texts = arguments.AnalyzerConfigPaths.Where(File.Exists).Select(path => AnalyzerConfig.Parse(File.ReadAllText(path), path)).ToList();
        var configs = texts.Count == 0 ? null : AnalyzerConfigSet.Create(texts, out _);
        return new Corpus { Next = next, Arguments = arguments, Files = files, TreeOptions = configs is null ? null : new ConfigOptions(configs) };
    }

    public MetadataReference Reference(CommandLineReference reference) => Reference(reference.Reference, reference.Properties);

    /// <summary>Один и тот же файл всегда даёт один объект: так ведёт себя общий кэш метаданных воркера.</summary>
    public MetadataReference Reference(string path, MetadataReferenceProperties properties)
    {
        lock (_references)
        {
            if (!_references.TryGetValue(path, out var known))
                _references[path] = known = MetadataReference.CreateFromFile(path, properties);
            return known;
        }
    }

    /// <summary>Тот же проект с другим набором файлов.</summary>
    public Corpus With(ImmutableArray<(string Path, SourceText Text)> files) => new() { Arguments = Arguments, Files = files, TreeOptions = TreeOptions, Next = Next };

    public CSharpCompilation Compile() => Compile(Parse(ParseOptions));

    public SyntaxTree[] Parse(CSharpParseOptions options)
    {
        var trees = new SyntaxTree[Files.Length];
        Parallel.For(0, trees.Length, i => trees[i] = SyntaxFactory.ParseSyntaxTree(Files[i].Text, options, Files[i].Path));
        return trees;
    }

    public CSharpCompilation Compile(SyntaxTree[] trees) => CSharpCompilation.Create(
        Arguments.CompilationName, trees, Arguments.MetadataReferences.Select(Reference),
        Arguments.CompilationOptions
            .WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default)
            .WithStrongNameProvider(new DesktopStrongNameProvider(Arguments.KeyFileSearchPaths))
            .WithSyntaxTreeOptionsProvider(TreeOptions));

    /// <summary>Настройки из .editorconfig ищутся по пути, поэтому подходят и деревьям, которых ещё не было.</summary>
    private sealed class ConfigOptions(AnalyzerConfigSet configs) : SyntaxTreeOptionsProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, AnalyzerConfigOptionsResult> _known = new(StringComparer.Ordinal);

        private AnalyzerConfigOptionsResult Options(SyntaxTree tree) => _known.GetOrAdd(tree.FilePath, configs.GetOptionsForSourcePath);

        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken) =>
            GeneratedCodeUtilities.GetGeneratedCodeKindFromOptions(Options(tree).AnalyzerOptions);

        public override bool TryGetDiagnosticValue(SyntaxTree tree, string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity) =>
            Options(tree).TreeOptions.TryGetValue(diagnosticId, out severity);

        public override bool TryGetGlobalDiagnosticValue(string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity) =>
            configs.GlobalConfigOptions.TreeOptions.TryGetValue(diagnosticId, out severity);
    }
}
