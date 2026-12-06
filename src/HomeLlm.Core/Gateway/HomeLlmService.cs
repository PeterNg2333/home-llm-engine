using System.Text.Json.Nodes;
using HomeLlm.Core.Config;
using HomeLlm.Core.Engine;
using HomeLlm.Core.Processes;
using HomeLlm.Core.Records;
using HomeLlm.Core.Tunnel;
using Microsoft.AspNetCore.Builder;

namespace HomeLlm.Core.Gateway;

public sealed record SystemStatus(double RamUsedGib, double RamTotalGib, GpuInfo? Gpu);

public sealed record ProfileStatus(string Reference, string Description, bool Downloaded);

public sealed record ServiceStatus(
    EngineStatus Engine,
    TunnelStatus Tunnel,
    TailscaleStatus Tailscale,
    IReadOnlyList<ProfileStatus> Profiles,
    string GatewayUrl,
    SystemStatus System,
    SchedulerStatus Scheduler);

public sealed class HomeLlmService : IAsyncDisposable
{
    readonly WebApplication gateway;
    readonly WebApplication admin;
    readonly Sampler sampler;
    readonly CancellationTokenSource shutdown = new();
    readonly DateTime started = DateTime.UtcNow;
    bool disposed;

    HomeLlmService(HomeConfig config, EngineHost engine, TunnelHost tunnel)
    {
        Config = config;
        Engine = engine;
        Tunnel = tunnel;
        Tailscale = new TailscaleHost(() => GatewayPort > 0 ? GatewayPort : Config.App.Gateway.Port);
        Records = new RecordStore(config.DatabasePath, config.App.Records.KeepDays, config.App.Records.Enabled);
        Usage = new UsageStore(config.UsageDatabasePath);
        engine.Recorded += Records.Event;
        Scheduler = new ModelScheduler(config, engine);
        Scheduler.Recorded += Records.Event;
        sampler = new Sampler(engine, tunnel, Records);
        var maxBody = config.App.Gateway.MaxBodyMib * (1L << 20);
        gateway = HttpHost.Build(config.App.Gateway.Port, maxBody, config.Secret("api_key"), new GatewayEndpoints(config, engine, Scheduler, Records, Usage, Traffic, TimeSpan.FromSeconds(config.App.Gateway.KeepAliveSeconds)).RouteAsync);
        admin = HttpHost.Build(config.App.Admin.Port, maxBody, config.Secret("admin_token"), new AdminEndpoints(this, shutdown).RouteAsync);
    }

    public HomeConfig Config { get; }
    public EngineHost Engine { get; }
    public ModelScheduler Scheduler { get; }
    public TunnelHost Tunnel { get; }
    public TailscaleHost Tailscale { get; }
    public RecordStore Records { get; }
    public UsageStore Usage { get; }
    public TrafficMeter Traffic { get; } = new();
    public int GatewayPort { get; private set; }
    public int AdminPort { get; private set; }
    public CancellationToken ShutdownRequested => shutdown.Token;

    public static async Task<HomeLlmService> StartAsync(HomeConfig config, EngineHost? engine = null, TunnelHost? tunnel = null)
    {
        var service = new HomeLlmService(config, engine ?? new EngineHost(config), tunnel ?? new TunnelHost(config));
        try
        {
            await service.gateway.StartAsync();
            await service.admin.StartAsync();
        }
        catch
        {
            await service.DisposeAsync();
            throw;
        }
        service.GatewayPort = HttpHost.BoundPort(service.gateway);
        service.AdminPort = HttpHost.BoundPort(service.admin);
        service.Records.Event("start", new JsonObject
        {
            ["pid"] = Environment.ProcessId,
            ["host"] = Path.GetFileNameWithoutExtension(Environment.ProcessPath),
            ["runtime"] = config.App.Runtime.Tag,
        });
        service.sampler.Start(TimeSpan.FromSeconds(config.App.Records.SampleSeconds));
        return service;
    }

    public ServiceStatus Status()
    {
        var ram = SystemInfo.Ram();
        var profiles = Config.Profiles
            .Select(p => new ProfileStatus(p.Reference, p.Spec.Description, !Config.MissingFiles(p).Any()))
            .ToList();
        var schedule = Scheduler.Status();
        var engine = Engine.Status();
        return new ServiceStatus(
            engine with { Queued = engine.Queued + schedule.Queue.Sum(q => q.Requests) + (schedule.ActiveProfile is not null && engine.Queued == 0 ? 1 : 0) },
            Tunnel.Status(),
            Tailscale.Status(),
            profiles,
            $"http://127.0.0.1:{GatewayPort}/v1",
            new SystemStatus(ram.UsedGib, ram.TotalGib, SystemInfo.Gpu()),
            schedule);
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        await sampler.DisposeAsync();
        Records.Event("stop", new JsonObject { ["uptimeHours"] = Math.Round((DateTime.UtcNow - started).TotalHours, 2) });
        Tunnel.Stop();
        await Scheduler.DisposeAsync();
        await Engine.StopAsync();
        foreach (var app in new[] { gateway, admin })
        {
            try
            {
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await app.StopAsync(grace.Token);
            }
            catch (InvalidOperationException)
            {
            }
            await app.DisposeAsync();
        }
        Engine.Dispose();
        Tunnel.Dispose();
        Usage.Dispose();
        await Records.DisposeAsync();
    }
}
