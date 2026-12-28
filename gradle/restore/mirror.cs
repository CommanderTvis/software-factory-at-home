#!/usr/bin/env dotnet
// Местное зеркало источников пакетов: оба restore видят одни и те же ответы, а Maven Central и портал плагинов — каждый запрос только однажды.
// Это прокси: HTTPS_PROXY указывает на него, SSL_CERT_FILE — на его удостоверяющий центр. Ответы лежат в папке --cache.
// Скорость и задержка настраиваются, потому что замерить пустой кэш на канале облачной машины значило бы замерить этот канал.
//   dotnet run --file gradle/restore/mirror.cs -- --cache папка [--port 8400] [--mbit 100] [--latency 20] [--offline] [--lab папка]
// Maven Central ограничивает общие адреса облачных машин (429), поэтому его файлы берутся с публичного зеркала Google, как и в kotlin/gradle/repositories.init.gradle.
// Узел private.test отвечает тем же, чем Maven Central, но только тому, кто вошёл: им проверяется вход в закрытые источники.
// Узлы *.lab отдают файлы из --lab/<узел>/: выдуманные репозитории для сверки. closed.lab и header.lab пускают только с паролем,
// broken.lab отвечает 500, moved.lab отсылает на open.lab.
// Управление на следующем порту: GET /stats — запросы с прошлого раза: узел, путь, байты, начало, конец, код, GET /set?mbit=…&latency=… — новая скорость, GET /stop.
#:sdk Microsoft.NET.Sdk.Web
#:include ../../scripts/lib/Host.cs
#:include ../../scripts/lib/Options.cs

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

const string Usage = "gradle/restore/mirror.cs --cache папка [--port 8400] [--mbit число] [--latency мс] [--offline] [--lab папка]";

