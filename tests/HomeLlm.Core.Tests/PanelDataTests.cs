using HomeLlm.Core.KvCache;
using HomeLlm.Core.Processes;
using HomeLlm.Core.Records;

namespace HomeLlm.Core.Tests;

public sealed class TrafficMeterTests
{
    DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_000_000);

    [Fact]
    public void CurrentSecondAppearsAtTheNewestEndOfTheGraph()
    {
        var meter = new TrafficMeter(() => now);
        meter.Generated(7);
        var snapshot = meter.Snapshot();
        Assert.Equal(7, snapshot.Out[^1]);
        Assert.Equal(0, snapshot.Out[0]);
        now = now.AddSeconds(1);
        Assert.Equal(7, meter.Snapshot().Out[^2]);
    }

    [Fact]
    public void CompletedRequestIsSpreadOverItsPromptAndGenerationTime()
    {
        var meter = new TrafficMeter(() => now);
        meter.Snapshot();
        now = now.AddSeconds(4);
        meter.Complete(new RequestRecord { PromptTokens = 3000, CachedTokens = 1000, PromptMs = 1000, CompletionTokens = 200, PredictedMs = 2000 });
        now = now.AddSeconds(1);
        var snapshot = meter.Snapshot();
        Assert.Equal([2000, 100, 100, 0, 0], snapshot.In[^5..].Zip(snapshot.Out[^5..], (i, o) => i + o));
        Assert.Equal(2000, snapshot.In.Sum());
        Assert.Equal(200, snapshot.Out.Sum());
        Assert.Equal(3200, snapshot.ContextTokens);
    }

    [Fact]
    public void StreamedTokensCountLiveAndAreNotCountedAgain()
    {
        var meter = new TrafficMeter(() => now);
        var request = new RequestRecord { Stream = true, CompletionTokens = 2, PredictedMs = 100 };
        meter.Generated(request, 1);
        meter.Generated(request, 2);
        meter.Complete(request);
        now = now.AddSeconds(1);
        Assert.Equal(2, meter.Snapshot().Out.Sum());
    }

    [Fact]
    public void CumulativeCountsIgnoreDuplicatesAndReconcileMissingFinalTokens()
    {
        var meter = new TrafficMeter(() => now);
        var request = new RequestRecord { Stream = true, CompletionTokens = 10 };
        meter.Generated(request, 3);
        meter.Generated(request, 3);
        meter.Generated(request, 2);
        meter.Generated(request, 7);
        Assert.Equal(7, meter.Snapshot().Out[^1]);
        meter.Complete(request);
        Assert.Equal(10, meter.Snapshot().Out.Sum());
    }

    [Fact]
    public void OldSecondsExpire()
    {
        var meter = new TrafficMeter(() => now);
        meter.Generated(5);
        now = now.AddSeconds(TrafficMeter.Seconds + 1);
        Assert.Equal(0, meter.Snapshot().Out.Sum());
    }
}

public sealed class PanelDataTests
{
    [Theory]
    [InlineData("../x.bin")]
    [InlineData("scope/../../x.bin")]
    [InlineData("scope/x.txt")]
    [InlineData("x.bin")]
    public void KvDeleteRejectsAnythingButAnEntryId(string id)
    {
        Assert.Throws<ArgumentException>(() => KvStore.Delete(Path.GetTempPath(), id));
    }

    [Fact]
    public void KvDeleteRemovesOneEntry()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "scope"));
            File.WriteAllBytes(Path.Combine(root, "scope", "a.bin"), [1, 2]);
            File.WriteAllBytes(Path.Combine(root, "scope", "b.bin"), [1]);
            Assert.Equal(2, KvStore.Entries(root).Count);
            KvStore.Delete(root, "scope/a.bin");
            Assert.Equal("scope/b.bin", Assert.Single(KvStore.Entries(root)).Id);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void GpuLineParsesOptionalFields()
    {
        var full = SystemInfo.ParseGpu("14745, 16303, 87, 61, 231.40, NVIDIA GeForce RTX 5070 Ti\n");
        Assert.Equal(new GpuInfo(14.4, 15.92, 87, 61, 231.4, "NVIDIA GeForce RTX 5070 Ti"), full);
        var partial = SystemInfo.ParseGpu("1024, 2048, [N/A], 50, [N/A], GPU");
        Assert.Null(partial.Utilization);
        Assert.Null(partial.PowerW);
        Assert.Equal(1, partial.UsedGib);
    }
}
