using System.Buffers;
using System.IO;
using System.Windows;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FreedomToVideo.AI;

internal readonly record struct RoadSceneGeometry(
    Rect? Crosswalk,
    Rect? StopLine,
    bool? YellowLaneDashed,
    (Point Start, Point End)? YellowCenterLine = null,
    (Point Start, Point End)? SolidWhiteLane = null);

/// <summary>Optional AI Hub 196/197 road marking model. Coordinates are normalized to the source frame.</summary>
internal sealed class RoadSceneDetector(string modelPath) : IDisposable
{
    private const int Width = 512;
    private const int Height = 288;
    private const int Plane = Width * Height;
    private const int LaneChannels = 8;
    // Run the tiny 245 KB segmentation CNN on CPU so all road detectors + OCR stay below the DirectML session contention threshold.
    private readonly ManagedOnnxSession _session = new(() => modelPath, "images", allowHardwareAcceleration: false);

    public RoadSceneGeometry Detect(byte[] bgra, int width, int height, (Point Start, Point End)? yellowLine = null)
    {
        if (_session.InputShape is not [1, 3, Height, Width]) return default;
        float[] buffer = ArrayPool<float>.Shared.Rent(3 * Plane);
        try
        {
            for (int y = 0; y < Height; y++)
            {
                double sy = Math.Clamp((y + 0.5) * height / Height - 0.5, 0, height - 1);
                int top = (int)sy, bottom = Math.Min(top + 1, height - 1);
                float wy = (float)(sy - top);
                for (int x = 0; x < Width; x++)
                {
                    double sx = Math.Clamp((x + 0.5) * width / Width - 0.5, 0, width - 1);
                    int left = (int)sx, right = Math.Min(left + 1, width - 1);
                    float wx = (float)(sx - left);
                    int pixel = y * Width + x;
                    for (int channel = 0; channel < 3; channel++)
                    {
                        float tl = bgra[(top * width + left) * 4 + channel];
                        float tr = bgra[(top * width + right) * 4 + channel];
                        float bl = bgra[(bottom * width + left) * 4 + channel];
                        float br = bgra[(bottom * width + right) * 4 + channel];
                        buffer[channel * Plane + pixel] =
                            ((tl + (tr - tl) * wx) * (1 - wy) + (bl + (br - bl) * wx) * wy) / 255f;
                    }
                }
            }
            var input = new DenseTensor<float>(buffer.AsMemory(0, 3 * Plane), [1, 3, Height, Width]);
            return _session.Run(
                name => NamedOnnxValue.CreateFromTensor(name, input),
                results => Decode(results.Single(output => output.Name == "logits").AsTensor<float>(), yellowLine));
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    internal static RoadSceneGeometry Decode(Tensor<float> logits, (Point Start, Point End)? yellowLine = null)
    {
        if (logits.Dimensions is not [1, LaneChannels, Height, Width])
            throw new InvalidDataException("Unexpected road-marking model output dimensions.");
        return new RoadSceneGeometry(
            FindMarking(logits, channel: 2, minPixels: 240, minWidth: 45, minHeight: 6),
            FindMarking(logits, channel: 1, minPixels: 45, minWidth: 42, minHeight: 1),
            yellowLine is { } segment ? ReadYellowLaneStyle(logits, segment.Start, segment.End) : null,
            FitDominantLaneLine(logits, colorChannel: 4, requireSolidOnly: false),
            FitDominantLaneLine(logits, colorChannel: 3, requireSolidOnly: true));
    }

    private static (Point Start, Point End)? FitDominantLaneLine(Tensor<float> logits, int colorChannel, bool requireSolidOnly)
    {
        int startY = Height * 2 / 5;
        int endY = (int)(Height * 0.94);
        var pts = new List<(int X, int Y)>();
        for (int y = startY; y < endY; y++)
        {
            int rowOffset = y * Width;
            for (int x = 0; x < Width; x++)
            {
                int idx = rowOffset + x;
                if (logits.GetValue(idx) < 0 || logits.GetValue(colorChannel * Plane + idx) < 0) continue;
                if (requireSolidOnly && (logits.GetValue(6 * Plane + idx) < 0 || logits.GetValue(7 * Plane + idx) >= 0))
                    continue;
                pts.Add((x, y));
            }
        }
        if (pts.Count < 35) return null;

        const int slopeBins = 121; // -3.0 .. 3.0 dx/dy in model pixels
        const double slopeMin = -3.0, slopeStep = 0.05;
        const int xBin = 4;
        int xOffset = Width;
        int xBins = (Width * 3) / xBin;
        var acc = new int[slopeBins * xBins];
        double yRef = Height * 0.92;
        foreach (var (px, py) in pts)
        {
            for (int s = 0; s < slopeBins; s++)
            {
                double k = slopeMin + s * slopeStep;
                double x0 = px - k * (py - yRef);
                int xb = (int)((x0 + xOffset) / xBin);
                if (xb >= 0 && xb < xBins) acc[s * xBins + xb]++;
            }
        }

        int best = 0, bestIdx = -1;
        for (int i = 0; i < acc.Length; i++)
        {
            if (acc[i] > best) { best = acc[i]; bestIdx = i; }
        }
        if (bestIdx < 0 || best < 25) return null;

        double kBest = slopeMin + (bestIdx / xBins) * slopeStep;
        double x0Best = (bestIdx % xBins) * xBin + xBin / 2.0 - xOffset;
        int minY = int.MaxValue, maxY = -1;
        var rows = new HashSet<int>();
        foreach (var (px, py) in pts)
        {
            double lx = x0Best + kBest * (py - yRef);
            if (Math.Abs(px - lx) <= 4.5 + Math.Abs(kBest) * 1.2)
            {
                rows.Add(py);
                if (py < minY) minY = py;
                if (py > maxY) maxY = py;
            }
        }
        if (rows.Count < 12 || maxY - minY < Height * 0.12) return null;

        double bottomX = x0Best / Width;
        double slopeNorm = kBest * Height / Width;
        double xAtHorizon = bottomX + slopeNorm * (0.47 - 0.92);
        if (xAtHorizon < 0.18 || xAtHorizon > 0.82) return null;

        double topY = minY / (double)Height;
        double botY = maxY / (double)Height;
        double xTop = Math.Clamp(bottomX + slopeNorm * (topY - 0.92), 0, 1);
        double xBot = Math.Clamp(bottomX + slopeNorm * (botY - 0.92), 0, 1);
        return (new Point(xTop, topY), new Point(xBot, botY));
    }

    private static bool? ReadYellowLaneStyle(Tensor<float> logits, Point start, Point end)
    {
        if (end.Y - start.Y < 0.10) return null;
        int firstRow = Math.Clamp((int)(start.Y * Height), 0, Height - 1);
        int lastRow = Math.Clamp((int)(end.Y * Height), 0, Height - 1);
        int solid = 0, dotted = 0;
        for (int y = firstRow; y <= lastRow; y++)
        {
            double fraction = (y / (double)Height - start.Y) / (end.Y - start.Y);
            int center = (int)Math.Round((start.X + fraction * (end.X - start.X)) * Width);
            for (int x = Math.Max(0, center - 5); x <= Math.Min(Width - 1, center + 5); x++)
            {
                int index = y * Width + x;
                if (logits.GetValue(index) < 0 || logits.GetValue(4 * Plane + index) < 0) continue;
                bool isSolid = logits.GetValue(6 * Plane + index) >= 0;
                bool isDotted = logits.GetValue(7 * Plane + index) >= 0;
                if (isSolid == isDotted) continue;
                if (isSolid) solid++;
                else dotted++;
                break;
            }
        }
        int votes = solid + dotted;
        if (votes < 12 || Math.Max(solid, dotted) < votes * 0.75) return null;
        return dotted > solid;
    }

    private static Rect? FindMarking(Tensor<float> logits, int channel, int minPixels, int minWidth, int minHeight)
    {
        // Separate disconnected markings, and prefer the closest one spanning the camera's lane.
        int startY = Height * 2 / 5;
        var seen = ArrayPool<byte>.Shared.Rent(Plane);
        var queue = ArrayPool<int>.Shared.Rent(Plane);
        try
        {
            Array.Clear(seen, 0, Plane);
            Rect? best = null;
            int bestBottom = 0;
            for (int y = startY; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    int count = 0;
                    Add(x, y);
                    if (count == 0) continue;
                    int left = x, right = x, top = y, bottom = y;
                    for (int i = 0; i < count; i++)
                    {
                        int px = queue[i] % Width, py = queue[i] / Width;
                        left = Math.Min(left, px);
                        right = Math.Max(right, px);
                        top = Math.Min(top, py);
                        bottom = Math.Max(bottom, py);
                        Add(px - 1, py);
                        Add(px + 1, py);
                        Add(px, py - 1);
                        Add(px, py + 1);
                    }
                    int w = right - left + 1, h = bottom - top + 1;
                    if (count < minPixels || w < minWidth || h < minHeight ||
                        left > Width / 2 || right < Width / 2 || bottom <= bestBottom ||
                        (channel == 1 && h > w / 2))
                        continue;
                    best = new Rect(left / (double)Width, top / (double)Height, w / (double)Width, h / (double)Height);
                    bestBottom = bottom;

                    void Add(int px, int py)
                    {
                        if (px < 0 || px >= Width || py < startY || py >= Height) return;
                        int index = py * Width + px;
                        if (seen[index] != 0) return;
                        seen[index] = 1;
                        // Logit 0 is the validation script's probability threshold of 0.5.
                        if (logits.GetValue(channel * Plane + index) >= 0) queue[count++] = index;
                    }
                }
            }
            return best;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(queue);
            ArrayPool<byte>.Shared.Return(seen);
        }
    }

    public void Dispose() => _session.Dispose();
}
