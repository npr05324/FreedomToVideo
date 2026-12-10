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
        byte[] bgra,
        int width,
        int height,
        float minConfidence,
        int maxClasses,
        bool classAgnosticNms = false,
        float iouThreshold = 0.45f)
    {
        if (width < 16 || height < 16 || !session.EnsureReady())
            return Array.Empty<YoloxDetection>();

        int[]? shape = session.InputShape;
        int size = shape is { Length: 4 } && shape[2] > 0 ? shape[2] : 640;
        int stride = width * 4;
        float scale = Math.Min((float)size / width, (float)size / height);
        int scaledW = Math.Clamp((int)(width * scale), 1, size);
        int scaledH = Math.Clamp((int)(height * scale), 1, size);
        int plane = size * size;
        float[] tensorData = ArrayPool<float>.Shared.Rent(3 * plane);
        try
        {
            Array.Fill(tensorData, 114f, 0, 3 * plane);
            for (int y = 0; y < scaledH; y++)
            {
                float sy = Math.Clamp((y + 0.5f) * height / scaledH - 0.5f, 0, height - 1);
                int top = (int)sy;
                int topRow = top * stride;
                int bottomRow = Math.Min(top + 1, height - 1) * stride;
                float wy = sy - top;
                int dRow = y * size;
                for (int x = 0; x < scaledW; x++)
                {
                    float sx = Math.Clamp((x + 0.5f) * width / scaledW - 0.5f, 0, width - 1);
                    int left = (int)sx;
                    int right = Math.Min(left + 1, width - 1);
                    float wx = sx - left;
                    int tl = topRow + left * 4, tr = topRow + right * 4;
                    int bl = bottomRow + left * 4, br = bottomRow + right * 4;
                    int d = dRow + x;
                    tensorData[d] = Lerp2(bgra[tl], bgra[tr], bgra[bl], bgra[br], wx, wy);
                    tensorData[plane + d] = Lerp2(bgra[tl + 1], bgra[tr + 1], bgra[bl + 1], bgra[br + 1], wx, wy);
                    tensorData[plane * 2 + d] = Lerp2(bgra[tl + 2], bgra[tr + 2], bgra[bl + 2], bgra[br + 2], wx, wy);
                }
            }

            var tensor = new DenseTensor<float>(tensorData.AsMemory(0, 3 * plane), new[] { 1, 3, size, size });
            return session.Run(
                name => NamedOnnxValue.CreateFromTensor(name, tensor),
                results => DecodeRaw(results.First().AsTensor<float>(), size, scale, width, height,
                    minConfidence, maxClasses, classAgnosticNms, iouThreshold));
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tensorData);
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
        int classCount = Math.Min(cols - 5, maxClasses);
        if (classCount <= 0) return Array.Empty<YoloxDetection>();

        var candidates = new List<YoloxDetection>();
        int row = 0;
        foreach (int gs in Strides)
        {
            int g = inputSize / gs;
            for (int gy = 0; gy < g && row < rows; gy++)
            {
                for (int gx = 0; gx < g && row < rows; gx++, row++)
                {
                    float obj = outT[0, row, 4];
                    if (obj < minConfidence) continue;
                    int best = -1;
                    float bestP = 0;
                    for (int c = 0; c < classCount; c++)
                    {
                        float p = outT[0, row, 5 + c];
                        if (p > bestP) { bestP = p; best = c; }
                    }
                    if (best < 0) continue;
                    float conf = obj * bestP;
                    if (conf < minConfidence) continue;

                    float cx = (outT[0, row, 0] + gx) * gs / scale;
                    float cy = (outT[0, row, 1] + gy) * gs / scale;
                    float bw = (float)(Math.Exp(outT[0, row, 2]) * gs / scale);
                    float bh = (float)(Math.Exp(outT[0, row, 3]) * gs / scale);
                    int px = Math.Clamp((int)Math.Floor(cx - bw * 0.5f), 0, width);
                    int py = Math.Clamp((int)Math.Floor(cy - bh * 0.5f), 0, height);
                    int pw = Math.Clamp((int)Math.Ceiling(cx + bw * 0.5f), 0, width) - px;
                    int ph = Math.Clamp((int)Math.Ceiling(cy + bh * 0.5f), 0, height) - py;
                    if (pw < 4 || ph < 4) continue;
                    candidates.Add(new YoloxDetection(best, conf, new Int32Rect(px, py, pw, ph)));
                }
            }
        }

        var kept = new List<YoloxDetection>();
        foreach (YoloxDetection d in candidates.OrderByDescending(c => c.Confidence))
        {
            bool dup = kept.Any(k => (classAgnosticNms || k.ClassId == d.ClassId) && IoU(k.PixelBox, d.PixelBox) > iouThreshold);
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
