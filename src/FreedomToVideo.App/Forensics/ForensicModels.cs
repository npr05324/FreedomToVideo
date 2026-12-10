using System.Windows;
using System.Windows.Media.Imaging;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.Forensics;

public enum LensDistortionPreset
{
    None = 0,
    Dashcam130 = 1,
    Wide150 = 2
}

public sealed record LensDistortionParams(
    LensDistortionPreset Preset = LensDistortionPreset.None,
    double K1 = 0.0,
    double K2 = 0.0)
{
    public bool IsNeutral => Math.Abs(K1) < 1e-4 && Math.Abs(K2) < 1e-4;

    public static LensDistortionParams FromPreset(LensDistortionPreset preset) => preset switch
    {
        LensDistortionPreset.Dashcam130 => new LensDistortionParams(preset, K1: -0.18, K2: 0.03),
        LensDistortionPreset.Wide150 => new LensDistortionParams(preset, K1: -0.32, K2: 0.08),
        _ => new LensDistortionParams(LensDistortionPreset.None, 0.0, 0.0)
    };
}

public sealed record MotionDeblurOptions(
    bool Enabled = false,
    double AngleDegrees = 0.0,
    double LengthPixels = 7.0,
    bool UseWiener = true,
    double NoiseToSignalRatio = 0.02,
    int RichardsonLucyIterations = 10);

public sealed record SampledVideoFrame(
    int Index,
    double TimestampSec,
    BitmapSource Bitmap);

public sealed class MultiFrameStackResult
{
    public required BitmapSource StackedBitmap { get; init; }
    public int AlignedFrameCount { get; init; }
    public bool UsedMedian { get; init; }
    public double AverageShiftPx { get; init; }
    public double ProcessingMs { get; init; }
    public string Summary => LanguageManager.Pick($"연속 {AlignedFrameCount}프레임 {(UsedMedian ? "중앙값" : "평균")} 정합 합성 · 평균 정렬 변위 {AverageShiftPx:0.0}px", $"{AlignedFrameCount} frames aligned and combined ({(UsedMedian ? "median" : "mean")}) · average shift {AverageShiftPx:0.0}px");
}

