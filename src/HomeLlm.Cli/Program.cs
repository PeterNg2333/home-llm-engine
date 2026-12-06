using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeLlm.Core.Config;
using HomeLlm.Core.Download;
using HomeLlm.Core.Gateway;
using HomeLlm.Core.Records;

const string Usage = """
    Usage: homellm <command>

      profiles                          list profiles and whether they are downloaded
      download <model | model/profile>  fetch and verify runtime and model files
      download --cloudflared            fetch cloudflared
      serve [model/profile]             run the service without the UI (Ctrl+C to stop)
      start [model/profile]             load a profile into the running service
      stop                              unload the model
      status                            show service status as JSON
      call "<prompt>" [--session id] [--thinking off|low|high|xhigh] [--max-tokens n]
      tunnel start | stop
      kv clear                          delete all KV cache snapshots
      key                               print the gateway API key
      report [--hours n | --all]        summarise data/homellm.db (default: last 24 hours)
      soak [--hours n] [--pause s] [--workers n]
                                        send mixed agent and one-shot traffic for a soak test
      shutdown                          stop tunnel, model and service
    """;

try
{
    return await RunAsync(args);
}
catch (Exception error) when (error is InvalidOperationException or ArgumentException or InvalidDataException or IOException or HttpRequestException or FormatException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static async Task<int> RunAsync(string[] args)
{
    Console.OutputEncoding = Encoding.UTF8;
    var positional = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
    var command = positional.FirstOrDefault();
    if (command is null or "help")
    {
        Console.WriteLine(Usage);
        return command is null ? 1 : 0;
    }
    var config = HomeConfig.Load();
    var target = positional.ElementAtOrDefault(1);
    switch (command)
    {
        case "profiles":
            foreach (var profile in config.Profiles)
            {
                var missing = config.MissingFiles(profile).Any() ? "not downloaded" : "ready";
                Console.WriteLine($"{profile.Reference,-28} {missing,-15} {profile.Spec.Description}");
            }
            break;
        case "download":
            await DownloadAsync(config, target, args.Contains("--cloudflared"));
            break;
        case "serve":
            await ServeAsync(config, target);
            break;
        case "start":
            await Admin(config, "/admin/engine/start", new JsonObject { ["profile"] = target ?? config.App.Engine.DefaultProfile });
            return await WaitReadyAsync(config);
        case "stop":
            await Admin(config, "/admin/engine/stop", new JsonObject());
            Console.WriteLine("Model unloaded");
            break;
        case "status":
            Console.WriteLine(Pretty(await Admin(config, "/admin/status")));
            break;
        case "shutdown":
            await Admin(config, "/admin/shutdown", new JsonObject());
            Console.WriteLine("Service stopping");
            break;
        case "tunnel" when target is "start" or "stop":
            var status = await Admin(config, $"/admin/tunnel/{target}", new JsonObject());
            Console.WriteLine(Pretty(status?["tunnel"]));
            break;
        case "kv" when target is "clear":
            await Admin(config, "/admin/kv/clear", new JsonObject());
            Console.WriteLine("KV cache cleared");
            break;
        case "key":
            Console.WriteLine(config.Secret("api_key"));
            break;
        case "call" when target is not null:
            return await CallAsync(config, target, args);
        case "report":
            var since = args.Contains("--all")
                ? DateTimeOffset.MinValue
                : DateTimeOffset.Now.AddHours(-double.Parse(Option(args, "--hours") ?? "24", System.Globalization.CultureInfo.InvariantCulture));
            var records = RecordStore.Read(config.DatabasePath, since);
            Console.WriteLine(RecordReport.Build(records, TimeSpan.FromSeconds(Math.Max(config.App.Records.SampleSeconds, 1))));
            break;
        case "soak":
        {
            using var cancel = CancelOnCtrlC();
            var soak = new Soak(
                config,
                TimeSpan.FromHours(double.Parse(Option(args, "--hours") ?? "8", System.Globalization.CultureInfo.InvariantCulture)),
                TimeSpan.FromSeconds(double.Parse(Option(args, "--pause") ?? "5", System.Globalization.CultureInfo.InvariantCulture)),
                int.Parse(Option(args, "--workers") ?? "1", System.Globalization.CultureInfo.InvariantCulture),
                Environment.TickCount);
            return await soak.RunAsync(cancel.Token);
        }
        default:
            Console.Error.WriteLine(Usage);
            return 1;
    }
    return 0;
}

static async Task DownloadAsync(HomeConfig config, string? target, bool cloudflared)
{
    using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    var downloader = new Downloader(http, new ConsoleProgress());
    var pipeline = new DownloadPipeline(config, downloader);
    using var cancel = CancelOnCtrlC();
    if (cloudflared)
    {
        await pipeline.CloudflaredAsync(cancel.Token);
    }
    if (target is not null || !cloudflared)
    {
        await pipeline.TargetAsync(target ?? config.App.Engine.DefaultProfile, cancel.Token);
    }
}

static async Task ServeAsync(HomeConfig config, string? profile)
{
    await using var service = await HomeLlmService.StartAsync(config);
    Console.WriteLine($"Gateway http://127.0.0.1:{service.GatewayPort}/v1  Admin http://127.0.0.1:{service.AdminPort}");
    if (profile is not null)
    {
        service.Engine.Start(profile);
        Console.WriteLine($"Loading {profile}");
    }
    using var cancel = CancelOnCtrlC();
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token, service.ShutdownRequested);
    try
    {
        await Task.Delay(Timeout.Infinite, stop.Token);
    }
    catch (OperationCanceledException)
    {
    }
    Console.WriteLine("Stopping");
}

