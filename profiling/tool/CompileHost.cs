using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MemProfile;

/// <summary>Компилирует сохранённые проекты тем же кодом, что и csc, и снимает показания на границах фаз.</summary>
internal static class CompileHost
{
    // Стек как у главного потока csc.
    private const int StackBytes = 8 * 1024 * 1024;

    private sealed class Csc(string[] args, BuildPaths paths, IAnalyzerAssemblyLoader loader)
        : CSharpCompiler(CSharpCommandLineParser.Default, responseFile: null, args, paths, null, loader);

    public static int Run(Options options, string roslyn)
    {
        var phases = new Phases(options);
        phases.Attach();
        var temporary = Directory.CreateTempSubdirectory("memprofile-").FullName;
        var loader = AnalyzerAssemblyLoader.CreateNonLockingLoader(Path.Combine(temporary, "analyzers"));
        var failed = 0;
        // Для трассы выделений: пока сборок нет, адреса объектов в трассе и в дампе совпадают.
        if (options.Get("--no-gc") is { } megabytes && !GC.TryStartNoGCRegion(long.Parse(megabytes) << 20))
            throw new InvalidOperationException("не удалось запретить сборку мусора");
        var watch = Stopwatch.StartNew();
        Parallel.ForEach(options.Rest, new ParallelOptions { MaxDegreeOfParallelism = options.Int("--parallel", 1) }, project =>
        {
            var thread = new Thread(() =>
            {
                if (Compile(project, roslyn, temporary, loader) != 0)
                    Interlocked.Increment(ref failed);
            }, StackBytes);
            thread.Start();
            thread.Join();
        });
        phases.Finish(watch.Elapsed);
        try { Directory.Delete(temporary, recursive: true); } catch (IOException) { }
        return failed == 0 ? 0 : 1;
    }

    private static int Compile(string project, string roslyn, string temporary, IAnalyzerAssemblyLoader loader)
    {
        var cwd = File.ReadAllText(Path.Combine(project, "cwd"));
        var target = File.ReadAllText(Path.Combine(project, "out"));
        Directory.CreateDirectory(Path.Combine(target, "ref"));
        var output = new StringWriter(CultureInfo.InvariantCulture);
        var compiler = new Csc(["/noconfig", "@" + Path.GetFullPath(Path.Combine(project, "args.rsp"))], new BuildPaths(roslyn, cwd, roslyn, temporary), loader);
        var code = compiler.Run(output);
        File.WriteAllText(Path.Combine(target, "diagnostics.txt"), output.ToString());
        if (code != 0)
            Console.Error.WriteLine($"{project}: код {code}\n{output.ToString()[..Math.Min(2000, output.ToString().Length)]}");
        return code;
    }
}

/// <summary>Показания на границах фаз. Метки ставит патч trace.patch, без него известны только начало и конец.</summary>
internal sealed partial class Phases(Options options)
{
    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private readonly StringBuilder _live = new("фаза\tмс\tживое\tgen0\tgen1\tgen2\tLOH\tPOH\tзанято GC\tRssAnon\tRssFile\tRssShmem\tвыделено всего\n");
    private Type? _trace;
    private Sampler? _sampler;
    private bool _touching, _inside;
    private int _collections;

    public void Attach()
    {
        _trace = typeof(Compilation).Assembly.GetType("Microsoft.CodeAnalysis.PhaseTrace");
        if (_trace is not null)
        {
            Field("Boundary").SetValue(null, new Action<string, string>(OnBoundary));
            Field("Steps").SetValue(null, options.Has("--timeline"));
        }
        if (options.Get("--timeline") is not null)
            _sampler = new Sampler(options.Int("--interval", 20));
    }

    private FieldInfo Field(string name) => _trace!.GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;

