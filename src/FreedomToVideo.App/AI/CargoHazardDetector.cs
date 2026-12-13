using System.Windows;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FreedomToVideo.AI;

public enum CargoHazardClass
{
    UnsecuredCargo = 0,
    OverloadedCargo = 1
}

internal readonly record struct CargoHazardDetection(CargoHazardClass Class, float Confidence, Int32Rect PixelBox);

/// <summary>Optional AI Hub 530 unsecured-load / overloaded truck detector (2 classes, YOLOX-Tiny 640).</summary>
internal sealed class CargoHazardDetector(string modelPath) : IDisposable
{
    private const int ClassCount = 2;
    private readonly ManagedOnnxSession _session = new(
        () => modelPath,
        "images",
        allowHardwareAcceleration: true,
        cpuThreadOverride: () => AiAcceleratorService.AuxiliaryCpuThreads);

    public IReadOnlyList<CargoHazardDetection> Detect(YoloxTinyOnnxHelper.FrameInput frame, float minConfidence = 0.45f)
        => YoloxTinyOnnxHelper.Run(_session, frame, minConfidence, ClassCount, classAgnosticNms: true)
            .Select(d => new CargoHazardDetection((CargoHazardClass)d.ClassId, d.Confidence, d.PixelBox))
            .ToArray();

    internal static IReadOnlyList<CargoHazardDetection> Decode(
        Tensor<float> outT, int inputSize, float scale, int width, int height, float minConfidence = 0.45f)
        => YoloxTinyOnnxHelper.DecodeRaw(outT, inputSize, scale, width, height, minConfidence, ClassCount, classAgnosticNms: true)
            .Select(d => new CargoHazardDetection((CargoHazardClass)d.ClassId, d.Confidence, d.PixelBox))
            .ToArray();

    public void Dispose() => _session.Dispose();
}
