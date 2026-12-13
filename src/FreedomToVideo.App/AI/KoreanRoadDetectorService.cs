using System.Buffers;
using System.Windows;
using FreedomToVideo.Services;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FreedomToVideo.AI;

/// <summary>Classes of the Korean-road model, in ONNX output order (see ftv-train/scripts/ftv_classes.py).</summary>
public enum KoreanRoadClass
{
    Person = 0,
    Bicycle,
    Car,
    Motorcycle,
    Bus,
    Truck,
    SignalRed,
    SignalYellow,
    SignalGreen,
    SignalRedLeft,
    SignalGreenLeft,
    SignalOther,
    PedestrianSignal,
    Crosswalk,
    /// <summary>Round red-ring speed-limit sign (v2 models only); the number is read with OCR.</summary>
    SpeedLimit
}

public sealed class KoreanRoadDetection
{
    public KoreanRoadClass Class { get; init; }
    public float Confidence { get; init; }
    public Int32Rect PixelBox { get; init; }

    public bool IsVehicle => Class is KoreanRoadClass.Bicycle or KoreanRoadClass.Car or KoreanRoadClass.Motorcycle
        or KoreanRoadClass.Bus or KoreanRoadClass.Truck;
    public bool IsPedestrian => Class == KoreanRoadClass.Person;
    public bool IsVehicleSignal => Class is >= KoreanRoadClass.SignalRed and <= KoreanRoadClass.SignalOther;
    public bool IsSpeedLimitSign => Class == KoreanRoadClass.SpeedLimit;
}

/// <summary>
/// Detector fine-tuned for Korean dashcam views: vehicles, pedestrians, speed-limit signs, and the lit state of
/// horizontal vehicle signal heads (red / yellow / green / red+left / green+left), trained on the AI Hub
/// "신호등-도로표지판 인지 영상(수도권)" data. Uses the bundled or overridden <see cref="AppPaths.KoreanRoadModelPath"/>;
/// the input size is read from the model (square YOLOX letterbox, raw grid output).
/// </summary>
public sealed class KoreanRoadDetectorService : IDisposable
{
    private static readonly int[] Strides = { 8, 16, 32 };
    private const int MinClassCount = 14;

    public static KoreanRoadDetectorService Instance { get; } = new();

    private readonly ManagedOnnxSession _onnx = new(
        () => AppPaths.KoreanRoadModelPath,
        "images",
        allowHardwareAcceleration: true,
        cpuThreadOverride: () => AiAcceleratorService.PrimaryCpuThreads);

    private KoreanRoadDetectorService() { }

    public bool IsReady => File.Exists(AppPaths.KoreanRoadModelPath);
    public string ActiveProvider => _onnx.ActiveProvider;
    public bool UsingDirectMl => _onnx.UsingDirectMl;
    public void ResetSession() => _onnx.ResetSession();

    /// <summary>Runs the model on a BGRA frame. Signals use a lower threshold because far heads are small.</summary>
    public IReadOnlyList<KoreanRoadDetection> Detect(byte[] bgra, int width, int height, float minConfidence = 0.35f, float minSignalConfidence = 0.30f)
    {
        if (width < 16 || height < 16 || !_onnx.EnsureReady()) return Array.Empty<KoreanRoadDetection>();
        int[]? shape = _onnx.InputShape;
        int size = shape is { Length: 4 } && shape[2] > 0 ? shape[2] : 640;
        int plane = size * size;
        var (tensorData, scale) = YoloxTinyOnnxHelper.PrepareLetterbox(bgra, width, height, size);
        try
        {
            var tensor = new DenseTensor<float>(tensorData.AsMemory(0, 3 * plane), new[] { 1, 3, size, size });
            return _onnx.Run(
                name => NamedOnnxValue.CreateFromTensor(name, tensor),
                results => Decode(results.First().AsTensor<float>(), size, scale, width, height, minConfidence, minSignalConfidence));
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tensorData);
        }
    }

    private static IReadOnlyList<KoreanRoadDetection> Decode(Tensor<float> outT, int size, float scale, int width, int height,
        float minConfidence, float minSignalConfidence)
    {
        int rows = outT.Dimensions[1];
        int cols = outT.Dimensions[2];
        int rowStride = outT.Strides[1];
        int columnStride = outT.Strides[2];
        // v1 models have 14 classes, v2 adds speed_limit; unknown extra classes are ignored.
        int classCount = Math.Min(cols - 5, (int)KoreanRoadClass.SpeedLimit + 1);
        if (classCount < MinClassCount) return Array.Empty<KoreanRoadDetection>();
        float floor = Math.Min(minConfidence, minSignalConfidence);
        var candidates = new List<KoreanRoadDetection>();
        ReadOnlySpan<float> denseSpan = outT is DenseTensor<float> dense && columnStride == 1 ? dense.Buffer.Span : default;
        bool useSpan = !denseSpan.IsEmpty;
        float invScale = 1f / scale;
        int row = 0;
        foreach (int gs in Strides)
        {
            int g = size / gs;
            float strideScale = gs * invScale;
            for (int gy = 0; gy < g && row < rows; gy++)
            {
                for (int gx = 0; gx < g && row < rows; gx++, row++)
                {
                    int offset = row * rowStride;
                    float obj = useSpan ? denseSpan[offset + 4] : outT.GetValue(offset + 4 * columnStride);
                    if (obj < floor) continue;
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
                    var cls = (KoreanRoadClass)best;
                    float conf = obj * bestP;
                    bool signal = cls is >= KoreanRoadClass.SignalRed and <= KoreanRoadClass.PedestrianSignal;
                    if (conf < (signal ? minSignalConfidence : minConfidence)) continue;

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
                    if (pw < 2 || ph < 2) continue;
                    candidates.Add(new KoreanRoadDetection { Class = cls, Confidence = conf, PixelBox = new Int32Rect(px, py, pw, ph) });
                }
            }
        }

        // Class-agnostic NMS among signal heads (one head must not be both red and green), per-class otherwise.
        candidates.Sort((a, b) => b.Confidence.CompareTo(a.Confidence));
        var kept = new List<KoreanRoadDetection>();
        foreach (KoreanRoadDetection d in candidates)
        {
            bool dup = false;
            foreach (KoreanRoadDetection k in kept)
            {
                if ((k.Class == d.Class || (k.IsVehicleSignal && d.IsVehicleSignal)) && IoU(k.PixelBox, d.PixelBox) > 0.45f)
                {
                    dup = true;
                    break;
                }
            }
            if (!dup) kept.Add(d);
        }
        return kept;
    }

    private static float IoU(Int32Rect a, Int32Rect b)
    {
        int x1 = Math.Max(a.X, b.X), y1 = Math.Max(a.Y, b.Y);
        int x2 = Math.Min(a.X + a.Width, b.X + b.Width), y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        double inter = (double)Math.Max(0, x2 - x1) * Math.Max(0, y2 - y1);
        double union = (double)a.Width * a.Height + (double)b.Width * b.Height - inter;
        return union > 0 ? (float)(inter / union) : 0f;
    }

    public void Dispose() => _onnx.Dispose();
}
