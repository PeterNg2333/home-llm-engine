using System.Diagnostics;
using System.Text.Json.Nodes;
using HomeLlm.Core.Config;

namespace HomeLlm.Core.Engine;

public interface IModelRuntime
{
    string? Profile { get; }
    EngineState State { get; }
    Task EnsureReadyAsync(string profile, CancellationToken ct);
    Task StopAsync();
}

public sealed record ModelQueueStatus(string Profile, int Requests, double OldestWaitSeconds);
public sealed record SchedulerStatus(bool AutoLoad, bool ChangingMode, string? ActiveProfile, string? NextProfile, IReadOnlyList<ModelQueueStatus> Queue);
public sealed record RestartPlan(string Profile, bool AutoLoad);
public sealed class ModelControlConflictException(string message) : Exception(message);

public sealed class ModelScheduler : IAsyncDisposable
{
    sealed class Job
    {
        public required string Profile { get; init; }
        public required DateTimeOffset At { get; init; }
        public required CancellationToken RequestToken { get; init; }
        public required CancellationToken WaitToken { get; init; }
        public required Action EndQueueTimeout { get; init; }
        public required Func<TimeSpan, CancellationToken, Task> Execute { get; init; }
        public required Action<Exception> Fail { get; init; }
    }

    readonly HomeConfig config;
    readonly IModelRuntime runtime;
    readonly Func<DateTimeOffset> clock;
    readonly Lock gate = new();
    readonly List<Job> pending = [];
    readonly SemaphoreSlim signal = new(0, 1);
    readonly SemaphoreSlim execution = new(1, 1);
    readonly SemaphoreSlim controls = new(1, 1);
    readonly CancellationTokenSource shutdown = new();
    readonly Task worker;
    readonly TimeSpan batch;
    readonly TimeSpan fairness;
    readonly TimeSpan idleGrace;
    DateTimeOffset readyAt;
    DateTimeOffset idleAt;
    Job? active;
    string? nextProfile;
    bool autoLoad;
    bool changingMode;
    bool remoteOff;
    bool restarting;
    bool disposed;

    public ModelScheduler(HomeConfig config, IModelRuntime runtime, Func<DateTimeOffset>? clock = null, bool startSuspended = false)
    {
        this.config = config;
        this.runtime = runtime;
        var origin = DateTimeOffset.UtcNow;
        var timestamp = Stopwatch.GetTimestamp();
        this.clock = clock ?? (() => origin + Stopwatch.GetElapsedTime(timestamp));
        var settings = config.App.Engine.Scheduling;
        if (!double.IsFinite(settings.BatchSeconds) || settings.BatchSeconds <= 0
            || !double.IsFinite(settings.FairnessSeconds) || settings.FairnessSeconds <= 0
            || !double.IsFinite(settings.SwitchIdleSeconds) || settings.SwitchIdleSeconds < 0)
        {
            throw new ArgumentException("Scheduling requires positive batch/fairness seconds and nonnegative switch idle seconds");
        }
        batch = TimeSpan.FromSeconds(settings.BatchSeconds);
        fairness = TimeSpan.FromSeconds(settings.FairnessSeconds);
        idleGrace = TimeSpan.FromSeconds(settings.SwitchIdleSeconds);
        remoteOff = File.Exists(RemoteOffPath);
        autoLoad = config.App.Engine.AutoLoad && !remoteOff && !startSuspended;
        readyAt = idleAt = this.clock();
        worker = Task.Run(WorkAsync);
    }

    public event Action<string, JsonObject>? Recorded;
    string RemoteOffPath => Path.Combine(config.StateDir, "remote_off");
    public bool RemoteOff { get { lock (gate) return remoteOff; } }

