using System.Text.Json.Nodes;
using HomeLlm.Core.Config;

namespace HomeLlm.Core.Tests;

sealed class TempDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("homellm-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, true);
        }
        catch (IOException)
        {
        }
    }
}

static class TestConfig
{
    public static HomeConfig Create(string data, Action<JsonObject>? patch = null) =>
        HomeConfig.Load(null, app =>
        {
            app["paths"] = new JsonObject { ["data"] = data };
            app["gateway"]!["port"] = 0;
            app["admin"]!["port"] = 0;
            app["engine"]!["autoLoad"] = false;
            patch?.Invoke(app);
        });
}
