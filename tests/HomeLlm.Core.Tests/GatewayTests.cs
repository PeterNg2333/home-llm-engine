using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using HomeLlm.Core.Config;
using HomeLlm.Core.Engine;
using HomeLlm.Core.Gateway;
using HomeLlm.Core.KvCache;
using HomeLlm.Core.Records;
using HomeLlm.Core.Tunnel;

namespace HomeLlm.Core.Tests;

public sealed class GatewayTests : IAsyncLifetime
{
    readonly TempDirectory temp = new();
    readonly HttpClient http = new();
    HomeConfig config = null!;
    FakeLlama llama = null!;
    EngineHost engine = null!;
    HomeLlmService service = null!;

    public async Task InitializeAsync()
    {
        config = TestConfig.Create(temp.Path, app =>
        {
            app["gateway"]!["keepAliveSeconds"] = 0.1;
            app["records"]!["enabled"] = true;
        });
        llama = await FakeLlama.StartAsync();
        engine = new EngineHost(config);
        var store = new KvStore(config.KvCacheDir, 1, "test");
        llama.SaveDirectory = store.SessionDirectory;
        engine.Attach(new LlamaClient(new HttpClient(), llama.Url, "key"), store);
        service = await HomeLlmService.StartAsync(config, engine, new TunnelHost(config));
    }

    public async Task DisposeAsync()
    {
        await service.DisposeAsync();
        await llama.DisposeAsync();
        http.Dispose();
        temp.Dispose();
    }