    public async Task<T> RunAsync<T>(string? model, Func<string, TimeSpan, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        var profile = Resolve(model);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown.Token);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
        waiting.CancelAfter(TimeSpan.FromSeconds(config.App.Gateway.QueueTimeoutSeconds));
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = new Job
        {
            Profile = profile, At = clock(), RequestToken = request.Token, WaitToken = waiting.Token,
            EndQueueTimeout = () => waiting.CancelAfter(Timeout.InfiniteTimeSpan),
            Execute = async (wait, token) => result.TrySetResult(await work(profile, wait, token)),
            Fail = error =>
            {
                if (error is OperationCanceledException cancelled) result.TrySetCanceled(cancelled.CancellationToken);
                else result.TrySetException(error);
            },
        };
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            request.Token.ThrowIfCancellationRequested();
            if (changingMode) throw new NotReadyException("Model mode is changing; retry the request");
            if (pending.Count + (active is null ? 0 : 1) >= config.App.Gateway.MaxQueue + 1) throw new BusyException("Request queue is full");
            pending.Add(job);
        }
        using var cancellation = waiting.Token.Register(() => CancelQueued(job));
        Notify();
        return await result.Task;
    }

    string Resolve(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return runtime.Profile ?? config.App.Engine.DefaultProfile;
        var profile = config.Profiles.FirstOrDefault(p => p.Reference == model);
        if (profile is not null) return profile.Reference;
        var spec = config.Models.Values.FirstOrDefault(m => m.Id == model || m.CanonicalSlug == model);
        if (spec is not null)
        {
            var preferred = config.Profiles.FirstOrDefault(p => p.Model.Id == spec.Id && p.Reference == config.App.Engine.DefaultProfile);
            return preferred?.Reference ?? new ProfileRef(spec, spec.Profiles.First().Key, spec.Profiles.First().Value).Reference;
        }
        throw new ArgumentException($"Unknown model '{model}'. Specify a model/profile from /v1/models; Auto is a scheduling mode, not a model ID");
    }

    public SchedulerStatus Status()
    {
        lock (gate)
        {
            var now = clock();
            return new(autoLoad, changingMode, active?.Profile, nextProfile,
                pending.GroupBy(j => j.Profile).Select(g => new ModelQueueStatus(g.Key, g.Count(), Math.Max(0, (now - g.First().At).TotalSeconds))).ToList());
        }
    }

    public Task SetAutoAsync(bool enabled, CancellationToken ct = default) => ChangeAsync(enabled, null, false, ct);
    public Task LoadAsync(string profile, CancellationToken ct = default) => ChangeAsync(false, config.Profile(profile).Reference, false, ct);
    public Task StopAsync(CancellationToken ct = default) => ChangeAsync(false, null, true, ct);
    public Task RemoteStopAsync(CancellationToken ct = default) => ChangeAsync(false, null, true, ct, remoteStop: true);
    public Task ResumeAsync(RestartPlan plan, CancellationToken ct = default) =>
        ChangeAsync(plan.AutoLoad, config.Profile(plan.Profile).Reference, false, ct, resume: true);

    async Task ChangeAsync(bool enabled, string? profile, bool stop, CancellationToken ct, bool remoteStop = false, bool resume = false)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown.Token);
        await controls.WaitAsync(cancel.Token);
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (restarting) throw new ModelControlConflictException("App restart is already in progress");
                if (resume && remoteOff) throw new ModelControlConflictException("Model was turned Off; turn it On locally first");
                changingMode = true;
                RejectPending(_ => true, new NotReadyException("Model mode changed; retry the request"));
            }
            if (remoteStop)
            {
                Directory.CreateDirectory(config.StateDir);
                File.WriteAllText(RemoteOffPath, "Local On required" + Environment.NewLine);
                lock (gate) { remoteOff = true; autoLoad = false; }
            }
            await execution.WaitAsync(remoteStop ? shutdown.Token : cancel.Token);
            try
            {
                lock (gate) { autoLoad = enabled; nextProfile = profile; }
                if (stop) await Task.Run(runtime.StopAsync, remoteStop ? shutdown.Token : cancel.Token);
                if (profile is not null) await Task.Run(() => runtime.EnsureReadyAsync(profile, cancel.Token), cancel.Token);
                if (enabled || profile is not null)
                {
                    if (File.Exists(RemoteOffPath)) File.Delete(RemoteOffPath);
                    lock (gate) remoteOff = false;
                }
                readyAt = idleAt = clock();
                Recorded?.Invoke("schedulerMode", new JsonObject { ["autoLoad"] = enabled, ["profile"] = runtime.Profile });
            }
            finally { execution.Release(); }
        }
        finally
        {
            lock (gate) { changingMode = restarting; nextProfile = null; }
            controls.Release();
            Notify();
        }
    }

    public async Task<RestartPlan> PrepareAppRestartAsync(CancellationToken ct = default)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown.Token);
        await controls.WaitAsync(cancel.Token);
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                RequireRunning();
                changingMode = true;
                RejectPending(_ => true, new NotReadyException("App is restarting; retry the request"));
            }
            await execution.WaitAsync(cancel.Token);
            try
            {
                lock (gate)
                {
                    RequireRunning();
                    restarting = true;
                    return new RestartPlan(runtime.Profile!, autoLoad);
                }
            }
            finally { execution.Release(); }
        }
        finally
        {
            lock (gate) changingMode = restarting;
            controls.Release();
            Notify();
        }
    }

    void RequireRunning()
    {
        if (restarting || remoteOff || runtime.State != EngineState.Ready || runtime.Profile is null)
            throw new ModelControlConflictException("Remote restart requires an already running model; turn it on locally first");
    }

    public void CancelAppRestart()
    {
        lock (gate) { restarting = false; changingMode = false; }
        Notify();
    }

    async Task WorkAsync()
    {
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                await execution.WaitAsync(shutdown.Token);
                Job? job;
                TimeSpan delay;
                lock (gate)
                {
                    (job, delay) = SelectNext();
                    if (job is not null) { pending.Remove(job); active = job; nextProfile = null; }
                }
                if (job is null)
                {
                    execution.Release();
                    await signal.WaitAsync(delay, shutdown.Token);
                    continue;
                }
                try { await ExecuteAsync(job); }
                finally
                {
                    lock (gate) { active = null; idleAt = clock(); }
                    execution.Release();
                }
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        finally
        {
            lock (gate) RejectPending(_ => true, new OperationCanceledException(shutdown.Token));
        }
    }

    (Job? Job, TimeSpan Delay) SelectNext()
    {
        if (changingMode || pending.Count == 0) { nextProfile = null; return (null, Timeout.InfiniteTimeSpan); }
        if (!autoLoad || runtime.State != EngineState.Ready) return (pending[0], TimeSpan.Zero);
        var same = pending.FirstOrDefault(j => j.Profile == runtime.Profile);
        var other = pending.FirstOrDefault(j => j.Profile != runtime.Profile);
        if (other is null) return (same, TimeSpan.Zero);
        var now = clock();
        var batchStart = other.At > readyAt ? other.At : readyAt;
        var remaining = new[] { fairness - (now - other.At), batch - (now - batchStart) }.Min();
        if (remaining <= TimeSpan.Zero) return (other, TimeSpan.Zero);
        if (same is not null) return (same, TimeSpan.Zero);
        var grace = idleGrace - (now - idleAt);
        if (grace <= TimeSpan.Zero) return (other, TimeSpan.Zero);
        nextProfile = other.Profile;
        return (null, grace < remaining ? grace : remaining);
    }

    async Task ExecuteAsync(Job job)
    {
        var prepared = false;
        try
        {
            job.WaitToken.ThrowIfCancellationRequested();
            bool automatic;
            lock (gate) automatic = autoLoad;
            if (!automatic && (runtime.Profile != job.Profile || runtime.State is EngineState.Stopped or EngineState.Failed))
                throw new NotReadyException("Requested model is not loaded. Enable Auto mode or load its profile first");
            var switched = runtime.Profile != job.Profile || runtime.State != EngineState.Ready;
            if (switched) Recorded?.Invoke("modelSwitch", new JsonObject { ["from"] = runtime.Profile, ["to"] = job.Profile });
            await runtime.EnsureReadyAsync(job.Profile, job.WaitToken);
            job.EndQueueTimeout();
            job.WaitToken.ThrowIfCancellationRequested();
            if (switched) { lock (gate) readyAt = clock(); }
            prepared = true;
            await job.Execute(clock() - job.At, job.RequestToken);
        }
        catch (Exception error)
        {
            var failure = error is OperationCanceledException ? CancellationError(job) : error;
            if (!prepared && error is not OperationCanceledException)
            {
                lock (gate) RejectPending(j => j.Profile == job.Profile, failure);
                Recorded?.Invoke("modelScheduleFailed", new JsonObject { ["profile"] = job.Profile, ["error"] = failure.Message });
            }
            job.Fail(failure);
        }
    }

    static Exception CancellationError(Job job) => job.RequestToken.IsCancellationRequested
        ? new OperationCanceledException(job.RequestToken)
        : new BusyException("Timed out waiting for the model");

    void CancelQueued(Job job)
    {
        lock (gate) { if (pending.Remove(job)) job.Fail(CancellationError(job)); }
        Notify();
    }

    void RejectPending(Func<Job, bool> predicate, Exception error)
    {
        foreach (var job in pending.Where(predicate).ToList()) { pending.Remove(job); job.Fail(error); }
    }

    internal void Notify()
    {
        try { signal.Release(); }
        catch (SemaphoreFullException) { }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) { if (disposed) return; disposed = true; }
        await shutdown.CancelAsync();
        Notify();
        await worker;
        await controls.WaitAsync();
        controls.Release();
    }
}