    private void OnBoundary(string finished, string next)
    {
        _sampler?.Switch(next);
        // Сборка мусора и дамп меняют ход компиляции, поэтому футпринт меряется в других запусках.
        if (options.Has("--live"))
            Live(finished);
        if (options.Get("--dump")?.Split(',').Contains(finished) == true)
            Dump(finished);
        if (options.Get("--touch") == finished)
            Touch(finished);
        // Дамп посреди фазы: потоки компиляции не останавливаются, мусор отсеет обход от корней.
        if (options.Get("--dump-inside")?.Split('=') is [var phase, var delay] && phase == next && !_inside)
        {
            _inside = true;
            _ = Task.Delay(int.Parse(delay)).ContinueWith(_ => WriteDump(next + "-" + delay));
        }
    }

    private static void Collect()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private void Live(string phase)
    {
        Collect();
        Row(phase);
    }

    private void Row(string phase)
    {
        var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        var os = OsMemory.Read();
        var generations = string.Join('\t', info.GenerationInfo.ToArray().Select(g => g.SizeAfterBytes - g.FragmentationAfterBytes));
        _live.AppendLine(CultureInfo.InvariantCulture, $"{phase}\t{_watch.ElapsedMilliseconds}\t{info.HeapSizeBytes - info.FragmentedBytes}\t{generations}\t{info.TotalCommittedBytes}\t{os.Anonymous}\t{os.File}\t{os.Shared}\t{GC.GetTotalAllocatedBytes()}");
    }

    private void Dump(string phase)
    {
        Collect();
        WriteDump(phase);
    }

