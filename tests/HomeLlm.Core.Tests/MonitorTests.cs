using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using HomeLlm.Core.Config;
using HomeLlm.Core.Gateway;
using HomeLlm.Core.Engine;
using HomeLlm.Core.Records;

namespace HomeLlm.Core.Tests;

public sealed class MonitorTests : IAsyncLifetime
{
    readonly TempDirectory temp = new();
    readonly HttpClient http = new();
    HomeConfig config = null!;
    HomeLlmService service = null!;

    public async Task InitializeAsync()
    {
        config = TestConfig.Create(temp.Path);
        service = await HomeLlmService.StartAsync(config);
    }

    public async Task DisposeAsync()
    {
        await service.DisposeAsync();
        http.Dispose();
        temp.Dispose();
    }

    async Task<HttpResponseMessage> Send(string path, string? secret = null, bool post = false, bool admin = false)
    {
        using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get,
            $"http://127.0.0.1:{(admin ? service.AdminPort : service.GatewayPort)}{path}");
        if (secret is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Secret(secret));
        if (post) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        return await http.SendAsync(request);
    }

    [Theory]
    [InlineData("/monitor", "text/html")]
    [InlineData("/monitor/", "text/html")]
    [InlineData("/monitor/app.js", "text/javascript")]
    [InlineData("/monitor/app.css", "text/css")]
    [InlineData("/monitor/format.js", "text/javascript")]
    [InlineData("/monitor/remote.js", "text/javascript")]
    public async Task ShellLoadsWithoutExposingStatusOrCredentials(string path, string type)
    {
        using var response = await Send(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(type, response.Content.Headers.ContentType!.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(config.Secret("monitor_token"), body);
        Assert.DoesNotContain(config.Secret("api_key"), body);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
    }

    [Theory]
    [InlineData("index.html")]
    [InlineData("app.css")]
    [InlineData("app.js")]
    [InlineData("format.js")]
    [InlineData("remote.js")]
    public async Task RemoteServesTheSharedDesktopUiFiles(string name)
    {
        using var response = await Send(name == "index.html" ? "/monitor/" : "/monitor/" + name);
        response.EnsureSuccessStatusCode();
        var shared = Path.Combine(HomeConfig.FindRoot(), "src", "HomeLlm.Ui", name);
        Assert.Equal(File.ReadAllText(shared), await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("api_key")]
    [InlineData("admin_token")]
    public async Task StatusRequiresTheSeparateMonitorKey(string? secret)
    {
        using var response = await Send("/monitor/status", secret);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task SnapshotExposesMetricsWithoutSessionIdsPathsOrErrors()
    {
        service.Traffic.Complete(new RequestRecord
        {
            Endpoint = "chat", Status = 500, Session = "private-session", Error = "secret upstream error",
            Cache = "private-cache", PromptTokens = 100, CompletionTokens = 20,
        });
        using var response = await Send("/monitor/status", "monitor_token");
        response.EnsureSuccessStatusCode();
        var raw = await response.Content.ReadAsStringAsync();
        var body = JsonNode.Parse(raw)!;
        Assert.Equal("stopped", body["engine"]!["state"]!.GetValue<string>());
        Assert.Equal(100, body["requests"]![0]!["promptTokens"]!.GetValue<int>());
        Assert.NotNull(body["usage"]!["today"]);
        Assert.NotNull(body["system"]);
        Assert.NotNull(body["scheduler"]);
        Assert.DoesNotContain("private-session", raw);
        Assert.DoesNotContain("private-cache", raw);
        Assert.DoesNotContain("secret upstream error", raw);
        Assert.DoesNotContain(config.DataDir.Replace("\\", "\\\\"), raw);
        Assert.DoesNotContain(config.Secret("api_key"), raw);
    }

    [Theory]
    [InlineData("/v1/call", true, false)]
    [InlineData("/v1/chat/completions", true, false)]
    [InlineData("/admin/engine/start", true, false)]
    [InlineData("/admin/engine/auto", true, true)]
    [InlineData("/admin/engine/start", true, true)]
    [InlineData("/admin/tailscale/stop", true, true)]
    public async Task MonitorKeyCannotInferLoadOrAdminister(string path, bool post, bool admin)
    {
        using var response = await Send(path, "monitor_token", post, admin);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("/monitor/load")]
    [InlineData("/monitor/auto")]
    [InlineData("/monitor/shutdown")]
    [InlineData("/monitor/status")]
    public async Task OnlyAllowlistedRemoteActionsExist(string path)
    {
        using var response = await Send(path, "monitor_token", post: true);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task KeysInQueryStringsAreNotAcceptedAndOffNeedsAuthentication()
    {
        using var query = await Send("/monitor/status?token=" + config.Secret("monitor_token"));
        Assert.Equal(HttpStatusCode.Unauthorized, query.StatusCode);
        using var off = await Send("/monitor/off", post: true);
        Assert.Equal(HttpStatusCode.Unauthorized, off.StatusCode);
    }

    [Fact]
    public async Task RemoteOffPersistsAndMonitorStaysAvailable()
    {
        await service.Scheduler.SetAutoAsync(true);
        using var off = await Send("/monitor/off", "monitor_token", post: true);
        off.EnsureSuccessStatusCode();
        Assert.False(service.Scheduler.Status().AutoLoad);
        Assert.True(service.Scheduler.RemoteOff);
        await Assert.ThrowsAsync<HomeLlm.Core.Engine.NotReadyException>(() =>
            service.Scheduler.RunAsync<string>(null, (_, _, _) => Task.FromResult("unexpected"), default));
        using var status = await Send("/monitor/status", "monitor_token");
        status.EnsureSuccessStatusCode();
        await service.DisposeAsync();
        service = await HomeLlmService.StartAsync(config);
        Assert.True(service.Scheduler.RemoteOff);
        Assert.False(service.Scheduler.Status().AutoLoad);
        await service.Scheduler.SetAutoAsync(true);
        Assert.False(service.Scheduler.RemoteOff);
    }

    [Fact]
    public async Task StoppedModelCannotBeTurnedOnViaRestart()
    {
        using var response = await Send("/monitor/restart", "monitor_token", post: true);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Null(service.PendingRestart);
    }

    [Fact]
    public async Task RestartCapturesTheLoadedModelAndCannotBeUsedTwiceOrAfterOff()
    {
        await using var llama = await FakeLlama.StartAsync();
        const string profile = "qwen4-35b-a3b/vision-28k";
        service.Engine.Attach(new LlamaClient(new HttpClient(), llama.Url, "key"), null, profile);
        await service.Scheduler.SetAutoAsync(true);
        RestartPlan? captured = null;
        service.RestartRequested += plan => captured = plan;
        using var restart = await Send("/monitor/restart", "monitor_token", post: true);
        Assert.Equal(HttpStatusCode.Accepted, restart.StatusCode);
        Assert.Equal(new RestartPlan(profile, true), captured);
        using var duplicate = await Send("/monitor/restart", "monitor_token", post: true);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var lateOff = await Send("/monitor/off", "monitor_token", post: true);
        Assert.Equal(HttpStatusCode.Conflict, lateOff.StatusCode);
        service.CancelRestart();
        using var off = await Send("/monitor/off", "monitor_token", post: true);
        off.EnsureSuccessStatusCode();
        using var afterOff = await Send("/monitor/restart", "monitor_token", post: true);
        Assert.Equal(HttpStatusCode.Conflict, afterOff.StatusCode);
        using var status = await Send("/monitor/status", "monitor_token");
        Assert.False(JsonNode.Parse(await status.Content.ReadAsStringAsync())!["canRestart"]!.GetValue<bool>());
    }

    [Fact]
    public async Task UnavailableRestartHostDoesNotLeaveTheSchedulerBlocked()
    {
        await using var llama = await FakeLlama.StartAsync();
        service.Engine.Attach(new LlamaClient(new HttpClient(), llama.Url, "key"), null, "qwen4-35b-a3b/vision-28k");
        using var restart = await Send("/monitor/restart", "monitor_token", post: true);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, restart.StatusCode);
        Assert.Null(service.PendingRestart);
        Assert.False(service.Scheduler.Status().ChangingMode);
    }
}
