using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeLlm.Core.Config;
using HomeLlm.Core.KvCache;
using HomeLlm.Core.Processes;

namespace HomeLlm.Core.Engine;

public enum EngineState
{
    Stopped,
    Loading,
    Ready,
    Restarting,
    Failed,
}

public sealed class BusyException(string message) : Exception(message);

public sealed class NotReadyException(string message) : Exception(message);

public sealed record SlotContext(LlamaClient Client, string? Profile, string? Cache, TimeSpan Waited, CancellationToken Token);

public sealed record EngineStatus(
    EngineState State,
    string? Profile,
    string? Error,
    double? RamGib,
    int Queued,
    int Restarts,
    string? LastCache,
    KvSummary KvCache,
    string? Log);

public sealed class EngineHost : IDisposable, IModelRuntime
{
    static readonly TimeSpan CrashWindow = TimeSpan.FromMinutes(10);
    readonly HomeConfig config;
    readonly ManagedProcess process;
    readonly SemaphoreSlim slot = new(1, 1);
    readonly Lock gate = new();
    readonly Queue<DateTime> crashes = new();
    LlamaClient client;
    CancellationTokenSource? lifetime;
    SessionCache? sessions;
    int waiting;

    public EngineHost(HomeConfig config, HttpClient? http = null)
    {
        this.config = config;
        process = new ManagedProcess("engine", config.LogsDir, config.App.Logs.Keep);
        process.Exited += OnExited;
        client = new LlamaClient(http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
            new Uri($"http://127.0.0.1:{config.App.Engine.Port}"), config.Secret("engine_key"));
    }

    public EngineState State { get; private set; }
    public string? Profile { get; private set; }
    public string? Error { get; private set; }
    public KvStore? Store => sessions?.Store;
    public string? LastCache { get; private set; }
    public event Action<string, JsonObject>? Recorded;

