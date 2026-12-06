using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeLlm.Core.Config;
using HomeLlm.Core.Engine;
using HomeLlm.Core.Records;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace HomeLlm.Core.Gateway;

sealed class GatewayEndpoints(HomeConfig config, EngineHost engine, ModelScheduler scheduler, RecordStore records, UsageStore usage, TrafficMeter traffic, TimeSpan keepAlive)
{
    static readonly string[] SupportedParameters =
    [
        "max_tokens",
        "temperature",
        "top_p",
        "top_k",
        "stop",
        "stream",
        "stream_options",
        "tools",
        "tool_choice",
        "response_format",
        "seed",
        "frequency_penalty",
        "presence_penalty",
        "reasoning_effort",
        "reasoning",
    ];

    public async Task RouteAsync(HttpContext context)
    {
        var method = context.Request.Method;
        var path = context.Request.Path.Value ?? "";
        switch ((method, path))
        {
            case ("GET", "/health"):
                await HttpHost.WriteJson(context, 200, new { state = engine.State, profile = engine.Profile });
                break;
            case ("GET", "/v1/models"):
                await ModelsAsync(context);
                break;
            case ("GET", "/v1/usage"):
                await UsageAsync(context);
                break;
            case ("GET", "/v1/key"):
                await KeyAsync(context);
                break;
            case ("POST", "/v1/chat/completions"):
                await RecordAsync(context, "chat", ChatAsync);
                break;
            case ("POST", "/v1/call"):
                await RecordAsync(context, "call", CallAsync);
                break;
            default:
                if (method == "GET" && path.StartsWith("/v1/models/", StringComparison.Ordinal) && path.Length > "/v1/models/".Length)
                {
                    await ModelAsync(context, Uri.UnescapeDataString(path["/v1/models/".Length..]));
                    break;
                }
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
            ["model"] = request["model"]?.DeepClone(),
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

    Task ModelsAsync(HttpContext context)
    {
        var query = context.Request.Query;
        var loadedFilter = OptionalBool(query, "loaded");
        var downloadedFilter = OptionalBool(query, "downloaded");
        var includeText = MatchesOutputModalities(query["output_modalities"].FirstOrDefault());

        var data = new JsonArray();
        if (includeText)
        {
            foreach (var profile in config.Profiles.OrderBy(p => p.Reference, StringComparer.Ordinal))
            {
                var loaded = IsLoaded(profile);
                var downloaded = !config.MissingFiles(profile).Any();
                if (loadedFilter is { } wantLoaded && loaded != wantLoaded)
                {
                    continue;
                }
                if (downloadedFilter is { } wantDownloaded && downloaded != wantDownloaded)
                {
                    continue;
                }
                data.Add(ModelObject(profile, loaded, downloaded));
            }
        }

        return HttpHost.WriteJson(context, 200, new JsonObject
        {
            ["object"] = "list",
            ["data"] = data,
        });
    }

    Task ModelAsync(HttpContext context, string id)
    {
        var profile = config.Profiles.FirstOrDefault(p => string.Equals(p.Reference, id, StringComparison.Ordinal))
            ?? throw new HttpProblem(404, $"Unknown model '{id}'");
        return HttpHost.WriteJson(context, 200, ModelObject(profile, IsLoaded(profile), !config.MissingFiles(profile).Any()));
    }

    Task UsageAsync(HttpContext context)
    {
        var query = context.Request.Query;
        var startTime = OptionalUnixSeconds(query, "start_time");
        var endTime = OptionalUnixSeconds(query, "end_time");
        if (startTime is { } s && endTime is { } e && e < s)
        {
            throw new HttpProblem(400, "end_time must be greater than or equal to start_time");
        }
        var modelFilter = query["model"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(modelFilter))
        {
            modelFilter = null;
        }

        var summary = usage.Summarize(startTime, endTime, modelFilter);
        var models = new JsonArray();
        foreach (var item in summary.Models)
        {
            var spec = LookupModel(item.Model);
            var pricing = spec?.Pricing ?? new ModelPricing();
            models.Add(new JsonObject
            {
                ["object"] = "model_usage",
                ["model"] = item.Model,
                ["canonical_slug"] = spec?.CanonicalSlug ?? item.Model,
                ["requests"] = item.Requests,
                ["prompt_tokens"] = item.PromptTokens,
                ["prompt_tokens_details"] = new JsonObject
                {
                    ["cached_tokens"] = item.CachedTokens,
                    ["uncached_tokens"] = item.UncachedTokens,
                },
                ["completion_tokens"] = item.CompletionTokens,
                ["total_tokens"] = item.TotalTokens,
                ["cached_tokens"] = item.CachedTokens,
                ["cache_hit_ratio"] = item.CacheHitRatio,
                ["cost"] = item.TotalCost,
                ["cost_details"] = new JsonObject
                {
                    ["prompt_cost"] = item.PromptCost,
                    ["cached_prompt_cost"] = item.CachedPromptCost,
                    ["completion_cost"] = item.CompletionCost,
                    ["cache_savings"] = item.CacheSavings,
                },
                ["pricing"] = PricingObject(pricing),
            });
        }

        var response = new JsonObject
        {
            ["object"] = "usage",
            ["unlimited"] = true,
            ["currency"] = "USD",
            ["limit"] = null,
            ["limit_remaining"] = null,
            ["limit_reset"] = null,
            ["is_free_tier"] = false,
            ["start_time"] = startTime,
            ["end_time"] = endTime,
            ["usage"] = summary.TotalCost,
            ["usage_daily"] = summary.UsageDaily,
            ["usage_weekly"] = summary.UsageWeekly,
            ["usage_monthly"] = summary.UsageMonthly,
            ["requests"] = summary.Requests,
            ["prompt_tokens"] = summary.PromptTokens,
            ["prompt_tokens_details"] = new JsonObject
            {
                ["cached_tokens"] = summary.CachedTokens,
                ["uncached_tokens"] = summary.UncachedTokens,
            },
            ["completion_tokens"] = summary.CompletionTokens,
            ["total_tokens"] = summary.TotalTokens,
            ["cached_tokens"] = summary.CachedTokens,
            ["cache_hit_ratio"] = summary.CacheHitRatio,
            ["cost"] = summary.TotalCost,
            ["cost_details"] = new JsonObject
            {
                ["prompt_cost"] = summary.PromptCost,
                ["cached_prompt_cost"] = summary.CachedPromptCost,
                ["completion_cost"] = summary.CompletionCost,
                ["cache_savings"] = summary.CacheSavings,
            },
            ["data"] = models,
        };

        return HttpHost.WriteJson(context, 200, response);
    }

    Task KeyAsync(HttpContext context)
    {
        var summary = usage.Summarize();
        return HttpHost.WriteJson(context, 200, new JsonObject
        {
            ["data"] = new JsonObject
            {
                ["label"] = "home-llm",
                ["usage"] = summary.TotalCost,
                ["usage_daily"] = summary.UsageDaily,
                ["usage_weekly"] = summary.UsageWeekly,
                ["usage_monthly"] = summary.UsageMonthly,
                ["limit"] = null,
                ["limit_remaining"] = null,
                ["limit_reset"] = null,
                ["is_free_tier"] = false,
            },
        });
    }

    JsonObject ModelObject(ProfileRef profile, bool loaded, bool downloaded)
    {
        var model = profile.Model;
        var inputModalities = profile.Spec.Vision
            ? new JsonArray("text", "image")
            : new JsonArray("text");
        var parameters = new JsonArray();
        foreach (var parameter in SupportedParameters)
        {
            parameters.Add(parameter);
        }

        return new JsonObject
        {
            ["id"] = profile.Reference,
            ["object"] = "model",
            ["created"] = model.Created,
            ["owned_by"] = string.IsNullOrWhiteSpace(model.OwnedBy) ? "home-llm" : model.OwnedBy,
            ["canonical_slug"] = string.IsNullOrWhiteSpace(model.CanonicalSlug) ? profile.Reference : model.CanonicalSlug,
            ["name"] = $"{model.Name} ({profile.Name})",
            ["description"] = profile.Spec.Description,
            ["context_length"] = profile.Spec.Context,
            ["architecture"] = new JsonObject
            {
                ["modality"] = profile.Spec.Vision ? "text+image->text" : "text->text",
                ["input_modalities"] = inputModalities,
                ["output_modalities"] = new JsonArray("text"),
                ["tokenizer"] = string.IsNullOrWhiteSpace(model.Tokenizer) ? "Other" : model.Tokenizer,
                ["instruct_type"] = null,
            },
            ["pricing"] = PricingObject(model.Pricing),
            ["top_provider"] = new JsonObject
            {
                ["context_length"] = profile.Spec.Context,
                ["max_completion_tokens"] = null,
                ["is_moderated"] = false,
            },
            ["per_request_limits"] = null,
            ["supported_parameters"] = parameters,
            ["local"] = new JsonObject
            {
                ["model_id"] = model.Id,
                ["profile"] = profile.Name,
                ["loaded"] = loaded,
                ["downloaded"] = downloaded,
                ["kv_cache"] = profile.Spec.KvCache,
            },
        };
    }

    static JsonObject PricingObject(ModelPricing pricing) => new()
    {
        ["prompt"] = ModelPricing.FormatPerToken(pricing.PromptPerToken),
        ["completion"] = ModelPricing.FormatPerToken(pricing.CompletionPerToken),
        ["input_cache_read"] = ModelPricing.FormatPerToken(pricing.CachedPromptPerToken),
        ["request"] = "0",
        ["image"] = "0",
    };

    bool IsLoaded(ProfileRef profile) =>
        engine.State == EngineState.Ready && string.Equals(engine.Profile, profile.Reference, StringComparison.Ordinal);

    ModelSpec? LookupModel(string reference)
    {
        var id = reference.Split('/', 2)[0];
        return config.Models.TryGetValue(id, out var model) ? model : null;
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
            await RespondJsonAsync(context, record, ScheduledAsync(body, session, async slot =>
            {
                record.WaitMs = Math.Round(slot.Waited.TotalMilliseconds);
                record.Cache = slot.Cache;
                ApplyReasoning(body, slot.Profile);
                using var upstream = await slot.Client.SendAsync(HttpMethod.Post, "/v1/chat/completions", body, slot.Token);
                var text = await upstream.Content.ReadAsStringAsync(slot.Token);
                var parsed = Parse(text);
                var cost = RecordUsage(record, slot.Profile, "chat", parsed?["usage"], parsed?["timings"], parsed);
                if (parsed is JsonObject root)
                {
                    root["model"] = slot.Profile;
                    if (cost is { } tokenCost && (record.PromptTokens is not null || record.CompletionTokens is not null))
                        EnrichUsageObject(root, record, tokenCost);
                    return root.ToJsonString();
                }
                return text;
            }, context.RequestAborted));
            return;
        }
        body["timings_per_token"] = true;
        await ScheduledStreamAsync(context, record, body, session, async slot =>
        {
            record.WaitMs = Math.Round(slot.Waited.TotalMilliseconds);
            record.Cache = slot.Cache;
            ApplyReasoning(body, slot.Profile);
            using var upstream = await slot.Client.SendAsync(HttpMethod.Post, "/v1/chat/completions", body, slot.Token, stream: true);
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = 200;
                context.Response.ContentType = "text/event-stream";
                context.Response.Headers.CacheControl = "no-cache";
                context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            }
            await using var source = await upstream.Content.ReadAsStreamAsync(slot.Token);
            using var reader = new StreamReader(source, Encoding.UTF8);
            var began = Stopwatch.GetTimestamp();
            string? usageLine = null;
            string? timingsLine = null;
            string? finishLine = null;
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
                    if (line.Contains("\"usage\"", StringComparison.Ordinal))
                    {
                        usageLine = line;
                    }
                    if (line.Contains("\"timings\"", StringComparison.Ordinal))
                    {
                        timingsLine = line;
                        if (IntNumber(ParseDataLine(line)?["timings"]?["predicted_n"]) is { } totalTokens)
                        {
                            traffic.Generated(record, totalTokens);
                        }
                    }
                    if (line.Contains("\"finish_reason\"", StringComparison.Ordinal)
                        && !line.Contains("\"finish_reason\":null", StringComparison.Ordinal)
                        && !line.Contains("\"finish_reason\": null", StringComparison.Ordinal))
                    {
                        finishLine = line;
                    }
                }
            }
            await context.Response.Body.FlushAsync(slot.Token);
            var usageNode = ParseDataLine(usageLine);
            var timingsNode = timingsLine == usageLine ? usageNode : ParseDataLine(timingsLine);
            var finishNode = finishLine == usageLine
                ? usageNode
                : finishLine == timingsLine
                    ? timingsNode
                    : ParseDataLine(finishLine);
            RecordUsage(record, slot.Profile, "chat", usageNode?["usage"], timingsNode?["timings"], finishNode ?? usageNode ?? timingsNode);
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
        await RespondJsonAsync(context, record, ScheduledAsync(payload, session, async slot =>
        {
            record.WaitMs = Math.Round(slot.Waited.TotalMilliseconds);
            record.Cache = slot.Cache;
            ApplyReasoning(payload, slot.Profile);
            var result = await slot.Client.JsonAsync(HttpMethod.Post, "/v1/chat/completions", payload, slot.Token);
            var cost = RecordUsage(record, slot.Profile, "call", result?["usage"], result?["timings"], result);
            var choice = result?["choices"]?[0];
            var message = choice?["message"];
            var response = new JsonObject
            {
                ["model"] = slot.Profile,
                ["text"] = message?["content"]?.GetValue<string>() ?? "",
                ["reasoning"] = message?["reasoning_content"]?.GetValue<string>() ?? "",
                ["finish_reason"] = choice?["finish_reason"]?.DeepClone(),
                ["usage"] = result?["usage"]?.DeepClone(),
                ["timings"] = result?["timings"]?.DeepClone(),
                ["cache"] = record.Cache,
            };
            if (cost is { } tokenCost && (record.PromptTokens is not null || record.CompletionTokens is not null))
            {
                EnrichUsageObject(response, record, tokenCost);
            }
            return response.ToJsonString();
        }, context.RequestAborted));
    }

