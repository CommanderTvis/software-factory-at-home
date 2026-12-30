// Пробная программа NativeAOT для сверки кросс-компиляции с родной сборкой на всех целевых платформах.
// Затрагивает аргументы командной строки, глобализацию (ICU/NLS), сжатие (zlib и brotli), исключения и раскрутку стека,
// многопоточность и потоковые переменные (TLS), криптографию, локальные сокеты TCP и генератор System.Text.Json.

using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

Console.OutputEncoding = Encoding.UTF8;

var lines = new List<string>();

// 1. Аргументы командной строки (проверяет wmainCRTStartup и широкие аргументы на Windows).
lines.Add($"args={string.Join(",", args)}");

// 2. Глобализация (System.Globalization.Native: ICU на Linux/macOS, NLS/ICU на Windows).
var de = CultureInfo.GetCultureInfo("de-DE");
lines.Add($"culture={1234.56m.ToString("N2", de)}");

// 3. Сжатие gzip (zlib) и brotli (brotlienc/brotlidec и __isa_available на win-x64).
var payload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("software-factory-at-home;", 64)));
lines.Add($"gzip={(RoundTripGzip(payload).SequenceEqual(payload) ? "ok" : "mismatch")}");
lines.Add($"brotli={(RoundTripBrotli(payload).SequenceEqual(payload) ? "ok" : "mismatch")}");

// 4. Исключения и раскрутка стека (.eh_frame / .pdata, __GSHandlerCheck и /GS на Windows).
var caught = false;
var hasFrame = false;
try
{
    ThrowNested(3);
}
catch (InvalidOperationException ex)
{
    caught = ex.Message == "depth-0";
    hasFrame = (ex.StackTrace ?? "").Contains("ThrowNested", StringComparison.Ordinal);
}
lines.Add($"exception={(caught && hasFrame ? "ok" : $"fail:{caught}:{hasFrame}")}");

// 5. Многопоточность, TLS (__tls_used, __dyn_tls_init) и атомарные операции (_Interlocked* на win-arm64).
var sum = 0L;
var threads = new Thread[4];
var tlsResults = new int[threads.Length];
for (var i = 0; i < threads.Length; i++)
{
    var id = i + 1;
    threads[i] = new Thread(() =>
    {
        TlsProbe.Slot = id * 10;
        Thread.Yield();
        tlsResults[id - 1] = TlsProbe.Slot + id;
        for (var k = 0; k < 1000; k++)
            Interlocked.Add(ref sum, id);
    });
    threads[i].Start();
}
foreach (var t in threads)
    t.Join();
lines.Add($"tls={string.Join(",", tlsResults)}");
lines.Add($"interlocked={sum}");

// 6. Криптография (OpenSSL dlopen на Linux, CryptoKit на macOS, bcrypt на Windows).
var hash = Convert.ToHexStringLower(SHA256.HashData("sfah-cross"u8));
var rng = RandomNumberGenerator.GetBytes(16);
lines.Add($"sha256={hash}");
lines.Add($"rng_len={rng.Length}");

// 7. Локальный сокет TCP (ws2_32 на Windows, POSIX sockets на Linux/macOS).
using (var listener = new TcpListener(IPAddress.Loopback, 0))
{
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var server = Task.Run(() =>
    {
        using var accepted = listener.AcceptTcpClient();
        using var stream = accepted.GetStream();
        var buf = new byte[16];
        var n = stream.Read(buf, 0, buf.Length);
        stream.Write(buf, 0, n);
    });
    using var client = new TcpClient();
    client.Connect(IPAddress.Loopback, port);
    using var cs = client.GetStream();
    var msg = "ping-aot"u8.ToArray();
    cs.Write(msg, 0, msg.Length);
    var reply = new byte[msg.Length];
    cs.ReadExactly(reply);
    server.GetAwaiter().GetResult();
    lines.Add($"tcp={Encoding.UTF8.GetString(reply)}");
}

// 8. Источник сериализации System.Text.Json без отражения.
var item = new SampleItem("cross", 42, [1, 2, 3]);
var json = JsonSerializer.Serialize(item, SampleJsonContext.Default.SampleItem);
var back = JsonSerializer.Deserialize(json, SampleJsonContext.Default.SampleItem)!;
lines.Add($"json={back.Name}:{back.Value}:{string.Join("+", back.Items)}");

foreach (var line in lines)
    Console.Write(line + "\n");

static byte[] RoundTripGzip(byte[] input)
{
    using var compressed = new MemoryStream();
    using (var gz = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        gz.Write(input, 0, input.Length);
    compressed.Position = 0;
    using var expanded = new MemoryStream();
    using (var gz = new GZipStream(compressed, CompressionMode.Decompress))
        gz.CopyTo(expanded);
    return expanded.ToArray();
}

static byte[] RoundTripBrotli(byte[] input)
{
    using var compressed = new MemoryStream();
    using (var br = new BrotliStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        br.Write(input, 0, input.Length);
    compressed.Position = 0;
    using var expanded = new MemoryStream();
    using (var br = new BrotliStream(compressed, CompressionMode.Decompress))
        br.CopyTo(expanded);
    return expanded.ToArray();
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void ThrowNested(int depth)
{
    if (depth == 0)
        throw new InvalidOperationException("depth-0");
    ThrowNested(depth - 1);
}

static class TlsProbe
{
    [ThreadStatic]
    public static int Slot;
}

internal sealed record SampleItem(string Name, int Value, int[] Items);

[JsonSerializable(typeof(SampleItem))]
internal sealed partial class SampleJsonContext : JsonSerializerContext;
