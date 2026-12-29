namespace Sfah.Worker;

/// <summary>
/// Очередь тех, кто пишет один файл. Все target framework проекта могут писать документацию в один DocumentationFile, и компилируются они разом.
/// Без очереди короткий текст ложится поверх длинного, хвост длинного остаётся, а хранилище запоминает чужой или испорченный файл.
/// </summary>
internal sealed class OutputTurns
{
    private sealed class Line
    {
        public readonly SemaphoreSlim Gate = new(1);
        public int Users;
    }

    private readonly Dictionary<string, Line> _lines = new(StringComparer.Ordinal);

    /// <summary>Место одного запроса. Освобождается, когда его файлы записаны и сохранены, кто бы их ни писал.</summary>
    public sealed class Turn(OutputTurns turns) : IDisposable
    {
        private readonly List<(string Path, Line Line)> _taken = [];

        public void Take(IEnumerable<string> outputs, CancellationToken cancellationToken)
        {
            // Общий порядок: иначе двое ждали бы друг друга.
            foreach (var path in outputs.Select(Path.GetFullPath).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                Line line;
                lock (turns._lines)
                {
                    if (!turns._lines.TryGetValue(path, out line!))
                        turns._lines[path] = line = new();
                    line.Users++;
                }
                try
                {
                    line.Gate.Wait(cancellationToken);
                }
                catch
                {
                    turns.Leave(path, line);
                    throw;
                }
                _taken.Add((path, line));
            }
        }

        public void Dispose()
        {
            foreach (var (path, line) in _taken)
            {
                line.Gate.Release();
                turns.Leave(path, line);
            }
            _taken.Clear();
        }
    }

    public Turn Begin() => new(this);

    private void Leave(string path, Line line)
    {
        lock (_lines)
            if (--line.Users == 0)
                _lines.Remove(path);
    }
}
