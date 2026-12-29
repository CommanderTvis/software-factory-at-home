// То, вокруг чего собран QuickEdit.cs, но без Roslyn и MSBuild.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Sfah.Engine;

namespace Sfah.Worker
{
    internal sealed record Request
    {
        public string Op { get; init; } = "";
        public string[] Args { get; init; } = [];
        public string Cwd { get; init; } = "";
        public string Root { get; init; } = "";
        public string? TempDir { get; init; }
        public string? LibDir { get; init; }
        public bool IsReadyOnly { get; init; }
    }

    internal sealed record Response
    {
        public int ExitCode { get; init; }
        public string Output { get; init; } = "";
        public string? Error { get; init; }
        public bool Unexplained { get; init; }
        public bool IsPostponed { get; init; }
    }

    /// <summary>Ненастоящий компилятор: пишет то, что посчитает <see cref="Case.Compile"/>, и помнит, что его просили скомпилировать.</summary>
    internal sealed class CompilerHost(Case one)
    {
        public ConcurrentBag<int> Asked { get; } = [];

        public T OnCompilerThread<T>(Func<T> work) => work();

        public Response Compile(Request request, CancellationToken cancellationToken)
        {
            var project = int.Parse(request.Args[0]);
            // Просьба «только если готово»: перенести от соседа здесь иногда не получается, и компиляция ждёт своей очереди.
            if (request.IsReadyOnly && project % 2 == 1)
                return new Response { IsPostponed = true };
            Asked.Add(project);
            foreach (var (path, content) in one.Compile(project, one.OnDisk, out _))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(one.At(path))!);
                File.WriteAllText(one.At(path), content);
            }
            return new Response();
        }

        public Response CompileOutside(Request request, CancellationToken cancellationToken) => Compile(request, cancellationToken);

        /// <summary>Как у настоящего: файлы, которые назвали сами исходники.</summary>
        public string[] IncludedFiles(string[] args, string cwd)
        {
            one.Compile(int.Parse(args[0]), one.OnDisk, out var included);
            return [.. included.Select(one.At)];
        }
    }
}

namespace Sfah.Worker.Engine
{
    internal sealed record KeptFile(string Path, string Hash, int Mode, long Written, string Source);

    internal static class AssemblySignature
    {
        public static string Of(string path, string root, string commit) => "";
        public static Guid Mvid(string path) => new(SHA256.HashData(File.ReadAllBytes(path)).AsSpan(0, 16));

        /// <summary>Открытые члены без папки: первая строка ссылочной сборки может её называть, см. <see cref="Case.IsPlaced"/>.</summary>
        public static string Surface(string path, string commit) => string.Join('\n', File.ReadLines(path).Where(line => !line.StartsWith("place ", StringComparison.Ordinal)));
        public static bool DependsOnPlace(string path, string commit) => File.ReadLines(path).Any(line => line.StartsWith("place ", StringComparison.Ordinal));
    }

    internal sealed class Steps
    {
#pragma warning disable CA1822
        public string? Run(HostStep step, Func<string, string> place, CancellationToken cancellationToken) => throw new NotSupportedException();
#pragma warning restore CA1822
    }

    /// <summary>От настоящего здесь нужен один вопрос.</summary>
    internal static class BuildEngine
    {
        public static bool IsRestore(string path) => false;
    }
}
