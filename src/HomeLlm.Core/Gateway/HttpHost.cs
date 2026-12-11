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

public sealed record ApiError(int Status, string Message, string Type, string? Code = null);

static class HttpHost
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static WebApplication Build(int port, long maxBody, string token, Func<HttpContext, Task> route,
        Func<HttpContext, string?>? tokenForRequest = null)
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
        app.Run(context => HandleAsync(context, tokenForRequest is null ? token : tokenForRequest(context), route));
        return app;
    }

    public static int BoundPort(WebApplication app) =>
        new Uri(app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First()).Port;

    public static ApiError? Problem(Exception error) => error switch
    {
        HttpProblem problem => Error(problem.Status, problem.Message),
        BadHttpRequestException bad => Error(bad.StatusCode, bad.Message),
        BusyException => Error(429, error.Message),
        NotReadyException => Error(503, error.Message),
        ModelControlConflictException => Error(409, error.Message),
        LlamaException llama => Upstream(llama.Status, llama.Body),
        HttpRequestException => Error(502, "Engine unreachable: " + error.Message),
        JsonException or ArgumentException or InvalidOperationException or InvalidDataException => Error(400, error.Message),
        _ => null,
    };

    static ApiError Error(int status, string message) => new(status, message, status switch
    {
        401 => "authentication_error",
        403 => "permission_error",
        429 => "rate_limit_error",
        >= 500 => "server_error",
        _ => "invalid_request_error",
    });

    internal static ApiError Upstream(int status, string body)
    {
        JsonObject? error;
        try
        {
            error = JsonNode.Parse(body)?["error"] as JsonObject;
        }
        catch (JsonException)
        {
            error = null;
        }
        if (error?["message"] is not JsonValue messageNode || !messageNode.TryGetValue<string>(out var message))
        {
            return Error(status, body);
        }
        var type = error["type"] is JsonValue typeNode && typeNode.TryGetValue<string>(out var value) ? value : null;
        if (type == "exceed_context_size_error")
        {
            return new(400,
                $"This model's maximum context length is {error["n_ctx"]} tokens. However, your messages resulted in {error["n_prompt_tokens"]} tokens. Please reduce the length of the messages. ({message})",
                "invalid_request_error",
                "context_length_exceeded");
        }
        return type is null ? Error(status, message) : new(status, message, type);
    }

    public static async Task<JsonObject> ReadObjectAsync(HttpContext context)
    {
        if (context.Request.ContentLength is 0)
        {
            return new JsonObject();
        }
        var node = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        return node as JsonObject ?? throw new HttpProblem(400, "Body must be a JSON object");
    }

    public static string ErrorJson(ApiError problem) =>
        new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["message"] = problem.Message,
                ["type"] = problem.Type,
                ["param"] = null,
                ["code"] = problem.Code is { } code ? JsonValue.Create(code) : JsonValue.Create(problem.Status),
            },
        }.ToJsonString();

    public static Task WriteJson(HttpContext context, int status, object value)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(JsonSerializer.Serialize(value, value.GetType(), Json));
    }

    static async Task HandleAsync(HttpContext context, string? token, Func<HttpContext, Task> route)
    {
        try
        {
            if (token is not null && !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()), Encoding.UTF8.GetBytes("Bearer " + token)))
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
