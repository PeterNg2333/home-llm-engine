using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeLlm.Core.Config;

sealed class Soak(HomeConfig config, TimeSpan duration, TimeSpan pause, int workers, int seed)
{
    static readonly string[] Questions =
    [
        "Explain what a KV cache is in two sentences.",
        "List three uses for a Raspberry Pi at home.",
        "Write a haiku about a quiet server room.",
        "What is the difference between TCP and UDP? Keep it short.",
        "Give one tip for writing readable C# code.",
        "Summarise the plot of a heist story in one paragraph.",
        "Convert 72 degrees Fahrenheit to Celsius and show the formula.",
        "Name four planets and one fact about each.",
    ];

    static readonly string[] Cities = ["Hong Kong", "Taipei", "Tokyo", "London", "Toronto", "Sydney"];

    readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(15) };
    readonly string key = config.Secret("api_key");
    readonly Lock gate = new();
    readonly Dictionary<string, int> outcomes = [];
    int sequence;

    public async Task<int> RunAsync(CancellationToken cancel)
    {
        var deadline = DateTime.UtcNow + duration;
        Console.WriteLine($"Soak until {DateTime.Now + duration:yyyy-MM-dd HH:mm}, {workers} worker(s), pause ~{pause.TotalSeconds:0} s. Ctrl+C to stop.");
        Console.WriteLine($"Server-side records: {config.DatabasePath}");
        var tasks = Enumerable.Range(0, workers).Select(i => WorkAsync(new Random(seed + i), deadline, cancel)).ToList();
        await Task.WhenAll(tasks);
        Console.WriteLine();
        Console.WriteLine("Outcomes: " + string.Join(", ", outcomes.OrderBy(o => o.Key, StringComparer.Ordinal).Select(o => $"{o.Key} {o.Value}")));
        Console.WriteLine("Run `homellm report` for the full picture.");
        return outcomes.Keys.Any(k => !k.EndsWith(" 200", StringComparison.Ordinal)) ? 2 : 0;
    }

    async Task WorkAsync(Random random, DateTime deadline, CancellationToken cancel)
    {
        while (DateTime.UtcNow < deadline && !cancel.IsCancellationRequested)
        {
            var roll = random.NextDouble();
            var (name, work) = roll switch
            {
                < 0.35 => ("call", (Func<Random, CancellationToken, Task<string>>)CallAsync),
                < 0.65 => ("call/session", SessionCallAsync),
                _ => ("agent/stream", AgentAsync),
            };
            var started = Stopwatch.GetTimestamp();
            string outcome;
            var wait = pause * (0.5 + random.NextDouble());
            try
            {
                outcome = await work(random, cancel);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                return;
            }
            catch (SoakHttpException error)
            {
                outcome = $"{(int)error.Status}: {Short(error.Message)}";
                if (error.Status is HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests)
                {
                    wait = TimeSpan.FromSeconds(15);
                }
            }
            catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException or JsonException)
            {
                outcome = $"unreachable: {Short(error.Message)}";
                wait = TimeSpan.FromSeconds(30);
            }
            var seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
            lock (gate)
            {
                var status = outcome.Split(':')[0].Split(' ')[0];
                var bucket = $"{name} {status}";
                outcomes[bucket] = outcomes.GetValueOrDefault(bucket) + 1;
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} #{++sequence,-5} {name,-13} {seconds,6:0.0} s  {outcome}");
            }
            try
            {
                await Task.Delay(wait, cancel);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    async Task<string> CallAsync(Random random, CancellationToken cancel)
    {
        var body = new JsonObject
        {
            ["prompt"] = Questions[random.Next(Questions.Length)],
            ["max_tokens"] = random.Next(64, 384),
        };
        var result = await PostAsync("/v1/call", body, null, cancel);
        return $"200 {result?["usage"]?["completion_tokens"]} tok, {result?["timings"]?["predicted_per_second"]?.GetValue<double>():0.0} tok/s";
    }

    async Task<string> SessionCallAsync(Random random, CancellationToken cancel)
    {
        var index = random.Next(3);
        var body = new JsonObject
        {
            ["system"] = Document(index),
            ["prompt"] = $"Using only the notes above, answer: {Questions[random.Next(Questions.Length)]}",
            ["max_tokens"] = 192,
            ["session_id"] = $"soak-notes-{index}",
        };
        var result = await PostAsync("/v1/call", body, null, cancel);
        return $"200 cache {result?["cache"]}, prompt {result?["timings"]?["prompt_ms"]?.GetValue<double>():0} ms";
    }

    async Task<string> AgentAsync(Random random, CancellationToken cancel)
    {
        var session = $"soak-agent-{random.Next(2)}";
        var city = Cities[random.Next(Cities.Length)];
        var tools = new JsonArray(new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = "get_weather",
                ["description"] = "Current weather for a city",
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject { ["city"] = new JsonObject { ["type"] = "string" } },
                    ["required"] = new JsonArray("city"),
                },
            },
        });
        var messages = new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = "You are a helpful assistant. Use tools when they help." },
            new JsonObject { ["role"] = "user", ["content"] = $"What is the weather in {city} right now? Use the tool." });
        var first = await StreamAsync(messages, tools, session, cancel);
        if (first.Call is not { } call)
        {
            return $"200 no tool call, {first.Chunks} chunks";
        }
        messages.Add(new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = first.Text,
            ["tool_calls"] = new JsonArray(new JsonObject
            {
                ["id"] = call.Id,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = call.Arguments },
            }),
        });
        messages.Add(new JsonObject
        {
            ["role"] = "tool",
            ["tool_call_id"] = call.Id,
            ["content"] = $"{{\"city\":\"{city}\",\"tempC\":{random.Next(5, 33)},\"sky\":\"partly cloudy\"}}",
        });
        var second = await StreamAsync(messages, tools, session, cancel);
        return $"200 tool {call.Name}, answer {second.Text.Length} chars, {first.Chunks + second.Chunks} chunks";
    }

    async Task<StreamResult> StreamAsync(JsonArray messages, JsonArray tools, string session, CancellationToken cancel)
    {
        var body = new JsonObject
        {
            ["messages"] = messages.DeepClone(),
            ["tools"] = tools.DeepClone(),
            ["stream"] = true,
            ["max_tokens"] = 256,
        };
        using var request = Request("/v1/chat/completions", body, session);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        await EnsureAsync(response, cancel);
        await using var stream = await response.Content.ReadAsStreamAsync(cancel);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = new StringBuilder();
        string? id = null, name = null;
        var arguments = new StringBuilder();
        var chunks = 0;
        while (await reader.ReadLineAsync(cancel) is { } line)
        {
            if (!line.StartsWith("data: {", StringComparison.Ordinal))
            {
                continue;
            }
            chunks++;
            var delta = JsonNode.Parse(line["data: ".Length..])?["choices"]?[0]?["delta"];
            if (delta?["content"] is JsonValue content && content.TryGetValue<string>(out var piece))
            {
                text.Append(piece);
            }
            if (delta?["tool_calls"]?[0] is { } call)
            {
                id ??= call["id"]?.GetValue<string>();
                name ??= call["function"]?["name"]?.GetValue<string>();
                arguments.Append(call["function"]?["arguments"]?.GetValue<string>());
            }
        }
        var toolCall = name is null ? null : new ToolCall(id ?? "call_0", name, arguments.ToString());
        return new StreamResult(text.ToString(), toolCall, chunks);
    }

    async Task<JsonNode?> PostAsync(string path, JsonObject body, string? session, CancellationToken cancel)
    {
        using var request = Request(path, body, session);
        using var response = await http.SendAsync(request, cancel);
        await EnsureAsync(response, cancel);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancel));
    }

    HttpRequestMessage Request(string path, JsonObject body, string? session)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{config.App.Gateway.Port}{path}")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (session is not null)
        {
            request.Headers.Add("X-Session-Id", session);
        }
        return request;
    }

    static async Task EnsureAsync(HttpResponseMessage response, CancellationToken cancel)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new SoakHttpException(response.StatusCode, await response.Content.ReadAsStringAsync(cancel));
        }
    }

    static string Document(int index)
    {
        var topic = new[] { "home network", "garden", "kitchen inventory" }[index];
        var notes = new StringBuilder($"Notes about the {topic}. ");
        for (var i = 1; i <= 120; i++)
        {
            notes.Append($"Item {i}: entry {i * (index + 3)} of the {topic} log, checked on day {i % 28 + 1}, status {(i % 3 == 0 ? "ok" : "pending")}. ");
        }
        return notes.ToString();
    }

    static string Short(string message)
    {
        var line = message.ReplaceLineEndings(" ");
        return line.Length > 140 ? line[..140] + "..." : line;
    }

    sealed record ToolCall(string Id, string Name, string Arguments);

    sealed record StreamResult(string Text, ToolCall? Call, int Chunks);

    sealed class SoakHttpException(HttpStatusCode status, string body) : Exception(body)
    {
        public HttpStatusCode Status => status;
    }
}
