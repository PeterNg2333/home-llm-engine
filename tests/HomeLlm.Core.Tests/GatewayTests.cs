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
    const string GlobalTemplate = "Private assistant: help with the owner's supplied documents and fiction.";
    readonly TempDirectory temp = new();
    readonly HttpClient http = new();
    HomeConfig config = null!;
    FakeLlama llama = null!;
    EngineHost engine = null!;
    HomeLlmService service = null!;

    public async Task InitializeAsync()
    {
        var promptFile = Path.Combine(temp.Path, "private.txt");
        File.WriteAllText(promptFile, GlobalTemplate);
        config = TestConfig.Create(temp.Path, app =>
        {
            app["gateway"]!["keepAliveSeconds"] = 0.1;
            app["gateway"]!["systemPromptFile"] = Path.GetRelativePath(HomeConfig.FindRoot(), promptFile);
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
    public async Task SchedulerRejectsUnknownModelsAndManualModelMismatch()
    {
        engine.Attach(new LlamaClient(new HttpClient(), llama.Url, "key"), engine.Store, "qwen4-35b-a3b/vision-28k");
        using var unknown = await PostAsync("/v1/chat/completions", new JsonObject { ["model"] = "auto", ["messages"] = new JsonArray() });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using var mismatch = await PostAsync("/v1/call", new JsonObject { ["model"] = "gemma4-12b/vision-16k", ["prompt"] = "test" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, mismatch.StatusCode);
        Assert.Empty(llama.Calls);
    }

    [Fact]
    public async Task SchedulerUsesAgentModelNamesForChatAndCallAndReportsMode()
    {
        const string profile = "qwen4-35b-a3b/vision-96k";
        engine.Attach(new LlamaClient(new HttpClient(), llama.Url, "key"), engine.Store, profile);
        using var mode = await PostAsync("/admin/engine/auto", new JsonObject { ["enabled"] = true }, "admin_token", true);
        mode.EnsureSuccessStatusCode();
        Assert.True(JsonNode.Parse(await mode.Content.ReadAsStringAsync())!["scheduler"]!["autoLoad"]!.GetValue<bool>());
        using var chat = await PostAsync("/v1/chat/completions", new JsonObject { ["model"] = "qwen/qwen4-35b-a3b", ["messages"] = new JsonArray() });
        chat.EnsureSuccessStatusCode();
        Assert.Equal(profile, JsonNode.Parse(await chat.Content.ReadAsStringAsync())!["model"]!.GetValue<string>());
        using var call = await PostAsync("/v1/call", new JsonObject { ["model"] = "qwen4-35b-a3b", ["prompt"] = "test" });
        call.EnsureSuccessStatusCode();
        Assert.Equal(profile, JsonNode.Parse(await call.Content.ReadAsStringAsync())!["model"]!.GetValue<string>());
        Assert.All(llama.Calls.Where(c => c.Path == "/v1/chat/completions"), c => Assert.Equal(profile, c.Body!["model"]!.GetValue<string>()));
    }

    [Fact]
    public async Task SchedulerKeepsQueuedStreamsAliveWithoutStartingInferenceEarly()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        llama.ChatGate = release.Task;
        var first = PostAsync("/v1/call", new JsonObject { ["prompt"] = "first" });
        await llama.ChatStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{service.GatewayPort}/v1/chat/completions")
        {
            Content = new StringContent("{\"stream\":true,\"messages\":[]}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Secret("api_key"));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            Assert.StartsWith(": waiting", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Single(llama.Calls, c => c.Path == "/v1/chat/completions");
            release.SetResult();
            var stream = await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Contains("{\"a\":1}", stream);
            Assert.DoesNotContain("\"error\"", stream);
            Assert.Contains("[DONE]", stream);
            using var completed = await first;
            completed.EnsureSuccessStatusCode();
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task SchedulerSendsAnErrorEventWhenAQueuedStreamIsRejectedAfterKeepalive()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        llama.ChatGate = release.Task;
        var first = PostAsync("/v1/call", new JsonObject { ["prompt"] = "first" });
        await llama.ChatStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{service.GatewayPort}/v1/chat/completions")
        {
            Content = new StringContent("{\"stream\":true,\"messages\":[]}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Secret("api_key"));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(2));
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            Assert.StartsWith(": waiting", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2)));
            var change = service.Scheduler.SetAutoAsync(true);
            var stream = await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Contains("\"error\"", stream);
            Assert.Contains("Model mode changed", stream);
            Assert.Contains("[DONE]", stream);
            release.SetResult();
            await change;
            using var completed = await first;
            Assert.Single(llama.Calls, c => c.Path == "/v1/chat/completions");
        }
        finally { release.TrySetResult(); }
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

    [Theory]
    [InlineData(0)]
    [InlineData(600)]
    public async Task UpstreamErrorsReachTheCallerWithoutBeingStoredInRecords(int delayMs)
    {
        const string sensitive = "PRIVATE-DOCUMENT-TEST-123";
        llama.ChatDelay = TimeSpan.FromMilliseconds(delayMs);
        llama.ChatStatus = 500;
        llama.ChatError = "{\"error\":{\"message\":\"invalid field PRIVATE-DOCUMENT-TEST-123\"}}";
        using var response = await PostAsync("/v1/call", new JsonObject { ["prompt"] = "test" });
        Assert.Contains(sensitive, await response.Content.ReadAsStringAsync());
        await service.Records.DisposeAsync();
        var records = RecordStore.Read(config.DatabasePath, DateTimeOffset.MinValue);
        var record = Assert.Single(records.Requests);
        Assert.Equal(500, record.Status);
        Assert.DoesNotContain(sensitive, record.Error ?? "");
        Assert.DoesNotContain(sensitive, File.ReadAllText(config.DatabasePath));
    }

    [Fact]
    public async Task ClearingKvWaitsForTheActiveRequestToFinishSaving()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        llama.ChatGate = release.Task;
        engine.Recorded += (type, _) => { if (type == "kvClear") cleared.TrySetResult(); };
        var request = CallAsync("private-session");
        await llama.ChatStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var clearing = PostAsync("/admin/kv/clear", new JsonObject(), secret: "admin_token", admin: true);
        try
        {
            await Task.WhenAny(cleared.Task, Task.Delay(200));
        }
        finally
        {
            release.TrySetResult();
        }
        await request;
        using var response = await clearing;
        response.EnsureSuccessStatusCode();
        Assert.Empty(engine.KvEntries());
        Assert.Null(engine.KvInSlot);
        Assert.Null(engine.LastCache);
    }

    [Fact]
    public async Task DeletingOneKvEntryWaitsForItsActiveRequest()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        llama.ChatGate = release.Task;
        engine.Recorded += (type, _) => { if (type == "kvDrop") dropped.TrySetResult(); };
        var request = CallAsync("private-session");
        await llama.ChatStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var id = $"{Path.GetFileName(engine.Store!.SessionDirectory)}/{KvStore.FileName("private-session")}";
        var deleting = engine.DropKvAsync(id);
        try
        {
            await Task.WhenAny(dropped.Task, Task.Delay(200));
        }
        finally
        {
            release.TrySetResult();
        }
        await request;
        await deleting;
        Assert.Empty(engine.KvEntries());
        Assert.Null(engine.KvInSlot);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamingGraphUsesTokenTotalsInsteadOfChunkCounts(bool perChunkTimings)
    {
        var timing = perChunkTimings ? ",\"timings\":{\"predicted_n\":10}" : "";
        llama.StreamResponse =
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\"},\"finish_reason\":null}]}\n\n"
            + "data: {\"choices\":[{\"delta\":{\"content\":\"multiple tokens in a single chunk\"},\"finish_reason\":null}]" + timing + "}\n\n"
            + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":2,\"completion_tokens\":10}}\n\n"
            + "data: [DONE]\n\n";
        using var response = await PostAsync("/v1/chat/completions", new JsonObject { ["messages"] = new JsonArray(), ["stream"] = true });
        response.EnsureSuccessStatusCode();
        _ = await response.Content.ReadAsStringAsync();
        var snapshot = service.Traffic.Snapshot();
        Assert.Equal(10, Assert.Single(snapshot.Recent).CompletionTokens);
        Assert.Equal(10, snapshot.Out.Sum());
        Assert.True(llama.Calls.Single(c => c.Path == "/v1/chat/completions").Body!["timings_per_token"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task GlobalTemplateAppliesToChatStreamingAndSingleCall(bool call, bool stream)
    {
        var body = call
            ? new JsonObject { ["prompt"] = "test" }
            : new JsonObject { ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "test" }), ["stream"] = stream };
        using var response = await PostAsync(call ? "/v1/call" : "/v1/chat/completions", body);
        response.EnsureSuccessStatusCode();
        var messages = llama.Calls.Single(c => c.Path == "/v1/chat/completions").Body!["messages"]!.AsArray();
        Assert.Equal("system", messages[0]!["role"]!.GetValue<string>());
        Assert.Equal(GlobalTemplate, messages[0]!["content"]!.GetValue<string>());
        Assert.Equal("test", messages[1]!["content"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GlobalTemplatePreservesClientInstructionsImagesAndTools(bool textParts)
    {
        const string clientInstruction = "Respond in Traditional Chinese.";
        JsonNode instruction = textParts
            ? new JsonArray(new JsonObject { ["type"] = "text", ["text"] = clientInstruction })
            : JsonValue.Create(clientInstruction)!;
        var image = new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64,AAAA" } };
        var body = new JsonObject
        {
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = instruction },
                new JsonObject { ["role"] = "user", ["content"] = new JsonArray(image) }),
            ["tools"] = new JsonArray(new JsonObject { ["type"] = "function" }),
        };
        using var response = await PostAsync("/v1/chat/completions", body);
        response.EnsureSuccessStatusCode();
        var sent = llama.Calls.Single(c => c.Path == "/v1/chat/completions").Body!;
        var messages = sent["messages"]!.AsArray();
        Assert.Equal(2, messages.Count);
        if (textParts)
        {
            Assert.Equal(GlobalTemplate, messages[0]!["content"]![0]!["text"]!.GetValue<string>());
            Assert.Equal(clientInstruction, messages[0]!["content"]![1]!["text"]!.GetValue<string>());
        }
        else
        {
            Assert.Equal(GlobalTemplate + "\n\n" + clientInstruction, messages[0]!["content"]!.GetValue<string>());
        }
        Assert.True(JsonNode.DeepEquals(body["messages"]![1], messages[1]));
        Assert.True(JsonNode.DeepEquals(body["tools"], sent["tools"]));
    }

    [Fact]
    public async Task GlobalTemplateCanBeDisabled()
    {
        using var localTemp = new TempDirectory();
        var cfg = TestConfig.Create(localTemp.Path, app => app["gateway"]!["systemPromptFile"] = null);
        using var localEngine = new EngineHost(cfg);
        localEngine.Attach(new LlamaClient(new HttpClient(), llama.Url, "key"), null);
        await using var localService = await HomeLlmService.StartAsync(cfg, localEngine, new TunnelHost(cfg));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{localService.GatewayPort}/v1/call")
        {
            Content = new StringContent("{\"prompt\":\"test\"}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.Secret("api_key"));
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var messages = llama.Calls.Single(c => c.Path == "/v1/chat/completions").Body!["messages"]!.AsArray();
        Assert.Single(messages);
        Assert.Equal("user", messages[0]!["role"]!.GetValue<string>());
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

        var qwen = data.Single(m => m!["id"]!.GetValue<string>() == "qwen4-35b-a3b/vision-28k")!.AsObject();
        Assert.Equal("model", qwen["object"]!.GetValue<string>());
        Assert.Equal("qwen", qwen["owned_by"]!.GetValue<string>());
        Assert.Equal("qwen/qwen4-35b-a3b", qwen["canonical_slug"]!.GetValue<string>());
        Assert.Equal(28672, qwen["context_length"]!.GetValue<int>());
        Assert.Equal("text+image->text", qwen["architecture"]!["modality"]!.GetValue<string>());
        Assert.Equal(["text", "image"], qwen["architecture"]!["input_modalities"]!.AsArray().Select(n => n!.GetValue<string>()));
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
        engine.Attach(new LlamaClient(new HttpClient(), llama.Url, "key"), engine.Store, "qwen4-35b-a3b/vision-28k");

        using var loadedResponse = await GetAsync("/v1/models?loaded=true");
        loadedResponse.EnsureSuccessStatusCode();
        var loadedList = JsonNode.Parse(await loadedResponse.Content.ReadAsStringAsync())!["data"]!.AsArray();
        Assert.Single(loadedList);
        Assert.Equal("qwen4-35b-a3b/vision-28k", loadedList[0]!["id"]!.GetValue<string>());
        Assert.True(loadedList[0]!["local"]!["loaded"]!.GetValue<bool>());

        using var single = await GetAsync("/v1/models/qwen4-35b-a3b/vision-28k");
        single.EnsureSuccessStatusCode();
        Assert.Equal("qwen4-35b-a3b/vision-28k", JsonNode.Parse(await single.Content.ReadAsStringAsync())!["id"]!.GetValue<string>());

        using var retired = await GetAsync("/v1/models/qwen4-35b-a3b/28k");
        Assert.Equal(HttpStatusCode.NotFound, retired.StatusCode);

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
        engine.Attach(new LlamaClient(new HttpClient(), llama.Url, "key"), engine.Store, "qwen4-35b-a3b/vision-28k");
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
        var qwenUsage = models.Single(m => m!["model"]!.GetValue<string>() == "qwen4-35b-a3b/vision-28k")!;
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
        localEngine.Attach(new LlamaClient(new HttpClient(), llama.Url, "key"), null, "qwen4-35b-a3b/vision-28k");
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
