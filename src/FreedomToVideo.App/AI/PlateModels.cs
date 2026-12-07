using System.Windows;

namespace FreedomToVideo.AI;

public enum PlateColorKind
{
    Unknown = 0,
    WhitePrivate,
    YellowCommercial,
    BlueElectric,
    GreenCorporate,
    GreenLegacy,
    DiplomaticOrMilitary
}

public enum PlateEnhancePreset
{
    KoreanDaylight = 0,
    KoreanNightReflective,
    KoreanCommercialEv,
    KoreanTwoLine
}

public sealed record PlateEnhancementOptions(
    bool UseAiSuperResolution = true,
    double ContrastBoost = 0.30,
    double Sharpness = 0.65,
    double Denoise = 0.15,
    double GlareSuppression = 0.0);

public sealed class PlateOcrResult
{
    public string RecognizedText { get; init; } = string.Empty;
    public string RawText { get; init; } = string.Empty;
    public float Confidence { get; init; }
    public bool IsValidKoreanFormat { get; init; }
    public PlateColorKind ColorKind { get; init; }
    public string PlateTypeLabel { get; init; } = string.Empty;
    public double InferenceMs { get; init; }
}

public sealed class PlateDetection
{
    public int Index { get; init; }
    public Rect NormalizedBox { get; init; }
    public Int32Rect PixelBox { get; init; }
    public float Confidence { get; init; }
    public string CategoryLabel { get; init; } = string.Empty;
    public bool IsMotorcycleOrTwoLine { get; init; }
    public bool UsedAiModel { get; init; }
    public bool IsManual { get; init; }

    public string RecognizedText { get; set; } = string.Empty;
    public string RawOcrText { get; set; } = string.Empty;
    public float OcrConfidence { get; set; }
    public bool IsValidKoreanFormat { get; set; }
    public PlateColorKind ColorKind { get; set; }
    public string PlateTypeLabel { get; set; } = string.Empty;

    public string ConfidenceText => IsManual ? "수동 지정" : $"{Confidence * 100f:0.0}%";
    public string GeometryText => $"{PixelBox.Width}×{PixelBox.Height}px";

    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(RecognizedText))
            {
                string typeTag = string.IsNullOrWhiteSpace(PlateTypeLabel) ? CategoryLabel : PlateTypeLabel;
                string conf = OcrConfidence > 0 ? $"{OcrConfidence * 100f:0}%" : ConfidenceText;
                return $"#{Index} {RecognizedText} · {typeTag} ({conf})";
            }

            return IsManual
                ? $"#{Index} {CategoryLabel}"
                : $"#{Index} {CategoryLabel} ({ConfidenceText})";
        }
    }

    public void ApplyOcr(PlateOcrResult ocr)
    {
        RecognizedText = ocr.RecognizedText;
        RawOcrText = ocr.RawText;
        OcrConfidence = ocr.Confidence;
        IsValidKoreanFormat = ocr.IsValidKoreanFormat;
        ColorKind = ocr.ColorKind;
        PlateTypeLabel = ocr.PlateTypeLabel;
    }
}

public sealed class PlateDetectionResult
{
    public required IReadOnlyList<PlateDetection> Detections { get; init; }
    public bool UsedAiModel { get; init; }
    public double InferenceMs { get; init; }
    public string EngineLabel { get; init; } = string.Empty;
}
