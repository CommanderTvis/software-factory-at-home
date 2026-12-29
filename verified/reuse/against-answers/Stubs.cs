// То, вокруг чего собран ResultCache.cs, но без Roslyn с патчами и без самого воркера.
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Sfah.Worker
{
    /// <summary>
    /// Стоит в том же пространстве имён, что и настоящий код, поэтому закрывает собой System.IO.File: перед каждым чтением диск может измениться.
    /// </summary>
    internal static class File
    {
        [ThreadStatic]
        public static Action? Before;

        private static string Pass(string path)
        {
            Before?.Invoke();
            return path;
        }

        public static bool Exists(string? path) => path is not null && System.IO.File.Exists(Pass(path));

        public static byte[] ReadAllBytes(string path) => System.IO.File.ReadAllBytes(Pass(path));

        public static string ReadAllText(string path) => System.IO.File.ReadAllText(Pass(path));

        public static FileStream OpenRead(string path) => System.IO.File.OpenRead(Pass(path));

        public static void WriteAllBytes(string path, byte[] bytes) => System.IO.File.WriteAllBytes(path, bytes);

        public static void WriteAllText(string path, string text) => System.IO.File.WriteAllText(path, text);

        public static void Copy(string from, string to, bool overwrite = false) => System.IO.File.Copy(from, to, overwrite);

        public static void Move(string from, string to, bool overwrite) => System.IO.File.Move(from, to, overwrite);

        public static void SetLastWriteTimeUtc(string path, DateTime time) => System.IO.File.SetLastWriteTimeUtc(path, time);

        public static void SetLastAccessTimeUtc(string path, DateTime time) => System.IO.File.SetLastAccessTimeUtc(path, time);
    }

    internal sealed record Request
    {
        public string Cwd { get; init; } = "";
        public string Root { get; init; } = "";
        public string OutputRoot { get; init; } = "";
        public string? LibDir { get; init; }
        public bool Check { get; init; }
        public bool WantReference { get; init; }
        public CheckedFiles? Files { get; init; }
    }

    internal sealed record Response
    {
        public int ExitCode { get; init; }
        public string Output { get; init; } = "";
        public bool FromCache { get; init; }
        public string? Reference { get; init; }
    }

    internal static class ProjectPlans
    {
        public static bool IsReference(string arg) =>
            arg.StartsWith("/reference:", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("/link:", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Как у настоящего, только слова RazorIds и переноса PDB здесь не нужны.</summary>
    internal static class MovedText
    {
        public static bool Mentions(string text, Places place) => place.IsMentionedIn(text) || Engine.CodeFragment.Values(text) is { } values && values.Any(place.IsMentionedIn);
    }

    internal static class InternalMembers
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "DataProvider")]
        private static extern ref readonly Func<Stream> ProviderOf(ResourceDescription resource);

        extension(ResourceDescription resource)
        {
            /// <summary>В Roslyn это внутреннее поле, а воркер собран с открытыми внутренними членами.</summary>
            public Func<Stream> DataProvider => ProviderOf(resource);
        }
    }

    /// <summary>В Roslyn этот класс внутренний. Все исходники сверки записаны в UTF-8.</summary>
    internal static class EncodedStringText
    {
        public static SourceText Create(Stream stream, Encoding? encoding) => SourceText.From(stream, encoding ?? Encoding.UTF8);
    }
}

namespace Sfah.Reuse
{
    /// <summary>Общие деревья в ключе не участвуют.</summary>
    internal static class RootTrees
    {
        public static SyntaxTree Take(SyntaxTree old, CSharpParseOptions options, CancellationToken cancellationToken) => throw new NotSupportedException();

        public static SyntaxTree Exact(SyntaxTree tree, CSharpParseOptions options) => throw new NotSupportedException();
    }
}

namespace Sfah.Worker
{
    /// <summary>Нужен только <see cref="CheckedDocuments"/>, а его зовёт сама проверка.</summary>
    internal sealed class WorktreeFiles
    {
#pragma warning disable CA1822
        public string ToWorktree(string path) => path;
#pragma warning restore CA1822
    }
}
