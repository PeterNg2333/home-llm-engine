using Microsoft.AspNetCore.Http;

namespace HomeLlm.Core.Gateway;

sealed class AdminEndpoints(HomeLlmService service, CancellationTokenSource shutdown)
{
    public async Task RouteAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.Method == "GET" && request.Path.Value == "/admin/status")
        {
            await HttpHost.WriteJson(context, 200, service.Status());
            return;
        }
        if (request.Method != "POST")
        {
            throw new HttpProblem(404, "Unknown endpoint");
        }
        var body = await HttpHost.ReadObjectAsync(context);
        switch (request.Path.Value)
        {
            case "/admin/engine/start":
                await service.Scheduler.LoadAsync(body["profile"]?.GetValue<string>() ?? service.Config.App.Engine.DefaultProfile, context.RequestAborted);
                break;
            case "/admin/engine/auto":
                await service.Scheduler.SetAutoAsync(body["enabled"]?.GetValue<bool>() ?? true, context.RequestAborted);
                break;
            case "/admin/engine/stop":
                await service.Scheduler.StopAsync(context.RequestAborted);
                break;
            case "/admin/kv/clear":
                await service.Engine.ClearKvCacheAsync(context.RequestAborted);
                break;
            case "/admin/tunnel/start":
                service.Tunnel.Start();
                break;
            case "/admin/tunnel/stop":
                service.Tunnel.Stop();
                break;
            case "/admin/tailscale/start":
                service.Tailscale.Start();
                break;
            case "/admin/tailscale/stop":
                service.Tailscale.Stop();
                break;
            case "/admin/shutdown":
                await HttpHost.WriteJson(context, 200, new { ok = true });
                shutdown.Cancel();
                return;
            default:
                throw new HttpProblem(404, "Unknown endpoint");
        }
        await HttpHost.WriteJson(context, 200, service.Status());
    }
}
