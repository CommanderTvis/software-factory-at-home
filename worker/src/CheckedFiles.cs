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
    private readonly ConcurrentDictionary<string, (string Text, long WriteTicks)> _texts = new(StringComparer.Ordinal);

    public FileHashes.FileContent Get(string path) => _contents.GetOrAdd(path, static (path, hashes) => hashes.Get(path), hashes);

    public (string Text, long WriteTicks) GetText(string path) => _texts.GetOrAdd(path, ReadText);

    /// <summary>Время записи берётся до чтения: файл, изменённый во время него, позже покажет другое.</summary>
    public static (string Text, long WriteTicks) ReadText(string path)
    {
        var ticks = File.GetLastWriteTimeUtc(path).Ticks;
        return (File.ReadAllText(path), ticks);
    }
}
