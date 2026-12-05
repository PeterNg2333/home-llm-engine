using System.IO.Compression;

namespace HomeLlm.Core.Download;

public static class Archive
{
    public static void Extract(string archive, string destination)
    {
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(archive);
        var targets = zip.Entries.Select(entry => (Entry: entry, Path: Path.GetFullPath(Path.Combine(root, entry.FullName)))).ToList();
        var unsafeEntry = targets.FirstOrDefault(t => !t.Path.StartsWith(root, StringComparison.OrdinalIgnoreCase));
        if (unsafeEntry.Entry is not null)
        {
            throw new InvalidDataException("Unsafe path in archive: " + unsafeEntry.Entry.FullName);
        }
        foreach (var (entry, path) in targets)
        {
            if (entry.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(path);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            entry.ExtractToFile(path, true);
        }
    }
}
