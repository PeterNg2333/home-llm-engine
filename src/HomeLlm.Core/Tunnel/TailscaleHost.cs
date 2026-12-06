using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeLlm.Core.Tunnel;

public sealed record TailscaleStatus(
    bool Installed,
    bool Connected,
    bool Serving,
    string? Ip,
    string? DnsName,
    string? Url,
    string? Error);

public sealed class TailscaleHost(Func<int> port)
{
    static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(5);
    readonly Lock gate = new();
    TailscaleStatus? cached;
    DateTime cachedAt;
    string? error;

    public TailscaleStatus Status(bool refresh = false)
    {
        lock (gate)
        {
            if (!refresh && cached is not null && DateTime.UtcNow - cachedAt < CacheDuration)
            {
                return cached;
            }
            cached = Query();
            cachedAt = DateTime.UtcNow;
            return cached;
        }
    }

    public void Start()
    {
        var currentPort = port();
        Execute("serve", "--bg", $"--tcp={currentPort}", $"tcp://127.0.0.1:{currentPort}");
    }

    public void Stop()
    {
        var currentPort = port();
        Execute("serve", $"--tcp={currentPort}", "off");
    }

    public static TailscaleStatus ParseStatus(string statusJson, string? serveJson, int port)
    {
        var statusNode = JsonNode.Parse(statusJson)?.AsObject();
        var backend = statusNode?["BackendState"]?.GetValue<string>();
        var online = statusNode?["Self"]?["Online"]?.GetValue<bool>() ?? false;
        var connected = string.Equals(backend, "Running", StringComparison.OrdinalIgnoreCase) && online;

        string? ip = null;
        if (statusNode?["TailscaleIPs"] is JsonArray ips)
        {
            var list = ips
                .Select(n => n?.GetValue<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Cast<string>()
                .ToList();
            ip = list.FirstOrDefault(s => !s.Contains(':')) ?? list.FirstOrDefault();
        }

        var dns = statusNode?["Self"]?["DNSName"]?.GetValue<string>()?.TrimEnd('.');
        if (string.IsNullOrWhiteSpace(dns))
        {
            dns = null;
        }

        var serving = false;
        if (!string.IsNullOrWhiteSpace(serveJson))
        {
            var serveNode = JsonNode.Parse(serveJson)?.AsObject();
            var forward = serveNode?["TCP"]?[port.ToString()]?["TCPForward"]?.GetValue<string>();
            serving = forward is { Length: > 0 }
                && (forward.Equals($"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase)
                    || forward.Equals($"localhost:{port}", StringComparison.OrdinalIgnoreCase));
        }

        var host = ip ?? dns;
        var url = connected && serving && host is not null ? $"http://{host}:{port}/v1" : null;
        return new TailscaleStatus(true, connected, serving, ip, dns, url, null);
    }

    void Execute(params string[] args)
    {
        var binary = Binary() ?? throw new InvalidOperationException("tailscale.exe not found");
        var result = Run(binary, 10000, args);
        lock (gate)
        {
            cachedAt = DateTime.MinValue;
            if (result.ExitCode != 0)
            {
                var detail = FirstNonEmpty(result.Error, result.Output) ?? $"tailscale exited with code {result.ExitCode}";
                error = detail;
                throw new InvalidOperationException(detail);
            }
            error = null;
        }
    }

    TailscaleStatus Query()
    {
        var binary = Binary();
        if (binary is null)
        {
            return new TailscaleStatus(false, false, false, null, null, null, null);
        }
        try
        {
            var statusResult = Run(binary, 5000, "status", "--json");
            if (statusResult.ExitCode != 0 || string.IsNullOrWhiteSpace(statusResult.Output))
            {
                var detail = FirstNonEmpty(statusResult.Error, statusResult.Output, error);
                return new TailscaleStatus(true, false, false, null, null, null, detail);
            }
            var serveResult = Run(binary, 5000, "serve", "status", "--json");
            var serveJson = serveResult.ExitCode == 0 ? serveResult.Output : null;
            var parsed = ParseStatus(statusResult.Output, serveJson, port());
            return error is not null ? parsed with { Error = error } : parsed;
        }
        catch (Exception failure) when (failure is Win32Exception or JsonException or InvalidOperationException)
        {
            return new TailscaleStatus(true, false, false, null, null, null, failure.Message);
        }
    }

    static string? Binary()
    {
        var fromPath = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, "tailscale.exe"))
            .FirstOrDefault(File.Exists);
        if (fromPath is not null)
        {
            return fromPath;
        }
        var programFiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        return File.Exists(programFiles) ? programFiles : null;
    }

    static (int ExitCode, string Output, string Error) Run(string binary, int timeoutMs, params string[] args)
    {
        var info = new ProcessStartInfo(binary)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start tailscale");
        var stderrTask = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(timeoutMs))
        {
            process.Kill();
            throw new InvalidOperationException("tailscale command timed out");
        }
        var stderr = stderrTask.GetAwaiter().GetResult();
        return (process.ExitCode, stdout.Trim(), stderr.Trim());
    }

    static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}
