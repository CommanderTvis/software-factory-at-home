// Маленькая служба ASP.NET: запускается, отвечает на запросы, которые сама себе шлёт, и завершается.
using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.HttpResults;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, Json.Default));
builder.Services.AddSingleton<Store>();
builder.Services.AddScoped<Visit>();
builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
var app = builder.Build();
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Visit"] = context.RequestServices.GetRequiredService<Visit>().Name;
    try
    {
        await next();
    }
    catch (InvalidOperationException e)
    {
        context.Response.StatusCode = 500;
        await context.Response.WriteAsync("failed: " + e.Message);
    }
});
var todos = app.MapGroup("/todos");
todos.MapGet("/", (Store store) => store.All());
todos.MapGet("/{id:int}", Results<Ok<Todo>, NotFound> (int id, Store store) => store.Find(id) is { } todo ? TypedResults.Ok(todo) : TypedResults.NotFound());
todos.MapPost("/", (Todo todo, Store store) => Results.Created($"/todos/{store.Add(todo)}", todo));
app.MapGet("/fail", string () => throw new InvalidOperationException("on purpose"));
app.MapGet("/query", (string name, int? count, DateOnly? day) => $"{name} {count} {day:yyyy-MM-dd}");
app.MapGet("/stream", async (HttpContext context) =>
{
    for (var i = 0; i < 5; i++)
    {
        await context.Response.WriteAsync($"part {i}\n");
        await context.Response.Body.FlushAsync();
    }
});
app.MapPost("/upload", async (HttpRequest request) =>
{
    long sum = 0;
    var buffer = new byte[4096];
    int read;
    while ((read = await request.Body.ReadAsync(buffer)) > 0)
        for (var i = 0; i < read; i++)
            sum += buffer[i];
    return sum.ToString();
});
await app.StartAsync();

using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
await Show("GET", "/todos");
await Show("GET", "/todos/2");
await Show("GET", "/todos/77");
await Show("GET", "/todos/abc");
await Show("POST", "/todos", """{"id":0,"title":"new Ünï","due":"2026-01-02","done":true}""");
await Show("POST", "/todos", "{broken");
await Show("GET", "/todos/4");
await Show("GET", "/fail");
await Show("GET", "/query?name=x%20y&count=3&day=2026-02-03");
await Show("GET", "/query?count=notanumber&name=z");
await Show("GET", "/stream");
await Show("GET", "/nowhere");
await Show("DELETE", "/todos");
await Show("POST", "/upload", new string('u', 500_000));
var answers = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => client.GetStringAsync($"/todos/{i % 3 + 1}")));
Console.WriteLine($"{answers.Length} {answers.Sum(a => a.Length)} {answers.Distinct().Count()}");
await app.StopAsync();
Console.WriteLine("stopped");

async Task Show(string method, string path, string? body = null)
{
    using var request = new HttpRequestMessage(new HttpMethod(method), path);
    if (body is not null)
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
    using var response = await client.SendAsync(request);
    Console.WriteLine($"{method} {path} -> {(int)response.StatusCode} {response.Content.Headers.ContentType} {response.Headers.Location} {response.Headers.GetValues("X-Visit").Single()} {await response.Content.ReadAsStringAsync()}");
}

internal sealed record Todo(int Id, string Title, DateOnly? Due = null, bool Done = false);

internal sealed class Store
{
    private readonly List<Todo> _items = [new(1, "one"), new(2, "two", new DateOnly(2026, 5, 6)), new(3, "three", null, true)];

    public Todo[] All()
    {
        lock (_items)
            return [.. _items];
    }

    public Todo? Find(int id)
    {
        lock (_items)
            return _items.FirstOrDefault(t => t.Id == id);
    }

    public int Add(Todo todo)
    {
        lock (_items)
        {
            _items.Add(todo with { Id = _items.Count + 1 });
            return _items.Count;
        }
    }
}

internal sealed class Visit
{
    public string Name => "visit";
}

[JsonSerializable(typeof(Todo[]))]
[JsonSerializable(typeof(Todo))]
internal sealed partial class Json : JsonSerializerContext;