    async Task<HttpResponseMessage> GetAsync(string path, string secret = "api_key", bool admin = false)
    {
        var port = admin ? service.AdminPort : service.GatewayPort;
        var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Secret(secret));
        return await http.SendAsync(request);
    }

    async Task<HttpResponseMessage> PostAsync(string path, JsonObject body, string secret = "api_key", bool admin = false, string? session = null)
    {
        var port = admin ? service.AdminPort : service.GatewayPort;
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}{path}")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Secret(secret));
        if (session is not null)
        {
            request.Headers.Add("X-Session-Id", session);
        }
        return await http.SendAsync(request);
    }

    async Task<string?> CallAsync(string? session)
    {
        var body = new JsonObject { ["prompt"] = "x" };
        if (session is not null)
        {
            body["session_id"] = session;
        }
        using var response = await PostAsync("/v1/call", body);
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())?["cache"]?.GetValue<string>();
    }

    [Fact]
    public async Task WrongKeyIsRejected()
    {
        using var response = await PostAsync("/v1/call", new JsonObject { ["prompt"] = "x" }, secret: "admin_token");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AdminAndEngineRoutesAreNotOnTheGateway()
    {
        using var admin = await PostAsync("/admin/shutdown", new JsonObject());
        using var slots = await PostAsync("/slots/0?action=erase", new JsonObject());
        Assert.Equal(HttpStatusCode.NotFound, admin.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, slots.StatusCode);
        Assert.False(service.ShutdownRequested.IsCancellationRequested);
    }

    [Fact]
    public async Task SingleCallUsesSlotZero()
    {
        Assert.Null(await CallAsync(null));
        Assert.Equal(["chat"], llama.Actions());
        Assert.Equal(0, llama.Calls.Single().Body!["id_slot"]!.GetValue<int>());
    }

    [Fact]
    public async Task SessionIsSavedThenRestoredOnlyAfterAnotherRequest()
    {
        Assert.Equal("new", await CallAsync("a"));
        Assert.Equal("in memory", await CallAsync("a"));
        await CallAsync(null);
        llama.Calls.Clear();
        Assert.Equal("restored", await CallAsync("a"));
        Assert.Equal(["restore", "chat", "save"], llama.Actions());
    }

    [Fact]
    public async Task StreamingAgentRequestKeepsToolsAndStripsSession()
    {
        var body = new JsonObject { ["messages"] = new JsonArray(), ["stream"] = true, ["tools"] = new JsonArray(new JsonObject { ["type"] = "function" }) };
        using var response = await PostAsync("/v1/chat/completions", body, session: "agent");
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("[DONE]", await response.Content.ReadAsStringAsync());
        var sent = llama.Calls.Single(c => c.Path == "/v1/chat/completions").Body!;
        Assert.True(sent.ContainsKey("tools"));
        Assert.False(sent.ContainsKey("session_id"));
        Assert.True(engine.Store!.Has("agent"));
    }

    [Fact]
    public async Task FullQueueReturns429()
    {
        engine.SetWaiting(config.App.Gateway.MaxQueue + 1);
        using var response = await PostAsync("/v1/call", new JsonObject { ["prompt"] = "x" });
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Fact]
    public async Task NotLoadedReturns503()
    {
        await engine.StopAsync();
        using var response = await PostAsync("/v1/call", new JsonObject { ["prompt"] = "x" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task RequestsAreRecordedWithoutPromptsOrRawSessionIds()
    {
        await CallAsync("secret-session");
        using var failed = await PostAsync("/v1/call", new JsonObject());
        await service.Records.DisposeAsync();
        var records = RecordStore.Read(config.DatabasePath, DateTimeOffset.MinValue);
        Assert.Equal("start", records.Events[0].Type);
        Assert.Equal([200, 400], records.Requests.Select(r => r.Status));
        Assert.Equal("new", records.Requests[0].Cache);
        Assert.Equal("stop", records.Requests[0].Finish);
        Assert.Equal(8, records.Requests[0].Session!.Length);
        Assert.Contains("prompt", records.Requests[1].Error);
        var raw = File.ReadAllBytes(config.DatabasePath);
        Assert.Equal(-1, raw.AsSpan().IndexOf("secret-session"u8));
    }

    [Fact]
    public async Task SlowCallSendsKeepAliveSpacesThenValidJson()
    {
        llama.ChatDelay = TimeSpan.FromMilliseconds(600);
        using var response = await PostAsync("/v1/call", new JsonObject { ["prompt"] = "x" });
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("  ", text);
        Assert.Equal("hi", JsonNode.Parse(text)!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task ErrorAfterKeepAliveIsSentAsJsonAndRecorded()
    {
        llama.ChatDelay = TimeSpan.FromMilliseconds(600);
        llama.ChatStatus = 500;
        using var response = await PostAsync("/v1/chat/completions", new JsonObject { ["messages"] = new JsonArray() });
        var error = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!;
        Assert.Equal(500, error["code"]!.GetValue<int>());
        Assert.Equal("model exploded", error["message"]!.GetValue<string>());
        await service.Records.DisposeAsync();
        var request = RecordStore.Read(config.DatabasePath, DateTimeOffset.MinValue).Requests.Single();
        Assert.Equal(500, request.Status);
    }

    [Fact]
    public async Task ContextOverflowUsesTheOpenAiErrorShape()
    {
        llama.ChatStatus = 400;
        llama.ChatError = "{\"error\":{\"code\":400,\"message\":\"request (32024 tokens) exceeds the available context size (28672 tokens), try increasing it\",\"type\":\"exceed_context_size_error\",\"n_prompt_tokens\":32024,\"n_ctx\":28672}}";
        using var response = await PostAsync("/v1/chat/completions", new JsonObject { ["messages"] = new JsonArray() });
        var error = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!;
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("context_length_exceeded", error["code"]!.GetValue<string>());
        Assert.Equal("invalid_request_error", error["type"]!.GetValue<string>());
        Assert.StartsWith("This model's maximum context length is 28672 tokens. However, your messages resulted in 32024 tokens.", error["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task FastErrorKeepsItsStatusCode()
    {
        llama.ChatStatus = 500;
        using var response = await PostAsync("/v1/call", new JsonObject { ["prompt"] = "x" });
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Fact]
    public async Task AdminShutdownSignalsTheHost()
    {
        using var response = await PostAsync("/admin/shutdown", new JsonObject(), secret: "admin_token", admin: true);
        response.EnsureSuccessStatusCode();
        Assert.True(service.ShutdownRequested.IsCancellationRequested);
    }

    [Fact]
    public async Task ModelsEndpointReturnsOpenAiAndOpenRouterSchemaEvenWhenStopped()
    {
        await engine.StopAsync();
        using var response = await GetAsync("/v1/models");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"text+image->text\"", raw);
        var body = JsonNode.Parse(raw)!.AsObject();
        Assert.Equal("list", body["object"]!.GetValue<string>());
        var data = body["data"]!.AsArray();
        Assert.Equal(config.Profiles.Count(), data.Count);

        var qwen = data.Single(m => m!["id"]!.GetValue<string>() == "qwen4-35b-a3b/28k")!.AsObject();
        Assert.Equal("model", qwen["object"]!.GetValue<string>());
        Assert.Equal("qwen", qwen["owned_by"]!.GetValue<string>());
        Assert.Equal("qwen/qwen4-35b-a3b", qwen["canonical_slug"]!.GetValue<string>());
        Assert.Equal(28672, qwen["context_length"]!.GetValue<int>());
        Assert.Equal("text->text", qwen["architecture"]!["modality"]!.GetValue<string>());
        Assert.Equal("0.00000005", qwen["pricing"]!["prompt"]!.GetValue<string>());
        Assert.Equal("0.0000003", qwen["pricing"]!["completion"]!.GetValue<string>());
        Assert.Equal("0.00000001", qwen["pricing"]!["input_cache_read"]!.GetValue<string>());
        Assert.Null(qwen["per_request_limits"]);
        Assert.False(qwen["local"]!["loaded"]!.GetValue<bool>());

        var vision = data.Single(m => m!["id"]!.GetValue<string>() == "gemma4-12b/vision-16k")!.AsObject();
        Assert.Equal("text+image->text", vision["architecture"]!["modality"]!.GetValue<string>());
        Assert.Equal(["text", "image"], vision["architecture"]!["input_modalities"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task ModelsEndpointMarksLoadedProfileAndSupportsRetrievalAndFilters()
    {
        engine.Attach(new LlamaClient(new HttpClient(), llama.Url, "key"), engine.Store, "qwen4-35b-a3b/28k");

        using var loadedResponse = await GetAsync("/v1/models?loaded=true");
        loadedResponse.EnsureSuccessStatusCode();
        var loadedList = JsonNode.Parse(await loadedResponse.Content.ReadAsStringAsync())!["data"]!.AsArray();
        Assert.Single(loadedList);
        Assert.Equal("qwen4-35b-a3b/28k", loadedList[0]!["id"]!.GetValue<string>());
        Assert.True(loadedList[0]!["local"]!["loaded"]!.GetValue<bool>());

        using var single = await GetAsync("/v1/models/qwen4-35b-a3b/28k");
        single.EnsureSuccessStatusCode();
        Assert.Equal("qwen4-35b-a3b/28k", JsonNode.Parse(await single.Content.ReadAsStringAsync())!["id"]!.GetValue<string>());

        using var encoded = await GetAsync("/v1/models/gemma4-26b-a4b%2Fvision-8k");
        encoded.EnsureSuccessStatusCode();
        Assert.Equal("gemma4-26b-a4b/vision-8k", JsonNode.Parse(await encoded.Content.ReadAsStringAsync())!["id"]!.GetValue<string>());

        using var missing = await GetAsync("/v1/models/does/not-exist");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        using var imageOut = await GetAsync("/v1/models?output_modalities=image");
        imageOut.EnsureSuccessStatusCode();
        Assert.Empty(JsonNode.Parse(await imageOut.Content.ReadAsStringAsync())!["data"]!.AsArray());
    }

    [Fact]
    public async Task UsageAndKeyEndpointsCountTokensCachedAndRelativeCloudPricePerModel()
    {
        engine.Attach(new LlamaClient(new HttpClient(), llama.Url, "key"), engine.Store, "qwen4-35b-a3b/28k");
        llama.ChatResponse = """
            {
              "choices": [{"message": {"content": "hello"}, "finish_reason": "stop"}],
              "usage": {"prompt_tokens": 10000, "completion_tokens": 1000, "total_tokens": 11000},
              "timings": {"prompt_n": 2000, "cache_n": 8000, "predicted_n": 1000}
            }
            """;
        using var chatResponse = await PostAsync("/v1/chat/completions", new JsonObject { ["messages"] = new JsonArray() });
        chatResponse.EnsureSuccessStatusCode();
        var chatJson = JsonNode.Parse(await chatResponse.Content.ReadAsStringAsync())!;
        Assert.Equal(8000, chatJson["usage"]!["prompt_tokens_details"]!["cached_tokens"]!.GetValue<int>());
        Assert.Equal(0.00048, chatJson["usage"]!["cost"]!.GetValue<double>());

        llama.StreamResponse =
            "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\n"
            + "data: {\"choices\":[],\"timings\":{\"prompt_n\":1000,\"cache_n\":4000,\"predicted_n\":500}}\n\n"
            + "data: [DONE]\n\n";
        using var streamResponse = await PostAsync("/v1/chat/completions", new JsonObject { ["messages"] = new JsonArray(), ["stream"] = true });
        streamResponse.EnsureSuccessStatusCode();
        _ = await streamResponse.Content.ReadAsStringAsync();

        engine.Attach(new LlamaClient(new HttpClient(), llama.Url, "key"), engine.Store, "gemma4-12b/vision-16k");
        llama.ChatResponse = """
            {
              "choices": [{"message": {"content": "world"}, "finish_reason": "stop"}],
              "usage": {
                "prompt_tokens": 20000,
                "completion_tokens": 2000,
                "total_tokens": 22000,
                "prompt_tokens_details": {"cached_tokens": 10000}
              }
            }
            """;
        using var callResponse = await PostAsync("/v1/call", new JsonObject { ["prompt"] = "hi" });
        callResponse.EnsureSuccessStatusCode();
        var callJson = JsonNode.Parse(await callResponse.Content.ReadAsStringAsync())!;
        Assert.Equal(10000, callJson["usage"]!["prompt_tokens_details"]!["cached_tokens"]!.GetValue<int>());
        Assert.Equal(0.000925, callJson["usage"]!["cost"]!.GetValue<double>());

        using var usageResponse = await GetAsync("/v1/usage");
        usageResponse.EnsureSuccessStatusCode();
        var usageJson = JsonNode.Parse(await usageResponse.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("usage", usageJson["object"]!.GetValue<string>());
        Assert.True(usageJson["unlimited"]!.GetValue<bool>());
        Assert.Equal("USD", usageJson["currency"]!.GetValue<string>());
        Assert.Null(usageJson["limit"]);
        Assert.Null(usageJson["limit_remaining"]);
        Assert.Equal(3, usageJson["requests"]!.GetValue<long>());
        Assert.Equal(35000, usageJson["prompt_tokens"]!.GetValue<long>());
        Assert.Equal(22000, usageJson["cached_tokens"]!.GetValue<long>());
        Assert.Equal(22000, usageJson["prompt_tokens_details"]!["cached_tokens"]!.GetValue<long>());
        Assert.Equal(13000, usageJson["prompt_tokens_details"]!["uncached_tokens"]!.GetValue<long>());
        Assert.Equal(3500, usageJson["completion_tokens"]!.GetValue<long>());
        Assert.Equal(38500, usageJson["total_tokens"]!.GetValue<long>());
        Assert.Equal(0.001645, usageJson["cost"]!.GetValue<double>());
        Assert.Equal(0.001645, usageJson["usage"]!.GetValue<double>());
        Assert.Equal(0.001645, usageJson["usage_daily"]!.GetValue<double>());
        Assert.Equal(0.000855, usageJson["cost_details"]!["cache_savings"]!.GetValue<double>());

        var models = usageJson["data"]!.AsArray();
        Assert.Equal(2, models.Count);
        var qwenUsage = models.Single(m => m!["model"]!.GetValue<string>() == "qwen4-35b-a3b/28k")!;
        Assert.Equal(2, qwenUsage["requests"]!.GetValue<long>());
        Assert.Equal(15000, qwenUsage["prompt_tokens"]!.GetValue<long>());
        Assert.Equal(12000, qwenUsage["cached_tokens"]!.GetValue<long>());
        Assert.Equal(1500, qwenUsage["completion_tokens"]!.GetValue<long>());
        Assert.Equal(0.00072, qwenUsage["cost"]!.GetValue<double>());

        var gemmaUsage = models.Single(m => m!["model"]!.GetValue<string>() == "gemma4-12b/vision-16k")!;
        Assert.Equal(1, gemmaUsage["requests"]!.GetValue<long>());
        Assert.Equal(0.000925, gemmaUsage["cost"]!.GetValue<double>());

        using var filteredResponse = await GetAsync("/v1/usage?model=gemma4-12b");
        filteredResponse.EnsureSuccessStatusCode();
        var filtered = JsonNode.Parse(await filteredResponse.Content.ReadAsStringAsync())!;
        Assert.Equal(1, filtered["requests"]!.GetValue<long>());
        Assert.Equal(0.000925, filtered["cost"]!.GetValue<double>());

        using var keyResponse = await GetAsync("/v1/key");
        keyResponse.EnsureSuccessStatusCode();
        var keyData = JsonNode.Parse(await keyResponse.Content.ReadAsStringAsync())!["data"]!;
        Assert.Equal("home-llm", keyData["label"]!.GetValue<string>());
        Assert.Null(keyData["limit"]);
        Assert.Null(keyData["limit_remaining"]);
        Assert.Equal(0.001645, keyData["usage"]!.GetValue<double>());
        Assert.Equal(0.001645, keyData["usage_daily"]!.GetValue<double>());

        using var badRange = await GetAsync("/v1/usage?start_time=200&end_time=100");
        Assert.Equal(HttpStatusCode.BadRequest, badRange.StatusCode);
    }

    [Fact]
    public async Task UsageIsStillCountedWhenRecordsAreDisabled()
    {
        using var localTemp = new TempDirectory();
        var cfg = TestConfig.Create(localTemp.Path, app => app["records"]!["enabled"] = false);
        using var localEngine = new EngineHost(cfg);
        localEngine.Attach(new LlamaClient(new HttpClient(), llama.Url, "key"), null, "qwen4-35b-a3b/28k");
        llama.ChatResponse = """
            {
              "choices": [{"message": {"content": "ok"}, "finish_reason": "stop"}],
              "usage": {"prompt_tokens": 1000, "completion_tokens": 100, "total_tokens": 1100}
            }
            """;
        await using var localService = await HomeLlmService.StartAsync(cfg, localEngine, new TunnelHost(cfg));
        Assert.False(localService.Records.Enabled);

        using var callReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{localService.GatewayPort}/v1/call")
        {
            Content = new StringContent("{\"prompt\":\"hi\"}", Encoding.UTF8, "application/json"),
        };
        callReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.Secret("api_key"));
        using var callRes = await http.SendAsync(callReq);
        callRes.EnsureSuccessStatusCode();

        using var usageReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{localService.GatewayPort}/v1/usage");
        usageReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.Secret("api_key"));
        using var usageRes = await http.SendAsync(usageReq);
        usageRes.EnsureSuccessStatusCode();
        var usageJson = JsonNode.Parse(await usageRes.Content.ReadAsStringAsync())!;
        Assert.Equal(1, usageJson["requests"]!.GetValue<long>());
        Assert.Equal(1000, usageJson["prompt_tokens"]!.GetValue<long>());
        Assert.Equal(100, usageJson["completion_tokens"]!.GetValue<long>());
        Assert.Equal(0.00008, usageJson["cost"]!.GetValue<double>());
    }
}
