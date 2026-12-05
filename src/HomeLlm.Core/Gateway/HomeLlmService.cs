using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeLlm.Core.Config;
using HomeLlm.Core.Engine;
using HomeLlm.Core.Processes;
using HomeLlm.Core.Tunnel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomeLlm.Core.Gateway;

public sealed record SystemStatus(double RamUsedGib, double RamTotalGib, GpuInfo? Gpu);

public sealed record ProfileStatus(string Reference, string Description, bool Downloaded);

public sealed record ServiceStatus(
    EngineStatus Engine,
    TunnelStatus Tunnel,
    IReadOnlyList<ProfileStatus> Profiles,
    string GatewayUrl,
    SystemStatus System);

public sealed class HomeLlmService : IAsyncDisposable
{
    static readonly JsonSerializerOptions JsonOut = new(JsonSerializerDefaults.Web);
    readonly WebApplication gateway;
    readonly WebApplication admin;
    readonly CancellationTokenSource shutdown = new();
    bool disposed;

    HomeLlmService(HomeConfig config, EngineHost engine, TunnelHost tunnel)
    {
        Config = config;
        Engine = engine;
        Tunnel = tunnel;
        var maxBody = config.App.Gateway.MaxBodyMib * (1L << 20);
        gateway = Build(config.App.Gateway.Port, maxBody, config.Secret("api_key"), GatewayAsync);
        admin = Build(config.App.Admin.Port, maxBody, config.Secret("admin_token"), AdminAsync);
    }

    public HomeConfig Config { get; }
    public EngineHost Engine { get; }
    public TunnelHost Tunnel { get; }
    public int GatewayPort { get; private set; }
    public int AdminPort { get; private set; }
    public CancellationToken ShutdownRequested => shutdown.Token;

    public static async Task<HomeLlmService> StartAsync(HomeConfig config, EngineHost? engine = null, TunnelHost? tunnel = null)
    {
        var service = new HomeLlmService(config, engine ?? new EngineHost(config), tunnel ?? new TunnelHost(config));
        try
        {
            await service.gateway.StartAsync();
            await service.admin.StartAsync();
        }
        catch
        {
            await service.DisposeAsync();
            throw;
        }
        service.GatewayPort = BoundPort(service.gateway);
        service.AdminPort = BoundPort(service.admin);
        return service;
    }

    public ServiceStatus Status()
    {
        var ram = SystemInfo.Ram();
        var profiles = Config.Profiles
            .Select(p => new ProfileStatus(p.Reference, p.Spec.Description, !Config.MissingFiles(p).Any()))
            .ToList();
        return new ServiceStatus(
            Engine.Status(),
            Tunnel.Status(),
            profiles,
            $"http://127.0.0.1:{GatewayPort}/v1",
            new SystemStatus(ram.UsedGib, ram.TotalGib, SystemInfo.Gpu()));
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        Tunnel.Stop();
        await Engine.StopAsync();
        foreach (var app in new[] { gateway, admin })
        {
            try
            {
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await app.StopAsync(grace.Token);
            }
            catch (InvalidOperationException)
            {
            }
            await app.DisposeAsync();
        }
        Engine.Dispose();
        Tunnel.Dispose();
    }

