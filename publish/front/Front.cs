using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Sfah.Publish;

/// <summary>Один проект: его компиляция без тел и без записи результата.</summary>
internal sealed class Front
{
    private static readonly ConcurrentDictionary<(string, MetadataReferenceProperties), MetadataReference> s_references = new();
    private static readonly Analyzers s_analyzers = new();

    private readonly Project _project;
    private readonly Mode _mode;
    private readonly string _root;
    private readonly CSharpCommandLineArguments _parsed;
    private readonly CSharpCompilation _compilation;
    private readonly ImmutableArray<AdditionalText> _additional;
    private readonly Options _options;
    private readonly ConcurrentBag<string> _failures = [];

    public static List<Outcome> Run(FrontTask task)
    {
        var results = new Outcome[task.Projects.Count];
        Parallel.For(0, results.Length, index => results[index] = new Front(task.Projects[index], task).Run());
        return [.. results];
    }

    private Front(Project project, FrontTask task)
    {
        (_project, _mode, _root) = (project, task.Mode, task.Root);
        _parsed = CSharpCommandLineParser.Default.Parse(CommandLineParser.SplitCommandLineIntoArguments(project.Arguments, removeHashComments: false), project.Directory, task.Compiler);
        if (_parsed.Errors.FirstOrDefault(error => error.Severity == DiagnosticSeverity.Error) is { } wrong)
            _failures.Add(wrong.GetMessage(CultureInfo.InvariantCulture));
        var configs = AnalyzerConfigSet.Create(_parsed.AnalyzerConfigPaths.Select(path => AnalyzerConfig.Parse(Read(path), path)).ToList());
        var trees = new SyntaxTree[_parsed.SourceFiles.Length];
        Parallel.For(0, trees.Length, index => trees[index] = CSharpSyntaxTree.ParseText(Read(_parsed.SourceFiles[index].Path), _parsed.ParseOptions, _parsed.SourceFiles[index].Path));
        _additional = [.. _parsed.AdditionalFiles.Select(file => new Text(file.Path, Read(file.Path)))];
        _options = new Options(configs, _parsed.CompilationOptions.SpecificDiagnosticOptions);
        var options = _parsed.CompilationOptions
            .WithXmlReferenceResolver(new XmlFileResolver(_parsed.BaseDirectory))
            .WithSourceReferenceResolver(new SourceFileResolver([], _parsed.BaseDirectory))
            .WithStrongNameProvider(new DesktopStrongNameProvider(_parsed.KeyFileSearchPaths))
            .WithSyntaxTreeOptionsProvider(_options);
        _compilation = CSharpCompilation.Create(_parsed.CompilationName, trees, _parsed.MetadataReferences.Select(Reference), options);
    }

    private string Place(string path) => _project.Files.GetValueOrDefault(path) ?? path;

    private SourceText Read(string path)
    {
        using var stream = File.OpenRead(Place(path));
        return SourceText.From(stream, _parsed.Encoding, _parsed.ChecksumAlgorithm, canBeEmbedded: false);
    }

    private MetadataReference Reference(CommandLineReference one)
    {
        var path = Path.GetFullPath(one.Reference, _parsed.BaseDirectory!);
        // Одну ссылку делят проекты, но только с одним содержимым.
        return s_references.GetOrAdd((Place(path), one.Properties), key => MetadataReference.CreateFromImage(File.ReadAllBytes(key.Item1), key.Item2, filePath: path));
    }