    Task<T> ScheduledAsync<T>(JsonObject body, string? session, Func<SlotContext, Task<T>> work, CancellationToken ct) =>
        scheduler.RunAsync(body["model"]?.GetValue<string>(), (profile, waited, token) =>
        {
            body["model"] = profile;
            return engine.UseSlotAsync(session, slot => work(slot with { Waited = waited + slot.Waited }), token);
        }, ct);

    async Task ScheduledStreamAsync(HttpContext context, RequestRecord record, JsonObject body, string? session, Func<SlotContext, Task<bool>> work, CancellationToken ct)
    {
        using var writing = new SemaphoreSlim(1, 1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = ScheduledAsync(body, session, async slot =>
        {
            await writing.WaitAsync(ct);
            try { started.TrySetResult(); return await work(slot); }
            finally { writing.Release(); }
        }, ct);
        try
        {
            while (!started.Task.IsCompleted && !operation.IsCompleted)
            {
                if (await Task.WhenAny(operation, started.Task, Task.Delay(keepAlive, ct)) != operation && !started.Task.IsCompleted)
                {
                    await writing.WaitAsync(ct);
                    try
                    {
                        if (!started.Task.IsCompleted && !operation.IsCompleted)
                        {
                            context.Response.ContentType = "text/event-stream";
                            context.Response.Headers.CacheControl = "no-cache";
                            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                            await context.Response.WriteAsync(": waiting for model\n\n", ct);
                            await context.Response.Body.FlushAsync(ct);
                        }
                    }
                    finally { writing.Release(); }
                }
            }
            await operation;
        }
        catch (Exception error) when (context.Response.HasStarted && !ct.IsCancellationRequested && HttpHost.Problem(error) is { } problem)
        {
            record.Status = problem.Status;
            record.Error = Truncate(error.Message);
            await context.Response.WriteAsync("data: " + HttpHost.ErrorJson(problem) + "\n\ndata: [DONE]\n\n", ct);
            await context.Response.Body.FlushAsync(ct);
        }
        finally
        {
            try { await operation; }
            catch { }
        }
    }

    TokenCost? RecordUsage(
        RequestRecord record,
        string? profile,
        string endpoint,
        JsonNode? usageNode,
        JsonNode? timingsNode,
        JsonNode? rootNode)
    {
        var (promptTokens, cachedTokens, completionTokens) = ExtractTokens(usageNode, timingsNode);
        record.PromptTokens = promptTokens;
        record.CompletionTokens = completionTokens;
        record.CachedTokens = cachedTokens;
        record.PromptMs = Number(timingsNode?["prompt_ms"]);
        record.PredictedMs = Number(timingsNode?["predicted_ms"]);
        record.GenTps = Number(timingsNode?["predicted_per_second"]);
        record.Finish = rootNode?["choices"]?[0]?["finish_reason"] is JsonValue finish && finish.TryGetValue<string>(out var reason)
            ? reason
            : null;

        var model = string.IsNullOrWhiteSpace(profile) ? engine.Profile ?? "unknown" : profile;
        var pricing = LookupModel(model)?.Pricing ?? new ModelPricing();
        var cost = UsageStore.CalculateCost(pricing, promptTokens ?? 0, cachedTokens ?? 0, completionTokens ?? 0);
        usage.Record(new UsageEntry(
            DateTimeOffset.UtcNow,
            model,
            endpoint,
            promptTokens ?? 0,
            cachedTokens ?? 0,
            completionTokens ?? 0,
            cost));
        return cost;
    }

    static (int? PromptTokens, int? CachedTokens, int? CompletionTokens) ExtractTokens(JsonNode? usageNode, JsonNode? timingsNode)
    {
        var usagePrompt = IntNumber(usageNode?["prompt_tokens"]);
        var usageCached = IntNumber(usageNode?["prompt_tokens_details"]?["cached_tokens"]);
        var usageCompletion = IntNumber(usageNode?["completion_tokens"]);
        var timingsPromptN = IntNumber(timingsNode?["prompt_n"]);
        var timingsCacheN = IntNumber(timingsNode?["cache_n"]);
        var timingsPredictedN = IntNumber(timingsNode?["predicted_n"]);

        int? cached = usageCached is not null || timingsCacheN is not null
            ? Math.Max(usageCached ?? 0, timingsCacheN ?? 0)
            : null;

        int? prompt;
        if (usagePrompt is { } up)
        {
            prompt = timingsPromptN is { } pn && timingsCacheN is { } cn && cn > 0 && up == pn
                ? pn + cn
                : up;
        }
        else if (timingsPromptN is not null || timingsCacheN is not null)
        {
            prompt = (timingsPromptN ?? 0) + (timingsCacheN ?? 0);
        }
        else
        {
            prompt = null;
        }

        if (prompt is { } p && cached is { } c)
        {
            cached = Math.Clamp(c, 0, Math.Max(0, p));
        }

        var completion = usageCompletion ?? timingsPredictedN;
        return (prompt, cached, completion);
    }

    static void EnrichUsageObject(JsonObject root, RequestRecord record, TokenCost cost)
    {
        if (root["usage"] is not JsonObject usageObj)
        {
            usageObj = new JsonObject();
            root["usage"] = usageObj;
        }
        var promptTokens = Math.Max(0, record.PromptTokens ?? 0);
        var cachedTokens = Math.Clamp(record.CachedTokens ?? 0, 0, promptTokens);
        var completionTokens = Math.Max(0, record.CompletionTokens ?? 0);
        usageObj["prompt_tokens"] = promptTokens;
        usageObj["completion_tokens"] = completionTokens;
        usageObj["total_tokens"] = promptTokens + completionTokens;
        if (usageObj["prompt_tokens_details"] is not JsonObject details)
        {
            details = new JsonObject();
            usageObj["prompt_tokens_details"] = details;
        }
        details["cached_tokens"] = cachedTokens;
        usageObj["cost"] = Math.Round((double)cost.TotalCost, 10);
        usageObj["cost_details"] = new JsonObject
        {
            ["upstream_inference_prompt_cost"] = Math.Round((double)cost.PromptCost, 10),
            ["upstream_inference_cached_prompt_cost"] = Math.Round((double)cost.CachedPromptCost, 10),
            ["upstream_inference_completions_cost"] = Math.Round((double)cost.CompletionCost, 10),
        };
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
            traffic.Complete(record);
        }
    }

