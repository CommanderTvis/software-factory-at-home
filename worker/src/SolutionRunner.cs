using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;

namespace Sfah.Worker;

/// <summary>
/// Выполняет <c>check</c> и <c>verify</c> для решения. Проекты идут в порядке зависимостей, а вместо собранных
/// MSBuild файлов каждый получает ссылочные сборки уже проверенных проектов, поэтому собирать worktree заранее не нужно.
/// </summary>
internal sealed partial class SolutionRunner(CompilerHost host, ProjectPlans plans, string cacheDirectory, string dotnet, string roslyn)
{
    private readonly SemaphoreSlim _stock = new(1);

    /// <param name="Stated">Аргументы, как их назвал MSBuild. В <paramref name="Args"/> часть путей уже ведёт в общий кэш.</param>
    private sealed record Node(PlannedProject Project, string Directory, string[] Args, string[] Stated, int[] Dependencies, bool IsAnalyzer)
    {
        /// <summary>Сколько файлов на самом длинном пути от этого проекта до конца проверки.</summary>
        public long Path { get; set; }

        /// <summary>На проект ссылаются другие проекты запроса.</summary>
        public bool IsAwaited { get; set; }
    }

    /// <summary>Что подставлять вместо выхода проекта: ссылочную сборку или, для анализаторов, настоящую.</summary>
    private sealed record Built(string? Reference, string? Assembly);

    public Response Check(Request request, CancellationToken cancellationToken) => Run(request, (node, args, publish) =>
    {
        var response = host.Compile(request with
        {
            Op = "compile", Args = args, Cwd = node.Directory, Check = true, WantReference = true, IsReferenceLate = !node.IsAwaited, Path = node.Path,
        }, cancellationToken, node.IsAnalyzer ? null : publish);
        string? assembly = null;
        if (node.IsAnalyzer && response is { ExitCode: 0, Error: null })
        {
            var built = BuildAnalyzer(request, node, args, cancellationToken);
            if (built.ExitCode != 0 || built.Error is not null)
                return (built, new Built(response.Reference, null));
            assembly = built.Reference;
        }
        return (response, new Built(response.Reference, assembly));
    }, cancellationToken);

