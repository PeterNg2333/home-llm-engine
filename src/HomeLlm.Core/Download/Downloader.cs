using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace HomeLlm.Core.Download;

public sealed record DownloadProgress(string File, string Stage, long Done, long? Total);

public sealed class Downloader(HttpClient http, IProgress<DownloadProgress>? progress = null)
{
    const int BufferSize = 1 << 20;
    const int Attempts = 5;
    static readonly TimeSpan Stall = TimeSpan.FromSeconds(90);

    public async Task<string> FetchAsync(string url, string path, string sha256, CancellationToken ct)
    {
        var name = Path.GetFileName(path);
        if (await IsVerifiedAsync(path, sha256, ct))
        {
            Report(name, "verified");
            return path;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var part = path + ".part";
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await TransferAsync(url, part, name, ct);
                break;
            }
            catch (Exception error) when (attempt < Attempts
                && !ct.IsCancellationRequested
                && error is HttpRequestException or IOException or OperationCanceledException)
            {
                Report(name, $"retry {attempt}: {error.Message}");
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
            }
        }
        Report(name, "checking");
        if (!Matches(await HashAsync(part, ct), sha256))
        {
            File.Delete(part);
            throw new InvalidDataException($"Checksum mismatch for {name}; partial file removed, retry");
        }
        File.Move(part, path, true);
        WriteMarker(path, sha256);
        Report(name, "verified");
        return path;
    }

    public async Task<bool> IsVerifiedAsync(string path, string sha256, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return false;
        }
        var marker = path + ".verified";
        if (File.Exists(marker) && File.ReadAllText(marker) == Stamp(path, sha256))
        {
            return true;
        }
        Report(Path.GetFileName(path), "checking");
        if (!Matches(await HashAsync(path, ct), sha256))
        {
            return false;
        }
        WriteMarker(path, sha256);
        return true;
    }

    public void Report(string file, string stage, long done = 0, long? total = null) =>
        progress?.Report(new DownloadProgress(file, stage, done, total));

    async Task TransferAsync(string url, string part, string name, CancellationToken ct)
    {
        var offset = File.Exists(part) ? new FileInfo(part).Length : 0;
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("home-llm-engine/1.0");
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
        }
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(Stall);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            return;
        }
        if ((int)response.StatusCode is >= 400 and < 500)
        {
            throw new InvalidOperationException($"{name}: HTTP {(int)response.StatusCode} from {url}");
        }
        response.EnsureSuccessStatusCode();
        var resumed = offset > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        var done = resumed ? offset : 0;
        var total = response.Content.Headers.ContentLength + done;
        await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
        await using var target = new FileStream(part, resumed ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, BufferSize, true);
        var buffer = new byte[BufferSize];
        var reported = DateTime.UtcNow;
        Report(name, resumed ? "resuming" : "downloading", done, total);
        while (true)
        {
            stall.CancelAfter(Stall);
            var read = await source.ReadAsync(buffer, stall.Token);
            if (read == 0)
            {
                break;
            }
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            if (DateTime.UtcNow - reported > TimeSpan.FromSeconds(1))
            {
                Report(name, "downloading", done, total);
                reported = DateTime.UtcNow;
            }
        }
        Report(name, "downloaded", done, total);
    }

    public static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    static bool Matches(string actual, string expected) =>
        string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    static string Stamp(string path, string sha256)
    {
        var info = new FileInfo(path);
        return $"{sha256.ToLowerInvariant()} {info.Length} {info.LastWriteTimeUtc.Ticks}";
    }

    static void WriteMarker(string path, string sha256) =>
        File.WriteAllText(path + ".verified", Stamp(path, sha256));
}
