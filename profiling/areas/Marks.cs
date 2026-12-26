// Метки фаз снаружи процесса: счётчики входов в методы. Процесс о них не знает.
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

internal static partial class Linux
{
    [LibraryImport("libc", SetLastError = true)]
    private static partial nint syscall(nint number, nint a, nint b, nint c, nint d, nint e);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint read(int fd, out long value, nint count);

    [LibraryImport("libc")]
    private static partial int close(int fd);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int kill(int pid, int signal);

    [LibraryImport("libc")]
    public static partial int usleep(uint microseconds);

    [LibraryImport("libc")]
    public static partial uint geteuid();

    public const int Kill = 9, Continue = 18, Stop = 19;

    public static bool Signal(int pid, int signal) => kill(pid, signal) == 0;

    public static void Close(int fd) => _ = close(fd);

    public static long Read(int fd) => read(fd, out var value, 8) == 8 ? value : throw new InvalidOperationException($"счётчик perf не читается: {Marshal.GetLastPInvokeErrorMessage()}");

    /// <summary>Счётчик срабатываний на одном ядре для всех процессов.</summary>
    public static unsafe int PerfEvent(int kind, ulong address, ulong length, int cpu, bool breakpoint)
    {
        Span<byte> attributes = stackalloc byte[120];
        attributes.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(attributes, kind);
        BinaryPrimitives.WriteInt32LittleEndian(attributes[4..], attributes.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(attributes[16..], 1);
        // Точка останова считает только входы из обычного кода, не из ядра.
        BinaryPrimitives.WriteUInt64LittleEndian(attributes[40..], breakpoint ? 1ul << 5 | 1ul << 6 : 0);
        BinaryPrimitives.WriteInt32LittleEndian(attributes[52..], breakpoint ? 4 : 0);
        BinaryPrimitives.WriteUInt64LittleEndian(attributes[56..], address);
        BinaryPrimitives.WriteUInt64LittleEndian(attributes[64..], length);
        fixed (byte* pointer = attributes)
        {
            var fd = (int)syscall(RuntimeInformation.OSArchitecture == Architecture.Arm64 ? 241 : 298, (nint)pointer, -1, cpu, -1, 8);
            return fd >= 0 ? fd : throw new Refusal($"perf_event_open: {Marshal.GetLastPInvokeErrorMessage()}");
        }
    }
}

internal sealed class Marks
{
    private const string Core = "Microsoft.CodeAnalysis.", CSharp = "Microsoft.CodeAnalysis.CSharp.";

    /// <summary>С какого метода начинается фаза. Стоковые сборки отображены из файла, метку на них ставит uprobe.</summary>
    public static readonly Dictionary<string, string> Stock = new()
    {
        ["parse"] = CSharp + "CSharpCompiler.CreateCompilation",
        ["refs"] = Core + "CommonCompiler.ResolveMetadataReferences",
        ["generators"] = Core + "GeneratorDriver.RunGeneratorsAndUpdateCompilation",
        ["declare"] = CSharp + "CSharpCompilation.GetSourceDeclarationDiagnostics",
        ["bodies"] = CSharp + "MethodCompiler.CompileMethodBodies",
        ["analyze"] = CSharp + "DocumentationCommentCompiler.WriteDocumentationCommentXml",
        ["emit"] = Core + "Compilation.SerializeToPeStream",
    };

    // Код воркера создаёт JIT. Первый вызов метода виден по записи о нём в perf map, повторный — по аппаратной точке останова.
    public static readonly Dictionary<string, string> Root = new(Stock) { ["parse"] = "Sfah.Worker.RoslynCompiler.CreateCompilation" };
    public static readonly Dictionary<string, string> Worktree = new()
    {
        ["parse"] = "Sfah.Worker.WorktreeFiles.ToRoot", ["declare"] = "Sfah.Reuse.Overlaid.Run", ["bodies"] = "Sfah.Reuse.Overlaid.Bind",
    };
    public static readonly Dictionary<string, string> WorktreeAgain = new()
    {
        ["refs"] = Stock["refs"], ["generators"] = Stock["generators"], ["analyze"] = "Sfah.Reuse.ProjectCheck.Report", ["emit"] = Stock["emit"],
    };

    private static readonly string s_offsets = Path.Combine(Study.Work, $"offsets-{Toolchain.Sdk}.json");

    private readonly Dictionary<string, List<int>> _counters = [];
    private readonly Queue<(string Phase, ulong Address)> _pending = [];
    private readonly List<string> _armed = [];

    /// <summary>
    /// Брать последнее срабатывание, а не первое. Перед проектом sfah проверяет в worktree его анализаторы из того же решения,
    /// и метки сначала срабатывают на них.
    /// </summary>
    public bool Latest { get; init; }

    public static bool HasOffsets => File.Exists(s_offsets);

