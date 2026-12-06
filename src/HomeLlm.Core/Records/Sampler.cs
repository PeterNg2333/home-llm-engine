using System.Diagnostics;
using System.Text.Json.Nodes;
using HomeLlm.Core.Engine;
using HomeLlm.Core.Processes;
using HomeLlm.Core.Tunnel;

namespace HomeLlm.Core.Records;

public sealed class Sampler(EngineHost engine, TunnelHost tunnel, RecordStore records) : IAsyncDisposable
{
    readonly CancellationTokenSource stop = new();
    Task? loop;

    public void Start(TimeSpan interval)
    {
        if (records.Enabled && interval > TimeSpan.Zero)
        {
            loop = Task.Run(() => LoopAsync(interval));
        }
    }

    public SampleRecord Sample()
    {
        var status = engine.Status();
        var ram = SystemInfo.Ram();
        var gpu = SystemInfo.Gpu();
        using var self = Process.GetCurrentProcess();
        return new SampleRecord
        {
            State = status.State.ToString().ToLowerInvariant(),
            Profile = status.Profile,
            Queued = status.Queued,
            Restarts = status.Restarts,
            EngineRamGib = status.RamGib,
            HostPrivateMib = Math.Round(self.PrivateMemorySize64 / (double)(1L << 20), 1),
            HostHandles = self.HandleCount,
            HostThreads = self.Threads.Count,
            GcHeapMib = Math.Round(GC.GetTotalMemory(false) / (double)(1L << 20), 1),
            RamUsedGib = ram.UsedGib,
            RamTotalGib = ram.TotalGib,
            VramUsedGib = gpu?.UsedGib,
            VramTotalGib = gpu?.TotalGib,
            KvGib = status.KvCache.UsedGib,
            KvSessions = status.KvCache.Sessions,
            Tunnel = tunnel.Status().Running,
        };
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        if (loop is not null)
        {
            await loop;
        }
        stop.Dispose();
    }

    async Task LoopAsync(TimeSpan interval)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            do
            {
                try
                {
                    records.Sample(Sample());
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    records.Event("sampleError", new JsonObject { ["error"] = error.Message });
                }
            }
            while (await timer.WaitForNextTickAsync(stop.Token));
        }
        catch (OperationCanceledException)
        {
        }
    }
}
