using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HomeLlm.Core.Engine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomeLlm.Core.Gateway;

public sealed class HttpProblem(int status, string message) : Exception(message)
{
    public int Status => status;
}

static class HttpHost
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static WebApplication Build(int port, long maxBody, string token, Func<HttpContext, Task> route)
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
        var expected = Encoding.UTF8.GetBytes("Bearer " + token);
        app.Run(context => HandleAsync(context, expected, route));
        return app;
    }

    public static int BoundPort(WebApplication app) =>
        new Uri(app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First()).Port;

    public static (int Status, string Message)? Problem(Exception error) => error switch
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

    public static async Task<JsonObject> ReadObjectAsync(HttpContext context)
    {
        if (context.Request.ContentLength is 0)
        {
            return new JsonObject();
        }
        var node = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        return node as JsonObject ?? throw new HttpProblem(400, "Body must be a JSON object");
    }

    public static string ErrorJson((int Status, string Message) problem) =>
        new JsonObject { ["error"] = new JsonObject { ["message"] = problem.Message, ["code"] = problem.Status } }.ToJsonString();

    public static Task WriteJson(HttpContext context, int status, object value)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(JsonSerializer.Serialize(value, value.GetType(), Json));
    }

    static async Task HandleAsync(HttpContext context, byte[] expected, Func<HttpContext, Task> route)
    {
        try
        {
            var given = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
            if (!CryptographicOperations.FixedTimeEquals(given, expected))
            {
                throw new HttpProblem(401, "Missing or wrong bearer token");
            }
            await route(context);
        }
        catch (Exception error) when (!context.Response.HasStarted && Problem(error) is { } problem)
        {
            context.Response.StatusCode = problem.Status;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(ErrorJson(problem));
        }
        catch (Exception) when (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested)
        {
            context.Abort();
        }
    }
}
