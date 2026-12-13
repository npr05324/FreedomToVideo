using System.Buffers;
using System.Windows;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FreedomToVideo.AI;

internal readonly record struct YoloxDetection(int ClassId, float Confidence, Int32Rect PixelBox);

/// <summary>
/// Shared preprocessing and raw grid decoding for YOLOX-Tiny ONNX detectors trained with top-left
/// 114 letterbox BGR [0..255] inputs and un-decoded stride 8/16/32 outputs.
/// </summary>
internal static class YoloxTinyOnnxHelper
{
    private static readonly int[] Strides = { 8, 16, 32 };

    public static IReadOnlyList<YoloxDetection> Run(
        ManagedOnnxSession session,
        FrameInput frame,
        float minConfidence,
        int maxClasses,
        bool classAgnosticNms = false,
        float iouThreshold = 0.45f)
    {
        if (frame.Width < 16 || frame.Height < 16 || !session.EnsureReady())
            return Array.Empty<YoloxDetection>();

        int[]? shape = session.InputShape;
        int size = shape is { Length: 4 } && shape[2] > 0 ? shape[2] : 640;
        var (pixels, scale) = frame.GetLetterbox(size);
        var tensor = new DenseTensor<float>(pixels, [1, 3, size, size]);
        return session.Run(
            name => NamedOnnxValue.CreateFromTensor(name, tensor),
            results => DecodeRaw(results.First().AsTensor<float>(), size, scale, frame.Width, frame.Height,
                minConfidence, maxClasses, classAgnosticNms, iouThreshold));
    }

    // The scan loop owns one input per frame and disposes it after all inference tasks finish.
    // Sessions of the same input size read the same pixels through separate tensor wrappers.
    internal sealed class FrameInput(byte[] bgra, int width, int height) : IDisposable
    {
        private readonly Dictionary<int, (float[] Buffer, float Scale)> _letterboxes = new();

        public int Width => width;
        public int Height => height;

        public (Memory<float> Pixels, float Scale) GetLetterbox(int size)
        {
            lock (_letterboxes)
            {
                if (!_letterboxes.TryGetValue(size, out var input))
                {
                    input = PrepareLetterbox(bgra, width, height, size);
                    _letterboxes.Add(size, input);
                }
                return (input.Buffer.AsMemory(0, 3 * size * size), input.Scale);
            }
        }

        public void Dispose()
        {
            foreach (var input in _letterboxes.Values)
                ArrayPool<float>.Shared.Return(input.Buffer);
            _letterboxes.Clear();
        }
    }

    internal static (float[] Buffer, float Scale) PrepareLetterbox(byte[] bgra, int width, int height, int size)
    {
        float scale = Math.Min((float)size / width, (float)size / height);
        int scaledW = Math.Clamp((int)(width * scale), 1, size);
        int scaledH = Math.Clamp((int)(height * scale), 1, size);
        int plane = size * size;
        float[] tensorData = ArrayPool<float>.Shared.Rent(3 * plane);
        try
        {
            FillLetterbox(bgra, width, height, size, scaledW, scaledH, tensorData);
            return (tensorData, scale);
        }
        catch
        {
            ArrayPool<float>.Shared.Return(tensorData);
            throw;
        }
    }

    private static unsafe void FillLetterbox(byte[] bgra, int width, int height, int size, int scaledW, int scaledH, float[] tensorData)
    {
        int stride = width * 4;
        int plane = size * size;
        if (bgra.Length < stride * height || tensorData.Length < 3 * plane)
            throw new ArgumentException("Frame buffer is smaller than expected.");

        Span<int> leftOffsets = scaledW <= 1024 ? stackalloc int[scaledW] : new int[scaledW];
        Span<int> rightOffsets = scaledW <= 1024 ? stackalloc int[scaledW] : new int[scaledW];
        Span<float> wxArr = scaledW <= 1024 ? stackalloc float[scaledW] : new float[scaledW];
        for (int x = 0; x < scaledW; x++)
        {
            float sx = Math.Clamp((x + 0.5f) * width / scaledW - 0.5f, 0, width - 1);
            int left = (int)sx;
            leftOffsets[x] = left * 4;
            rightOffsets[x] = Math.Min(left + 1, width - 1) * 4;
            wxArr[x] = sx - left;
        }
        int rightPad = size - scaledW;

        fixed (byte* pSrc = bgra)
        fixed (float* pDst = tensorData)
        fixed (int* pLeft = leftOffsets, pRight = rightOffsets)
        fixed (float* pWx = wxArr)
        {
            float* ch0 = pDst;
            float* ch1 = pDst + plane;
            float* ch2 = pDst + plane * 2;
            for (int y = 0; y < scaledH; y++)
            {
                float sy = Math.Clamp((y + 0.5f) * height / scaledH - 0.5f, 0, height - 1);
                int top = (int)sy;
                byte* topRow = pSrc + top * stride;
                byte* botRow = pSrc + Math.Min(top + 1, height - 1) * stride;
                float wy = sy - top;
                int dRow = y * size;
                for (int x = 0; x < scaledW; x++)
                {
                    int lo = pLeft[x], ro = pRight[x];
                    float wx = pWx[x];
                    byte* tl = topRow + lo, tr = topRow + ro;
                    byte* bl = botRow + lo, br = botRow + ro;
                    int d = dRow + x;
                    ch0[d] = Lerp2(tl[0], tr[0], bl[0], br[0], wx, wy);
                    ch1[d] = Lerp2(tl[1], tr[1], bl[1], br[1], wx, wy);
                    ch2[d] = Lerp2(tl[2], tr[2], bl[2], br[2], wx, wy);
                }
                if (rightPad > 0)
                {
                    int padStart = dRow + scaledW;
                    new Span<float>(ch0 + padStart, rightPad).Fill(114f);
                    new Span<float>(ch1 + padStart, rightPad).Fill(114f);
                    new Span<float>(ch2 + padStart, rightPad).Fill(114f);
                }
            }
            if (scaledH < size)
            {
                int tailStart = scaledH * size;
                int tailCount = plane - tailStart;
                new Span<float>(ch0 + tailStart, tailCount).Fill(114f);
                new Span<float>(ch1 + tailStart, tailCount).Fill(114f);
                new Span<float>(ch2 + tailStart, tailCount).Fill(114f);
            }
        }
    }

