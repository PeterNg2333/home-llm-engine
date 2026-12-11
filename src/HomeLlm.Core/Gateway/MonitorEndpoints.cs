using Microsoft.AspNetCore.Http;
using HomeLlm.Core.Engine;

namespace HomeLlm.Core.Gateway;

sealed class MonitorEndpoints(HomeLlmService service)
{
    static readonly Dictionary<string, (string Name, string Type)> Assets = new(StringComparer.Ordinal)
    {
        ["/monitor"] = ("index.html", "text/html"),
        ["/monitor/"] = ("index.html", "text/html"),
        ["/monitor/app.js"] = ("app.js", "text/javascript"),
        ["/monitor/app.css"] = ("app.css", "text/css"),
        ["/monitor/format.js"] = ("format.js", "text/javascript"),
        ["/monitor/remote.js"] = ("remote.js", "text/javascript"),
    };

    public static bool IsMonitor(HttpContext context) => context.Request.Path.StartsWithSegments("/monitor");
    public static bool IsPublicAsset(HttpContext context) =>
        context.Request.Method == "GET" && Assets.ContainsKey(context.Request.Path.Value ?? "");

    public async Task RouteAsync(HttpContext context)
    {
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'; form-action 'none'; frame-ancestors 'none'; base-uri 'none'";
        if (IsPublicAsset(context))
        {
            if (context.Request.Path == "/monitor")
            {
                response.Redirect("/monitor/");
                return;
            }
            var asset = Assets[context.Request.Path.Value!];
            await using var stream = typeof(MonitorEndpoints).Assembly.GetManifestResourceStream("monitor/" + asset.Name)
                ?? throw new HttpProblem(404, "Unknown asset");
            response.ContentType = asset.Type + "; charset=utf-8";
            await stream.CopyToAsync(response.Body, context.RequestAborted);
            return;
        }
        switch ((context.Request.Method, context.Request.Path.Value))
        {
            case ("GET", "/monitor/status"):
                var status = service.Status();
                var engine = status.Engine;
                var traffic = service.Traffic.Snapshot();
                var loaded = service.Config.Profiles.FirstOrDefault(p => p.Reference == engine.Profile);
                await HttpHost.WriteJson(context, 200, new
                {
                    at = DateTimeOffset.UtcNow,
                    engine = new
                    {
                        engine.State, engine.Profile, engine.RamGib, engine.Queued, engine.Restarts,
                        context = loaded?.Spec.Context,
                        contextUsed = loaded is null ? null : traffic.ContextTokens,
                        maxQueue = service.Config.App.Gateway.MaxQueue,
                        kvCache = new { engine.KvCache.Sessions, engine.KvCache.UsedGib, engine.KvCache.MaxGib },
                    },
                    status.System,
                    status.Scheduler,
                    profiles = service.Config.Profiles.Select(p => new
                    {
                        p.Reference, model = p.Model.Name, p.Spec.Description, p.Spec.Context, p.Spec.Vision,
                        kvCache = p.Spec.KvCache && service.Config.App.KvCache.Enabled,
                        downloaded = status.Profiles.First(s => s.Reference == p.Reference).Downloaded,
                    }),
                    kvEnabled = service.Config.App.KvCache.Enabled,
                    remoteOff = service.Scheduler.RemoteOff,
                    canRestart = engine.State == EngineState.Ready && engine.Profile is not null
                        && !status.Scheduler.ChangingMode && !service.Scheduler.RemoteOff,
                    usage = service.Usage.SummarizePeriods(),
                    traffic = new { input = traffic.In, output = traffic.Out },
                    requests = traffic.Recent.Select(r => new
                    {
                        r.At, r.Endpoint, r.Status, r.Stream, r.PromptTokens, r.CachedTokens, r.CompletionTokens,
                        r.WaitMs, r.TotalMs, r.GenTps,
                        ttftMs = r.FirstChunkMs ?? r.PromptMs,
                    }),
                });
                return;
            case ("POST", "/monitor/off"):
                await service.Scheduler.RemoteStopAsync(context.RequestAborted);
                service.Records.Event("remoteOff");
                await HttpHost.WriteJson(context, 200, new { ok = true });
                return;
            case ("POST", "/monitor/restart"):
                await service.RequestRestartAsync(context.RequestAborted);
                service.Records.Event("remoteRestart");
                await HttpHost.WriteJson(context, 202, new { ok = true });
                return;
            default:
                throw new HttpProblem(403, "Remote monitor only permits status, Off and restart of an already running model");
        }
    }
}
