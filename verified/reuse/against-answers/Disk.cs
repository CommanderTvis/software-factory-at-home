// Настоящие файлы и то, что о них помнит сверка: содержимое, сколько раз файл менялся и каким он был за время вопроса.
using Sfah.Worker.Engine;

namespace Against;

internal sealed class Disk
{
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ulong> _versions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _changed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<byte[]?>> _seen = new(StringComparer.Ordinal);
    private long _writes;

    public byte[]? Read(string path) => _files.GetValueOrDefault(path);

    /// <summary>Модельное время файла: другое после каждого изменения, а у исчезнувшего оно тоже есть.</summary>
    public ulong VersionOf(string path) => _versions.GetValueOrDefault(path);

    public bool Has(string path) => _files.ContainsKey(path);

    /// <summary>Начало вопроса: с этого мига помнится всё, чем файлы были.</summary>
    public void Begin() => _seen.Clear();

    /// <summary>
    /// Все диски, которые мог застать тот, кто во время вопроса читал файлы по одному: каждый файл такой, каким он был в какой-то миг.
    /// </summary>
    public IEnumerable<Func<string, byte[]?>> Seen()
    {
        var paths = _seen.Keys.ToArray();
        var at = new int[paths.Length];
        while (true)
        {
            var one = paths.Select((path, index) => (path, content: _seen[path][at[index]])).ToDictionary(pair => pair.path, pair => pair.content, StringComparer.Ordinal);
            yield return path => one.TryGetValue(path, out var content) ? content : Read(path);
            var next = 0;
            while (next < paths.Length && ++at[next] == _seen[paths[next]].Count)
                at[next++] = 0;
            if (next == paths.Length)
                yield break;
        }
    }

    public void Write(string path, byte[] content, bool keepsTime, bool replaces)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Целые секунды: до них время возвращается точно.
        var time = keepsTime && Has(path) ? File.GetLastWriteTimeUtc(path) : DateTime.UnixEpoch.AddSeconds(1_700_000_000 + _writes++);
        if (replaces)
        {
            // Так пишут редакторы: новый файл встаёт на место прежнего.
            File.WriteAllBytes(path + "~", content);
            File.Move(path + "~", path, overwrite: true);
        }
        else
        {
            File.WriteAllBytes(path, content);
        }
        File.SetLastWriteTimeUtc(path, time);
        Note(path, content);
    }

    public void Move(string from, string to)
    {
        var content = _files[from];
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to, overwrite: true);
        Note(from, null);
        Note(to, content);
    }

    public void Delete(string path)
    {
        File.Delete(path);
        var folder = Path.GetDirectoryName(path)!;
        if (Path.GetFileName(folder) == "late")
            Directory.Delete(folder);
        Note(path, null);
    }

    private void Note(string path, byte[]? content)
    {
        if (!_seen.TryGetValue(path, out var seen))
            _seen[path] = seen = [Read(path)];
        if (!seen.Any(known => Same(known, content)))
            seen.Add(content);
        _versions[path] = VersionOf(path) + 1;
        if (content is null)
            _files.Remove(path);
        else
            _files[path] = content;
        Tick(path);
        // Появление и пропажу файла видно и по его папке.
        var folder = Path.GetDirectoryName(path)!;
        Tick(folder);
        if (Path.GetFileName(folder) == "late")
            Tick(Path.GetDirectoryName(folder)!);
    }

    /// <summary>
    /// Часы файловой системы идут шагами, и второе изменение в том же шаге не видно никому. Доказательство обещает верный ответ, только если
    /// каждое изменение видно (<c>stamps_tell</c>), поэтому сверка ждёт следующего шага.
    /// </summary>
    private void Tick(string path)
    {
        while (FileState.Of(path) is { } state)
        {
            if (!_changed.TryGetValue(path, out var last) || state.Changed != last)
            {
                _changed[path] = state.Changed;
                return;
            }
            Thread.Sleep(1);
            if (state.IsDirectory)
                Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            else
                File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path));
        }
    }

    public static bool Same(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);
}
