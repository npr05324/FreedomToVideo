using System.Buffers;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media.Imaging;
using FreedomToVideo.Services;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FreedomToVideo.AI;

public sealed class RoadObjectDetection
{
    public int ClassId { get; init; }
    public string Label { get; init; } = string.Empty;
    public bool IsPedestrian { get; init; }
    public bool IsVehicle { get; init; }
    public float Confidence { get; init; }
    public Int32Rect PixelBox { get; init; }
}

/// <summary>
/// Offline lightweight road object detector (YOLOX-Nano ONNX, Apache-2.0, 416x416).
/// Detects pedestrians, bicycles, motorcycles, cars, buses, trucks, and traffic lights on CPU.
/// </summary>
public sealed class RoadObjectDetectorService : IDisposable
{
    private const int InputSize = 416;
    private static readonly int[] Strides = { 8, 16, 32 };
    private static readonly int[] TrafficClassIds = { 0, 1, 2, 3, 5, 7, 9 };

    public static RoadObjectDetectorService Instance { get; } = new();

    private readonly ManagedOnnxSession _onnx = new(() => AppPaths.RoadObjectDetectorModelPath, "images", allowHardwareAcceleration: true);

    private RoadObjectDetectorService() { }

    public bool IsReady => File.Exists(AppPaths.RoadObjectDetectorModelPath);
    public string ActiveProvider => _onnx.ActiveProvider;
    public void ResetSession() => _onnx.ResetSession();