public sealed class SignalLampAnalysisResult
{
    public IReadOnlyList<double> SampleTimesSec { get; init; } = Array.Empty<double>();
    public IReadOnlyList<double> AmberSeries { get; init; } = Array.Empty<double>();
    public IReadOnlyList<double> RedSeries { get; init; } = Array.Empty<double>();
    public double PeakBlinkHz { get; init; }
    public double BlinkBandPowerRatio { get; init; }
    public bool BlinkDetected { get; init; }
    public double? BrakeOnsetSec { get; init; }
    public double ProcessingMs { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed record LineCrossingSample(
    double TimestampSec,
    Point ContactPoint,
    double SignedDistancePx);

public sealed class LineCrossingResult
{
    public Point LineStart { get; init; }
    public Point LineEnd { get; init; }
    public bool Crossed { get; init; }
    public double? FirstCrossingSec { get; init; }
    public double DwellDurationSec { get; init; }
    public double MaxPenetrationPx { get; init; }
    public IReadOnlyList<LineCrossingSample> Trajectory { get; init; } = Array.Empty<LineCrossingSample>();
    public double ProcessingMs { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public enum TrafficSignalState
{
    Unknown = 0,
    Red,
    Yellow,
    Green
}

public sealed record TrafficLightSample(
    double TimestampSec,
    TrafficSignalState State,
    double RedScore,
    double YellowScore,
    double GreenScore);

public sealed class TrafficLightSyncResult
{
    public IReadOnlyList<TrafficLightSample> Timeline { get; init; } = Array.Empty<TrafficLightSample>();
    public double? RedOnsetSec { get; init; }
    public double? StopLinePassSec { get; init; }
    public double? DeltaAfterRedSec { get; init; }
    public double ProcessingMs { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed class HomographyCalibration
{
    public required Point[] ImagePoints { get; init; }
    public double WorldWidthMeters { get; init; }
    public double WorldLengthMeters { get; init; }
    public required double[] H { get; init; }         // 9 elements (Image -> World meters)
    public required double[] HInverse { get; init; }  // 9 elements (World meters -> Image)
    public double ReprojectionErrorPx { get; init; }
}

public sealed record SpeedMeasurementSample(
    double TimestampSec,
    Point ImagePoint,
    Point WorldPointMeters);

public sealed record SpeedSegmentResult(
    double StartSec,
    double EndSec,
    double DistanceMeters,
    double SpeedKmh,
    double UncertaintyKmh);

public enum MajorViolationPreset
{
    TurnSignalAndBrake = 0,
    CenterLineCrossing,
    SidewalkIntrusion,
    OverTakingSolidLine,
    TrafficLightRedSync,
    RailroadOrFullStop,
    CrosswalkPedestrian,
    SchoolZonePedestrian,
    OpenDoorDeparture,
    CargoDropOff,
    WeavingBehavior
}

public sealed class CrosswalkPedestrianResult
{
    public int PedestrianDetectedFrames { get; init; }
    public int OverlapRiskFrames { get; init; }
    public double? FirstRiskSec { get; init; }
    public double MinDistancePx { get; init; }
    public bool VehicleStoppedBeforeZone { get; init; }
    public IReadOnlyList<double> DistanceSeries { get; init; } = Array.Empty<double>();
    public double ProcessingMs { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed class FullStopCheckResult
{
    public bool StoppedBeforeLine { get; init; }
    public double MinSpeedPxPerSec { get; init; }
    public double StopDurationSec { get; init; }
    public double? PassedLineSec { get; init; }
    public IReadOnlyList<double> SpeedPxPerSecSeries { get; init; } = Array.Empty<double>();
    public double ProcessingMs { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed class CargoDropResult
{
    public bool DropDetected { get; init; }
    public double? FirstDropSec { get; init; }
    public Point? DropCenter { get; init; }
    public double DownwardMotionPx { get; init; }
    public IReadOnlyList<double> MotionEnergySeries { get; init; } = Array.Empty<double>();
    public double ProcessingMs { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed class OpenDoorDepartureResult
{
    public bool RiskDetected { get; init; }
    public double? FirstEventSec { get; init; }
    public double DoorChangeScore { get; init; }
    public double VehicleMotionPx { get; init; }
    public IReadOnlyList<double> DoorDeltaSeries { get; init; } = Array.Empty<double>();
    public double ProcessingMs { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed class WeavingBehaviorResult
{
    public int OscillationCount { get; init; }
    public double PeakToPeakPx { get; init; }
    public bool IrregularWeavingSuspected { get; init; }
    public IReadOnlyList<double> LateralSeries { get; init; } = Array.Empty<double>();
    public double ProcessingMs { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed class HomographyMeasurementResult
{
    public IReadOnlyList<SpeedSegmentResult> Segments { get; init; } = Array.Empty<SpeedSegmentResult>();
    public double TotalDistanceMeters { get; init; }
    public double AverageSpeedKmh { get; init; }
    public double AverageUncertaintyKmh { get; init; }
    public double? DecelerationMps2 { get; init; }
    public double? SpeedLimitKmh { get; init; }
    public double? ExcessOverLimitKmh { get; init; }
    public bool Over20KmhSuspected { get; init; }
    public bool LowerBoundOver20Kmh { get; init; }
    public BitmapSource? BirdEyeBitmap { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed record AudioPeakEvent(
    double TimestampSec,
    string Kind,
    double StrengthDb,
    string Detail);

public sealed class AudioAnalysisResult
{
    public int SampleRate { get; init; }
    public double StartSec { get; init; }
    public double DurationSec { get; init; }
    public IReadOnlyList<double> EnvelopeTimesSec { get; init; } = Array.Empty<double>();
    public IReadOnlyList<double> RmsEnvelope { get; init; } = Array.Empty<double>();
    public IReadOnlyList<AudioPeakEvent> Peaks { get; init; } = Array.Empty<AudioPeakEvent>();
    public double ProcessingMs { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed record TemporalAnomalyFinding(
    double TimestampSec,
    string Category,
    string Severity,
    string Detail);

public sealed class TemporalForensicsResult
{
    public int TotalVideoPackets { get; init; }
    public double ExpectedFrameIntervalMs { get; init; }
    public double MedianGopFrames { get; init; }
    public int PtsDiscontinuityCount { get; init; }
    public int GopAnomalyCount { get; init; }
    public int DuplicateFrameCount { get; init; }
    public int CutJumpCount { get; init; }
    public bool IsTruncatedByLimit { get; init; }
    public bool SsimCheckPerformed { get; init; }
    public double InspectedDurationSec { get; init; }
    public IReadOnlyList<TemporalAnomalyFinding> Findings { get; init; } = Array.Empty<TemporalAnomalyFinding>();
    public double ProcessingMs { get; init; }
    public string Summary { get; init; } = string.Empty;
}

public sealed record AiManipulationFinding(
    double? TimestampSec,
    string Layer,
    string Severity,
    int ScoreImpact,
    string Detail);

public sealed class AiManipulationResult
{
    public int RiskScore { get; init; }
    public string RiskLevel { get; init; } = "낮음";
    public bool C2paDetected { get; init; }
    public bool C2paAiDeclared { get; init; }
    public bool C2paSignatureVerified { get; init; }
    public string C2paSummary { get; init; } = "미검출";
    public int AnalyzedFrameCount { get; init; }
    public string AnalyzedWindowText { get; init; } = "-";
    public bool FaceBoundaryCheckPerformed { get; init; }
    public IReadOnlyList<string> DetectedAiTools { get; init; } = Array.Empty<string>();
    public double SpectralAnomalyScore { get; init; }
    public double NoiseInconsistencyScore { get; init; }
    public double TemporalFlickerScore { get; init; }
    public double FaceBoundaryMismatchScore { get; init; }
    public IReadOnlyList<AiManipulationFinding> Findings { get; init; } = Array.Empty<AiManipulationFinding>();
    public double ProcessingMs { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string OfflineLimitationNote { get; init; } =
        "안내: Google SynthID(비공개 워터마크 키 기반 온라인 검증)는 오프라인 로컬 복호화가 공개되어 있지 않아, C2PA/JUMBF 표준 인증·생성형 AI 도구 메타데이터·주파수/노이즈/시간축/얼굴경계 신호 포렌식 4단계로 참고 판별합니다.";
}

public enum RedactionStyle
{
    Mosaic = 0,
    Blur = 1,
    IrreversibleBlur = 2,
    IrreversibleMosaic = 3,
    SolidMask = 4
}

public enum RedactionBlurStrength
{
    Standard,
    Light,
    Strong
}

public sealed class RedactionRegion
{
    public int Index { get; set; }
    public Int32Rect PixelBox { get; set; }
    public string Label { get; init; } = string.Empty;
    public bool IsAutoDetected { get; init; }
    public RedactionStyle Style { get; set; } = RedactionStyle.IrreversibleBlur;
    public RedactionBlurStrength BlurStrength { get; set; } = RedactionBlurStrength.Standard;
    public bool TrackMotion { get; set; }
    public int ChannelIndex { get; set; }
    public string StyleDisplayName => Style switch
    {
        RedactionStyle.IrreversibleBlur => LanguageManager.Pick("AI 복원 불가 블러", "Unrecoverable blur"),
        RedactionStyle.IrreversibleMosaic => LanguageManager.Pick("비가역 난수 모자이크", "Irreversible random mosaic"),
        RedactionStyle.SolidMask => LanguageManager.Pick("완전 단색 가림", "Solid fill"),
        RedactionStyle.Mosaic => LanguageManager.Pick("모자이크", "Mosaic"),
        RedactionStyle.Blur => LanguageManager.Pick("블러", "Blur"),
        _ => LanguageManager.Pick("AI 복원 불가 블러", "Unrecoverable blur")
    };
    public string DisplayTitle =>
        $"#{Index} {Label} ({PixelBox.Width}×{PixelBox.Height} · {StyleDisplayName}{(TrackMotion ? LanguageManager.Pick(" · 추적", " · tracked") : "")})";
}

public sealed class ForensicSessionBundle
{
    public SignalLampAnalysisResult? LampAnalysis { get; set; }
    public LineCrossingResult? LineCrossing { get; set; }
    public TrafficLightSyncResult? TrafficLightSync { get; set; }
    public CrosswalkPedestrianResult? CrosswalkPedestrian { get; set; }
    public FullStopCheckResult? FullStopCheck { get; set; }
    public CargoDropResult? CargoDrop { get; set; }
    public OpenDoorDepartureResult? OpenDoorDeparture { get; set; }
    public WeavingBehaviorResult? WeavingBehavior { get; set; }
    public HomographyMeasurementResult? SpeedMeasurement { get; set; }
    public AudioAnalysisResult? AudioAnalysis { get; set; }
    public TemporalForensicsResult? TemporalForensics { get; set; }
    public AiManipulationResult? AiManipulation { get; set; }
    public string? PlateSummary { get; set; }
}

public sealed class ForensicReferenceReportRequest
{
    public MediaMetadata? Metadata { get; init; }
    public required string FileName { get; init; }
    public required string FilePath { get; init; }
    public IReadOnlyList<TimelineBookmark> Bookmarks { get; init; } = Array.Empty<TimelineBookmark>();
    public ForensicSessionBundle Session { get; init; } = new();
    public string CaseNumber { get; init; } = string.Empty;
    public string ReviewerName { get; init; } = string.Empty;
    public DateTime? FileStartKst { get; init; }
    public string OperatorNote { get; init; } = string.Empty;
    public bool IncludeMetadata { get; init; } = true;
    public bool IncludeBookmarks { get; init; } = true;
    public bool IncludeViolationSummary { get; init; } = true;
    public bool IncludeSpeedMeasurement { get; init; } = true;
    public bool IncludeAudioSummary { get; init; } = true;
    public bool IncludeTemporalIntegrity { get; init; } = true;
    public bool IncludeAcademicReferences { get; init; } = true;
}
