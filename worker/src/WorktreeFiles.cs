using System.Collections.Concurrent;
using System.Text;
using Microsoft.CodeAnalysis;
using Roslyn.Utilities;

namespace Sfah.Worker;

/// <summary>
/// Файлы worktree под путями корня. Проверка по корню видит только его пути, поэтому деревья и ссылки у них общие,
/// а читаются файлы самого worktree. Собственный путь возвращается в готовый вывод.
/// </summary>
internal sealed class WorktreeFiles(string worktree, string root) : ICommonCompilerFileSystem
{
    /// <summary>Путь не удалось перевести туда и обратно: например, один worktree лежит внутри другого и ссылается на его файлы.</summary>
    public bool IsAmbiguous { get; private set; }

    public string ToRoot(string text)
    {
        var moved = Move(text, worktree, root);
        IsAmbiguous |= Move(moved, root, worktree) != text;
        return moved;
    }

    public string ToWorktree(string text) => Move(text, root, worktree);

    /// <summary>Заменяет начало путей. Совпавшая часть другого имени остаётся как есть: /w/repo не меняет /w/repo2 и /home/w/repo.</summary>
    internal static string Move(string text, string from, string to)
    {
        if (from.Length == 0 || from == to)
            return text;
        StringBuilder? result = null;
        var copied = 0;
        for (var at = text.IndexOf(from, StringComparison.Ordinal); at >= 0; at = text.IndexOf(from, at + from.Length, StringComparison.Ordinal))
        {
            var end = at + from.Length;
            if (at > 0 && IsName(text[at - 1]) || end < text.Length && IsName(text[end]))
                continue;
            (result ??= new StringBuilder(text.Length)).Append(text, copied, at - copied).Append(to);
            copied = end;
        }
        return result is null ? text : result.Append(text, copied, text.Length - copied).ToString();

        static bool IsName(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '.';
    }

    public bool FileExists(string filePath) => File.Exists(ToWorktree(filePath));

    public Stream OpenFile(string filePath, FileMode mode, FileAccess access, FileShare share) => new FileStream(ToWorktree(filePath), mode, access, share);

    public Stream OpenFileEx(
        string filePath, FileMode mode, FileAccess access, FileShare share, int bufferSize, FileOptions options, out string normalizedFilePath)
    {
        var stream = new FileStream(ToWorktree(filePath), mode, access, share, bufferSize, options);
        normalizedFilePath = Move(stream.Name, worktree, root);
        if (!ResultCache.IsConfig(filePath))
            return stream;
        // MSBuild записывает в конфигурацию анализаторов полный путь проекта.
        using (stream)
        using (var reader = new StreamReader(stream))
            return new MemoryStream(Encoding.UTF8.GetBytes(ToRoot(reader.ReadToEnd())));
    }
}

/// <summary>Ключи подписи. Корню и его worktree они нужны и тогда, когда папки, из которой их прочитали, уже нет.</summary>
internal sealed class KeyFiles(string? tempDirectory, IReadOnlyDictionary<string, byte[]> known) : StrongNameFileSystem(tempDirectory)
{
    private readonly ConcurrentDictionary<string, byte[]> _known = new(known, StringComparer.Ordinal);

    // Компилятор спрашивает о пути вроде «Core/../signing.snk», а читает уже приведённый.
    public override bool FileExists(string? fullPath) => fullPath is not null && _known.ContainsKey(Path.GetFullPath(fullPath)) || base.FileExists(fullPath);

    public override byte[] ReadAllBytes(string fullPath) => _known.GetOrAdd(fullPath, base.ReadAllBytes);
}