    public Response Verify(Request request, CancellationToken cancellationToken) => Run(request, (node, args, _) =>
    {
        var directory = Directory.CreateTempSubdirectory("sfah-verify-").FullName;
        try
        {
            var report = new StringBuilder();
            var mismatched = false;
            var times = new List<string>();
            T Timed<T>(string what, Func<T> work)
            {
                var watch = Stopwatch.StartNew();
                var result = work();
                times.Add($"{what} {watch.Elapsed.TotalSeconds:0.0} s");
                return result;
            }

            var name = $"{Path.GetFileName(ProjectPlans.Expand(node.Project.Project, request.Root))} {node.Project.Framework}".TrimEnd();
            void Compare(string what, string stock, string ours)
            {
                if (stock == ours)
                    return;
                mismatched = true;
                report.AppendLine($"{name}: {what} mismatch").AppendLine("  csc:  " + stock.ReplaceLineEndings("\n        ")).AppendLine("  sfah: " + ours.ReplaceLineEndings("\n        "));
            }

            // Оба компилятора пишут в одни и те же пути: полный путь PDB входит в сборку.
            string[] redirected = [.. args.Select(arg => Redirect(arg, directory)).OfType<string>()];
            var stockOutput = Timed("csc", () => RunStock(request, redirected, node.Directory, directory, cancellationToken));
            var stockFiles = TakeFiles(directory);

            var compile = request with { Op = "compile", Args = redirected, Cwd = node.Directory, OutputRoot = directory };
            var fresh = Timed("sfah", () => host.Compile(compile, cancellationToken));
            Compare("exit code", stockOutput.ExitCode.ToString(), fresh.ExitCode.ToString());
            Compare("output", Normalize(stockOutput.Output), Normalize(fresh.Output));
            Compare("assembly contents", stockFiles, TakeFiles(directory));

            if (fresh.ExitCode == 0)
            {
                var cached = Timed("cache", () => host.Compile(compile, cancellationToken));
                Compare("cached output", Normalize(stockOutput.Output), Normalize(cached.Output));
                Compare("cached assembly contents", stockFiles, TakeFiles(directory));
            }

            var check = Timed("check", () => host.Compile(request with { Op = "compile", Args = args, Cwd = node.Directory, Check = true, WantReference = true }, cancellationToken));
            Compare("check diagnostics", Diagnostics(stockOutput.Output), Diagnostics(check.Output));

            string? assembly = null;
            if (node.IsAnalyzer && check.ExitCode == 0)
                assembly = BuildAnalyzer(request, node, args, cancellationToken).Reference;
            if (request.Verbose)
                report.Insert(0, $"{name}: {string.Join(", ", times)}\n");
            var response = new Response { ExitCode = mismatched ? 1 : 0, Output = report.ToString(), FromCache = fresh.FromCache };
            return (response, new Built(check.Reference, assembly));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }, cancellationToken);

    /// <param name="step">Проверяет один проект. Ссылочную сборку может отдать зависимым раньше, чем ответит сам.</param>
    private Response Run(Request request, Func<Node, string[], Action<string>?, (Response Response, Built Built)> step, CancellationToken cancellationToken)
    {
        if (FindTarget(request, out var problem) is not { } target)
            return new Response { ExitCode = 2, Output = problem + "\n" };
        var watch = Stopwatch.StartNew();
        var (plan, error) = plans.Get(target, request.Root, request.Configuration, request.NoCache, cancellationToken);
        if (plan is null)
            return new Response { ExitCode = 1, Output = error };

        var planned = watch.Elapsed;
        var nodes = Prepare(plan, request.Root);
        if (StageTrace.IsOn)
        {
            string Output(Node node) => node.Args.FirstOrDefault(a => a.StartsWith("/out:", StringComparison.OrdinalIgnoreCase)) is { } arg ? Path.GetFullPath(arg[5..].Trim('"'), node.Directory) : node.Directory;
            StageTrace.Note("begin", request.Root);
            foreach (var node in nodes)
                StageTrace.Note("node", Output(node), node.IsAnalyzer ? "analyzer" : "", string.Join('|', node.Dependencies.Select(d => Output(nodes[d]))));
        }
        var order = Order(nodes).ToArray();
        MeasurePaths(nodes, order);
        // Ссылочная сборка каждого проекта. Она появляется раньше ответа, и до его конца зависимые считают её предварительной.
        var published = nodes.Select(_ => new TaskCompletionSource<Built?>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var awaited = nodes.SelectMany(node => node.Dependencies).ToHashSet();
        foreach (var index in awaited)
            nodes[index].IsAwaited = true;
        var steps = new Task<(Response Response, Built? Built)>[nodes.Length];
        foreach (var index in order)
            steps[index] = CheckNode(index);

        async Task<(Response Response, Built? Built)> CheckNode(int index)
        {
            var node = nodes[index];
            try
            {
                var used = await Task.WhenAll(node.Dependencies.Select(d => published[d].Task));
                var result = await Task.Factory.StartNew(() => Step(node, used, awaited.Contains(index) ? built => published[index].TrySetResult(built) : null), TaskCreationOptions.LongRunning);
                // Место в очереди уже свободно. Подтверждающая проверка зависимости могла дать другую сборку, тогда ответ по прежней не годится.
                var final = (await Task.WhenAll(node.Dependencies.Select(d => steps[d]))).Select(step => step.Built).ToArray();
                if (!final.SequenceEqual(used))
                    result = await Task.Factory.StartNew(() => Step(node, final, publish: null), TaskCreationOptions.LongRunning);
                published[index].TrySetResult(result.Built);
                return result;
            }
            catch (Exception e)
            {
                published[index].TrySetException(e);
                throw;
            }
        }

        (Response Response, Built? Built) Step(Node node, Built?[] dependencies, Action<Built>? publish)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var replacements = new Dictionary<string, Built>(StringComparer.Ordinal);
            foreach (var (dependency, found) in node.Dependencies.Zip(dependencies))
            {
                // Генератор с ошибкой в теле даёт ссылочную сборку, но запускать нечего: в bin лежала бы старая.
                if (found is not { Reference: not null } built || nodes[dependency].IsAnalyzer && built.Assembly is null)
                    return (new Response
                    {
                        ExitCode = 1,
                        Output = $"{ProjectPlans.Expand(node.Project.Project, request.Root)}: skipped, errors in {ProjectPlans.Expand(nodes[dependency].Project.Project, request.Root)}\n",
                    }, null);
                foreach (var output in nodes[dependency].Project.Outputs)
                    replacements[ProjectPlans.Expand(output, request.Root)] = built;
            }
            var args = node.Args.Select(arg => Substitute(arg, node.Directory, replacements)).ToArray();
            return host.OnCompilerThread<(Response, Built?)>(() =>
            {
                var (response, built) = step(node, args, publish is null ? null : reference => publish(new Built(reference, null)));
                return (response with { Output = RestorePaths(response.Output, node, args, request.Root) }, built);
            });
        }

        Task.WaitAll(steps);
        StageTrace.Note("end", request.Root);
        var responses = steps.Select(s => s.Result.Response).ToList();
        var prepareFailed = plan.Errors.Length > 0 || plan.Skipped.Length > 0;
        var skipped = plan.Skipped.Length == 0
            ? null
            : plan.Skipped.Select(item => new SkippedProject(
                ProjectPlans.Expand(item.Project, request.Root),
                ProjectPlans.Expand(item.Reason, request.Root))).ToArray();
        var prepareErrors = plan.UnattributedErrors.Length > 0
            ? ProjectPlans.Expand(plan.UnattributedErrors, request.Root)
            : prepareFailed && skipped is null
                ? ProjectPlans.Expand(plan.Errors, request.Root)
                : "";
        var timings = "";
        if (request.Verbose)
        {
            timings = $"{planned.TotalMilliseconds,8:0} ms  project plan ({plan.Origin})\n" + string.Concat(nodes.Zip(steps, (node, step) => (node, step.Result.Response))
                .OrderByDescending(pair => pair.Response.Milliseconds)
                .Select(pair => $"{pair.Response.Milliseconds,8:0} ms  {(pair.Response.FromCache ? "cache" : pair.Response.Incremental ? "body " : "     ")}  {Path.GetFileNameWithoutExtension(pair.node.Project.Project)} {pair.node.Project.Framework}\n"));
        }
        return new Response
        {
            ExitCode = responses.Any(r => r.ExitCode != 0) || prepareFailed ? 1 : 0,
            Error = responses.Select(r => r.Error).FirstOrDefault(e => e is not null),
            // Проект с несколькими target framework повторяет одни и те же строки.
            // Сообщения уровня info csc печатает, а MSBuild их не показывает: dotnet build о них молчит.
            Output = timings + string.Concat(responses.SelectMany(r => r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                .Where(l => !InfoLine().IsMatch(l)).Distinct().Select(l => l.TrimEnd('\r') + "\n")),
            CacheMismatch = responses.Any(r => r.CacheMismatch),
            Unexplained = responses.Any(r => r.Unexplained),
            Projects = nodes.Length,
            CachedProjects = responses.Count(r => r.FromCache),
            FromCache = steps.Length > 0 && steps.All(s => s.Result.Response.FromCache),
            PrepareFailed = prepareFailed,
            Skipped = skipped,
            PrepareErrors = prepareErrors,
            Milliseconds = watch.Elapsed.TotalMilliseconds,
        };
    }

    private static string? FindTarget(Request request, out string problem)
    {
        problem = "";
        var start = Path.GetFullPath(request.Target, request.Cwd);
        if (File.Exists(start))
            return start;
        for (var directory = start; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            foreach (var pattern in new[] { "*.slnx", "*.sln", "*.csproj" })
            {
                var found = Directory.Exists(directory) ? Directory.GetFiles(directory, pattern) : [];
                if (found.Length == 1)
                    return found[0];
                if (found.Length > 1)
                {
                    problem = $"multiple {pattern} files in {directory}, specify one: sfah check <file>";
                    return null;
                }
            }
            if (directory == request.Root)
                break;
        }
        problem = $"no C# solution or project found from {start} to {request.Root}";
        return null;
    }

    private Node[] Prepare(ProjectPlan plan, string root)
    {
        var owners = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < plan.Projects.Length; i++)
        {
            foreach (var output in plan.Projects[i].Outputs)
                owners[ProjectPlans.Expand(output, root)] = i;
        }

        var nodes = new Node[plan.Projects.Length];
        var analyzers = new HashSet<int>();
        for (var i = 0; i < nodes.Length; i++)
        {
            var project = plan.Projects[i];
            var directory = Path.GetDirectoryName(ProjectPlans.Expand(project.Project, root))!;
            string[] stated = [.. project.Args.Select(arg => ProjectPlans.Expand(arg, root))];
            var args = stated;
            var dependencies = new HashSet<int>();
            foreach (var arg in args.Where(a => ProjectPlans.IsReference(a) || ProjectPlans.IsAnalyzer(a)))
            {
                if (!owners.TryGetValue(Path.GetFullPath(ProjectPlans.ReferencePath(arg), directory), out var owner) || owner == i)
                    continue;
                dependencies.Add(owner);
                if (ProjectPlans.IsAnalyzer(arg))
                    analyzers.Add(owner);
            }
            foreach (var (path, content) in project.Generated)
            {
                var file = ProjectPlans.Expand(path, root);
                if (ProjectPlans.IsRewritten(file))
                    args = [.. args.Select(arg => arg.StartsWith('/') && arg != file || Path.GetFullPath(arg.Trim('"'), directory) != file ? arg : StoreRewritten(file, content))];
                else
                    WriteGenerated(file, ProjectPlans.Expand(content, root));
            }
            if (project.GeneratedAssemblies.Count > 0)
            {
                var copies = project.GeneratedAssemblies.ToDictionary(pair => ProjectPlans.Expand(pair.Key, root), pair => plans.StoredPath(pair.Value), StringComparer.Ordinal);
                args = [.. args.Select(arg => (ProjectPlans.IsReference(arg) || ProjectPlans.IsAnalyzer(arg) || ProjectPlans.IsResource(arg))
                    && (ProjectPlans.IsResource(arg) ? ProjectPlans.ResourcePath(arg) : ProjectPlans.ReferencePath(arg)) is var path
                    && copies.TryGetValue(Path.GetFullPath(path, directory), out var copy) ? arg.Replace(path, copy, StringComparison.Ordinal) : arg)];
            }
            nodes[i] = new Node(project, directory, args, stated, [.. dependencies], false);
        }
        foreach (var analyzer in analyzers)
            nodes[analyzer] = nodes[analyzer] with { IsAnalyzer = true };
        return nodes;
    }

    /// <summary>Приводит файлы, которые создаёт MSBuild, к состоянию, соответствующему плану. Совпадающие не трогает.</summary>
    private static void WriteGenerated(string path, string content)
    {
        if (File.Exists(path) && File.ReadAllText(path) == content)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>
    /// Атрибуты сборки и точка входа xunit проверяются по общей для всех worktree копии в кэше. Файл в obj остаётся как есть:
    /// в нём настоящие версия, пути и имена, и следующая сборка должна взять их, а не копию.
    /// </summary>
    private string StoreRewritten(string file, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var stored = Path.Combine(cacheDirectory, "generated", Convert.ToHexStringLower(SHA256.HashData(bytes))[..32], Path.GetFileName(file));
        if (File.Exists(stored))
            return stored;
        Directory.CreateDirectory(Path.GetDirectoryName(stored)!);
        var partial = $"{stored}.{Guid.NewGuid():N}";
        File.WriteAllBytes(partial, bytes);
        File.Move(partial, stored, overwrite: true);
        return stored;
    }

    private static IEnumerable<int> Order(Node[] nodes)
    {
        var done = new HashSet<int>();
        var active = new HashSet<int>();
        var order = new List<int>();
        void Visit(int index)
        {
            if (done.Contains(index))
                return;
            if (!active.Add(index))
                throw new InvalidOperationException($"dependency cycle through {nodes[index].Project.Project}");
            foreach (var dependency in nodes[index].Dependencies)
                Visit(dependency);
            done.Add(index);
            order.Add(index);
        }
        for (var i = 0; i < nodes.Length; i++)
            Visit(i);
        return order;
    }

    /// <summary>Зависимым нужны только объявления, это примерно половина работы проекта, а его тела идут рядом с ними.</summary>
    private static void MeasurePaths(Node[] nodes, int[] order)
    {
        // Ссылки читает и проект без единого файла.
        const int Empty = 20;
        foreach (var index in order.Reverse())
        {
            var node = nodes[index];
            var own = Empty + node.Args.Count(arg => !arg.StartsWith('/') || arg.EndsWith(".cs", StringComparison.Ordinal));
            node.Path = own / 2 + Math.Max(own / 2, node.Path);
            foreach (var dependency in node.Dependencies)
                nodes[dependency].Path = Math.Max(nodes[dependency].Path, node.Path);
        }
    }

    private static string Substitute(string arg, string directory, Dictionary<string, Built> replacements)
    {
        var analyzer = ProjectPlans.IsAnalyzer(arg);
        if (!analyzer && !ProjectPlans.IsReference(arg))
            return arg;
        var path = ProjectPlans.ReferencePath(arg);
        if (!replacements.TryGetValue(Path.GetFullPath(path, directory), out var built))
            return arg;
        return (analyzer ? built.Assembly : built.Reference) is { } stored ? arg.Replace(path, stored, StringComparison.Ordinal) : arg;
    }

    /// <summary>
    /// Сборки из того же решения и те, что цель MSBuild положила в obj, взяты из хранилища,
    /// а сообщения о них называют путь, который дал MSBuild.
    /// </summary>
    private static string RestorePaths(string output, Node node, string[] args, string root)
    {
        foreach (var (from, to) in args.Zip(node.Stated).Where(pair => pair.First != pair.Second && (ProjectPlans.IsAnalyzer(pair.Second) || ProjectPlans.IsReference(pair.Second))))
            output = output.Replace(ProjectPlans.ReferencePath(from), Path.GetFullPath(ProjectPlans.ReferencePath(to), node.Directory), StringComparison.Ordinal);
        return RestoreRoot(output, root);
    }

    /// <summary>Путь worktree там, где проверка подменила его общим: в стеке упавшего генератора и в месте объявления, если два имени одинаковы.</summary>
    internal static string RestoreRoot(string output, string root) =>
        output.Replace(" in " + BuiltRoot, " in " + root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            .Replace("[" + BuiltRoot, "[" + root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private const string BuiltRoot = RoslynCompiler.BuiltRoot;

    /// <summary>Анализатор из того же решения нужен настоящей сборкой: он выполняется внутри компилятора.</summary>
    private Response BuildAnalyzer(Request request, Node node, string[] args, CancellationToken cancellationToken)
    {
        var name = args.First(a => a.StartsWith("/out:", StringComparison.OrdinalIgnoreCase))[5..].Trim('"');
        var identity = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request.Root + "\n" + node.Project.Project + "\n" + node.Project.Framework)))[..32];
        var target = Path.Combine(cacheDirectory, "built", identity, Path.GetFileName(name));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // От папки сборки генераторы называют созданные ими файлы, и эти имена попадают в отладочную информацию. Своя папка у каждого worktree
        // дала бы разные сборки из одного кода, поэтому в них записана та, куда собрал бы MSBuild.
        var worktree = request.Root + Path.DirectorySeparatorChar;
        var stated = Path.GetDirectoryName(Path.GetFullPath(name, node.Directory)) + Path.DirectorySeparatorChar;
        var shown = stated.StartsWith(worktree, StringComparison.Ordinal) ? BuiltRoot + stated[worktree.Length..].Replace('\\', '/') : stated;
        string[] dropped = ["/out:", "/refout:", "/doc:", "/debug", "/errorlog:", "/pdb:", "/sourcelink:", "/embed"];
        string[] build =
        [
            .. args.Where(a => !dropped.Any(d => a.StartsWith(d, StringComparison.OrdinalIgnoreCase))),
            "/debug:embedded", "/skipanalyzers+", $"/pathmap:{worktree}={BuiltRoot},{Path.GetDirectoryName(target)}{Path.DirectorySeparatorChar}={shown}",
            "/out:" + target,
        ];
        var response = host.Compile(request with { Op = "compile", Args = build, Cwd = node.Directory, Check = false }, cancellationToken);
        return response.ExitCode == 0 && response.Error is null
            ? response with { Reference = host.StoreAnalyzer(target) }
            : response;
    }

    /// <summary>То же, что <see cref="CompilerHost.Compile"/>, но в отдельном процессе: проект, на котором воркер упал, снова его не уронит.</summary>
    public Response CompileByStock(Request request, string[] args, CSharpCommandLineArguments parsed, CancellationToken cancellationToken)
    {
        var directory = Directory.CreateTempSubdirectory("sfah-stock-").FullName;
        try
        {
            var reference = Path.Combine(directory, "ref", parsed.OutputFileName ?? "reference.dll");
            string[] actual = !request.Check ? args :
            [
                .. args.Where(arg => !arg.StartsWith("/refout:", StringComparison.OrdinalIgnoreCase)).Select(arg => Redirect(arg, directory)).OfType<string>(),
                "/refout:" + reference,
            ];
            Directory.CreateDirectory(Path.GetDirectoryName(reference)!);
            var (exitCode, output) = RunStock(request, actual, request.Cwd, directory, cancellationToken);
            return new Response
            {
                ExitCode = exitCode, Output = output,
                Reference = request.Check && exitCode == 0 && File.Exists(reference) ? host.StoreObject(File.ReadAllBytes(reference)) : null,
            };
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string? Redirect(string arg, string directory)
    {
        if (arg.StartsWith("/errorlog:", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("/generatedfilesout:", StringComparison.OrdinalIgnoreCase))
            return null;
        foreach (var (option, folder) in new[] { ("/out:", "out"), ("/refout:", "ref"), ("/doc:", "doc"), ("/pdb:", "out") })
        {
            if (!arg.StartsWith(option, StringComparison.OrdinalIgnoreCase))
                continue;
            Directory.CreateDirectory(Path.Combine(directory, folder));
            return option + Path.Combine(directory, folder, Path.GetFileName(arg[option.Length..].Trim('"')));
        }
        return arg;
    }

    /// <summary>Хеши записанных файлов. Сами файлы удаляются, чтобы следующий компилятор писал на пустое место.</summary>
    private static string TakeFiles(string directory)
    {
        var lines = new List<string>();
        foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (Path.GetFileName(file) != "args.rsp")
                lines.Add($"{Path.GetRelativePath(directory, file)} {Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)))[..16]}");
            File.Delete(file);
        }
        return string.Join('\n', lines);
    }

    private (int ExitCode, string Output) RunStock(Request request, string[] args, string cwd, string directory, CancellationToken cancellationToken)
    {
        var response = Path.Combine(directory, "args.rsp");
        File.WriteAllLines(response, args.Where(a => !a.Equals("/noconfig", StringComparison.OrdinalIgnoreCase)).Select(Quote));
        // Каждый стоковый csc — отдельный процесс вне бюджета памяти, поэтому на весь воркер он один.
        _stock.Wait(cancellationToken);
        try
        {
            return host.InQueue(new Turn(request.Root, request.Check, request.Path, Files: 0), Start, cancellationToken);
        }
        finally
        {
            _stock.Release();
        }

        (int, string) Start()
        {
            var start = CompilerHost.Tool(dotnet, cwd);
            foreach (var argument in new[] { "exec", Path.Combine(roslyn, "csc.dll"), "/noconfig", "@" + response })
                start.ArgumentList.Add(argument);
            var (exitCode, output, errors) = CompilerHost.Execute(start, cancellationToken);
            return (exitCode, output + errors);
        }
    }

    private static string Quote(string arg)
    {
        if (!arg.Contains(' ') || arg.Contains('"'))
            return arg;
        var colon = arg.StartsWith('/') ? arg.IndexOf(':') : -1;
        return colon > 0 && !File.Exists(arg) ? $"{arg[..(colon + 1)]}\"{arg[(colon + 1)..]}\"" : $"\"{arg}\"";
    }

    // Порядок диагностик csc не задан: тела методов связываются параллельно.
    private static string Normalize(string output) =>
        string.Join('\n', output.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).Order(StringComparer.Ordinal));

    [GeneratedRegex(@"^([^(]*\([\d,]+\): )?info [A-Za-z]+\d+: ")]
    private static partial Regex InfoLine();

    /// <summary>Диагностики компилятора и анализаторов без остального вывода.</summary>
    private static string Diagnostics(string output) =>
        Normalize(string.Join('\n', output.Split('\n').Where(line => Diagnostic().IsMatch(line))));

    [GeneratedRegex(@"\b(error|warning) [A-Za-z]\w*:")]
    private static partial Regex Diagnostic();
}
