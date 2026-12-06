using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomeLlm.Core.Tests;

sealed class FakeLlama : IAsyncDisposable
{
    readonly WebApplication app;

    FakeLlama(WebApplication app) => this.app = app;

    public ConcurrentQueue<(string Path, JsonObject? Body)> Calls { get; } = new();
    public string? SaveDirectory { get; set; }
    public TimeSpan ChatDelay { get; set; }
    public TaskCompletionSource ChatStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task? ChatGate { get; set; }
    public int ChatStatus { get; set; } = 200;
    public string ChatError { get; set; } = "model exploded";
    public string ChatResponse { get; set; } = "{\"choices\":[{\"message\":{\"content\":\"hi\"},\"finish_reason\":\"stop\"}],\"usage\":{}}";
    public string StreamResponse { get; set; } = "data: {\"a\":1}\n\ndata: [DONE]\n\n";
    public Uri Url { get; private set; } = new("http://127.0.0.1");

    public static async Task<FakeLlama> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        var fake = new FakeLlama(builder.Build());
        fake.app.Run(fake.HandleAsync);
        await fake.app.StartAsync();
        fake.Url = new Uri(fake.app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First());
        return fake;
    }

    public IReadOnlyList<string> Actions() =>
        Calls.Select(c => c.Path.StartsWith("/slots", StringComparison.Ordinal) ? c.Path.Split('=')[1] : "chat").ToList();

    async Task HandleAsync(HttpContext context)
    {
        var path = context.Request.Path + context.Request.QueryString;
        var body = context.Request.ContentLength > 0 ? await JsonNode.ParseAsync(context.Request.Body) as JsonObject : null;
        Calls.Enqueue((path, body));
        if (path == "/v1/chat/completions")
        {
            ChatStarted.TrySetResult();
            if (ChatGate is { } gate)
            {
                await gate.WaitAsync(context.RequestAborted);
            }
        }
        if (path == "/slots/0?action=save")
        {
            await File.WriteAllTextAsync(System.IO.Path.Combine(SaveDirectory!, body!["filename"]!.GetValue<string>()), "kv");
            await context.Response.WriteAsync("{}");
        }
        else if (path.StartsWith("/slots/0", StringComparison.Ordinal))
        {
            await context.Response.WriteAsync("{}");
        }
        else if (ChatStatus != 200)
        {
            await Task.Delay(ChatDelay);
            context.Response.StatusCode = ChatStatus;
            await context.Response.WriteAsync(ChatError);
        }
        else if (body?["stream"]?.GetValue<bool>() == true)
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync(StreamResponse);
        }
        else
        {
            await Task.Delay(ChatDelay);
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(ChatResponse);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
