// Сокеты, HttpListener и HttpClient внутри одной программы.
using System.Net;
using System.Net.Sockets;

using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
var port = ((IPEndPoint)listener.LocalEndpoint).Port;
var echo = Task.Run(async () =>
{
    for (var i = 0; i < 3; i++)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var stream = client.GetStream();
        var buffer = new byte[1000];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            buffer.AsSpan(0, read).Reverse();
            await stream.WriteAsync(buffer.AsMemory(0, read));
        }
    }
});
for (var i = 0; i < 3; i++)
{
    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, port);
    var stream = client.GetStream();
    await stream.WriteAsync(Encoding.ASCII.GetBytes($"message{i}"));
    var answer = new byte[8];
    await stream.ReadExactlyAsync(answer);
    Console.WriteLine(Encoding.ASCII.GetString(answer));
}
await echo;
using (var first = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
using (var second = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
{
    first.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    second.SendTo("datagram"u8, first.LocalEndPoint!);
    var buffer = new byte[100];
    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
    Console.WriteLine($"{first.ReceiveFrom(buffer, ref from)} {Encoding.ASCII.GetString(buffer, 0, 8)} {((IPEndPoint)from).Address}");
}
try
{
    using var refused = new TcpClient();
    listener.Stop();
    await refused.ConnectAsync(IPAddress.Loopback, port);
}
catch (SocketException e)
{
    Console.WriteLine($"{e.SocketErrorCode} {e.Message.Replace(port.ToString(), "port")}");
}

using var server = new HttpListener();
var free = new TcpListener(IPAddress.Loopback, 0);
free.Start();
var web = ((IPEndPoint)free.LocalEndpoint).Port;
free.Stop();
server.Prefixes.Add($"http://127.0.0.1:{web}/");
server.Start();
var serving = Task.Run(async () =>
{
    while (true)
    {
        var context = await server.GetContextAsync();
        var (request, response) = (context.Request, context.Response);
        if (request.Url!.AbsolutePath == "/stop")
        {
            response.Close();
            return;
        }
        response.StatusCode = request.Url.AbsolutePath == "/missing" ? 404 : 200;
        response.Headers["X-Method"] = request.HttpMethod;
        response.SendChunked = request.Url.AbsolutePath == "/chunked";
        using var body = new StreamReader(request.InputStream);
        var text = $"{request.HttpMethod} {request.Url.PathAndQuery} {request.Headers["X-Test"]} {await body.ReadToEndAsync()}";
        if (request.Url.AbsolutePath == "/big")
            text = new string('b', 300_000);
        var bytes = Encoding.UTF8.GetBytes(text);
        if (!response.SendChunked)
            response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }
});
using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{web}/"), DefaultRequestHeaders = { { "X-Test", "yes" } } };
Console.WriteLine(await http.GetStringAsync("path?q=%20a&b=2"));
using (var response = await http.PostAsync("post", new FormUrlEncodedContent([new("k", "v w"), new("я", "ё")])))
    Console.WriteLine($"{(int)response.StatusCode} {response.Headers.GetValues("X-Method").Single()} {await response.Content.ReadAsStringAsync()}");
using (var response = await http.GetAsync("missing"))
    Console.WriteLine($"{response.StatusCode} {response.IsSuccessStatusCode} {response.Content.Headers.ContentLength}");
Console.WriteLine($"{(await http.GetByteArrayAsync("big")).Length} {await http.GetStringAsync("chunked")}");
var answers = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => http.GetStringAsync($"many/{i}")));
Console.WriteLine($"{answers.Distinct().Count()} {answers[29]}");
try
{
    await http.GetStringAsync("missing");
}
catch (HttpRequestException e)
{
    Console.WriteLine($"{e.StatusCode} {e.Message}");
}
await http.GetAsync("stop");
await serving;
Console.WriteLine($"{new Uri("http://user@host:81/a/../b?x=1#f").PathAndQuery} {Uri.EscapeDataString("a b/ё")} {WebUtility.HtmlEncode("<&>")} {IPAddress.Parse("::1")} {IPNetwork.Parse("10.0.0.0/8").Contains(IPAddress.Parse("10.2.3.4"))} {Uri.TryCreate("not a uri", UriKind.Absolute, out _)}");
