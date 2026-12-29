using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

switch (args.FirstOrDefault() ?? "all")
{
    case "all":
        Exceptions();
        Threads();
        Interop();
        Globalization();
        Libraries();
        Collections();
        await Async();
        Collector();
        break;
    case "unhandled":
        Outer(3);
        break;
    case "null":
        Console.WriteLine(((string?)Hidden(null))!.Length);
        break;
    case "failfast":
        Environment.FailFast("конец");
        break;
    case "overflow":
        Console.WriteLine(Recurse(1));
        break;
    case "nativeabort":
        Marshal.FreeHGlobal(unchecked((nint)0x10));
        break;
    case "exit":
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.WriteLine("выход");
        return 42;
}
return 0;

static void Exceptions()
{
    try { Outer(2); }
    catch (InvalidOperationException e) { Console.WriteLine($"{e.Message} <- {e.InnerException?.Message}"); Console.WriteLine(Frames(e)); }
    int order = 0;
    try
    {
        try { throw new ArgumentException("фильтр"); }
        catch (ArgumentException) when (order++ > 0) { Console.WriteLine("не сюда"); }
        finally { order += 10; }
    }
    catch (Exception e) when (e.Message == "фильтр") { Console.WriteLine($"порядок {order}"); }
    try { Console.WriteLine(((string?)Hidden(null))!.Length); } catch (NullReferenceException) { Console.WriteLine("NullReference"); }
    try { Console.WriteLine(10 / (int)Hidden(0)!); } catch (DivideByZeroException) { Console.WriteLine("DivideByZero"); }
    try { Console.WriteLine(new int[3].AsSpan((int)Hidden(5)!).Length); } catch (ArgumentOutOfRangeException) { Console.WriteLine("Range"); }
    try { _ = (string)Hidden(1)!; } catch (InvalidCastException e) { Console.WriteLine(e.Message); }
    int caught = 0;
    Parallel.For(0, 2000, i => { try { Outer(i % 5); } catch (InvalidOperationException) { Interlocked.Increment(ref caught); } });
    Console.WriteLine($"поймано {caught}");
    Console.WriteLine(Environment.StackTrace.Contains("Exceptions"));
}

static string Frames(Exception e) => string.Join('\n', e.ToString().Split('\n').Select(line => Regex.Replace(line, " in .*/", " in ")));

