using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.Services;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FreedomToVideo.AI;

/// <summary>
/// Offline lightweight license plate detector using bundled YOLOv9-Tiny ONNX (512x512).
/// Runs completely offline on CPU ExecutionProvider, with a Sobel edge-density fallback if
/// the ONNX model or native runtime is unavailable.
/// </summary>
public sealed class LicensePlateDetectorService : IDisposable
{
    private const int ModelInputSize = 512;

    public static LicensePlateDetectorService Instance { get; } = new();

    private readonly ManagedOnnxSession _onnx = new(() => AppPaths.PlateDetectorModelPath, "images", allowHardwareAcceleration: true);

    private LicensePlateDetectorService() { }

    public bool IsAiModelReady => File.Exists(AppPaths.PlateDetectorModelPath);
    public string ActiveProvider => _onnx.ActiveProvider;
    public void ResetSession() => _onnx.ResetSession();

    public async Task<PlateDetectionResult> DetectAsync(
        BitmapSource frame,
        float confidenceThreshold = 0.25f,
        CancellationToken cancellationToken = default)
    {
        if (frame is null || frame.PixelWidth < 8 || frame.PixelHeight < 8)
        {
            return new PlateDetectionResult
            {
                Detections = Array.Empty<PlateDetection>(),
                UsedAiModel = false,
                InferenceMs = 0,
                EngineLabel = "Invalid frame"
            };
        }

        BitmapSource bgraSource = await EnsureFrozenBgra32Async(frame, cancellationToken).ConfigureAwait(false);
        int origW = bgraSource.PixelWidth;
        int origH = bgraSource.PixelHeight;
        int stride = origW * 4;
        byte[] bgra = ArrayPool<byte>.Shared.Rent(stride * origH);
        try
        {
            bgraSource.CopyPixels(bgra, stride, 0);

            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sw = Stopwatch.StartNew();

                if (_onnx.EnsureReady())
                {
                    try
                    {
                        IReadOnlyList<PlateDetection> aiBoxes = RunYoloInference(bgra, origW, origH, stride, confidenceThreshold);
                        sw.Stop();
                        return new PlateDetectionResult
                        {
                            Detections = aiBoxes,
                            UsedAiModel = true,
                            InferenceMs = sw.Elapsed.TotalMilliseconds,
                            EngineLabel = $"YOLOv9t ONNX ({_onnx.ActiveProvider})"
                        };
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn("ONNX plate inference failed; falling back to heuristic detector: " + ex.Message);
                    }
                }

                IReadOnlyList<PlateDetection> fallbackBoxes = DetectHeuristic(bgra, origW, origH, stride);
                sw.Stop();
                return new PlateDetectionResult
                {
                    Detections = fallbackBoxes,
                    UsedAiModel = false,
                    InferenceMs = sw.Elapsed.TotalMilliseconds,
                    EngineLabel = "Sobel 에지 밀도 분석 (폴백)"
                };
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bgra);
        }
    }

    private IReadOnlyList<PlateDetection> RunYoloInference(
        byte[] bgra,
        int origW,
        int origH,
        int stride,
        float minConfidence)
    {
        float scale = Math.Min((float)ModelInputSize / origW, (float)ModelInputSize / origH);
        int scaledW = Math.Clamp((int)Math.Round(origW * scale), 1, ModelInputSize);
        int scaledH = Math.Clamp((int)Math.Round(origH * scale), 1, ModelInputSize);
        int padX = (ModelInputSize - scaledW) / 2;
        int padY = (ModelInputSize - scaledH) / 2;

        float[] tensorData = ArrayPool<float>.Shared.Rent(3 * ModelInputSize * ModelInputSize);
        try
        {
            const float padValue = 114f / 255f;
            Array.Fill(tensorData, padValue, 0, 3 * ModelInputSize * ModelInputSize);

            int planeSize = ModelInputSize * ModelInputSize;
            int offsetR = 0;
            int offsetG = planeSize;
            int offsetB = planeSize * 2;

            float invScaleX = origW / (float)scaledW;
            float invScaleY = origH / (float)scaledH;

            for (int y = 0; y < scaledH; y++)
            {
                float srcYf = (y + 0.5f) * invScaleY - 0.5f;
                int y0 = Math.Clamp((int)Math.Floor(srcYf), 0, origH - 1);
                int y1 = Math.Clamp(y0 + 1, 0, origH - 1);
                float wy = Math.Clamp(srcYf - y0, 0f, 1f);
                int dstRow = (y + padY) * ModelInputSize + padX;
                int row0 = y0 * stride;
                int row1 = y1 * stride;

                for (int x = 0; x < scaledW; x++)
                {
                    float srcXf = (x + 0.5f) * invScaleX - 0.5f;
                    int x0 = Math.Clamp((int)Math.Floor(srcXf), 0, origW - 1);
                    int x1 = Math.Clamp(x0 + 1, 0, origW - 1);
                    float wx = Math.Clamp(srcXf - x0, 0f, 1f);

                    int i00 = row0 + x0 * 4;
                    int i10 = row0 + x1 * 4;
                    int i01 = row1 + x0 * 4;
                    int i11 = row1 + x1 * 4;

                    float b = Bilinear(bgra[i00], bgra[i10], bgra[i01], bgra[i11], wx, wy) / 255f;
                    float g = Bilinear(bgra[i00 + 1], bgra[i10 + 1], bgra[i01 + 1], bgra[i11 + 1], wx, wy) / 255f;
                    float r = Bilinear(bgra[i00 + 2], bgra[i10 + 2], bgra[i01 + 2], bgra[i11 + 2], wx, wy) / 255f;

                    int dstIdx = dstRow + x;
                    tensorData[offsetR + dstIdx] = r;
                    tensorData[offsetG + dstIdx] = g;
                    tensorData[offsetB + dstIdx] = b;
                }
            }

            var tensor = new DenseTensor<float>(tensorData.AsMemory(0, 3 * planeSize), new[] { 1, 3, ModelInputSize, ModelInputSize });
            return _onnx.Run(
                inputName => NamedOnnxValue.CreateFromTensor(inputName, tensor),
                results =>
                {
                    DisposableNamedOnnxValue? output = results.FirstOrDefault();
                    if (output is null) return Array.Empty<PlateDetection>();

                    Tensor<float> outTensor = output.AsTensor<float>();
                    int[] dims = outTensor.Dimensions.ToArray();
                    if (dims.Length != 2 || dims[0] == 0 || dims[1] < 7)
                        return Array.Empty<PlateDetection>();

                    var candidates = new List<(Int32Rect Box, float Score)>();
                    int rows = dims[0];
                    int cols = dims[1];
                    for (int r = 0; r < rows; r++)
                    {
                        float x1 = (outTensor[r, 1] - padX) / scale;
                        float y1 = (outTensor[r, 2] - padY) / scale;
                        float x2 = (outTensor[r, 3] - padX) / scale;
                        float y2 = (outTensor[r, 4] - padY) / scale;
                        float c5 = outTensor[r, 5];
                        float c6 = outTensor[r, 6];
                        float score = cols >= 7
                            ? ((c6 >= 0f && c6 <= 1f && (c5 == 0f || c5 >= 1f)) ? c6 : Math.Max(c5, c6))
                            : c5;

                        if (score < minConfidence) continue;
                        int px1 = Math.Clamp((int)Math.Floor(Math.Min(x1, x2)), 0, origW - 1);
                        int py1 = Math.Clamp((int)Math.Floor(Math.Min(y1, y2)), 0, origH - 1);
                        int px2 = Math.Clamp((int)Math.Ceiling(Math.Max(x1, x2)), 0, origW);
                        int py2 = Math.Clamp((int)Math.Ceiling(Math.Max(y1, y2)), 0, origH);
                        int bw = px2 - px1;
                        int bh = py2 - py1;
                        if (bw < 8 || bh < 6) continue;

                        candidates.Add((new Int32Rect(px1, py1, bw, bh), score));
                    }

                    return BuildDetections(candidates, origW, origH, usedAi: true);
                });
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tensorData);
        }
    }

    private static IReadOnlyList<PlateDetection> DetectHeuristic(byte[] bgra, int origW, int origH, int stride)
    {
        if (origW < 16 || origH < 12) return Array.Empty<PlateDetection>();
        // Downsample to max 640px wide and locate high horizontal-transition regions typical of plates.
        double scale = Math.Min(1.0, 640.0 / origW);
        int sw = Math.Max(32, (int)Math.Round(origW * scale));
        int sh = Math.Max(32, (int)Math.Round(origH * scale));
        byte[] gray = new byte[sw * sh];
        for (int y = 0; y < sh; y++)
        {
            int sy = Math.Clamp((int)(y / scale), 0, origH - 1);
            int sRow = sy * stride;
            int gRow = y * sw;
            for (int x = 0; x < sw; x++)
            {
                int sx = Math.Clamp((int)(x / scale), 0, origW - 1);
                int i = sRow + sx * 4;
                gray[gRow + x] = (byte)((bgra[i + 2] * 77 + bgra[i + 1] * 150 + bgra[i] * 29) >> 8);
            }
        }

        // Compute horizontal gradient magnitude per cell (8x8)
        int cw = Math.Max(1, sw / 8);
        int ch = Math.Max(1, sh / 8);
        int[] cellEdge = new int[cw * ch];
        for (int y = 1; y < sh - 1; y++)
        {
            int cy = Math.Min(ch - 1, y / 8);
            int gRow = y * sw;
            for (int x = 1; x < sw - 1; x++)
            {
                int gx = Math.Abs(gray[gRow + x + 1] - gray[gRow + x - 1]);
                if (gx >= 32)
                    cellEdge[cy * cw + Math.Min(cw - 1, x / 8)] += gx;
            }
        }

        // Sliding window matching plate aspect ratios (3x1 and 2x2 cell blocks)
        var raw = new List<(Int32Rect Box, float Score)>();
        for (int cy = 0; cy <= ch - 2; cy++)
        {
            for (int cx = 0; cx <= cw - 4; cx++)
            {
                int sum = 0;
                for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 4; dx++)
                    sum += cellEdge[(cy + dy) * cw + (cx + dx)];

                float score = Math.Clamp(sum / 40000f, 0f, 0.85f);
                if (score < 0.35f) continue;

                int px = Math.Clamp((int)Math.Round(cx * 8 / scale), 0, origW - 1);
                int py = Math.Clamp((int)Math.Round(cy * 8 / scale), 0, origH - 1);
                int pw = Math.Clamp((int)Math.Round(32 / scale), 12, origW - px);
                int ph = Math.Clamp((int)Math.Round(16 / scale), 8, origH - py);
                raw.Add((new Int32Rect(px, py, pw, ph), score));
            }
        }

        return BuildDetections(Nms(raw, 0.3f).Take(5), origW, origH, usedAi: false);
    }

    private static IReadOnlyList<PlateDetection> BuildDetections(
        IEnumerable<(Int32Rect Box, float Score)> boxes,
        int origW,
        int origH,
        bool usedAi)
    {
        var list = new List<PlateDetection>();
        int idx = 1;
        foreach (var (box, score) in boxes.OrderByDescending(b => b.Score))
        {
            double aspect = box.Width / Math.Max(1.0, box.Height);
            bool twoLine = aspect < 2.1;
            list.Add(new PlateDetection
            {
                Index = idx++,
                PixelBox = box,
                NormalizedBox = new Rect(
                    box.X / (double)origW,
                    box.Y / (double)origH,
                    box.Width / (double)origW,
                    box.Height / (double)origH),
                Confidence = score,
                IsMotorcycleOrTwoLine = twoLine,
                CategoryLabel = twoLine ? "이륜차/2줄 번호판" : "자동차 번호판",
                UsedAiModel = usedAi
            });
        }
        return list;
    }

    private static IEnumerable<(Int32Rect Box, float Score)> Nms(List<(Int32Rect Box, float Score)> items, float iouThreshold)
    {
        var sorted = items.OrderByDescending(x => x.Score).ToList();
        var kept = new List<(Int32Rect Box, float Score)>();
        foreach (var item in sorted)
        {
            bool overlaps = kept.Any(k => IoU(k.Box, item.Box) > iouThreshold);
            if (!overlaps) kept.Add(item);
        }
        return kept;
    }

    private static float IoU(Int32Rect a, Int32Rect b)
    {
        int x1 = Math.Max(a.X, b.X);
        int y1 = Math.Max(a.Y, b.Y);
        int x2 = Math.Min(a.X + a.Width, b.X + b.Width);
        int y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        int iw = Math.Max(0, x2 - x1);
        int ih = Math.Max(0, y2 - y1);
        double inter = (double)iw * ih;
        double union = (double)a.Width * a.Height + (double)b.Width * b.Height - inter;
        return union > 0 ? (float)(inter / union) : 0f;
    }

    private static float Bilinear(byte v00, byte v10, byte v01, byte v11, float wx, float wy)
    {
        float top = v00 + (v10 - v00) * wx;
        float bot = v01 + (v11 - v01) * wx;
        return top + (bot - top) * wy;
    }

    internal static async Task<BitmapSource> EnsureFrozenBgra32Async(BitmapSource source, CancellationToken ct)
    {
        if (source.Format == PixelFormats.Bgra32 && source.IsFrozen) return source;
        var dispatcher = source.Dispatcher ?? Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            return await dispatcher.InvokeAsync(() => ConvertBgra32(source),
                System.Windows.Threading.DispatcherPriority.Normal, ct);
        }
        return ConvertBgra32(source);
    }

    private static BitmapSource ConvertBgra32(BitmapSource source)
    {
        if (source.Format == PixelFormats.Bgra32)
        {
            if (source.IsFrozen) return source;
            BitmapSource clone = source.Clone();
            if (clone.CanFreeze) clone.Freeze();
            return clone;
        }
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        if (converted.CanFreeze) converted.Freeze();
        return converted;
    }

    public void Dispose() => _onnx.Dispose();
}
