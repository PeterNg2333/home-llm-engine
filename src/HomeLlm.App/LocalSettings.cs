using System.Text.Json;
using System.Text.Json.Nodes;
using HomeLlm.Core.Config;
using Microsoft.Win32;

namespace HomeLlm.App;

sealed class LocalSettings
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    static readonly HashSet<string> NeedRestart = ["kvEnabled", "kvMaxGib", "maxQueue", "records"];
    readonly string path;

    public LocalSettings(HomeConfig config)
    {
        path = Path.Combine(config.Root, "config", "local.json");
        var app = config.App;
        StartWithWindows = ReadStartWithWindows();
        AutoStart = app.Engine.AutoStart;
        AutoLoad = app.Engine.AutoLoad;
        DefaultProfile = app.Engine.DefaultProfile;
        KvEnabled = app.KvCache.Enabled;
        KvMaxGib = app.KvCache.MaxGib;
        MaxQueue = app.Gateway.MaxQueue;
        Records = app.Records.Enabled;
    }

    public bool StartWithWindows { get; private set; }
    public bool AutoStart { get; private set; }
    public bool AutoLoad { get; private set; }
    public string DefaultProfile { get; private set; }
    public bool KvEnabled { get; private set; }
    public double KvMaxGib { get; private set; }
    public int MaxQueue { get; private set; }
    public bool Records { get; private set; }
    public bool RestartNeeded { get; private set; }

    public void Set(string key, JsonNode? value)
    {
        switch (key)
        {
            case "startWithWindows":
                StartWithWindows = value!.GetValue<bool>();
                WriteStartWithWindows(StartWithWindows);
                return;
            case "autoStart":
                AutoStart = value!.GetValue<bool>();
                Write("engine", "autoStart", AutoStart);
                break;
            case "autoLoad":
                AutoLoad = value!.GetValue<bool>();
                Write("engine", "autoLoad", AutoLoad);
                break;
            case "defaultProfile":
                DefaultProfile = value!.GetValue<string>();
                Write("engine", "defaultProfile", DefaultProfile);
                break;
            case "kvEnabled":
                KvEnabled = value!.GetValue<bool>();
                Write("kvCache", "enabled", KvEnabled);
                break;
            case "kvMaxGib":
                KvMaxGib = Math.Clamp(value!.GetValue<double>(), 1, 256);
                Write("kvCache", "maxGib", KvMaxGib);
                break;
            case "maxQueue":
                MaxQueue = Math.Clamp(value!.GetValue<int>(), 1, 64);
                Write("gateway", "maxQueue", MaxQueue);
                break;
            case "records":
                Records = value!.GetValue<bool>();
                Write("records", "enabled", Records);
                break;
            default:
                throw new ArgumentException($"Unknown setting '{key}'");
        }
        RestartNeeded |= NeedRestart.Contains(key);
    }

    void Write(string section, string key, JsonNode value)
    {
        var root = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path), documentOptions: Lenient) as JsonObject ?? [] : [];
        if (root[section] is not JsonObject target)
        {
            target = [];
            root[section] = target;
        }
        target[key] = value;
        File.WriteAllText(path, root.ToJsonString(Indented) + Environment.NewLine);
    }

    static bool ReadStartWithWindows()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue("HomeLlm") is string;
    }

    static void WriteStartWithWindows(bool enabled)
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
}
