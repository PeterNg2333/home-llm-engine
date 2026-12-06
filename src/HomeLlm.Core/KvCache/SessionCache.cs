using System.Text.Json.Nodes;
using HomeLlm.Core.Engine;

namespace HomeLlm.Core.KvCache;

public sealed class SessionCache(KvStore store, Action<string, JsonObject> record)
{
    string? inSlot;

    public KvStore Store => store;

    public string? InSlotId => inSlot is null ? null : $"{Path.GetFileName(store.SessionDirectory)}/{KvStore.FileName(inSlot)}";

    public void Forget() => inSlot = null;

    public async Task<string?> RestoreAsync(LlamaClient client, string? session, CancellationToken ct)
    {
        var previous = inSlot;
        inSlot = null;
        if (session is null)
        {
            return null;
        }
        if (session == previous)
        {
            return "in memory";
        }
        if (!store.Has(session))
        {
            return "new";
        }
        try
        {
            await client.JsonAsync(HttpMethod.Post, "/slots/0?action=restore", new JsonObject { ["filename"] = KvStore.FileName(session) }, ct);
            store.Touch(session);
            return "restored";
        }
        catch (Exception error) when (error is LlamaException or HttpRequestException)
        {
            store.Remove(session);
            record("kvError", new JsonObject { ["action"] = "restore", ["error"] = error.Message });
            return "restore failed";
        }
    }

    public async Task<string?> SaveAsync(LlamaClient client, string? session)
    {
        inSlot = session;
        if (session is null)
        {
            return null;
        }
        try
        {
            await client.JsonAsync(HttpMethod.Post, "/slots/0?action=save", new JsonObject { ["filename"] = KvStore.FileName(session) }, CancellationToken.None);
            store.Touch(session);
            if (store.Evict() is { Count: > 0 } evicted)
            {
                record("kvEvict", new JsonObject { ["files"] = evicted.Count });
            }
            return null;
        }
        catch (Exception error) when (error is LlamaException or HttpRequestException or IOException)
        {
            store.Remove(session);
            record("kvError", new JsonObject { ["action"] = "save", ["error"] = error.Message });
            return "save failed";
        }
    }
}
