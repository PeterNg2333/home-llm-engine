using HomeLlm.Core.Engine;
using HomeLlm.Core.Gateway;

namespace HomeLlm.App;

sealed class TrayContext : ApplicationContext
{
    readonly HomeLlmService service;
    readonly NotifyIcon tray;
    readonly PanelForm panel;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 2000 };
    ServiceStatus? status;
    bool refreshing;
    bool exiting;

    public TrayContext(HomeLlmService service, bool showPanel)
    {
        this.service = service;
        panel = new PanelForm(service, ExitAsync);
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
        if (service.Config.App.Engine.AutoStart)
        {
            panel.Load(service.Config.App.Engine.DefaultProfile);
        }
        if (showPanel)
        {
            panel.ShowPanel();
        }
        _ = RefreshAsync();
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
        var load = new ToolStripMenuItem("Load model");
        foreach (var profile in service.Config.Profiles)
        {
            load.DropDownItems.Add(profile.Reference, null, (_, _) => panel.Load(profile.Reference));
        }
        menu.Items.Add(load);
        menu.Items.Add("Unload model", null, async (_, _) => await service.Engine.StopAsync());
        var tailscaleServing = status?.Tailscale.Serving == true;
        var tailscaleItem = new ToolStripMenuItem(tailscaleServing ? "Stop Tailscale" : "Start Tailscale", null, async (_, _) => await panel.ToggleTailscaleAsync())
        {
            Enabled = status?.Tailscale is { Installed: true, Connected: true },
        };
        menu.Items.Add(tailscaleItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, async (_, _) => await ExitAsync());
    }

    async Task ExitAsync()
    {
        if (exiting)
        {
            return;
        }
        exiting = true;
        timer.Stop();
        tray.Visible = false;
        panel.Hide();
        await service.DisposeAsync();
        panel.Close();
        ExitThread();
    }
}
