// Опрос процесса и снимки его кучи.
using System.Diagnostics;
using System.Globalization;
using System.Text;

internal static class Clock
{
    public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
}

internal static class Proc
{
    /// <summary>RssAnon, RssFile и RssShmem в байтах. null, если процесса нет.</summary>
    public static long[]? Memory(int pid)
    {
        string text;
        try { text = File.ReadAllText($"/proc/{pid}/status"); }
        catch (IOException) { return null; }
        var at = text.IndexOf("RssAnon:", StringComparison.Ordinal);
        return at < 0 ? null : [.. text[at..].Split('\n', 4).Take(3).Select(line => long.Parse(line.Split(':')[1].Trim().Split(' ')[0], CultureInfo.InvariantCulture) * 1024)];
    }

    public static double CpuSeconds(int pid)
    {
        var text = File.ReadAllText($"/proc/{pid}/stat");
        var fields = text[(text.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Тик ядра в /proc всегда сотая доля секунды.
        return (long.Parse(fields[11], CultureInfo.InvariantCulture) + long.Parse(fields[12], CultureInfo.InvariantCulture)) / 100.0;
    }

    /// <summary>Как <see cref="CpuSeconds"/>, но null, если процесс уже вышел.</summary>
    public static double? CpuSecondsOrNull(int pid)
    {
        try { return CpuSeconds(pid); }
        catch (IOException) { return null; }
    }

    /// <summary>Время, которое отнял гипервизор, и всё прошедшее, в тиках по всем ядрам.</summary>
    public static (long Stolen, long Total) MachineTime()
    {
        long[] fields = [.. File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries)[1..9].Select(f => long.Parse(f, CultureInfo.InvariantCulture))];
        return (fields[7], fields.Sum());
    }

    public static string[] Command(int pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/cmdline").Split('\0'); }
        catch (IOException) { return []; }
    }

    public static IEnumerable<int> All() => Directory.EnumerateDirectories("/proc").Select(Path.GetFileName).Where(name => char.IsAsciiDigit(name![0])).Select(name => int.Parse(name!, CultureInfo.InvariantCulture));

    public static int? Find(params string[] parts) => All().Select(pid => (int?)pid).FirstOrDefault(pid =>
        Command(pid!.Value) is { Length: > 0 } command && (command[0].Contains("dotnet") || command[0].Contains("VBCSCompiler")) && parts.All(part => command.Any(a => a.Contains(part))));
}

/// <summary>Каждые 10 мс читает память процесса и счётчики меток. Процесс может появиться уже во время работы.</summary>
internal sealed class Watcher
{
    private const double Interval = 0.01;

    // Предел cgroup поменял бы настройки сборщика мусора, поэтому за памятью следит сам замер.
    private const long Cap = 13_000L << 20;

    private readonly Func<int?> _find;
    private readonly Marks _marks;
    private readonly Dictionary<string, string> _first;
    private readonly Dictionary<string, long> _base;
    private readonly (long Stolen, long Total) _machine;
    private readonly double _cpu;
    private readonly Thread _thread;
    private StreamReader? _map;
    private string _tail = "";
    private Exception? _failure;
    private volatile int _pid;
    private volatile bool _finished;

    public Scenario Result { get; }
    public bool Finished => _finished;
    public int? Pid => _pid == 0 ? null : _pid;

