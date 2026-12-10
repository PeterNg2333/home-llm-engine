using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using HomeLlm.Core.Download;
using HomeLlm.Core.Engine;
using HomeLlm.Core.Gateway;
using HomeLlm.Core.KvCache;
using HomeLlm.Core.Tunnel;

namespace HomeLlm.Core.Tests;

public sealed class ConfigTests
{
    [Fact]
    public void QwenDefaultsTo96kAndKeepsThe28kProfile()
    {
        using var temp = new TempDirectory();
        var config = TestConfig.Create(temp.Path);
        Assert.Equal("qwen4-35b-a3b/vision-96k", config.App.Engine.DefaultProfile);
        var profile = config.Profile(config.App.Engine.DefaultProfile);
        Assert.Equal(98304, profile.Spec.Context);
        Assert.True(profile.Spec.Vision);
        Assert.True(profile.Spec.KvCache);
        Assert.Equal(28672, config.Profile("qwen4-35b-a3b/vision-28k").Spec.Context);
    }

    [Fact]
    public void LegacyTextOnlyDefaultSelectsVisionProfile()
    {
        using var temp = new TempDirectory();
        var config = TestConfig.Create(temp.Path, app => app["engine"]!["defaultProfile"] = "qwen4-35b-a3b/28k");
        Assert.Equal("qwen4-35b-a3b/vision-28k", config.App.Engine.DefaultProfile);
        Assert.True(config.Profile(config.App.Engine.DefaultProfile).Spec.Vision);
    }

    [Fact]
    public void MissingGlobalTemplateFailsConfigurationLoad()
    {
        using var temp = new TempDirectory();
        Assert.Throws<FileNotFoundException>(() => TestConfig.Create(temp.Path, app =>
            app["gateway"]!["systemPromptFile"] = Path.Combine(temp.Path, "missing.txt")));
    }

    [Fact]
    public void EveryProfileResolvesToPinnedFiles()
    {
        using var temp = new TempDirectory();
        var config = TestConfig.Create(temp.Path);
        Assert.NotEmpty(config.Profiles);
        Assert.Equal(config.App.Engine.DefaultProfile, config.Profile(config.App.Engine.DefaultProfile).Reference);
        foreach (var profile in config.Profiles)
        {
            Assert.All(config.Files(profile), f => Assert.Matches("^[0-9a-f]{64}$", f.File.Sha256));
            Assert.All(config.Files(profile), f => Assert.Matches("^[0-9a-f]{40}$", f.Set.Revision));
        }
    }

    [Fact]
    public void UnknownProfileListsTheAvailableOnes()
    {
        using var temp = new TempDirectory();
        var error = Assert.Throws<ArgumentException>(() => TestConfig.Create(temp.Path).Profile("nope/1k"));
        Assert.Contains("qwen4-35b-a3b/vision-28k", error.Message);
    }

    [Fact]
    public void ScopeChangesWithContext()
    {
        using var temp = new TempDirectory();
        var config = TestConfig.Create(temp.Path);
        var profile = config.Profile("qwen4-35b-a3b/vision-28k");
        var smaller = profile with { Spec = profile.Spec with { Context = 8192 } };
        Assert.NotEqual(EngineHost.Scope(config, profile), EngineHost.Scope(config, smaller));
    }

    [Fact]
    public void CommandAddsVisionAndKvOnlyWhenAsked()
    {
        using var temp = new TempDirectory();
        var config = TestConfig.Create(temp.Path);
        var profile = config.Profile("qwen4-35b-a3b/vision-28k");
        var (_, text) = EngineHost.Command(config, profile with { Spec = profile.Spec with { Vision = false } }, null);
        var (_, vision) = EngineHost.Command(config, profile, "kv");
        Assert.DoesNotContain("--mmproj", text);
        Assert.DoesNotContain("--slot-save-path", text);
        Assert.Contains("--mmproj", vision);
        Assert.Equal("kv", vision[vision.IndexOf("--slot-save-path") + 1]);
        Assert.Equal("127.0.0.1", text[text.IndexOf("--host") + 1]);
    }

