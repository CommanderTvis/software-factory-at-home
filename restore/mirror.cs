#!/usr/bin/env dotnet
// Местное зеркало источников пакетов: оба restore видят одни и те же ответы, а nuget.org — каждый запрос только однажды.
// Это прокси: HTTPS_PROXY указывает на него, SSL_CERT_FILE — на его удостоверяющий центр. Ответы лежат в папке --cache.
// Скорость и задержка настраиваются, потому что замерить пустой кэш на канале облачной машины значило бы замерить этот канал.
//   dotnet run --file restore/mirror.cs -- --cache папка [--port 8400] [--mbit 100] [--latency 20] [--offline]
// Обычный HTTP идёт на тот же порт: по нему .NET берёт списки отзыва сертификатов, а NuGet читает только переменную http_proxy.
// Узел private.test отвечает тем же, чем api.nuget.org, но только тому, кто вошёл: им проверяется вход в закрытые источники.
// Управление на следующем порту: GET /stats — запросы с прошлого раза: узел, путь, байты, начало, конец, GET /set?mbit=…&latency=… — новая скорость, GET /stop.
#:sdk Microsoft.NET.Sdk.Web
#:include ../scripts/lib/Host.cs
#:include ../scripts/lib/Options.cs

using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;

const string Usage = "restore/mirror.cs --cache папка [--port 8400] [--mbit число] [--latency мс] [--offline]";

return Host.Script(() =>
{
    var options = new Options(args, Usage, ["--cache", "--port", "--mbit", "--latency"], ["--offline"]);
    var cache = Path.GetFullPath(options["--cache"] ?? throw new Refusal(Usage));
    Directory.CreateDirectory(cache);
    var port = int.Parse(options["--port"] ?? "8400", CultureInfo.InvariantCulture);
    var mirror = new Mirror(cache, options.Has("--offline"));
    mirror.Network.Set(options["--mbit"], options["--latency"]);
    var authority = new Authority(Path.Combine(cache, $"authority-{port}.pem"));

    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseKestrelHttpsConfiguration();
    builder.WebHost.ConfigureKestrel(server =>
    {
        server.Limits.Http2.MaxStreamsPerConnection = 100; // столько же у nuget.org
        server.Limits.Http2.InitialConnectionWindowSize = 8 << 20;
        server.Limits.Http2.InitialStreamWindowSize = 4 << 20;
        server.Limits.MinResponseDataRate = null;
        server.Listen(IPAddress.Loopback, port, listen =>
        {
            listen.Protocols = HttpProtocols.Http1AndHttp2;
            listen.Use(next => context => Tunnel(context, next, mirror.Network, port + 1));
            listen.UseHttps(https => https.ServerCertificateSelector = (_, name) => authority.Certificate(name ?? "localhost"));
        });
        server.Listen(IPAddress.Loopback, port + 1, listen => listen.Protocols = HttpProtocols.Http1);
    });
    var app = builder.Build();
    app.Run(context => mirror.Answer(context, app.Lifetime));
    app.Start();
    Console.WriteLine($"зеркало: порт {port}, папка {cache}");
    app.WaitForShutdown();
});

// CONNECT узел:443 → 200, дальше на том же соединении TLS с нашим сертификатом.
static async Task Tunnel(ConnectionContext context, ConnectionDelegate next, Network network, int plain)
{
    while (true)
    {
        var read = await context.Transport.Input.ReadAsync();
        if (read.Buffer.Length >= 8 && !Encoding.ASCII.GetString(read.Buffer.Slice(0, 8)).Equals("CONNECT ", StringComparison.Ordinal))
        {
            context.Transport.Input.AdvanceTo(read.Buffer.Start);
            await Relay(context, plain);
            return;
        }
        var reader = new SequenceReader<byte>(read.Buffer);
        if (reader.TryReadTo(out ReadOnlySequence<byte> _, "\r\n\r\n"u8))
        {
            context.Transport.Input.AdvanceTo(reader.Position);
            break;
        }
        context.Transport.Input.AdvanceTo(read.Buffer.Start, read.Buffer.End);
        if (read.IsCompleted)
            return;
    }
    // Туда и обратно на соединение и ещё раз на TLS 1.3.
    await network.Wait();
    await network.Wait();
    await context.Transport.Output.WriteAsync("HTTP/1.1 200 OK\r\n\r\n"u8.ToArray());
    await next(context);
}