return Host.Script(() =>
{
    var options = new Options(args, Usage, ["--cache", "--port", "--mbit", "--latency", "--lab"], ["--offline"]);
    var cache = Path.GetFullPath(options["--cache"] ?? throw new Refusal(Usage));
    Directory.CreateDirectory(cache);
    var port = int.Parse(options["--port"] ?? "8400", CultureInfo.InvariantCulture);
    var mirror = new Mirror(cache, options.Has("--offline"), options["--lab"]);
    mirror.Network.Set(options["--mbit"], options["--latency"]);
    var authority = new Authority(Path.Combine(cache, $"authority-{port}.pem"));

    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseKestrelHttpsConfiguration();
    builder.WebHost.ConfigureKestrel(server =>
    {
        server.Limits.Http2.MaxStreamsPerConnection = 100; // обычный предел серверов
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

internal sealed class Mirror(string cache, bool isOffline, string? lab)
{
    private static readonly string[] Kept = ["Content-Type", "Content-Encoding", "ETag", "Last-Modified", "Location", "WWW-Authenticate"];
    private static readonly string[] Central = ["repo.maven.apache.org", "repo1.maven.org", PrivateHost];
    private const string PublicHost = "maven-central.storage-download.googleapis.com";
    private const string PrivateHost = "private.test";
    // Настоящего источника за этим паролем нет.
    private const string PrivateLogin = "robot:Tr0ub4dor-feed";
    private readonly HttpClient client = new(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None, MaxConnectionsPerServer = 6 })
    {
        DefaultRequestVersion = HttpVersion.Version20,
        Timeout = TimeSpan.FromMinutes(5),
    };
    private readonly ConcurrentDictionary<string, Lazy<Task<Saved>>> known = new();
    private readonly ConcurrentQueue<(string Host, string Path, long Bytes, long From, long To, int Status, bool IsNew)> log = new();
    /// <summary>Ответы, только что взятые из интернета: до первого запроса, который их получил.</summary>
    private readonly ConcurrentDictionary<string, bool> fetched = new();
    /// <summary>Портал плагинов отдаёт 429 при многих одновременных запросах при наполнении зеркала.</summary>
    private readonly SemaphoreSlim pluginsGate = new(2);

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
        var isNew = false;
        void Log(long bytes) => log.Enqueue((request.Host.Host, request.Path, bytes, from, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), context.Response.StatusCode, isNew));
        if (request.Host.Host.EndsWith(".lab", StringComparison.Ordinal) && lab is not null)
        {
            Log(await Invented(context, Path.Combine(lab, request.Host.Host)));
            return;
        }
        var isPrivate = request.Host.Host == PrivateHost;
        if (isPrivate && request.Headers.Authorization != "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(PrivateLogin)))
        {
            context.Response.StatusCode = 401;
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"feed\"";
            Log(0);
            return;
        }
        var encoding = request.Headers.AcceptEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase) ? "gzip" : "";
        var url = $"{request.Scheme}://{(Central.Contains(request.Host.Host) ? PublicHost : request.Host.ToString())}{request.Path.ToUriComponent()}{request.QueryString.ToUriComponent()}";
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{encoding} {url}")));
        Saved saved;
        try
        {
            saved = await known.GetOrAdd(key, _ => new(() => Get(key, url, encoding))).Value;
            isNew = fetched.TryRemove(key, out _);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException)
        {
            known.TryRemove(key, out _);
            Console.Error.WriteLine($"{url}: {error.Message}");
            context.Response.StatusCode = 502;
            Log(0);
            return;
        }
        await Network.Wait();
        context.Response.StatusCode = saved.Status;
        foreach (var (name, value) in saved.Headers)
            context.Response.Headers[name] = value;
        // Как настоящий репозиторий: у кого файл уже есть, тому он второй раз не нужен.
        var tag = saved.Headers.GetValueOrDefault("ETag");
        if (saved.Status == 200 && (tag is not null && request.Headers.IfNoneMatch == tag
            || request.Headers.IfNoneMatch.Count == 0 && saved.Headers.GetValueOrDefault("Last-Modified") is { } date && request.Headers.IfModifiedSince == date))
        {
            context.Response.StatusCode = 304;
            Log(0);
            return;
        }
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

    private async Task<long> Invented(HttpContext context, string folder)
    {
        var (request, response) = (context.Request, context.Response);
        var file = Path.GetFullPath(folder + request.Path.Value);
        await Network.Wait();
        response.StatusCode = request.Host.Host switch
        {
            "broken.lab" => 500,
            "moved.lab" => 302,
            "closed.lab" when request.Headers.Authorization != "Basic " + Convert.ToBase64String("robot:lab"u8) => 401,
            "header.lab" when request.Headers["Private-Token"] != "lab" => 401,
            _ => File.Exists(file) && file.StartsWith(folder + "/", StringComparison.Ordinal) ? 200 : 404,
        };
        if (response.StatusCode == 401)
            response.Headers.WWWAuthenticate = "Basic realm=\"lab\"";
        if (response.StatusCode == 302)
            response.Headers.Location = $"https://open.lab{request.Path.ToUriComponent()}";
        if (response.StatusCode != 200)
            return 0;
        var bytes = await File.ReadAllBytesAsync(file);
        response.ContentLength = bytes.Length;
        response.Headers.ETag = $"\"{Convert.ToHexStringLower(MD5.HashData(bytes))}\"";
        response.Headers.LastModified = File.GetLastWriteTimeUtc(file).ToString("R", CultureInfo.InvariantCulture);
        if (request.Headers.IfNoneMatch == response.Headers.ETag)
        {
            response.StatusCode = 304;
            response.ContentLength = null;
            return 0;
        }
        if (request.Method == "GET")
            await response.Body.WriteAsync(bytes);
        return request.Method == "GET" ? bytes.Length : 0;
    }

    private async Task<Saved> Get(string key, string url, string encoding)
    {
        var body = Path.Combine(cache, key[..2], key);
        var description = body + ".json";
        if (File.Exists(description))
            return JsonSerializer.Deserialize(await File.ReadAllTextAsync(description), Json.Default.Saved)!;
        if (isOffline)
            throw new IOException("нет в зеркале, а сеть выключена");
        var isPlugins = url.Contains("://plugins.gradle.org/", StringComparison.Ordinal);
        if (isPlugins)
            await pluginsGate.WaitAsync();
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (encoding.Length > 0)
                    request.Headers.TryAddWithoutValidation("Accept-Encoding", encoding);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                // Сбой сервера не записывается: иначе он остался бы в зеркале навсегда.
                if ((int)response.StatusCode is >= 500 or 429 or 403 or 407)
                {
                    if (attempt == 7 || (int)response.StatusCode is 403 or 407)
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
                fetched[key] = true;
                return saved;
            }
        }
        finally
        {
            if (isPlugins)
                pluginsGate.Release();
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
                    requests.Add($"{it.Host}\t{it.Path}\t{it.Bytes}\t{it.From}\t{it.To}\t{it.Status}\t{(it.IsNew ? "new" : "known")}\n");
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

    /// <summary>Центр переживает перезапуск зеркала: хранилище доверия Java собирается по нему один раз.</summary>
    public Authority(string file)
    {
        var whole = Path.ChangeExtension(file, ".p12");
        if (File.Exists(file) && File.Exists(whole))
        {
            var saved = X509CertificateLoader.LoadPkcs12FromFile(whole, null, X509KeyStorageFlags.Exportable);
            if (saved.NotAfter > DateTime.Now.AddDays(2))
            {
                root = saved;
                return;
            }
        }
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=gradle restore mirror", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        File.WriteAllBytes(whole, root.Export(X509ContentType.Pkcs12));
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