    private Outcome Run()
    {
        var references = _parsed.AnalyzerReferences.Select(one => Path.GetFullPath(one.FilePath, _parsed.BaseDirectory!)).Distinct()
            .ToLookup(path => _project.Outside.Contains(path), path => s_analyzers.Reference(path, Place(path), _failures));
        var produced = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var all = _project.Generated?.Select(one => one with { Path = one.Path.Replace(FrontTask.Mark, _root), Text = one.Text.Replace(FrontTask.Mark, _root) }).ToList() ?? [];
        if (_mode != Mode.Analyzers)
        {
            var outside = references[true].SelectMany(one => one.GetGenerators(LanguageNames.CSharp)).ToList();
            // Генераторы SDK от штампа не зависят, но анализаторам нужно и созданное ими.
            var own = _mode == Mode.First ? references[false].SelectMany(one => one.GetGenerators(LanguageNames.CSharp)) : [];
            var runs = outside.Concat(own).AsParallel().AsOrdered().Select(Generate).ToList();
            foreach (var (generator, run) in outside.Zip(runs))
            {
                foreach (var tree in run.GeneratedTrees)
                    produced[Portable(tree.FilePath)] = Hash(tree.ToString());
                if (Print(run.Diagnostics) is { Length: > 0 } text)
                    produced[$"messages of {generator.GetGeneratorType().FullName}"] = Hash(text);
            }
            if (_mode == Mode.First)
            {
                var trees = runs.SelectMany(run => run.GeneratedTrees).ToList();
                Verify(trees);
                all = [.. trees.Select(tree => new Generated(tree.FilePath, tree.ToString()))];
            }
        }
        var said = _mode == Mode.Generators || _parsed.SkipAnalyzers ? null
            : Hash(Analyze([.. references[true].SelectMany(one => one.GetAnalyzers(LanguageNames.CSharp))], all));
        return new Outcome(_failures.Order(StringComparer.Ordinal).FirstOrDefault(), produced, said,
            _mode == Mode.First ? [.. all.Select(one => new Generated(Portable(one.Path), Portable(one.Text)))] : null);
    }

    private string Portable(string text) => text.Replace(_root, FrontTask.Mark, StringComparison.Ordinal);

