using HomeLlm.Core.Gateway;
using HomeLlm.Core.Records;

namespace HomeLlm.App;

static class UiSnapshot
{
    public static object Build(HomeLlmService service, ServiceStatus status, LocalSettings settings, string? downloadProfile, string? downloadText)
    {
        var config = service.Config;
        var engine = status.Engine;
        var traffic = service.Traffic.Snapshot();
        var loaded = engine.Profile is { } reference ? config.Profiles.FirstOrDefault(p => p.Reference == reference) : null;
        var usage = service.Usage.SummarizePeriods();
        var inSlot = service.Engine.KvInSlot;
        var now = DateTime.UtcNow;
        return new
        {
            type = "status",
            status.Scheduler,
            engine = new
            {
                state = engine.State.ToString(),
                engine.Profile,
                engine.Error,
                engine.Restarts,
                engine.RamGib,
                engine.Queued,
                maxQueue = config.App.Gateway.MaxQueue,
                engine.LastCache,
                context = loaded?.Spec.Context,
                contextUsed = loaded is null ? null : traffic.ContextTokens,
            },
            profiles = config.Profiles.Select(p => new
            {
                p.Reference,
                model = p.Model.Name,
                p.Spec.Description,
                p.Spec.Context,
                p.Spec.Vision,
                kvCache = p.Spec.KvCache && config.App.KvCache.Enabled,
                downloaded = status.Profiles.FirstOrDefault(s => s.Reference == p.Reference)?.Downloaded ?? false,
            }),
            download = new { profile = downloadProfile, text = downloadText },
            system = new
            {
                ramUsedGib = status.System.RamUsedGib,
                ramTotalGib = status.System.RamTotalGib,
                status.System.Gpu,
            },
            kv = new
            {
                enabled = config.App.KvCache.Enabled,
                usedGib = engine.KvCache.UsedGib,
                maxGib = engine.KvCache.MaxGib,
                entries = service.Engine.KvEntries().Select(e => new
                {
                    e.Id,
                    model = e.Scope.LastIndexOf('-') is var dash and > 0 ? e.Scope[..dash] : e.Scope,
                    mib = Math.Round(e.Bytes / (double)(1 << 20), 1),
                    ageSeconds = (long)(now - e.LastUsedUtc).TotalSeconds,
                    inSlot = e.Id == inSlot,
                }),
            },
            status.Tailscale,
            gateway = status.GatewayUrl,
            monitor = HomeLlmService.MonitorUrl(status),
            traffic = new { @in = traffic.In, @out = traffic.Out },
            requests = traffic.Recent.Select(r => new
            {
                at = r.At.ToUnixTimeMilliseconds(),
                r.Endpoint,
                r.Session,
                r.Status,
                r.Error,
                r.Cache,
                r.Stream,
                prompt = r.PromptTokens,
                cached = r.CachedTokens,
                completion = r.CompletionTokens,
                ttftMs = r.FirstChunkMs ?? r.PromptMs,
                r.WaitMs,
                r.TotalMs,
                tps = r.GenTps,
            }),
            today = Totals(usage.Today),
            usage = new
            {
                today = Totals(usage.Today),
                week = Totals(usage.Week),
                month = Totals(usage.Month),
            },
            settings = new
            {
                settings.StartWithWindows,
                settings.AutoStart,
                settings.DefaultProfile,
                settings.KvEnabled,
                settings.KvMaxGib,
                settings.MaxQueue,
                settings.Records,
                settings.RestartNeeded,
            },
        };
    }

    static object Totals(UsageSummary summary) => new
    {
        summary.Requests,
        prompt = summary.PromptTokens,
        cached = summary.CachedTokens,
        completion = summary.CompletionTokens,
        savings = summary.CacheSavings,
        cost = summary.TotalCost,
    };
}
