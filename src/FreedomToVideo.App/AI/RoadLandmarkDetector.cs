using System.Windows;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FreedomToVideo.AI;

public enum RoadLandmarkClass
{
    SchoolZoneMarking = 0,
    SpeedLimitMarking = 1,
    NoLaneChangeLine = 2,
    UTurnZone = 3,
    StopLineMarking = 4,
    CrosswalkMarking = 5,
    SafetyZone = 6
}

internal readonly record struct RoadLandmarkDetection(RoadLandmarkClass Class, float Confidence, Int32Rect PixelBox);

/// <summary>Optional AI Hub 654 road-landmark detector (7 classes, YOLOX-Tiny 640).</summary>
internal sealed class RoadLandmarkDetector(string modelPath) : IDisposable
{
    private const int ClassCount = 7;
    private readonly ManagedOnnxSession _session = new(
        () => modelPath,
        "images",
        allowHardwareAcceleration: true,
        cpuThreadOverride: () => AiAcceleratorService.AuxiliaryCpuThreads);

    public IReadOnlyList<RoadLandmarkDetection> Detect(YoloxTinyOnnxHelper.FrameInput frame, float minConfidence = 0.35f)
        => YoloxTinyOnnxHelper.Run(_session, frame, minConfidence, ClassCount)
            .Select(d => new RoadLandmarkDetection((RoadLandmarkClass)d.ClassId, d.Confidence, d.PixelBox))
            .ToArray();

    internal static IReadOnlyList<RoadLandmarkDetection> Decode(
        Tensor<float> outT, int inputSize, float scale, int width, int height, float minConfidence = 0.35f)
        => YoloxTinyOnnxHelper.DecodeRaw(outT, inputSize, scale, width, height, minConfidence, ClassCount)
            .Select(d => new RoadLandmarkDetection((RoadLandmarkClass)d.ClassId, d.Confidence, d.PixelBox))
            .ToArray();

    public void Dispose() => _session.Dispose();
}