    public async Task<IReadOnlyList<RoadObjectDetection>> DetectTrafficObjectsAsync(
        BitmapSource frame,
        float minConfidence = 0.35f,
        CancellationToken ct = default)
    {
        if (frame is null || frame.PixelWidth < 16 || frame.PixelHeight < 16)
            return Array.Empty<RoadObjectDetection>();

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
                if (!_onnx.EnsureReady()) return Array.Empty<RoadObjectDetection>();
                return RunInference(bgra, origW, origH, stride, minConfidence);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bgra);
        }
    }

    private IReadOnlyList<RoadObjectDetection> RunInference(
        byte[] bgra,
        int origW,
        int origH,
        int stride,
        float minConfidence)
    {
        float scale = Math.Min((float)InputSize / origW, (float)InputSize / origH);
        int scaledW = Math.Clamp((int)(origW * scale), 1, InputSize);
        int scaledH = Math.Clamp((int)(origH * scale), 1, InputSize);

        int plane = InputSize * InputSize;
        float[] tensorData = ArrayPool<float>.Shared.Rent(3 * plane);
        try
        {
            Array.Fill(tensorData, 114f, 0, 3 * plane);

            // Match YOLOX's bilinear resize and top-left letterbox in BGR [0, 255].
            Span<int> sourceColumns = stackalloc int[scaledW];
            Span<float> columnWeights = stackalloc float[scaledW];
            for (int x = 0; x < scaledW; x++)
            {
                float sx = Math.Clamp((x + 0.5f) * origW / scaledW - 0.5f, 0, origW - 1);
                sourceColumns[x] = (int)sx;
                columnWeights[x] = sx - sourceColumns[x];
            }

            for (int y = 0; y < scaledH; y++)
            {
                float sy = Math.Clamp((y + 0.5f) * origH / scaledH - 0.5f, 0, origH - 1);
                int top = (int)sy;
                int topRow = top * stride;
                int bottomRow = Math.Min(top + 1, origH - 1) * stride;
                float wy = sy - top;
                int dRow = y * InputSize;
                for (int x = 0; x < scaledW; x++)
                {
                    int left = sourceColumns[x];
                    int right = Math.Min(left + 1, origW - 1);
                    int tl = topRow + left * 4;
                    int tr = topRow + right * 4;
                    int bl = bottomRow + left * 4;
                    int br = bottomRow + right * 4;
                    int d = dRow + x;
                    float wx = columnWeights[x];
                    tensorData[d] = Interpolate(bgra[tl], bgra[tr], bgra[bl], bgra[br], wx, wy);
                    tensorData[plane + d] = Interpolate(bgra[tl + 1], bgra[tr + 1], bgra[bl + 1], bgra[br + 1], wx, wy);
                    tensorData[plane * 2 + d] = Interpolate(bgra[tl + 2], bgra[tr + 2], bgra[bl + 2], bgra[br + 2], wx, wy);
                }
            }

            var tensor = new DenseTensor<float>(tensorData.AsMemory(0, 3 * plane), new[] { 1, 3, InputSize, InputSize });
            return _onnx.Run(
                inputName => NamedOnnxValue.CreateFromTensor(inputName, tensor),
                results =>
                {
                    Tensor<float> outT = results.First().AsTensor<float>();

                    int totalRows = outT.Dimensions[1];
                    int cols = outT.Dimensions[2];
                    var candidates = new List<RoadObjectDetection>();

                    int row = 0;
                    foreach (int gridStride in Strides)
                    {
                        int gw = InputSize / gridStride;
                        int gh = InputSize / gridStride;
                        for (int gy = 0; gy < gh && row < totalRows; gy++)
                        {
                            for (int gx = 0; gx < gw && row < totalRows; gx++, row++)
                            {
                                float obj = outT[0, row, 4];
                                if (obj >= minConfidence * 0.6f)
                                {
                                    int bestCls = -1;
                                    float bestProb = 0;
                                    foreach (int clsId in TrafficClassIds)
                                    {
                                        int cIdx = 5 + clsId;
                                        if (cIdx < cols && outT[0, row, cIdx] > bestProb)
                                        {
                                            bestProb = outT[0, row, cIdx];
                                            bestCls = clsId;
                                        }
                                    }

                                    float effThresh = bestCls == 0 ? minConfidence * 0.82f : minConfidence;
                                    float conf = obj * bestProb;
                                    if (bestCls >= 0 && conf >= effThresh)
                                    {
                                        float cx = (outT[0, row, 0] + gx) * gridStride / scale;
                                        float cy = (outT[0, row, 1] + gy) * gridStride / scale;
                                        float bw = (float)(Math.Exp(outT[0, row, 2]) * gridStride / scale);
                                        float bh = (float)(Math.Exp(outT[0, row, 3]) * gridStride / scale);

                                        int px = Math.Clamp((int)Math.Floor(cx - bw * 0.5f), 0, origW);
                                        int py = Math.Clamp((int)Math.Floor(cy - bh * 0.5f), 0, origH);
                                        int pw = Math.Clamp((int)Math.Ceiling(cx + bw * 0.5f), 0, origW) - px;
                                        int ph = Math.Clamp((int)Math.Ceiling(cy + bh * 0.5f), 0, origH) - py;
                                        if (pw < 4 || ph < 4) continue;

                                        candidates.Add(new RoadObjectDetection
                                        {
                                            ClassId = bestCls,
                                            Label = MapClassLabel(bestCls),
                                            IsPedestrian = bestCls == 0,
                                            IsVehicle = bestCls is 1 or 2 or 3 or 5 or 7,
                                            Confidence = conf,
                                            PixelBox = new Int32Rect(px, py, pw, ph)
                                        });
                                    }
                                }
                            }
                        }
                    }

                    return ApplyClassNms(candidates, 0.45f);
                });
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tensorData);
        }
    }

    private static float Interpolate(byte topLeft, byte topRight, byte bottomLeft, byte bottomRight, float wx, float wy)
    {
        float top = topLeft + (topRight - topLeft) * wx;
        float bottom = bottomLeft + (bottomRight - bottomLeft) * wx;
        return top + (bottom - top) * wy;
    }

    private static string MapClassLabel(int clsId) => clsId switch
    {
        0 => LanguageManager.Pick("보행자", "pedestrian"),
        1 => LanguageManager.Pick("자전거", "bicycle"),
        2 => LanguageManager.Pick("승용차", "car"),
        3 => LanguageManager.Pick("이륜차", "motorcycle"),
        5 => LanguageManager.Pick("버스", "bus"),
        7 => LanguageManager.Pick("화물차", "truck"),
        9 => LanguageManager.Pick("신호등", "traffic light"),
        _ => LanguageManager.Pick("기타", "other")
    };

    private static IReadOnlyList<RoadObjectDetection> ApplyClassNms(List<RoadObjectDetection> items, float iouThresh)
    {
        var kept = new List<RoadObjectDetection>();
        foreach (RoadObjectDetection item in items.OrderByDescending(x => x.Confidence))
        {
            bool dup = kept.Any(k => k.ClassId == item.ClassId && IoU(k.PixelBox, item.PixelBox) > iouThresh);
            if (!dup) kept.Add(item);
        }
        return kept;
    }

    private static float IoU(Int32Rect a, Int32Rect b)
    {
        int x1 = Math.Max(a.X, b.X);
        int y1 = Math.Max(a.Y, b.Y);
        int x2 = Math.Min(a.X + a.Width, b.X + b.Width);
        int y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        double inter = (double)Math.Max(0, x2 - x1) * Math.Max(0, y2 - y1);
        double union = (double)a.Width * a.Height + (double)b.Width * b.Height - inter;
        return union > 0 ? (float)(inter / union) : 0f;
    }

    public void Dispose() => _onnx.Dispose();
}
