using System.IO;
using AzurAssistant.Contracts;
using OpenCvSharp;

namespace AzurAssistant.Vision;

/// <summary>Count distinct world markers in a normalized game frame; distances and names are outside the templates.</summary>
internal sealed class WorldMarkerReader : IDisposable
{
    private readonly (Mat Full, Mat Half)[] _egg;
    private readonly (Mat Full, Mat Half)[] _kibo;
    private readonly (Mat Full, Mat Half)[] _kiboCores;
    public WorldMarkerReader(bool eggs, bool kibo)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "assets", "route-actions");
        _egg = eggs ? [LoadPair("egg"), LoadPair("egg-alternate")] : [];
        _kibo = kibo ? [LoadPair("kibo"), LoadPair("kibo-alternate"), LoadPair("kibo-bright-alternate")] : [];
        _kiboCores = kibo ? new[] { .70, .85, 1.0, 1.15, 1.30 }.Select(CoreAtScale).ToArray() : [];
        (Mat Full, Mat Half) CoreAtScale(double scale)
        {
            using var resized = new Mat();
            Cv2.Resize(_kibo[^1].Full, resized, default, scale, scale, InterpolationFlags.Linear);
            int dx = (int)Math.Round(resized.Width * .17), dy = (int)Math.Round(resized.Height * .18);
            using var core = new Mat(resized, new Rect(dx, dy, resized.Width - 2 * dx, resized.Height - 2 * dy));
            return MakePair(core.Clone());
        }
        (Mat Full, Mat Half) LoadPair(string name)
        {
            var result = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(directory, $"marker-{name}.png")), ImreadModes.Color);
            if (result.Empty()) { result.Dispose(); throw new InvalidDataException("特殊标记素材无法读取。"); }
            return MakePair(result);
        }
        static (Mat Full, Mat Half) MakePair(Mat full)
        {
            var half = new Mat();
            Cv2.Resize(full, half, new Size(full.Width / 2, full.Height / 2), interpolation: InterpolationFlags.Area);
            return (full, half);
        }
    }
    public unsafe (int Eggs, int Kibo) Count(FrameSnapshot frame)
    {
        var (eggs, kibos) = Locate(frame);
        return (eggs.Count, kibos.Count);
    }

    public IReadOnlyList<ClientPoint> LocateEggs(FrameSnapshot frame) => Locate(frame).Eggs;

    public unsafe (IReadOnlyList<ClientPoint> Eggs, IReadOnlyList<ClientPoint> Kibo) Locate(FrameSnapshot frame)
    {
        fixed (byte* pixels = frame.Pixels.Span)
        {
            using var raw = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, (nint)pixels);
            using var small = new Mat();
            using var bgr = new Mat();
            Cv2.CvtColor(raw, bgr, ColorConversionCodes.BGRA2BGR);
            Mat full;
            Mat? resizedFull = null;
            if (frame.Width == 1920 && frame.Height == 1080)
            {
                full = bgr;
            }
            else
            {
                resizedFull = new Mat();
                Cv2.Resize(bgr, resizedFull, new Size(1920, 1080), interpolation: InterpolationFlags.Linear);
                full = resizedFull;
            }
            try
            {
                Cv2.Resize(full, small, new Size(full.Width / 2, full.Height / 2), interpolation: InterpolationFlags.Area);
                var eggCenters = new List<Point>();
                var kiboCenters = new List<Point>();
                CountOne(_egg, eggCenters);
                CountOne(_kibo, kiboCenters);
                CountOne(_kiboCores, kiboCenters, core: true);
                return (
                    eggCenters.Select(p => new ClientPoint(p.X, p.Y)).ToArray(),
                    kiboCenters.Select(p => new ClientPoint(p.X, p.Y)).ToArray());

                void CountOne((Mat Full, Mat Half)[] samples, List<Point> centers, bool core = false)
                {
                    foreach (var (scaled, reduced) in samples)
                    {
                        using var scores = new Mat();
                        Cv2.MatchTemplate(small, reduced, scores, TemplateMatchModes.CCoeffNormed);
                        for (var i = 0; i < (core ? 12 : 24); i++)
                        {
                            Cv2.MinMaxLoc(scores, out _, out var score, out _, out var at);
                            if (score < (core ? .67 : .63)) break;
                            var search = new Rect(at.X * 2 - 5, at.Y * 2 - 5, scaled.Width + 10, scaled.Height + 10)
                                .Intersect(new Rect(0, 0, full.Width, full.Height));
                            if (search.Width >= scaled.Width && search.Height >= scaled.Height)
                            {
                                using var region = new Mat(full, search);
                                using var confirm = new Mat();
                                Cv2.MatchTemplate(region, scaled, confirm, TemplateMatchModes.CCoeffNormed);
                                Cv2.MinMaxLoc(confirm, out _, out var verified, out _, out var offset);
                                var center = new Point(search.X + offset.X + scaled.Width / 2, search.Y + offset.Y + scaled.Height / 2);
                                if (verified >= (core ? .77 : .83) && centers.All(p => p.DistanceTo(center) > 15))
                                {
                                    using var patch = new Mat(region, new Rect(offset, scaled.Size()));
                                    // The core excludes the animated outline; absolute color rejects similar monochrome shapes.
                                    if (!core || Cv2.Norm(patch, scaled, NormTypes.L2) <= 34 * Math.Sqrt(scaled.Total() * 3))
                                        centers.Add(center);
                                }
                            }
                            Cv2.Rectangle(scores, new Rect(at.X - reduced.Width, at.Y - reduced.Height,
                                2 * reduced.Width + 1, 2 * reduced.Height + 1), Scalar.All(-1), -1);
                        }
                    }
                }
            }
            finally { resizedFull?.Dispose(); }
        }
    }
    public void Dispose()
    {
        foreach (var (full, half) in _egg.Concat(_kibo).Concat(_kiboCores))
        {
            full.Dispose();
            half.Dispose();
        }
    }
}