    static WebApplication Build(int port, long maxBody, string token, Func<HttpContext, Task> route)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.Limits.MaxRequestBodySize = maxBody;
            options.AddServerHeader = false;
        });
        var app = builder.Build();
        app.Run(context => HandleAsync(context, token, route));
        return app;
    }

    static int BoundPort(WebApplication app) =>
        new Uri(app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First()).Port;

    static async Task HandleAsync(HttpContext context, string token, Func<HttpContext, Task> route)
    {
        try
        {
            var given = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
            if (!CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes("Bearer " + token)))
            {
                throw new HttpProblem(401, "Missing or wrong bearer token");
            }
            await route(context);
        }
        catch (Exception error) when (!context.Response.HasStarted && Problem(error) is { } problem)
        {
            await WriteJson(context, problem.Status, new JsonObject
            {
                ["error"] = new JsonObject { ["message"] = problem.Message, ["code"] = problem.Status },
            });
        }
        catch (Exception) when (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested)
        {
            context.Abort();
        }
    }

    static (int Status, string Message)? Problem(Exception error) => error switch
    {
        HttpProblem problem => (problem.Status, problem.Message),
        BadHttpRequestException bad => (bad.StatusCode, bad.Message),
        BusyException => (429, error.Message),
        NotReadyException => (503, error.Message),
        LlamaException llama => (llama.Status, llama.Body),
        HttpRequestException => (502, "Engine unreachable: " + error.Message),
        JsonException or ArgumentException or InvalidOperationException or InvalidDataException => (400, error.Message),
        _ => null,
    };

    async Task GatewayAsync(HttpContext context)
    {
        var request = context.Request;
        switch ((request.Method, request.Path.Value))
        {
            case ("GET", "/health"):
                await WriteJson(context, 200, new JsonObject
                {
                    ["state"] = Engine.State.ToString().ToLowerInvariant(),
                    ["profile"] = Engine.Profile,
                });
                break;
            case ("GET", "/v1/models"):
                await WriteJson(context, 200, await Engine.GetAsync("/v1/models", context.RequestAborted) ?? new JsonObject());
                break;
            case ("POST", "/v1/chat/completions"):
                await ChatAsync(context);
                break;
            case ("POST", "/v1/call"):
                await CallAsync(context);
                break;
            default:
                throw new HttpProblem(404, "Unknown endpoint");
        }
    }

    async Task ChatAsync(HttpContext context)
    {
        var body = await ReadObjectAsync(context);
        var session = TakeSession(context, body);
        Prepare(body);
        var stream = body["stream"]?.GetValueKind() == JsonValueKind.True;
        await Engine.UseSlotAsync(session, async slot =>
        {
            using var upstream = await slot.Client.SendAsync(HttpMethod.Post, "/v1/chat/completions", body, slot.Token, stream);
            if (!stream)
            {
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(await upstream.Content.ReadAsStringAsync(slot.Token), slot.Token);
                return true;
            }
            context.Response.StatusCode = 200;
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await using var source = await upstream.Content.ReadAsStreamAsync(slot.Token);
            using var reader = new StreamReader(source, Encoding.UTF8);
            while (await reader.ReadLineAsync(slot.Token) is { } line)
            {
                await context.Response.WriteAsync(line + "\n", slot.Token);
                if (line.Length == 0)
                {
                    await context.Response.Body.FlushAsync(slot.Token);
                }
            }
            await context.Response.Body.FlushAsync(slot.Token);
            return true;
        }, context.RequestAborted);
    }

    async Task CallAsync(HttpContext context)
    {
        var request = await ReadObjectAsync(context);
        var session = TakeSession(context, request);
        var payload = SingleCall(request);
        Prepare(payload);
        var (result, cache) = await Engine.UseSlotAsync(session, async slot =>
            (await slot.Client.JsonAsync(HttpMethod.Post, "/v1/chat/completions", payload, slot.Token), slot.Cache),
            context.RequestAborted);
        var choice = result?["choices"]?[0];
        var message = choice?["message"];
        await WriteJson(context, 200, new JsonObject
        {
            ["text"] = message?["content"]?.GetValue<string>() ?? "",
            ["reasoning"] = message?["reasoning_content"]?.GetValue<string>() ?? "",
            ["finish_reason"] = choice?["finish_reason"]?.DeepClone(),
            ["usage"] = result?["usage"]?.DeepClone(),
            ["timings"] = result?["timings"]?.DeepClone(),
            ["cache"] = session is null ? null : cache,
        });
    }

    async Task AdminAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.Method == "GET" && request.Path.Value == "/admin/status")
        {
            await WriteJson(context, 200, Status());
            return;
        }
        if (request.Method != "POST")
        {
            throw new HttpProblem(404, "Unknown endpoint");
        }
        var body = await ReadObjectAsync(context);
        switch (request.Path.Value)
        {
            case "/admin/engine/start":
                Engine.Start(body["profile"]?.GetValue<string>() ?? Config.App.Engine.DefaultProfile);
                break;
            case "/admin/engine/stop":
                await Engine.StopAsync();
                break;
            case "/admin/kv/clear":
                Engine.ClearKvCache();
                break;
            case "/admin/tunnel/start":
                Tunnel.Start();
                break;
            case "/admin/tunnel/stop":
                Tunnel.Stop();
                break;
            case "/admin/shutdown":
                await WriteJson(context, 200, new JsonObject { ["ok"] = true });
                shutdown.Cancel();
                return;
            default:
                throw new HttpProblem(404, "Unknown endpoint");
        }
        await WriteJson(context, 200, Status());
    }

    internal static JsonObject SingleCall(JsonObject request)
    {
        var prompt = Text(request, "prompt") ?? throw new HttpProblem(400, "prompt (string) is required");
        var thinking = Text(request, "thinking") ?? "off";
        if (thinking is not ("off" or "low" or "high" or "xhigh"))
        {
            throw new HttpProblem(400, "thinking must be off, low, high or xhigh");
        }
        JsonNode content = prompt;
        if (request["images"] is JsonArray { Count: > 0 } images)
        {
            var parts = new JsonArray();
            foreach (var image in images)
            {
                var url = image?.GetValueKind() == JsonValueKind.String ? image.GetValue<string>() : null;
                if (url is null || !url.StartsWith("data:image/", StringComparison.Ordinal))
                {
                    throw new HttpProblem(400, "images must be data:image/... URIs");
                }
                parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = url } });
            }
            parts.Add(new JsonObject { ["type"] = "text", ["text"] = prompt });
            content = parts;
        }
        var messages = new JsonArray();
        if (Text(request, "system") is { } system)
        {
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = system });
        }
        messages.Add(new JsonObject { ["role"] = "user", ["content"] = content });
        var payload = new JsonObject
        {
            ["messages"] = messages,
            ["stream"] = false,
            ["max_tokens"] = request["max_tokens"]?.DeepClone() ?? JsonValue.Create(1024),
            ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = thinking != "off" },
        };
        if (thinking != "off")
        {
            payload["reasoning_effort"] = thinking;
        }
        if (request["temperature"] is { } temperature)
        {
            payload["temperature"] = temperature.DeepClone();
        }
        return payload;
    }

    static string? Text(JsonObject body, string key) =>
        body[key] is { } node && node.GetValueKind() == JsonValueKind.String && node.GetValue<string>() is { Length: > 0 } value
            ? value
            : null;

    static void Prepare(JsonObject body)
    {
        body["id_slot"] = 0;
        if (!body.ContainsKey("cache_prompt"))
        {
            body["cache_prompt"] = true;
        }
    }

    static string? TakeSession(HttpContext context, JsonObject body)
    {
        var node = body["session_id"];
        body.Remove("session_id");
        string? value = node is null
            ? context.Request.Headers["X-Session-Id"].FirstOrDefault()
            : node.GetValueKind() == JsonValueKind.String
                ? node.GetValue<string>()
                : throw new HttpProblem(400, "session_id must be a string");
        if (value is { Length: > 200 })
        {
            throw new HttpProblem(400, "session_id must be at most 200 characters");
        }
        return string.IsNullOrEmpty(value) ? null : value;
    }

    static async Task<JsonObject> ReadObjectAsync(HttpContext context)
    {
        if (context.Request.ContentLength is 0)
        {
            return new JsonObject();
        }
        var node = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        return node as JsonObject ?? throw new HttpProblem(400, "Body must be a JSON object");
    }

    static Task WriteJson(HttpContext context, int status, object value)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(JsonSerializer.Serialize(value, value.GetType(), JsonOut));
    }

    sealed class HttpProblem(int status, string message) : Exception(message)
    {
        public int Status => status;
    }
}
