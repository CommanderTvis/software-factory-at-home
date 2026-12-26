using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Emit;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using BindingDiagnosticBag = Microsoft.CodeAnalysis.CSharp.BindingDiagnosticBag;

[assembly: IgnoresAccessChecksTo("Microsoft.CodeAnalysis")]
[assembly: IgnoresAccessChecksTo("Microsoft.CodeAnalysis.CSharp")]

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class IgnoresAccessChecksToAttribute(string assemblyName) : Attribute
    {
        public string AssemblyName { get; } = assemblyName;
    }
}

namespace StockCheck
{
    /// <summary>
    /// Сборки Roslyn прямо из SDK, один процесс, как у сервера компилятора. Стадии те же, что у sfah check: разбор, генераторы, объявления,
    /// связывание и понижение тел, документация, лишние using. IL не пишется, анализаторы не запускаются. Аргументы берутся из плана sfah:
    /// <c>stockcheck папка-roslyn кэш-sfah план.json корень-worktree число-проектов-сразу повторы</c>.
    /// Метаданные живут между повторами, а перед последним забываются.
    /// На каждый повтор печатается строка: миллисекунды, процессорные миллисекунды, число ошибок.
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            AssemblyLoadContext.Default.Resolving += (context, name) =>
            {
                var path = Path.Combine(args[0], name.CultureName ?? "", name.Name + ".dll");
                return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
            };
            return Run(args[0], args[1], args[2], args[3], int.Parse(args[4]), int.Parse(args[5]));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Run(string roslyn, string cache, string plan, string root, int parallel, int repeats)
        {
            var projects = Plan.Read(cache, plan, root);
            var solution = new Solution(roslyn, projects, parallel);
            var errors = 0;
            for (var i = 0; i < repeats; i++)
            {
                // Последний повтор — первая проверка в прогретом процессе: этих пакетов он ещё не видел, как и наш воркер.
                if (i > 0 && i == repeats - 1)
                    solution.Forget();
                // Первый повтор считается от запуска процесса: старт рантайма ждёт и пользователь.
                using var process = Process.GetCurrentProcess();
                var (began, cpu) = i == 0 ? (process.StartTime, TimeSpan.Zero) : (DateTime.Now, Environment.CpuUsage.TotalTime);
                StageTrace.Note("begin", root);
                errors = solution.Check();
                StageTrace.Note("end", root);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{(DateTime.Now - began).TotalMilliseconds:0}\t{(Environment.CpuUsage.TotalTime - cpu).TotalMilliseconds:0}\t{errors}"));
            }
            return errors == 0 ? 0 : 1;
        }
    }

    /// <summary>Стадии каждого проекта в виде, который пишет воркер: <c>SFAH_TRACE=файл</c>. Процессорного времени здесь нет.</summary>
    internal static class StageTrace
    {
        private static readonly string? s_file = Environment.GetEnvironmentVariable("SFAH_TRACE") is { Length: > 0 } file ? file : null;
        private static readonly Lock s_guard = new();

        /// <summary>Те же числа, что у воркера: время, процессорное время, паузы мусорщика, сборки второго и нулевого поколения, работа JIT и методы.</summary>
        public static void Note(string kind, string root) => Write(kind + "\t" + root, Environment.TickCount64, Environment.CpuUsage.TotalTime.TotalMilliseconds,
            GC.GetTotalPauseDuration().TotalMilliseconds, GC.CollectionCount(2), GC.CollectionCount(0),
            System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds, System.Runtime.JitInfo.GetCompiledMethodCount());

        public static void Write(string kind, string project, string name, params double[] values) => Write(string.Join('\t', kind, project, name), values);

        private static void Write(string head, params double[] values)
        {
            if (s_file is null)
                return;
            lock (s_guard)
                File.AppendAllText(s_file, string.Join('\t', [head, .. values.Select(value => value.ToString("0", CultureInfo.InvariantCulture))]) + "\n");
        }
    }

    internal sealed record Project(string Name, string Directory, string[] Args, string[] Outputs)
    {
        public int[] Dependencies { get; set; } = [];
        public bool IsAnalyzer { get; set; }
    }

    internal static class Plan
    {
        private const string Mark = "{sfah-root}";

        public static Project[] Read(string cache, string plan, string root)
        {
            var folder = Path.GetDirectoryName(plan)!;
            using var stored = JsonDocument.Parse(File.ReadAllBytes(plan));
            var projects = stored.RootElement.GetProperty("Projects").EnumerateArray().Select(entry =>
            {
                using var part = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, entry.GetProperty("Plan").GetString() + ".part")));
                var project = part.RootElement;
                string Expand(string? value) => value!.Replace(Mark, root, StringComparison.Ordinal);
                var directory = Path.GetDirectoryName(Expand(project.GetProperty("Project").GetString()))!;
                var copies = project.GetProperty("GeneratedAssemblies").EnumerateObject()
                    .ToDictionary(pair => Expand(pair.Name), pair => Path.Combine(cache, "generated", pair.Value.GetString()!));
                var args = project.GetProperty("Args").EnumerateArray().Select(arg => Expand(arg.GetString()))
                    .Select(arg => ReferencePath(arg) is { } path && copies.TryGetValue(Path.GetFullPath(path, directory), out var copy) ? arg.Replace(path, copy) : arg).ToArray();
                foreach (var file in project.GetProperty("Generated").EnumerateObject().Where(file => !File.Exists(Expand(file.Name))))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Expand(file.Name))!);
                    File.WriteAllText(Expand(file.Name), Expand(file.Value.GetString()));
                }
                return new Project(Path.GetFileNameWithoutExtension(project.GetProperty("Project").GetString()!) + " " + project.GetProperty("Framework").GetString(), directory, args,
                    [.. project.GetProperty("Outputs").EnumerateArray().Select(output => Expand(output.GetString()))]);
            }).ToArray();
            var owners = projects.SelectMany((project, i) => project.Outputs.Select(output => (output, i))).ToDictionary(pair => pair.output, pair => pair.i);
            for (var i = 0; i < projects.Length; i++)
            {
                var used = projects[i].Args.Select(arg => (arg, path: ReferencePath(arg))).Where(pair => pair.path is not null)
                    .Select(pair => (pair.arg, found: owners.TryGetValue(Path.GetFullPath(pair.path!, projects[i].Directory), out var owner) ? owner : -1))
                    .Where(pair => pair.found >= 0 && pair.found != i).ToList();
                projects[i].Dependencies = [.. used.Select(pair => pair.found).Distinct()];
                foreach (var (arg, found) in used.Where(pair => IsAnalyzer(pair.arg)))
                    projects[found].IsAnalyzer = true;
            }
            return projects;
        }

        public static bool IsAnalyzer(string arg) => arg.StartsWith("/analyzer:", StringComparison.OrdinalIgnoreCase);

        public static string? ReferencePath(string arg)
        {
            if (!IsAnalyzer(arg) && !arg.StartsWith("/reference:", StringComparison.OrdinalIgnoreCase))
                return null;
            var value = arg[(arg.IndexOf(':') + 1)..];
            // Псевдоним: /reference:имя=путь.
            if (value.IndexOf('=') is > 0 and var equals && !value[..equals].Contains('/'))
                value = value[(equals + 1)..];
            return value.Trim('"');
        }
    }

    internal sealed class Solution(string roslyn, Project[] projects, int parallel)
    {
        // Сервер компилятора тоже держит метаданные между проектами.
        private readonly ConcurrentDictionary<(string, MetadataReferenceProperties), PortableExecutableReference> _references = new();
        private readonly string _temporary = Directory.CreateTempSubdirectory("stockcheck-").FullName;
        private IAnalyzerAssemblyLoader? _loader;
        private int _round;

        public void Forget() => _references.Clear();

        public int Check()
        {
            _loader ??= AnalyzerAssemblyLoader.CreateNonLockingLoader(Path.Combine(_temporary, "analyzers"));
            var output = Path.Combine(_temporary, (_round++).ToString());
            Directory.CreateDirectory(output);
            using var places = new SemaphoreSlim(parallel);
            // Загрузчик ищет сборку генератора по её имени, поэтому файл называется так же.
            var targets = projects.Select((project, index) => Path.Combine(Directory.CreateDirectory(Path.Combine(output, index.ToString())).FullName, Path.GetFileName(project.Outputs[0]))).ToArray();
            var ready = projects.Select(_ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            var errors = 0;
            Task.WaitAll(projects.Select(async (project, index) =>
            {
                var built = await Task.WhenAll(project.Dependencies.Select(d => ready[d].Task));
                await places.WaitAsync();
                try
                {
                    var thread = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                    new Thread(() =>
                    {
                        try
                        {
                            thread.SetResult(Compile(project, built, targets[index]));
                        }
                        catch (Exception e)
                        {
                            thread.SetException(e);
                        }
                    }, 8 * 1024 * 1024).Start();
                    Interlocked.Add(ref errors, await thread.Task);
                }
                finally
                {
                    places.Release();
                    ready[index].TrySetResult(targets[index]);
                }
            }).ToArray());
            return errors;
        }

        private int Compile(Project project, string[] built, string target)
        {
            var replacements = project.Dependencies.Zip(built).SelectMany(pair => projects[pair.First].Outputs.Select(output => (output, pair.Second)))
                .ToDictionary(pair => pair.output, pair => pair.Second);
            string[] args = [.. project.Args.Select(arg => Plan.ReferencePath(arg) is { } path && replacements.TryGetValue(Path.GetFullPath(path, project.Directory), out var file) ? arg.Replace(path, file) : arg)];
            var compiler = new Compiler(args, new BuildPaths(roslyn, project.Directory, roslyn, _temporary), _loader!,
                (path, properties) => _references.GetOrAdd((path, properties), key => MetadataReference.CreateFromFile(key.Item1, key.Item2)), project.IsAnalyzer, target);
            var output = new StringWriter(CultureInfo.InvariantCulture);
            compiler.Run(output);
            var lines = (output.ToString() + string.Join('\n', compiler.Errors)).Split('\n').Where(line => line.Contains(" error ") || line.Contains("error CS")).Distinct().ToList();
            foreach (var line in lines.Take(5))
                Console.Error.WriteLine($"{project.Name}: {line}");
            return lines.Count;
        }
    }

    internal sealed class Compiler(
        string[] args, BuildPaths paths, IAnalyzerAssemblyLoader loader, Func<string, MetadataReferenceProperties, PortableExecutableReference> metadata, bool isAnalyzer, string target)
        : CSharpCompiler(CSharpCommandLineParser.Default, responseFile: null, args, paths, null, loader)
    {
        private readonly long _began = Environment.TickCount64;

        public List<string> Errors { get; } = [];

        public override Func<string, MetadataReferenceProperties, PortableExecutableReference> GetMetadataProvider() => metadata;

        /// <summary>Входы прочитаны и разобраны самим csc, дальше стадии, которые он прошёл бы до записи IL.</summary>
        protected override int? CheckCache(
            Compilation compilation, ImmutableArray<DiagnosticAnalyzer> analyzers, ImmutableArray<ISourceGenerator> generators,
            ImmutableArray<AdditionalText> additionalTexts, CancellationToken cancellationToken, out object? cacheState)
        {
            cacheState = null;
            var input = (CSharpCompilation)compilation;
            var name = Path.GetFileName(Arguments.OutputFileName) ?? "";
            var (stage, began) = ("read", _began);
            void Mark(string next)
            {
                StageTrace.Write("stage", name, stage, began, Environment.TickCount64);
                (stage, began) = (next, Environment.TickCount64);
            }

            Mark("generate");
            var bag = BindingDiagnosticBag.GetInstance(withDiagnostics: true, withDependencies: false);
            input.GetDiagnosticsWithoutSeverityFiltering(CompilationStage.Parse, includeEarlierStages: false, bag, symbolFilter: null, cancellationToken);
            if (!generators.IsEmpty)
            {
                AnalyzerConfigSet? configs = null;
                var repeated = DiagnosticBag.GetInstance();
                if (!Arguments.AnalyzerConfigPaths.IsEmpty)
                    TryGetAnalyzerConfigSet(Arguments.AnalyzerConfigPaths, repeated, out configs);
                var options = GetCompilerAnalyzerConfigOptionsProvider(configs, additionalTexts, repeated, input,
                    configs is null ? default : [.. Arguments.SourceFiles.Select(file => configs.GetOptionsForSourcePath(file.Path))]);
                var driver = CreateGeneratorDriver(Arguments.OutputDirectory, Arguments.ParseOptions, generators, options, additionalTexts, Arguments.ChecksumAlgorithm)
                    .RunGeneratorsAndUpdateCompilation(input, out var output, out _, cancellationToken);
                input = (CSharpCompilation)output;
                foreach (var generator in driver.GetTimingInfo().GeneratorTimes)
                    StageTrace.Write("generator", name, generator.Generator.GetGeneratorType().FullName ?? "", generator.ElapsedTime.TotalMilliseconds);
            }
            Mark("declare");
            input.GetDiagnosticsWithoutSeverityFiltering(CompilationStage.Declare, includeEarlierStages: false, bag, symbolFilter: null, cancellationToken);
            Mark("bodies");
            var module = (PEModuleBuilder?)input.CreateModuleBuilder(
                EmitOptions.Default, debugEntryPoint: null, sourceLinkStream: null, embeddedTexts: null, manifestResources: null, testData: null, bag.DiagnosticBag!, cancellationToken);
            if (module is not null)
            {
                MethodCompiler.CompileMethodBodies(input, module, emittingPdb: false, hasDeclarationErrors: false, emitMethodBodies: false, bag, filterOpt: null, cancellationToken);
                module.CompilationFinished();
            }
            DocumentationCommentCompiler.WriteDocumentationCommentXml(input, null, null, bag, cancellationToken);
            input.ReportUnusedImports(filterTree: null, bag, cancellationToken);
            var visible = DiagnosticBag.GetInstance();
            input.FilterAndAppendDiagnostics(visible, bag.DiagnosticBag!.ToReadOnly(), exclude: null, cancellationToken);
            Errors.AddRange(visible.ToReadOnlyAndFree().Where(d => d.Severity == DiagnosticSeverity.Error && !d.IsSuppressed).Select(d => CSharpDiagnosticFormatter.Instance.Format(d)));
            Mark("reference");
            // Зависимым нужна ссылочная сборка, а генератор из того же решения — настоящая.
            using var stream = File.Create(target);
            input.Emit(stream, options: isAnalyzer ? null : new EmitOptions(metadataOnly: true, includePrivateMembers: false), cancellationToken: cancellationToken);
            Mark("");
            return Errors.Count == 0 ? Succeeded : Failed;
        }
    }
}
