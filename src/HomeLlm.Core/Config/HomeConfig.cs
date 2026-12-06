using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomeLlm.Core.Config;

public sealed class HomeConfig
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    static readonly JsonDocumentOptions Document = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    HomeConfig(string root, AppSettings app, IReadOnlyDictionary<string, ModelSpec> models)
    {
        Root = root;
        App = app;
        Models = models;
        SystemPrompt = app.Gateway.SystemPromptFile is { Length: > 0 } file
            ? File.ReadAllText(Resolve(file)).Trim()
            : null;
    }

    public string Root { get; }
    public AppSettings App { get; }
    public IReadOnlyDictionary<string, ModelSpec> Models { get; }
    public string? SystemPrompt { get; }

    public string DataDir => Resolve(App.Paths.Data);
    public string ModelsDir => App.Paths.Models is { } models ? Resolve(models) : Path.Combine(DataDir, "models");
    public string KvCacheDir => App.Paths.KvCache is { } kv ? Resolve(kv) : Path.Combine(DataDir, "kvcache");
    public string RuntimeDir => Path.Combine(DataDir, "runtime");
    public string DownloadsDir => Path.Combine(DataDir, "downloads");
    public string LogsDir => Path.Combine(DataDir, "logs");
    public string StateDir => Path.Combine(DataDir, "state");
    public string DatabasePath => Path.Combine(DataDir, "homellm.db");
    public string UsageDatabasePath => Path.Combine(DataDir, "usage.db");
    public string ServerPath => Path.Combine(RuntimeDir, App.Runtime.Tag, App.Runtime.Server);
    public string CloudflaredPath => Path.Combine(RuntimeDir, "cloudflared", "cloudflared.exe");

    public IEnumerable<ProfileRef> Profiles =>
        Models.Values.SelectMany(model => model.Profiles.Select(p => new ProfileRef(model, p.Key, p.Value)));

    public ProfileRef Profile(string reference)
    {
        var parts = reference.Split('/', 2);
        if (parts.Length == 2
            && Models.TryGetValue(parts[0], out var model)
            && model.Profiles.TryGetValue(parts[1], out var spec))
        {
            return new ProfileRef(model, parts[1], spec);
        }
        var known = string.Join(", ", Profiles.Select(p => p.Reference));
        throw new ArgumentException($"Unknown profile '{reference}'. Available: {known}");
    }

    public ModelSpec Model(string id) =>
        Models.TryGetValue(id, out var model)
            ? model
            : throw new ArgumentException($"Unknown model '{id}'. Available: {string.Join(", ", Models.Keys)}");

    public string FilePath(ModelSpec model, ModelFile file) =>
        Path.Combine(ModelsDir, model.Id, Path.GetFileName(file.Path));

    public IEnumerable<LocalFile> Files(ModelSpec model, bool vision)
    {
        foreach (var file in model.Weights.Files)
        {
            yield return new LocalFile(model.Weights, file, FilePath(model, file));
        }
        if (!vision)
        {
            yield break;
        }
        var mmproj = model.Mmproj ?? throw new InvalidOperationException($"{model.Id} has no vision projector");
        foreach (var file in mmproj.Files)
        {
            yield return new LocalFile(mmproj, file, FilePath(model, file));
        }
    }

    public IEnumerable<LocalFile> Files(ProfileRef profile) => Files(profile.Model, profile.Spec.Vision);

    public IEnumerable<string> MissingFiles(ProfileRef profile)
    {
        if (!File.Exists(ServerPath))
        {
            yield return $"llama.cpp {App.Runtime.Tag}";
        }
        foreach (var file in Files(profile).Where(f => !File.Exists(f.Path)))
        {
            yield return Path.GetFileName(file.Path);
        }
    }

    public string Secret(string name)
    {
        Directory.CreateDirectory(StateDir);
        var path = Path.Combine(StateDir, name);
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(stream);
            writer.Write(Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)));
        }
        catch (IOException) when (File.Exists(path))
        {
        }
        var value = File.ReadAllText(path).Trim();
        return value.Length >= 24
            ? value
            : throw new InvalidOperationException($"{path} is too short; delete it to generate a new one");
    }

    string Resolve(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path);
        return Path.GetFullPath(Path.IsPathRooted(expanded) ? expanded : Path.Combine(Root, expanded));
    }

    public static HomeConfig Load(string? root = null, Action<JsonObject>? patch = null)
    {
        root ??= FindRoot();
        var configDir = Path.Combine(root, "config");
        var app = Parse(Path.Combine(configDir, "app.json"));
        var local = Path.Combine(configDir, "local.json");
        if (File.Exists(local))
        {
            Merge(app, Parse(local));
        }
        patch?.Invoke(app);
        var settings = app.Deserialize<AppSettings>(Json) ?? new AppSettings();
        if (settings.Engine.DefaultProfile == "qwen4-35b-a3b/28k")
        {
            settings = settings with { Engine = settings.Engine with { DefaultProfile = "qwen4-35b-a3b/vision-28k" } };
        }
        var models = new Dictionary<string, ModelSpec>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(configDir, "models"), "*.json").Order())
        {
            var id = Path.GetFileNameWithoutExtension(file);
            var spec = Parse(file).Deserialize<ModelSpec>(Json)
                ?? throw new InvalidDataException($"{file} is empty");
            models[id] = spec with { Id = id };
        }
        return new HomeConfig(root, settings, models);
    }

    public static string FindRoot()
    {
        if (Environment.GetEnvironmentVariable("HOMELLM_ROOT") is { Length: > 0 } fromEnvironment)
        {
            return Path.GetFullPath(fromEnvironment);
        }
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "config", "app.json")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("config/app.json not found above the program folder; set HOMELLM_ROOT");
    }

    static JsonObject Parse(string path) =>
        JsonNode.Parse(File.ReadAllText(path), documentOptions: Document) as JsonObject
        ?? throw new InvalidDataException($"{path} must contain a JSON object");

    static void Merge(JsonObject target, JsonObject source)
    {
        foreach (var (key, value) in source.ToList())
        {
            if (value is JsonObject child && target[key] is JsonObject existing)
            {
                Merge(existing, child);
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }
}
