using HomeLlm.Core.Config;
using HomeLlm.Core.Gateway;

namespace HomeLlm.App;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        using var instance = new Mutex(true, @"Local\HomeLlm.App", out var first);
        if (!first)
        {
            MessageBox.Show("HomeLlm is already running. Look for it in the system tray.", "HomeLlm");
            return;
        }
        ApplicationConfiguration.Initialize();
        HomeLlmService service;
        try
        {
            service = HomeLlmService.StartAsync(HomeConfig.Load()).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException)
        {
            MessageBox.Show(error.Message, "HomeLlm could not start", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        Application.Run(new TrayContext(service, showPanel: !args.Contains("--minimized")));
    }
}
