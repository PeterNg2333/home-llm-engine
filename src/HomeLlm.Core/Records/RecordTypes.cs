namespace HomeLlm.Core.Records;

public sealed class RequestRecord
{
    internal int StreamedTokens { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
    public string Endpoint { get; set; } = "";
    public bool Stream { get; set; }
    public bool Tools { get; set; }
    public int Images { get; set; }
    public string? Session { get; set; }
    public int Status { get; set; }
    public string? Error { get; set; }
    public string? Cache { get; set; }
    public double? WaitMs { get; set; }
    public double? TotalMs { get; set; }
    public double? FirstChunkMs { get; set; }
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }
    public int? CachedTokens { get; set; }
    public double? PromptMs { get; set; }
    public double? PredictedMs { get; set; }
    public double? GenTps { get; set; }
    public string? Finish { get; set; }
}

public sealed class SampleRecord
{
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
    public string State { get; set; } = "";
    public string? Profile { get; set; }
    public int Queued { get; set; }
    public int Restarts { get; set; }
    public double? EngineRamGib { get; set; }
    public double HostPrivateMib { get; set; }
    public int HostHandles { get; set; }
    public int HostThreads { get; set; }
    public double GcHeapMib { get; set; }
    public double RamUsedGib { get; set; }
    public double RamTotalGib { get; set; }
    public double? VramUsedGib { get; set; }
    public double? VramTotalGib { get; set; }
    public double KvGib { get; set; }
    public int KvSessions { get; set; }
    public bool Tunnel { get; set; }
}

public sealed class EventRecord
{
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
    public string Type { get; set; } = "";
    public string? Data { get; set; }
}

public sealed record RecordSet(
    IReadOnlyList<EventRecord> Events,
    IReadOnlyList<RequestRecord> Requests,
    IReadOnlyList<SampleRecord> Samples);