[MethodImpl(MethodImplOptions.NoInlining)]
static void Outer(int depth)
{
    try { Inner(depth); }
    catch (FormatException e) { throw new InvalidOperationException($"глубина {depth}", e); }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void Inner(int depth)
{
    if (depth == 0)
        throw new FormatException("дно");
    try { Inner(depth - 1); }
    finally { GC.KeepAlive(depth); }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static object? Hidden(object? value) => value;

[MethodImpl(MethodImplOptions.NoInlining)]
static int Recurse(int depth) => depth < 0 ? 0 : Recurse(depth + 1) + depth;

static void Threads()
{
    var results = new ConcurrentDictionary<int, string>();
    Thread[] threads = [.. Enumerable.Range(0, 8).Select(i => new Thread(() =>
    {
        for (int k = 0; k <= i * 1000; k++)
        {
            Local.Number++;
            Local<int>.Items.Add(k);
            Local<string>.Items.Add("s");
        }
        Local.Text = $"поток {i}";
        Thread.Yield();
        results[i] = $"{Local.Text} {Local.Number} {Local<int>.Items.Count} {Local<string>.Items.Count}";
    }))];
    foreach (Thread thread in threads) thread.Start();
    foreach (Thread thread in threads) thread.Join();
    Console.WriteLine(string.Join("; ", results.OrderBy(pair => pair.Key).Select(pair => pair.Value)));
    Console.WriteLine($"{Local.Number} {Local.Text ?? "null"}");
}

static unsafe void Interop()
{
    Console.WriteLine($"C++: {Native.Exceptions(5)} {Native.Threads()} {Native.Misc()}");
    Console.WriteLine(Native.CallsBack(&Export.Callback, 100));
    Native.Print("из библиотеки");
    Native.Errno();
    Console.WriteLine(Marshal.GetLastPInvokeError());
    int[] numbers = [5, 3, 9, 1];
    fixed (int* p = numbers) Native.qsort(p, 4, 4, &Export.Compare);
    Console.WriteLine(string.Join(',', numbers));
    Console.WriteLine($"{Native.strlen("привет")} {Native.getpid() == Environment.ProcessId}");
    nint program = NativeLibrary.GetMainProgramHandle();
    var twice = (delegate* unmanaged<int, int>)NativeLibrary.GetExport(program, "managed_twice");
    Console.WriteLine($"{twice(21)} {NativeLibrary.TryGetExport(program, "native_misc", out _)} {NativeLibrary.TryGetExport(program, "DotNetRuntimeContractDescriptor", out _)}");
    nint math = NativeLibrary.Load("libm.so.6");
    Console.WriteLine(((delegate* unmanaged<double, double>)NativeLibrary.GetExport(math, "cbrt"))(27));
}

static void Globalization()
{
    var german = CultureInfo.GetCultureInfo("de-DE");
    Console.WriteLine($"{1234567.891.ToString("N", german)} {new DateTime(2026, 3, 4).ToString("D", german)} {german.CompareInfo.Compare("strasse", "straße")} {"ИЖ".ToLower(CultureInfo.GetCultureInfo("ru-RU"))}");
    Console.WriteLine(TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin").GetUtcOffset(new DateTime(2026, 7, 1)));
}

static void Libraries()
{
    byte[] data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("данные ", 1000)));
    foreach (Func<Stream, Stream> pack in new Func<Stream, Stream>[] { s => new GZipStream(s, CompressionLevel.Optimal, true), s => new BrotliStream(s, CompressionLevel.Optimal, true) })
    {
        var output = new MemoryStream();
        using (Stream stream = pack(output)) stream.Write(data);
        output.Position = 0;
        var back = new MemoryStream();
        if (output.GetBuffer()[0] == 0x1f) new GZipStream(output, CompressionMode.Decompress).CopyTo(back);
        else new BrotliStream(output, CompressionMode.Decompress).CopyTo(back);
        Console.WriteLine($"{output.Length < 200} {back.ToArray().AsSpan().SequenceEqual(data)}");
    }
    Console.WriteLine(Convert.ToHexString(SHA256.HashData(data)));
    using var rsa = RSA.Create(2048);
    Console.WriteLine(rsa.VerifyData(data, rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
}

static void Collections()
{
    IShape[] shapes = [new Circle(2), new Square(3), new Box<int>(4), new Box<string>("пять")];
    Console.WriteLine(string.Join(' ', shapes.Select(shape => shape.Describe())));
    Console.WriteLine(shapes.Sum(shape => shape.Pick(shape.Describe()).Length));
    Console.WriteLine(string.Join(',', typeof(Circle).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name)));
    Console.WriteLine(Regex.Replace("a1b22c333", @"\d+", m => $"<{m.Length}>"));
    Console.WriteLine(Enumerable.Range(0, 1000).GroupBy(i => i % 7).OrderByDescending(g => g.Sum()).Select(g => g.Key).Aggregate("", (a, b) => a + b));
    Console.WriteLine($"{Statics.Table.Length} {Statics.Name} {Statics.Moment.Year}");
}

static async Task Async()
{
    var channel = System.Threading.Channels.Channel.CreateBounded<int>(3);
    Task producer = Task.Run(async () => { for (int i = 0; i < 100; i++) await channel.Writer.WriteAsync(i); channel.Writer.Complete(); });
    int sum = 0;
    await foreach (int item in channel.Reader.ReadAllAsync()) { sum += item; if (item % 30 == 0) await Task.Delay(1); }
    await producer;
    try { await Fail(); } catch (TimeoutException e) { Console.WriteLine($"{sum} {e.Message}"); }

    static async Task Fail() { await Task.Yield(); throw new TimeoutException("поздно"); }
}

static void Collector()
{
    var keep = new List<object>();
    Parallel.For(0, 8, _ =>
    {
        var random = new Random(1);
        var mine = new List<byte[]>();
        for (int i = 0; i < 20000; i++)
        {
            mine.Add(new byte[random.Next(10, 2000)]);
            if (mine.Count > 500) mine.RemoveRange(0, 250);
        }
        lock (keep) keep.Add(mine);
    });
    var weak = Make();
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    Console.WriteLine($"{keep.Count} {weak.IsAlive} {Finalizable.Count} {System.Runtime.GCSettings.IsServerGC}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference Make() => new(new Finalizable());
}

internal static class Local
{
    [ThreadStatic] public static int Number;
    [ThreadStatic] public static string? Text;
}

internal static class Local<T>
{
    [ThreadStatic] private static List<T>? t_items;
    public static List<T> Items => t_items ??= [];
}

internal sealed class Finalizable
{
    public static int Count;
    ~Finalizable() => Interlocked.Increment(ref Count);
}

internal static class Statics
{
    public static readonly int[] Table = Enumerable.Range(0, 77).ToArray();
    public static readonly string Name = string.Concat("ста", "тика");
    public static readonly DateTime Moment = new(2026, 1, 1);
}

internal interface IShape
{
    string Describe();
    T Pick<T>(T value) => value;
}

internal sealed record Circle(int Radius) : IShape { public string Describe() => $"круг{Radius}"; }
internal readonly record struct Square(int Side) : IShape { public string Describe() => $"квадрат{Side}"; }
internal sealed class Box<T>(T value) : IShape { public string Describe() => $"{typeof(T).Name}:{value}"; }

internal static unsafe class Export
{
    [UnmanagedCallersOnly(EntryPoint = "managed_twice")]
    public static int Twice(int value)
    {
        try { if (value == 4) throw new InvalidDataException(); return value * 2; }
        catch (InvalidDataException) { return value * 2; }
    }

    [UnmanagedCallersOnly]
    public static int Callback(int value)
    {
        try { if (value % 10 == 0) throw new ArithmeticException(); return value; }
        catch (ArithmeticException) { GC.Collect(0); return 1000; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int Compare(void* x, void* y) => *(int*)x - *(int*)y;
}

internal static unsafe partial class Native
{
    [LibraryImport("native", EntryPoint = "native_exceptions")] public static partial int Exceptions(int depth);
    [LibraryImport("native", EntryPoint = "native_threads")] public static partial int Threads();
    [LibraryImport("native", EntryPoint = "native_misc")] public static partial int Misc();
    [LibraryImport("native", EntryPoint = "native_calls_back")] public static partial int CallsBack(delegate* unmanaged<int, int> callback, int times);
    [LibraryImport("native", EntryPoint = "native_print", StringMarshalling = StringMarshalling.Utf8)] public static partial void Print(string what);
    [LibraryImport("native", EntryPoint = "native_errno", SetLastError = true)] public static partial int Errno();
    [LibraryImport("libc")] public static partial void qsort(void* start, nint count, nint size, delegate* unmanaged[Cdecl]<void*, void*, int> compare);
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)] public static partial nint strlen(string text);
    [LibraryImport("libc")] public static partial int getpid();
}
