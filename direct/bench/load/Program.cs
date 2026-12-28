// Генератор нагрузки и секундомер запусков. Всегда собран опубликованным компилятором, один и тот же для обеих сторон.
//   load http <порт> <соединений> <мс> <pid сервера> <ядро сервера> <GET|POST> <путь> [тело]   запросы по кругу: сколько в секунду, задержки, такты сервера
//   load start <раз> <ядро> exit|http <программа> [аргументы] -- <программа> [аргументы]    чередует запуски: до конца или до первого ответа
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Shared;

namespace Load;

internal static partial class Program
{
    private static int Main(string[] args)
    {
        switch (args)
        {
            case ["http", var port, var connections, var milliseconds, var server, var core, var method, var path, ..]:
                return Http(int.Parse(port), int.Parse(connections), int.Parse(milliseconds), int.Parse(server), int.Parse(core), Request(method, path, args.Length > 8 ? args[8] : null));
            case ["start", var count, var core, var mode, ..]:
                var split = Array.IndexOf(args, "--");
                Start(int.Parse(count), int.Parse(core), mode == "http", [args[4..split], args[(split + 1)..]]);
                return 0;
            default:
                Console.Error.WriteLine("load http | load start");
                return 2;
        }
    }

    private static byte[] Request(string method, string path, string? body)
    {
        var content = body is null ? "" : $"Content-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n";
        return Encoding.UTF8.GetBytes($"{method} {path} HTTP/1.1\r\nHost: localhost\r\nAccept: */*\r\n{content}\r\n{body}");
    }

    /// <summary>Читает один ответ целиком. Запросы идут по одному, поэтому конец ответа — конец принятого.</summary>
    private static int Receive(Socket socket, byte[] buffer, out int body)
    {
        int length = 0, end = -1;
        body = 0;
        while (true)
        {
            var read = socket.Receive(buffer, length, buffer.Length - length, SocketFlags.None);
            if (read == 0)
                throw new IOException("сервер закрыл соединение");
            length += read;
            var text = buffer.AsSpan(0, length);
            if (body == 0)
            {
                var headers = text.IndexOf("\r\n\r\n"u8);
                if (headers < 0)
                    continue;
                body = headers + 4;
                var size = text[..headers].IndexOf("Content-Length: "u8);
                if (size >= 0)
                {
                    end = 0;
                    for (var i = size + 16; text[i] is >= (byte)'0' and <= (byte)'9'; i++)
                        end = end * 10 + text[i] - '0';
                    end += body;
                }
            }
            if (end >= 0 ? length >= end : text[body..].EndsWith("0\r\n\r\n"u8))
                return length;
        }
    }