static async Task<int> WaitReadyAsync(HomeConfig config)
{
    while (true)
    {
        var engine = (await Admin(config, "/admin/status"))?["engine"];
        var state = engine?["state"]?.GetValue<string>();
        if (state is not ("loading" or "restarting"))
        {
            Console.WriteLine(state == "ready" ? $"Ready: {engine?["profile"]}" : $"{state}: {engine?["error"]}");
            return state == "ready" ? 0 : 1;
        }
        await Task.Delay(TimeSpan.FromSeconds(2));
    }
}

static async Task<int> CallAsync(HomeConfig config, string prompt, string[] args)
{
    var body = new JsonObject
    {
        ["prompt"] = prompt,
        ["thinking"] = Option(args, "--thinking") ?? "off",
        ["max_tokens"] = int.Parse(Option(args, "--max-tokens") ?? "1024"),
    };
    if (Option(args, "--session") is { } session)
    {
        body["session_id"] = session;
    }
    var result = await Send(config, config.App.Gateway.Port, "api_key", "/v1/call", body);
    Console.WriteLine(result?["text"]?.GetValue<string>());
    var summary = new JsonObject
    {
        ["finish_reason"] = result?["finish_reason"]?.DeepClone(),
        ["usage"] = result?["usage"]?.DeepClone(),
        ["cache"] = result?["cache"]?.DeepClone(),
    };
    Console.Error.WriteLine(summary.ToJsonString());
    return 0;
}

static string? Option(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

static Task<JsonNode?> Admin(HomeConfig config, string path, JsonNode? body = null) =>
    Send(config, config.App.Admin.Port, "admin_token", path, body);

static async Task<JsonNode?> Send(HomeConfig config, int port, string secret, string path, JsonNode? body)
{
    using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
    var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, $"http://127.0.0.1:{port}{path}");
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Secret(secret));
    if (body is not null)
    {
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
    }
    HttpResponseMessage response;
    try
    {
        response = await http.SendAsync(request);
    }
    catch (HttpRequestException)
    {
        throw new InvalidOperationException("Cannot reach the service. Open the HomeLlm app or run: homellm serve");
    }
    using (response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return response.IsSuccessStatusCode
            ? JsonNode.Parse(text)
            : throw new InvalidOperationException($"HTTP {(int)response.StatusCode}: {text}");
    }
}

static string Pretty(JsonNode? node) => node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "null";

static CancellationTokenSource CancelOnCtrlC()
{
    var cancel = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cancel.Cancel();
    };
    return cancel;
}

sealed class ConsoleProgress : IProgress<DownloadProgress>
{
    readonly Lock gate = new();

    public void Report(DownloadProgress value)
    {
        var size = value.Total is { } total
            ? $" {value.Done / (double)(1L << 30):0.00}/{total / (double)(1L << 30):0.00} GiB"
            : "";
        lock (gate)
        {
            Console.WriteLine($"{value.File}: {value.Stage}{size}");
        }
    }
}
