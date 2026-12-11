using HomeLlm.Core.Config;
using HomeLlm.Core.Engine;

namespace HomeLlm.Core.Tests;

public sealed class SchedulerTests
{
    const string Qwen = "qwen4-35b-a3b/vision-28k";
    const string Gemma = "gemma4-26b-a4b/vision-8k";

    sealed class Runtime : IModelRuntime
    {
        public string? Profile { get; set; } = Qwen;
        public EngineState State { get; set; } = EngineState.Ready;
        public List<string> Loads { get; } = [];
        public string? Fail { get; set; }
        public Task? LoadGate { get; set; }
        public TaskCompletionSource Loading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task EnsureReadyAsync(string profile, CancellationToken ct)
        {
            if (Profile == profile && State == EngineState.Ready) return;
            Loads.Add(profile);
            Loading.TrySetResult();
            if (LoadGate is { } gate) await gate.WaitAsync(ct);
            if (profile == Fail) throw new NotReadyException("Load failed");
            ct.ThrowIfCancellationRequested();
            Profile = profile;
            State = EngineState.Ready;
        }
        public Task StopAsync() { Profile = null; State = EngineState.Stopped; return Task.CompletedTask; }
    }

    sealed class Fixture : IAsyncDisposable
    {
        readonly TempDirectory temp = new();
        public Runtime Engine { get; } = new();
        public ModelScheduler Scheduler { get; }
        public DateTimeOffset Now { get; private set; } = DateTimeOffset.UtcNow;
        public Fixture(Action<System.Text.Json.Nodes.JsonObject>? patch = null)
        {
            var config = TestConfig.Create(temp.Path, app =>
            {
                app["engine"]!["autoLoad"] = true;
                patch?.Invoke(app);
            });
            Scheduler = new ModelScheduler(config, Engine, () => Now);
        }
        public void Advance(int seconds) { Now = Now.AddSeconds(seconds); Scheduler.Notify(); }
        public async ValueTask DisposeAsync() { await Scheduler.DisposeAsync(); temp.Dispose(); }
    }

    static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    static Task<string> Run(Fixture f, string model, CancellationToken ct = default) =>
        f.Scheduler.RunAsync(model, (profile, _, token) => { token.ThrowIfCancellationRequested(); return Task.FromResult(profile); }, ct);