    private GeneratorDriverRunResult Generate(ISourceGenerator generator)
    {
        var folder = _parsed.GeneratedFilesOutputDirectory ?? _parsed.OutputDirectory;
        var result = CSharpGeneratorDriver.Create([generator], _additional, _parsed.ParseOptions, _options, new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: false, folder))
            .RunGenerators(_compilation).GetRunResult();
        if (result.Results.FirstOrDefault(one => one.Exception is not null).Exception is { } error)
            _failures.Add($"{generator.GetGeneratorType().FullName} failed: {error.Message}");
        return result;
    }

    private string Analyze(ImmutableArray<DiagnosticAnalyzer> analyzers, List<Generated> generated)
    {
        if (analyzers.IsEmpty)
            return "";
        var compilation = _compilation.AddSyntaxTrees(generated.AsParallel().AsOrdered().Select(one => CSharpSyntaxTree.ParseText(one.Text, _parsed.ParseOptions, one.Path, Encoding.UTF8)));
        var options = new CompilationWithAnalyzersOptions(new AnalyzerOptions(_additional, _options), (error, analyzer, _) => _failures.Add($"{analyzer.GetType().FullName} failed: {error.Message}"),
            concurrentAnalysis: true, logAnalyzerExecutionTime: false, reportSuppressedDiagnostics: true);
        return Print(compilation.WithAnalyzers(analyzers, options).GetAnalyzerDiagnosticsAsync().Result);
    }

    /// <summary>Созданное нами обязано быть тем, что создала настоящая сборка: его суммы записаны в отладочном файле.</summary>
    private void Verify(List<SyntaxTree> trees)
    {
        if (trees.Count == 0)
            return;
        var known = Documents();
        if (known is null)
        {
            _failures.Add("the build made no debug file to compare the generated sources with");
            return;
        }
        // Файла без единого метода в отладочных сведениях нет. А названный там, но не созданный нами, значит, что мы сделали не всё.
        var ours = trees.ToDictionary(tree => string.Join('/', tree.FilePath.Split('/')[^3..]));
        var folders = ours.Keys.Select(name => name[..(name.LastIndexOf('/') + 1)]).ToHashSet();
        foreach (var (path, (algorithm, hash)) in known)
        {
            var name = string.Join('/', path.Split('/').TakeLast(3));
            if (!folders.Contains(name[..(name.LastIndexOf('/') + 1)]))
                continue;
            if (!ours.TryGetValue(name, out var tree) || !Sums(tree.GetText(), algorithm).Any(sum => sum.AsSpan().SequenceEqual(hash)))
            {
                _failures.Add($"{Path.GetFileName(path)} came out other than in the build");
                return;
            }
        }
    }

    private static IEnumerable<byte[]> Sums(SourceText text, Guid algorithm)
    {
        var encoding = text.Encoding ?? Encoding.UTF8;
        var data = encoding.GetBytes(text.ToString());
        foreach (var bytes in new[] { data, [.. encoding.GetPreamble(), .. data] })
            yield return algorithm == new Guid("8829d00f-11b8-4213-878b-770e8597ac16") ? SHA256.HashData(bytes) : SHA1.HashData(bytes);
    }

    /// <summary>Исходники из отладочного файла: путь, алгоритм и сумма.</summary>
    private Dictionary<string, (Guid, byte[])>? Documents()
    {
        if (_project.Symbols is not { } file)
            return null;
        using var stream = File.OpenRead(Place(file));
        using var program = file.EndsWith(".pdb", StringComparison.Ordinal) ? null : new PEReader(stream);
        using var provider = program is null ? MetadataReaderProvider.FromPortablePdbStream(stream)
            : program.ReadDebugDirectory().Where(one => one.Type == DebugDirectoryEntryType.EmbeddedPortablePdb).Select(program.ReadEmbeddedPortablePdbDebugDirectoryData).FirstOrDefault();
        if (provider is null)
            return null;
        var reader = provider.GetMetadataReader();
        return reader.Documents.Select(reader.GetDocument)
            .ToDictionary(document => reader.GetString(document.Name), document => (reader.GetGuid(document.HashAlgorithm), reader.GetBlobBytes(document.Hash)));
    }

    private static string Print(IEnumerable<Diagnostic> diagnostics) => string.Join('\n', diagnostics
        .Select(one => $"{one.Id} {one.Severity} {one.IsSuppressed} {one.Location.GetLineSpan()} {one.GetMessage(CultureInfo.InvariantCulture)}").Order(StringComparer.Ordinal));

    private string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Portable(text))));

    private sealed class Text(string path, SourceText text) : AdditionalText
    {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) => text;
    }

    /// <summary>Настройки из .editorconfig, те же, что видят генераторы и анализаторы в компиляторе.</summary>
    private sealed class Options(AnalyzerConfigSet set, ImmutableDictionary<string, ReportDiagnostic> specific) : SyntaxTreeOptionsProvider
    {
        private readonly ConcurrentDictionary<string, AnalyzerConfigOptionsResult> _known = new();

        private AnalyzerConfigOptionsResult Of(string path) => _known.GetOrAdd(path, set.GetOptionsForSourcePath);

        public static implicit operator AnalyzerConfigOptionsProvider(Options options) => new Provider(options);

        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken) =>
            Of(tree.FilePath).AnalyzerOptions.TryGetValue("generated_code", out var value) && bool.TryParse(value, out var isGenerated)
                ? isGenerated ? GeneratedKind.MarkedGenerated : GeneratedKind.NotGenerated : GeneratedKind.Unknown;

        public override bool TryGetDiagnosticValue(SyntaxTree tree, string id, CancellationToken cancellationToken, out ReportDiagnostic severity) =>
            Of(tree.FilePath).TreeOptions.TryGetValue(id, out severity);

        public override bool TryGetGlobalDiagnosticValue(string id, CancellationToken cancellationToken, out ReportDiagnostic severity) =>
            set.GlobalConfigOptions.TreeOptions.TryGetValue(id, out severity) && !specific.ContainsKey(id);

        private sealed class Provider(Options options) : AnalyzerConfigOptionsProvider
        {
            public override AnalyzerConfigOptions GlobalOptions { get; } = new Values(options.Global);

            public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Values(options.Of(tree.FilePath).AnalyzerOptions);

            public override AnalyzerConfigOptions GetOptions(AdditionalText text) => new Values(options.Of(text.Path).AnalyzerOptions);
        }

        private ImmutableDictionary<string, string> Global => set.GlobalConfigOptions.AnalyzerOptions;

        private sealed class Values(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
        {
            public override IEnumerable<string> Keys => values.Keys;

            public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
        }
    }
}