    internal static IReadOnlyList<YoloxDetection> DecodeRaw(
        Tensor<float> outT,
        int inputSize,
        float scale,
        int width,
        int height,
        float minConfidence,
        int maxClasses,
        bool classAgnosticNms = false,
        float iouThreshold = 0.45f)
    {
        if (outT.Dimensions.Length != 3 || outT.Dimensions[0] != 1 || outT.Dimensions[2] < 6)
            return Array.Empty<YoloxDetection>();

        int rows = outT.Dimensions[1];
        int cols = outT.Dimensions[2];
        int rowStride = outT.Strides[1];
        int columnStride = outT.Strides[2];
        int classCount = Math.Min(cols - 5, maxClasses);
        if (classCount <= 0) return Array.Empty<YoloxDetection>();

        var candidates = new List<YoloxDetection>();
        ReadOnlySpan<float> denseSpan = outT is DenseTensor<float> dense && columnStride == 1 ? dense.Buffer.Span : default;
        bool useSpan = !denseSpan.IsEmpty;
        float invScale = 1f / scale;
        int row = 0;
        foreach (int gs in Strides)
        {
            int g = inputSize / gs;
            float strideScale = gs * invScale;
            for (int gy = 0; gy < g && row < rows; gy++)
            {
                for (int gx = 0; gx < g && row < rows; gx++, row++)
                {
                    int offset = row * rowStride;
                    float obj = useSpan ? denseSpan[offset + 4] : outT.GetValue(offset + 4 * columnStride);
                    if (obj < minConfidence) continue;
                    int best = -1;
                    float bestP = 0;
                    if (useSpan)
                    {
                        int cBase = offset + 5;
                        for (int c = 0; c < classCount; c++)
                        {
                            float p = denseSpan[cBase + c];
                            if (p > bestP) { bestP = p; best = c; }
                        }
                    }
                    else
                    {
                        for (int c = 0; c < classCount; c++)
                        {
                            float p = outT.GetValue(offset + (5 + c) * columnStride);
                            if (p > bestP) { bestP = p; best = c; }
                        }
                    }
                    if (best < 0) continue;
                    float conf = obj * bestP;
                    if (conf < minConfidence) continue;

                    float rawCx = useSpan ? denseSpan[offset] : outT.GetValue(offset);
                    float rawCy = useSpan ? denseSpan[offset + 1] : outT.GetValue(offset + columnStride);
                    float rawW = useSpan ? denseSpan[offset + 2] : outT.GetValue(offset + 2 * columnStride);
                    float rawH = useSpan ? denseSpan[offset + 3] : outT.GetValue(offset + 3 * columnStride);
                    float cx = (rawCx + gx) * strideScale;
                    float cy = (rawCy + gy) * strideScale;
                    float bw = MathF.Exp(rawW) * strideScale;
                    float bh = MathF.Exp(rawH) * strideScale;
                    int px = Math.Clamp((int)MathF.Floor(cx - bw * 0.5f), 0, width);
                    int py = Math.Clamp((int)MathF.Floor(cy - bh * 0.5f), 0, height);
                    int pw = Math.Clamp((int)MathF.Ceiling(cx + bw * 0.5f), 0, width) - px;
                    int ph = Math.Clamp((int)MathF.Ceiling(cy + bh * 0.5f), 0, height) - py;
                    if (pw < 4 || ph < 4) continue;
                    candidates.Add(new YoloxDetection(best, conf, new Int32Rect(px, py, pw, ph)));
                }
            }
        }

        candidates.Sort((a, b) => b.Confidence.CompareTo(a.Confidence));
        var kept = new List<YoloxDetection>();
        foreach (YoloxDetection d in candidates)
        {
            bool dup = false;
            foreach (YoloxDetection k in kept)
            {
                if ((classAgnosticNms || k.ClassId == d.ClassId) && IoU(k.PixelBox, d.PixelBox) > iouThreshold)
                {
                    dup = true;
                    break;
                }
            }
            if (!dup) kept.Add(d);
        }
        return kept;
    }

    private static float Lerp2(byte tl, byte tr, byte bl, byte br, float wx, float wy)
    {
        float top = tl + (tr - tl) * wx;
        float bottom = bl + (br - bl) * wx;
        return top + (bottom - top) * wy;
    }

    private static float IoU(Int32Rect a, Int32Rect b)
    {
        int x1 = Math.Max(a.X, b.X), y1 = Math.Max(a.Y, b.Y);
        int x2 = Math.Min(a.X + a.Width, b.X + b.Width), y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        double inter = (double)Math.Max(0, x2 - x1) * Math.Max(0, y2 - y1);
        double union = (double)a.Width * a.Height + (double)b.Width * b.Height - inter;
        return union > 0 ? (float)(inter / union) : 0f;
    }
}
