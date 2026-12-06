using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeLlm.App;

sealed class ChatProxy(Func<string> baseUrl, string apiKey, Action<object> post) : IDisposable
{
    readonly HttpClient http = new() { Timeout = Timeout.InfiniteTimeSpan };
    readonly Dictionary<string, CancellationTokenSource> running = [];

    public async Task SendAsync(string id, JsonObject body)
    {
        using var cancel = new CancellationTokenSource();
        running[id] = cancel;
        body["stream"] = true;
        body["stream_options"] = new JsonObject { ["include_usage"] = true };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl() + "/chat/completions")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
            if (!response.IsSuccessStatusCode)
            {
                var text = await response.Content.ReadAsStringAsync(cancel.Token);
                post(new { type = "chatError", id, error = ErrorMessage(text) ?? $"HTTP {(int)response.StatusCode}" });
                return;
            }
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancel.Token), Encoding.UTF8);
            JsonNode? usage = null;
            JsonNode? timings = null;
            while (await reader.ReadLineAsync(cancel.Token) is { } line)
            {
                if (!line.StartsWith("data: {", StringComparison.Ordinal))
                {
                    continue;
                }
                var chunk = JsonNode.Parse(line["data: ".Length..]);
                if (chunk?["error"] is not null)
                {
                    post(new { type = "chatError", id, error = ErrorMessage(chunk.ToJsonString()) ?? "Request failed while waiting for the model" });
                    return;
                }
                var delta = chunk?["choices"] is JsonArray { Count: > 0 } choices ? choices[0]?["delta"] : null;
                var text = Text(delta?["content"]);
                var reasoning = Text(delta?["reasoning_content"]);
                if (text is { Length: > 0 } || reasoning is { Length: > 0 })
                {
                    post(new { type = "chatDelta", id, text, reasoning });
                }
                usage = chunk?["usage"] ?? usage;
                timings = chunk?["timings"] ?? timings;
            }
            post(new { type = "chatDone", id, usage, timings });
        }
        catch (OperationCanceledException)
        {
            post(new { type = "chatDone", id, stopped = true });
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidOperationException or ArgumentException)
        {
            post(new { type = "chatError", id, error = error.Message });
        }
        finally
        {
            running.Remove(id);
        }
    }

    public void Stop(string id)
    {
        if (running.TryGetValue(id, out var cancel))
        {
            cancel.Cancel();
        }
    }

    public void Dispose()
    {
        foreach (var cancel in running.Values)
        {
            cancel.Cancel();
        }
        http.Dispose();
    }

    static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    static string? ErrorMessage(string body)
    {
        try
        {
            return Text(JsonNode.Parse(body)?["error"]?["message"]);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
