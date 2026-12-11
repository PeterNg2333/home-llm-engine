using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using HomeLlm.Core.Config;
using HomeLlm.Core.Gateway;
using HomeLlm.Core.Engine;

namespace HomeLlm.App;

static class Program
{
    const string MutexName = @"Local\HomeLlm.App";
    const string ShowEventName = @"Local\HomeLlm.App.Show";
    const string ShownEventName = @"Local\HomeLlm.App.Shown";

    [STAThread]
    static void Main(string[] args)
    {
        var restart = args.Contains("--restart");
        var minimized = args.Contains("--minimized");
        var resumeIndex = Array.IndexOf(args, "--resume-profile");
        var resume = resumeIndex >= 0 && resumeIndex + 1 < args.Length
            ? new RestartPlan(args[resumeIndex + 1], args.Contains("--resume-auto")) : null;

        using var instance = AcquireInstance(restart, minimized);
        if (instance is null)
        {
            return;
        }
        ApplicationConfiguration.Initialize();
        HomeLlmService service;
        try
        {
            service = HomeLlmService.StartAsync(HomeConfig.Load(), startSuspended: resume is not null).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException)
        {
            MessageBox.Show(error.Message, "HomeLlm could not start", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        Application.Run(new TrayContext(service, showPanel: !minimized, ShowEventName, ShownEventName, resume));
    }

    static Mutex? AcquireInstance(bool restart, bool minimized)
    {
        var mutex = new Mutex(true, MutexName, out var first);
        if (first)
        {
            return mutex;
        }
        mutex.Dispose();

        if (!restart)
        {
            if (minimized || TryShowExisting())
            {
                return null;
            }
        }

        StopExisting();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var retry = new Mutex(false, MutexName);
            try
            {
                if (retry.WaitOne(TimeSpan.FromMilliseconds(250)))
                {
                    return retry;
                }
            }
            catch (AbandonedMutexException)
            {
                return retry;
            }
            retry.Dispose();
        }

        MessageBox.Show("HomeLlm is already running and could not be restarted.", "HomeLlm", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return null;
    }

    static bool TryShowExisting()
    {
        try
        {
            using var show = EventWaitHandle.OpenExisting(ShowEventName);
            using var shown = EventWaitHandle.OpenExisting(ShownEventName);
            shown.Reset();
            show.Set();
            return shown.WaitOne(TimeSpan.FromSeconds(2));
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    static void StopExisting()
    {
        TryAdminShutdown();
        var current = Environment.ProcessId;
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            var others = OtherInstances(current);
            if (others.Count == 0)
            {
                return;
            }
            DisposeAll(others);
            Thread.Sleep(250);
        }
        var remaining = OtherInstances(current);
        foreach (var process in remaining)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    static void TryAdminShutdown()
    {
        try
        {
            var config = HomeConfig.Load();
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{config.App.Admin.Port}/admin/shutdown")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Secret("admin_token"));
            using var response = http.Send(request);
        }
        catch
        {
        }
    }

    static List<Process> OtherInstances(int currentPid)
    {
        var name = Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? "HomeLlm";
        var result = new List<Process>();
        foreach (var process in Process.GetProcessesByName(name))
        {
            if (process.Id == currentPid)
            {
                process.Dispose();
                continue;
            }
            result.Add(process);
        }
        return result;
    }

    static void DisposeAll(List<Process> processes)
    {
        foreach (var process in processes)
        {
            process.Dispose();
        }
    }
}
