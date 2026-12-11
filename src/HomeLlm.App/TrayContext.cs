using System.Diagnostics;
using HomeLlm.Core.Engine;
using HomeLlm.Core.Gateway;

namespace HomeLlm.App;

sealed class TrayContext : ApplicationContext
{
    readonly HomeLlmService service;
    readonly NotifyIcon tray;
    readonly PanelForm panel;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    readonly EventWaitHandle showEvent;
    readonly EventWaitHandle shownEvent;
    readonly RegisteredWaitHandle showRegistration;
    ServiceStatus? status;
    bool refreshing;
    bool exiting;

    public TrayContext(HomeLlmService service, bool showPanel, string showEventName, string shownEventName, RestartPlan? resume = null)
    {
        this.service = service;
        panel = new PanelForm(service, ExitAsync, () => RestartApp());
        tray = new NotifyIcon
        {
            Icon = StateIcon.For(EngineState.Stopped),
            Text = "HomeLlm",
            Visible = true,
            ContextMenuStrip = new ContextMenuStrip(),
        };
        tray.ContextMenuStrip.Opening += (_, _) => BuildMenu(tray.ContextMenuStrip);
        tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                panel.ShowPanel();
            }
        };
        timer.Tick += async (_, _) => await RefreshAsync();
        timer.Start();
        var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        service.ShutdownRequested.Register(() => ui.Post(async _ => await ExitAsync(), null));
        service.RestartRequested += plan => ui.Post(_ => RestartApp(plan), null);
        showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, showEventName);
        shownEvent = new EventWaitHandle(false, EventResetMode.AutoReset, shownEventName);
        showRegistration = ThreadPool.RegisterWaitForSingleObject(
            showEvent,
            (_, _) => ui.Post(_ => OnShowRequested(), null),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);
        if (resume is not null)
        {
            _ = panel.ResumeAsync(resume);
        }
        else if (!service.Scheduler.RemoteOff && service.Config.App.Engine.AutoStart && !service.Config.App.Engine.AutoLoad)
        {
            panel.Load(service.Config.App.Engine.DefaultProfile);
        }
        if (showPanel)
        {
            panel.ShowPanel();
        }
        _ = RefreshAsync();
    }

    void OnShowRequested()
    {
        if (exiting)
        {
            return;
        }
        tray.Visible = true;
        panel.ShowPanel();
        if (panel.Visible)
        {
            shownEvent.Set();
        }
    }

    async Task RefreshAsync()
    {
        if (refreshing || exiting)
        {
            return;
        }
        refreshing = true;
        try
        {
            status = await Task.Run(service.Status);
            if (exiting)
            {
                return;
            }
            tray.Icon = StateIcon.For(status.Engine.State);
            var text = $"HomeLlm: {status.Engine.State.ToString().ToLowerInvariant()}" + (status.Engine.Profile is { } profile ? $" {profile}" : "");
            tray.Text = text.Length > 127 ? text[..127] : text;
            panel.Apply(status);
        }
        finally
        {
            refreshing = false;
        }
    }

    void BuildMenu(ContextMenuStrip menu)
    {
        menu.Items.Clear();
        menu.Items.Add("Open panel", null, (_, _) => panel.ShowPanel());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Auto model switching", null, async (_, _) => await panel.SetAutoAsync(!(status?.Scheduler.AutoLoad ?? false)))
        {
            Checked = status?.Scheduler.AutoLoad == true,
        });
        var load = new ToolStripMenuItem("Load model");
        foreach (var profile in service.Config.Profiles)
        {
            load.DropDownItems.Add(profile.Reference, null, (_, _) => panel.Load(profile.Reference));
        }
        menu.Items.Add(load);
        menu.Items.Add("Unload model", null, async (_, _) => await panel.UnloadAsync());
        var tailscaleServing = status?.Tailscale.Serving == true;
        var tailscaleItem = new ToolStripMenuItem(tailscaleServing ? "Stop Tailscale" : "Start Tailscale", null, async (_, _) => await panel.ToggleTailscaleAsync())
        {
            Enabled = status?.Tailscale is { Installed: true, Connected: true },
        };
        menu.Items.Add(tailscaleItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Restart", null, (_, _) => RestartApp());
        menu.Items.Add("Exit", null, async (_, _) => await ExitAsync());
    }

    void RestartApp(RestartPlan? resume = null)
    {
        if (exiting || Environment.ProcessPath is not { Length: > 0 } exe)
        {
            return;
        }
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false };
            start.ArgumentList.Add("--restart");
            if (resume is not null)
            {
                start.ArgumentList.Add("--minimized");
                start.ArgumentList.Add("--resume-profile");
                start.ArgumentList.Add(resume.Profile);
                if (resume.AutoLoad) start.ArgumentList.Add("--resume-auto");
            }
            Process.Start(start);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            service.CancelRestart();
            MessageBox.Show(error.Message, "HomeLlm could not restart", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    async Task ExitAsync()
    {
        if (exiting)
        {
            return;
        }
        exiting = true;
        showRegistration.Unregister(null);
        showEvent.Dispose();
        shownEvent.Dispose();
        timer.Stop();
        tray.Visible = false;
        panel.Hide();
        await service.DisposeAsync();
        panel.Close();
        ExitThread();
    }
}
