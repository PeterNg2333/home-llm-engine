using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HomeLlm.Core.Download;
using HomeLlm.Core.Engine;
using HomeLlm.Core.Gateway;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace HomeLlm.App;

sealed class PanelForm : Form
{
    const string Origin = "https://homellm.ui";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };
    static readonly Color Background = Color.FromArgb(246, 247, 249);
    readonly HomeLlmService service;
    readonly Func<Task> exit;
    readonly Action restart;
    readonly LocalSettings settings;
    readonly ChatProxy chat;
    readonly WebView2 view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Background };
    CancellationTokenSource? downloading;
    string? downloadProfile;
    string? downloadText;
    ServiceStatus? last;
    bool ready;
    bool tailscaleBusy;
    bool allowClose;

    public PanelForm(HomeLlmService service, Func<Task> exit, Action restart)
    {
        this.service = service;
        this.exit = exit;
        this.restart = restart;
        settings = new LocalSettings(service.Config);
        chat = new ChatProxy(() => $"http://127.0.0.1:{service.GatewayPort}/v1", service.Config.Secret("api_key"), Post);
        Text = "HomeLlm";
        Icon = StateIcon.For(EngineState.Stopped);
        BackColor = Background;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1120, 760);
        MinimumSize = new Size(860, 600);
        Controls.Add(view);
        _ = InitializeAsync();
    }

    public void ShowPanel()
    {
        Show();
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }
        TopMost = true;
        TopMost = false;
        Activate();
        Push();
    }

    public new async void Load(string? reference)
    {
        try
        {
            if (reference is not null)
            {
                await service.Scheduler.LoadAsync(reference);
                settings.Set("autoLoad", JsonValue.Create(false));
                await RefreshAsync();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsExpected(error)) { Warn(error.Message); }
    }

    public async Task SetAutoAsync(bool enabled)
    {
        try
        {
            await service.Scheduler.SetAutoAsync(enabled);
            settings.Set("autoLoad", JsonValue.Create(enabled));
            await RefreshAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsExpected(error)) { Warn(error.Message); }
    }

    public async Task ResumeAsync(RestartPlan plan)
    {
        try
        {
            await service.Scheduler.ResumeAsync(plan);
            await RefreshAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsExpected(error)) { Warn(error.Message); }
    }

    public async Task UnloadAsync()
    {
        try
        {
            await service.Scheduler.StopAsync();
            settings.Set("autoLoad", JsonValue.Create(false));
            await RefreshAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsExpected(error)) { Warn(error.Message); }
    }

    public async Task ToggleTailscaleAsync()
    {
        if (tailscaleBusy)
        {
            return;
        }
        tailscaleBusy = true;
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
        catch (Exception error) when (IsExpected(error))
        {
            Warn(error.Message);
        }
        finally
        {
            tailscaleBusy = false;
        }
    }

    public void Apply(ServiceStatus status)
    {
        last = status;
        Icon = StateIcon.For(status.Engine.State);
        Push();
    }

    public new void Close()
    {
        allowClose = true;
        chat.Dispose();
        base.Close();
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

    async Task InitializeAsync()
    {
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(service.Config.DataDir, "webview2"));
            await view.EnsureCoreWebView2Async(environment);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show("The Microsoft Edge WebView2 Runtime is required. Install it from https://developer.microsoft.com/microsoft-edge/webview2/", "HomeLlm", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        var core = view.CoreWebView2;
        core.Settings.AreDevToolsEnabled = Debugger.IsAttached;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.AddWebResourceRequestedFilter(Origin + "/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) => e.Response = Serve(core.Environment, e.Request.Uri);
        core.NavigationStarting += (_, e) => e.Cancel = !e.Uri.StartsWith(Origin + "/", StringComparison.Ordinal);
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.WebMessageReceived += async (_, e) =>
        {
            if (e.Source.StartsWith(Origin + "/", StringComparison.Ordinal))
            {
                await HandleAsync(e.WebMessageAsJson);
            }
        };
        core.Navigate(Origin + "/index.html");
    }

    static CoreWebView2WebResourceResponse Serve(CoreWebView2Environment environment, string uri)
    {
        var name = "ui/" + new Uri(uri).AbsolutePath.TrimStart('/');
        var stream = typeof(PanelForm).Assembly.GetManifestResourceStream(name);
        if (stream is null)
        {
            return environment.CreateWebResourceResponse(null, 404, "Not Found", "");
        }
        var type = Path.GetExtension(name) switch
        {
            ".html" => "text/html",
            ".css" => "text/css",
            ".js" => "text/javascript",
            ".svg" => "image/svg+xml",
            _ => "application/octet-stream",
        };
        return environment.CreateWebResourceResponse(stream, 200, "OK", $"Content-Type: {type}; charset=utf-8\r\nCache-Control: no-store");
    }

    async Task HandleAsync(string json)
    {
        var message = JsonNode.Parse(json) as JsonObject;
        var command = message?["cmd"]?.GetValue<string>();
        try
        {
            switch (command)
            {
                case "ready":
                    ready = true;
                    Push();
                    break;
                case "load":
                    await service.Scheduler.LoadAsync(message!["profile"]!.GetValue<string>());
                    settings.Set("autoLoad", JsonValue.Create(false));
                    await RefreshAsync();
                    break;
                case "autoMode":
                    await SetAutoAsync(message!["enabled"]!.GetValue<bool>());
                    break;
                case "unload":
                    await UnloadAsync();
                    break;
                case "download":
                    await DownloadAsync(message!["profile"]!.GetValue<string>());
                    break;
                case "cancelDownload":
                    downloading?.Cancel();
                    break;
                case "kvClear":
                    await service.Engine.ClearKvCacheAsync();
                    await RefreshAsync();
                    break;
                case "kvDrop":
                    await service.Engine.DropKvAsync(message!["id"]!.GetValue<string>());
                    await RefreshAsync();
                    break;
                case "tailscale":
                    await ToggleTailscaleAsync();
                    break;
                case "copy":
                    Clipboard.SetText(message!["what"]!.GetValue<string>() switch
                    {
                        "apiKey" => service.Config.Secret("api_key"),
                        "monitorKey" => service.Config.Secret("monitor_token"),
                        "monitor" => HomeLlmService.MonitorUrl(last ?? service.Status()),
                        "tailscale" => last?.Tailscale.Url ?? "",
                        "text" => message["text"]!.GetValue<string>(),
                        _ => last?.GatewayUrl ?? $"http://127.0.0.1:{service.GatewayPort}/v1",
                    });
                    Post(new { type = "toast", text = "Copied" });
                    break;
                case "revealKey":
                    Post(new { type = "apiKey", value = service.Config.Secret("api_key") });
                    break;
                case "openLogs":
                    Open(service.Config.LogsDir);
                    break;
                case "openData":
                    Open(service.Config.DataDir);
                    break;
                case "setting":
                    settings.Set(message!["key"]!.GetValue<string>(), message["value"]);
                    Push();
                    break;
                case "theme":
                    SetCaption(message!["dark"]!.GetValue<bool>(), message["caption"]!.GetValue<string>());
                    break;
                case "chat":
                    await chat.SendAsync(message!["id"]!.GetValue<string>(), message["body"]!.AsObject());
                    break;
                case "chatStop":
                    chat.Stop(message!["id"]!.GetValue<string>());
                    break;
                case "restart":
                    restart();
                    break;
                case "quit":
                    await exit();
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsExpected(error) || error is NullReferenceException or JsonException)
        {
            Warn(error.Message);
        }
    }

    async Task RefreshAsync()
    {
        var status = await Task.Run(service.Status);
        if (!IsDisposed)
        {
            Apply(status);
        }
    }

    async Task DownloadAsync(string reference)
    {
        if (downloading is not null)
        {
            return;
        }
        downloading = new CancellationTokenSource();
        downloadProfile = reference;
        downloadText = "Starting";
        Push();
        var progress = new Progress<DownloadProgress>(p =>
        {
            var size = p.Total is { } total ? $" {p.Done / (double)(1L << 30):0.00} / {total / (double)(1L << 30):0.00} GiB" : "";
            downloadText = $"{p.File}: {p.Stage}{size}";
        });
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var pipeline = new DownloadPipeline(service.Config, new Downloader(http, progress));
            await Task.Run(() => pipeline.TargetAsync(reference, downloading.Token));
            Post(new { type = "toast", text = "Download complete" });
        }
        catch (OperationCanceledException)
        {
            Post(new { type = "toast", text = "Download paused; it resumes where it stopped" });
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or InvalidDataException)
        {
            Warn(error.Message);
        }
        finally
        {
            downloading.Dispose();
            downloading = null;
            downloadProfile = null;
            downloadText = null;
        }
        await RefreshAsync();
    }

    void Push()
    {
        if (ready && last is not null && Visible && WindowState != FormWindowState.Minimized)
        {
            Post(UiSnapshot.Build(service, last, settings, downloadProfile, downloadText));
        }
    }

    void Post(object message)
    {
        if (ready && !IsDisposed)
        {
            view.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
        }
    }

    void Warn(string text)
    {
        if (ready && Visible)
        {
            Post(new { type = "toast", text, error = true });
        }
        else
        {
            MessageBox.Show(text, "HomeLlm", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error) when (IsExpected(error))
        {
            Warn(error.Message);
        }
    }

    static bool IsExpected(Exception error) =>
        error is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ExternalException or NotReadyException or BusyException or ModelControlConflictException;

    static void Open(string directory)
    {
        Directory.CreateDirectory(directory);
        Process.Start("explorer.exe", directory);
    }

    void SetCaption(bool dark, string hex)
    {
        var color = ColorTranslator.FromHtml(hex);
        BackColor = color;
        view.DefaultBackgroundColor = color;
        var useDark = dark ? 1 : 0;
        DwmSetWindowAttribute(Handle, 20, ref useDark, sizeof(int));
        var caption = color.R | (color.G << 8) | (color.B << 16);
        DwmSetWindowAttribute(Handle, 35, ref caption, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