    [Fact]
    public async Task GroupsResidentRequestsBeforeSwitchingAndPreservesFifo()
    {
        await using var f = new Fixture();
        var started = Gate(); var release = Gate(); var order = new List<string>();
        var first = f.Scheduler.RunAsync(Qwen, async (_, _, ct) => { started.SetResult(); await release.Task.WaitAsync(ct); order.Add("a"); return 0; }, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var other = f.Scheduler.RunAsync(Gemma, (_, _, _) => { order.Add("b"); return Task.FromResult(0); }, default);
        var same = f.Scheduler.RunAsync(Qwen, (_, _, _) => { order.Add("c"); return Task.FromResult(0); }, default);
        release.SetResult();
        await same.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(other.IsCompleted);
        f.Advance(5);
        await Task.WhenAll(first, same, other).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(["a", "c", "b"], order);
        Assert.Equal([Gemma], f.Engine.Loads);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(180)]
    public async Task WaitingModelWinsAtTheBatchOrFairnessBoundary(int seconds)
    {
        await using var f = new Fixture(app => app["engine"]!["scheduling"]!["batchSeconds"] = seconds == 180 ? 240 : 120);
        var started = Gate(); var release = Gate(); var order = new List<string>();
        var first = f.Scheduler.RunAsync(Qwen, async (_, _, ct) => { started.SetResult(); await release.Task.WaitAsync(ct); return 0; }, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var other = f.Scheduler.RunAsync(Gemma, (_, _, _) => { order.Add("other"); return Task.FromResult(0); }, default);
        f.Advance(seconds);
        var same = f.Scheduler.RunAsync(Qwen, (_, _, _) => { order.Add("same"); return Task.FromResult(0); }, default);
        Assert.False(other.IsCompleted);
        release.SetResult();
        await other.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("other", order[0]);
        f.Advance(5);
        await Task.WhenAll(first, same).WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task CancelledQueuedRequestsLeaveImmediatelyAndNeverLoadTheirModel()
    {
        await using var f = new Fixture();
        var started = Gate(); var release = Gate();
        var first = f.Scheduler.RunAsync(Qwen, async (_, _, ct) => { started.SetResult(); await release.Task.WaitAsync(ct); return 0; }, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using var cancel = new CancellationTokenSource();
        var queued = Run(f, Gemma, cancel.Token);
        Assert.Single(f.Scheduler.Status().Queue);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Empty(f.Scheduler.Status().Queue);
        release.SetResult(); await first;
        Assert.Empty(f.Engine.Loads);
    }

    [Fact]
    public async Task UnknownNamesFailBeforeQueueingAndAliasesResolveToAnActualProfile()
    {
        await using var f = new Fixture(app => app["engine"]!["scheduling"]!["switchIdleSeconds"] = 0);
        await Assert.ThrowsAsync<ArgumentException>(() => Run(f, "auto"));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(f, "unknown"));
        Assert.Equal("qwen4-35b-a3b/vision-96k", await Run(f, "qwen/qwen4-35b-a3b"));
        Assert.Equal("qwen4-35b-a3b/vision-96k", await Run(f, "qwen4-35b-a3b"));
        Assert.Equal("gemma4-26b-a4b/vision-128k", await Run(f, "google/gemma-4-26b-a4b-it"));
        Assert.Equal("gemma4-12b/vision-128k", await Run(f, "gemma4-12b"));
        Assert.Empty(f.Scheduler.Status().Queue);
    }

    [Fact]
    public async Task QueueCapacityIsBounded()
    {
        await using var f = new Fixture(app => app["gateway"]!["maxQueue"] = 1);
        var started = Gate(); var release = Gate();
        var active = f.Scheduler.RunAsync(Qwen, async (_, _, ct) => { started.SetResult(); await release.Task.WaitAsync(ct); return 0; }, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var pending = Run(f, Qwen);
        await Assert.ThrowsAsync<BusyException>(() => Run(f, Gemma));
        release.SetResult(); await Task.WhenAll(active, pending);
    }

    [Fact]
    public async Task LoadFailureFailsTheAffectedBatchAndOtherModelsCanProceed()
    {
        await using var f = new Fixture();
        f.Engine.Profile = null; f.Engine.State = EngineState.Stopped; f.Engine.Fail = Gemma;
        var release = Gate(); f.Engine.LoadGate = release.Task;
        var failed = Run(f, Gemma);
        await f.Engine.Loading.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var alsoFailed = Run(f, Gemma);
        var healthy = Run(f, Qwen);
        release.SetResult();
        await Assert.ThrowsAsync<NotReadyException>(() => failed);
        await Assert.ThrowsAsync<NotReadyException>(() => alsoFailed);
        Assert.Equal(Qwen, await healthy.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Single(f.Engine.Loads, p => p == Gemma);
    }

    [Fact]
    public async Task QueueTimeoutDoesNotCancelAnAlreadyRunningResponse()
    {
        await using var f = new Fixture(app => app["gateway"]!["queueTimeoutSeconds"] = 1);
        var started = Gate(); var release = Gate();
        var active = f.Scheduler.RunAsync(Qwen, async (_, _, ct) => { started.SetResult(); await release.Task.WaitAsync(ct); return 7; }, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var pending = Run(f, Gemma);
        await Assert.ThrowsAsync<BusyException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Empty(f.Scheduler.Status().Queue);
        Assert.False(active.IsCompleted);
        release.SetResult();
        Assert.Equal(7, await active);
        Assert.Empty(f.Engine.Loads);
    }

    [Fact]
    public async Task QueueTimeoutAlsoCoversLoadingAndTheWorkerRecovers()
    {
        await using var f = new Fixture(app => app["gateway"]!["queueTimeoutSeconds"] = 1);
        f.Engine.Profile = null; f.Engine.State = EngineState.Stopped;
        var release = Gate(); f.Engine.LoadGate = release.Task;
        var loading = Run(f, Qwen);
        await f.Engine.Loading.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<BusyException>(() => loading.WaitAsync(TimeSpan.FromSeconds(3)));
        release.SetResult();
        Assert.Equal(Gemma, await Run(f, Gemma).WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task DisposalCancelsTheActiveResponseAndPendingRequests()
    {
        await using var f = new Fixture();
        var started = Gate();
        var active = f.Scheduler.RunAsync(Qwen, async (_, _, ct) => { started.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); return 0; }, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var pending = Run(f, Gemma);
        await f.Scheduler.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task ManualUnloadWaitsForTheResponseAndDisablesAutomaticReload()
    {
        await using var f = new Fixture();
        var started = Gate(); var release = Gate();
        var active = f.Scheduler.RunAsync(Qwen, async (_, _, ct) => { started.SetResult(); await release.Task.WaitAsync(ct); return 0; }, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var pending = Run(f, Gemma);
        var stop = f.Scheduler.StopAsync();
        Assert.False(stop.IsCompleted);
        Assert.Equal(EngineState.Ready, f.Engine.State);
        await Assert.ThrowsAsync<NotReadyException>(() => pending);
        release.SetResult(); await Task.WhenAll(active, stop);
        Assert.False(f.Scheduler.Status().AutoLoad);
        Assert.Equal(EngineState.Stopped, f.Engine.State);
        await Assert.ThrowsAsync<NotReadyException>(() => Run(f, Qwen));
        Assert.Empty(f.Engine.Loads);
    }

    [Theory]
    [InlineData(EngineState.Stopped)]
    [InlineData(EngineState.Loading)]
    [InlineData(EngineState.Failed)]
    [InlineData(EngineState.Restarting)]
    public async Task RemoteRestartRequiresAnAlreadyReadyModel(EngineState state)
    {
        await using var f = new Fixture();
        f.Engine.State = state;
        await Assert.ThrowsAsync<ModelControlConflictException>(() => f.Scheduler.PrepareAppRestartAsync());
        Assert.False(f.Scheduler.Status().ChangingMode);
        Assert.Empty(f.Engine.Loads);
    }

    [Fact]
    public async Task RestartWaitsForActiveWorkAndCapturesTheSameProfileAndMode()
    {
        await using var f = new Fixture();
        var started = Gate(); var release = Gate();
        var active = f.Scheduler.RunAsync(Qwen, async (_, _, ct) => { started.SetResult(); await release.Task.WaitAsync(ct); return 0; }, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var pending = Run(f, Gemma);
        var restart = f.Scheduler.PrepareAppRestartAsync();
        Assert.False(restart.IsCompleted);
        await Assert.ThrowsAsync<NotReadyException>(() => pending);
        release.SetResult(); await active;
        var plan = await restart;
        Assert.Equal(Qwen, plan.Profile);
        Assert.True(plan.AutoLoad);
        Assert.True(f.Scheduler.Status().ChangingMode);
        await Assert.ThrowsAsync<ModelControlConflictException>(() => f.Scheduler.RemoteStopAsync());
        await Assert.ThrowsAsync<ModelControlConflictException>(() => f.Scheduler.PrepareAppRestartAsync());
        await Assert.ThrowsAsync<NotReadyException>(() => Run(f, Gemma));
        Assert.Empty(f.Engine.Loads);
        f.Scheduler.CancelAppRestart();
        Assert.Equal(Qwen, await Run(f, Qwen));
    }

    [Fact]
    public async Task OffBeforeRestartCannotBeUndoneByRestartOrStartupResume()
    {
        await using var f = new Fixture();
        await f.Scheduler.RemoteStopAsync();
        await Assert.ThrowsAsync<ModelControlConflictException>(() => f.Scheduler.PrepareAppRestartAsync());
        await Assert.ThrowsAsync<ModelControlConflictException>(() => f.Scheduler.ResumeAsync(new RestartPlan(Qwen, true)));
        Assert.True(f.Scheduler.RemoteOff);
        Assert.Equal(EngineState.Stopped, f.Engine.State);
        Assert.Empty(f.Engine.Loads);
        await f.Scheduler.LoadAsync(Qwen);
        Assert.False(f.Scheduler.RemoteOff);
        Assert.Equal(EngineState.Ready, f.Engine.State);
    }

    [Fact]
    public async Task AcceptedOffCompletesAfterTheBrowserDisconnects()
    {
        await using var f = new Fixture();
        var started = Gate(); var release = Gate();
        var active = f.Scheduler.RunAsync(Qwen, async (_, _, ct) => { started.SetResult(); await release.Task.WaitAsync(ct); return 0; }, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using var browser = new CancellationTokenSource();
        var off = f.Scheduler.RemoteStopAsync(browser.Token);
        browser.Cancel();
        release.SetResult();
        await Task.WhenAll(active, off);
        Assert.True(f.Scheduler.RemoteOff);
        Assert.False(f.Scheduler.Status().AutoLoad);
        Assert.Equal(EngineState.Stopped, f.Engine.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppResumeRestoresOnlyTheCapturedProfileAndMode(bool automatic)
    {
        await using var f = new Fixture();
        f.Engine.Profile = null;
        f.Engine.State = EngineState.Stopped;
        await f.Scheduler.ResumeAsync(new RestartPlan(Gemma, automatic));
        Assert.Equal([Gemma], f.Engine.Loads);
        Assert.Equal(Gemma, f.Engine.Profile);
        Assert.Equal(automatic, f.Scheduler.Status().AutoLoad);
    }
}
