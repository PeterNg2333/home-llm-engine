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
}
