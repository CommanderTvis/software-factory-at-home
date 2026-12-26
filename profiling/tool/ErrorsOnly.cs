using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MemProfile;

/// <summary>
/// Скрипт «только ошибки» для целого решения на стоковых сборках компилятора. Проекты, которые друг от друга не зависят, идут
/// параллельно, по одному на ядро. Проект компилируется снова, только если изменился его вход: аргументы, исходники, настройки или
/// ссылка. Ссылочная сборка проекта перезаписывается, только если стала другой, поэтому правка внутри метода зависимых не трогает.
/// Так же решает MSBuild. Генератор из того же решения собирается настоящей DLL раньше проектов, которые его зовут. Из stdin читается папка с командными строками всех проектов дерева, в ответ печатаются код, папка,
/// число проектов, число скомпилированных и миллисекунды на ссылочные сборки, сумма по проектам.
/// </summary>
internal static class ErrorsOnly
{
    private const string End = "конец ошибок";

    private sealed class Project
    {
        public required string Folder { get; init; }
        public required string Arguments { get; init; }
        public required string[] Inputs { get; init; }
        public required string Cwd { get; init; }

        /// <summary>Ссылочная сборка. null, если проект её не выпускает: зависимые читают тогда саму DLL.</summary>
        public required string? Reference { get; init; }

        /// <summary>DLL, которую написал бы csc в obj. MSBuild копирует её в bin.</summary>
        public required string Output { get; init; }

        /// <summary>Файлы, по которым проект знают другие.</summary>
        public HashSet<string> Targets { get; } = new(StringComparer.Ordinal);

        /// <summary>Другой проект загружает эту сборку как генератор или анализатор, поэтому нужны и тела методов.</summary>
        public bool Runs { get; set; }
        public Project[] Needs { get; set; } = [];

        /// <summary>Вход, с которым проект в последний раз прошёл без ошибок.</summary>
        public string? Passed { get; set; }

        public string Input() => Arguments + string.Concat(Inputs.Select(path => new FileInfo(path) is { Exists: true } file
            ? $"\n{path} {file.LastWriteTimeUtc.Ticks} {file.Length}" : $"\n{path} нет"));
    }

    public static int Run(string roslyn)
    {
        var temporary = Directory.CreateTempSubdirectory("memprofile-").FullName;
        var loader = AnalyzerAssemblyLoader.CreateNonLockingLoader(Path.Combine(temporary, "analyzers"));
        var metadata = new MetadataCache();
        var solutions = new Dictionary<string, Project[]>();
        Console.WriteLine("готов");
        while (Console.ReadLine() is { } folder)
        {
            if (!solutions.TryGetValue(folder, out var projects))
                solutions[folder] = projects = Load(folder, roslyn);
            var (failed, compiled, images) = Check(projects, (project, output, write) => project.Runs
                ? Library.Build(project.Folder, roslyn, temporary, loader, metadata, output, write)
                : NoEmit.Check(project.Folder, roslyn, temporary, loader, metadata, output, (image, time) => write(image.ToArray(), null, time)));
            // Конец ошибок этого запроса: два потока вывода читаются независимо.
            Console.Error.WriteLine(End);
            Console.WriteLine($"{(failed ? 1 : 0)}\t{folder}\t{projects.Length}\t{compiled}\t{images.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)}");
        }
        Directory.Delete(temporary, recursive: true);
        return 0;
    }

    private static Project[] Load(string folder, string roslyn)
    {
        var analyzers = new ConcurrentDictionary<Project, string[]>();
        Project[] projects = [.. Directory.GetDirectories(folder).Order(StringComparer.Ordinal).AsParallel().AsOrdered().Select(path =>
        {
            var cwd = File.ReadAllText(Path.Combine(path, "cwd")).Trim();
            var response = Path.Combine(path, "args.rsp");
            var parsed = CSharpCommandLineParser.Default.Parse(["/noconfig", "@" + response], cwd, roslyn);
            string Full(string file) => Path.GetFullPath(Path.Combine(cwd, file));
            string[] tools = [.. parsed.AnalyzerReferences.Select(r => Full(r.FilePath))];
            var project = new Project
            {
                Folder = path, Cwd = cwd, Arguments = File.ReadAllText(response), Reference = parsed.OutputRefFilePath is { } reference ? Full(reference) : null,
                Output = Full(Path.Combine(parsed.OutputDirectory, parsed.OutputFileName!)),
                Inputs = [.. parsed.SourceFiles.Select(f => f.Path).Concat(parsed.AdditionalFiles.Select(f => f.Path)).Concat(parsed.AnalyzerConfigPaths)
                    .Concat(tools).Concat(parsed.MetadataReferences.Select(r => r.Reference)).Select(Full).Distinct(StringComparer.Ordinal)],
            };
            analyzers[project] = tools;
            return project;
        })];
        var makers = projects.ToLookup(p => Path.GetFileName(p.Output), StringComparer.Ordinal);
        foreach (var project in projects)
        {
            var needs = new HashSet<Project>();
            foreach (var path in project.Inputs)
            {
                if (Maker(makers[Path.GetFileName(path)], path) is not { } maker || maker == project)
                    continue;
                needs.Add(maker);
                maker.Targets.Add(path);
                maker.Runs |= analyzers[project].Contains(path);
            }
            project.Needs = [.. needs];
        }
        return projects;
    }