// Запрос без TLS: его разбирает соседний порт.
static async Task Relay(ConnectionContext context, int port)
{
    using var other = new TcpClient();
    await other.ConnectAsync(IPAddress.Loopback, port);
    var stream = other.GetStream();
    await Task.WhenAny(context.Transport.Input.CopyToAsync(stream), stream.CopyToAsync(context.Transport.Output.AsStream()));
}

/// <summary>Канал с заданной шириной, общий для всех соединений, и задержкой на каждый ответ.</summary>
internal sealed class Network
{
    private const double Lead = 5;
    private readonly Lock gate = new();
    private double bytesPerMs;
    private double latency;
    private double free;

    private static double Now => System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    public void Set(string? mbit, string? latencyMs)
    {
        lock (gate)
        {
            bytesPerMs = double.Parse(mbit ?? "0", CultureInfo.InvariantCulture) * 125;
            latency = double.Parse(latencyMs ?? "0", CultureInfo.InvariantCulture);
            free = 0;
        }
    }

    public Task Wait() => latency > 0 ? Task.Delay(TimeSpan.FromMilliseconds(latency)) : Task.CompletedTask;

    /// <summary>Ждёт, пока по каналу пройдут эти байты.</summary>
    public async ValueTask Pass(int bytes)
    {
        double wait;
        lock (gate)
        {
            if (bytesPerMs == 0)
                return;
            var now = Now;
            free = Math.Max(now, free) + bytes / bytesPerMs;
            wait = free - now;
        }
        // Таймер просыпается на миллисекунду-другую позже. Поэтому отдавать можно с опережением: ждущий встаёт, когда до простоя канала ещё далеко,
        // иначе один поток получал бы треть заданной скорости.
        if (wait >= 2 * Lead)
            await Task.Delay(TimeSpan.FromMilliseconds(wait - Lead));
    }
}

/// <summary>Ответ, как он пришёл: тело лежит рядом под тем же именем.</summary>
internal sealed record Saved(string Url, int Status, Dictionary<string, string> Headers, long Length);

