using HomeLlm.Core.Config;

namespace HomeLlm.Core.Download;

public sealed class DownloadPipeline(HomeConfig config, Downloader downloader)
{
    public async Task RuntimeAsync(CancellationToken ct)
    {
        if (File.Exists(config.ServerPath))
        {
            downloader.Report($"llama.cpp {config.App.Runtime.Tag}", "present");
            return;
        }
        foreach (var asset in config.App.Runtime.Assets)
        {
            var archive = await downloader.FetchAsync(asset.Url, Path.Combine(config.DownloadsDir, asset.Name), asset.Sha256, ct);
            Archive.Extract(archive, Path.GetDirectoryName(config.ServerPath)!);
        }
    }

    public Task CloudflaredAsync(CancellationToken ct)
    {
        var binary = config.App.Tunnel.Binary;
        return downloader.FetchAsync(binary.Url, config.CloudflaredPath, binary.Sha256, ct);
    }

    public async Task TargetAsync(string target, CancellationToken ct)
    {
        var files = target.Contains('/')
            ? config.Files(config.Profile(target)).ToList()
            : config.Files(config.Model(target), config.Model(target).Mmproj is not null).ToList();
        await RuntimeAsync(ct);
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, config.App.Download.ParallelFiles),
            CancellationToken = ct,
        };
        await Parallel.ForEachAsync(files, options, async (file, token) =>
            await downloader.FetchAsync(HuggingFaceUrl(file.Set, file.File), file.Path, file.File.Sha256, token));
    }

    public static string HuggingFaceUrl(FileSet set, ModelFile file)
    {
        var path = string.Join('/', file.Path.Split('/').Select(Uri.EscapeDataString));
        return $"https://huggingface.co/{set.Repo}/resolve/{set.Revision}/{path}";
    }
}
