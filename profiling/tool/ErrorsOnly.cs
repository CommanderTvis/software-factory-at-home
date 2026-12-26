using System.Diagnostics;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MemProfile;

/// <summary>
/// Скрипт «только ошибки» для целого решения на стоковых сборках компилятора. Проекты, которые друг от друга не зависят, идут
/// параллельно, по одному на ядро. Проект компилируется снова, только если изменился его вход: аргументы, исходники, настройки или
/// ссылка. Ссылочная сборка проекта перезаписывается, только если стала другой, поэтому правка внутри метода зависимых не трогает.
/// Так же решает MSBuild. Из stdin читается папка с командными строками всех проектов дерева, в ответ печатаются код, папка,
/// число проектов, число скомпилированных и миллисекунды на ссылочные сборки, сумма по проектам.
/// </summary>
internal static class ErrorsOnly
{
    private sealed class Project
    {
        public required string Folder { get; init; }
        public required string Arguments { get; init; }
        public required string[] Inputs { get; init; }
        public required string Reference { get; init; }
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
            var (failed, compiled, images) = Check(projects, (project, output, reference) => NoEmit.Check(project, roslyn, temporary, loader, metadata, output, reference));
            Console.WriteLine($"{(failed ? 1 : 0)}\t{folder}\t{projects.Length}\t{compiled}\t{images.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)}");
        }
        Directory.Delete(temporary, recursive: true);
        return 0;
    }

    private static Project[] Load(string folder, string roslyn)
    {
        Project[] projects = [.. Directory.GetDirectories(folder).Order(StringComparer.Ordinal).AsParallel().AsOrdered().Select(project =>
        {
            var cwd = File.ReadAllText(Path.Combine(project, "cwd"));
            var response = Path.Combine(project, "args.rsp");
            var parsed = CSharpCommandLineParser.Default.Parse(["/noconfig", "@" + response], cwd, roslyn);
            string Full(string path) => Path.GetFullPath(Path.Combine(cwd, path));
            return new Project
            {
                Folder = project, Arguments = File.ReadAllText(response), Reference = Full(parsed.OutputRefFilePath!),
                Inputs = [.. parsed.SourceFiles.Select(f => f.Path).Concat(parsed.AdditionalFiles.Select(f => f.Path)).Concat(parsed.AnalyzerConfigPaths)
                    .Concat(parsed.AnalyzerReferences.Select(r => r.FilePath)).Concat(parsed.MetadataReferences.Select(r => r.Reference)).Select(Full).Distinct(StringComparer.Ordinal)],
            };
        })];
        var outputs = projects.ToDictionary(p => p.Reference, StringComparer.Ordinal);
        foreach (var project in projects)
            project.Needs = [.. project.Inputs.Where(outputs.ContainsKey).Select(path => outputs[path])];
        return projects;
    }

    private static (bool Failed, int Compiled, TimeSpan Images) Check(Project[] projects, Func<string, StringWriter, Action<MemoryStream, TimeSpan>, int> compile)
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
                        code = compile(project.Folder, output, (image, time) => Write(project.Reference, image, time));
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

        void Write(string path, MemoryStream image, TimeSpan time)
        {
            var watch = Stopwatch.StartNew();
            var bytes = image.ToArray();
            if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
            {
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
}