    public void Start(string reference)
    {
        var profile = config.Profile(reference);
        lock (gate)
        {
            if (State is EngineState.Loading or EngineState.Ready or EngineState.Restarting)
            {
                throw new InvalidOperationException("Engine is already running; stop it first");
            }
            var missing = config.MissingFiles(profile).ToList();
            if (missing.Count > 0)
            {
                throw new InvalidOperationException($"Missing {string.Join(", ", missing)}; download {reference} first");
            }
            var available = SystemInfo.Ram().AvailableGib;
            if (available < profile.Spec.MinFreeRamGib)
            {
                throw new InvalidOperationException($"Only {available:0.0} GiB RAM free; {reference} needs {profile.Spec.MinFreeRamGib} GiB");
            }
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == config.App.Engine.Port))
            {
                throw new InvalidOperationException($"Port {config.App.Engine.Port} is already in use");
            }
            sessions = config.App.KvCache.Enabled && profile.Spec.KvCache
                ? new SessionCache(new KvStore(config.KvCacheDir, config.App.KvCache.MaxGib, Scope(config, profile)), Record)
                : null;
            Profile = profile.Reference;
            Error = null;
            LastCache = null;
            crashes.Clear();
            lifetime = new CancellationTokenSource();
            var token = lifetime.Token;
            State = EngineState.Loading;
            Record("load", new JsonObject { ["profile"] = profile.Reference, ["ramFreeGib"] = available });
            _ = Task.Run(() => LoadAsync(profile, EngineState.Loading, token));
        }
    }

    public async Task StopAsync()
    {
        var held = await slot.WaitAsync(TimeSpan.FromSeconds(config.App.Engine.StopGraceSeconds));
        try
        {
            lock (gate)
            {
                var wasRunning = lifetime is not null;
                lifetime?.Cancel();
                lifetime = null;
                process.Stop(TimeSpan.FromSeconds(30));
                if (wasRunning)
                {
                    Record("stopped", new JsonObject { ["profile"] = Profile, ["drained"] = held });
                }
                State = EngineState.Stopped;
                Profile = null;
                Error = null;
                sessions?.Forget();
            }
        }
        finally
        {
            if (held)
            {
                slot.Release();
            }
        }
    }

    public async Task EnsureReadyAsync(string reference, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Profile != reference || State is EngineState.Stopped or EngineState.Failed)
        {
            var profile = config.Profile(reference);
            var missing = config.MissingFiles(profile).ToList();
            if (missing.Count > 0) throw new NotReadyException($"Missing {string.Join(", ", missing)}; download {reference} first");
            await StopAsync();
            ct.ThrowIfCancellationRequested();
            Start(reference);
        }
        try
        {
            while (Profile == reference && State is EngineState.Loading or EngineState.Restarting)
                await Task.Delay(50, ct);
            if (Profile != reference || State != EngineState.Ready) throw new NotReadyException(Error ?? "Model could not be loaded");
        }
        catch (OperationCanceledException)
        {
            await StopAsync();
            throw;
        }
    }

    public async Task<T> UseSlotAsync<T>(string? session, Func<SlotContext, Task<T>> work, CancellationToken ct)
    {
        if (Interlocked.Increment(ref waiting) > config.App.Gateway.MaxQueue + 1)
        {
            Interlocked.Decrement(ref waiting);
            throw new BusyException("Request queue is full");
        }
        try
        {
            var queuedAt = Stopwatch.GetTimestamp();
            if (!await slot.WaitAsync(TimeSpan.FromSeconds(config.App.Gateway.QueueTimeoutSeconds), ct))
            {
                throw new BusyException("Timed out waiting for the model");
            }
            var waited = Stopwatch.GetElapsedTime(queuedAt);
            try
            {
                if (State != EngineState.Ready)
                {
                    throw new NotReadyException($"Engine is {State.ToString().ToLowerInvariant()}");
                }
                var cache = sessions is null ? null : await sessions.RestoreAsync(client, session, ct);
                LastCache = cache ?? LastCache;
                var result = await work(new SlotContext(client, Profile, cache, waited, ct));
                if (sessions is not null && await sessions.SaveAsync(client, session) is { } failure)
                {
                    LastCache = failure;
                }
                return result;
            }
            finally
            {
                slot.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref waiting);
        }
    }

    public Task<JsonNode?> GetAsync(string path, CancellationToken ct) =>
        State == EngineState.Ready
            ? client.JsonAsync(HttpMethod.Get, path, null, ct)
            : throw new NotReadyException($"Engine is {State.ToString().ToLowerInvariant()}");

    public EngineStatus Status()
    {
        lock (gate)
        {
            return new EngineStatus(
                State,
                Profile,
                Error,
                process.WorkingSetGib(),
                Volatile.Read(ref waiting),
                crashes.Count,
                LastCache,
                Store?.Summary() ?? KvStore.Summarize(config.KvCacheDir, config.App.KvCache.MaxGib),
                process.LogPath);
        }
    }

    public Task ClearKvCacheAsync(CancellationToken ct = default) =>
        EditKvAsync(() =>
        {
            KvStore.ClearAll(config.KvCacheDir);
            sessions?.Forget();
            LastCache = null;
            Record("kvClear", new JsonObject());
        }, ct);

    public IReadOnlyList<KvEntry> KvEntries() => KvStore.Entries(config.KvCacheDir);

    public string? KvInSlot => sessions?.InSlotId;

    public Task DropKvAsync(string id, CancellationToken ct = default) =>
        EditKvAsync(() =>
        {
            KvStore.Delete(config.KvCacheDir, id);
            if (id == KvInSlot)
            {
                sessions?.Forget();
                LastCache = null;
            }
            Record("kvDrop", new JsonObject());
        }, ct);

    async Task EditKvAsync(Action edit, CancellationToken ct)
    {
        await slot.WaitAsync(ct);
        try
        {
            edit();
        }
        finally
        {
            slot.Release();
        }
    }

    public void Dispose() => process.Dispose();

    public static string Scope(HomeConfig config, ProfileRef profile)
    {
        var parts = new List<string>
        {
            config.App.Runtime.Tag,
            profile.Spec.Context.ToString(CultureInfo.InvariantCulture),
            JsonSerializer.Serialize(profile.Spec.Args),
        };
        parts.AddRange(config.Files(profile).Select(f => f.File.Sha256));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', parts))))[..12];
        return $"{profile.Model.Id}-{profile.Name}-{hash}";
    }

    public static (string Exe, List<string> Args) Command(HomeConfig config, ProfileRef profile, string? kvDirectory)
    {
        var engine = config.App.Engine;
        var args = new List<string>
        {
            "-m", config.FilePath(profile.Model, profile.Model.Weights.Files[0]),
            "--host", "127.0.0.1",
            "--port", engine.Port.ToString(CultureInfo.InvariantCulture),
            "--api-key-file", Path.Combine(config.StateDir, "engine_key"),
            "--alias", profile.Reference,
            "-c", profile.Spec.Context.ToString(CultureInfo.InvariantCulture),
            "-np", "1",
            "-t", engine.Threads.ToString(CultureInfo.InvariantCulture),
            "--cache-ram", "0",
            "--offline",
            "--no-webui",
            "--metrics",
        };
        if (profile.Spec.Vision && profile.Model.Mmproj is { } mmproj)
        {
            args.AddRange(["--mmproj", config.FilePath(profile.Model, mmproj.Files[0])]);
        }
        if (kvDirectory is not null)
        {
            args.AddRange(["--slot-save-path", kvDirectory]);
        }
        args.AddRange(profile.Spec.Args);
        return (config.ServerPath, args);
    }

    internal void Attach(LlamaClient fake, KvStore? store, string profile = "test/fake")
    {
        lock (gate)
        {
            client = fake;
            sessions = store is null ? null : new SessionCache(store, Record);
            Profile = profile;
            State = EngineState.Ready;
        }
    }

    internal void SetWaiting(int value) => Volatile.Write(ref waiting, value);

    async Task LoadAsync(ProfileRef profile, EngineState during, CancellationToken token)
    {
        var attempts = config.App.Engine.LoadRetries + 1;
        var began = Stopwatch.GetTimestamp();
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            lock (gate)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }
                process.Stop(TimeSpan.FromSeconds(15));
                State = during;
                var (exe, args) = Command(config, profile, Store?.SessionDirectory);
                try
                {
                    process.Start(exe, args);
                }
                catch (Exception failure) when (failure is Win32Exception or InvalidOperationException)
                {
                    Error = failure.Message;
                    State = EngineState.Failed;
                    Record("failed", new JsonObject { ["profile"] = profile.Reference, ["error"] = failure.Message });
                    return;
                }
            }
            var error = await WaitReadyAsync(token);
            lock (gate)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }
                if (error is null)
                {
                    Record("ready", new JsonObject
                    {
                        ["profile"] = profile.Reference,
                        ["attempt"] = attempt,
                        ["seconds"] = Math.Round(Stopwatch.GetElapsedTime(began).TotalSeconds, 1),
                        ["engineRamGib"] = process.WorkingSetGib(),
                    });
                    Error = null;
                    State = EngineState.Ready;
                    return;
                }
                process.Stop(TimeSpan.FromSeconds(15));
                Error = attempt < attempts ? $"Attempt {attempt} of {attempts} failed: {error}" : error;
                Record("loadFailed", new JsonObject
                {
                    ["profile"] = profile.Reference,
                    ["attempt"] = attempt,
                    ["of"] = attempts,
                    ["error"] = error,
                    ["log"] = process.LogPath,
                });
            }
        }
        lock (gate)
        {
            if (!token.IsCancellationRequested)
            {
                Record("failed", new JsonObject { ["profile"] = profile.Reference, ["error"] = Error });
                State = EngineState.Failed;
            }
        }
    }

    async Task<string?> WaitReadyAsync(CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddSeconds(config.App.Engine.LoadTimeoutSeconds);
        while (!token.IsCancellationRequested)
        {
            if (!process.Running)
            {
                return $"Engine exited during load; see {process.LogPath}";
            }
            if (DateTime.UtcNow > deadline)
            {
                return "Engine load timed out";
            }
            try
            {
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
                probe.CancelAfter(TimeSpan.FromSeconds(5));
                var health = await client.JsonAsync(HttpMethod.Get, "/health", null, probe.Token);
                if (health?["status"]?.GetValue<string>() == "ok")
                {
                    return null;
                }
            }
            catch (Exception probeError) when (probeError is HttpRequestException or LlamaException or OperationCanceledException or JsonException)
            {
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
            catch (OperationCanceledException)
            {
            }
        }
        return "Cancelled";
    }

    void OnExited(int code)
    {
        lock (gate)
        {
            if (State != EngineState.Ready || lifetime is null || Profile is null)
            {
                return;
            }
            var now = DateTime.UtcNow;
            while (crashes.Count > 0 && now - crashes.Peek() > CrashWindow)
            {
                crashes.Dequeue();
            }
            sessions?.Forget();
            var exit = new JsonObject { ["profile"] = Profile, ["code"] = code, ["recent"] = crashes.Count + 1, ["log"] = process.LogPath };
            if (crashes.Count >= config.App.Engine.MaxRestarts)
            {
                exit["action"] = "failed";
                Record("crash", exit);
                Error = $"Engine exited with code {code}, {crashes.Count + 1} times within 10 minutes; see {process.LogPath}";
                State = EngineState.Failed;
                return;
            }
            exit["action"] = "restart";
            Record("crash", exit);
            crashes.Enqueue(now);
            Error = $"Engine exited with code {code}; restarting";
            State = EngineState.Restarting;
            var profile = config.Profile(Profile);
            var token = lifetime.Token;
            _ = Task.Run(() => LoadAsync(profile, EngineState.Restarting, token));
        }
    }

    void Record(string type, JsonObject fields) => Recorded?.Invoke(type, fields);
}