    static bool? OptionalBool(IQueryCollection query, string name)
    {
        var raw = query[name].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        return bool.TryParse(raw, out var value)
            ? value
            : throw new HttpProblem(400, $"{name} must be true or false");
    }

    static long? OptionalUnixSeconds(IQueryCollection query, string name)
    {
        var raw = query[name].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 0
            ? value
            : throw new HttpProblem(400, $"{name} must be a non-negative Unix timestamp in seconds");
    }

    static bool MatchesOutputModalities(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("text", StringComparison.OrdinalIgnoreCase)
                || part.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    static string Truncate(string message) => message.Length > 300 ? message[..300] : message;

    static double? Number(JsonNode? value) =>
        value is JsonValue number && number.TryGetValue<double>(out var parsed) ? Math.Round(parsed, 1) : null;

    static int? IntNumber(JsonNode? value) =>
        value is JsonValue number && number.TryGetValue<double>(out var parsed) ? (int)Math.Round(parsed) : null;

    static JsonNode? ParseDataLine(string? line) =>
        line is null || !line.StartsWith("data: ", StringComparison.Ordinal) ? null : Parse(line["data: ".Length..]);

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

    void ApplyReasoning(JsonObject body, string? profile)
    {
        if (profile?.Split('/', 2) is [var id, var name] && config.Models.TryGetValue(id, out var model))
        {
            ApplyReasoning(body, model.ReasoningEfforts, model.Profiles.TryGetValue(name, out var spec) ? spec.Context : 0);
        }
        else
        {
            ApplyReasoning(body, new Dictionary<string, string>(), 0);
        }
    }

    internal static void ApplyReasoning(JsonObject body, IReadOnlyDictionary<string, string> efforts, int context)
    {
        var effort = Text(body, "reasoning_effort") ?? RequestedReasoning(body);
        var requestedBudget = body["reasoning"] is JsonObject reasoning ? Integer(reasoning, "max_tokens") : null;
        body.Remove("reasoning");
        if (effort is null)
        {
            return;
        }
        var thinking = effort is not ("none" or "off");
        if (body["chat_template_kwargs"] is not JsonObject kwargs)
        {
            kwargs = [];
            body["chat_template_kwargs"] = kwargs;
        }
        if (!kwargs.ContainsKey("enable_thinking"))
        {
            kwargs["enable_thinking"] = thinking;
        }
        if (thinking && efforts.TryGetValue(effort, out var level))
        {
            body["reasoning_effort"] = level;
        }
        else
        {
            body.Remove("reasoning_effort");
        }
        if (thinking && !body.ContainsKey("thinking_budget_tokens") && (requestedBudget ?? DefaultBudget(body, context)) is { } budget)
        {
            body["thinking_budget_tokens"] = budget;
        }
    }

    static long? DefaultBudget(JsonObject body, int context)
    {
        var limits = new[] { context > 0 ? context / 2 : (long?)null, Integer(body, "max_tokens") * 3 / 4, Integer(body, "max_completion_tokens") * 3 / 4 }
            .OfType<long>()
            .Where(limit => limit > 0)
            .ToList();
        return limits.Count > 0 ? limits.Min() : null;
    }

    static long? Integer(JsonObject body, string key) =>
        body[key] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    static string? RequestedReasoning(JsonObject body) =>
        body["reasoning"] is not JsonObject reasoning
            ? null
            : reasoning["enabled"]?.GetValueKind() == JsonValueKind.False
                ? "none"
                : Text(reasoning, "effort") ?? "medium";

    void Prepare(JsonObject body)
    {
        body["id_slot"] = 0;
        if (!body.ContainsKey("cache_prompt"))
        {
            body["cache_prompt"] = true;
        }
        if (config.SystemPrompt is not { Length: > 0 } prompt || body["messages"] is not JsonArray messages)
        {
            return;
        }
        if (messages.FirstOrDefault() is JsonObject first && Text(first, "role") == "system")
        {
            if (first["content"] is JsonArray parts)
            {
                parts.Insert(0, new JsonObject { ["type"] = "text", ["text"] = prompt });
                return;
            }
            if (Text(first, "content") is { } content)
            {
                first["content"] = prompt + "\n\n" + content;
                return;
            }
        }
        messages.Insert(0, new JsonObject { ["role"] = "system", ["content"] = prompt });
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
