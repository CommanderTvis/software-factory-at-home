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

    [StructLayout(LayoutKind.Sequential)]
    private struct Told
    {
        public uint* Changed;
        public nuint ChangedCount;
        public uint* Reads;
        public nuint ReadsCount;
    }

    [LibraryImport(Library)]
    private static partial int sfah_worktree_settle(uint files, uint* words, nuint count, delegate* unmanaged[Cdecl]<nint, nuint, Told*, void> run, nint context);

    private sealed class Tools(Case one, Dictionary<string, string> files, Func<string, uint> number) : IDisposable
    {
        private readonly List<nint> _memory = [];

        public HashSet<int> Ran { get; } = [];

        public void Run(int step, Told* told)
        {
            Ran.Add(step);
            var (written, read) = one.Run(one.Steps[step], path => files.GetValueOrDefault(path));
            uint[] changed = [.. written.Where(pair => files.GetValueOrDefault(pair.Path) != pair.Content).Select(pair => number(pair.Path))], now = [.. read.Select(number)];
            foreach (var (path, content) in written)
                files[path] = content;
            *told = new Told { Changed = Copy(changed), ChangedCount = (nuint)changed.Length, Reads = Copy(now), ReadsCount = (nuint)now.Length };
        }

        private uint* Copy(uint[] numbers)
        {
            var memory = (uint*)NativeMemory.Alloc((nuint)numbers.Length + 1, sizeof(uint));
            _memory.Add((nint)memory);
            numbers.CopyTo(new Span<uint>(memory, numbers.Length));
            return memory;
        }

        public void Dispose() => _memory.ForEach(memory => NativeMemory.Free((void*)memory));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void Run(nint context, nuint step, Told* told) => ((Tools)GCHandle.FromIntPtr(context).Target!).Run((int)step, told);

    /// <summary>Какие шаги модель велит выполнить в новом worktree. null: она отказалась.</summary>
    /// <param name="files">Диск нового worktree со взятыми результатами; становится диском после сборки.</param>
    /// <param name="again">Шаги, чьи результаты у соседа не взяты.</param>
    public static HashSet<int>? Settle(Case one, Dictionary<string, string> files, string[][] reads, string[] edited, IEnumerable<int> again)
    {
        var numbers = new Dictionary<string, uint>();
        uint Number(string path) => numbers.TryGetValue(path, out var known) ? known : numbers[path] = (uint)numbers.Count;
        var words = new List<uint> { 0 };
        void Add(uint[] list)
        {
            words.Add((uint)list.Length);
            words.AddRange(list);
        }
        for (var step = 0; step < one.Steps.Count; step++)
        {
            Add([.. reads[step].Select(Number)]);
            Add([.. one.WrittenBy(one.Steps[step]).Select(Number)]);
        }
        Add([.. edited.Where(numbers.ContainsKey).Select(Number)]);
        Add([.. again.Select(step => (uint)step)]);
        using var tools = new Tools(one, files, Number);
        var handle = GCHandle.Alloc(tools);
        try
        {
            fixed (uint* start = CollectionsMarshal.AsSpan(words))
                return sfah_worktree_settle((uint)numbers.Count, start, (nuint)words.Count, &Run, GCHandle.ToIntPtr(handle)) == 0 ? tools.Ran : null;
        }
        finally
        {
            handle.Free();
        }
    }

    [LibraryImport(Library)]
    private static partial nint sfah_replace(uint* words, nuint count, byte* result, nuint room);

    /// <summary>Замена имён прежнего места в тексте.</summary>
    public static string Replace(string text, IEnumerable<(string From, string To, bool IsPath)> names)
    {
        var words = new List<uint>();
        void Add(string part)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(part);
            words.Add((uint)bytes.Length);
            words.AddRange(bytes.Select(b => (uint)b));
        }
        Add(text);
        foreach (var (from, to, isPath) in names)
        {
            Add(from);
            Add(to);
            words.AddRange([1, isPath ? 1u : 0]);
        }
        var result = new byte[64 * (text.Length + 1)];
        fixed (uint* start = CollectionsMarshal.AsSpan(words))
        fixed (byte* target = result)
            return System.Text.Encoding.UTF8.GetString(result, 0, (int)sfah_replace(start, (nuint)words.Count, target, (nuint)result.Length));
    }
}