    private void WriteDump(string phase)
    {
        var folder = Directory.CreateDirectory(options.Get("--dump-dir")!).FullName;
        var path = Path.Combine(folder, string.Concat(phase.Select(c => char.IsLetterOrDigit(c) ? c : '-')) + ".dmp");
        var tool = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "createdump");
        using var process = Process.Start(new ProcessStartInfo(tool, ["--withheap", "-f", path, Environment.ProcessId.ToString()]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("createdump: " + process.StandardError.ReadToEnd());
    }

    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    private static partial int MallocTrim(nint pad);

    [LibraryImport("touch", EntryPoint = "touch_start")]
    private static partial int TouchStart(nint address);

    [LibraryImport("touch", EntryPoint = "touch_stop", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int TouchStop(string path);

    private unsafe void Touch(string phase)
    {
        Dump(phase);
        // Первый вызов загружает библиотеку и компилирует переход до того, как куча закрыта.
        NativeLibrary.SetDllImportResolver(typeof(Phases).Assembly, (name, _, _) => name == "touch" ? NativeLibrary.Load(Environment.GetEnvironmentVariable("LD_PRELOAD")!) : 0);
        _touching = true;
        _collections = GC.CollectionCount(0);
        var anchor = new object();
        var count = TouchStart(*(nint*)&anchor);
        if (count <= 0)
            throw new InvalidOperationException($"touch_start: {count}");
        GC.KeepAlive(anchor);
    }

    public void Finish(TimeSpan elapsed)
    {
        if (_touching)
        {
            var pages = TouchStop(options.Get("--touch-out")!);
            Console.WriteLine($"страниц прочитано: {pages}, сборок мусора после метки: {GC.CollectionCount(0) - _collections}");
        }
        if (options.Has("--live"))
        {
            Live("после компиляции");
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            Row("после Aggressive");
            // glibc не возвращает ОС освобождённое в аренах потоков, пока не попросить.
            if (OperatingSystem.IsLinux())
            {
                MallocTrim(0);
                Row("после malloc_trim");
            }
            File.WriteAllText(options.Get("--live")!, _live.ToString());
        }
        if (options.Get("--dump")?.Split(',').Contains("end") == true)
            Dump("end");
        if (_sampler is not null)
        {
            var path = options.Get("--timeline")!;
            _sampler.Write(path);
            if (_trace is not null)
                WriteSteps(Path.ChangeExtension(path, ".steps.tsv"));
        }
        Console.WriteLine($"время {elapsed.TotalMilliseconds:F0} мс, выделено {GC.GetTotalAllocatedBytes() >> 20} МБ, сборок {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}, пауза {GC.GetTotalPauseDuration().TotalMilliseconds:F0} мс");
    }

    private void WriteSteps(string path)
    {
        var bytes = (long[])Field("Bytes").GetValue(null)!;
        var ticks = (long[])Field("Ticks").GetValue(null)!;
        var names = Enum.GetNames(_trace!.GetNestedType("Step", BindingFlags.NonPublic)!);
        File.WriteAllLines(path, bytes.Select((b, i) => $"{names[i]}\t{b}\t{ticks[i] * 1000 / Stopwatch.Frequency}").Prepend("шаг\tвыделено байт\tмс по потокам"));
    }
}

/// <summary>Память процесса глазами ОС.</summary>
internal readonly record struct OsMemory(long Anonymous, long File, long Shared)
{
    public static OsMemory Read()
    {
        long anonymous = 0, file = 0, shared = 0;
        foreach (var line in System.IO.File.ReadLines("/proc/self/status"))
        {
            if (line.StartsWith("RssAnon:", StringComparison.Ordinal)) anonymous = Kilobytes(line);
            else if (line.StartsWith("RssFile:", StringComparison.Ordinal)) file = Kilobytes(line);
            else if (line.StartsWith("RssShmem:", StringComparison.Ordinal)) shared = Kilobytes(line);
        }
        return new OsMemory(anonymous, file, shared);

        static long Kilobytes(string line) => long.Parse(line.AsSpan(line.IndexOf(':') + 1).Trim(" \tkB")) * 1024;
    }
}

/// <summary>Опрашивает GC и ОС с заданным шагом. Размеры поколений известны на конец последней сборки мусора.</summary>
internal sealed class Sampler
{
    private readonly record struct Row(double Time, string Phase, long Allocated, long Heap, long Committed, long G0, long G1, long G2, long Loh, long Poh, long Free, int Gen0, int Gen1, int Gen2, OsMemory Os);

    private readonly List<Row> _rows = new(4096);
    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private readonly Thread _thread;
    private volatile string _phase = "options";
    private volatile bool _stop;

    public Sampler(int interval)
    {
        _thread = new Thread(() =>
        {
            while (!_stop)
            {
                Take();
                Thread.Sleep(interval);
            }
        }) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Switch(string phase)
    {
        Take();
        _phase = phase;
        Take();
    }

    private void Take()
    {
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        var generations = info.GenerationInfo;
        var row = new Row(_watch.Elapsed.TotalMilliseconds, _phase, GC.GetTotalAllocatedBytes(), GC.GetTotalMemory(false), info.TotalCommittedBytes,
            generations[0].SizeAfterBytes, generations[1].SizeAfterBytes, generations[2].SizeAfterBytes, generations[3].SizeAfterBytes, generations[4].SizeAfterBytes,
            info.FragmentedBytes, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), OsMemory.Read());
        lock (_rows)
            _rows.Add(row);
    }

    public void Write(string path)
    {
        _stop = true;
        _thread.Join();
        File.WriteAllLines(path, _rows.OrderBy(r => r.Time).Select(r => string.Join('\t', r.Time.ToString("F1", CultureInfo.InvariantCulture), r.Phase, r.Allocated, r.Heap, r.Committed,
            r.G0, r.G1, r.G2, r.Loh, r.Poh, r.Free, r.Gen0, r.Gen1, r.Gen2, r.Os.Anonymous, r.Os.File, r.Os.Shared))
            .Prepend("мс\tфаза\tвыделено\tкуча\tзанято GC\tgen0\tgen1\tgen2\tLOH\tPOH\tсвободно\tсборок0\tсборок1\tсборок2\tRssAnon\tRssFile\tRssShmem"));
    }
}
