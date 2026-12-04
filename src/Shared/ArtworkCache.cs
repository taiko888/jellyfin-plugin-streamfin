using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Controller.Channels;
using Microsoft.Extensions.Logging;

namespace StreamFin;

/// <summary>Downloads remote catalogue artwork to StreamFin's data folder. Jellyfin image paths must be local paths.</summary>
public sealed class ArtworkCache(SafeHttp http, ILogger<ArtworkCache> logger)
{
    private const int ImageLimit = 10 * 1024 * 1024;
    private readonly SemaphoreSlim gate = new(4, 4);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<string?>> pending = new(StringComparer.Ordinal);

    private string? Root => Plugin.Instance is { } plugin ? Path.Combine(plugin.DataFolderPath, "artwork-cache") : null;

    public async Task<string?> GetLocalPathAsync(string? address, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(address) || !Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || Root is not { } root) return null;

        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)));
        var known = Directory.Exists(root) ? Directory.EnumerateFiles(root, key + ".*").FirstOrDefault() : null;
        if (known is not null && new FileInfo(known).Length is > 0 and <= ImageLimit) return known;

        var task = pending.GetOrAdd(key, _ => DownloadAsync(uri, root, key));
        try { return await task.WaitAsync(ct); }
        finally { if (task.IsCompleted) pending.TryRemove(new KeyValuePair<string, Task<string?>>(key, task)); }
    }

    private async Task<string?> DownloadAsync(Uri uri, string root, string key)
    {
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(10))) return null;
        var temporary = Path.Combine(root, key + ".tmp");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            using var response = await http.OpenAsync(uri, false, timeout.Token, open: true);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > ImageLimit) return null;
            Directory.CreateDirectory(root);
            await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token))
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            {
                var buffer = new byte[65536];
                var total = 0;
                for (int count; (count = await input.ReadAsync(buffer, timeout.Token)) > 0;)
                {
                    total += count;
                    if (total > ImageLimit) return null;
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                }
            }
            var extension = ImageExtension(temporary);
            if (extension is null) return null;
            var destination = Path.Combine(root, key + extension);
            File.Move(temporary, destination, true);
            return destination;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or ProviderException or UnauthorizedAccessException or OperationCanceledException)
        {
            logger.LogDebug("StreamFin artwork download failed ({ErrorType})", ex.GetType().Name);
            return null;
        }
        finally
        {
            try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            gate.Release();
        }
    }

    private static string? ImageExtension(string path)
    {
        Span<byte> header = stackalloc byte[12];
        using var stream = File.OpenRead(path);
        var read = stream.Read(header);
        var bytes = header[..read];
        if (bytes.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return ".jpg";
        if (bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return ".png";
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)) return ".webp";
        return null;
    }

    public async Task PrepareAsync(IEnumerable<ChannelItemInfo> items, CancellationToken ct)
    {
        foreach (var item in items)
        {
            if (item.ImageUrl is { } image)
                item.ImageUrl = Uri.TryCreate(image, UriKind.Absolute, out var imageUri) && imageUri.Scheme == Uri.UriSchemeHttps
                    ? await GetLocalPathAsync(image, ct) : (Path.IsPathFullyQualified(image) ? image : null);
            if (ArtworkStore.Get(item.Id) is { } art)
            {
                var backdrop = await GetLocalPathAsync(art.Backdrop, ct) ?? art.Backdrop;
                var logo = await GetLocalPathAsync(art.Logo, ct) ?? art.Logo;
                var banner = await GetLocalPathAsync(art.Banner, ct) ?? art.Banner;
                var primary = await GetLocalPathAsync(art.Primary, ct) ?? art.Primary;
                ArtworkStore.Set(item.Id, new Artwork(backdrop, logo, banner, primary));
            }
        }
    }
}
