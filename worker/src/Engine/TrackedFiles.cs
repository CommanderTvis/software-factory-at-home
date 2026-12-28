using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Roslyn.Utilities;

namespace Sfah.Worker.Engine;

/// <summary>
/// Закрывает потоки, открытые Roslyn на запись, если компиляцию оборвали. В <c>CommonCompiler</c> у <c>SerializeToPeStream</c>
/// нет <c>finally</c> вокруг <c>Close</c>: при отмене на середине записи <c>.dll</c> и <c>.pdb</c> остаются открытыми с
/// <c>FileShare.None</c> до сборки мусора, и следующая сборка не может их перезаписать.
/// </summary>
internal sealed class TrackedFiles(ICommonCompilerFileSystem inner) : ICommonCompilerFileSystem, IDisposable
{
    private readonly ConcurrentBag<Stream> _written = [];

    public bool FileExists(string filePath) => inner.FileExists(filePath);

    public Stream OpenFile(string filePath, FileMode mode, FileAccess access, FileShare share) =>
        Track(inner.OpenFile(filePath, mode, access, share), access);

    public Stream OpenFileEx(
        string filePath, FileMode mode, FileAccess access, FileShare share, int bufferSize, FileOptions options, out string normalizedFilePath) =>
        Track(inner.OpenFileEx(filePath, mode, access, share, bufferSize, options, out normalizedFilePath), access);

    private Stream Track(Stream stream, FileAccess access)
    {
        if (access != FileAccess.Read)
            _written.Add(stream);
        return stream;
    }

    public void Dispose()
    {
        foreach (var stream in _written)
        {
            try
            {
                stream.Dispose();
            }
            catch (IOException)
            {
                // Поток мог сломаться при обрыве; главное — отпустить дескриптор.
            }
        }
    }
}
