using System.Diagnostics;
using System.Text;

namespace HomeLlm.Core.Processes;

public sealed class ManagedProcess(string name, string logDirectory, int keepLogs) : IDisposable
{
    readonly Lock gate = new();
    readonly Lock logGate = new();
    Process? current;
    StreamWriter? log;

    public string? LogPath { get; private set; }
    public event Action<string>? Output;
    public event Action<int>? Exited;

    public bool Running
    {
        get
        {
            lock (gate)
            {
                return current is { HasExited: false };
            }
        }
    }

    public void Start(string exe, IEnumerable<string> args, IReadOnlyDictionary<string, string?>? environment = null)
    {
        lock (gate)
        {
            if (current is { HasExited: false })
            {
                throw new InvalidOperationException($"{name} is already running");
            }
            current?.Dispose();
            current = null;
            OpenLog();
            var info = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args)
            {
                info.ArgumentList.Add(arg);
            }
            foreach (var (key, value) in environment ?? new Dictionary<string, string?>())
            {
                if (value is null)
                {
                    info.Environment.Remove(key);
                }
                else
                {
                    info.Environment[key] = value;
                }
            }
            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => Write(e.Data);
            process.ErrorDataReceived += (_, e) => Write(e.Data);
            process.Exited += (_, _) => OnExited(process);
            process.Start();
            ChildProcessJob.Assign(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            current = process;
        }
    }

    public void Stop(TimeSpan wait)
    {
        Process? process;
        lock (gate)
        {
            process = current;
            current = null;
        }
        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                    process.WaitForExit(wait);
                }
            }
            catch (InvalidOperationException)
            {
            }
            process.Dispose();
        }
        CloseLog();
    }

    public double? WorkingSetGib()
    {
        lock (gate)
        {
            try
            {
                if (current is not { HasExited: false } process)
                {
                    return null;
                }
                process.Refresh();
                return Math.Round(process.WorkingSet64 / (double)(1L << 30), 2);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    public void Dispose() => Stop(TimeSpan.FromSeconds(5));

    void OnExited(Process process)
    {
        int code;
        lock (gate)
        {
            if (!ReferenceEquals(current, process))
            {
                return;
            }
            code = process.ExitCode;
        }
        Exited?.Invoke(code);
    }

    void OpenLog()
    {
        Directory.CreateDirectory(logDirectory);
        var old = new DirectoryInfo(logDirectory).GetFiles($"{name}-*.log")
            .OrderByDescending(f => f.Name)
            .Skip(Math.Max(keepLogs - 1, 0));
        foreach (var file in old)
        {
            try
            {
                file.Delete();
            }
            catch (IOException)
            {
            }
        }
        lock (logGate)
        {
            log?.Dispose();
            LogPath = Path.Combine(logDirectory, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");
            log = new StreamWriter(LogPath, false, new UTF8Encoding(false)) { AutoFlush = true };
        }
    }

    void CloseLog()
    {
        lock (logGate)
        {
            log?.Dispose();
            log = null;
        }
    }

    void Write(string? line)
    {
        if (line is null)
        {
            return;
        }
        lock (logGate)
        {
            log?.WriteLine(line);
        }
        Output?.Invoke(line);
    }
}
