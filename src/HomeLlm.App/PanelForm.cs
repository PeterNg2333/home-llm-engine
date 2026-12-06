using System.Diagnostics;
using HomeLlm.Core.Download;
using HomeLlm.Core.Engine;
using HomeLlm.Core.Gateway;
using Microsoft.Win32;

namespace HomeLlm.App;

sealed class PanelForm : Form
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    readonly HomeLlmService service;
    readonly Func<Task> exit;
    readonly ComboBox profiles = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    readonly Button load = NewButton("Load");
    readonly Button unload = NewButton("Unload");
    readonly Button download = NewButton("Download");
    readonly Label engineState = NewLabel(bold: true);
    readonly Label engineDetail = NewLabel();
    readonly ProgressBar ram = NewBar();
    readonly ProgressBar vram = NewBar();
    readonly Label ramText = NewLabel();
    readonly Label vramText = NewLabel();
    readonly Label engineRam = NewLabel();
    readonly Label kvText = NewLabel();
    readonly Button kvClear = NewButton("Clear");
    readonly Label tailscaleText = NewLabel();
    readonly Button tailscaleToggle = NewButton("Start serve");
    readonly Button tailscaleCopy = NewButton("Copy URL");
    readonly Label gatewayText = NewLabel();
    readonly CheckBox startWithWindows = new() { Text = "Start with Windows", AutoSize = true, Anchor = AnchorStyles.Left };
    CancellationTokenSource? downloading;
    string? downloadMessage;
    ServiceStatus? last;
    bool tailscaleBusy;
    bool allowClose;

    public PanelForm(HomeLlmService service, Func<Task> exit)
    {
        this.service = service;
        this.exit = exit;
        Text = "HomeLlm";
        Icon = StateIcon.For(EngineState.Ready);
        Font = new Font("Segoe UI", 9);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        StartPosition = FormStartPosition.CenterScreen;
        Padding = new Padding(10);

        foreach (var profile in service.Config.Profiles)
        {
            profiles.Items.Add(profile.Reference);
        }
        profiles.SelectedItem = service.Config.App.Engine.DefaultProfile;
        if (profiles.SelectedIndex < 0 && profiles.Items.Count > 0)
        {
            profiles.SelectedIndex = 0;
        }
        profiles.SelectedIndexChanged += (_, _) => UpdateButtons();

        var root = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        root.Controls.Add(Section("Model", Grid(3,
            (profiles, 3),
            (load, 1), (unload, 1), (download, 1),
            (engineState, 3),
            (engineDetail, 3))));
        root.Controls.Add(Section("Resources", Grid(3,
            (NewLabel("RAM"), 1), (ram, 1), (ramText, 1),
            (NewLabel("VRAM"), 1), (vram, 1), (vramText, 1),
            (NewLabel("Model process"), 1), (engineRam, 2))));
        root.Controls.Add(Section("KV cache", Grid(2, (kvText, 1), (kvClear, 1))));
        root.Controls.Add(Section("Tailscale", Grid(2,
            (tailscaleText, 2),
            (tailscaleToggle, 1), (tailscaleCopy, 1))));
        var copyUrl = NewButton("Copy URL");
        var copyKey = NewButton("Copy API key");
        var openLogs = NewButton("Open logs");
        var quit = NewButton("Quit");
        root.Controls.Add(Section("API", Grid(3,
            (gatewayText, 3),
            (copyUrl, 1), (copyKey, 1), (openLogs, 1),
            (startWithWindows, 2), (quit, 1))));
        Controls.Add(root);

        load.Click += (_, _) => Load(profiles.SelectedItem as string);
        unload.Click += async (_, _) =>
        {
            unload.Enabled = false;
            await service.Engine.StopAsync();
        };
        download.Click += async (_, _) => await DownloadAsync();
        kvClear.Click += (_, _) => Try(service.Engine.ClearKvCache);
        tailscaleToggle.Click += async (_, _) => await ToggleTailscaleAsync();
        tailscaleCopy.Click += (_, _) =>
        {
            if (last?.Tailscale.Url is { } url)
            {
                Clipboard.SetText(url);
            }
        };
        copyUrl.Click += (_, _) => Clipboard.SetText(last?.GatewayUrl ?? $"http://127.0.0.1:{service.GatewayPort}/v1");
        copyKey.Click += (_, _) => Clipboard.SetText(service.Config.Secret("api_key"));
        openLogs.Click += (_, _) =>
        {
            Directory.CreateDirectory(service.Config.LogsDir);
            Process.Start("explorer.exe", service.Config.LogsDir);
        };
        quit.Click += async (_, _) => await exit();
        startWithWindows.Checked = StartsWithWindows();
        startWithWindows.CheckedChanged += (_, _) => SetStartWithWindows(startWithWindows.Checked);
        UpdateButtons();
    }

    public void ShowPanel()
    {
        Show();
        WindowState = FormWindowState.Normal;
        TopMost = true;
        TopMost = false;
        Activate();
    }

    public new void Load(string? reference)
    {
        if (reference is not null)
        {
            Try(() => service.Engine.Start(reference));
        }
    }

    public async Task ToggleTailscaleAsync()
    {
        if (tailscaleBusy)
        {
            return;
        }
        tailscaleBusy = true;
        UpdateButtons();
        try
        {
            var serving = last?.Tailscale.Serving ?? await Task.Run(() => service.Tailscale.Status(refresh: true).Serving);
            await Task.Run(() =>
            {
                if (serving)
                {
                    service.Tailscale.Stop();
                }
                else
                {
                    service.Tailscale.Start();
                }
            });
            var status = await Task.Run(service.Status);
            if (!IsDisposed)
            {
                Apply(status);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(this, error.Message, "HomeLlm", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            tailscaleBusy = false;
            if (!IsDisposed)
            {
                UpdateButtons();
            }
        }
    }

    public void Apply(ServiceStatus status)
    {
        last = status;
        var engine = status.Engine;
        engineState.Text = engine.Profile is { } profile ? $"{Title(engine.State)}: {profile}" : Title(engine.State);
        engineState.ForeColor = StateIcon.ColorOf(engine.State);
        engineDetail.Text = downloadMessage ?? engine.Error ?? (engine.Restarts > 0 ? $"Restarted {engine.Restarts} time(s) in the last 10 minutes" : "");
        Icon = StateIcon.For(engine.State);

        SetBar(ram, ramText, status.System.RamUsedGib, status.System.RamTotalGib);
        if (status.System.Gpu is { } gpu)
        {
            SetBar(vram, vramText, gpu.UsedGib, gpu.TotalGib);
        }
        else
        {
            vramText.Text = "nvidia-smi not found";
        }
        engineRam.Text = engine.RamGib is { } rss ? $"{rss:0.00} GiB" : "not running";

        if (engine.Profile is { } loaded && !profiles.DroppedDown && profiles.Items.Contains(loaded))
        {
            profiles.SelectedItem = loaded;
        }

        var kv = engine.KvCache;
        kvText.Text = $"{kv.Sessions} session{(kv.Sessions == 1 ? "" : "s")}, {kv.UsedGib:0.00} of {kv.MaxGib:0.##} GiB"
            + (engine.LastCache is { } cache ? $", last: {cache}" : "");

        var ts = status.Tailscale;
        tailscaleText.Text = ts.Error ?? (!ts.Installed
            ? "Tailscale not found"
            : !ts.Connected
                ? "Disconnected"
                : ts.Serving
                    ? $"Serving {ts.Url}"
                    : ts.Ip is { } ip ? $"Stopped ({ip})" : "Stopped");
        tailscaleToggle.Text = ts.Serving ? "Stop serve" : "Start serve";
        gatewayText.Text = $"{status.GatewayUrl}    queued: {engine.Queued}";
        UpdateButtons();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    public new void Close()
    {
        allowClose = true;
        base.Close();
    }

    async Task DownloadAsync()
    {
        if (downloading is not null)
        {
            downloading.Cancel();
            return;
        }
        if (profiles.SelectedItem is not string reference)
        {
            return;
        }
        downloading = new CancellationTokenSource();
        download.Text = "Cancel";
        var progress = new Progress<DownloadProgress>(p =>
        {
            var size = p.Total is { } total ? $" {p.Done / (double)(1L << 30):0.00} / {total / (double)(1L << 30):0.00} GiB" : "";
            downloadMessage = $"{p.File}: {p.Stage}{size}";
            engineDetail.Text = downloadMessage;
        });
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var pipeline = new DownloadPipeline(service.Config, new Downloader(http, progress));
            await Task.Run(() => pipeline.TargetAsync(reference, downloading.Token));
            downloadMessage = null;
        }
        catch (OperationCanceledException)
        {
            downloadMessage = "Download cancelled; it resumes from where it stopped";
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or InvalidDataException)
        {
            downloadMessage = error.Message;
        }
        finally
        {
            downloading.Dispose();
            downloading = null;
            download.Text = "Download";
        }
        engineDetail.Text = downloadMessage ?? "Download complete";
    }

    void UpdateButtons()
    {
        var state = last?.Engine.State ?? EngineState.Stopped;
        var selected = profiles.SelectedItem as string;
        var downloaded = last?.Profiles.FirstOrDefault(p => p.Reference == selected)?.Downloaded ?? false;
        load.Enabled = state is EngineState.Stopped or EngineState.Failed && downloaded && downloading is null;
        unload.Enabled = state is not EngineState.Stopped;
        download.Enabled = downloading is not null || !downloaded;
        var ts = last?.Tailscale;
        tailscaleToggle.Enabled = !tailscaleBusy && ts is { Installed: true, Connected: true };
        tailscaleCopy.Enabled = ts?.Url is not null;
    }

    void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(this, error.Message, "HomeLlm", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    static bool StartsWithWindows()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue("HomeLlm") is string;
    }

    static void SetStartWithWindows(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
        {
            key.SetValue("HomeLlm", $"\"{Environment.ProcessPath}\" --minimized");
        }
        else
        {
            key.DeleteValue("HomeLlm", false);
        }
    }

    static void SetBar(ProgressBar bar, Label label, double used, double total)
    {
        bar.Value = total > 0 ? (int)Math.Clamp(used / total * 100, 0, 100) : 0;
        label.Text = $"{used:0.0} / {total:0.0} GiB";
    }

    static string Title(EngineState state) => state.ToString();

    static GroupBox Section(string title, Control content) => new()
    {
        Text = title,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Dock = DockStyle.Fill,
        Padding = new Padding(8),
        Controls = { content },
    };

    static TableLayoutPanel Grid(int columns, params (Control Control, int Span)[] cells)
    {
        var grid = new TableLayoutPanel { ColumnCount = columns, AutoSize = true, Dock = DockStyle.Fill };
        for (var i = 0; i < columns; i++)
        {
            grid.ColumnStyles.Add(columns == 3 && i == 1
                ? new ColumnStyle(SizeType.Absolute, 200)
                : new ColumnStyle(SizeType.AutoSize));
        }
        foreach (var (control, span) in cells)
        {
            grid.Controls.Add(control);
            grid.SetColumnSpan(control, span);
        }
        return grid;
    }

    static Label NewLabel(string text = "", bool bold = false) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(460, 0),
        Anchor = AnchorStyles.Left,
        Margin = new Padding(3, 6, 3, 6),
        Font = bold ? new Font("Segoe UI", 9, FontStyle.Bold) : null,
    };

    static Button NewButton(string text) => new()
    {
        Text = text,
        AutoSize = true,
        MinimumSize = new Size(110, 28),
        Anchor = AnchorStyles.Left,
    };

    static ProgressBar NewBar() => new() { Dock = DockStyle.Fill, Margin = new Padding(3, 8, 3, 8) };
}