    /// <summary>Проект, который создаёт этот файл: его ссылочная сборка, сама DLL в obj или копия DLL в bin того же проекта.</summary>
    private static Project? Maker(IEnumerable<Project> candidates, string path)
    {
        Project[] own = [.. candidates.Where(p => path == p.Reference || path == p.Output || path.StartsWith(p.Cwd + "/", StringComparison.Ordinal))];
        // У проекта с несколькими целевыми фреймворками папка одна, а хвост пути разный: Debug/net10.0/A.dll.
        return own.FirstOrDefault(p => path == p.Reference || path == p.Output)
            ?? (own.Length < 2 ? own.FirstOrDefault() : own.FirstOrDefault(p => Path.GetFileName(Path.GetDirectoryName(path)) == Path.GetFileName(Path.GetDirectoryName(p.Output))));
    }

    private static (bool Failed, int Compiled, TimeSpan Images) Check(Project[] projects, Func<Project, StringWriter, Action<byte[], byte[]?, TimeSpan>, int> compile)
    {
        var gate = new object();
        var waiting = projects.ToList();
        var done = new HashSet<Project>();
        var broken = new HashSet<Project>();
        var (compiled, images) = (0, TimeSpan.Zero);

        // Берёт первый проект, у которого готовы все зависимости. Зависящий от сломанного не проверяется, как в MSBuild.
        Project? Next()
        {
            lock (gate)
            {
                while (true)
                {
                    foreach (var skipped in waiting.Where(p => p.Needs.Any(broken.Contains)).ToArray())
                    {
                        waiting.Remove(skipped);
                        broken.Add(skipped);
                    }
                    if (waiting.Count == 0)
                        return null;
                    if (waiting.Find(p => p.Needs.All(done.Contains)) is { } ready)
                    {
                        waiting.Remove(ready);
                        return ready;
                    }
                    Monitor.Wait(gate);
                }
            }
        }

        void Work()
        {
            while (Next() is { } project)
            {
                var input = project.Input();
                var passed = project.Passed == input;
                if (!passed)
                {
                    var output = new StringWriter(CultureInfo.InvariantCulture);
                    var code = -1;
                    try
                    {
                        code = compile(project, output, (reference, library, time) => Publish(project, reference, library, time));
                    }
                    catch (Exception e)
                    {
                        output.WriteLine(e);
                    }
                    passed = code == 0;
                    project.Passed = passed ? input : null;
                    if (!passed)
                        Console.Error.WriteLine($"{Path.GetFileName(project.Folder)}: код {code}\n{output.ToString()[..Math.Min(2000, output.ToString().Length)]}");
                    Interlocked.Increment(ref compiled);
                }
                lock (gate)
                {
                    (passed ? done : broken).Add(project);
                    Monitor.PulseAll(gate);
                }
            }
        }

        // Файл перезаписывается, только если стал другим: иначе зависимые сочли бы свой вход новым.
        void Publish(Project project, byte[] reference, byte[]? library, TimeSpan time)
        {
            var watch = Stopwatch.StartNew();
            foreach (var path in project.Targets)
            {
                var bytes = path == project.Reference ? reference : library ?? reference;
                if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                    continue;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, bytes);
            }
            lock (gate)
                images += time + watch.Elapsed;
        }

        // Стек как у потоков сервера компиляции: глубокие выражения разбираются рекурсивно.
        Thread[] threads = [.. Enumerable.Range(0, Environment.ProcessorCount).Select(_ => new Thread(Work, 8 * 1024 * 1024))];
        foreach (var thread in threads)
            thread.Start();
        foreach (var thread in threads)
            thread.Join();
        return (broken.Count > 0, compiled, images);
    }

    /// <summary>Настоящая DLL стоковым компилятором, без анализаторов. Она нужна, только если её загрузит другой проект решения.</summary>
    private sealed class Library(string[] args, BuildPaths paths, IAnalyzerAssemblyLoader loader, MetadataCache metadata) : CSharpCompiler(CSharpCommandLineParser.Default, responseFile: null, args, paths, null, loader)
    {
        // Эти файлы проверке не нужны, а папок для них до сборки нет.
        private static readonly string[] s_unwanted = ["/out:", "/refout:", "/pdb:", "/doc:", "/errorlog:", "/generatedfilesout:"];

        public static int Build(string project, string roslyn, string temporary, IAnalyzerAssemblyLoader loader, MetadataCache metadata, StringWriter output, Action<byte[], byte[]?, TimeSpan> write)
        {
            var cwd = File.ReadAllText(Path.Combine(project, "cwd")).Trim();
            var arguments = CommandLineParser.SplitCommandLineIntoArguments(File.ReadAllText(Path.Combine(project, "args.rsp")), removeHashComments: false).ToArray();
            var name = CSharpCommandLineParser.Default.Parse(["/noconfig", .. arguments], cwd, roslyn).OutputFileName!;
            var folder = Directory.CreateDirectory(Path.Combine(temporary, Guid.NewGuid().ToString("N"), "ref")).Parent!.FullName;
            var (library, reference) = (Path.Combine(folder, name), Path.Combine(folder, "ref", name));
            string[] all = ["/noconfig", .. arguments.Where(a => !s_unwanted.Any(u => a.StartsWith(u, StringComparison.OrdinalIgnoreCase))), "/skipanalyzers+", $"/out:{library}", $"/refout:{reference}"];
            var code = new Library(all, new BuildPaths(roslyn, cwd, roslyn, temporary), loader, metadata).Run(output);
            if (code == 0)
                write(File.ReadAllBytes(reference), File.ReadAllBytes(library), TimeSpan.Zero);
            return code;
        }

        public override Func<string, MetadataReferenceProperties, PortableExecutableReference> GetMetadataProvider() => (path, properties) => properties.Kind == MetadataImageKind.Module
            ? MetadataReference.CreateFromFile(path, properties)
            : metadata.Get(path).GetReference(filePath: path, aliases: properties.Aliases, embedInteropTypes: properties.EmbedInteropTypes);
    }
}
