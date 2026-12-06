using System.Security.Cryptography;
using System.Text;

namespace HomeLlm.Core.KvCache;

public sealed record KvSummary(string Directory, int Sessions, double UsedGib, double MaxGib);

public sealed record KvEntry(string Id, string Scope, long Bytes, DateTime LastUsedUtc);

public sealed class KvStore
{
    public KvStore(string root, double maxGib, string scope)
    {
        Root = root;
        MaxBytes = (long)(maxGib * (1L << 30));
        SessionDirectory = Path.Combine(root, scope);
        Directory.CreateDirectory(SessionDirectory);
    }

    public string Root { get; }
    public long MaxBytes { get; }
    public string SessionDirectory { get; }

    public static string FileName(string session) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(session)))[..32] + ".bin";

    public bool Has(string session) => File.Exists(PathOf(session));

    public void Touch(string session) => File.SetLastWriteTimeUtc(PathOf(session), DateTime.UtcNow);

    public void Remove(string session) => File.Delete(PathOf(session));

    public IReadOnlyList<string> Evict()
    {
        var entries = Files(Root).OrderBy(f => f.LastWriteTimeUtc).ToList();
        var total = entries.Sum(f => f.Length);
        var removed = new List<string>();
        foreach (var file in entries)
        {
            if (total <= MaxBytes)
            {
                break;
            }
            total -= file.Length;
            file.Delete();
            removed.Add(file.FullName);
        }
        return removed;
    }

    public KvSummary Summary() => Summarize(Root, MaxBytes / (double)(1L << 30));

    public static KvSummary Summarize(string root, double maxGib)
    {
        var files = Files(root).ToList();
        return new KvSummary(root, files.Count, Math.Round(files.Sum(f => f.Length) / (double)(1L << 30), 3), maxGib);
    }

    public static IReadOnlyList<KvEntry> Entries(string root) =>
        Files(root)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new KvEntry($"{f.Directory!.Name}/{f.Name}", f.Directory.Name, f.Length, f.LastWriteTimeUtc))
            .ToList();

    public static void Delete(string root, string id)
    {
        var parts = id.Split('/');
        if (parts.Length != 2
            || parts.Any(p => p.Length == 0 || p is "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            || Path.GetExtension(parts[1]) != ".bin")
        {
            throw new ArgumentException("Unknown KV cache entry");
        }
        File.Delete(Path.Combine(root, parts[0], parts[1]));
    }

    public static void ClearAll(string root)
    {
        foreach (var file in Files(root))
        {
            file.Delete();
        }
    }

    string PathOf(string session) => Path.Combine(SessionDirectory, FileName(session));

    static IEnumerable<FileInfo> Files(string root)
    {
        var directory = new DirectoryInfo(root);
        return directory.Exists
            ? directory.EnumerateDirectories().SelectMany(d => d.EnumerateFiles("*.bin"))
            : [];
    }
}
