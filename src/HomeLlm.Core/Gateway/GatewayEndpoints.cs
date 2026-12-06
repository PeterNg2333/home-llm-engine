using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeLlm.Core.Engine;
using HomeLlm.Core.Records;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace HomeLlm.Core.Gateway;

sealed class GatewayEndpoints(EngineHost engine, RecordStore records, TimeSpan keepAlive)
{
    public async Task RouteAsync(HttpContext context)
    {
        switch ((context.Request.Method, context.Request.Path.Value))
        {
            case ("GET", "/health"):
                await HttpHost.WriteJson(context, 200, new { state = engine.State, profile = engine.Profile });
                break;
            case ("GET", "/v1/models"):
                await HttpHost.WriteJson(context, 200, await engine.GetAsync("/v1/models", context.RequestAborted) ?? new JsonObject());
                break;
            case ("POST", "/v1/chat/completions"):
                await RecordAsync(context, "chat", ChatAsync);
                break;
            case ("POST", "/v1/call"):
                await RecordAsync(context, "call", CallAsync);
                break;
            default:
                throw new HttpProblem(404, "Unknown endpoint");
        }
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

    async Task ChatAsync(HttpContext context, RequestRecord record)
    {
        var body = await HttpHost.ReadObjectAsync(context);
        var session = TakeSession(context, body, record);
        Prepare(body);
        var stream = body["stream"]?.GetValueKind() == JsonValueKind.True;
        record.Stream = stream;
        record.Tools = body["tools"] is JsonArray { Count: > 0 };
        if (!stream)
        {
            await RespondJsonAsync(context, record, engine.UseSlotAsync(session, async slot =>
            {
                record.WaitMs = Math.Round(slot.Waited.TotalMilliseconds);
                record.Cache = slot.Cache;
                using var upstream = await slot.Client.SendAsync(HttpMethod.Post, "/v1/chat/completions", body, slot.Token);
                var text = await upstream.Content.ReadAsStringAsync(slot.Token);
                RecordResult(record, Parse(text));
                return text;
            }, context.RequestAborted));
            return;
        }
        await engine.UseSlotAsync(session, async slot =>
        {
            record.WaitMs = Math.Round(slot.Waited.TotalMilliseconds);
            record.Cache = slot.Cache;
            using var upstream = await slot.Client.SendAsync(HttpMethod.Post, "/v1/chat/completions", body, slot.Token, stream: true);
            context.Response.StatusCode = 200;
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await using var source = await upstream.Content.ReadAsStreamAsync(slot.Token);
            using var reader = new StreamReader(source, Encoding.UTF8);
            var began = Stopwatch.GetTimestamp();
            string? final = null;
            while (await reader.ReadLineAsync(slot.Token) is { } line)
            {
                await context.Response.WriteAsync(line + "\n", slot.Token);
                if (line.Length == 0)
                {
                    await context.Response.Body.FlushAsync(slot.Token);
                }
                else if (line.StartsWith("data: {", StringComparison.Ordinal))
                {
                    record.FirstChunkMs ??= Math.Round(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                    if (line.Contains("\"timings\"", StringComparison.Ordinal) || line.Contains("\"usage\"", StringComparison.Ordinal))
                    {
                        final = line;
                    }
                }
            }
            await context.Response.Body.FlushAsync(slot.Token);
            RecordResult(record, final is null ? null : Parse(final["data: ".Length..]));
            return true;
        }, context.RequestAborted);
    }

    async Task CallAsync(HttpContext context, RequestRecord record)
    {
        var request = await HttpHost.ReadObjectAsync(context);
        var session = TakeSession(context, request, record);
        var payload = SingleCall(request);
        Prepare(payload);
        record.Images = request["images"] is JsonArray images ? images.Count : 0;
        await RespondJsonAsync(context, record, engine.UseSlotAsync(session, async slot =>
        {
            record.WaitMs = Math.Round(slot.Waited.TotalMilliseconds);
            record.Cache = slot.Cache;
            var result = await slot.Client.JsonAsync(HttpMethod.Post, "/v1/chat/completions", payload, slot.Token);
            RecordResult(record, result);
            var choice = result?["choices"]?[0];
            var message = choice?["message"];
            return new JsonObject
            {
                ["text"] = message?["content"]?.GetValue<string>() ?? "",
                ["reasoning"] = message?["reasoning_content"]?.GetValue<string>() ?? "",
                ["finish_reason"] = choice?["finish_reason"]?.DeepClone(),
                ["usage"] = result?["usage"]?.DeepClone(),
                ["timings"] = result?["timings"]?.DeepClone(),
                ["cache"] = record.Cache,
            }.ToJsonString();
        }, context.RequestAborted));
    }

    async Task RespondJsonAsync(HttpContext context, RequestRecord record, Task<string> body)
    {
        var response = context.Response;
        while (await Task.WhenAny(body, Task.Delay(keepAlive, context.RequestAborted)) != body)
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            StartJson(response);
            await response.WriteAsync(" ", context.RequestAborted);
            await response.Body.FlushAsync(context.RequestAborted);
        }
        string text;
        try
        {
            text = await body;
        }
        catch (Exception error) when (response.HasStarted && HttpHost.Problem(error) is { } problem)
        {
            record.Status = problem.Status;
            record.Error = Truncate(error.Message);
            text = HttpHost.ErrorJson(problem);
        }
        StartJson(response);
        await response.WriteAsync(text, context.RequestAborted);
    }

    static void StartJson(HttpResponse response)
    {
        if (!response.HasStarted)
        {
            response.ContentType = "application/json";
        }
    }

    async Task RecordAsync(HttpContext context, string endpoint, Func<HttpContext, RequestRecord, Task> handler)
    {
        var record = new RequestRecord { Endpoint = endpoint };
        var began = Stopwatch.GetTimestamp();
        try
        {
            await handler(context, record);
            if (record.Status == 0)
            {
                record.Status = 200;
            }
        }
        catch (Exception error)
        {
            record.Status = context.RequestAborted.IsCancellationRequested ? 499 : HttpHost.Problem(error)?.Status ?? 500;
            record.Error = Truncate(error.Message);
            throw;
        }
        finally
        {
            record.TotalMs = Math.Round(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            records.Request(record);
        }
    }

    static string Truncate(string message) => message.Length > 300 ? message[..300] : message;

    static void RecordResult(RequestRecord record, JsonNode? result)
    {
        var usage = result?["usage"];
        var timings = result?["timings"];
        record.PromptTokens = (int?)Number(usage?["prompt_tokens"]);
        record.CompletionTokens = (int?)Number(usage?["completion_tokens"]);
        record.CachedTokens = (int?)Number(timings?["cache_n"]);
        record.PromptMs = Number(timings?["prompt_ms"]);
        record.PredictedMs = Number(timings?["predicted_ms"]);
        record.GenTps = Number(timings?["predicted_per_second"]);
        record.Finish = result?["choices"]?[0]?["finish_reason"] is JsonValue finish && finish.TryGetValue<string>(out var reason) ? reason : null;
    }

    static double? Number(JsonNode? value) =>
        value is JsonValue number && number.TryGetValue<double>(out var parsed) ? Math.Round(parsed, 1) : null;

    static JsonNode? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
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

    static string? TakeSession(HttpContext context, JsonObject body, RequestRecord record)
    {
        var node = body["session_id"];
        body.Remove("session_id");
        var value = node is null
            ? context.Request.Headers["X-Session-Id"].FirstOrDefault()
            : node.GetValueKind() == JsonValueKind.String
                ? node.GetValue<string>()
                : throw new HttpProblem(400, "session_id must be a string");
        if (value is { Length: > 200 })
        {
            throw new HttpProblem(400, "session_id must be at most 200 characters");
        }
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        record.Session = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8];
        return value;
    }
}