    /// <summary>Метки на стоковых сборках. Смещения в файлах одни и те же в любом процессе и находятся один раз.</summary>
    /// <param name="used">Процесс, который уже компилировал. Частые методы JIT в нём успел собрать заново, вне файла: на них ставятся точки останова.</param>
    public static Marks OnFiles(int? used = null)
    {
        var marks = new Marks();
        var kind = int.Parse(File.ReadAllText("/sys/bus/event_source/devices/uprobe/type"), CultureInfo.InvariantCulture);
        foreach (var mark in JsonSerializer.Deserialize<Offset[]>(File.ReadAllText(s_offsets))!)
        {
            // Ядро читает путь только во время вызова.
            var text = Marshal.StringToCoTaskMemUTF8(mark.File);
            marks.Add(mark.Phase, cpu => Linux.PerfEvent(kind, (ulong)text, mark.At, cpu, breakpoint: false));
            Marshal.FreeCoTaskMem(text);
        }
        if (used is { } pid)
        {
            var files = FileCode(pid);
            foreach (var found in Addresses(pid, Stock).Where(found => !files.Any(map => map.Start <= found.Address && found.Address < map.End)).OrderBy(found => Array.IndexOf(Study.Phases, found.Phase)))
                marks._pending.Enqueue(found);
            marks.Arm();
        }
        return marks;
    }

    /// <summary>Метки на уже скомпилированных JIT методах живого процесса.</summary>
    public static Marks OnCode(int pid, Dictionary<string, string> methods, bool latest)
    {
        var marks = new Marks { Latest = latest };
        foreach (var found in Addresses(pid, methods).OrderBy(found => Array.IndexOf(Study.Phases, found.Phase)))
            marks._pending.Enqueue(found);
        marks.Arm();
        return marks;
    }

    /// <summary>Метод виден по адресу, только если его уже вызывали, поэтому сервер сначала компилирует настоящий проект.</summary>
    public static void FindOffsets(int pid)
    {
        var maps = FileCode(pid);
        Offset[] found = [.. from mark in Addresses(pid, Stock) from map in maps where map.Start <= mark.Address && mark.Address < map.End
                             select new Offset(mark.Phase, map.File, mark.Address - map.Start + map.Offset)];
        if (Stock.Keys.Except(found.Select(f => f.Phase)).ToArray() is { Length: > 0 } missing)
            throw new Refusal($"нет кода из файла для фаз: {string.Join(", ", missing)}");
        File.WriteAllText(s_offsets, JsonSerializer.Serialize(found));
    }

    private static (ulong Start, ulong End, ulong Offset, string File)[] FileCode(int pid)
    {
        return [.. File.ReadLines($"/proc/{pid}/maps").Select(line => line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(f => f.Length == 6 && f[1].Contains('x') && f[5].Contains("Microsoft.CodeAnalysis"))
            .Select(f => (Hex(f[0].Split('-')[0]), Hex(f[0].Split('-')[1]), Hex(f[2]), f[5]))];

        static ulong Hex(string text) => ulong.Parse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }

    /// <summary>У одного имени адресов бывает несколько: перегрузки.</summary>
    private static List<(string Phase, ulong Address)> Addresses(int pid, Dictionary<string, string> methods)
    {
        var phases = methods.ToDictionary(pair => pair.Value, pair => pair.Key);
        return [.. Shell.Output("dotnet", [Toolchain.Tool, "methods", $"{pid}", .. methods.Values]).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t')).Select(f => (phases[f[0]], ulong.Parse(f[1], CultureInfo.InvariantCulture)))];
    }

    private void Add(string phase, Func<int, int> open)
    {
        if (!_counters.TryGetValue(phase, out var counters))
            _counters[phase] = counters = [];
        counters.AddRange(Enumerable.Range(0, Environment.ProcessorCount).Select(open));
    }

    // Точек останова у процессора четыре. Сработавшая метка больше не нужна и отдаёт место следующей по порядку фаз.
    private void Arm()
    {
        while (_pending.Count > 0 && _armed.Count < 4)
        {
            var (phase, address) = _pending.Dequeue();
            _armed.Add(phase);
            Add(phase, cpu => Linux.PerfEvent(5, address, 8, cpu, breakpoint: true));
        }
    }

    public void Release(string phase)
    {
        if (_pending.Count == 0 || _armed.RemoveAll(armed => armed == phase) == 0 || !_counters.Remove(phase, out var counters))
            return;
        counters.ForEach(Linux.Close);
        Arm();
    }

    public Dictionary<string, long> Read() => _counters.ToDictionary(pair => pair.Key, pair => pair.Value.Sum(Linux.Read));

    public void Close()
    {
        foreach (var fd in _counters.Values.SelectMany(c => c))
            Linux.Close(fd);
        _counters.Clear();
    }

    private sealed record Offset(string Phase, string File, ulong At);
}
