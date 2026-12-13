using System.Windows;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FreedomToVideo.AI;

internal readonly record struct RoadDebrisDetection(float Confidence, Int32Rect PixelBox);

/// <summary>Optional AI Hub 178/179 static road obstacle / fallen debris detector (1 class, YOLOX-Tiny 640).</summary>
internal sealed class RoadDebrisDetector(string modelPath) : IDisposable
{
    private readonly ManagedOnnxSession _session = new(
        () => modelPath,
        "images",
        allowHardwareAcceleration: true,
        cpuThreadOverride: () => AiAcceleratorService.AuxiliaryCpuThreads);

    public IReadOnlyList<RoadDebrisDetection> Detect(YoloxTinyOnnxHelper.FrameInput frame, float minConfidence = 0.42f)
        => YoloxTinyOnnxHelper.Run(_session, frame, minConfidence, maxClasses: 1)
            .Select(d => new RoadDebrisDetection(d.Confidence, d.PixelBox))
            .ToArray();

    internal static IReadOnlyList<RoadDebrisDetection> Decode(
        Tensor<float> outT, int inputSize, float scale, int width, int height, float minConfidence = 0.42f)
        => YoloxTinyOnnxHelper.DecodeRaw(outT, inputSize, scale, width, height, minConfidence, maxClasses: 1)
            .Select(d => new RoadDebrisDetection(d.Confidence, d.PixelBox))
            .ToArray();

    public void Dispose() => _session.Dispose();
}
