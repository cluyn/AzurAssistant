using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using AzurAssistant.Contracts;
using Microsoft.ML.OnnxRuntime;
using RapidOcrNet;
using SkiaSharp;

namespace AzurAssistant.Vision;

public enum OcrPreprocessing { Original, WhiteText, LocalContrast, RedText }

/// <summary>Local Chinese PP-OCRv5 inference; one serialized, lazily loaded CPU session set per reader.</summary>
public sealed class PpOcrReader(string? modelDirectory = null) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private RapidOcr? _engine;
    private bool _disposed;
    private readonly string _modelDirectory = modelDirectory ?? Path.Combine(AppContext.BaseDirectory, "models", "ppocr-v5");
    private static readonly RapidOcrOptions Options = RapidOcrOptions.Default with
    {
        ImgResize = 1920, Padding = 20, MaxSideLen = 2400, DoAngle = false,
        TextScore = 0.60f, RecMaxDegreeOfParallelism = 1
    };

    public async Task<IReadOnlyList<TextRegion>> ReadAsync(FrameSnapshot frame, CancellationToken token,
        PixelRegion? region = null, int scale = 1, OcrPreprocessing preprocessing = OcrPreprocessing.Original)
    {
        token.ThrowIfCancellationRequested();
        var roi = region ?? new PixelRegion(0, 0, frame.Width, frame.Height);
        roi.Validate(frame.Width, frame.Height);
        if (scale is < 1 or > 3 || (long)roi.Width * scale > 6000 || (long)roi.Height * scale > 6000)
            throw new ArgumentOutOfRangeException(nameof(scale));
        if (!Enum.IsDefined(preprocessing)) throw new ArgumentOutOfRangeException(nameof(preprocessing));
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(() => Read(frame, roi, scale, preprocessing, token), token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private unsafe IReadOnlyList<TextRegion> Read(FrameSnapshot frame, PixelRegion roi, int scale, OcrPreprocessing preprocessing, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _engine ??= LoadEngine(token);
        var width = checked(roi.Width * scale);
        var height = checked(roi.Height * scale);
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        var dstBase = (byte*)bitmap.GetPixels();
        var dstStride = bitmap.RowBytes;
        if (scale == 1 && preprocessing == OcrPreprocessing.Original)
        {
            // Fast path: direct row memcpy into SKBitmap with opaque alpha pass (avoids ~630k Span.Slice/CopyTo calls per 1080p panel).
            var rowBytes = roi.Width * 4;
            fixed (byte* srcBase = frame.Pixels.Span)
            {
                for (var y = 0; y < height; y++)
                {
                    token.ThrowIfCancellationRequested();
                    var srcRow = srcBase + ((roi.Y + y) * frame.Width + roi.X) * 4;
                    var dstRow = dstBase + y * dstStride;
                    Buffer.MemoryCopy(srcRow, dstRow, dstStride, rowBytes);
                    for (var i = 3; i < rowBytes; i += 4) dstRow[i] = 255;
                }
            }
        }
        else
        {
            var contrast = preprocessing == OcrPreprocessing.LocalContrast ? EnhanceLocalContrast(frame, roi, token) : null;
            fixed (byte* srcBase = frame.Pixels.Span)
            {
                for (var y = 0; y < height; y++)
                {
                    token.ThrowIfCancellationRequested();
                    var srcY = y / scale;
                    var srcRow = srcBase + (srcY + roi.Y) * frame.Width * 4;
                    var dstRow = dstBase + y * dstStride;
                    for (var x = 0; x < width; x++)
                    {
                        var srcX = x / scale;
                        var sp = srcRow + (srcX + roi.X) * 4;
                        var dp = dstRow + x * 4;
                        if (contrast != null)
                        {
                            var value = contrast[srcY * roi.Width + srcX];
                            dp[0] = dp[1] = dp[2] = value;
                        }
                        else if (preprocessing == OcrPreprocessing.WhiteText)
                        {
                            var b = sp[0]; var g = sp[1]; var r = sp[2];
                            var minimum = Math.Min(r, Math.Min(g, b)); var maximum = Math.Max(r, Math.Max(g, b));
                            var value = (byte)(minimum >= 175 && maximum - minimum <= 60 ? 0 : 255);
                            dp[0] = dp[1] = dp[2] = value;
                        }
                        else if (preprocessing == OcrPreprocessing.RedText)
                        {
                            var b = sp[0]; var g = sp[1]; var r = sp[2];
                            var value = (byte)Math.Clamp(128 + (r - (g + b) / 2.0) * 2, 0, 255);
                            dp[0] = dp[1] = dp[2] = value;
                        }
                        else
                        {
                            dp[0] = sp[0]; dp[1] = sp[1]; dp[2] = sp[2];
                        }
                        dp[3] = 255;
                    }
                }
            }
        }
        var result = _engine.Detect(bitmap, Options, token);
        token.ThrowIfCancellationRequested();
        return result.TextBlocks.Where(block => block.BoxPoints.Length > 0).Select(block =>
        {
            var left = block.BoxPoints.Min(p => p.X);
            var top = block.BoxPoints.Min(p => p.Y);
            var right = block.BoxPoints.Max(p => p.X);
            var bottom = block.BoxPoints.Max(p => p.Y);
            return new TextRegion(block.Text, roi.X + left / (double)scale, roi.Y + top / (double)scale,
                (right - left) / (double)scale, (bottom - top) / (double)scale,
                block.CharScores is { Length: > 0 } scores ? scores.Average() : 0)
            {
                CharacterConfidences = block.CharScores is { } characters && characters.Length == block.Text.Length
                    ? Array.AsReadOnly(characters.ToArray()) : null
            };
        }).ToArray();
    }

    // Remove the local background luminance while retaining edges of faded, translucent glyphs.
    private static byte[] EnhanceLocalContrast(FrameSnapshot frame, PixelRegion roi, CancellationToken token)
    {
        const int radius = 2;
        var paddedWidth = roi.Width + 2 * radius;
        var paddedHeight = roi.Height + 2 * radius;
        var gray = new byte[paddedWidth * paddedHeight];
        var pixels = frame.Pixels.Span;
        for (var y = 0; y < paddedHeight; y++)
        {
            token.ThrowIfCancellationRequested();
            var rowOffset = Math.Clamp(roi.Y + y - radius, 0, frame.Height - 1) * frame.Stride;
            for (var x = 0; x < paddedWidth; x++)
            {
                var i = rowOffset + 4 * Math.Clamp(roi.X + x - radius, 0, frame.Width - 1);
                gray[y * paddedWidth + x] = (byte)((29 * pixels[i] + 150 * pixels[i + 1] + 77 * pixels[i + 2]) >> 8);
            }
        }
        var result = new byte[roi.Width * roi.Height];
        for (var y = 0; y < roi.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < roi.Width; x++)
            {
                var sum = 0;
                for (var dy = 0; dy < 5; dy++)
                for (var dx = 0; dx < 5; dx++) sum += gray[(y + dy) * paddedWidth + x + dx];
                var center = gray[(y + radius) * paddedWidth + x + radius];
                result[y * roi.Width + x] = (byte)Math.Clamp(128 + 2 * (center - sum / 25), 0, 255);
            }
        }
        return result;
    }

    private RapidOcr LoadEngine(CancellationToken token)
    {
        var manifest = JsonSerializer.Deserialize<ModelManifest>(File.ReadAllText(Path.Combine(_modelDirectory, "manifest.json")))
            ?? throw new InvalidOperationException("PP-OCR 模型清单为空。");
        if (manifest.SchemaVersion != 1 || manifest.Files.Length != 4)
            throw new InvalidOperationException("PP-OCR 模型清单版本或文件数量不受支持。");
        foreach (var file in manifest.Files)
        {
            token.ThrowIfCancellationRequested();
            if (Path.GetFileName(file.File) != file.File) throw new InvalidOperationException("PP-OCR 模型文件名无效。");
            using var stream = File.OpenRead(Path.Combine(_modelDirectory, file.File));
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"PP-OCR 模型校验失败：{file.File}，请恢复完整模型包。");
        }
        string Asset(string role) => Path.Combine(_modelDirectory, manifest.Files.Single(f => f.Role == role).File);
        using var options = new SessionOptions
        {
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            InterOpNumThreads = 1, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
        };
        var engine = new RapidOcr();
        try
        {
            engine.InitModels(Asset("Detection"), Asset("Classification"), Asset("Recognition"), Asset("Dictionary"), options);
            token.ThrowIfCancellationRequested();
            return engine;
        }
        catch { engine.Dispose(); throw; }
    }

    public void Dispose()
    {
        _gate.Wait();
        try { if (_disposed) return; _disposed = true; _engine?.Dispose(); _engine = null; }
        finally { _gate.Release(); }
    }

    private sealed record ModelManifest(int SchemaVersion, ModelFile[] Files);
    private sealed record ModelFile(string Role, string File, string Sha256);
}
