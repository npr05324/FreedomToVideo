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
    // Model input size, read from the loaded model (512x288 historically, 640x352 for the larger student).
    // One scene model is loaded per process, so the decoder shares these; thresholds below were tuned at 512x288
    // and scale with the size (identical values at 512x288).
    private static int Width = 512;
    private static int Height = 288;
    private static int Plane => Width * Height;
    private static int Sx(int v) => v * Width / 512;
    private static int Sy(int v) => v * Height / 288;
    private static int Sa(int v) => (int)((long)v * Width * Height / (512 * 288));
    private const int LaneChannels = 8;
    // Keep the segmentation model on CPU to limit contention with DirectML detectors and OCR.
    private readonly ManagedOnnxSession _session = new(
        () => modelPath,
        "images",
        allowHardwareAcceleration: false,
        cpuThreadOverride: () => AiAcceleratorService.Instance.Mode == AiAccelerationMode.CpuOnly ||
                                   AiAcceleratorService.Instance.IsDirectMlRuntimeFailed
            ? AiAcceleratorService.AuxiliaryCpuThreads
            : AiAcceleratorService.PrimaryCpuThreads);

    private bool TryUseInputShape()
    {
        if (_session.InputShape is not [1, 3, var h, var w] || h < 64 || w < 64 || h > 1088 || w > 1920) return false;
        Height = h;
        Width = w;
        return true;
    }

    public RoadSceneGeometry Detect(byte[] bgra, int width, int height, (Point Start, Point End)? yellowLine = null)
    {
        if (width < 1 || height < 1 || !TryUseInputShape()) return default;
        float[] buffer = ArrayPool<float>.Shared.Rent(3 * Plane);
        try
        {
            PrepareInput(bgra, width, height, buffer);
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

    internal sealed class RoadSceneLogits(float[] buffer) : IDisposable
    {
        private float[]? _buffer = buffer;

        public RoadSceneGeometry Decode((Point Start, Point End)? yellowLine = null)
        {
            float[]? buf = _buffer;
            return buf is null ? default : DecodeSpan(buf.AsSpan(0, LaneChannels * Plane), yellowLine);
        }

        public void Dispose()
        {
            float[]? buf = Interlocked.Exchange(ref _buffer, null);
            if (buf is not null) ArrayPool<float>.Shared.Return(buf);
        }
    }

    internal RoadSceneLogits? InferLogits(byte[] bgra, int width, int height)
    {
        if (width < 1 || height < 1 || !TryUseInputShape()) return null;
        float[] buffer = ArrayPool<float>.Shared.Rent(3 * Plane);
        try
        {
            PrepareInput(bgra, width, height, buffer);
            var input = new DenseTensor<float>(buffer.AsMemory(0, 3 * Plane), [1, 3, Height, Width]);
            float[] outBuffer = ArrayPool<float>.Shared.Rent(LaneChannels * Plane);
            try
            {
                _session.Run(
                    name => NamedOnnxValue.CreateFromTensor(name, input),
                    results =>
                    {
                        Tensor<float> tensor = results.Single(output => output.Name == "logits").AsTensor<float>();
                        if (tensor.Dimensions is not [1, LaneChannels, var oh, var ow] || oh != Height || ow != Width)
                            throw new InvalidDataException("Unexpected road-marking model output dimensions.");
                        CopyTensorTo(tensor, outBuffer.AsSpan(0, LaneChannels * Plane));
                        return 0;
                    });
                return new RoadSceneLogits(outBuffer);
            }
            catch
            {
                ArrayPool<float>.Shared.Return(outBuffer);
                throw;
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    private static unsafe void PrepareInput(byte[] bgra, int width, int height, float[] buffer)
    {
        int stride = width * 4;
        if (bgra.Length < stride * height || buffer.Length < 3 * Plane)
            throw new ArgumentException("Frame buffer is smaller than expected.");

        Span<int> leftOffsets = stackalloc int[Width];
        Span<int> rightOffsets = stackalloc int[Width];
        Span<float> wxArr = stackalloc float[Width];
        for (int x = 0; x < Width; x++)
        {
            float sx = Math.Clamp((x + 0.5f) * width / Width - 0.5f, 0f, width - 1);
            int left = (int)sx;
            leftOffsets[x] = left * 4;
            rightOffsets[x] = Math.Min(left + 1, width - 1) * 4;
            wxArr[x] = sx - left;
        }

        const float inv255 = 1f / 255f;
        fixed (byte* pSrc = bgra)
        fixed (float* pDst = buffer)
        fixed (int* pLeft = leftOffsets, pRight = rightOffsets)
        fixed (float* pWx = wxArr)
        {
            float* ch0 = pDst;
            float* ch1 = pDst + Plane;
            float* ch2 = pDst + Plane * 2;
            for (int y = 0; y < Height; y++)
            {
                float sy = Math.Clamp((y + 0.5f) * height / Height - 0.5f, 0f, height - 1);
                int top = (int)sy;
                byte* topRow = pSrc + top * stride;
                byte* botRow = pSrc + Math.Min(top + 1, height - 1) * stride;
                float wy = sy - top;
                int dRow = y * Width;
                for (int x = 0; x < Width; x++)
                {
                    int lo = pLeft[x], ro = pRight[x];
                    float wx = pWx[x];
                    byte* tl = topRow + lo, tr = topRow + ro;
                    byte* bl = botRow + lo, br = botRow + ro;
                    int pixel = dRow + x;
                    ch0[pixel] = Lerp2(tl[0], tr[0], bl[0], br[0], wx, wy) * inv255;
                    ch1[pixel] = Lerp2(tl[1], tr[1], bl[1], br[1], wx, wy) * inv255;
                    ch2[pixel] = Lerp2(tl[2], tr[2], bl[2], br[2], wx, wy) * inv255;
                }
            }
        }
    }

    private static float Lerp2(byte tl, byte tr, byte bl, byte br, float wx, float wy)
    {
        float top = tl + (tr - tl) * wx;
        float bottom = bl + (br - bl) * wx;
        return top + (bottom - top) * wy;
    }

    private static void CopyTensorTo(Tensor<float> tensor, Span<float> dst)
    {
        if (tensor is DenseTensor<float> dense)
        {
            dense.Buffer.Span[..(LaneChannels * Plane)].CopyTo(dst);
            return;
        }
        int len = LaneChannels * Plane;
        for (int i = 0; i < len; i++) dst[i] = tensor.GetValue(i);
    }

    internal static RoadSceneGeometry Decode(Tensor<float> logits, (Point Start, Point End)? yellowLine = null)
    {
        if (logits.Dimensions is not [1, LaneChannels, var oh, var ow] || oh < 64 || ow < 64 || oh > 1088 || ow > 1920)
            throw new InvalidDataException("Unexpected road-marking model output dimensions.");
        Height = oh;
        Width = ow;
        if (logits is DenseTensor<float> dense)
            return DecodeSpan(dense.Buffer.Span[..(LaneChannels * Plane)], yellowLine);

        float[] rented = ArrayPool<float>.Shared.Rent(LaneChannels * Plane);
        try
        {
            CopyTensorTo(logits, rented.AsSpan(0, LaneChannels * Plane));
            return DecodeSpan(rented.AsSpan(0, LaneChannels * Plane), yellowLine);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rented);
        }
    }

    private static RoadSceneGeometry DecodeSpan(ReadOnlySpan<float> logits, (Point Start, Point End)? yellowLine) =>
        new(
            FindMarking(logits, channel: 2, minPixels: Sa(240), minWidth: Sx(45), minHeight: Sy(6)),
            FindMarking(logits, channel: 1, minPixels: Sa(45), minWidth: Sx(42), minHeight: Sy(1)),
            yellowLine is { } segment ? ReadYellowLaneStyle(logits, segment.Start, segment.End) : null,
            FitDominantLaneLine(logits, colorChannel: 4, requireSolidOnly: false),
            FitDominantLaneLine(logits, colorChannel: 3, requireSolidOnly: true));

    private static (Point Start, Point End)? FitDominantLaneLine(ReadOnlySpan<float> logits, int colorChannel, bool requireSolidOnly)
    {
        int startY = Height * 2 / 5;
        int endY = (int)(Height * 0.94);
        ReadOnlySpan<float> lane = logits[..Plane];
        ReadOnlySpan<float> color = logits.Slice(colorChannel * Plane, Plane);
        ReadOnlySpan<float> yellow = logits.Slice(4 * Plane, Plane);
        ReadOnlySpan<float> blue = logits.Slice(5 * Plane, Plane);
        ReadOnlySpan<float> solid = logits.Slice(6 * Plane, Plane);
        ReadOnlySpan<float> dotted = logits.Slice(7 * Plane, Plane);

        var pts = new List<(int X, int Y)>();
        for (int y = startY; y < endY; y++)
        {
            int rowOffset = y * Width;
            for (int x = 0; x < Width; x++)
            {
                int idx = rowOffset + x;
                float lc = color[idx];
                if (lane[idx] < 0 || lc < 0) continue;
                if (requireSolidOnly)
                {
                    // Require white dominance over yellow/blue and unambiguous solid marking votes.
                    if (lc <= yellow[idx] || lc <= blue[idx] || solid[idx] < 0 || dotted[idx] >= 0)
                        continue;
                }
                pts.Add((x, y));
            }
        }
        if (pts.Count < Sa(35)) return null;

        const int slopeBins = 121; // -3.0 .. 3.0 dx/dy in model pixels
        const double slopeMin = -3.0, slopeStep = 0.05;
        int xBin = Math.Max(1, Sx(4));
        int xOffset = Width;
        int xBins = (Width * 3) / xBin;
        double yRef = Height * 0.92;
        int best = 0, bestIdx = -1;
        Span<int> votes = stackalloc int[xBins];
        Span<double> rowOffsets = stackalloc double[endY - startY];
        for (int s = 0; s < slopeBins; s++)
        {
            votes.Clear();
            double k = slopeMin + s * slopeStep;
            for (int y = startY; y < endY; y++)
                rowOffsets[y - startY] = k * (y - yRef);

            foreach (var (px, py) in pts)
            {
                double x0 = px - rowOffsets[py - startY];
                int xb = (int)((x0 + xOffset) / xBin);
                if ((uint)xb < (uint)xBins) votes[xb]++;
            }

            for (int xb = 0; xb < xBins; xb++)
            {
                if (votes[xb] <= best) continue;
                best = votes[xb];
                bestIdx = s * xBins + xb;
            }
        }
        if (bestIdx < 0 || best < Sa(25)) return null;

        double kBest = slopeMin + (bestIdx / xBins) * slopeStep;
        double x0Best = (bestIdx % xBins) * xBin + xBin / 2.0 - xOffset;
        int minY = int.MaxValue, maxY = -1;
        int rowCount = 0;
        double tol = (4.5 + Math.Abs(kBest) * 1.2) * (Width / 512.0);
        foreach (var (px, py) in pts)
        {
            double lx = x0Best + kBest * (py - yRef);
            if (Math.Abs(px - lx) <= tol)
            {
                if (py != maxY) rowCount++;
                if (py < minY) minY = py;
                if (py > maxY) maxY = py;
            }
        }
        if (rowCount < Sy(12) || maxY - minY < Height * 0.12) return null;
        if (requireSolidOnly && rowCount / (double)(maxY - minY + 1) < 0.60) return null;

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

    private static bool? ReadYellowLaneStyle(ReadOnlySpan<float> logits, Point start, Point end)
    {
        if (end.Y - start.Y < 0.10) return null;
        ReadOnlySpan<float> lane = logits[..Plane];
        ReadOnlySpan<float> yellow = logits.Slice(4 * Plane, Plane);
        ReadOnlySpan<float> solid = logits.Slice(6 * Plane, Plane);
        ReadOnlySpan<float> dotted = logits.Slice(7 * Plane, Plane);
        int firstRow = Math.Clamp((int)(start.Y * Height), 0, Height - 1);
        int lastRow = Math.Clamp((int)(end.Y * Height), 0, Height - 1);
        int solidVotes = 0, dottedVotes = 0;
        for (int y = firstRow; y <= lastRow; y++)
        {
            double fraction = (y / (double)Height - start.Y) / (end.Y - start.Y);
            int center = (int)Math.Round((start.X + fraction * (end.X - start.X)) * Width);
            int rowBase = y * Width;
            int xEnd = Math.Min(Width - 1, center + Sx(5));
            for (int x = Math.Max(0, center - Sx(5)); x <= xEnd; x++)
            {
                int index = rowBase + x;
                if (lane[index] < 0 || yellow[index] < 0) continue;
                bool isSolid = solid[index] >= 0;
                bool isDotted = dotted[index] >= 0;
                if (isSolid == isDotted) continue;
                if (isSolid) solidVotes++;
                else dottedVotes++;
                break;
            }
        }
        int votes = solidVotes + dottedVotes;
        if (votes < Sy(12) || Math.Max(solidVotes, dottedVotes) < votes * 0.75) return null;
        return dottedVotes > solidVotes;
    }

    private static Rect? FindMarking(ReadOnlySpan<float> logits, int channel, int minPixels, int minWidth, int minHeight)
    {
        // Separate disconnected markings, and prefer the closest one spanning the camera's lane.
        int startY = Height * 2 / 5;
        ReadOnlySpan<float> chSpan = logits.Slice(channel * Plane, Plane);
        var seen = ArrayPool<byte>.Shared.Rent(Plane);
        var queue = ArrayPool<int>.Shared.Rent(Plane);
        try
        {
            int startIdx = startY * Width;
            Array.Clear(seen, startIdx, Plane - startIdx);
            Rect? best = null;
            int bestBottom = 0;
            for (int y = startY; y < Height; y++)
            {
                int rowOffset = y * Width;
                for (int x = 0; x < Width; x++)
                {
                    int startCell = rowOffset + x;
                    // Logit 0 is the validation script's probability threshold of 0.5.
                    if (chSpan[startCell] < 0 || seen[startCell] != 0) continue;
                    seen[startCell] = 1;
                    int count = 0;
                    queue[count++] = startCell;
                    int left = x, right = x, top = y, bottom = y;
                    for (int i = 0; i < count; i++)
                    {
                        int cur = queue[i];
                        int px = cur % Width, py = cur / Width;
                        left = Math.Min(left, px);
                        right = Math.Max(right, px);
                        top = Math.Min(top, py);
                        bottom = Math.Max(bottom, py);
                        if (px > 0) TryEnqueue(chSpan, seen, queue, ref count, px - 1, py);
                        if (px + 1 < Width) TryEnqueue(chSpan, seen, queue, ref count, px + 1, py);
                        if (py > startY) TryEnqueue(chSpan, seen, queue, ref count, px, py - 1);
                        if (py + 1 < Height) TryEnqueue(chSpan, seen, queue, ref count, px, py + 1);
                    }
                    int w = right - left + 1, h = bottom - top + 1;
                    if (count < minPixels || w < minWidth || h < minHeight ||
                        left > Width / 2 || right < Width / 2 || bottom <= bestBottom ||
                        (channel == 1 && h > w / 2))
                        continue;
                    best = new Rect(left / (double)Width, top / (double)Height, w / (double)Width, h / (double)Height);
                    bestBottom = bottom;

                    static void TryEnqueue(ReadOnlySpan<float> chSpan, byte[] seen, int[] queue, ref int count, int px, int py)
                    {
                        int index = py * Width + px;
                        if (seen[index] != 0) return;
                        seen[index] = 1;
                        if (chSpan[index] >= 0) queue[count++] = index;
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