    private static Socket Connect(int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            socket.Connect(IPAddress.Loopback, port);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static int Http(int port, int connections, int milliseconds, int server, int core, byte[] request)
    {
        var times = new List<long>[connections];
        var errors = 0;
        string? hash = null;
        using var ready = new Barrier(connections + 1);
        var stop = 0L;
        var threads = Enumerable.Range(0, connections).Select(index =>
        {
            var thread = new Thread(() =>
            {
                var own = times[index] = new List<long>(1 << 16);
                var buffer = new byte[1 << 16];
                var passed = false;
                try
                {
                    using var socket = Connect(port);
                    socket.Send(request);
                    var first = buffer.AsSpan(0, Receive(socket, buffer, out var body))[body..].ToArray();
                    if (!buffer.AsSpan().StartsWith("HTTP/1.1 200"u8))
                        throw new IOException("ответ не 200");
                    var mine = Convert.ToHexStringLower(SHA256.HashData(first))[..16];
                    if ((Interlocked.CompareExchange(ref hash, mine, null) ?? mine) != mine)
                        throw new IOException("соединения получили разные ответы");
                    passed = true;
                    ready.SignalAndWait();
                    ready.SignalAndWait();
                    while (true)
                    {
                        var start = Stopwatch.GetTimestamp();
                        if (start >= Volatile.Read(ref stop))
                            break;
                        socket.Send(request);
                        var length = Receive(socket, buffer, out body);
                        own.Add(Stopwatch.GetTimestamp() - start);
                        if (!buffer.AsSpan(body, length - body).SequenceEqual(first))
                            throw new IOException("ответ отличается от первого");
                    }
                }
                catch (Exception error) when (error is IOException or SocketException)
                {
                    if (Interlocked.Increment(ref errors) == 1)
                        Console.Error.WriteLine(error.Message);
                    if (!passed)
                        ready.RemoveParticipant();
                }
            }, 256 << 10);
            thread.Start();
            return thread;
        }).ToArray();
        ready.SignalAndWait();
        var cpu = ServerCpu(server);
        var begin = Stopwatch.GetTimestamp();
        Volatile.Write(ref stop, begin + Stopwatch.Frequency * milliseconds / 1000);
        ready.SignalAndWait();
        // Частота ядра сервера всё это время: сотая доля его времени уходит на эталон.
        Affinity(1UL << core);
        double ticks = 0;
        var probes = 0;
        do
        {
            ticks += Clock.Tick();
            probes++;
            Thread.Sleep(15);
        }
        while (Stopwatch.GetTimestamp() < stop);
        foreach (var thread in threads)
            thread.Join();
        var seconds = Stopwatch.GetElapsedTime(begin).TotalSeconds;
        cpu = ServerCpu(server) - cpu;
        var all = times.Where(list => list is not null).SelectMany(list => list).Order().ToArray();
        if (errors > 0 || all.Length == 0)
            return 1;
        double Micros(int index) => all[index] * 1e6 / Stopwatch.Frequency;
        // Запросов в секунду, такты сервера на запрос, p50 и p99 в мкс, хеш тела ответа.
        Console.WriteLine(FormattableString.Invariant($"{all.Length / seconds:0.0}\t{cpu / (ticks / probes) / all.Length:0}\t{Micros(all.Length / 2):0.0}\t{Micros(all.Length * 99 / 100):0.0}\t{hash}"));
        return 0;
    }

    /// <summary>Процессорное время всех потоков сервера в наносекундах.</summary>
    private static long ServerCpu(int server)
    {
        long sum = 0;
        foreach (var thread in Directory.GetDirectories($"/proc/{server}/task"))
        {
            try
            {
                sum += long.Parse(File.ReadAllText(thread + "/schedstat").Split(' ')[0]);
            }
            catch (IOException)
            {
                // Поток успел завершиться.
            }
        }
        return sum;
    }

    private static void Start(int count, int core, bool http, string[][] programs)
    {
        for (var i = 0; i < count; i++)
        {
            for (var j = 0; j < 2; j++)
            {
                var side = (i + j) % 2;
                var command = programs[side];
                var port = http ? int.Parse(command[^1][(command[^1].LastIndexOf(':') + 1)..]) : 0;
                var info = new ProcessStartInfo(command[0], command[1..]) { RedirectStandardOutput = true, RedirectStandardError = true };
                if (http)
                {
                    info.WorkingDirectory = Path.GetDirectoryName(command[0])!;
                    info.Environment["Logging__LogLevel__Default"] = "None";
                }
                var cpu = ChildrenCpu();
                // Дочерний процесс наследует ядро потока, который его запустил.
                Affinity(1UL << core);
                var tick = Clock.Tick();
                var begin = Stopwatch.GetTimestamp();
                using var process = Process.Start(info)!;
                Affinity(~0UL >> (64 - Environment.ProcessorCount) & ~(1UL << core));
                string output = "", errors = "";
                double wall;
                if (http)
                {
                    var buffer = new byte[1 << 16];
                    while (true)
                    {
                        try
                        {
                            using var socket = Connect(port);
                            socket.Send(Request("GET", "/", null));
                            Receive(socket, buffer, out _);
                            break;
                        }
                        catch (SocketException) when (!process.HasExited && Stopwatch.GetElapsedTime(begin).TotalSeconds < 10)
                        {
                            Thread.Sleep(TimeSpan.FromMicroseconds(100));
                        }
                    }
                    wall = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                    output = File.ReadLines($"/proc/{process.Id}/status").First(line => line.StartsWith("VmHWM", StringComparison.Ordinal));
                    process.Kill();
                    process.WaitForExit();
                }
                else
                {
                    var error = process.StandardError.ReadToEndAsync();
                    output = Convert.ToHexStringLower(SHA256.HashData(process.StandardOutput.BaseStream))[..16];
                    process.WaitForExit();
                    wall = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                    errors = error.Result.ReplaceLineEndings(" ").Replace('\t', ' ').Trim();
                }
                cpu = ChildrenCpu() - cpu;
                Affinity(1UL << core);
                tick = (tick + Clock.Tick()) / 2;
                // Сторона, мс до ответа, миллионы тактов, код выхода, хеш вывода или память сервера, вывод ошибок.
                Console.WriteLine(FormattableString.Invariant($"{side}\t{wall:0.000}\t{cpu / tick:0.000}\t{(http ? 0 : process.ExitCode)}\t{output}\t{errors}"));
            }
        }
    }

    private static unsafe void Affinity(ulong mask)
    {
        if (sched_setaffinity(0, sizeof(ulong), &mask) != 0)
            throw new InvalidOperationException("не удалось выбрать ядро");
    }

    private static unsafe double ChildrenCpu()
    {
        var usage = stackalloc long[32];
        return getrusage(-1, usage) == 0 ? (usage[0] + usage[2]) * 1000.0 + (usage[1] + usage[3]) / 1000.0 : throw new InvalidOperationException("getrusage");
    }

    [LibraryImport("libc")]
    private static unsafe partial int sched_setaffinity(int thread, nint size, ulong* mask);

    [LibraryImport("libc")]
    private static unsafe partial int getrusage(int who, long* usage);
}