    [Fact]
    public void SecretIsCreatedOnceAndReused()
    {
        using var temp = new TempDirectory();
        var config = TestConfig.Create(temp.Path);
        Assert.Equal(config.Secret("api_key"), config.Secret("api_key"));
        Assert.NotEqual(config.Secret("api_key"), config.Secret("admin_token"));
    }

    [Fact]
    public void SingleCallBuildsThinkingAndImages()
    {
        var payload = GatewayEndpoints.SingleCall(new System.Text.Json.Nodes.JsonObject
        {
            ["prompt"] = "describe",
            ["thinking"] = "high",
            ["images"] = new System.Text.Json.Nodes.JsonArray("data:image/png;base64,AAAA"),
        });
        Assert.Equal("high", payload["reasoning_effort"]!.GetValue<string>());
        Assert.True(payload["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
        Assert.Equal(2, payload["messages"]![0]!["content"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("high", true, "xhigh")]
    [InlineData("medium", true, null)]
    [InlineData("none", false, null)]
    public void ReasoningEffortTurnsThinkingOnAndMapsToTemplateLevels(string effort, bool thinking, string? sent)
    {
        var body = new System.Text.Json.Nodes.JsonObject { ["reasoning_effort"] = effort };
        GatewayEndpoints.ApplyReasoning(body, new Dictionary<string, string> { ["low"] = "low", ["high"] = "xhigh" }, 28672);
        Assert.Equal(thinking, body["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
        Assert.Equal(sent, body["reasoning_effort"]?.GetValue<string>());
    }

    [Theory]
    [InlineData("{\"effort\":\"high\"}", true, "xhigh")]
    [InlineData("{\"enabled\":true}", true, null)]
    [InlineData("{\"enabled\":false}", false, null)]
    public void OpenRouterReasoningObjectIsTranslated(string reasoning, bool thinking, string? sent)
    {
        var body = new System.Text.Json.Nodes.JsonObject { ["reasoning"] = System.Text.Json.Nodes.JsonNode.Parse(reasoning) };
        GatewayEndpoints.ApplyReasoning(body, new Dictionary<string, string> { ["low"] = "low", ["high"] = "xhigh" }, 28672);
        Assert.Equal(thinking, body["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
        Assert.Equal(sent, body["reasoning_effort"]?.GetValue<string>());
        Assert.False(body.ContainsKey("reasoning"));
    }

    [Theory]
    [InlineData("{\"reasoning_effort\":\"high\"}", 14336)]
    [InlineData("{\"reasoning_effort\":\"high\",\"max_tokens\":4000}", 3000)]
    [InlineData("{\"reasoning\":{\"effort\":\"high\",\"max_tokens\":500},\"max_tokens\":4000}", 500)]
    [InlineData("{\"reasoning_effort\":\"high\",\"thinking_budget_tokens\":99}", 99)]
    public void ThinkingBudgetLeavesRoomForTheAnswer(string request, int budget)
    {
        var body = System.Text.Json.Nodes.JsonNode.Parse(request)!.AsObject();
        GatewayEndpoints.ApplyReasoning(body, new Dictionary<string, string> { ["high"] = "xhigh" }, 28672);
        Assert.Equal(budget, body["thinking_budget_tokens"]!.GetValue<long>());
    }

    [Fact]
    public void RequestWithoutReasoningEffortIsLeftAlone()
    {
        var body = new System.Text.Json.Nodes.JsonObject { ["messages"] = new System.Text.Json.Nodes.JsonArray() };
        GatewayEndpoints.ApplyReasoning(body, new Dictionary<string, string> { ["low"] = "low" }, 28672);
        Assert.False(body.ContainsKey("chat_template_kwargs"));
    }
}

public sealed class KvStoreTests
{
    [Fact]
    public void EvictsLeastRecentlyUsedAcrossScopes()
    {
        using var temp = new TempDirectory();
        var old = new KvStore(temp.Path, 250 / (double)(1L << 30), "old");
        var current = new KvStore(temp.Path, 250 / (double)(1L << 30), "current");
        var entries = new[] { (old, "a"), (current, "b"), (current, "c") };
        for (var age = 0; age < entries.Length; age++)
        {
            var (store, session) = entries[age];
            var path = Path.Combine(store.SessionDirectory, KvStore.FileName(session));
            File.WriteAllBytes(path, new byte[100]);
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1).AddMinutes(age));
        }
        current.Evict();
        Assert.Equal((false, true, true), (old.Has("a"), current.Has("b"), current.Has("c")));
        Assert.Equal(2, current.Summary().Sessions);
    }
}

public sealed class DownloadTests
{
    static readonly byte[] Data = "home-llm-engine test payload"u8.ToArray();
    static readonly string Sha = Convert.ToHexStringLower(SHA256.HashData(Data));

    sealed class RangeServer : HttpMessageHandler
    {
        public List<long?> Offsets { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var from = request.Headers.Range?.Ranges.First().From;
            Offsets.Add(from);
            var start = (int)(from ?? 0);
            return Task.FromResult(new HttpResponseMessage(from is > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Data[start..]),
            });
        }
    }

    [Fact]
    public async Task ResumesAPartialFileAndVerifiesIt()
    {
        using var temp = new TempDirectory();
        var target = Path.Combine(temp.Path, "model.gguf");
        File.WriteAllBytes(target + ".part", Data[..5]);
        var server = new RangeServer();
        var downloader = new Downloader(new HttpClient(server));
        await downloader.FetchAsync("http://test/model.gguf", target, Sha, CancellationToken.None);
        await downloader.FetchAsync("http://test/model.gguf", target, Sha, CancellationToken.None);
        Assert.Equal(Data, File.ReadAllBytes(target));
        Assert.Equal([5L], server.Offsets);
    }

    [Fact]
    public async Task BadChecksumRemovesThePartialFile()
    {
        using var temp = new TempDirectory();
        var target = Path.Combine(temp.Path, "model.gguf");
        var downloader = new Downloader(new HttpClient(new RangeServer()));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            downloader.FetchAsync("http://test/model.gguf", target, new string('0', 64), CancellationToken.None));
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public void ArchiveCannotEscapeTheDestination()
    {
        using var temp = new TempDirectory();
        var archive = Path.Combine(temp.Path, "bad.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            zip.CreateEntry("../escape.txt");
        }
        Assert.Throws<InvalidDataException>(() => Archive.Extract(archive, Path.Combine(temp.Path, "dest")));
        Assert.False(File.Exists(Path.Combine(temp.Path, "escape.txt")));
    }

    [Fact]
    public void HuggingFaceUrlEscapesEachSegment()
    {
        var url = DownloadPipeline.HuggingFaceUrl(
            new Config.FileSet { Repo = "org/repo", Revision = "abc" },
            new Config.ModelFile { Path = "dir/a b.gguf" });
        Assert.Equal("https://huggingface.co/org/repo/resolve/abc/dir/a%20b.gguf", url);
    }
}

public sealed class TailscaleTests
{
    [Fact]
    public void ParsesServingStatusWithIpv4Preference()
    {
        var status = TailscaleHost.ParseStatus(
            """{"BackendState":"Running","TailscaleIPs":["fd7a::1","100.115.126.1"],"Self":{"Online":true,"DNSName":"homellm.tail32d062.ts.net."}}""",
            """{"TCP":{"8089":{"TCPForward":"127.0.0.1:8089"}}}""",
            8089);
        Assert.True(status.Installed);
        Assert.True(status.Connected);
        Assert.True(status.Serving);
        Assert.Equal("100.115.126.1", status.Ip);
        Assert.Equal("homellm.tail32d062.ts.net", status.DnsName);
        Assert.Equal("http://100.115.126.1:8089/v1", status.Url);
    }

    [Fact]
    public void ParsesStoppedAndDisconnectedStates()
    {
        var stopped = TailscaleHost.ParseStatus(
            """{"BackendState":"Running","TailscaleIPs":["100.115.126.1"],"Self":{"Online":true,"DNSName":"homellm.tail32d062.ts.net."}}""",
            """{}""",
            8089);
        Assert.True(stopped.Connected);
        Assert.False(stopped.Serving);
        Assert.Null(stopped.Url);

        var offline = TailscaleHost.ParseStatus(
            """{"BackendState":"Stopped","TailscaleIPs":["100.115.126.1"],"Self":{"Online":false}}""",
            """{"TCP":{"8089":{"TCPForward":"127.0.0.1:8089"}}}""",
            8089);
        Assert.False(offline.Connected);
        Assert.Null(offline.Url);
    }
}
