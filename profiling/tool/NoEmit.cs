using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;

namespace MemProfile;

/// <summary>
/// Стоковый компилятор на той же работе, что у <c>sfah check</c>: генераторы, объявления, тела, документация, ссылочная сборка.
/// Анализаторы и генерация IL не выполняются. Ключа для этого у csc нет, поэтому сборки компилятора из SDK вызывает этот процесс.
/// Папки проектов читаются из stdin и компилируются сразу, не дожидаясь прошлых, как в сервере. На каждую печатается код завершения и её путь.
/// </summary>
internal static class NoEmit
{
    public static int Run(string roslyn)
    {
        var temporary = Directory.CreateTempSubdirectory("memprofile-").FullName;
        var loader = AnalyzerAssemblyLoader.CreateNonLockingLoader(Path.Combine(temporary, "analyzers"));
        // Сервер компиляции тоже хранит метаданные ссылок между проектами по пути и времени файла.
        var metadata = new MetadataCache();
        var running = new List<Thread>();
        Console.WriteLine("готов");
        while (Console.ReadLine() is { } project)
        {
            var thread = new Thread(() =>
            {
                var output = new StringWriter(CultureInfo.InvariantCulture);
                var code = Check(project, roslyn, temporary, loader, metadata, output);
                if (code != 0)
                    Console.Error.WriteLine(output.ToString()[..Math.Min(2000, output.ToString().Length)]);
                Console.WriteLine($"{code}\t{project}");
            }, 8 * 1024 * 1024);
            thread.Start();
            running.Add(thread);
        }
        running.ForEach(thread => thread.Join());
        Directory.Delete(temporary, recursive: true);
        return 0;
    }

    /// <param name="reference">Получает ссылочную сборку. С ним она пишется из той же компиляции, а не из её копии.</param>
    public static int Check(
        string project, string roslyn, string temporary, IAnalyzerAssemblyLoader loader, MetadataCache metadata, StringWriter output, Action<MemoryStream, TimeSpan>? reference = null)
    {
        var cwd = File.ReadAllText(Path.Combine(project, "cwd"));
        return new Csc(["/noconfig", "@" + Path.Combine(project, "args.rsp")], new BuildPaths(roslyn, cwd, roslyn, temporary), loader, metadata, reference).Run(output);
    }

    private sealed class Csc(string[] args, BuildPaths paths, IAnalyzerAssemblyLoader loader, MetadataCache metadata, Action<MemoryStream, TimeSpan>? reference)
        : CSharpCompiler(CSharpCommandLineParser.Default, responseFile: null, args, paths, null, loader)
    {
        private ImmutableArray<AnalyzerConfigOptionsResult> _sourceOptions;

        public override Func<string, MetadataReferenceProperties, PortableExecutableReference> GetMetadataProvider() => (path, properties) =>
        {
            if (properties.Kind == MetadataImageKind.Module)
                return MetadataReference.CreateFromFile(path, properties);
            return metadata.Get(path).GetReference(filePath: path, aliases: properties.Aliases, embedInteropTypes: properties.EmbedInteropTypes);
        };

        public override Compilation? CreateCompilation(
            TextWriter consoleOutput, TouchedFileLogger? touchedFilesLogger, ErrorLogger? errorLogger,
            ImmutableArray<AnalyzerConfigOptionsResult> analyzerConfigOptions, AnalyzerConfigOptionsResult globalConfigOptions)
        {
            _sourceOptions = analyzerConfigOptions;
            return base.CreateCompilation(consoleOutput, touchedFilesLogger, errorLogger, analyzerConfigOptions, globalConfigOptions);
        }

        /// <summary>Здесь все входы уже прочитаны, а связывание не начато. Воркер sfah входит в то же место.</summary>
        protected override int? CheckCache(
            Compilation compilation, ImmutableArray<DiagnosticAnalyzer> analyzers, ImmutableArray<ISourceGenerator> generators,
            ImmutableArray<AdditionalText> additionalTexts, CancellationToken cancellationToken, out object? cacheState)
        {
            cacheState = null;
            var bag = DiagnosticBag.GetInstance();
            AnalyzerConfigSet? configs = null;
            if (!Arguments.AnalyzerConfigPaths.IsEmpty)
                TryGetAnalyzerConfigSet(Arguments.AnalyzerConfigPaths, bag, out configs);
            var options = GetCompilerAnalyzerConfigOptionsProvider(configs, additionalTexts, bag, compilation, _sourceOptions);
            bag.Free();
            if (!generators.IsEmpty)
            {
                CreateGeneratorDriver(Arguments.OutputDirectory, Arguments.ParseOptions, generators, options, additionalTexts, Arguments.ChecksumAlgorithm)
                    .RunGeneratorsAndUpdateCompilation(compilation, out compilation, out _, cancellationToken);
            }
            var diagnostics = compilation.GetDiagnostics(cancellationToken);
            var documentation = Microsoft.CodeAnalysis.CSharp.BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);
            DocumentationCommentCompiler.WriteDocumentationCommentXml((CSharpCompilation)compilation, null, null, documentation, cancellationToken);
            documentation.Free();
            using var stream = new MemoryStream();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var emitted = (reference is null ? compilation.Clone() : compilation).Emit(stream, options: new EmitOptions(metadataOnly: true, includePrivateMembers: false), cancellationToken: cancellationToken);
            // Предупреждения, ставшие ошибками, не считаются: без анализаторов нет и подавителей, которые их снимают.
            var errors = diagnostics.Concat(emitted.Diagnostics).Where(d => d.Severity == DiagnosticSeverity.Error && !d.IsSuppressed && !d.IsWarningAsError).Take(5).ToArray();
            foreach (var error in errors)
                Console.Error.WriteLine(error);
            if (emitted.Success && errors.Length == 0)
                reference?.Invoke(stream, watch.Elapsed);
            return emitted.Success && errors.Length == 0 ? Succeeded : Failed;
        }
    }
}

/// <summary>Метаданные ссылок, общие для всех проектов процесса, как в сервере компиляции. Старая версия файла не хранится.</summary>
internal sealed class MetadataCache
{
    private readonly ConcurrentDictionary<string, (DateTime Time, AssemblyMetadata Metadata)> _known = new(StringComparer.Ordinal);

    public AssemblyMetadata Get(string path)
    {
        var time = File.GetLastWriteTimeUtc(path);
        return _known.AddOrUpdate(path, _ => Read(path, time), (_, known) => known.Time == time ? known : Read(path, time)).Metadata;
    }

    private static (DateTime, AssemblyMetadata) Read(string path, DateTime time) => (time, AssemblyMetadata.CreateFromStream(File.OpenRead(path), PEStreamOptions.PrefetchMetadata));
}
