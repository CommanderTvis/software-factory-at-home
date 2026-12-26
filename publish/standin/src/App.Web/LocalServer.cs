using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Serialization;
using App.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace App.Web;

/// <summary>What the server says about itself.</summary>
public sealed record State(string Stamp, long Checksum);

[JsonSerializable(typeof(State))]
internal sealed partial class WebJson : JsonSerializerContext;

/// <summary>ASP.NET Core inside the process of the window.</summary>
public sealed class LocalServer
{
    private readonly WebApplication _app;

    private LocalServer(WebApplication app) => _app = app;

    /// <summary>Address with the port that the system chose.</summary>
    public string Address => _app.Urls.First();

    /// <summary>Starts to listen.</summary>
    public static LocalServer Start(string stamp)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Insert(0, WebJson.Default));
        var app = builder.Build();
        app.MapGet("/state", () => new State(stamp, Mix.Step(1, stamp.Length)));
        app.MapGet("/sum/{a}/{b}", (int a, int b) => Results.Text((a + b).ToString()));
        app.StartAsync().GetAwaiter().GetResult();
        return new LocalServer(app);
    }

    /// <summary>Answer of the server to its own client.</summary>
    public string Ask(string path)
    {
        using var client = new HttpClient { BaseAddress = new Uri(Address) };
        // The thread of the window has a context that waits for this very call.
        return System.Threading.Tasks.Task.Run(async () =>
        {
            using var answer = await client.GetAsync(path).ConfigureAwait(false);
            return $"{(int)answer.StatusCode} {await answer.Content.ReadAsStringAsync().ConfigureAwait(false)}";
        }).GetAwaiter().GetResult();
    }

    /// <summary>Stops.</summary>
    public void Stop() => System.Threading.Tasks.Task.Run(() => _app.StopAsync()).GetAwaiter().GetResult();
}