    /// <param name="first">Методы, у которых ловится первый вызов: JIT тогда пишет о них в perf map.</param>
    public Watcher(Func<int?> find, Marks marks, Dictionary<string, string>? first)
    {
        (_find, _marks) = (find, marks);
        _pid = find() ?? 0;
        _first = (first ?? []).ToDictionary(pair => pair.Value.Insert(pair.Value.LastIndexOf('.'), ":").Replace(":.", "::", StringComparison.Ordinal) + "(", pair => pair.Key);
        if (_pid != 0 && _first.Count > 0)
        {
            OpenMap();
            _map?.ReadToEnd();
        }
        _base = marks.Read();
        _machine = Proc.MachineTime();
        _cpu = _pid != 0 ? Proc.CpuSeconds(_pid) : 0;
        Result = new Scenario { Rows = [], Hits = [], Started = Clock.Now };
        _thread = new Thread(Watch) { IsBackground = true, Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void OpenMap()
    {
        var path = $"/tmp/perf-{_pid}.map";
        if (File.Exists(path))
            _map = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
    }

    private void ReadMap(double at)
    {
        if (_map is null)
        {
            OpenMap();
            return;
        }
        var text = _map.ReadToEnd();
        if (text.Length == 0)
            return;
        text = _tail + text;
        _tail = text[(text.LastIndexOf('\n') + 1)..];
        foreach (var (method, phase) in _first)
        {
            if (!Result.Hits.ContainsKey(phase) && text.Contains(method, StringComparison.Ordinal))
                Result.Hits[phase] = at;
        }
    }

    private void Watch()
    {
        try
        {
            while (!_finished)
            {
                var at = Clock.Now;
                if (_pid == 0)
                    _pid = _find() ?? 0;
                if (_pid != 0 && _first.Count > 0)
                    ReadMap(at);
                var memory = _pid != 0 ? Proc.Memory(_pid) : null;
                Result.Rows.Add(memory is null ? [at, 0, 0, 0] : [at, memory[0], memory[1], memory[2]]);
                if (memory?.Sum() > Cap)
                {
                    Linux.Signal(_pid, Linux.Kill);
                    throw new Refusal("компилятор превысил предел памяти замера");
                }
                foreach (var (phase, count) in _marks.Read())
                {
                    if (count > _base.GetValueOrDefault(phase) && (_marks.Latest || !Result.Hits.ContainsKey(phase)))
                    {
                        Result.Hits[phase] = at;
                        _base[phase] = count;
                        _marks.Release(phase);
                    }
                }
                if (Interval - (Clock.Now - at) is > 0 and var left)
                    _ = Linux.usleep((uint)(left * 1e6));
            }
        }
        catch (Exception e)
        {
            _failure = e;
        }
    }

    public void Stop()
    {
        Result.Ended = Clock.Now;
        _finished = true;
        _thread.Join();
        _map?.Dispose();
        if (_failure is not null)
            throw new Refusal($"опрос прерван: {_failure.Message}");
        Result.Cpu = Proc.CpuSeconds(_pid) - _cpu;
        var (stolen, total) = Proc.MachineTime();
        Result.Steal = 100.0 * (stolen - _machine.Stolen) / Math.Max(total - _machine.Total, 1);
        Result.Rows.RemoveAll(row => row[0] > Result.Ended);
    }
}

/// <summary>
/// Останавливает процесс в заданные моменты работы и снимает дамп. Остановки во время работы не входят.
/// Дампы разбираются пачками, пока процесс стоит: разбор не отнимает у него ядра, а на диске лежит не больше одной пачки.
/// </summary>
internal sealed class Dumper
{
    private readonly Watcher _watcher;
    private readonly string _folder;
    private readonly int _batch;
    private readonly List<Shot> _unread = [];
    private readonly Thread _thread;
    private Exception? _failure;

    public Dumper(Watcher watcher, IEnumerable<double> moments, string folder, int batch)
    {
        (_watcher, _folder, _batch) = (watcher, folder, batch);
        _thread = new Thread(() =>
        {
            try { Run([.. moments.Order()]); }
            catch (Exception e) { _failure = e; }
        }) { IsBackground = true };
        _thread.Start();
    }

    private Scenario Result => _watcher.Result;

    private void Run(double[] moments)
    {
        foreach (var moment in moments)
        {
            while (moment - Result.Active(Clock.Now) is > 0 and var left && !_watcher.Finished)
                _ = Linux.usleep((uint)(Math.Min(left, 0.05) * 1e6));
            if (_watcher.Finished)
                return;
            if (_watcher.Pid is { } pid)
                Take(pid);
        }
    }

    private void Take(int pid)
    {
        Directory.CreateDirectory(_folder);
        // Дамп посреди сборки мусора не читается. Процесс проходит ещё немного, и дамп снимается заново.
        for (var attempt = 0; attempt < 20 && !_watcher.Finished; attempt++)
        {
            var start = Clock.Now;
            var shot = Snapshot.Take(pid, Path.Combine(_folder, $"{Result.Shots.Count:00}"), shot =>
            {
                (shot.At, shot.Attempt) = (start, attempt);
                Result.Shots.Add(shot);
                _unread.Add(shot);
                if (_unread.Count == _batch)
                    Analyze();
            });
            Result.Pauses.Add([start, Clock.Now]);
            if (shot is not null)
                return;
            _ = Linux.usleep(30_000);
        }
        if (!_watcher.Finished)
            Console.Error.WriteLine("  снимок не удался за 20 попыток");
    }

    private void Analyze()
    {
        Parallel.ForEach(_unread, new ParallelOptions { MaxDegreeOfParallelism = _batch }, Snapshot.Analyze);
        _unread.Clear();
    }

    public void Join()
    {
        _thread.Join();
        if (_failure is not null)
            throw new Refusal($"снимки прерваны: {_failure}");
        Analyze();
    }
}

internal static class Snapshot
{
    /// <summary>Дамп с кучей и карта памяти на тот же миг. null, если дамп не читается.</summary>
    /// <param name="hold">Что сделать со снимком, пока процесс стоит.</param>
    /// <param name="resume">false, если процесс потом продолжит тот, кто его остановил.</param>
    public static Shot? Take(int pid, string path, Action<Shot>? hold = null, bool resume = true)
    {
        var dump = path + ".dmp";
        Linux.Signal(pid, Linux.Stop);
        try
        {
            Thread.Sleep(5);
            File.WriteAllText(path + ".smaps", File.ReadAllText($"/proc/{pid}/smaps"));
            var memory = Proc.Memory(pid) ?? throw new Refusal("процесс завершился до снимка");
            Shell.Output(Path.Combine(Toolchain.Runtime, "createdump"), ["--withheap", "-f", dump, $"{pid}"]);
            if (Shell.Capture("dotnet", [Toolchain.Tool, "areas", "--probe", dump]).Code == 0)
            {
                var shot = new Shot { Dump = dump, Memory = memory };
                hold?.Invoke(shot);
                return shot;
            }
            File.Delete(dump);
            return null;
        }
        finally
        {
            if (resume)
                Linux.Signal(pid, Linux.Continue);
        }
    }

    /// <summary>Разбирает дамп и удаляет его.</summary>
    public static void Analyze(Shot shot)
    {
        var (code, output, errors) = Shell.Capture("dotnet", [Toolchain.Tool, "areas", shot.Dump, "--types", Path.ChangeExtension(shot.Dump, ".types.tsv")]);
        if (code != 0)
            throw new Refusal($"снимок {shot.Dump} не разобран, код {code}: {Shell.Tail(errors)}");
        shot.Values = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t')).ToDictionary(f => f[0], f => long.Parse(f[1], CultureInfo.InvariantCulture));
        var (heap, anonymous) = Anonymous(Path.ChangeExtension(shot.Dump, ".smaps"), (ulong)shot.Values["heap.address"]);
        (shot.Heap, shot.Outside) = (heap, anonymous - heap);
        File.Delete(shot.Dump);
    }

    /// <summary>Сколько анонимной памяти занято в диапазоне, который зарезервировал сборщик мусора, и сколько всего.</summary>
    private static (long Heap, long Total) Anonymous(string smaps, ulong address)
    {
        var regions = new List<(ulong Start, ulong End, bool Named, long Bytes)>();
        foreach (var line in File.ReadLines(smaps))
        {
            var fields = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length > 1 && !fields[0].EndsWith(':') && fields[0].Split('-') is [var start, var end])
                regions.Add((ulong.Parse(start, NumberStyles.HexNumber), ulong.Parse(end, NumberStyles.HexNumber), fields.Length == 6, 0));
            else if (line.StartsWith("Anonymous:", StringComparison.Ordinal))
                regions[^1] = regions[^1] with { Bytes = long.Parse(fields[1], CultureInfo.InvariantCulture) * 1024 };
        }
        var first = regions.FindIndex(r => r.Start <= address && address < r.End);
        var last = first;
        while (first > 0 && regions[first - 1].End == regions[first].Start && !regions[first - 1].Named)
            first--;
        while (last + 1 < regions.Count && regions[last + 1].Start == regions[last].End && !regions[last + 1].Named)
            last++;
        return (regions[first..(last + 1)].Sum(r => r.Bytes), regions.Sum(r => r.Bytes));
    }
}
