// Доказанная модель из verified/reuse, вызванная как библиотека.
using System.Runtime.InteropServices;

internal static unsafe partial class Model
{
    private const string Library = "verified_reuse";

    [LibraryImport(Library)]
    private static partial nint sfah_rebuild_start(uint files, uint* words, nuint count, int* refusal);

    [LibraryImport(Library)]
    private static partial int sfah_rebuild_ask(nint session, nuint step);

    [LibraryImport(Library)]
    private static partial int sfah_rebuild_keep(nint session, nuint step);

    [LibraryImport(Library)]
    private static partial int sfah_rebuild_repeated(nint session, nuint step, uint* changed, nuint changedCount, uint* reads, nuint readsCount);

    [LibraryImport(Library)]
    private static partial void sfah_rebuild_free(nint session);

    /// <summary>Повторяет в памяти то, что велит модель. null: она отказалась.</summary>
    /// <param name="files">Диск сразу после правки; становится диском после сборки.</param>
    /// <param name="reads">Чтения из записи; становятся новыми.</param>
    public static HashSet<int>? Rebuild(Case one, Dictionary<string, string> files, string[][] reads, string[] edited, Random random)
    {
        var numbers = new Dictionary<string, uint>();
        uint Number(string path) => numbers.TryGetValue(path, out var known) ? known : numbers[path] = (uint)numbers.Count;
        var words = new List<uint> { 0 };
        void Add(IEnumerable<string> paths)
        {
            uint[] list = [.. paths.Select(Number)];
            words.Add((uint)list.Length);
            words.AddRange(list);
        }
        for (var step = 0; step < one.Steps.Count; step++)
        {
            Add(reads[step]);
            Add(one.WrittenBy(one.Steps[step]));
        }
        // О файле, которого запись не знает, модель спрашивать нечего.
        Add(edited.Where(numbers.ContainsKey));
        nint session;
        int refusal;
        fixed (uint* start = CollectionsMarshal.AsSpan(words))
            session = sfah_rebuild_start((uint)numbers.Count, start, (nuint)words.Count, &refusal);
        if (session == 0)
            return null;
        try
        {
            var repeated = new HashSet<int>();
            var left = Enumerable.Range(0, one.Steps.Count).ToList();
            while (left.Count > 0)
            {
                // Порядок случайный: доказательство верно для любого, который ждёт готовности.
                int[] ready = [.. left.Where(step => sfah_rebuild_ask(session, (nuint)step) >= 0)];
                var step = ready[random.Next(ready.Length)];
                left.Remove(step);
                if (sfah_rebuild_ask(session, (nuint)step) == 0)
                {
                    if (sfah_rebuild_keep(session, (nuint)step) != 0)
                        throw new InvalidOperationException("модель не приняла свой же ответ");
                    continue;
                }
                repeated.Add(step);
                var (written, read) = one.Run(one.Steps[step], path => files.GetValueOrDefault(path));
                uint[] changed = [.. written.Where(pair => files.GetValueOrDefault(pair.Path) != pair.Content).Select(pair => Number(pair.Path))], now = [.. read.Select(Number)];
                foreach (var (path, content) in written)
                    files[path] = content;
                reads[step] = read;
                fixed (uint* c = changed, r = now)
                    if (sfah_rebuild_repeated(session, (nuint)step, changed.Length == 0 ? (uint*)4 : c, (nuint)changed.Length, now.Length == 0 ? (uint*)4 : r, (nuint)now.Length) != 0)
                        return null;
            }
            return repeated;
        }
        finally
        {
            sfah_rebuild_free(session);
        }
    }
}
