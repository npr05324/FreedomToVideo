using System.Buffers;
using System.Windows;
using System.Windows.Media.Imaging;
using FreedomToVideo.Services;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FreedomToVideo.AI;

public sealed class FaceDetection
{
    public Int32Rect PixelBox { get; init; }
    public float Confidence { get; init; }
}

/// <summary>
/// Ultra-lightweight offline face detector using OpenCV Zoo YuNet (MIT License, ~230 KB).
/// Wu, W., Peng, H., &amp; Yu, S. (2023). YuNet: A tiny millisecond-level face detector.
/// </summary>
public sealed class FaceDetectorService : IDisposable
{
    private const int InputSize = 640;
    private static readonly int[] Strides = { 8, 16, 32 };

    public static FaceDetectorService Instance { get; } = new();

    private readonly ManagedOnnxSession _onnx = new(() => AppPaths.FaceDetectorModelPath, "input", allowHardwareAcceleration: true);

    private FaceDetectorService() { }

    public bool IsReady => File.Exists(AppPaths.FaceDetectorModelPath);
    public string ActiveProvider => _onnx.ActiveProvider;
    public void ResetSession() => _onnx.ResetSession();

    public async Task<IReadOnlyList<FaceDetection>> DetectFacesAsync(
        BitmapSource frame,
        float minConfidence = 0.55f,
        CancellationToken ct = default, bool requireModel = false)
    {
        if (frame is null || frame.PixelWidth < 16 || frame.PixelHeight < 16)
            return Array.Empty<FaceDetection>();

        BitmapSource bgraSource = await LicensePlateDetectorService.EnsureFrozenBgra32Async(frame, ct).ConfigureAwait(false);
        int origW = bgraSource.PixelWidth;
        int origH = bgraSource.PixelHeight;
        int stride = origW * 4;
        byte[] bgra = ArrayPool<byte>.Shared.Rent(stride * origH);
        try
        {
            bgraSource.CopyPixels(bgra, stride, 0);
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (!_onnx.EnsureReady())
                {
                    if (requireModel) throw new InvalidOperationException("The face detection model could not be loaded.");
                    return Array.Empty<FaceDetection>();
                }
                return RunInference(bgra, origW, origH, stride, minConfidence);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bgra);
        }
    }

    private IReadOnlyList<FaceDetection> RunInference(
        byte[] bgra,
        int origW,
        int origH,
        int stride,
        float minConfidence)
    {
        float scale = Math.Min((float)InputSize / origW, (float)InputSize / origH);
        int scaledW = Math.Clamp((int)Math.Round(origW * scale), 1, InputSize);
        int scaledH = Math.Clamp((int)Math.Round(origH * scale), 1, InputSize);

        int plane = InputSize * InputSize;
        float[] tensorData = ArrayPool<float>.Shared.Rent(3 * plane);
        try
        {
            Array.Clear(tensorData, 0, 3 * plane);

            // YuNet expects BGR float32 in [0..255], top-left aspect-fit padded to 640x640
            for (int y = 0; y < scaledH; y++)
            {
                int sy = Math.Clamp((int)(y / scale), 0, origH - 1);
                int sRow = sy * stride;
                int dRow = y * InputSize;
                for (int x = 0; x < scaledW; x++)
                {
                    int sx = Math.Clamp((int)(x / scale), 0, origW - 1);
                    int i = sRow + sx * 4;
                    int d = dRow + x;
                    tensorData[d] = bgra[i];
                    tensorData[plane + d] = bgra[i + 1];
                    tensorData[plane * 2 + d] = bgra[i + 2];
                }
            }

            var tensor = new DenseTensor<float>(tensorData.AsMemory(0, 3 * plane), new[] { 1, 3, InputSize, InputSize });
            return _onnx.Run(
                inputName => NamedOnnxValue.CreateFromTensor(inputName, tensor),
                results =>
                {
                    var map = results.ToDictionary(r => r.Name, r => r.AsTensor<float>(), StringComparer.OrdinalIgnoreCase);

                    var candidates = new List<FaceDetection>();
                    foreach (int s in Strides)
                    {
                        if (!map.TryGetValue($"cls_{s}", out Tensor<float>? clsT) ||
                            !map.TryGetValue($"obj_{s}", out Tensor<float>? objT) ||
                            !map.TryGetValue($"bbox_{s}", out Tensor<float>? boxT))
                            continue;

                        int cols = InputSize / s;
                        int rows = InputSize / s;
                        int count = (int)Math.Min(clsT.Dimensions[1], rows * cols);

                        for (int idx = 0; idx < count; idx++)
                        {
                            float cls = Math.Clamp(clsT[0, idx, 0], 0f, 1f);
                            float obj = Math.Clamp(objT[0, idx, 0], 0f, 1f);
                            float score = MathF.Sqrt(cls * obj);
                            if (score < minConfidence) continue;

                            int gx = idx % cols;
                            int gy = idx / cols;

                            float cx = (gx + boxT[0, idx, 0]) * s / scale;
                            float cy = (gy + boxT[0, idx, 1]) * s / scale;
                            float bw = MathF.Exp(boxT[0, idx, 2]) * s / scale;
                            float bh = MathF.Exp(boxT[0, idx, 3]) * s / scale;

                            int px = Math.Clamp((int)Math.Floor(cx - bw * 0.5f), 0, Math.Max(0, origW - 4));
                            int py = Math.Clamp((int)Math.Floor(cy - bh * 0.5f), 0, Math.Max(0, origH - 4));
                            int pw = Math.Clamp((int)Math.Ceiling(bw), 4, origW - px);
                            int ph = Math.Clamp((int)Math.Ceiling(bh), 4, origH - py);

                            if (pw < 8 || ph < 8) continue;
                            candidates.Add(new FaceDetection
                            {
                                PixelBox = new Int32Rect(px, py, pw, ph),
                                Confidence = score
                            });
                        }
                    }

                    return ApplyNms(candidates, 0.35f);
                });
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tensorData);
        }
    }

    private static List<FaceDetection> ApplyNms(List<FaceDetection> dets, float iouThresh)
    {
        if (dets.Count <= 1) return dets;
        dets.Sort((a, b) => b.Confidence.CompareTo(a.Confidence));
        var kept = new List<FaceDetection>(dets.Count);
        foreach (FaceDetection d in dets)
        {
            bool overlap = false;
            foreach (FaceDetection k in kept)
            {
                if (ComputeIoU(d.PixelBox, k.PixelBox) > iouThresh)
                {
                    overlap = true;
                    break;
                }
            }
            if (!overlap) kept.Add(d);
        }
        return kept;
    }

    private static float ComputeIoU(Int32Rect a, Int32Rect b)
    {
        int x1 = Math.Max(a.X, b.X);
        int y1 = Math.Max(a.Y, b.Y);
        int x2 = Math.Min(a.X + a.Width, b.X + b.Width);
        int y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        int inter = Math.Max(0, x2 - x1) * Math.Max(0, y2 - y1);
        if (inter == 0) return 0f;
        int union = a.Width * a.Height + b.Width * b.Height - inter;
        return union > 0 ? (float)inter / union : 0f;
    }

    public void Dispose() => _onnx.Dispose();
}