internal sealed class Mirror(string cache, bool isOffline)
{
    private static readonly string[] Kept = ["Content-Type", "Content-Encoding", "ETag", "Last-Modified", "Location", "WWW-Authenticate"];
    private const string PublicHost = "api.nuget.org";
    private const string PrivateHost = "private.test";
    // Настоящего источника за этим паролем нет.
    private const string PrivateLogin = "robot:Tr0ub4dor-feed";
    private readonly HttpClient client = new(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None, MaxConnectionsPerServer = 32 })
    {
        DefaultRequestVersion = HttpVersion.Version20,
        Timeout = TimeSpan.FromMinutes(5),
    };
    private readonly ConcurrentDictionary<string, Lazy<Task<Saved>>> known = new();
    private readonly ConcurrentQueue<(string Host, string Path, long Bytes, long From, long To)> log = new();

    public Network Network { get; } = new();

    public async Task Answer(HttpContext context, IHostApplicationLifetime lifetime)
    {
        var request = context.Request;
        if (!request.IsHttps && request.Host.Host is "localhost" or "127.0.0.1")
        {
            await Control(context, lifetime);
            return;
        }
        if (request.Method is not ("GET" or "HEAD"))
        {
            context.Response.StatusCode = 405;
            return;
        }
        var from = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        void Log(long bytes) => log.Enqueue((request.Host.Host, request.Path, bytes, from, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        var isPrivate = request.Host.Host == PrivateHost;
        if (isPrivate && request.Headers.Authorization != "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(PrivateLogin)))
        {
            context.Response.StatusCode = 401;
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"feed\"";
            Log(0);
            return;
        }
        var isIndex = isPrivate && request.Path == "/v3/index.json";
        var encoding = !isIndex && request.Headers.AcceptEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase) ? "gzip" : "";
        var url = $"{request.Scheme}://{(isPrivate ? PublicHost : request.Host.ToString())}{request.Path.ToUriComponent()}{request.QueryString.ToUriComponent()}";
        // PyPI и npm отдают по одному адресу разные ответы: короткое описание пакета — тому, кто его попросил. NuGet так не делает.
        var accept = request.Host.Host is "pypi.org" or "registry.npmjs.org" ? request.Headers.Accept.ToString() : "";
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{encoding} {accept}{url}")));
        Saved saved;
        try
        {
            saved = await known.GetOrAdd(key, _ => new(() => Get(key, url, encoding, accept))).Value;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException)
        {
            known.TryRemove(key, out _);
            Console.Error.WriteLine($"{url}: {error.Message}");
            context.Response.StatusCode = 502;
            return;
        }
        await Network.Wait();
        if (isIndex)
        {
            var index = await File.ReadAllTextAsync(Path.Combine(cache, key[..2], key));
            await context.Response.WriteAsync(index.Replace($"https://{PublicHost}/", $"https://{PrivateHost}/", StringComparison.Ordinal));
            Log(index.Length);
            return;
        }
        context.Response.StatusCode = saved.Status;
        foreach (var (name, value) in saved.Headers)
            context.Response.Headers[name] = value;
        context.Response.ContentLength = saved.Length;
        if (request.Method == "HEAD" || saved.Length == 0)
        {
            Log(0);
            return;
        }
        await using var body = new FileStream(Path.Combine(cache, key[..2], key), FileMode.Open, FileAccess.Read, FileShare.Read, 0, useAsync: false);
        while (true)
        {
            var chunk = context.Response.BodyWriter.GetMemory(16 << 10)[..(16 << 10)];
            var count = body.Read(chunk.Span);
            if (count == 0)
                break;
            await Network.Pass(count);
            context.Response.BodyWriter.Advance(count);
            await context.Response.BodyWriter.FlushAsync(context.RequestAborted);
        }
        Log(saved.Length);
    }

    private async Task<Saved> Get(string key, string url, string encoding, string accept)
    {
        var body = Path.Combine(cache, key[..2], key);
        var description = body + ".json";
        if (File.Exists(description))
            return JsonSerializer.Deserialize(await File.ReadAllTextAsync(description), Json.Default.Saved)!;
        if (isOffline)
            throw new IOException("нет в зеркале, а сеть выключена");
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (encoding.Length > 0)
                request.Headers.TryAddWithoutValidation("Accept-Encoding", encoding);
            if (accept.Length > 0)
                request.Headers.TryAddWithoutValidation("Accept", accept);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            // Сбой сервера не записывается: иначе он остался бы в зеркале навсегда. 304 на запрос без условий — тоже сбой.
            if ((int)response.StatusCode is >= 500 or 429 or 403 or 407 or 304)
            {
                if (attempt == 4 || (int)response.StatusCode is 403 or 407)
                    throw new HttpRequestException($"код {(int)response.StatusCode}");
                await Task.Delay(1000 << attempt);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(body)!);
            var temporary = $"{body}.{Guid.NewGuid():N}";
            await using (var file = File.Create(temporary))
                await response.Content.CopyToAsync(file);
            var length = new FileInfo(temporary).Length;
            File.Move(temporary, body, overwrite: true);
            var headers = response.Headers.Concat(response.Content.Headers).Where(h => Kept.Contains(h.Key, StringComparer.OrdinalIgnoreCase));
            var saved = new Saved(url, (int)response.StatusCode, headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value)), length);
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(saved, Json.Default.Saved));
            File.Move(temporary, description, overwrite: true);
            return saved;
        }
    }

    private async Task Control(HttpContext context, IHostApplicationLifetime lifetime)
    {
        switch (context.Request.Path.Value)
        {
            case "/set":
                Network.Set(context.Request.Query["mbit"], context.Request.Query["latency"]);
                break;
            case "/stats":
                var requests = new List<string>();
                while (log.TryDequeue(out var it))
                    requests.Add($"{it.Host}\t{it.Path}\t{it.Bytes}\t{it.From}\t{it.To}\n");
                await context.Response.WriteAsync(string.Concat(requests));
                break;
            case "/stop":
                lifetime.StopApplication();
                break;
            default:
                context.Response.StatusCode = 404;
                break;
        }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Saved))]
internal sealed partial class Json : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>Удостоверяющий центр зеркала. Доверяет ему только тот, кому дали его файл в SSL_CERT_FILE.</summary>
internal sealed class Authority
{
    private readonly X509Certificate2 root;
    private readonly ConcurrentDictionary<string, X509Certificate2> issued = new();

    public Authority(string file)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=restore mirror", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        File.WriteAllText(file, root.ExportCertificatePem() + "\n");
    }

    public X509Certificate2 Certificate(string host) => issued.GetOrAdd(host, _ =>
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(root, true, false));
        using var certificate = request.Create(root, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(29), RandomNumberGenerator.GetBytes(16));
        using var whole = certificate.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(whole.Export(X509ContentType.Pkcs12), null);
    });
}
