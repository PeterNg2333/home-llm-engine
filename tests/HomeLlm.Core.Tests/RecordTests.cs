using System.Text.Json.Nodes;
using HomeLlm.Core.Records;

namespace HomeLlm.Core.Tests;

public sealed class RecordTests
{
    [Fact]
    public async Task StoreKeepsTypedRowsAcrossRestarts()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "records.db");
        await using (var first = new RecordStore(path, 30))
        {
            first.Event("start", new JsonObject { ["pid"] = 1 });
            first.Request(new RequestRecord { Endpoint = "chat", Stream = true, Status = 200, GenTps = 75.5, PromptTokens = 10 });
        }
        await using (var second = new RecordStore(path, 30))
        {
            second.Sample(new SampleRecord { State = "ready", HostPrivateMib = 20.5, VramUsedGib = null, Tunnel = true });
        }
        var records = RecordStore.Read(path, DateTimeOffset.Now.AddMinutes(-1));
        Assert.Equal("{\"pid\":1}", records.Events.Single().Data);
        var request = records.Requests.Single();
        Assert.True(request.Stream);
        Assert.Equal(75.5, request.GenTps);
        Assert.Equal(10, request.PromptTokens);
        Assert.Null(request.CompletionTokens);
        var sample = records.Samples.Single();
        Assert.Equal(20.5, sample.HostPrivateMib);
        Assert.Null(sample.VramUsedGib);
        Assert.True(sample.Tunnel);
        Assert.Empty(RecordStore.Read(path, DateTimeOffset.Now.AddMinutes(1)).Requests);
    }

    [Fact]
    public async Task RowsOlderThanKeepDaysArePruned()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "records.db");
        await using (var store = new RecordStore(path, 3))
        {
            store.Request(new RequestRecord { At = DateTimeOffset.Now.AddDays(-5), Endpoint = "old" });
            store.Request(new RequestRecord { At = DateTimeOffset.Now.AddDays(-1), Endpoint = "recent" });
        }
        Assert.Equal(["recent"], RecordStore.Read(path, DateTimeOffset.MinValue).Requests.Select(r => r.Endpoint));
    }

    [Fact]
    public void DisabledStoreWritesNothing()
    {
        RecordStore.None.Event("start");
        Assert.False(RecordStore.None.Enabled);
    }

    [Fact]
    public void ReportFlagsUncleanExitsCrashesAndMemoryDrift()
    {
        var at = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.FromHours(8));
        var set = new RecordSet(
            [
                new EventRecord { At = at, Type = "start" },
                new EventRecord { At = at.AddMinutes(1), Type = "ready", Data = "{\"seconds\":40,\"attempt\":2}" },
                new EventRecord { At = at.AddMinutes(5), Type = "crash", Data = "{\"code\":-1,\"action\":\"restart\"}" },
                new EventRecord { At = at.AddMinutes(181), Type = "start" },
            ],
            [
                new RequestRecord { At = at.AddMinutes(3), Endpoint = "call", Status = 200, TotalMs = 1500, Cache = "restored", PromptMs = 300 },
                new RequestRecord { At = at.AddMinutes(4), Endpoint = "chat", Stream = true, Status = 503, Error = "Engine is restarting" },
            ],
            [
                new SampleRecord { At = at.AddMinutes(2), State = "ready", HostPrivateMib = 20 },
                new SampleRecord { At = at.AddMinutes(180), State = "ready", HostPrivateMib = 60 },
            ]);
        var report = RecordReport.Build(set, TimeSpan.FromMinutes(1));
        Assert.Contains("ended without a clean stop 1", report);
        Assert.Contains("crashes 1", report);
        Assert.Contains("retried 1", report);
        Assert.Contains("errors 503x1", report);
        Assert.Contains("restored 1", report);
        Assert.Matches(@"host private MiB\s+20\.0 -> 60\.0", report);
        Assert.Contains("Gaps      1 gaps", report);
    }
}
