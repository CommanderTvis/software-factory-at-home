using System.Collections.Concurrent;

namespace Sfah.Worker;

/// <summary>
/// Файлы, какими их застала одна проверка. Проекты решения ссылаются на одни и те же сборки, и без этого каждый
/// спрашивал бы у системы о каждой из них заново. Живёт столько же, сколько запрос. Изменился ли файл с тех пор,
/// проверяется мимо этого объекта.
/// </summary>
internal sealed class CheckedFiles(FileHashes hashes)
{
    private readonly ConcurrentDictionary<string, FileHashes.FileContent> _contents = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _texts = new(StringComparer.Ordinal);

    public FileHashes.FileContent Get(string path) => _contents.GetOrAdd(path, static (path, hashes) => hashes.Get(path), hashes);

    public string ReadText(string path) => _texts.GetOrAdd(path, File.ReadAllText);
}
