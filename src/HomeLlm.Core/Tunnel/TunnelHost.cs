using System.ComponentModel;
using System.Text.RegularExpressions;
using HomeLlm.Core.Config;
using HomeLlm.Core.Processes;

namespace HomeLlm.Core.Tunnel;

public sealed record TunnelStatus(bool Running, string Mode, string? Url, string? Error);

public sealed partial class TunnelHost : IDisposable
{
    static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(10);
    const int MaxRestarts = 5;
    readonly HomeConfig config;
    readonly ManagedProcess process;
    readonly Lock gate = new();
    readonly Queue<DateTime> restarts = new();
    bool wanted;
    string? quickUrl;
    string? error;

    public TunnelHost(HomeConfig config)
    {
        this.config = config;
        process = new ManagedProcess("tunnel", config.LogsDir, config.App.Logs.Keep);
        process.Output += OnOutput;
        process.Exited += OnExited;
    }

    public void Start()
    {
        lock (gate)
        {
            if (process.Running)
            {
                return;
            }
            error = null;
            restarts.Clear();
            Launch();
            wanted = true;
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            wanted = false;
            quickUrl = null;
            error = null;
        }
        process.Stop(TimeSpan.FromSeconds(15));
    }

    public TunnelStatus Status()
    {
        lock (gate)
        {
            var mode = config.App.Tunnel.Mode;
            var url = mode == "quick" ? quickUrl : config.App.Tunnel.Hostname is { Length: > 0 } host ? host : null;
            return new TunnelStatus(process.Running, mode, url, error);
        }
    }

    public void Dispose() => Stop();

    void Launch()
    {
        quickUrl = null;
        var environment = new Dictionary<string, string?> { ["TUNNEL_TOKEN"] = null };
        var args = new List<string> { "tunnel", "--no-autoupdate" };
        switch (config.App.Tunnel.Mode)
        {
            case "named":
                environment["TUNNEL_TOKEN"] = Token()
                    ?? throw new InvalidOperationException("Named tunnel needs a token in data/state/tunnel_token or HOMELLM_TUNNEL_TOKEN");
                args.Add("run");
                break;
            case "quick":
                args.AddRange(["--url", $"http://127.0.0.1:{config.App.Gateway.Port}"]);
                break;
            default:
                throw new InvalidOperationException("tunnel.mode must be \"named\" or \"quick\"");
        }
        process.Start(Binary(), args, environment);
    }

    string Binary()
    {
        if (File.Exists(config.CloudflaredPath))
        {
            return config.CloudflaredPath;
        }
        var found = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, "cloudflared.exe"))
            .FirstOrDefault(File.Exists);
        return found ?? throw new InvalidOperationException($"cloudflared.exe not found in {Path.GetDirectoryName(config.CloudflaredPath)} or on PATH");
    }

    string? Token()
    {
        if (Environment.GetEnvironmentVariable("HOMELLM_TUNNEL_TOKEN") is { Length: > 0 } fromEnvironment)
        {
            return fromEnvironment.Trim();
        }
        var path = Path.Combine(config.StateDir, "tunnel_token");
        return File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } fromFile ? fromFile : null;
    }

    void OnOutput(string line)
    {
        var match = QuickUrl().Match(line);
        if (match.Success)
        {
            lock (gate)
            {
                quickUrl = match.Value;
            }
        }
    }

    void OnExited(int code)
    {
        lock (gate)
        {
            if (!wanted)
            {
                return;
            }
            var now = DateTime.UtcNow;
            while (restarts.Count > 0 && now - restarts.Peek() > RestartWindow)
            {
                restarts.Dequeue();
            }
            if (restarts.Count >= MaxRestarts)
            {
                wanted = false;
                error = $"cloudflared exited with code {code} repeatedly; see {process.LogPath}";
                return;
            }
            restarts.Enqueue(now);
            error = $"cloudflared exited with code {code}; restarting";
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            lock (gate)
            {
                if (!wanted || process.Running)
                {
                    return;
                }
                try
                {
                    Launch();
                }
                catch (Exception failure) when (failure is InvalidOperationException or Win32Exception)
                {
                    wanted = false;
                    error = failure.Message;
                }
            }
        });
    }

    [GeneratedRegex(@"https://[a-z0-9-]+\.trycloudflare\.com")]
    private static partial Regex QuickUrl();
}
