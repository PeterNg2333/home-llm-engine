namespace HomeLlm.Core.Config;

public sealed record AppSettings
{
    public PathSettings Paths { get; init; } = new();
    public RuntimeSettings Runtime { get; init; } = new();
    public EngineSettings Engine { get; init; } = new();
    public GatewaySettings Gateway { get; init; } = new();
    public AdminSettings Admin { get; init; } = new();
    public KvCacheSettings KvCache { get; init; } = new();
    public TunnelSettings Tunnel { get; init; } = new();
    public DownloadSettings Download { get; init; } = new();
    public LogSettings Logs { get; init; } = new();
    public RecordSettings Records { get; init; } = new();
}

public sealed record PathSettings
{
    public string Data { get; init; } = "data";
    public string? Models { get; init; }
    public string? KvCache { get; init; }
}

public sealed record RuntimeSettings
{
    public string Tag { get; init; } = "";
    public string Server { get; init; } = "llama-server.exe";
    public List<RemoteFile> Assets { get; init; } = [];
}

public sealed record RemoteFile
{
    public string Name { get; init; } = "";
    public string Url { get; init; } = "";
    public string Sha256 { get; init; } = "";
}

public sealed record EngineSettings
{
    public string DefaultProfile { get; init; } = "";
    public bool AutoStart { get; init; }
    public bool AutoLoad { get; init; }
    public SchedulingSettings Scheduling { get; init; } = new();
    public int Port { get; init; } = 8088;
    public int Threads { get; init; } = 8;
    public int LoadTimeoutSeconds { get; init; } = 240;
    public int LoadRetries { get; init; } = 2;
    public int MaxRestarts { get; init; } = 3;
    public int StopGraceSeconds { get; init; } = 60;
}

public sealed record SchedulingSettings
{
    public double BatchSeconds { get; init; } = 120;
    public double FairnessSeconds { get; init; } = 180;
    public double SwitchIdleSeconds { get; init; } = 5;
}

public sealed record GatewaySettings
{
    public string? SystemPromptFile { get; init; }
    public int Port { get; init; } = 8089;
    public int MaxQueue { get; init; } = 8;
    public int QueueTimeoutSeconds { get; init; } = 600;
    public int MaxBodyMib { get; init; } = 20;
    public double KeepAliveSeconds { get; init; } = 20;
}

public sealed record AdminSettings
{
    public int Port { get; init; } = 8090;
}

public sealed record KvCacheSettings
{
    public bool Enabled { get; init; } = true;
    public double MaxGib { get; init; } = 8;
}

public sealed record TunnelSettings
{
    public string Mode { get; init; } = "named";
    public string Hostname { get; init; } = "";
}

public sealed record DownloadSettings
{
    public int ParallelFiles { get; init; } = 4;
}

public sealed record LogSettings
{
    public int Keep { get; init; } = 10;
}

public sealed record RecordSettings
{
    public bool Enabled { get; init; } = true;
    public int SampleSeconds { get; init; } = 60;
    public int KeepDays { get; init; } = 30;
}
