using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using SkiaSharp;

namespace KiboWebViewer;

public sealed class ThumbnailCache
{
    private const long MaxCacheBytes = 256L * 1024 * 1024;
    private readonly string _cacheDir;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private int _writesSincePrune;

    public ThumbnailCache(string? cacheDir = null)
    {
        _cacheDir = cacheDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AzurAssistant", "kibo-web-cache");
        Directory.CreateDirectory(_cacheDir);
    }

    public async Task<(byte[] Bytes, string ContentType)?> GetOrCreateAsync(string sourcePath, string mode, CancellationToken ct)
    {
        if (!File.Exists(sourcePath)) return null;

        if (string.Equals(mode, "raw", StringComparison.OrdinalIgnoreCase))
        {
            var raw = await ReadFileSharedAsync(sourcePath, ct);
            return raw is null ? null : (raw, "image/png");
        }

        var isThumb = !string.Equals(mode, "view", StringComparison.OrdinalIgnoreCase);
        var maxWidth = isThumb ? 640 : 1920;
        var quality = isThumb ? 80 : 88;
        var info = new FileInfo(sourcePath);
        if (!info.Exists || info.Length <= 0) return null;

        var keyRaw = $"{sourcePath}|{info.LastWriteTimeUtc.Ticks}|{info.Length}|{maxWidth}|{quality}";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyRaw))).ToLowerInvariant();
        var cachePath = Path.Combine(_cacheDir, $"{key}.webp");

        if (File.Exists(cachePath))
        {
            var cached = await ReadFileSharedAsync(cachePath, ct);
            if (cached is { Length: > 0 }) return (cached, "image/webp");
        }

        var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (File.Exists(cachePath))
            {
                var cached = await ReadFileSharedAsync(cachePath, ct);
                if (cached is { Length: > 0 }) return (cached, "image/webp");
            }

            var sourceBytes = await ReadFileSharedAsync(sourcePath, ct);
            if (sourceBytes is null) return null;

            var encoded = await Task.Run(() => EncodeWebp(sourceBytes, maxWidth, quality), ct);
            if (encoded is null) return (sourceBytes, "image/png");

            try
            {
                var tmp = cachePath + ".tmp";
                await File.WriteAllBytesAsync(tmp, encoded, ct);
                File.Move(tmp, cachePath, overwrite: true);
                if (Interlocked.Increment(ref _writesSincePrune) % 40 == 0)
                    _ = Task.Run(PruneOldEntries);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            return (encoded, "image/webp");
        }
        finally
        {
            gate.Release();
            _locks.TryRemove(key, out _);
        }
    }

    private static byte[]? EncodeWebp(byte[] sourceBytes, int maxWidth, int quality)
    {
        using var bitmap = SKBitmap.Decode(sourceBytes);
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0) return null;

        SKBitmap target = bitmap;
        var ownsTarget = false;
        try
        {
            if (bitmap.Width > maxWidth)
            {
                var height = Math.Max(1, (int)Math.Round((double)bitmap.Height * maxWidth / bitmap.Width));
                var resized = bitmap.Resize(new SKImageInfo(maxWidth, height, bitmap.ColorType, bitmap.AlphaType),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (resized is not null)
                {
                    target = resized;
                    ownsTarget = true;
                }
            }

            using var image = SKImage.FromBitmap(target);
            using var data = image.Encode(SKEncodedImageFormat.Webp, quality);
            return data?.ToArray();
        }
        finally
        {
            if (ownsTarget) target.Dispose();
        }
    }

    private static async Task<byte[]?> ReadFileSharedAsync(string path, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, useAsync: true);
                using var ms = new MemoryStream((int)Math.Min(stream.Length, 16 * 1024 * 1024));
                await stream.CopyToAsync(ms, ct);
                return ms.ToArray();
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (IOException) when (attempt < 3)
            {
                await Task.Delay(80, ct);
            }
        }
        return null;
    }

    private void PruneOldEntries()
    {
        try
        {
            var files = new DirectoryInfo(_cacheDir).EnumerateFiles("*.webp")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToArray();
            long total = 0;
            foreach (var f in files)
            {
                total += f.Length;
                if (total > MaxCacheBytes)
                {
                    try { f.Delete(); } catch { }
                }
            }
        }
        catch { }
    }
}
