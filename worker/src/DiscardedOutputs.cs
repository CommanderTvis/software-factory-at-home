using Microsoft.CodeAnalysis;
using Roslyn.Utilities;

namespace Sfah.Worker;

/// <summary>
/// Читает настоящие файлы, а всё, что компилятор пишет, оставляет в памяти. Проход анализаторов — это компиляция csc целиком,
/// и сборка, PDB, документация и файлы генераторов из него никому не нужны: в obj остаётся то, что положила настоящая сборка.
/// </summary>
internal sealed class DiscardedOutputs : ICommonCompilerFileSystem
{
    public bool FileExists(string filePath) => File.Exists(filePath);

    public Stream OpenFile(string filePath, FileMode mode, FileAccess access, FileShare share) =>
        mode == FileMode.Open && access == FileAccess.Read ? new FileStream(filePath, mode, access, share) : new MemoryStream();

    public Stream OpenFileEx(
        string filePath, FileMode mode, FileAccess access, FileShare share, int bufferSize, FileOptions options, out string normalizedFilePath)
    {
        var stream = new FileStream(filePath, mode, access, share, bufferSize, options);
        normalizedFilePath = stream.Name;
        return stream;
    }
}
