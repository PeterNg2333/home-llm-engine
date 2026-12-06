using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using HomeLlm.Core.Config;
using HomeLlm.Core.Engine;

namespace HomeLlm.Core.Tests;

public sealed class EngineLifecycleTests : IDisposable
{
    readonly TempDirectory temp = new();
    readonly ConcurrentQueue<(string Type, JsonObject Data)> events = new();
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(5) };
    readonly HomeConfig config;
    readonly EngineHost engine;
    readonly string model;

    public EngineLifecycleTests()
    {
        var port = FreePort();
        Directory.CreateDirectory(Path.Combine(temp.Path, "config", "models"));
        File.WriteAllText(Path.Combine(temp.Path, "config", "app.json"), new JsonObject
        {
            ["paths"] = new JsonObject { ["data"] = "data" },
            ["runtime"] = new JsonObject { ["tag"] = "fake", ["server"] = Path.Combine(AppContext.BaseDirectory, "FakeLlamaServer.exe") },
            ["engine"] = new JsonObject { ["port"] = port, ["loadTimeoutSeconds"] = 20, ["loadRetries"] = 1, ["maxRestarts"] = 2,
                ["scheduling"] = new JsonObject { ["switchIdleSeconds"] = 0 } },
        }.ToJsonString());
        File.WriteAllText(Path.Combine(temp.Path, "config", "models", "fake.json"), new JsonObject
        {
            ["weights"] = new JsonObject { ["files"] = new JsonArray(new JsonObject { ["path"] = "fake.gguf" }) },
            ["profiles"] = new JsonObject { ["test"] = new JsonObject { ["kvCache"] = false }, ["other"] = new JsonObject { ["kvCache"] = false } },
        }.ToJsonString());
        config = HomeConfig.Load(temp.Path);
        model = config.FilePath(config.Model("fake"), config.Model("fake").Weights.Files[0]);
        Directory.CreateDirectory(Path.GetDirectoryName(model)!);
        File.WriteAllText(model, "");
        engine = new EngineHost(config);
        engine.Recorded += (type, data) => events.Enqueue((type, data));
    }

    public void Dispose()
    {
        engine.StopAsync().GetAwaiter().GetResult();
        engine.Dispose();
        http.Dispose();
        temp.Dispose();
    }

    [Fact]
    public async Task SchedulerSwitchesProcessesAndRestoresOnlyTheMatchingProfilesKv()
    {
        var profiles = config.Model("fake").Profiles;
        foreach (var name in profiles.Keys.ToList()) profiles[name] = profiles[name] with { KvCache = true };
        await using var scheduler = new ModelScheduler(config, engine);
        await scheduler.SetAutoAsync(true);
        Task<(string? Profile, string? Cache)> Run(string profile) => scheduler.RunAsync(profile, (_, _, ct) =>
            engine.UseSlotAsync("shared-session", slot => Task.FromResult((slot.Profile, slot.Cache)), ct), default);

        Assert.Equal(("fake/test", "new"), await Run("fake/test"));
        Assert.Equal(("fake/other", "new"), await Run("fake/other"));
        Assert.Equal(("fake/test", "restored"), await Run("fake/test"));
        Assert.Equal(3, Count("ready"));
        Assert.Equal(2, engine.KvEntries().Count);
    }

    [Fact]
    public async Task LoadsThenStopEndsTheProcess()
    {
        engine.Start("fake/test");
        await UntilAsync(() => Count("ready") == 1);
        Assert.Equal("hi", await CallAsync());
        await engine.StopAsync();
        Assert.Equal(EngineState.Stopped, engine.State);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetAsync(Url("/health")));
        Assert.Equal(["load", "ready", "stopped"], Types());
    }

    [Fact]
    public async Task FailedLoadIsRetried()
    {
        File.WriteAllText(model + ".fail", "1");
        engine.Start("fake/test");
        await UntilAsync(() => Count("ready") == 1);
        Assert.Equal(["load", "loadFailed", "ready"], Types());
        Assert.Equal(2, events.Single(e => e.Type == "ready").Data["attempt"]!.GetValue<int>());
    }

    [Fact]
    public async Task LoadFailsAfterAllRetries()
    {
        File.WriteAllText(model + ".fail", "5");
        engine.Start("fake/test");
        await UntilAsync(() => Count("failed") == 1);
        Assert.Equal(EngineState.Failed, engine.State);
        Assert.Equal(["load", "loadFailed", "loadFailed", "failed"], Types());
    }

    [Fact]
    public async Task CrashRestartsUntilTheLimitThenFails()
    {
        engine.Start("fake/test");
        await UntilAsync(() => Count("ready") == 1);
        for (var crash = 1; crash <= 2; crash++)
        {
            await CrashAsync();
            await UntilAsync(() => Count("ready") == crash + 1);
            Assert.Equal("hi", await CallAsync());
        }
        await CrashAsync();
        Assert.Equal(EngineState.Failed, engine.State);
        var crashes = events.Where(e => e.Type == "crash").Select(e => e.Data["action"]!.GetValue<string>());
        Assert.Equal(["restart", "restart", "failed"], crashes);
    }

    async Task<string?> CallAsync() =>
        await engine.UseSlotAsync(null, async slot =>
            (await slot.Client.JsonAsync(HttpMethod.Post, "/v1/chat/completions", new JsonObject(), slot.Token))?["choices"]?[0]?["message"]?["content"]?.GetValue<string>(),
            CancellationToken.None);

    async Task CrashAsync()
    {
        var before = Count("crash");
        using var response = await http.PostAsync(Url("/crash"), null);
        await UntilAsync(() => Count("crash") > before);
    }

    string Url(string path) => $"http://127.0.0.1:{config.App.Engine.Port}{path}";

    List<string> Types() => events.Select(e => e.Type).ToList();

    int Count(string type) => events.Count(e => e.Type == type);

    static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the engine");
            await Task.Delay(50);
        }
    }

    static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
