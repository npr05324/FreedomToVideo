using System.Buffers;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.AI;
using FreedomToVideo.Media;
using FreedomToVideo.Services;

namespace FreedomToVideo.Forensics;

public enum AutoViolationKind
{
    /// <summary>Red (or yellow) signal passed without stopping.</summary>
    SignalViolation,
    /// <summary>Yellow centre line crossed.</summary>
    CenterLineCrossing,
    /// <summary>Pedestrian on/at a crosswalk while the camera car keeps moving.</summary>
    CrosswalkPedestrian,
    /// <summary>Strong impact sound together with a sudden picture jolt.</summary>
    ImpactSuspected,
    /// <summary>On-screen dashcam speed more than 20 km/h over the limit given for the clip.</summary>
    Speeding,
    /// <summary>On-screen speed above 30 km/h where red school-zone pavement keeps appearing.</summary>
    SchoolZoneSpeeding,
    /// <summary>Solid-line lane change, prohibited overtaking, or abrupt cut-in between vehicles.</summary>
    OvertakingViolation,
    /// <summary>Road debris / fallen cargo or unsecured/overloaded truck hazard.</summary>
    CargoHazard,
    /// <summary>Passing through a railroad crossing without stopping (#5).</summary>
    RailroadCrossingViolation,
    /// <summary>Vehicle encroaching onto a sidewalk / curb boundary (#9).</summary>
    SidewalkIntrusion,
    /// <summary>Door opening change coupled with vehicle departure (#10).</summary>
    OpenDoorDeparture,
    /// <summary>Repeated lateral weaving oscillations along the lane (#8 indirect reference only).</summary>
    IrregularWeaving,
    /// <summary>Camera car passes close to a pedestrian in its path inside a school zone without slowing (#11).</summary>
    SchoolZonePedestrian
}

public enum AutoViolationSubject
{
    RecordingVehicle,
    OtherVehicle
}

/// <summary>Points/boxes normalised to 0..1 of the analysed frame so they can be mapped to any capture size.</summary>
public readonly record struct NormalizedRect(double X, double Y, double Width, double Height)
{
    public Int32Rect ToPixels(int frameWidth, int frameHeight)
    {
        int x = Math.Clamp((int)Math.Round(X * frameWidth), 0, Math.Max(0, frameWidth - 4));
        int y = Math.Clamp((int)Math.Round(Y * frameHeight), 0, Math.Max(0, frameHeight - 4));
        int w = Math.Clamp((int)Math.Round(Width * frameWidth), 4, Math.Max(4, frameWidth - x));
        int h = Math.Clamp((int)Math.Round(Height * frameHeight), 4, Math.Max(4, frameHeight - y));
        return new Int32Rect(x, y, w, h);
    }
}

/// <summary>One automatically found "please review this" moment. Never a legal judgement.</summary>
public sealed class AutoViolationEvent : ObservableObject
{
    private string _title = string.Empty;
    private string _detail = string.Empty;
    private ReviewCopy? _localizedDetail;
    public AutoViolationKind Kind { get; init; }
    public AutoViolationSubject Subject { get; init; }
    public long StartMs { get; set; }
    public long EndMs { get; set; }
    /// <summary>Frame the hints below were taken from; jumping here lets the workbench reuse them.</summary>
    public long AnchorMs { get; set; }
    /// <summary>0..1 heuristic score (how many supporting cues agreed).</summary>
    public double Confidence { get; set; }
    public string Title { get => LocalizedTitle?.Current ?? _title; init => _title = value; }
    public string Detail { get => _localizedDetail?.Current ?? _detail; set { _detail = value; _localizedDetail = null; } }
    internal ReviewCopy? LocalizedTitle { get; init; }
    internal ReviewCopy? LocalizedDetail { get => _localizedDetail; init => _localizedDetail = value; }

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(SubjectLabel));
        OnPropertyChanged(nameof(ReviewKindText));
        OnPropertyChanged(nameof(ReviewListLabel));
    }

    public NormalizedRect? SignalBox { get; init; }
    public NormalizedRect? StopLineBox { get; init; }
    public NormalizedRect? VehicleBox { get; init; }
    public NormalizedRect? ComparisonVehicleBox { get; init; }
    public NormalizedRect? CrosswalkBox { get; init; }
    public NormalizedRect? PedestrianBox { get; init; }
    public NormalizedRect? HazardBox { get; init; }
    public NormalizedRect? DoorBox { get; init; }
    public bool HasPossibleSchoolZoneContext { get; init; }
    public (Point Start, Point End)? LineNormalized { get; init; }
    public string TimeText => TimeSpan.FromMilliseconds(AnchorMs).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
    public string ReviewKindText => LanguageManager.Pick($"{KindLabel} 의심", $"Possible {KindLabel.ToLowerInvariant()}");
    public string ReviewListLabel => $"{TimeText} · {ReviewKindText}";
    public string MarkerColorHex
    {
        get
        {
            var (r, g, b) = ColorRgb(Kind);
            return $"#{r:X2}{g:X2}{b:X2}";
        }
    }

    internal static (byte R, byte G, byte B) ColorRgb(AutoViolationKind kind) => kind switch
    {
        AutoViolationKind.SignalViolation => (0xEF, 0x44, 0x44),
        AutoViolationKind.CenterLineCrossing => (0xEA, 0xB3, 0x08),
        AutoViolationKind.CrosswalkPedestrian => (0x10, 0xB9, 0x81),
        AutoViolationKind.Speeding => (0xF9, 0x73, 0x16),
        AutoViolationKind.SchoolZoneSpeeding => (0xEC, 0x48, 0x99),
        AutoViolationKind.OvertakingViolation => (0x06, 0xB6, 0xD4),
        AutoViolationKind.CargoHazard => (0xD9, 0x77, 0x06),
        AutoViolationKind.RailroadCrossingViolation => (0xF4, 0x3F, 0x5E),
        AutoViolationKind.SidewalkIntrusion => (0x8B, 0x5C, 0xF6),
        AutoViolationKind.OpenDoorDeparture => (0x14, 0xB8, 0xA6),
        AutoViolationKind.IrregularWeaving => (0x63, 0x66, 0xF1),
        AutoViolationKind.SchoolZonePedestrian => (0xDB, 0x27, 0x77),
        _ => (0xA7, 0x8B, 0xFA)
    };

    public string KindLabel => KindLabelFor(Kind);

    internal static string KindLabelFor(AutoViolationKind kind) => kind switch
    {
        AutoViolationKind.SignalViolation => LanguageManager.Pick("신호위반", "Red-light violation"),
        AutoViolationKind.CenterLineCrossing => LanguageManager.Pick("중앙선 침범", "Center line crossing"),
        AutoViolationKind.CrosswalkPedestrian => LanguageManager.Pick("횡단보도 보행자", "Crosswalk pedestrian"),
        AutoViolationKind.ImpactSuspected => LanguageManager.Pick("충격·사고", "Impact or crash"),
        AutoViolationKind.Speeding => LanguageManager.Pick("과속", "Speeding"),
        AutoViolationKind.SchoolZoneSpeeding => LanguageManager.Pick("어린이보호구역 과속", "School-zone speeding"),
        AutoViolationKind.OvertakingViolation => LanguageManager.Pick("앞지르기·끼어들기", "Overtaking or cut-in"),
        AutoViolationKind.CargoHazard => LanguageManager.Pick("화물 낙하·적재불량", "Cargo drop or hazard"),
        AutoViolationKind.RailroadCrossingViolation => LanguageManager.Pick("철길건널목 위반", "Railroad crossing"),
        AutoViolationKind.SidewalkIntrusion => LanguageManager.Pick("보도 침범", "Sidewalk intrusion"),
        AutoViolationKind.OpenDoorDeparture => LanguageManager.Pick("개문 발차", "Open-door departure"),
        AutoViolationKind.IrregularWeaving => LanguageManager.Pick("사행 주행(참고)", "Weaving (indirect)"),
        AutoViolationKind.SchoolZonePedestrian => LanguageManager.Pick("어린이보호구역 보행자", "School-zone pedestrian"),
        _ => kind.ToString()
    };

    public string SubjectLabel => Subject == AutoViolationSubject.RecordingVehicle ? LanguageManager.Pick("촬영 차량", "Camera car") : LanguageManager.Pick("다른 차량", "Other vehicle");
}

internal readonly record struct ReviewCopy(string Korean, string English)
{
    public string Current => LanguageManager.Pick(Korean, English);
    public static ReviewCopy operator +(ReviewCopy left, ReviewCopy right) =>
        new(left.Korean + right.Korean, left.English + right.English);
}

/// <summary>Speed the dashcam burned into the picture (GPS km/h), read about once per second.</summary>
public readonly record struct SpeedSample(long TimeMs, int Kmh, SpeedSource Source = SpeedSource.Osd)
{
    public string ReviewText => Source switch
    {
        SpeedSource.Osd => LanguageManager.Pick($"{Kmh} km/h · 화면 표시 읽음", $"{Kmh} km/h · read from screen"),
        SpeedSource.LaneDash => LanguageManager.Pick($"약 {Kmh} km/h · 차선 점선으로 추정", $"about {Kmh} km/h · estimated from lane dashes"),
        _ => LanguageManager.Pick($"약 {Kmh} km/h · 차선 움직임으로 대략 추정", $"about {Kmh} km/h · rough estimate from lane motion")
    };
}

public sealed class AutoViolationScanResult
{
    /// <summary>On-screen speed over time (empty when the video shows no speed or "---km/h").</summary>
    public IReadOnlyList<SpeedSample> SpeedSamples { get; init; } = Array.Empty<SpeedSample>();
    public IReadOnlyList<AutoViolationEvent> Events { get; init; } = Array.Empty<AutoViolationEvent>();
    public int FramesAnalyzed { get; init; }
    public double SampleFps { get; init; }
    public double ProcessingSec { get; init; }
    public bool DetectorAvailable { get; init; }
    /// <summary>Per-frame cues, kept only when requested (test runner / tuning).</summary>
    public IReadOnlyList<AutoScanFrameCue> Cues { get; init; } = Array.Empty<AutoScanFrameCue>();
    /// <summary>Objects seen during the scan, for the object search box (vehicles per track, signs/markings per episode).</summary>
    public IReadOnlyList<ObjectOccurrence> Objects { get; init; } = Array.Empty<ObjectOccurrence>();
}

/// <summary>Compact per-frame summary, exposed for diagnostics.</summary>
public sealed class AutoScanFrameCue
{
    public double TimeSec { get; init; }
    public double Motion { get; init; }
    public bool SceneCut { get; init; }
    public double? LaneBottomX { get; init; }
    public double LaneCoverage { get; init; }
    public string Signal { get; init; } = "-";
    public bool Crosswalk { get; init; }
    public int Pedestrians { get; init; }
    public int Vehicles { get; init; }
    public bool RedSurface { get; init; }
    public bool SchoolZoneMarking { get; init; }
    public int Debris { get; init; }
    /// <summary>Speed read from the dashcam's on-screen text (km/h), when present.</summary>
    public int? SpeedKmh { get; init; }
    /// <summary>Value read from a speed-limit sign in this frame (Korean road model v2 only).</summary>
    public int? SpeedLimitSign { get; init; }
}

public sealed class AutoViolationScanOptions
{
    public int VideoStreamOrdinal { get; init; }
    /// <summary>Frames per second to analyse; 0 = pick from duration.</summary>
    public double SampleFps { get; init; }
    public int AnalysisWidth { get; init; } = 960;
    public bool KeepCues { get; init; }
    /// <summary>Supplies loud audio events once the scan has finished (used for the impact rule).</summary>
    public Func<CancellationToken, Task<IReadOnlyList<LoudAudioEvent>>>? LoudEventsProvider { get; init; }
    public double MinConfidence { get; init; } = 0.35;
    /// <summary>
    /// Speed limit of the road in the clip (km/h), when the user knows it. Enables the "more than 20 km/h over"
    /// rule on the dashcam's on-screen speed. Null = only the school-zone rule runs.
    /// </summary>
    public int? SpeedLimitKmh { get; init; }
    /// <summary>Estimate speed from lane lines when the video shows no speed (extra decoding pass).</summary>
    public bool EstimateSpeedFromLanes { get; init; } = true;
    /// <summary>Source frame rate (the lane pass decodes at this rate, up to 30 fps); 0 = assume 30.</summary>
    public double SourceFps { get; init; }
    /// <summary>Horizontal field of view of the camera in degrees for lane speed; 0 = typical dashcam (120°).</summary>
    public double CameraHfovDeg { get; init; }
    /// <summary>Re-examine short-lived candidates at a higher frame rate (better timing, fewer false alarms).</summary>
    public bool RefineCandidates { get; init; } = !string.Equals(Environment.GetEnvironmentVariable("FTV_SCAN_REFINE"), "0", StringComparison.Ordinal);
}

/// <summary>
/// Hands-free scan of a whole road video for moments worth reviewing, tuned for Korean roads:
/// horizontal vehicle signals (vertical heads are pedestrian signals and are ignored), yellow
/// centre lines on the left of a right-hand-traffic lane, white/yellow zebra crosswalks and
/// red "school zone" pavement. Decodes a low-rate BGRA stream with the bundled ffmpeg, runs the
/// offline YOLOX-Nano detector per frame and applies explainable rules over the timeline.
/// </summary>
public readonly record struct ScanTimeEstimate(
    double SampleFps,
    int EstimatedFrames,
    double MinSeconds,
    double MaxSeconds,
    bool UsesHardwareAcceleration,
    string HardwareSummary);

public static class AutoViolationScanService
{
    private const double MovingMotion = 3.2;
    private const double SceneCutMotion = 48;
    private const double LaneRefY = 0.92;
    private static double _observedSecPerFrame;

    /// <summary>Estimates wall-clock duration before opening/scanning a clip using the target FPS and AI hardware.</summary>
    public static ScanTimeEstimate EstimateScanDuration(long durationMs, double requestedFps = 0)
    {
        double durationSec = Math.Max(1.0, durationMs / 1000.0);
        double fps = requestedFps > 0
            ? requestedFps
            : durationSec <= 300 ? 3.0 : durationSec <= 1800 ? 2.0 : 1.5;
        int estFrames = Math.Max(1, (int)Math.Ceiling(durationSec * fps));

        HardwareProbeSnapshot snap = AiAcceleratorService.Instance.GetHardwareSnapshot();
        AiAccelerationMode mode = AiAcceleratorService.Instance.Mode;
        bool hw = mode != AiAccelerationMode.CpuOnly && !AiAcceleratorService.Instance.IsDirectMlRuntimeFailed && snap.SupportsDirectMl;

        double observed = Volatile.Read(ref _observedSecPerFrame);
        double rate = observed > 0 ? observed : (hw ? 0.17 : 0.65);
        double overheadSec = (hw ? 3.0 : 2.0) + Math.Min(12.0, durationSec * 0.015);
        double center = estFrames * rate + overheadSec;
        double minSec = Math.Max(3.0, Math.Round(center * 0.80));
        double maxSec = Math.Max(minSec + 3.0, Math.Round(center * 1.35));
        string hwSummary = hw
            ? LanguageManager.Pick($"GPU/NPU 가속 ({snap.DeviceSummaryText})", $"GPU/NPU acceleration ({snap.DeviceSummaryText})")
            : LanguageManager.Pick("CPU 추론", "CPU inference");
        return new ScanTimeEstimate(fps, estFrames, minSec, maxSec, hw, hwSummary);
    }

    public static string FormatEstimatedRange(ScanTimeEstimate estimate)
    {
        static string FormatSpan(double sec, bool ko)
        {
            int s = Math.Max(1, (int)Math.Round(sec));
            int m = s / 60;
            int rem = s % 60;
            if (m <= 0) return ko ? $"{s}초" : $"{s}s";
            if (rem == 0) return ko ? $"{m}분" : $"{m}m";
            return ko ? $"{m}분 {rem}초" : $"{m}m {rem}s";
        }
        bool ko = LanguageManager.Instance.IsKorean;
        string lo = FormatSpan(estimate.MinSeconds, ko);
        string hi = FormatSpan(estimate.MaxSeconds, ko);
        return ko ? $"약 {lo}~{hi}" : $"about {lo}–{hi}";
    }

    public static async Task<AutoViolationScanResult> ScanAsync(
        string videoPath,
        long durationMs,
        int sourceWidth,
        int sourceHeight,
        AutoViolationScanOptions? options = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        options ??= new AutoViolationScanOptions();
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return new AutoViolationScanResult();

        string ffmpeg = AppPaths.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg executable not found.");
        double durationSec = Math.Max(1, durationMs / 1000.0);
        double fps = options.SampleFps > 0
            ? options.SampleFps
            : durationSec <= 300 ? 3.0 : durationSec <= 1800 ? 2.0 : 1.5;

        int w = Math.Max(160, options.AnalysisWidth) & ~1;
        double aspect = sourceWidth > 0 && sourceHeight > 0 ? sourceHeight / (double)sourceWidth : 9.0 / 16.0;
        int h = Math.Max(90, (int)Math.Round(w * aspect)) & ~1;
        int frameBytes = w * h * 4;

        // The Korean-road model (if installed) replaces the COCO detector and the lit-lamp heuristics.
        bool koreanModel = KoreanRoadDetectorService.Instance.IsReady;
        using var models = new ScanModels();
        bool detectorReady = koreanModel || RoadObjectDetectorService.Instance.IsReady || models.Any;
        var sw = Stopwatch.StartNew();
        // One monotonic bar across the main pass, the lane-speed pass and the candidate re-check.
        var reportedBox = new StrongBox<double>(0);
        void Report(double v)
        {
            double prev;
            do
            {
                prev = Volatile.Read(ref reportedBox.Value);
                if (v <= prev) return;
            } while (Interlocked.CompareExchange(ref reportedBox.Value, v, prev) != prev);
            progress?.Report(v);
        }
        List<FrameObs> frames = await AnalyzeFramesAsync(ffmpeg, videoPath, options.VideoStreamOrdinal, fps, w, h,
            startSec: 0, lengthSec: null, models, readOsd: true,
            t => Report(Math.Clamp(t / durationSec * MainPassShare, 0, MainPassShare)), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // Speed: the dashcam's on-screen GPS speed when it shows one, otherwise lane-line estimation.
        List<SpeedSample> speeds = SpeedSamplesOf(frames).Select(s => new SpeedSample(Ms(s.T), s.V)).ToList();
        if (speeds.Count < durationSec * 0.3 && options.EstimateSpeedFromLanes)
        {
            try
            {
                var laneProgress = progress is null ? null
                    : new Progress<double>(p => Report(MainPassShare + (LaneSpeedShareEnd - MainPassShare) * p));
                IReadOnlyList<SpeedSample> lane = await LaneSpeedEstimator.EstimateAsync(
                    videoPath, options.VideoStreamOrdinal, sourceWidth, sourceHeight, options.SourceFps, durationSec,
                    options.CameraHfovDeg, t => RoadHintAt(frames, t), t => MovingAt(frames, t), laneProgress, ct).ConfigureAwait(false);
                if (lane.Count > speeds.Count) speeds = lane.ToList();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLog.Warn("Auto scan: lane speed estimation failed: " + ex.Message); }
        }

        var events = FindFrameEvents(frames, fps);
        events.AddRange(FindSpeedingEvents(frames, speeds, options.SpeedLimitKmh));

        if (options.LoudEventsProvider is not null)
        {
            try
            {
                IReadOnlyList<LoudAudioEvent> loud = await options.LoudEventsProvider(ct).ConfigureAwait(false);
                events.AddRange(FindImpactEvents(frames, loud));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLog.Warn("Auto scan: loud events unavailable: " + ex.Message); }
        }

        List<AutoViolationEvent> candidates = MergeEvents(events);
        if (options.RefineCandidates && candidates.Any(e => IsRefinable(e.Kind)))
        {
            // The second look goes from wherever the bar is now to the end, so it never appears frozen.
            double from = Volatile.Read(ref reportedBox.Value);
            candidates = MergeEvents(await RefineCandidatesAsync(ffmpeg, videoPath, options, candidates, durationSec,
                options.SourceFps, w, h, models, f => Report(from + (0.99 - from) * f), ct).ConfigureAwait(false));
        }
        List<AutoViolationEvent> merged = candidates
            .Where(e => e.Confidence >= options.MinConfidence)
            .Where(e => e.Kind != AutoViolationKind.SidewalkIntrusion || HasOrdinaryRoadContext(frames, e.AnchorMs / 1000.0))
            .OrderBy(e => e.StartMs)
            .ToList();
        sw.Stop();
        if (frames.Count >= 15)
            Volatile.Write(ref _observedSecPerFrame, Math.Clamp(sw.Elapsed.TotalSeconds / frames.Count, 0.03, 2.5));
        progress?.Report(1.0);

        return new AutoViolationScanResult
        {
            Events = merged,
            FramesAnalyzed = frames.Count,
            SampleFps = fps,
            ProcessingSec = sw.Elapsed.TotalSeconds,
            DetectorAvailable = detectorReady,
            Cues = options.KeepCues ? frames.Select(f => f.ToCue()).ToList() : Array.Empty<AutoScanFrameCue>(),
            SpeedSamples = speeds,
            Objects = BuildObjectIndexSafe(frames)
        };
    }

    /// <summary>Searchable objects from the main pass (reuses its detections; never fails the scan).</summary>
    private static IReadOnlyList<ObjectOccurrence> BuildObjectIndexSafe(List<FrameObs> frames)
    {
        try
        {
            return ObjectSearchService.BuildIndex(frames, BuildVehicleTracks(frames));
        }
        catch (Exception ex)
        {
            AppLog.Warn("Auto scan: object index failed: " + ex.Message);
            return Array.Empty<ObjectOccurrence>();
        }
    }

    /// <summary>Optional road models, loaded once per scan and shared by the main and refinement passes.</summary>
    private sealed class ScanModels : IDisposable
    {
        public readonly RoadSceneDetector? Scene;
        public readonly RoadDebrisDetector? Debris;
        public readonly RoadLandmarkDetector? Landmark;
        public readonly CargoHazardDetector? Cargo;
        public bool SceneFailed, DebrisFailed, LandmarkFailed, CargoFailed;

        public ScanModels()
        {
            Scene = File.Exists(AppPaths.KoreanRoadSceneModelPath) ? new RoadSceneDetector(AppPaths.KoreanRoadSceneModelPath) : null;
            Debris = File.Exists(AppPaths.KoreanRoadDebrisModelPath) ? new RoadDebrisDetector(AppPaths.KoreanRoadDebrisModelPath) : null;
            Landmark = File.Exists(AppPaths.KoreanRoadLandmarkModelPath) ? new RoadLandmarkDetector(AppPaths.KoreanRoadLandmarkModelPath) : null;
            Cargo = File.Exists(AppPaths.KoreanCargoHazardModelPath) ? new CargoHazardDetector(AppPaths.KoreanCargoHazardModelPath) : null;
        }

        public bool Any => Scene is not null || Debris is not null || Landmark is not null || Cargo is not null;

        public void Dispose()
        {
            Scene?.Dispose();
            Debris?.Dispose();
            Landmark?.Dispose();
            Cargo?.Dispose();
        }
    }

    /// <summary>
    /// Decodes <paramref name="lengthSec"/> seconds from <paramref name="startSec"/> (whole file when null) at
    /// <paramref name="fps"/> and analyses every sample. Sample times are absolute (seconds from the file start).
    /// </summary>
    private static async Task<List<FrameObs>> AnalyzeFramesAsync(string ffmpeg, string videoPath, int streamOrdinal,
        double fps, int w, int h, double startSec, double? lengthSec, ScanModels models, bool readOsd,
        Action<double>? reportTime, CancellationToken ct)
    {
        var frames = new List<FrameObs>();
        int frameBytes = w * h * 4;
        bool koreanModel = KoreanRoadDetectorService.Instance.IsReady;
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false
        };
        string localInput = AppPaths.ToSafeLocalFileInput(videoPath);
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-protocol_whitelist", "file,pipe" };
        if (startSec > 0) args.AddRange(new[] { "-ss", startSec.ToString("0.###", CultureInfo.InvariantCulture) });
        args.AddRange(new[] { "-i", localInput });
        if (lengthSec is double len) args.AddRange(new[] { "-t", len.ToString("0.###", CultureInfo.InvariantCulture) });
        args.AddRange(new[]
        {
            "-map", $"0:v:{streamOrdinal}", "-an", "-sn",
            "-vf", $"fps={fps.ToString("0.###", CultureInfo.InvariantCulture)},scale={w}:{h}:flags=bilinear",
            "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1"
        });
        foreach (string a in args) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        var decodeErrors = new Queue<string>(6);
        proc.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            string line = e.Data.Replace(localInput, "<video>", StringComparison.OrdinalIgnoreCase)
                .Replace(videoPath, "<video>", StringComparison.OrdinalIgnoreCase);
            if (decodeErrors.Count == 6) decodeErrors.Dequeue();
            decodeErrors.Enqueue(line.Length > 300 ? line[..300] : line);
        };
        if (!proc.Start()) throw new InvalidOperationException("ffmpeg could not be started.");
        try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* ignore */ }
        proc.BeginErrorReadLine();

        using CancellationTokenRegistration reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
        });

        var osd = readOsd ? new OsdSpeedTracker(fps) : null;
        Channel<(FrameObs Obs, int FrameIndex, byte[]? PooledFrame)>? osdChannel = osd is null
            ? null
            : Channel.CreateBounded<(FrameObs Obs, int FrameIndex, byte[]? PooledFrame)>(
                new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        Task? osdWorkerTask = osd is null || osdChannel is null
            ? null
            : Task.Run(async () =>
            {
                await foreach (var item in osdChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    try
                    {
                        item.Obs.SpeedKmh = osd.Read(item.PooledFrame, w, h, item.FrameIndex);
                    }
                    finally
                    {
                        if (item.PooledFrame is not null)
                            ArrayPool<byte>.Shared.Return(item.PooledFrame);
                    }
                }
            }, ct);

        try
        {
            Stream stdout = proc.StandardOutput.BaseStream;
            byte[] buffer = new byte[frameBytes];
            byte[] nextBuffer = new byte[frameBytes];
            float[]? prevGrid = null;
            // Motion thresholds are calibrated for samples ~1/3 s apart: compare against the grid that far back.
            int motionLag = Math.Max(1, (int)Math.Round(fps / 3.0));
            var gridHistory = new Queue<float[]>(motionLag + 1);
            int index = 0;
            var profile = ScanProfile.Enabled ? new ScanProfile() : null;
            bool hasFrame = await ReadExactAsync(stdout, nextBuffer, ct).ConfigureAwait(false);
            while (hasFrame)
            {
                if (profile is not null) profile.Lap("other");
                ct.ThrowIfCancellationRequested();
                (buffer, nextBuffer) = (nextBuffer, buffer);
                double t = startSec + index / fps;
                int osdFrame = index;
                index++;

                // Overlap next-frame decode and run all available road/marking/object models as one parallel wave.
                Task<bool> nextReadTask = ReadExactAsync(stdout, nextBuffer, ct);
                using var auxiliaryInput = new YoloxTinyOnnxHelper.FrameInput(buffer, w, h);
                RoadSceneDetector.RoadSceneLogits? sceneLogits = null;
                Task<IReadOnlyList<KoreanRoadDetection>>? krTask = null;
                Task<IReadOnlyList<RoadObjectDetection>>? cocoTask = null;
                Task<RoadSceneDetector.RoadSceneLogits?>? sceneLogitsTask = models.Scene is { } sceneModel && !models.SceneFailed
                    ? Task.Run(() => sceneModel.InferLogits(buffer, w, h), ct) : null;
                Task<IReadOnlyList<RoadLandmarkDetection>>? landmarkTask = models.Landmark is { } landmark && !models.LandmarkFailed
                    ? Task.Run(() => landmark.Detect(auxiliaryInput, 0.35f), ct) : null;
                Task<IReadOnlyList<RoadDebrisDetection>>? debrisTask = models.Debris is { } debris && !models.DebrisFailed
                    ? Task.Run(() => debris.Detect(auxiliaryInput, 0.42f), ct) : null;
                Task<IReadOnlyList<CargoHazardDetection>>? cargoTask = models.Cargo is { } cargo && !models.CargoFailed
                    ? Task.Run(() => cargo.Detect(auxiliaryInput, 0.45f), ct) : null;
                try
                {
                    if (koreanModel)
                    {
                        krTask = Task.Run(() => KoreanRoadDetectorService.Instance.Detect(buffer, w, h, 0.35f, ModelSignalConfidence), ct);
                    }
                    else if (RoadObjectDetectorService.Instance.IsReady)
                    {
                        BitmapSource bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buffer, w * 4);
                        bmp.Freeze();
                        cocoTask = RoadObjectDetectorService.Instance.DetectTrafficObjectsAsync(bmp, 0.30f, ct);
                    }

                    // Overlap coarse motion/shift grid computation while GPU/CPU inference runs.
                    float[] prebuiltGrid = BuildLumaGrid(buffer, w, h, out int prebuiltGw, out int prebuiltGh);

                    IReadOnlyList<RoadObjectDetection> dets = Array.Empty<RoadObjectDetection>();
                    IReadOnlyList<KoreanRoadDetection>? kr = null;
                    if (krTask is not null)
                    {
                        kr = await krTask.ConfigureAwait(false);
                        dets = ToGeneralDetections(kr);
                    }
                    else if (cocoTask is not null)
                    {
                        dets = await cocoTask.ConfigureAwait(false);
                    }

                    float[]? motionRef = gridHistory.Count >= motionLag ? gridHistory.Peek() : gridHistory.LastOrDefault();
                    FrameObs obs = AnalyzeFrame(buffer, w, h, t, dets, kr, motionRef, ref prevGrid, prebuiltGrid, prebuiltGw, prebuiltGh);
                    gridHistory.Enqueue(prevGrid!);
                    while (gridHistory.Count > motionLag) gridHistory.Dequeue();
                    if (profile is not null) profile.Lap("decode+detector+rules");

                    if (!obs.SceneCut)
                    {
                        var lane = obs.Lane;
                        (Point, Point)? laneSegment = lane is null ? null :
                            (new Point(lane.XAt(lane.TopY), lane.TopY), new Point(lane.BottomX, LaneRefY));
                        try
                        {
                            await Task.WhenAll(new Task?[] { sceneLogitsTask, landmarkTask, debrisTask, cargoTask }.OfType<Task>()).ConfigureAwait(false);
                        }
                        catch (Exception) when (!ct.IsCancellationRequested)
                        {
                            // Each failure is handled below, per model.
                        }
                        ct.ThrowIfCancellationRequested();
                        if (profile is not null) profile.Lap("aux models (parallel)");

                        if (sceneLogitsTask is not null)
                        {
                            try
                            {
                                sceneLogits = sceneLogitsTask.GetAwaiter().GetResult();
                                if (sceneLogits is not null)
                                {
                                    RoadSceneGeometry geometry = sceneLogits.Decode(laneSegment);
                                    obs.StopLine = geometry.StopLine;
                                    obs.SolidWhiteLane = geometry.SolidWhiteLane;
                                    if (obs.Lane is null && geometry.YellowCenterLine is { } yellowLine)
                                        obs.Lane = LaneFromSegment(yellowLine, geometry.YellowLaneDashed);
                                    else if (lane is not null)
                                        lane.ModelDashed = geometry.YellowLaneDashed;
                                    if (geometry.Crosswalk is Rect crosswalk)
                                        obs.Crosswalk ??= new CrosswalkObs
                                        {
                                            Top = crosswalk.Top, Bottom = crosswalk.Bottom,
                                            Left = crosswalk.Left, Right = crosswalk.Right
                                        };
                                }
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                models.SceneFailed = true;
                                AppLog.Warn($"Road-marking model unavailable for this scan ({ex.GetType().Name}).");
                            }
                        }

                        if (landmarkTask is not null)
                        {
                            try
                            {
                                ApplyLandmarkDetections(obs, landmarkTask.GetAwaiter().GetResult(), w, h);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                models.LandmarkFailed = true;
                                AppLog.Warn($"Road-landmark model unavailable for this scan ({ex.GetType().Name}).");
                            }
                        }

                        if (debrisTask is not null)
                        {
                            try
                            {
                                ApplyDebrisDetections(obs, debrisTask.GetAwaiter().GetResult(), w, h);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                models.DebrisFailed = true;
                                AppLog.Warn($"Road-debris model unavailable for this scan ({ex.GetType().Name}).");
                            }
                        }

                        if (cargoTask is not null)
                        {
                            try
                            {
                                foreach (CargoHazardDetection ch in cargoTask.GetAwaiter().GetResult())
                                    obs.CargoHazards.Add((ToNormalized(ch.PixelBox, w, h), ch.Class));
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                models.CargoFailed = true;
                                AppLog.Warn($"Cargo-hazard model unavailable for this scan ({ex.GetType().Name}).");
                            }
                        }

                        DetectRailroadCrossing(buffer, w, h, obs, obs.ExcludeBoxes);
                        DetectSidewalkBoundary(buffer, w, h, obs, obs.ExcludeBoxes);
                    }

                    if (kr is not null) ReadSpeedSign(buffer, w, h, kr, obs);
                    if (osdChannel is not null && osd is not null && osdFrame % osd.Interval == 0 && !osd.IsSearchExhausted)
                    {
                        byte[] pooled = ArrayPool<byte>.Shared.Rent(frameBytes);
                        Buffer.BlockCopy(buffer, 0, pooled, 0, frameBytes);
                        try
                        {
                            await osdChannel.Writer.WriteAsync((obs, osdFrame, pooled), ct).ConfigureAwait(false);
                        }
                        catch
                        {
                            ArrayPool<byte>.Shared.Return(pooled);
                            throw;
                        }
                    }
                    if (profile is not null) profile.Lap("rules+osd");
                    frames.Add(obs);
                    reportTime?.Invoke(t);
                }
                finally
                {
                    foreach (Task? tsk in new Task?[] { krTask, cocoTask, landmarkTask, debrisTask, cargoTask })
                    {
                        if (tsk is not null && !tsk.IsCompleted)
                        {
                            try { await tsk.ConfigureAwait(false); } catch { /* handled or cancelling */ }
                        }
                    }
                    if (sceneLogits is not null)
                    {
                        sceneLogits.Dispose();
                    }
                    else if (sceneLogitsTask is not null)
                    {
                        try { (await sceneLogitsTask.ConfigureAwait(false))?.Dispose(); } catch { /* handled or cancelling */ }
                    }
                }
                hasFrame = await nextReadTask.ConfigureAwait(false);
            }

            if (osdChannel is not null && osdWorkerTask is not null)
            {
                osdChannel.Writer.TryComplete();
                await osdWorkerTask.ConfigureAwait(false);
                if (osd is not null)
                {
                    int? lastSpeed = null;
                    int lastHitFrame = -1;
                    for (int fi = 0; fi < frames.Count; fi++)
                    {
                        if (fi % osd.Interval == 0)
                        {
                            lastSpeed = frames[fi].SpeedKmh;
                            if (lastSpeed is not null) lastHitFrame = fi;
                        }
                        else if (lastSpeed is not null && fi - lastHitFrame <= osd.Interval * 2)
                        {
                            frames[fi].SpeedKmh = lastSpeed;
                        }
                    }
                }
            }

            profile?.Report(index, startSec, lengthSec);
            // EOF also occurs when FFmpeg rejects the input or stops partway through decoding.
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (proc.ExitCode != 0)
            {
                string diagnostic = string.Join(" | ", decodeErrors);
                throw new InvalidDataException(
                    $"Automatic scan decoder failed (FFmpeg exit {proc.ExitCode}, stream {streamOrdinal}, " +
                    $"frames {frames.Count}): {diagnostic}");
            }
        }
        finally
        {
            if (osdChannel is not null)
            {
                osdChannel.Writer.TryComplete();
                while (osdChannel.Reader.TryRead(out var leftover))
                {
                    if (leftover.PooledFrame is not null)
                        ArrayPool<byte>.Shared.Return(leftover.PooledFrame);
                }
            }
            if (osdWorkerTask is not null)
            {
                try { await osdWorkerTask.ConfigureAwait(false); } catch { /* ignore */ }
            }
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
        }
        return frames;
    }

    /// <summary>Per-stage wall time of the frame loop, printed when FTV_SCAN_PROFILE=1 (diagnostics only).</summary>
    private sealed class ScanProfile
    {
        internal static readonly bool Enabled = Environment.GetEnvironmentVariable("FTV_SCAN_PROFILE") == "1";
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private readonly Dictionary<string, double> _ms = new();

        public void Lap(string stage)
        {
            _ms[stage] = _ms.GetValueOrDefault(stage) + _sw.Elapsed.TotalMilliseconds;
            _sw.Restart();
        }

        public void Report(int frames, double startSec, double? lengthSec)
        {
            if (frames == 0) return;
            string parts = string.Join(", ", _ms.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value / frames:0.0}"));
            Console.WriteLine($"[scan profile] {frames} frames from {startSec:0.#}s{(lengthSec is double l ? $" (+{l:0.#}s)" : "")}: ms/frame {parts}");
        }
    }

    /// <summary>All picture-based finders (everything except speed and audio).</summary>
    private static List<AutoViolationEvent> FindFrameEvents(List<FrameObs> frames, double fps)
    {
        var tracks = BuildVehicleTracks(frames);
        var events = new List<AutoViolationEvent>();
        events.AddRange(FindSignalViolations(frames, fps));
        events.AddRange(FindEgoCenterLineCrossings(frames));
        events.AddRange(FindOtherVehicleCenterLineCrossings(frames, tracks));
        events.AddRange(FindOvertakingEvents(frames, tracks));
        events.AddRange(FindCrosswalkPedestrianEvents(frames, tracks));
        events.AddRange(FindRailroadCrossingEvents(frames, tracks));
        events.AddRange(FindSidewalkIntrusionEvents(frames, tracks));
        events.AddRange(FindOpenDoorDepartureEvents(frames, tracks));
        events.AddRange(FindIrregularWeavingEvents(frames, tracks));
        events.AddRange(FindOtherVehicleRedLightEvents(frames, tracks));
        events.AddRange(FindEgoSolidLineChangeEvents(frames));
        events.AddRange(FindEgoWeavingEvents(frames));
        events.AddRange(FindSchoolZonePedestrianEvents(frames));
        events.AddRange(FindCargoHazardEvents(frames, tracks));
        return events;
    }

    /// <summary>Kinds whose decisive moment is short, so a denser second look improves both the decision and its time.</summary>
    internal static bool IsRefinable(AutoViolationKind kind) => kind is
        AutoViolationKind.SignalViolation or AutoViolationKind.CenterLineCrossing or AutoViolationKind.OvertakingViolation or
        AutoViolationKind.CrosswalkPedestrian or AutoViolationKind.RailroadCrossingViolation or
        AutoViolationKind.SidewalkIntrusion or AutoViolationKind.OpenDoorDeparture;

    /// <summary>Sample rate of the refinement pass.</summary>
    internal const double RefineFps = 8.0;
    /// <summary>Seconds of context decoded before and after a candidate.</summary>
    private const double RefinePadSec = 2.5;
    /// <summary>Upper bound of decoded refinement seconds per scan (keeps long videos with many candidates bounded).</summary>
    private const double RefineBudgetSec = 240;
    /// <summary>Confidence multiplier for candidates the denser pass could not reproduce.</summary>
    internal const double RefineMissFactor = 0.55;

    /// <summary>
    /// Second look at short-lived candidates: decodes a few seconds around each at <see cref="RefineFps"/>, reruns the
    /// finders there and keeps the dense result (better timing and boxes). Candidates the dense pass does not reproduce
    /// lose confidence instead of disappearing, so a weak but real case can still pass the threshold.
    /// </summary>
    private static async Task<List<AutoViolationEvent>> RefineCandidatesAsync(string ffmpeg, string videoPath,
        AutoViolationScanOptions options, List<AutoViolationEvent> candidates, double durationSec, double sourceFps,
        int w, int h, ScanModels models, Action<double>? reportFraction, CancellationToken ct)
    {
        double fps2 = sourceFps > 0 ? Math.Min(RefineFps, sourceFps) : RefineFps;
        var result = new List<AutoViolationEvent>(candidates.Count);
        double budget = RefineBudgetSec;
        var refined = new Dictionary<AutoViolationEvent, AutoViolationEvent?>();
        // Highest confidence first so the budget goes to the candidates that matter most.
        var plan = new List<(AutoViolationEvent Ev, double Start, double Len)>();
        foreach (AutoViolationEvent ev in candidates.Where(e => IsRefinable(e.Kind)).OrderByDescending(e => e.Confidence))
        {
            double start = Math.Max(0, ev.StartMs / 1000.0 - RefinePadSec);
            double end = Math.Min(durationSec, ev.EndMs / 1000.0 + RefinePadSec);
            double len = end - start;
            if (len <= 0.5 || len > budget) continue;
            budget -= len;
            plan.Add((ev, start, len));
        }
        double total = Math.Max(1e-6, plan.Sum(p => p.Len)), done = 0;
        foreach (var (ev, start, len) in plan)
        {
            List<FrameObs> dense;
            double doneBefore = done;
            try
            {
                dense = await AnalyzeFramesAsync(ffmpeg, videoPath, options.VideoStreamOrdinal, fps2, w, h,
                    start, len, models, readOsd: false,
                    t => reportFraction?.Invoke(Math.Clamp((doneBefore + t - start) / total, 0, 1)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Warn("Auto scan: refinement pass skipped: " + ex.Message);
                continue;
            }
            finally
            {
                done += len;
                reportFraction?.Invoke(Math.Clamp(done / total, 0, 1));
            }
            AutoViolationEvent? match = FindFrameEvents(dense, fps2)
                .Where(d => d.Kind == ev.Kind && d.EndMs >= ev.StartMs - 1000 && d.StartMs <= ev.EndMs + 1000)
                .MaxBy(d => d.Confidence);
            refined[ev] = match;
        }

        foreach (AutoViolationEvent ev in candidates)
        {
            if (!refined.TryGetValue(ev, out AutoViolationEvent? match))
            {
                result.Add(ev);
                continue;
            }
            if (match is null)
            {
                ev.Confidence *= RefineMissFactor;
                result.Add(ev);
            }
            else
            {
                // Denser sampling adds frame-count bonuses inside the finders, so keep the main pass score:
                // the second look only confirms and sharpens timing and boxes.
                match.Confidence = ev.Confidence;
                result.Add(match);
            }
        }
        return result;
    }

    /// <summary>Share of the progress bar used by the main pass (the lane-speed pass, if needed, takes the rest).</summary>
    private const double MainPassShare = 0.8;
    /// <summary>End of the lane-speed share; the candidate re-check uses whatever remains up to 99 %.</summary>
    private const double LaneSpeedShareEnd = 0.9;

    /// <summary>+1 ordinary road (vehicle signals or crosswalks within 30 s), -1 expressway (a confirmed 90+ limit
    /// sign in the last 5 minutes), 0 unknown.</summary>
    private static int RoadHintAt(List<FrameObs> f, double t)
    {
        if (f.Any(o => o.SpeedLimitSign is >= 90 && o.T <= t && o.T >= t - 300)) return -1;
        if (f.Any(o => Math.Abs(o.T - t) <= 30 && (o.Signal is not null || o.Crosswalk is not null))) return 1;
        return 0;
    }

    /// <summary>
    /// Sidewalks exist on ordinary roads, which show vehicle signals, crosswalks or pedestrians within about fifteen seconds.
    /// Expressway guard rails and bright concrete shoulders look like curbs to the boundary detector, so
    /// sidewalk-intrusion candidates without such context are not raised.
    /// </summary>
    internal static bool HasOrdinaryRoadContext(List<FrameObs> f, double t, double windowSec = 15) =>
        f.Any(o => Math.Abs(o.T - t) <= windowSec && (o.Signal is not null || o.Crosswalk is not null || o.Pedestrians.Count > 0));

    private static bool? MovingAt(List<FrameObs> f, double t)
    {
        int n = 0, m = 0;
        foreach (FrameObs o in f)
        {
            if (Math.Abs(o.T - t) > 2 || o.SceneCut) continue;
            n++;
            if (o.Moving) m++;
        }
        if (n < 3) return null;
        return m >= n * 0.7 ? true : m <= n * 0.3 ? false : null;
    }

    /// <summary>
    /// Reads the dashcam's burned-in speed about once per second. The first seconds search every OSD strip;
    /// after a hit only that strip is read. Videos without a speed OSD stop being searched after ~12 s; the full
    /// search is the expensive part (every strip, both polarities), so it runs on a widening schedule.
    /// </summary>
    private sealed class OsdSpeedTracker
    {
        // Seconds (relative to the search start) at which a full search runs: 7 searches cover the first 12 s.
        private static readonly int[] SearchOffsets = { 0, 1, 2, 3, 5, 8, 12 };
        private readonly int _every;
        private int _strip = -1;
        private bool _invert;
        private int _chunkX = -1;
        private int _searchStartSec;
        private int _searchStep;
        private int _misses;
        private int? _last;
        private int _lastFrame = -1;
        private bool _searchExhausted;

        public int Interval => _every;
        public bool IsSearchExhausted => Volatile.Read(ref _searchExhausted);

        public OsdSpeedTracker(double fps) => _every = Math.Max(1, (int)Math.Round(fps));

        public int? Read(byte[]? bgra, int w, int h, int frameIndex)
        {
            if (frameIndex % _every != 0)
                return _last is not null && frameIndex - _lastFrame <= _every * 2 ? _last : null;
            if (bgra is null) return null;
            if (_strip < 0)
            {
                if (_searchStep >= SearchOffsets.Length) return null;
                int sec = frameIndex / _every;
                if (sec < _searchStartSec + SearchOffsets[_searchStep]) return null;
                _searchStep++;
            }
            KoreanPlateOcrService.OsdSpeedRead r;
            int hitChunkX;
            try
            {
                r = _strip >= 0
                    ? KoreanPlateOcrService.Instance.ReadOsdSpeed(bgra, w, h, _strip, _invert, _chunkX, out hitChunkX)
                    : KoreanPlateOcrService.Instance.ReadOsdSpeed(bgra, w, h, -1, null, -1, out hitChunkX);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Auto scan: OSD speed read failed: " + ex.Message);
                _searchStep = SearchOffsets.Length;
                _strip = -1;
                _chunkX = -1;
                Volatile.Write(ref _searchExhausted, true);
                return null;
            }
            if (!r.Found)
            {
                // Lost the lock for a while (bright sky behind the text, ...): search again a few times.
                if (_strip >= 0 && ++_misses >= 8)
                {
                    _strip = -1; _misses = 0; _chunkX = -1;
                    _searchStartSec = frameIndex / _every; _searchStep = 1;   // offsets 1,2,3,5,8,12 from now
                }
                if (_strip < 0 && _searchStep >= SearchOffsets.Length)
                    Volatile.Write(ref _searchExhausted, true);
                _last = null;
                return null;
            }
            _strip = r.StripIndex; _invert = r.Inverted; _chunkX = hitChunkX; _misses = 0;
            _last = r.Unavailable ? null : r.SpeedKmh;
            _lastFrame = frameIndex;
            return _last;
        }
    }

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await s.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    // ============================== per-frame cues ==============================

    internal sealed class LaneObs
    {
        /// <summary>x (0..1) of the yellow line at y = LaneRefY.</summary>
        public double BottomX;
        /// <summary>dx/dy slope in normalised units (x per y).</summary>
        public double Slope;
        public double TopY;
        /// <summary>Fraction of rows along the line that are painted (solid ≈ 1, dashed ≈ 0.3–0.6).</summary>
        public double Coverage;
        public bool? ModelDashed;

        public double XAt(double y) => BottomX + Slope * (y - LaneRefY);
    }

    internal sealed class SignalObs
    {
        public NormalizedRect Box;
        public TrafficSignalState State;
        public bool ArrowWithRed;
        public double LampDiameter;
        public double Area => Box.Width * Box.Height;
        public double CenterX => Box.X + Box.Width / 2;
    }

    internal sealed class CrosswalkObs
    {
        public double Top, Bottom, Left, Right;
    }

    internal sealed class RailroadObs
    {
        public double BarrierScore;
        public double TrackScore;
        public double RailY;
        public Rect? CrossingBox;
    }

    internal sealed class SidewalkObs
    {
        public bool IsRightSide;
        public Point Start;
        public Point End;
        public double Contrast;
        public bool HasPedestrian;

        public double XAt(double y)
        {
            double dy = End.Y - Start.Y;
            if (Math.Abs(dy) < 1e-4) return Start.X;
            return Start.X + (End.X - Start.X) / dy * (y - Start.Y);
        }
    }

    internal sealed class VehicleAppearance
    {
        public NormalizedRect Box;
        public float[] LeftFlank = Array.Empty<float>();
        public float[] RightFlank = Array.Empty<float>();
    }

    internal sealed class FrameObs
    {
        public double T;
        public double Motion;
        public bool SceneCut;
        /// <summary>Horizontal scenery shift since the previous sample (fraction of width), for tracking.</summary>
        public double ShiftX;
        public LaneObs? Lane;
        public (Point Start, Point End)? SolidWhiteLane;
        public SignalObs? Signal;
        public CrosswalkObs? Crosswalk;
        public Rect? StopLine;
        public RailroadObs? Railroad;
        public SidewalkObs? Sidewalk;
        public bool RedSurface;
        public bool SchoolZoneMarking;
        public bool NoLaneChangeLine;
        public bool UTurnZone;
        public int? SpeedKmh;
        public int? SpeedLimitSign;
        public List<Int32Rect> ExcludeBoxes = new();
        public List<NormalizedRect> Vehicles = new();
        /// <summary>Detector class id (COCO: 1 bicycle, 2 car, 3 motorcycle, 5 bus, 7 truck) parallel to <see cref="Vehicles"/>; may be empty.</summary>
        public List<int> VehicleKinds = new();
        /// <summary>Body colour parallel to <see cref="Vehicles"/>; may be empty.</summary>
        public List<VehicleColor> VehicleColors = new();
        public List<NormalizedRect> Pedestrians = new();
        public List<NormalizedRect> Debris = new();
        public List<(NormalizedRect Box, CargoHazardClass Kind)> CargoHazards = new();
        public List<VehicleAppearance> VehicleAppearances = new();

        public bool Moving => !SceneCut && Motion >= MovingMotion;

        public AutoScanFrameCue ToCue() => new()
        {
            TimeSec = T,
            Motion = Motion,
            SceneCut = SceneCut,
            LaneBottomX = Lane?.BottomX,
            LaneCoverage = Lane?.Coverage ?? 0,
            Signal = Signal is null ? "-" : Signal.State + (Signal.ArrowWithRed ? "+Arrow" : "") +
                     $"@{Signal.CenterX:0.00},{Signal.Box.Y:0.00} w={Signal.Box.Width * 100:0.0}%",
            Crosswalk = Crosswalk is not null,
            Pedestrians = Pedestrians.Count,
            Vehicles = Vehicles.Count,
            RedSurface = RedSurface,
            SchoolZoneMarking = SchoolZoneMarking,
            Debris = Debris.Count,
            SpeedKmh = SpeedKmh,
            SpeedLimitSign = SpeedLimitSign
        };
    }

    private static NormalizedRect ToNormalized(Int32Rect box, int w, int h) =>
        new(box.X / (double)w, box.Y / (double)h, box.Width / (double)w, box.Height / (double)h);

    private static LaneObs? LaneFromSegment((Point Start, Point End) segment, bool? dashed)
    {
        double dy = segment.End.Y - segment.Start.Y;
        if (Math.Abs(dy) < 0.08) return null;
        double slope = (segment.End.X - segment.Start.X) / dy;
        double bottomX = segment.Start.X + slope * (LaneRefY - segment.Start.Y);
        double xAtHorizon = bottomX + slope * (0.47 - LaneRefY);
        if (xAtHorizon < 0.18 || xAtHorizon > 0.82) return null;
        return new LaneObs
        {
            BottomX = bottomX,
            Slope = slope,
            TopY = Math.Min(segment.Start.Y, segment.End.Y),
            Coverage = 0.70,
            ModelDashed = dashed
        };
    }

    private static void ApplyLandmarkDetections(FrameObs obs, IReadOnlyList<RoadLandmarkDetection> detections, int w, int h)
    {
        foreach (RoadLandmarkDetection lm in detections)
        {
            switch (lm.Class)
            {
                case RoadLandmarkClass.SchoolZoneMarking:
                    obs.SchoolZoneMarking = true;
                    break;
                case RoadLandmarkClass.UTurnZone:
                    obs.UTurnZone = true;
                    break;
                case RoadLandmarkClass.NoLaneChangeLine:
                    obs.NoLaneChangeLine = true;
                    break;
                case RoadLandmarkClass.CrosswalkMarking:
                {
                    NormalizedRect nr = ToNormalized(lm.PixelBox, w, h);
                    if (nr.Y + nr.Height * 0.5 >= 0.48 && nr.Width >= 0.14)
                        obs.Crosswalk ??= new CrosswalkObs { Top = nr.Y, Bottom = nr.Y + nr.Height, Left = nr.X, Right = nr.X + nr.Width };
                    break;
                }
                case RoadLandmarkClass.StopLineMarking:
                {
                    NormalizedRect nr = ToNormalized(lm.PixelBox, w, h);
                    if (nr.Y + nr.Height * 0.5 >= 0.48 && nr.Width >= 0.12)
                        obs.StopLine ??= new Rect(nr.X, nr.Y, nr.Width, nr.Height);
                    break;
                }
            }
        }
    }

    private static void ApplyDebrisDetections(FrameObs obs, IReadOnlyList<RoadDebrisDetection> detections, int w, int h)
    {
        foreach (RoadDebrisDetection db in detections)
        {
            NormalizedRect nr = ToNormalized(db.PixelBox, w, h);
            if (nr.Y + nr.Height < 0.45 || nr.Width > 0.45 || nr.Height > 0.45) continue;
            if (nr.Y >= 0.88 && nr.Height <= 0.12 && nr.Width >= 0.25) continue;
            if (obs.Vehicles.Any(v => Iou(v, nr) > 0.35) || obs.Pedestrians.Any(p => Iou(p, nr) > 0.35)) continue;
            obs.Debris.Add(nr);
        }
    }

    /// <param name="motionRefGrid">Luma grid of the sample about 1/3 s earlier (motion thresholds are calibrated for that spacing).</param>
    /// <param name="prevGrid">Luma grid of the immediately preceding sample (camera shift for tracking); replaced by this frame's grid.</param>
    private static FrameObs AnalyzeFrame(byte[] bgra, int w, int h, double t,
        IReadOnlyList<RoadObjectDetection> dets, IReadOnlyList<KoreanRoadDetection>? kr, float[]? motionRefGrid, ref float[]? prevGrid,
        float[]? prebuiltGrid = null, int prebuiltGw = 0, int prebuiltGh = 0)
    {
        var obs = new FrameObs { T = t };
        var exclude = new List<Int32Rect>();
        var lights = new List<RoadObjectDetection>();
        foreach (RoadObjectDetection d in dets)
        {
            var n = new NormalizedRect(d.PixelBox.X / (double)w, d.PixelBox.Y / (double)h,
                d.PixelBox.Width / (double)w, d.PixelBox.Height / (double)h);
            if (d.IsVehicle)
            {
                obs.Vehicles.Add(n);
                obs.VehicleKinds.Add(d.ClassId);
                obs.VehicleColors.Add(VehicleColorClassifier.Classify(bgra, w, h, d.PixelBox.X, d.PixelBox.Y, d.PixelBox.Width, d.PixelBox.Height));
                exclude.Add(d.PixelBox);
            }
            else if (d.IsPedestrian) { obs.Pedestrians.Add(n); exclude.Add(d.PixelBox); }
            else if (d.ClassId == 9) lights.Add(d);
        }

        int gw, gh;
        float[] grid;
        if (prebuiltGrid is not null)
        {
            grid = prebuiltGrid;
            gw = prebuiltGw;
            gh = prebuiltGh;
        }
        else
        {
            grid = BuildLumaGrid(bgra, w, h, out gw, out gh);
        }
        if (motionRefGrid is not null && motionRefGrid.Length == grid.Length)
        {
            obs.Motion = GridMotion(motionRefGrid, grid, gw, gh, w, h, exclude);
            obs.SceneCut = obs.Motion >= SceneCutMotion;
        }
        if (!obs.SceneCut && prevGrid is not null && prevGrid.Length == grid.Length)
            obs.ShiftX = GridHorizontalShift(prevGrid, grid, gw, gh);
        prevGrid = grid;

        obs.ExcludeBoxes = exclude;
        obs.Lane = DetectYellowLine(bgra, w, h, exclude);
        obs.Signal = kr is not null ? PickModelSignal(kr, w, h) : PickVehicleSignal(bgra, w, h, lights, exclude);
        obs.Crosswalk = DetectCrosswalk(bgra, w, h, exclude);
        obs.RedSurface = DetectRedSurface(bgra, w, h, exclude);
        ExtractVehicleAppearances(bgra, w, h, obs);
        return obs;
    }

    /// <summary>
    /// Camera-motion compensation for tracking: horizontal image shift (fraction of the width) of the
    /// above-road band between two samples, i.e. how far scenery moved because the camera car turned.
    /// Positive = content moved right. Sub-cell precision by parabolic refinement; 0 when ambiguous.
    /// </summary>
    internal static double GridHorizontalShift(float[] prev, float[] cur, int gw, int gh)
    {
        const int maxShift = 10;
        int gy0 = (int)(gh * 0.12), gy1 = (int)(gh * 0.46);
        var cost = new double[2 * maxShift + 1];
        for (int s = -maxShift; s <= maxShift; s++)
        {
            double sum = 0; int n = 0;
            for (int gy = gy0; gy < gy1; gy++)
            {
                int row = gy * gw;
                for (int gx = maxShift; gx < gw - maxShift; gx++)
                {
                    sum += Math.Abs(cur[row + gx] - prev[row + gx - s]);
                    n++;
                }
            }
            cost[s + maxShift] = sum / Math.Max(1, n);
        }
        int best = 0;
        for (int i = 1; i < cost.Length; i++) if (cost[i] < cost[best]) best = i;
        double mean = cost.Average();
        // Flat or repetitive scenery (sky, fog, night) gives no reliable minimum.
        if (mean - cost[best] < 1.5) return 0;
        if (best == 0 || best == cost.Length - 1) return (best - maxShift) / (double)gw;
        double a = cost[best - 1], b = cost[best], c = cost[best + 1];
        double denom = a - 2 * b + c;
        double frac = denom > 1e-6 ? 0.5 * (a - c) / denom : 0;
        return (best - maxShift + Math.Clamp(frac, -0.5, 0.5)) / gw;
    }

    private const int GridCols = 96;
    private const int GridRows = 54;

    private static float[] BuildLumaGrid(byte[] bgra, int w, int h, out int gw, out int gh)
    {
        gw = GridCols; gh = GridRows;
        var grid = new float[gw * gh];
        int stride = w * 4;
        for (int gy = 0; gy < gh; gy++)
        {
            int y0 = gy * h / gh, y1 = Math.Max(y0 + 1, (gy + 1) * h / gh);
            for (int gx = 0; gx < gw; gx++)
            {
                int x0 = gx * w / gw, x1 = Math.Max(x0 + 1, (gx + 1) * w / gw);
                double sum = 0; int n = 0;
                for (int y = y0; y < y1; y += 2)
                {
                    int row = y * stride;
                    for (int x = x0; x < x1; x += 2)
                    {
                        int i = row + x * 4;
                        sum += bgra[i + 2] * 0.299 + bgra[i + 1] * 0.587 + bgra[i] * 0.114;
                        n++;
                    }
                }
                grid[gy * gw + gx] = (float)(sum / Math.Max(1, n));
            }
        }
        return grid;
    }

    /// <summary>
    /// Mean absolute change of the road/roadside band between two samples, ignoring cells covered by
    /// detected vehicles or people (so a stopped camera car with cross traffic still reads "stopped").
    /// The top OSD strip and the bonnet at the bottom are left out.
    /// </summary>
    private static double GridMotion(float[] a, float[] b, int gw, int gh, int w, int h, List<Int32Rect> exclude)
    {
        double sum = 0; int n = 0;
        int gy0 = (int)(gh * 0.30), gy1 = (int)(gh * 0.85);
        for (int gy = gy0; gy < gy1; gy++)
        {
            double cy = (gy + 0.5) * h / gh;
            for (int gx = 0; gx < gw; gx++)
            {
                double cx = (gx + 0.5) * w / gw;
                bool skip = false;
                foreach (Int32Rect r in exclude)
                {
                    if (cx >= r.X && cx <= r.X + r.Width && cy >= r.Y && cy <= r.Y + r.Height) { skip = true; break; }
                }
                if (skip) continue;
                int i = gy * gw + gx;
                sum += Math.Abs(a[i] - b[i]);
                n++;
            }
        }
        return n > 20 ? sum / n : 0;
    }

    private static bool InAny(List<Int32Rect> boxes, int x, int y)
    {
        foreach (Int32Rect r in boxes)
            if (x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height) return true;
        return false;
    }

    /// <summary>
    /// Finds the dominant yellow road line (Korean centre lines are yellow; white lines are lane
    /// lines or U-turn zone lines and are deliberately ignored). Votes over (bottom-x, slope) so the
    /// result directly says where the line meets the bottom of the view.
    /// </summary>
    private static LaneObs? DetectYellowLine(byte[] bgra, int w, int h, List<Int32Rect> exclude)
    {
        int stride = w * 4;
        int yStart = (int)(h * 0.45), yEnd = (int)(h * LaneRefY);
        var pts = new List<(int X, int Y)>();
        for (int y = yStart; y < yEnd; y += 2)
        {
            int row = y * stride;
            for (int x = 1; x < w - 1; x += 2)
            {
                int i = row + x * 4;
                byte b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
                if (r < 90 || r < b + 35) continue;
                ForensicMathAndImage.RgbToHsv(r, g, b, out double hue, out double sat, out double val);
                if (hue < 30 || hue > 60 || sat < 0.30 || val < 0.35) continue;
                if (InAny(exclude, x, y)) continue;
                pts.Add((x, y));
            }
        }
        if (pts.Count < 30) return null;

        const int slopeBins = 141; // -3.5 .. 3.5 (dx/dy in pixels)
        const double slopeMin = -3.5, slopeStep = 0.05;
        const int xBin = 4;
        int xOffset = w * 2;
        int xBins = (w * 5) / xBin;
        var acc = new int[slopeBins * xBins];
        double yRef = h * LaneRefY;
        foreach (var (px, py) in pts)
        {
            for (int s = 0; s < slopeBins; s++)
            {
                double k = slopeMin + s * slopeStep;
                double x0 = px - k * (py - yRef);
                int xb = (int)((x0 + xOffset) / xBin);
                if (xb >= 0 && xb < xBins) acc[s * xBins + xb]++;
            }
        }

        int best = 0, bestIdx = -1;
        for (int i = 0; i < acc.Length; i++)
            if (acc[i] > best) { best = acc[i]; bestIdx = i; }
        if (bestIdx < 0 || best < 22) return null;

        double kBest = slopeMin + (bestIdx / xBins) * slopeStep;
        double x0Best = (bestIdx % xBins) * xBin + xBin / 2.0 - xOffset;

        // Inliers: painted rows along the line → solid vs dashed and vertical extent.
        var rows = new HashSet<int>();
        int minY = int.MaxValue;
        foreach (var (px, py) in pts)
        {
            double lx = x0Best + kBest * (py - yRef);
            if (Math.Abs(px - lx) <= 4 + Math.Abs(kBest) * 1.5)
            {
                rows.Add(py / 2);
                if (py < minY) minY = py;
            }
        }
        if (rows.Count < 8 || minY == int.MaxValue) return null;
        int span = Math.Max(1, (yEnd - minY) / 2);
        if (span < (h * 0.12) / 2) return null;

        // A real road line heads for the vanishing point near the middle of the horizon; cones, crosswalk
        // stripes, curved guide paint and yellow kerb blocks do not.
        double bottomX = x0Best / w;
        double slopeNorm = kBest * h / w;
        double xAtHorizon = bottomX + slopeNorm * (0.47 - LaneRefY);
        if (xAtHorizon < 0.22 || xAtHorizon > 0.78) return null;

        return new LaneObs
        {
            BottomX = bottomX,
            Slope = slopeNorm,
            TopY = minY / (double)h,
            Coverage = Math.Clamp(rows.Count / (double)span, 0, 1)
        };
    }

    /// <summary>
    /// Korean vehicle signals are horizontal heads (red · yellow · ←arrow · green); vertical heads at
    /// crossings are mostly pedestrian signals, whose red means cars may go. The lit-lamp finder is the
    /// main source (heads are often only 10–20 px wide, too small for the general detector); YOLOX boxes
    /// that look like horizontal heads are a fallback.
    /// </summary>
    private static SignalObs? PickVehicleSignal(byte[] bgra, int w, int h, List<RoadObjectDetection> lights, List<Int32Rect> exclude)
    {
        List<SignalObs> lamps = FindLitSignalLamps(bgra, w, h, exclude);
        if (lamps.Count > 0)
        {
            SignalObs main = lamps.MaxBy(l => l.Area)!;
            // A big green (arrow) head next to a red one: red + left-turn arrow situation.
            if (main.State == TrafficSignalState.Red && !main.ArrowWithRed &&
                lamps.Any(l => l.State == TrafficSignalState.Green && l.Area >= main.Area * 0.5))
                main.ArrowWithRed = true;
            return main;
        }

        // General-detector boxes alone are not trusted: green/brown direction signs and red prohibition
        // signs are boxed as "traffic light" too often. They only count when a lit lamp was confirmed above.
        _ = lights;
        return null;
    }

    /// <summary>
    /// Minimum confidence for a signal head from the Korean-road model. 0.40 drops LED billboards and
    /// shop signs that the model reads as dim amber/green lamps while keeping real heads (see ftv-train eval).
    /// </summary>
    private static readonly float ModelSignalConfidence =
        float.TryParse(Environment.GetEnvironmentVariable("FTV_KR_SIGNAL_CONF"), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0.40f;

    /// <summary>Korean-road model output as general detections, so the motion/lane/crosswalk cues stay shared.</summary>
    private static IReadOnlyList<RoadObjectDetection> ToGeneralDetections(IReadOnlyList<KoreanRoadDetection> kr)
        => kr.Where(d => d.IsVehicle || d.IsPedestrian)
             .Select(d => new RoadObjectDetection
             {
                 ClassId = d.Class switch
                 {
                     KoreanRoadClass.Person => 0, KoreanRoadClass.Bicycle => 1, KoreanRoadClass.Car => 2,
                     KoreanRoadClass.Motorcycle => 3, KoreanRoadClass.Bus => 5, _ => 7
                 },
                 IsVehicle = d.IsVehicle,
                 IsPedestrian = d.IsPedestrian,
                 Confidence = d.Confidence,
                 PixelBox = d.PixelBox
             })
             .ToList();

    /// <summary>
    /// Vehicle signal from the Korean-road model: the most prominent lit head (size × confidence).
    /// Pedestrian heads and unreadable/off heads are ignored; red + left arrow keeps its arrow flag.
    /// </summary>
    private static SignalObs? PickModelSignal(IReadOnlyList<KoreanRoadDetection> kr, int w, int h)
    {
        KoreanRoadDetection? best = kr
            .Where(d => d.Class is KoreanRoadClass.SignalRed or KoreanRoadClass.SignalYellow or KoreanRoadClass.SignalGreen
                or KoreanRoadClass.SignalRedLeft or KoreanRoadClass.SignalGreenLeft)
            .Where(d => d.PixelBox.Y + d.PixelBox.Height / 2.0 < h * 0.6)
            .MaxBy(d => (double)d.PixelBox.Width * d.PixelBox.Height * d.Confidence);
        if (best is null) return null;
        return new SignalObs
        {
            Box = new NormalizedRect(best.PixelBox.X / (double)w, best.PixelBox.Y / (double)h,
                best.PixelBox.Width / (double)w, best.PixelBox.Height / (double)h),
            State = best.Class switch
            {
                KoreanRoadClass.SignalRed or KoreanRoadClass.SignalRedLeft => TrafficSignalState.Red,
                KoreanRoadClass.SignalYellow => TrafficSignalState.Yellow,
                _ => TrafficSignalState.Green
            },
            ArrowWithRed = best.Class == KoreanRoadClass.SignalRedLeft,
            LampDiameter = best.PixelBox.Height / (double)w
        };
    }

    private readonly record struct LampBlob(int X0, int Y0, int X1, int Y1, int Area, TrafficSignalState Color)
    {
        public double Cx => (X0 + X1) / 2.0;
        public double Cy => (Y0 + Y1) / 2.0;
        public int D => Math.Max(X1 - X0 + 1, Y1 - Y0 + 1);
    }

    /// <summary>
    /// Lit lamp = compact saturated red / amber / (blue-)green blob in the upper part of the view whose
    /// dark housing continues sideways (horizontal head) rather than up/down (pedestrian head).
    /// Rows of several lit blobs (variable message signs, shop signs) are rejected.
    /// </summary>
    private static List<SignalObs> FindLitSignalLamps(byte[] bgra, int w, int h, List<Int32Rect> exclude)
    {
        int stride = w * 4;
        int y0 = (int)(h * 0.04), y1 = (int)(h * 0.50);
        int x0 = (int)(w * 0.02), x1 = (int)(w * 0.98);
        int rw = x1 - x0, rh = y1 - y0;
        var cls = new byte[rw * rh]; // 0 none, 1 red, 2 yellow, 3 green
        var luma = new byte[rw * rh];
        for (int y = y0; y < y1; y++)
        {
            int row = y * stride;
            int o = (y - y0) * rw;
            for (int x = x0; x < x1; x++)
            {
                int i = row + x * 4;
                byte b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
                luma[o + x - x0] = (byte)((r * 77 + g * 150 + b * 29) >> 8);
                int mx = Math.Max(r, Math.Max(g, b));
                if (mx < 130) continue;
                ForensicMathAndImage.RgbToHsv(r, g, b, out double hue, out double sat, out double val);
                byte c = 0;
                if ((hue <= 14 || hue >= 338) && sat >= 0.50 && val >= 0.55) c = 1;
                else if (hue >= 18 && hue <= 52 && sat >= 0.55 && val >= 0.62) c = 2;
                else if (hue >= 135 && hue <= 200 && sat >= 0.35 && val >= 0.50) c = 3;
                if (c != 0 && !InAny(exclude, x, y)) cls[o + x - x0] = c;
            }
        }

        // Connected components (4-neighbour) per colour.
        var blobs = new List<LampBlob>();
        var seen = new bool[cls.Length];
        var stack = new Stack<int>();
        for (int p = 0; p < cls.Length; p++)
        {
            if (cls[p] == 0 || seen[p]) continue;
            byte c = cls[p];
            int bx0 = int.MaxValue, by0 = int.MaxValue, bx1 = -1, by1 = -1, area = 0;
            stack.Push(p); seen[p] = true;
            while (stack.Count > 0)
            {
                int q = stack.Pop();
                int qx = q % rw, qy = q / rw;
                area++;
                if (qx < bx0) bx0 = qx; if (qx > bx1) bx1 = qx;
                if (qy < by0) by0 = qy; if (qy > by1) by1 = qy;
                if (area > 900) continue;
                if (qx > 0 && !seen[q - 1] && cls[q - 1] == c) { seen[q - 1] = true; stack.Push(q - 1); }
                if (qx < rw - 1 && !seen[q + 1] && cls[q + 1] == c) { seen[q + 1] = true; stack.Push(q + 1); }
                if (qy > 0 && !seen[q - rw] && cls[q - rw] == c) { seen[q - rw] = true; stack.Push(q - rw); }
                if (qy < rh - 1 && !seen[q + rw] && cls[q + rw] == c) { seen[q + rw] = true; stack.Push(q + rw); }
            }
            int bw = bx1 - bx0 + 1, bh = by1 - by0 + 1;
            if (area < 5 || area > 900 || bw < 3 || bh < 3) continue;
            double aspect = bw / (double)bh;
            if (aspect < 0.45 || aspect > 2.4 || area < bw * bh * 0.30) continue;
            blobs.Add(new LampBlob(bx0, by0, bx1, by1, area,
                c == 1 ? TrafficSignalState.Red : c == 2 ? TrafficSignalState.Yellow : TrafficSignalState.Green));
        }
        if (blobs.Count == 0) return new List<SignalObs>();

        double DarkFraction(int ax0, int ay0, int ax1, int ay1)
        {
            int n = 0, dark = 0;
            for (int yy = ay0; yy <= ay1; yy++)
            {
                for (int xx = ax0; xx <= ax1; xx++)
                {
                    n++;
                    if (xx < 0 || yy < 0 || xx >= rw || yy >= rh) continue;
                    int q = yy * rw + xx;
                    if (luma[q] < 85 && cls[q] == 0) dark++;
                }
            }
            return n == 0 ? 0 : dark / (double)n;
        }

        var result = new List<SignalObs>();
        foreach (LampBlob bl in blobs)
        {
            int d = bl.D;
            int near = (int)Math.Ceiling(d * 0.45), far = (int)Math.Ceiling(d * 1.7);
            int halfBand = Math.Max(1, d / 4);
            int cx = (int)bl.Cx, cy = (int)bl.Cy;
            double left = DarkFraction(bl.X0 - far, cy - halfBand, bl.X0 - near, cy + halfBand);
            double right = DarkFraction(bl.X1 + near, cy - halfBand, bl.X1 + far, cy + halfBand);
            double up = DarkFraction(cx - halfBand, bl.Y0 - far, cx + halfBand, bl.Y0 - near);
            double down = DarkFraction(cx - halfBand, bl.Y1 + near, cx + halfBand, bl.Y1 + far);
            double horiz = Math.Max(left, right);
            if (horiz < 0.62) continue;
            if (up >= 0.6 && down >= 0.6 && Math.Min(left, right) < 0.5) continue; // vertical head
            if (Math.Max(up, down) > horiz + 0.1) continue;

            // Message signs: many lit blobs along the same row.
            int neighbours = blobs.Count(o => !o.Equals(bl) && Math.Abs(o.Cy - bl.Cy) < d * 1.5 && Math.Abs(o.Cx - bl.Cx) < d * 4.5);
            if (neighbours >= 2) continue;

            bool arrow = bl.Color == TrafficSignalState.Red && blobs.Any(o => o.Color == TrafficSignalState.Green &&
                Math.Abs(o.Cy - bl.Cy) < d * 0.7 && o.Cx > bl.Cx + d * 1.2 && o.Cx < bl.Cx + d * 5);

            // Head box: lamp widened to a typical 3–4 lamp housing on the dark side(s).
            double hx0 = bl.X0 - (left >= 0.62 ? d * 3.2 : d * 0.3);
            double hx1 = bl.X1 + (right >= 0.62 ? d * 3.2 : d * 0.3);
            double hy0 = bl.Y0 - d * 0.35, hy1 = bl.Y1 + d * 0.35;
            hx0 = Math.Max(0, hx0 + x0); hx1 = Math.Min(w - 1, hx1 + x0);
            hy0 = Math.Max(0, hy0 + y0); hy1 = Math.Min(h - 1, hy1 + y0);
            result.Add(new SignalObs
            {
                Box = new NormalizedRect(hx0 / w, hy0 / h, (hx1 - hx0) / w, (hy1 - hy0) / h),
                State = bl.Color,
                ArrowWithRed = arrow,
                LampDiameter = d / (double)w
            });
        }
        // The green arrow of a red+arrow head is its own blob; keep the red one as the head state.
        result.RemoveAll(s => s.State == TrafficSignalState.Green && result.Any(r => r.ArrowWithRed &&
            Math.Abs(r.Box.Y - s.Box.Y) < 0.02 && s.CenterX > r.Box.X && s.CenterX < r.Box.X + r.Box.Width));
        return result;
    }

    /// <summary>
    /// Zebra crosswalk: several rows in the road band that each contain ≥5 regularly spaced bright
    /// bars (white, or yellow for school-zone "노란 횡단보도").
    /// </summary>
    private static CrosswalkObs? DetectCrosswalk(byte[] bgra, int w, int h, List<Int32Rect> exclude)
    {
        int stride = w * 4;
        int yStart = (int)(h * 0.50), yEnd = (int)(h * 0.93);
        int hitRows = 0, firstRow = -1, lastRow = -1, gapRows = 0;
        double left = 1, right = 0;
        var lumaRow = new double[w];
        var bright = new bool[w];
        var bars = new List<(int Start, int Len)>();
        CrosswalkObs? best = null;
        int bestRows = 0;

        for (int y = yStart; y < yEnd; y += 2)
        {
            int row = y * stride;
            double sum = 0;
            for (int x = 0; x < w; x++)
            {
                int i = row + x * 4;
                lumaRow[x] = bgra[i + 2] * 0.299 + bgra[i + 1] * 0.587 + bgra[i] * 0.114;
                sum += lumaRow[x];
            }
            double mean = sum / w;
            for (int x = 0; x < w; x++)
            {
                bright[x] = false;
                if (lumaRow[x] < mean + 32 || lumaRow[x] < 120) continue;
                if (InAny(exclude, x, y)) continue;
                int i = row + x * 4;
                ForensicMathAndImage.RgbToHsv(bgra[i + 2], bgra[i + 1], bgra[i], out double hue, out double sat, out _);
                bright[x] = sat < 0.25 || (hue >= 35 && hue <= 60);
            }

            bars.Clear();
            int runStart = -1;
            for (int x = 0; x <= w; x++)
            {
                bool on = x < w && bright[x];
                if (on && runStart < 0) runStart = x;
                else if (!on && runStart >= 0)
                {
                    int len = x - runStart;
                    if (len >= 3 && len <= w * 0.10) bars.Add((runStart, len));
                    runStart = -1;
                }
            }

            bool zebra = false;
            if (bars.Count >= 5)
            {
                double meanLen = bars.Average(b => b.Len);
                double sd = Math.Sqrt(bars.Average(b => (b.Len - meanLen) * (b.Len - meanLen)));
                var gaps = new List<int>();
                for (int k = 1; k < bars.Count; k++) gaps.Add(bars[k].Start - (bars[k - 1].Start + bars[k - 1].Len));
                double meanGap = gaps.Average();
                int regularGaps = gaps.Count(g => g >= meanLen * 0.4 && g <= meanLen * 3.0);
                double spanPx = bars[^1].Start + bars[^1].Len - bars[0].Start;
                zebra = sd / Math.Max(1, meanLen) < 0.6 && regularGaps >= 4 && spanPx >= w * 0.25 && meanGap <= w * 0.12;
                if (zebra)
                {
                    left = Math.Min(left, bars[0].Start / (double)w);
                    right = Math.Max(right, (bars[^1].Start + bars[^1].Len) / (double)w);
                }
            }

            if (zebra)
            {
                if (firstRow < 0) firstRow = y;
                lastRow = y;
                hitRows++;
                gapRows = 0;
            }
            else if (firstRow >= 0 && ++gapRows > 3)
            {
                if (hitRows > bestRows) { bestRows = hitRows; best = MakeCw(); }
                firstRow = -1; hitRows = 0; gapRows = 0; left = 1; right = 0;
            }
        }
        if (firstRow >= 0 && hitRows > bestRows) { bestRows = hitRows; best = MakeCw(); }
        return bestRows >= 4 ? best : null;

        CrosswalkObs MakeCw() => new()
        {
            Top = firstRow / (double)h,
            Bottom = (lastRow + 2) / (double)h,
            Left = left,
            Right = right
        };
    }

    /// <summary>Red/brick road paint in front of the car (Korean school-zone pavement or anti-skid paint).</summary>
    private static bool DetectRedSurface(byte[] bgra, int w, int h, List<Int32Rect> exclude)
    {
        int stride = w * 4;
        int red = 0, n = 0;
        int x0 = (int)(w * 0.25), x1 = (int)(w * 0.75);
        for (int y = (int)(h * 0.62); y < (int)(h * 0.88); y += 3)
        {
            int row = y * stride;
            for (int x = x0; x < x1; x += 3)
            {
                if (InAny(exclude, x, y)) continue;
                int i = row + x * 4;
                ForensicMathAndImage.RgbToHsv(bgra[i + 2], bgra[i + 1], bgra[i], out double hue, out double sat, out double val);
                n++;
                if ((hue <= 15 || hue >= 345) && sat >= 0.35 && val >= 0.25 && val <= 0.9) red++;
            }
        }
        return n > 50 && red >= n * 0.35;
    }

    internal static void ExtractVehicleAppearances(byte[] bgra, int w, int h, FrameObs obs)
    {
        if (w < 16 || h < 16 || bgra.Length < w * h * 4) return;
        foreach (NormalizedRect box in obs.Vehicles)
        {
            if (box.Width < 0.08 || box.Height < 0.08 || box.Y + box.Height < 0.45 ||
                box.X < 0.03 || box.X + box.Width > 0.97)
                continue;

            float[] left = SampleLumaGrid6x6(bgra, w, h,
                box.X - 0.12 * box.Width, box.X + 0.20 * box.Width,
                box.Y + 0.15 * box.Height, box.Y + 0.85 * box.Height);
            float[] right = SampleLumaGrid6x6(bgra, w, h,
                box.X + 0.80 * box.Width, box.X + 1.12 * box.Width,
                box.Y + 0.15 * box.Height, box.Y + 0.85 * box.Height);
            obs.VehicleAppearances.Add(new VehicleAppearance { Box = box, LeftFlank = left, RightFlank = right });
        }
    }

    private static float[] SampleLumaGrid6x6(byte[] bgra, int w, int h, double nx0, double nx1, double ny0, double ny1)
    {
        var grid = new float[36];
        int xStart = Math.Clamp((int)Math.Round(nx0 * w), 0, w - 1);
        int xEnd = Math.Clamp((int)Math.Round(nx1 * w), xStart + 1, w);
        int yStart = Math.Clamp((int)Math.Round(ny0 * h), 0, h - 1);
        int yEnd = Math.Clamp((int)Math.Round(ny1 * h), yStart + 1, h);
        int stride = w * 4;
        for (int gy = 0; gy < 6; gy++)
        {
            int py0 = yStart + gy * (yEnd - yStart) / 6;
            int py1 = Math.Max(py0 + 1, yStart + (gy + 1) * (yEnd - yStart) / 6);
            for (int gx = 0; gx < 6; gx++)
            {
                int px0 = xStart + gx * (xEnd - xStart) / 6;
                int px1 = Math.Max(px0 + 1, xStart + (gx + 1) * (xEnd - xStart) / 6);
                double sum = 0;
                int count = 0;
                for (int y = py0; y < py1; y += 2)
                {
                    int row = y * stride;
                    for (int x = px0; x < px1; x += 2)
                    {
                        int i = row + x * 4;
                        sum += (bgra[i + 2] * 0.299 + bgra[i + 1] * 0.587 + bgra[i] * 0.114) / 255.0;
                        count++;
                    }
                }
                grid[gy * 6 + gx] = count > 0 ? (float)(sum / count) : 0f;
            }
        }
        return grid;
    }

    internal static void DetectRailroadCrossing(byte[] bgra, int w, int h, FrameObs obs, List<Int32Rect> exclude)
    {
        if (w < 32 || h < 32 || bgra.Length < w * h * 4) return;
        int stride = w * 4;

        // 1. Alternating yellow/dark crossing barrier bars in the upper-mid band.
        int bx0 = (int)(w * 0.10), bx1 = (int)(w * 0.90);
        int by0 = (int)(h * 0.22), by1 = (int)(h * 0.58);
        int barrierRows = 0;
        double bestBarrierScore = 0;
        int bestBarX0 = bx1, bestBarX1 = bx0, bestBarY0 = by1, bestBarY1 = by0;
        var runs = new List<(int Kind, int Start, int Len)>();

        for (int y = by0; y < by1; y += 2)
        {
            runs.Clear();
            int row = y * stride;
            int curKind = 0; // 1 = yellow, 2 = dark
            int curStart = 0;
            int gapSteps = 0;
            for (int x = bx0; x <= bx1; x += 2)
            {
                int kind = 0;
                if (x < bx1 && !InAny(exclude, x, y))
                {
                    int i = row + x * 4;
                    byte b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
                    if (r >= 155 && g >= 120 && b <= 90 && (r - b) >= 65 && (g - b) >= 40) kind = 1;
                    else if (r <= 68 && g <= 68 && b <= 68) kind = 2;
                }

                if (kind == curKind && kind != 0)
                {
                    gapSteps = 0;
                    continue;
                }
                if (kind == 0 && curKind != 0 && gapSteps < 1)
                {
                    gapSteps++;
                    continue;
                }
                if (curKind != 0)
                {
                    int len = x - curStart - (gapSteps * 2);
                    if (len >= w * 0.015 && len <= w * 0.15) runs.Add((curKind, curStart, len));
                }
                curKind = kind;
                curStart = x;
                gapSteps = 0;
            }

            if (runs.Count < 6) continue;
            int bestRunSeq = 1, seqStartIdx = 0;
            int curSeq = 1, curSeqStart = 0;
            for (int k = 1; k < runs.Count; k++)
            {
                int gap = runs[k].Start - (runs[k - 1].Start + runs[k - 1].Len);
                if (runs[k].Kind != runs[k - 1].Kind && gap <= w * 0.025)
                {
                    curSeq++;
                    if (curSeq > bestRunSeq) { bestRunSeq = curSeq; seqStartIdx = curSeqStart; }
                }
                else
                {
                    curSeq = 1;
                    curSeqStart = k;
                }
            }
            if (bestRunSeq < 6) continue;

            var seq = runs.Skip(seqStartIdx).Take(bestRunSeq).ToList();
            double span = seq[^1].Start + seq[^1].Len - seq[0].Start;
            if (span < w * 0.25) continue;
            double meanLen = seq.Average(r => r.Len);
            double sdLen = Math.Sqrt(seq.Average(r => (r.Len - meanLen) * (r.Len - meanLen)));
            if (sdLen / Math.Max(1.0, meanLen) > 0.65) continue;

            barrierRows++;
            bestBarX0 = Math.Min(bestBarX0, seq[0].Start);
            bestBarX1 = Math.Max(bestBarX1, seq[^1].Start + seq[^1].Len);
            bestBarY0 = Math.Min(bestBarY0, y);
            bestBarY1 = Math.Max(bestBarY1, y + 4);
            double score = 0.48 + Math.Min(0.32, (bestRunSeq - 6) * 0.06) + Math.Min(0.20, (span / w - 0.25) * 0.5);
            bestBarrierScore = Math.Max(bestBarrierScore, Math.Clamp(score, 0, 1.0));
        }
        if (barrierRows < 2) bestBarrierScore = 0;

        // 2. Parallel horizontal rail tracks in road band (skip if overlapping a white crosswalk).
        int tx0 = (int)(w * 0.15), tx1 = (int)(w * 0.85);
        int ty0 = (int)(h * 0.55), ty1 = (int)(h * 0.86);
        bool cwOverlap = obs.Crosswalk is { } cw && cw.Top < 0.86 && cw.Bottom > 0.55;
        double trackScore = 0;
        double railY = 0;
        if (!cwOverlap)
        {
            var peaks = new List<(int Y, double Cont)>();
            for (int y = ty0 + 2; y < ty1; y += 2)
            {
                int row = y * stride, prevRow = (y - 2) * stride;
                int n = 0, edges = 0, whites = 0;
                for (int x = tx0; x < tx1; x += 2)
                {
                    if (InAny(exclude, x, y)) continue;
                    int i = row + x * 4, p = prevRow + x * 4;
                    double l = (bgra[i + 2] * 77 + bgra[i + 1] * 150 + bgra[i] * 29) / 256.0;
                    double pl = (bgra[p + 2] * 77 + bgra[p + 1] * 150 + bgra[p] * 29) / 256.0;
                    n++;
                    if (Math.Abs(l - pl) >= 22.0) edges++;
                    byte mx = Math.Max(bgra[i + 2], Math.Max(bgra[i + 1], bgra[i]));
                    byte mn = Math.Min(bgra[i + 2], Math.Min(bgra[i + 1], bgra[i]));
                    if (l > 185 && (mx - mn) < 35) whites++;
                }
                if (n < 20) continue;
                double cont = edges / (double)n;
                double whiteFrac = whites / (double)n;
                if (cont >= 0.45 && whiteFrac < 0.25)
                {
                    if (peaks.Count > 0 && y - peaks[^1].Y <= 4)
                    {
                        if (cont > peaks[^1].Cont) peaks[^1] = (y, cont);
                    }
                    else
                    {
                        peaks.Add((y, cont));
                    }
                }
            }

            double bestPairScore = 0;
            for (int a = 0; a < peaks.Count; a++)
            {
                for (int b = a + 1; b < peaks.Count; b++)
                {
                    double dy = (peaks[b].Y - peaks[a].Y) / (double)h;
                    if (dy < 0.03 || dy > 0.18) continue;
                    double s = Math.Clamp(0.42 + (peaks[a].Cont + peaks[b].Cont) * 0.35 + (peaks.Count >= 3 ? 0.12 : 0), 0, 1.0);
                    if (s > bestPairScore) { bestPairScore = s; railY = peaks[b].Y / (double)h; }
                }
            }
            trackScore = bestPairScore;
        }

        if ((bestBarrierScore >= 0.55 && trackScore >= 0.40) ||
            bestBarrierScore >= 0.72 ||
            (trackScore >= 0.70 && obs.StopLine.HasValue && obs.Crosswalk is null))
        {
            Rect? box = bestBarrierScore > 0 && bestBarX1 > bestBarX0
                ? new Rect(bestBarX0 / (double)w, bestBarY0 / (double)h, (bestBarX1 - bestBarX0) / (double)w, Math.Max(0.03, (bestBarY1 - bestBarY0) / (double)h))
                : obs.StopLine;
            obs.Railroad = new RailroadObs
            {
                BarrierScore = bestBarrierScore,
                TrackScore = trackScore,
                RailY = railY > 0 ? railY : (obs.StopLine?.Bottom ?? 0.72),
                CrossingBox = box
            };
        }
    }

    internal static void DetectSidewalkBoundary(byte[] bgra, int w, int h, FrameObs obs, List<Int32Rect> exclude)
    {
        if (w < 32 || h < 32 || bgra.Length < w * h * 4) return;
        int stride = w * 4;

        SidewalkObs? EvaluateLine(Point start, Point end, bool isRight, bool strictFallback)
        {
            double dy = end.Y - start.Y;
            if (Math.Abs(dy) < 0.08) return null;
            double yTop = Math.Max(Math.Min(start.Y, end.Y), 0.58);
            double yBot = Math.Min(Math.Max(start.Y, end.Y), 0.90);
            if (yBot - yTop < 0.08) return null;

            double innerLumaSum = 0, innerSatSum = 0, outerLumaSum = 0;
            int valid = 0, brickOuter = 0;

            for (int step = 0; step < 12; step++)
            {
                double ny = yTop + (yBot - yTop) * step / 11.0;
                double nx = start.X + (end.X - start.X) / dy * (ny - start.Y);
                if (nx < 0.08 || nx > 0.92) continue;

                double innerOff = isRight ? -0.05 : 0.05;
                double outerOff = isRight ? 0.06 : -0.06;
                int ix = Math.Clamp((int)Math.Round((nx + innerOff) * w), 1, w - 2);
                int ox = Math.Clamp((int)Math.Round((nx + outerOff) * w), 1, w - 2);
                int py = Math.Clamp((int)Math.Round(ny * h), 1, h - 2);
                if (InAny(exclude, ix, py) || InAny(exclude, ox, py)) continue;

                int ii = py * stride + ix * 4;
                int oi = py * stride + ox * 4;
                double inLuma = bgra[ii + 2] * 0.299 + bgra[ii + 1] * 0.587 + bgra[ii] * 0.114;
                ForensicMathAndImage.RgbToHsv(bgra[ii + 2], bgra[ii + 1], bgra[ii], out _, out double inSat, out _);
                double outLuma = bgra[oi + 2] * 0.299 + bgra[oi + 1] * 0.587 + bgra[oi] * 0.114;
                ForensicMathAndImage.RgbToHsv(bgra[oi + 2], bgra[oi + 1], bgra[oi], out double outHue, out double outSat, out _);

                innerLumaSum += inLuma;
                innerSatSum += inSat * 100.0;
                outerLumaSum += outLuma;
                if (bgra[oi + 2] - bgra[oi] >= 18 && outSat >= 0.15 && outSat <= 0.68 && (outHue <= 42 || outHue >= 335))
                    brickOuter++;
                valid++;
            }

            if (valid < 6) return null;
            double avgInLuma = innerLumaSum / valid;
            double avgInSat = innerSatSum / valid;
            double avgOutLuma = outerLumaSum / valid;
            double contrast = avgOutLuma - avgInLuma;
            double brickRatio = brickOuter / (double)valid;
            if (avgInLuma >= 130 || avgInSat >= 32) return null;

            double botX = start.X + (end.X - start.X) / dy * (LaneRefY - start.Y);
            bool hasPed = obs.Pedestrians.Any(p =>
            {
                double fy = p.Y + p.Height, fx = p.X + p.Width * 0.5;
                if (fy < 0.45 || fy > 0.92) return false;
                double lx = start.X + (end.X - start.X) / dy * (fy - start.Y);
                return isRight ? fx > lx + 0.02 : fx < lx - 0.02;
            });

            bool passes = strictFallback
                ? (contrast >= 28 || brickRatio >= 0.30 || hasPed)
                : (contrast >= 20 || brickRatio >= 0.25 || hasPed);
            if (!passes) return null;

            return new SidewalkObs
            {
                IsRightSide = isRight,
                Start = new Point(start.X + (end.X - start.X) / dy * (0.58 - start.Y), 0.58),
                End = new Point(botX, LaneRefY),
                Contrast = contrast + (hasPed ? 25 : 0) + brickRatio * 30,
                HasPedestrian = hasPed
            };
        }

        if (obs.SolidWhiteLane is { } solid)
        {
            double sdy = solid.End.Y - solid.Start.Y;
            if (Math.Abs(sdy) >= 0.08)
            {
                double sBot = solid.Start.X + (solid.End.X - solid.Start.X) / sdy * (LaneRefY - solid.Start.Y);
                if (sBot >= 0.58 && sBot <= 0.95)
                {
                    if (EvaluateLine(solid.Start, solid.End, isRight: true, strictFallback: false) is { } fromScene)
                    {
                        obs.Sidewalk = fromScene;
                        return;
                    }
                }
            }
        }

        SidewalkObs? best = null;
        foreach (double botX in new[] { 0.62, 0.72, 0.80, 0.88 })
        {
            if (EvaluateLine(new Point(botX - 0.12, 0.58), new Point(botX, LaneRefY), isRight: true, strictFallback: true) is { } cand &&
                (best is null || cand.Contrast > best.Contrast))
                best = cand;
        }
        foreach (double botX in new[] { 0.12, 0.20, 0.28, 0.38 })
        {
            if (EvaluateLine(new Point(botX + 0.12, 0.58), new Point(botX, LaneRefY), isRight: false, strictFallback: true) is { } cand &&
                (best is null || cand.Contrast > best.Contrast))
                best = cand;
        }
        obs.Sidewalk = best;
    }

    // ============================== timeline rules ==============================

    private static long Ms(double sec) => (long)Math.Round(sec * 1000);

    private static double MovingFraction(List<FrameObs> f, double t0, double t1)
    {
        int n = 0, m = 0;
        foreach (FrameObs o in f)
        {
            if (o.T < t0 || o.T > t1 || o.SceneCut) continue;
            n++;
            if (o.Moving) m++;
        }
        return n == 0 ? 0 : m / (double)n;
    }

    private static bool CutBetween(List<FrameObs> f, double t0, double t1)
        => f.Any(o => o.SceneCut && o.T >= t0 && o.T <= t1);

    /// <summary>
    /// A signal "episode" is the same horizontal signal head seen over consecutive samples. If its last
    /// readings were red (or yellow) and it then leaves the view while the camera car keeps moving,
    /// the car most likely passed under it on that light.
    /// </summary>
    private static IEnumerable<AutoViolationEvent> FindSignalViolations(List<FrameObs> f, double fps)
    {
        var episode = new List<FrameObs>();
        int missing = 0;
        int maxMissing = Math.Max(2, (int)Math.Round(fps * 0.8));

        for (int i = 0; i <= f.Count; i++)
        {
            FrameObs? o = i < f.Count ? f[i] : null;
            bool continues = o?.Signal is { } s && !o.SceneCut && (episode.Count == 0 ||
                (Math.Abs(s.CenterX - episode[^1].Signal!.CenterX) < 0.18 && o.T - episode[^1].T < 1.5));
            if (continues)
            {
                episode.Add(o!);
                missing = 0;
                continue;
            }
            if (o is not null && o.Signal is null && !o.SceneCut && episode.Count > 0 && ++missing <= maxMissing)
                continue;

            if (episode.Count >= 2 && EvaluateSignalEpisode(f, episode) is { } ev)
                yield return ev;
            episode.Clear();
            missing = 0;
            if (o?.Signal is not null && !o.SceneCut) episode.Add(o);
        }
    }

    private static AutoViolationEvent? EvaluateSignalEpisode(List<FrameObs> f, List<FrameObs> ep)
    {
        FrameObs last = ep[^1];
        double tEnd = last.T;
        var tail = ep.Where(o => o.T >= tEnd - 1.6).ToList();
        int redTail = tail.Count(o => o.Signal!.State == TrafficSignalState.Red);
        int yellowTail = tail.Count(o => o.Signal!.State == TrafficSignalState.Yellow);
        int greenTail = tail.Count(o => o.Signal!.State == TrafficSignalState.Green);
        bool red = redTail >= 2 && redTail > greenTail;
        bool yellow = !red && yellowTail >= 2 && yellowTail > greenTail && redTail == 0;
        if (!red && !yellow) return null;
        if (CutBetween(f, ep[0].T, tEnd + 1.5)) return null;

        // The light must really disappear (not just a few missed detections) and the car must keep going.
        bool reappears = f.Any(o => o.T > tEnd + 0.1 && o.T <= tEnd + 2.0 && o.Signal is { } s &&
                                    Math.Abs(s.CenterX - last.Signal!.CenterX) < 0.18);
        if (reappears) return null;
        double movingThrough = MovingFraction(f, tEnd - 1.0, tEnd + 1.5);
        double movingBefore = MovingFraction(f, tEnd - 2.5, tEnd);
        if (movingThrough < 0.7 || movingBefore < 0.6) return null;

        // Stopped at the light while it was red/yellow: only flag if it was still red after moving off
        // (a real-time video normally shows the change to green before the car leaves).
        int stopEnd = -1;
        for (int k = 1; k < ep.Count; k++)
        {
            if (!ep[k].Moving && !ep[k - 1].Moving && ep[k].Signal!.State != TrafficSignalState.Green) stopEnd = k;
        }
        if (stopEnd >= 0)
        {
            int redAfterStop = ep.Skip(stopEnd + 1).Count(o => o.Moving && o.Signal!.State == TrafficSignalState.Red);
            if (!red || redAfterStop < 2) return null;
        }

        double growth = last.Signal!.Area / Math.Max(1e-6, ep[0].Signal!.Area);
        bool nearTop = last.Signal.Box.Y < 0.12;
        bool bigAtExit = last.Signal.Box.Width > 0.045;
        if (growth < 1.3 && !nearTop && !bigAtExit) return null;

        bool arrow = tail.Any(o => o.Signal!.ArrowWithRed);
        double conf = red ? 0.50 : 0.33;
        if (growth >= 2.0) conf += 0.12;
        if (nearTop || bigAtExit) conf += 0.13;
        if (movingThrough >= 0.95) conf += 0.05;
        if (arrow) conf -= 0.2;

        TrafficSignalState targetState = red ? TrafficSignalState.Red : TrafficSignalState.Yellow;
        FrameObs firstState = tail.First(o => o.Signal!.State == targetState);
        FrameObs anchor = tail.FirstOrDefault(o => o.Signal!.State == targetState && o.StopLine.HasValue) ?? firstState;
        ReviewCopy detail = red
            ? new ReviewCopy($"신호등이 적색인 상태({firstState.T:0.0}초~)에서 감속·정지 없이 신호등 아래를 지나간 정황입니다.", $"The car appears to pass under a red light (from {firstState.T:0.0}s) without slowing or stopping.")
            : new ReviewCopy($"황색 신호({firstState.T:0.0}초~)에서 정지하지 않고 진입한 정황입니다. 황색 등화 시 정지선·횡단보도 직전 정지 의무(도로교통법 시행규칙 별표 2) 해당 여부를 확인하세요.", $"The car appears to enter on amber (from {firstState.T:0.0}s) without stopping. Check whether the duty to stop before the stop line or crosswalk on amber applies (Road Traffic Act Enforcement Rules, Annex 2).");
        detail += new ReviewCopy(" 신호등 관측과 차량 움직임을 바탕으로 찾은 구간입니다. 주행 차로에 적용되는 신호와 실제 정지선 통과 시점을 확인하세요.",
            " This segment was flagged from the observed signal and vehicle motion. Verify which signal applies to the lane and when the vehicle crossed the stop line.");
        if (anchor.StopLine.HasValue)
            detail += new ReviewCopy(" 기준 프레임에 AI가 찾은 정지선 위치를 표시했습니다.",
                " The estimated stop-line location is marked in the reference frame.");
        if (arrow) detail += new ReviewCopy(" 좌회전 화살표가 함께 켜져 있어 직진·좌회전 여부를 확인해야 합니다.", " A left-turn arrow is also lit, so check whether the car went straight or turned left.");

        return new AutoViolationEvent
        {
            Kind = AutoViolationKind.SignalViolation,
            Subject = AutoViolationSubject.RecordingVehicle,
            StartMs = Ms(Math.Max(0, firstState.T - 2.0)),
            EndMs = Ms(tEnd + 1.5),
            AnchorMs = Ms(anchor.T),
            Confidence = Math.Clamp(conf, 0, 0.95),
            LocalizedTitle = red ? new ReviewCopy("신호위반 의심 (적색 통과)", "Possible red-light violation") : new ReviewCopy("황색 신호 진입 의심", "Possible entry on amber"),
            LocalizedDetail = detail,
            SignalBox = anchor.Signal!.Box,
            StopLineBox = anchor.StopLine is Rect stop
                ? new NormalizedRect(stop.X, stop.Y, stop.Width, stop.Height)
                : null
        };
    }

    /// <summary>
    /// The camera sits roughly on the car's centre line, so when the yellow centre line that was on
    /// the left slides under the bottom-centre of the view, the camera car is straddling/over it.
    /// </summary>
    private static IEnumerable<AutoViolationEvent> FindEgoCenterLineCrossings(List<FrameObs> f)
    {
        var xs = new double?[f.Count];
        for (int i = 0; i < f.Count; i++)
        {
            // Median of three suppresses single-frame Hough flips.
            var win = new List<double>();
            for (int k = Math.Max(0, i - 1); k <= Math.Min(f.Count - 1, i + 1); k++)
                if (f[k].Lane is { } l && !f[k].SceneCut) win.Add(l.BottomX);
            xs[i] = f[i].Lane is not null && win.Count >= 2 ? win.OrderBy(v => v).ElementAt(win.Count / 2) : null;
        }

        int i0 = 0;
        while (i0 < f.Count)
        {
            if (xs[i0] is not double x || x < 0.47) { i0++; continue; }
            int j = i0;
            double maxX = x;
            while (j + 1 < f.Count && (xs[j + 1] is null ? f[j + 1].T - f[j].T < 0.7 : xs[j + 1] >= 0.42))
            {
                j++;
                if (xs[j] is double xx) maxX = Math.Max(maxX, xx);
            }
            int over = Enumerable.Range(i0, j - i0 + 1).Count(k => xs[k] is >= 0.47);
            double tStart = f[i0].T, tEnd = f[j].T;

            // It must have been a normal left-side centre line shortly before.
            var before = Enumerable.Range(0, i0).Where(k => f[k].T >= tStart - 3.0 && xs[k] is double b && b <= 0.36).ToList();
            bool cut = CutBetween(f, tStart - 3.0, tEnd);
            // A car crossing the line makes it slide gradually across the bottom of the view; a jump from
            // far left to the middle between two samples is a different yellow object, not the same line.
            bool gradual = before.Count > 0 && IsGradual(xs, f, before[^1], j);
            if (over >= 2 && before.Count >= 2 && gradual && !cut && MovingFraction(f, tStart - 0.5, tEnd) >= 0.6)
            {
                FrameObs anchor = f[before[^1]];
                var laneFrames = Enumerable.Range(i0, j - i0 + 1).Select(k => f[k].Lane).OfType<LaneObs>().ToList();
                bool dashed = LaneLooksDashed(laneFrames);
                bool uTurnZone = f.Count(o => o.UTurnZone && !o.SceneCut && o.T >= tStart - 4.0 && o.T <= tEnd + 2.0) >= 2;
                double conf = 0.48 + (maxX >= 0.6 ? 0.17 : 0) + (tEnd - tStart >= 1.0 ? 0.1 : 0) - (dashed ? 0.15 : 0) - (uTurnZone ? 0.15 : 0);
                ReviewCopy detail = new ReviewCopy($"왼쪽에 있던 황색 중앙선이 차량 아래(화면 중앙 {maxX * 100:0}% 위치)까지 넘어왔습니다. 약 {Math.Max(0.3, tEnd - tStart):0.0}초 지속.", $"The yellow center line on the left moved under the car (to {maxX * 100:0}% across the frame) for about {Math.Max(0.3, tEnd - tStart):0.0}s.");
                if (dashed) detail += new ReviewCopy(" 황색 점선으로 보여 앞지르기 허용 구간일 수 있습니다.", " The line looks dashed, so overtaking may be allowed here.");
                if (uTurnZone) detail += new ReviewCopy(" 유턴구역선 노면 표시가 함께 관찰되어 유턴 허용 구간일 수 있습니다.", " U-turn zone markings were also seen, so a U-turn may be allowed here.");
                LaneObs al = anchor.Lane!;
                yield return new AutoViolationEvent
                {
                    Kind = AutoViolationKind.CenterLineCrossing,
                    Subject = AutoViolationSubject.RecordingVehicle,
                    StartMs = Ms(Math.Max(0, anchor.T)),
                    EndMs = Ms(tEnd + 1.0),
                    AnchorMs = Ms(anchor.T),
                    Confidence = Math.Clamp(conf, 0, 0.9),
                    LocalizedTitle = new ReviewCopy("중앙선 침범 의심 (촬영 차량)", "Possible center line crossing (camera car)"),
                    LocalizedDetail = detail,
                    LineNormalized = (new Point(al.XAt(al.TopY), al.TopY), new Point(al.BottomX, LaneRefY))
                };
            }
            i0 = j + 1;
        }
    }

    private static bool IsGradual(double?[] xs, List<FrameObs> f, int from, int to)
    {
        double? prev = null;
        double prevT = 0;
        for (int k = from; k <= to; k++)
        {
            if (xs[k] is not double x) continue;
            if (prev is double p && Math.Abs(x - p) > 0.16 + 0.12 * Math.Max(0, f[k].T - prevT - 0.4)) return false;
            prev = x;
            prevT = f[k].T;
        }
        return true;
    }

    internal sealed class Track
    {
        public int Id;
        public readonly List<(FrameObs Frame, NormalizedRect Box)> Obs = new();
        public NormalizedRect Last => Obs[^1].Box;
        /// <summary>Cumulative camera shift (fraction of width) at each observation, parallel to <see cref="Obs"/>.</summary>
        public readonly List<double> CameraAt = new();
    }

    private static double Iou(NormalizedRect a, NormalizedRect b)
    {
        double x0 = Math.Max(a.X, b.X), y0 = Math.Max(a.Y, b.Y);
        double x1 = Math.Min(a.X + a.Width, b.X + b.Width), y1 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        double inter = Math.Max(0, x1 - x0) * Math.Max(0, y1 - y0);
        double union = a.Width * a.Height + b.Width * b.Height - inter;
        return union <= 0 ? 0 : inter / union;
    }

    /// <summary>Seconds a track survives without a matching detection (occlusion, missed detection).</summary>
    private const double TrackMaxGapSec = 1.5;

    /// <summary>
    /// Predicts where a track's box is at time <paramref name="t"/>: constant velocity of centre and size from the
    /// last two observations (damped, clamped) plus the camera's horizontal scenery shift since the last observation.
    /// </summary>
    internal static NormalizedRect PredictBox(Track track, double t, double cameraNow)
    {
        var (lastFrame, last) = track.Obs[^1];
        double dt = t - lastFrame.T;
        double vx = 0, vy = 0, vw = 0, vh = 0;
        if (track.Obs.Count >= 2)
        {
            var (prevFrame, prev) = track.Obs[^2];
            double span = lastFrame.T - prevFrame.T;
            if (span > 1e-3 && span <= TrackMaxGapSec)
            {
                // Own motion only: remove the scenery shift the camera caused between the two observations.
                double camera = track.CameraAt.Count == track.Obs.Count ? track.CameraAt[^1] - track.CameraAt[^2] : 0;
                vx = ((last.X + last.Width / 2) - (prev.X + prev.Width / 2) - camera) / span;
                vy = ((last.Y + last.Height / 2) - (prev.Y + prev.Height / 2)) / span;
                vw = (last.Width - prev.Width) / span;
                vh = (last.Height - prev.Height) / span;
            }
        }
        // Damp the velocity: detections jitter, and a wrong prediction must not overshoot past the true box.
        double k = 0.85 * Math.Min(dt, 1.0);
        double w = Math.Clamp(last.Width + vw * k, last.Width * 0.6, last.Width * 1.6);
        double h = Math.Clamp(last.Height + vh * k, last.Height * 0.6, last.Height * 1.6);
        double cameraShiftX = track.CameraAt.Count == track.Obs.Count ? cameraNow - track.CameraAt[^1] : 0;
        double cx = last.X + last.Width / 2 + Math.Clamp(vx * k, -0.25, 0.25) + cameraShiftX;
        double cy = last.Y + last.Height / 2 + Math.Clamp(vy * k, -0.15, 0.15);
        return new NormalizedRect(cx - w / 2, cy - h / 2, w, h);
    }

    /// <summary>
    /// Association score between a predicted track box and a detection: IoU when they overlap; otherwise a small
    /// score from centre distance relative to box size (low sample rates leave fast or near cars without overlap).
    /// 0 = not allowed.
    /// </summary>
    internal static double AssociationScore(NormalizedRect predicted, NormalizedRect box, bool hasVelocity = true)
    {
        double sizeRatio = Math.Sqrt(box.Width * box.Height / Math.Max(1e-9, predicted.Width * predicted.Height));
        if (sizeRatio < 0.55 || sizeRatio > 1.8) return 0;
        double iou = Iou(predicted, box);
        if (iou >= 0.15) return iou;
        double dx = (box.X + box.Width / 2) - (predicted.X + predicted.Width / 2);
        double dy = (box.Y + box.Height / 2) - (predicted.Y + predicted.Height / 2);
        double scale = Math.Max(predicted.Width, box.Width);
        double d = Math.Sqrt(dx * dx + dy * dy) / Math.Max(1e-6, scale);
        if (d < 0.6) return 0.15 * (1 - d / 0.6);
        // A track seen once has no velocity yet: allow a sideways jump (crossing traffic at a low sample rate) when
        // the box stays on the same image row with nearly the same size. Scores below any overlap-based match.
        if (!hasVelocity && sizeRatio is > 0.75 and < 1.33 && Math.Abs(dy) < 0.5 * Math.Max(predicted.Height, box.Height))
        {
            double side = Math.Abs(dx) / Math.Max(1e-6, scale);
            if (side < 2.0) return 0.05 * (1 - side / 2.0);
        }
        return 0;
    }

    /// <summary>
    /// Multi-object vehicle tracker (SORT/ByteTrack-style for low sample rates): motion prediction with camera
    /// yaw compensation, globally best-first one-to-one association, and tracks kept alive through short gaps.
    /// </summary>
    internal static List<Track> BuildVehicleTracks(List<FrameObs> f)
    {
        var all = new List<Track>();
        var active = new List<Track>();
        double cumulativeShift = 0;
        int nextId = 1;
        foreach (FrameObs o in f)
        {
            if (o.SceneCut) active.Clear();
            active.RemoveAll(t => o.T - t.Obs[^1].Frame.T > TrackMaxGapSec);
            cumulativeShift += o.ShiftX;

            // Camera shift accumulated since each track was last seen.
            var predicted = new Dictionary<Track, NormalizedRect>(active.Count);
            foreach (Track t in active)
                predicted[t] = PredictBox(t, o.T, cumulativeShift);

            var pairs = new List<(double Score, Track Track, int Box)>();
            for (int b = 0; b < o.Vehicles.Count; b++)
                foreach (Track t in active)
                {
                    double s = AssociationScore(predicted[t], o.Vehicles[b], hasVelocity: t.Obs.Count >= 2);
                    // Prefer tracks seen recently when scores tie.
                    if (s > 0) pairs.Add((s - 0.01 * (o.T - t.Obs[^1].Frame.T), t, b));
                }

            var usedTracks = new HashSet<Track>();
            var usedBoxes = new HashSet<int>();
            foreach (var (_, track, b) in pairs.OrderByDescending(p => p.Score))
            {
                if (usedTracks.Contains(track) || usedBoxes.Contains(b)) continue;
                track.Obs.Add((o, o.Vehicles[b]));
                track.CameraAt.Add(cumulativeShift);
                usedTracks.Add(track);
                usedBoxes.Add(b);
            }
            for (int b = 0; b < o.Vehicles.Count; b++)
            {
                if (usedBoxes.Contains(b)) continue;
                var track = new Track { Id = nextId++ };
                track.Obs.Add((o, o.Vehicles[b]));
                track.CameraAt.Add(cumulativeShift);
                active.Add(track);
                all.Add(track);
            }
        }
        return all;
    }

    /// <summary>
    /// Other vehicles: the bottom-centre of a tracked car changes side of the yellow centre line
    /// (oncoming car drifting into our side, or a car ahead overtaking across it).
    /// </summary>
    internal static IEnumerable<AutoViolationEvent> FindOtherVehicleCenterLineCrossings(List<FrameObs> f, List<Track> tracks)
    {
        foreach (Track t in tracks)
        {
            if (t.Obs.Count < 4) continue;
            var sides = new List<(FrameObs Frame, NormalizedRect Box, double Dx)>();
            foreach (var (frame, box) in t.Obs)
            {
                if (frame.Lane is not { } lane || lane.BottomX > 0.5) continue;
                double by = box.Y + box.Height;
                if (by < 0.5 || by > 0.97 || box.Width > 0.55 || by < lane.TopY) continue;
                double cx = box.X + box.Width / 2;
                sides.Add((frame, box, cx - lane.XAt(by)));
            }
            if (sides.Count < 4) continue;

            const double margin = 0.03;
            for (int k = 2; k < sides.Count - 1; k++)
            {
                bool wasLeft = sides[k - 1].Dx < -margin && sides[k - 2].Dx < -margin;
                bool wasRight = sides[k - 1].Dx > margin && sides[k - 2].Dx > margin;
                bool nowRight = sides[k].Dx > margin && sides[k + 1].Dx > margin;
                bool nowLeft = sides[k].Dx < -margin && sides[k + 1].Dx < -margin;
                if (!((wasLeft && nowRight) || (wasRight && nowLeft))) continue;
                if (sides[k + 1].Frame.T - sides[k - 2].Frame.T > 4.0) continue;

                var anchor = sides[k - 1];
                double t0 = sides[k - 2].Frame.T, t1 = sides[k + 1].Frame.T;
                bool dashed = LaneLooksDashed(new[] { sides[k - 1].Frame.Lane!, sides[k].Frame.Lane! });
                bool uTurnZone = f.Count(o => o.UTurnZone && !o.SceneCut && o.T >= t0 - 3.0 && o.T <= t1 + 1.5) >= 2;
                bool intoOurSide = wasLeft;
                double conf = 0.42 + (intoOurSide ? 0.08 : 0) - (dashed ? 0.12 : 0) - (uTurnZone ? 0.12 : 0);
                ReviewCopy detail = intoOurSide
                    ? new ReviewCopy("맞은편(중앙선 왼쪽)에 있던 차량이 촬영 차량 쪽 차로로 넘어온 정황입니다.", "An oncoming vehicle (left of the center line) appears to cross into the camera car's lane.")
                    : new ReviewCopy("앞쪽 차량이 황색 중앙선을 넘어 반대 차로로 진입한 정황(앞지르기·유턴 등)입니다.", "A vehicle ahead appears to cross the yellow center line into the opposite lane (overtaking, U-turn, etc.).");
                if (dashed) detail += new ReviewCopy(" 황색 점선으로 보여 앞지르기 허용 구간일 수 있습니다.", " The line looks dashed, so overtaking may be allowed here.");
                if (uTurnZone) detail += new ReviewCopy(" 유턴구역선 노면 표시가 함께 관찰되어 유턴 허용 구간일 수 있습니다.", " U-turn zone markings were also seen, so a U-turn may be allowed here.");
                LaneObs al = anchor.Frame.Lane!;
                yield return new AutoViolationEvent
                {
                    Kind = AutoViolationKind.CenterLineCrossing,
                    Subject = AutoViolationSubject.OtherVehicle,
                    StartMs = Ms(anchor.Frame.T),
                    EndMs = Ms(t1 + 1.0),
                    AnchorMs = Ms(anchor.Frame.T),
                    Confidence = Math.Clamp(conf, 0, 0.8),
                    LocalizedTitle = new ReviewCopy("중앙선 침범 의심 (다른 차량)", "Possible center line crossing (other vehicle)"),
                    LocalizedDetail = detail,
                    VehicleBox = anchor.Box,
                    LineNormalized = (new Point(al.XAt(al.TopY), al.TopY), new Point(al.BottomX, LaneRefY))
                };
                break;
            }
        }
    }

    private static bool LaneLooksDashed(IReadOnlyList<LaneObs> observations)
    {
        int dotted = observations.Count(lane => lane.ModelDashed == true);
        int solid = observations.Count(lane => lane.ModelDashed == false);
        if (dotted >= 2 && solid == 0) return true;
        if (solid >= 2 && dotted == 0) return false;
        return observations.Count == 0 || observations.Average(lane => lane.Coverage) < 0.55;
    }

    /// <summary>
    /// Rule #4: detects vehicles crossing a solid white / no-lane-change line or overtaking and cutting
    /// closely in front of an adjacent vehicle.
    /// </summary>
    internal static IEnumerable<AutoViolationEvent> FindOvertakingEvents(List<FrameObs> f, List<Track> tracks)
    {
        var flaggedTrackEnds = new Dictionary<int, double>();
        // (a) Crossing a solid white lane / no-lane-change line
        foreach (Track t in tracks)
        {
            if (t.Obs.Count < 4) continue;
            var sides = new List<(FrameObs Frame, NormalizedRect Box, (Point Start, Point End) Line, double Dx)>();
            foreach (var (frame, box) in t.Obs)
            {
                if (frame.SolidWhiteLane is not { } sl) continue;
                double dy = sl.End.Y - sl.Start.Y;
                if (Math.Abs(dy) < 0.08) continue;
                double by = box.Y + box.Height;
                if (by < 0.50 || by > 0.97 || box.Width > 0.55) continue;
                double lx = sl.Start.X + (sl.End.X - sl.Start.X) / dy * (by - sl.Start.Y);
                sides.Add((frame, box, sl, (box.X + box.Width / 2) - lx));
            }
            if (sides.Count < 4) continue;

            const double margin = 0.03;
            var sig = sides.Where(s => Math.Abs(s.Dx) > margin).ToList();
            if (sig.Count < 4) continue;

            for (int k = 2; k < sig.Count - 1; k++)
            {
                bool wasLeft = sig[k - 1].Dx < -margin && sig[k - 2].Dx < -margin;
                bool wasRight = sig[k - 1].Dx > margin && sig[k - 2].Dx > margin;
                bool nowRight = sig[k].Dx > margin && sig[k + 1].Dx > margin;
                bool nowLeft = sig[k].Dx < -margin && sig[k + 1].Dx < -margin;
                if (!((wasLeft && nowRight) || (wasRight && nowLeft))) continue;
                double t0 = sig[k - 2].Frame.T, t1 = sig[k + 1].Frame.T;
                if (t1 - t0 > 4.0 || CutBetween(f, t0, t1)) continue;
                var window = sig.GetRange(k - 2, 4);
                // The crossing must come from the vehicle moving over one stable line. When the "dominant" solid
                // line switches to another marking, or the camera itself turns, the side flips without any crossing.
                double LineXAt(((Point Start, Point End) Line, NormalizedRect Box) s)
                {
                    double ldy = s.Line.End.Y - s.Line.Start.Y;
                    return s.Line.Start.X + (s.Line.End.X - s.Line.Start.X) / ldy * (s.Box.Y + s.Box.Height - s.Line.Start.Y);
                }
                var lineXs = window.Select(s => LineXAt((s.Line, s.Box))).ToList();
                if (lineXs.Max() - lineXs.Min() > 0.05) continue;
                // Far-away vehicles near the vanishing point sit on the line's extension and flip sides on noise.
                if (window.Min(s => s.Box.Width) < 0.04) continue;
                // Temporal vote on the line type (lane-tracking practice: accept "solid" only when it persists):
                // a dashed line whose gaps flicker into a "solid" mask on a few frames must not count as solid.
                var around = f.Where(o => !o.SceneCut && o.T >= t0 - 1.0 && o.T <= t1 + 1.0).ToList();
                if (around.Count >= 4 && around.Count(o => o.SolidWhiteLane is not null) < around.Count * 0.6) continue;

                var anchor = sig[k - 1];
                bool noChangeMarking = f.Count(o => o.NoLaneChangeLine && !o.SceneCut && o.T >= t0 - 4.0 && o.T <= t1 + 1.5) >= 1;
                NormalizedRect? peer = tracks.Where(o => o.Id != t.Id)
                    .SelectMany(o => o.Obs)
                    .Where(o => Math.Abs(o.Frame.T - anchor.Frame.T) <= 0.3 && Math.Abs((o.Box.Y + o.Box.Height) - (anchor.Box.Y + anchor.Box.Height)) < 0.25)
                    .OrderBy(o => Math.Abs(o.Box.X - anchor.Box.X))
                    .Select(o => (NormalizedRect?)o.Box)
                    .FirstOrDefault();

                double conf = 0.44 + (noChangeMarking ? 0.15 : 0) + (peer.HasValue ? 0.08 : 0);
                ReviewCopy detail = new ReviewCopy(
                    "차량이 백색 실선 구간을 가로질러 진로를 변경·끼어들기한 정황입니다.",
                    "A vehicle appears to cross a solid white lane line during a lane change or cut-in.");
                if (noChangeMarking)
                    detail += new ReviewCopy(" 진로변경제한선 노면 표시도 함께 관찰되었습니다.", " No-lane-change road markings were also detected.");
                detail += new ReviewCopy(" 실제 진행 방향과 금지 구간·앞지르기 여부를 영상에서 확인하세요.", " Verify travel direction and whether lane changes or passing were prohibited.");

                flaggedTrackEnds[t.Id] = t1;
                yield return new AutoViolationEvent
                {
                    Kind = AutoViolationKind.OvertakingViolation,
                    Subject = AutoViolationSubject.OtherVehicle,
                    StartMs = Ms(anchor.Frame.T),
                    EndMs = Ms(t1 + 1.0),
                    AnchorMs = Ms(anchor.Frame.T),
                    Confidence = Math.Clamp(conf, 0, 0.85),
                    LocalizedTitle = new ReviewCopy("실선 차로변경·끼어들기 의심", "Possible solid-line lane change or cut-in"),
                    LocalizedDetail = detail,
                    VehicleBox = anchor.Box,
                    ComparisonVehicleBox = peer,
                    LineNormalized = anchor.Line
                };
                break;
            }
        }

        // (b) Two-vehicle depth-order reversal + close lateral cut-in ahead of the camera car
        for (int aIdx = 0; aIdx < tracks.Count; aIdx++)
        {
            Track ta = tracks[aIdx];
            if (ta.Obs.Count < 4) continue;
            for (int bIdx = 0; bIdx < tracks.Count; bIdx++)
            {
                if (aIdx == bIdx) continue;
                Track tb = tracks[bIdx];
                if (tb.Obs.Count < 4) continue;

                var common = new List<(FrameObs Frame, NormalizedRect A, NormalizedRect B)>();
                foreach (var (fa, ba) in ta.Obs)
                {
                    if (ba.Y + ba.Height < 0.45 || ba.Y + ba.Height > 0.96 || ba.Width > 0.55) continue;
                    var matchB = tb.Obs.FirstOrDefault(ob => Math.Abs(ob.Frame.T - fa.T) <= 0.25 &&
                        ob.Box.Y + ob.Box.Height >= 0.45 && ob.Box.Y + ob.Box.Height <= 0.96 && ob.Box.Width <= 0.55);
                    if (matchB.Frame is not null) common.Add((fa, ba, matchB.Box));
                }
                if (common.Count < 4) continue;

                double tStart = common[0].Frame.T, tEnd = common[^1].Frame.T;
                if (tEnd - tStart < 1.0 || tEnd - tStart > 6.5 || CutBetween(f, tStart, tEnd)) continue;
                if (flaggedTrackEnds.TryGetValue(ta.Id, out double prevEnd) && tStart <= prevEnd + 2.0) continue;

                double By(NormalizedRect r) => r.Y + r.Height;
                double Cx(NormalizedRect r) => r.X + r.Width / 2;

                // Early: A is closer to camera (larger bottom-Y) in an adjacent lane; Late: A pulls ahead of B (smaller bottom-Y) and merges near B's lateral corridor.
                double earlyDy = By(common[0].A) - By(common[0].B);
                double lateDy = By(common[^1].A) - By(common[^1].B);
                double earlyGapX = Math.Abs(Cx(common[0].A) - Cx(common[0].B));
                double lateGapX = Math.Abs(Cx(common[^1].A) - Cx(common[^1].B));
                double lateralShift = Math.Abs(Cx(common[^1].A) - Cx(common[0].A));
                if (earlyDy < 0.025 || lateDy > -0.020 || earlyGapX < 0.08 || lateGapX > 0.16 || lateralShift < 0.09)
                    continue;
                if (common[^1].A.Width < 0.04) continue;

                var mid = common[common.Count / 2];
                // Passing and changing lanes across a dashed line is legal. Only a solid line that lies inside the
                // lateral path vehicle A actually swept (not e.g. the road-edge line) makes this a candidate.
                double xLo = Math.Min(Cx(common[0].A), Cx(common[^1].A)), xHi = Math.Max(Cx(common[0].A), Cx(common[^1].A));
                bool crossedSolid = common.Any(c =>
                {
                    if (c.Frame.SolidWhiteLane is not { } sl || c.Frame.SceneCut) return false;
                    double dy = sl.End.Y - sl.Start.Y;
                    if (Math.Abs(dy) < 0.08) return false;
                    double lx = sl.Start.X + (sl.End.X - sl.Start.X) / dy * (By(c.A) - sl.Start.Y);
                    return lx > xLo + 0.01 && lx < xHi - 0.01;
                });
                bool noChangeMarking = f.Any(o => o.NoLaneChangeLine && !o.SceneCut && o.T >= tStart - 2.0 && o.T <= tEnd + 1.0);
                if (!crossedSolid && !noChangeMarking) continue;
                double conf = 0.42 + (lateGapX <= 0.11 ? 0.08 : 0) + (crossedSolid ? 0.12 : 0) + (noChangeMarking ? 0.06 : 0);
                ReviewCopy detail = new ReviewCopy(
                    $"옆 차로 차량이 비교 차량 앞쪽으로 빠르게 진입하며 순서가 바뀐 정황입니다 ({tStart:0.0}초~{tEnd:0.0}초).",
                    $"A vehicle from an adjacent lane moved ahead of another vehicle and changed order ({tStart:0.0}s–{tEnd:0.0}s).");
                if (crossedSolid || noChangeMarking)
                    detail += new ReviewCopy(" 실선·진로변경제한선 표시가 함께 관찰되었습니다.", " Solid line or no-lane-change markings were also present.");
                detail += new ReviewCopy(" 앞지르기 방법·끼어들기 금지 또는 안전거리 확보 여부를 확인하세요.", " Check passing rules, cut-in prohibitions, and safe following distance.");

                flaggedTrackEnds[ta.Id] = tEnd;
                yield return new AutoViolationEvent
                {
                    Kind = AutoViolationKind.OvertakingViolation,
                    Subject = AutoViolationSubject.OtherVehicle,
                    StartMs = Ms(tStart),
                    EndMs = Ms(tEnd + 1.0),
                    AnchorMs = Ms(mid.Frame.T),
                    Confidence = Math.Clamp(conf, 0, 0.85),
                    LocalizedTitle = new ReviewCopy("앞지르기·끼어들기 의심", "Possible overtaking or cut-in"),
                    LocalizedDetail = detail,
                    VehicleBox = mid.A,
                    ComparisonVehicleBox = mid.B,
                    LineNormalized = mid.Frame.SolidWhiteLane
                };
                break;
            }
        }
    }

    /// <summary>
    /// Korean rule since 2022: a driver must stop when a pedestrian is crossing or about to cross a
    /// crosswalk. Flag samples where a person stands on/at the zebra in front while the camera car
    /// or another vehicle keeps moving through the crosswalk without stopping.
    /// </summary>
    internal static IEnumerable<AutoViolationEvent> FindCrosswalkPedestrianEvents(List<FrameObs> f, List<Track> tracks)
    {
        static bool HasPedestrianAtCrosswalk(FrameObs o, CrosswalkObs cw, out NormalizedRect matchedPed, out bool onZebra)
        {
            foreach (NormalizedRect p in o.Pedestrians)
            {
                double footY = p.Y + p.Height, footX = p.X + p.Width / 2;
                bool nearY = footY >= cw.Top - 0.06 && footY <= cw.Bottom + 0.04;
                bool nearX = footX >= cw.Left - 0.12 && footX <= cw.Right + 0.12;
                if (!nearY || !nearX) continue;
                onZebra = footX >= cw.Left && footX <= cw.Right && footY >= cw.Top && footY <= cw.Bottom;
                matchedPed = p;
                return true;
            }
            matchedPed = default;
            onZebra = false;
            return false;
        }

        // 1. Camera car
        var hits = new List<(FrameObs Frame, NormalizedRect Ped, bool OnZebra)>();
        foreach (FrameObs o in f)
        {
            if (o.Crosswalk is not { } cw || o.SceneCut || !o.Moving) continue;
            if ((cw.Top + cw.Bottom) / 2 < 0.55) continue;
            if (HasPedestrianAtCrosswalk(o, cw, out NormalizedRect ped, out bool hitOnZebra))
                hits.Add((o, ped, hitOnZebra));
        }

        int i = 0;
        while (i < hits.Count)
        {
            int j = i;
            while (j + 1 < hits.Count && hits[j + 1].Frame.T - hits[j].Frame.T <= 1.2) j++;
            double t0 = hits[i].Frame.T, t1 = hits[j].Frame.T;
            int count = j - i + 1;
            // The car must not stop afterwards (a stop right after the zebra comes into view is compliant).
            if (count >= 2 && !CutBetween(f, t0, t1 + 1.5) && MovingFraction(f, t0, t1 + 1.5) >= 0.75)
            {
                bool onZebra = Enumerable.Range(i, count).Any(k => hits[k].OnZebra);
                bool redSurface = f.Count(o => o.RedSurface && !o.SceneCut && o.T >= t0 - 3 && o.T <= t1 + 1) >= 2;
                bool aiSchoolMark = f.Count(o => o.SchoolZoneMarking && !o.SceneCut && o.T >= t0 - 5 && o.T <= t1 + 2) >= 2;
                bool school = redSurface || aiSchoolMark;
                double conf = 0.42 + (onZebra ? 0.15 : 0) + (count >= 3 ? 0.08 : 0) + (school ? 0.1 : 0) + (aiSchoolMark ? 0.06 : 0);
                var anchor = onZebra ? hits.Skip(i).Take(count).First(hit => hit.OnZebra) : hits[i];
                CrosswalkObs cw = anchor.Frame.Crosswalk!;
                ReviewCopy detail = (onZebra
                        ? new ReviewCopy("횡단보도 위에 보행자가 있는 동안 촬영 차량이 정지하지 않고 통과한 정황입니다.", "The camera car appears to drive through while a pedestrian is on the crosswalk.")
                        : new ReviewCopy("횡단보도 부근(건너려는 위치)에 보행자가 있는데 촬영 차량이 일시정지하지 않은 정황입니다.", "A pedestrian is about to cross, and the camera car appears not to stop."))
                    + new ReviewCopy(" 보행자 통행·통행하려는 때 일시정지 의무(도로교통법 제27조) 해당 여부를 확인하세요.", " Check whether the duty to stop for crossing pedestrians applies (Road Traffic Act, Article 27).");
                if (aiSchoolMark) detail += new ReviewCopy(" 어린이보호구역 노면 표시가 함께 확인되었습니다.", " School-zone road markings were also detected.");
                else if (redSurface) detail += new ReviewCopy(" 적색 노면이 보여 어린이보호구역일 수 있습니다(미끄럼방지 포장일 수도 있음).", " Red road surface suggests a school zone (it may also be anti-skid paving).");
                yield return new AutoViolationEvent
                {
                    Kind = AutoViolationKind.CrosswalkPedestrian,
                    Subject = AutoViolationSubject.RecordingVehicle,
                    StartMs = Ms(Math.Max(0, t0 - 1.0)),
                    EndMs = Ms(t1 + 1.5),
                    AnchorMs = Ms(anchor.Frame.T),
                    Confidence = Math.Clamp(conf, 0, 0.9),
                    LocalizedTitle = school ? new ReviewCopy("보행자 보호의무 위반 의심 (어린이보호구역 추정)", "Possible failure to yield to a pedestrian (likely school zone)") : new ReviewCopy("횡단보도 보행자 보호의무 위반 의심", "Possible failure to yield at a crosswalk"),
                    LocalizedDetail = detail,
                    CrosswalkBox = new NormalizedRect(cw.Left, cw.Top, cw.Right - cw.Left, cw.Bottom - cw.Top),
                    PedestrianBox = anchor.Ped,
                    HasPossibleSchoolZoneContext = school
                };
            }
            i = j + 1;
        }

        // 2. Other tracked vehicles moving across the crosswalk while a pedestrian is on/at it
        foreach (Track t in tracks)
        {
            if (t.Obs.Count < 2) continue;
            var vehHits = new List<(FrameObs Frame, NormalizedRect Veh, NormalizedRect Ped, bool OnZebra)>();
            foreach (var (frame, box) in t.Obs)
            {
                if (frame.Crosswalk is not { } cw || frame.SceneCut) continue;
                if ((cw.Top + cw.Bottom) / 2 < 0.48) continue;
                double vx = box.X + box.Width / 2, vy = box.Y + box.Height;
                if (vx < cw.Left - 0.05 || vx > cw.Right + 0.05 || vy < cw.Top - 0.05 || vy > cw.Bottom + 0.06) continue;
                if (HasPedestrianAtCrosswalk(frame, cw, out NormalizedRect ped, out bool hitOnZebra))
                    vehHits.Add((frame, box, ped, hitOnZebra));
            }
            if (vehHits.Count < 2) continue;
            double totalShift = 0;
            for (int k = 1; k < vehHits.Count; k++)
            {
                double dx = (vehHits[k].Veh.X + vehHits[k].Veh.Width / 2) - (vehHits[k - 1].Veh.X + vehHits[k - 1].Veh.Width / 2);
                double dy = (vehHits[k].Veh.Y + vehHits[k].Veh.Height) - (vehHits[k - 1].Veh.Y + vehHits[k - 1].Veh.Height);
                totalShift += Math.Sqrt(dx * dx + dy * dy);
            }
            double t0 = vehHits[0].Frame.T, t1 = vehHits[^1].Frame.T;
            if (totalShift < 0.015 || t1 - t0 > 5.0 || CutBetween(f, t0, t1)) continue;
            bool onZebra = vehHits.Any(h => h.OnZebra);
            bool school = f.Count(o => (o.RedSurface || o.SchoolZoneMarking) && !o.SceneCut && o.T >= t0 - 3 && o.T <= t1 + 1) >= 2;
            var anchor = onZebra ? vehHits.First(h => h.OnZebra) : vehHits[0];
            CrosswalkObs cwAnchor = anchor.Frame.Crosswalk!;
            double conf = 0.40 + (onZebra ? 0.14 : 0) + (vehHits.Count >= 3 ? 0.06 : 0) + (school ? 0.08 : 0);
            yield return new AutoViolationEvent
            {
                Kind = AutoViolationKind.CrosswalkPedestrian,
                Subject = AutoViolationSubject.OtherVehicle,
                StartMs = Ms(Math.Max(0, t0 - 0.8)),
                EndMs = Ms(t1 + 1.2),
                AnchorMs = Ms(anchor.Frame.T),
                Confidence = Math.Clamp(conf, 0, 0.85),
                LocalizedTitle = school
                    ? new ReviewCopy("보행자 보호의무 위반 의심 (다른 차량 · 어린이보호구역)", "Possible failure to yield (other vehicle · school zone)")
                    : new ReviewCopy("횡단보도 보행자 보호의무 위반 의심 (다른 차량)", "Possible failure to yield at crosswalk (other vehicle)"),
                LocalizedDetail = new ReviewCopy(
                    "보행자가 횡단보도 위·부근에 있는 동안 다른 차량이 정지하지 않고 통과하는 정황입니다. 원근 겹침이 아닌 실제 횡단보도 동시 통과와 차량 정지 여부를 확인하세요.",
                    "Another vehicle appears to drive across the crosswalk while a pedestrian is on or approaching it. Verify that they actually cross paths rather than overlapping in perspective."),
                CrosswalkBox = new NormalizedRect(cwAnchor.Left, cwAnchor.Top, cwAnchor.Right - cwAnchor.Left, cwAnchor.Bottom - cwAnchor.Top),
                PedestrianBox = anchor.Ped,
                VehicleBox = anchor.Veh,
                HasPossibleSchoolZoneContext = school
            };
        }
    }

    /// <summary>
    /// Impact: a strong loud sound that coincides with a sudden jump of the picture. Speed bumps
    /// (very common on Korean roads) shake the picture without a loud bang, so both cues are required.
    /// </summary>
    private static IEnumerable<AutoViolationEvent> FindImpactEvents(List<FrameObs> f, IReadOnlyList<LoudAudioEvent> loud)
    {
        foreach (LoudAudioEvent ev in loud)
        {
            if (!ev.IsStrong) continue;
            double tp = ev.PeakMs / 1000.0;
            var around = f.Where(o => o.T >= tp - 6 && o.T <= tp + 6 && !o.SceneCut).Select(o => o.Motion).OrderBy(v => v).ToList();
            if (around.Count < 6) continue;
            double median = around[around.Count / 2];
            double jolt = f.Where(o => o.T >= tp - 0.7 && o.T <= tp + 1.0).Select(o => o.Motion).DefaultIfEmpty(0).Max();
            if (jolt < Math.Max(9, median * 2.2)) continue;
            double conf = 0.5 + Math.Min(0.2, (ev.RiseDb - AudioLoudnessAnalyzer.StrongRiseDb) / 50.0) + (jolt >= median * 3.5 ? 0.1 : 0);
            yield return new AutoViolationEvent
            {
                Kind = AutoViolationKind.ImpactSuspected,
                Subject = AutoViolationSubject.RecordingVehicle,
                StartMs = Math.Max(0, ev.PeakMs - 3000),
                EndMs = ev.PeakMs + 2000,
                AnchorMs = Math.Max(0, ev.PeakMs - 3000),
                Confidence = Math.Clamp(conf, 0, 0.9),
                LocalizedTitle = new ReviewCopy("충격·사고 의심", "Possible impact or crash"),
                LocalizedDetail = new ReviewCopy($"강한 충격음(+{ev.RiseDb:0} dB)과 화면 급변이 동시에 나타났습니다. 사고 전후 상황을 확인하세요.", $"A loud impact sound (+{ev.RiseDb:0} dB) and a sudden change in the picture occur together. Check what happened before and after.")
            };
        }
    }

    /// <summary>Smaller signs are misread too often (AI Hub 188 check: 91% right at 22 px+, 75% at 15-21 px).</summary>
    private const int MinSpeedSignPx = 18;

    private static void ReadSpeedSign(byte[] bgra, int w, int h, IReadOnlyList<KoreanRoadDetection> kr, FrameObs obs)
    {
        KoreanRoadDetection? sign = kr.Where(d => d.IsSpeedLimitSign && d.PixelBox.Height >= MinSpeedSignPx && d.Confidence >= 0.4f)
            .MaxBy(d => d.PixelBox.Height);
        if (sign is null) return;
        try
        {
            obs.SpeedLimitSign = KoreanPlateOcrService.Instance.ReadSpeedLimitSign(bgra, w, h, sign.PixelBox);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Auto scan: speed sign OCR failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Limit in force over time from speed-limit signs: a value counts once it is read twice within 6 s, and holds
    /// until another confirmed sign. Returns (time from, limit) entries in time order.
    /// </summary>
    private static List<(double From, int Limit)> SignLimitTimeline(List<FrameObs> f)
    {
        var res = new List<(double From, int Limit)>();
        int? active = null;
        int? pending = null;
        double readAt = 0;
        foreach (FrameObs frame in f)
        {
            if (frame.SceneCut)
            {
                if (active.HasValue) res.Add((frame.T, 0));
                active = pending = null;
                continue;
            }
            if (frame.SpeedLimitSign is not int limit) continue;
            if (pending == limit && frame.T - readAt <= 6 && active != limit)
            {
                res.Add((frame.T, limit));
                active = limit;
            }
            pending = limit;
            readAt = frame.T;
        }
        return res;
    }

    private const int SchoolZoneLimitKmh = 30;
    private const int SevereOverLimitKmh = 20;

    /// <summary>
    /// Speeding from the speed the dashcam burns into the picture (GPS). Readings come once per second; a run
    /// needs several consecutive samples over the threshold so a single OCR slip cannot raise an event.
    /// - Known limit: more than 20 km/h over (12대 중과실 3번 기준) for at least 3 s.
    /// - School zone: red pavement seen at least twice within the last 15 s and speed above 30 km/h for 2 s.
    /// </summary>
    internal static IEnumerable<AutoViolationEvent> FindSpeedingEvents(List<FrameObs> f, IReadOnlyList<SpeedSample> speeds, int? limitKmh)
    {
        // Rough (ground-motion only) values are for display; rules use GPS or dash-period speeds.
        List<(double T, int V)> samples = speeds.Where(x => x.Source != SpeedSource.Rough)
            .Select(x => (x.TimeMs / 1000.0, x.Kmh)).ToList();
        if (samples.Count < 2) yield break;
        bool estimated = speeds.Any(x => x.Source == SpeedSource.LaneDash);
        ReviewCopy speedNote = estimated
            ? new ReviewCopy(" 속도는 블랙박스 화면 표시가 없어 차선 점선이 지나가는 주기로 추정한 값입니다(점선 규격·도로 종류 판단에 따라 오차가 있을 수 있음).", " There is no speed on screen, so speed is estimated from how fast lane dashes pass (it may be off depending on dash size and road type).")
            : new ReviewCopy(" 화면 속도는 GPS 값이라 오차가 있을 수 있습니다.", " The on-screen speed comes from GPS and may be slightly off.");
        ReviewCopy speedWhat = estimated ? new ReviewCopy("차선으로 추정한 속도가", "The speed estimated from lane markings") : new ReviewCopy("블랙박스 화면의 속도 표시가", "The speed shown on the dashcam screen");

        var redTimes = f.Where(o => o.RedSurface && !o.SceneCut).Select(o => o.T).ToList();
        var schoolMarkTimes = f.Where(o => o.SchoolZoneMarking && !o.SceneCut).Select(o => o.T).ToList();
        bool SchoolAt(double t) => redTimes.Count(r => r >= t - 15 && r <= t + 2) >= 2 ||
                                   schoolMarkTimes.Count(r => r >= t - 20 && r <= t + 2) >= 2;

        // A limit typed in by the user applies to the whole clip; otherwise each confirmed sign holds until the next.
        var segments = new List<(double From, double To, int Limit, bool FromSign)>();
        if (limitKmh is int u && u > 0)
            segments.Add((double.NegativeInfinity, double.PositiveInfinity, u, false));
        else
        {
            var signs = SignLimitTimeline(f);
            for (int k = 0; k < signs.Count; k++)
            {
                if (signs[k].Limit <= 0) continue;
                segments.Add((signs[k].From, k + 1 < signs.Count ? signs[k + 1].From : double.PositiveInfinity, signs[k].Limit, true));
            }
        }

        foreach (var seg in segments)
        {
            var inSeg = samples.Where(x => x.T >= seg.From && x.T < seg.To).ToList();
            int limit = seg.Limit;
            foreach (var run in Runs(inSeg, x => x.V > limit + SevereOverLimitKmh, minSamples: 3))
            {
                int max = run.Max(x => x.V);
                double t0 = run[0].T, t1 = run[^1].T;
                double conf = 0.55 + Math.Min(0.2, (max - limit - SevereOverLimitKmh) / 50.0) + (run.Count >= 6 ? 0.05 : 0)
                              - (seg.FromSign ? 0.05 : 0) - (estimated ? 0.1 : 0);
                yield return new AutoViolationEvent
                {
                    Kind = AutoViolationKind.Speeding,
                    Subject = AutoViolationSubject.RecordingVehicle,
                    StartMs = Ms(Math.Max(0, t0 - 1)),
                    EndMs = Ms(t1 + 1),
                    AnchorMs = Ms(run.First(x => x.V == max).T),
                    Confidence = Math.Clamp(conf, 0, 0.85),
                    LocalizedTitle = new ReviewCopy($"과속 의심 (최고 {max} km/h, 제한 {limit} km/h)", $"Possible speeding (max {max} km/h, limit {limit} km/h)"),
                    LocalizedDetail = new ReviewCopy($"{speedWhat.Korean} {run.Count}초 동안 제한속도 {limit} km/h보다 20 km/h 넘게 높았습니다", $"{speedWhat.English} stayed more than 20 km/h over the {limit} km/h limit for {run.Count}s") +
                             new ReviewCopy($" (최고 {max} km/h). 제한속도 20 km/h 초과(12대 중과실) 해당 여부를 확인하세요.", $" (max {max} km/h). Check whether this counts as exceeding the limit by more than 20 km/h (a major offense).") +
                             speedNote +
                             (seg.FromSign
                                 ? new ReviewCopy($" 제한속도는 {seg.From:0}초 무렵 지나간 표지판을 AI가 읽은 값이니 표지판 숫자를 확인하세요.", $" The limit was read by AI from a sign passed around {seg.From:0}s, so check the number on the sign.")
                                 : new ReviewCopy(" 제한속도는 사용자가 입력한 값입니다.", " The limit was entered by the user."))
                };
            }
        }

        foreach (var run in Runs(samples, s => s.V > SchoolZoneLimitKmh && SchoolAt(s.T), minSamples: 2))
        {
            int max = run.Max(s => s.V);
            double t0 = run[0].T, t1 = run[^1].T;
            bool hasAiMarking = schoolMarkTimes.Count(r => r >= t0 - 20 && r <= t1 + 2) >= 2;
            double conf = 0.42 + Math.Min(0.15, (max - SchoolZoneLimitKmh) / 60.0) + (run.Count >= 4 ? 0.05 : 0)
                          + (hasAiMarking ? 0.08 : 0) - (estimated ? 0.05 : 0);
            ReviewCopy cueDesc = hasAiMarking
                ? new ReviewCopy($"어린이보호구역 노면 표시가 확인된 구간에서 {speedWhat.Korean} {run.Count}초 동안 30 km/h를 넘었습니다 (최고 {max} km/h).",
                    $"Where school-zone road markings were detected, {speedWhat.English.ToLowerInvariant()} stayed over 30 km/h for {run.Count}s (max {max} km/h).")
                : new ReviewCopy($"적색 노면이 반복해서 보이는 구간에서 {speedWhat.Korean} {run.Count}초 동안 30 km/h를 넘었습니다 (최고 {max} km/h).",
                    $"Where red road surface keeps appearing, {speedWhat.English.ToLowerInvariant()} stayed over 30 km/h for {run.Count}s (max {max} km/h).");
            yield return new AutoViolationEvent
            {
                Kind = AutoViolationKind.SchoolZoneSpeeding,
                Subject = AutoViolationSubject.RecordingVehicle,
                StartMs = Ms(Math.Max(0, t0 - 2)),
                EndMs = Ms(t1 + 1),
                AnchorMs = Ms(run.First(s => s.V == max).T),
                Confidence = Math.Clamp(conf, 0, 0.78),
                LocalizedTitle = new ReviewCopy($"어린이보호구역 과속 의심 (최고 {max} km/h)", $"Possible school-zone speeding (max {max} km/h)"),
                LocalizedDetail = cueDesc +
                         new ReviewCopy(" 어린이보호구역 안전운전의무(12대 중과실) 해당 여부를 확인하세요.", " Check whether the school-zone safe driving duty (a major offense) applies.") + (estimated ? speedNote : new ReviewCopy("", "")) +
                         new ReviewCopy(" 적색 노면은 미끄럼방지 포장일 수도 있으니 보호구역 표지판·노면 문구로 확인이 필요합니다.", " Red paving may also be anti-skid surface, so confirm with school-zone signs or road markings."),
                HasPossibleSchoolZoneContext = true
            };
        }
    }

    /// <summary>
    /// Rule #12: road debris/falling cargo (AI Hub 178/179) and unsecured/overloaded truck hazards (AI Hub 530).
    /// Only attributes an obstacle to a vehicle when a preceding track passed near the obstacle within 3 s.
    /// </summary>
    internal static IEnumerable<AutoViolationEvent> FindCargoHazardEvents(List<FrameObs> f, List<Track> tracks)
    {
        // (a) Road debris sequences
        var activeDebris = new List<List<(FrameObs Frame, NormalizedRect Box)>>();
        var finishedDebris = new List<List<(FrameObs Frame, NormalizedRect Box)>>();
        foreach (FrameObs o in f)
        {
            if (o.SceneCut)
            {
                finishedDebris.AddRange(activeDebris);
                activeDebris.Clear();
                continue;
            }
            for (int i = activeDebris.Count - 1; i >= 0; i--)
            {
                if (o.T - activeDebris[i][^1].Frame.T > 1.5)
                {
                    finishedDebris.Add(activeDebris[i]);
                    activeDebris.RemoveAt(i);
                }
            }
            var used = new HashSet<int>();
            foreach (NormalizedRect box in o.Debris)
            {
                int best = -1;
                double bestScore = 0;
                double bx = box.X + box.Width / 2, by = box.Y + box.Height / 2;
                for (int i = 0; i < activeDebris.Count; i++)
                {
                    if (used.Contains(i)) continue;
                    NormalizedRect prev = activeDebris[i][^1].Box;
                    double iou = Iou(prev, box);
                    double dist = Math.Sqrt(Math.Pow(bx - (prev.X + prev.Width / 2), 2) + Math.Pow(by - (prev.Y + prev.Height / 2), 2));
                    double score = iou >= 0.20 ? 1.0 + iou : dist <= 0.08 ? 1.0 - dist : 0;
                    if (score > bestScore) { bestScore = score; best = i; }
                }
                if (best >= 0) { activeDebris[best].Add((o, box)); used.Add(best); }
                else { activeDebris.Add(new List<(FrameObs, NormalizedRect)> { (o, box) }); used.Add(activeDebris.Count - 1); }
            }
        }
        finishedDebris.AddRange(activeDebris);

        foreach (var seq in finishedDebris)
        {
            if (seq.Count < 2) continue;
            double t0 = seq[0].Frame.T, t1 = seq[^1].Frame.T;
            if (CutBetween(f, t0, t1)) continue;
            var anchor = seq[0];
            double dx = anchor.Box.X + anchor.Box.Width / 2;
            double dy = anchor.Box.Y + anchor.Box.Height;
            NormalizedRect? priorVehicle = tracks
                .SelectMany(tr => tr.Obs)
                .Where(o => o.Frame.T >= t0 - 3.0 && o.Frame.T <= t0 + 0.3 &&
                            Math.Abs((o.Box.X + o.Box.Width / 2) - dx) <= 0.22 &&
                            (o.Box.Y + o.Box.Height) <= dy + 0.08)
                .OrderByDescending(o => o.Frame.T)
                .Select(o => (NormalizedRect?)o.Box)
                .FirstOrDefault();

            bool hasOrigin = priorVehicle.HasValue;
            double conf = 0.44 + (seq.Count >= 3 ? 0.08 : 0) + (hasOrigin ? 0.14 : 0);
            ReviewCopy title = hasOrigin
                ? new ReviewCopy("화물 낙하·도로 장애물 의심", "Possible fallen cargo or road debris")
                : new ReviewCopy("도로 위 낙하물·장애물 단서", "Road obstacle or debris cue");
            ReviewCopy detail = hasOrigin
                ? new ReviewCopy(
                    "선행 차량이 통과한 직후 도로 위에서 장애물(상자·돌·적재물 등)이 연속 감지되었습니다. 낙하 순간과 원인 차량 여부를 영상에서 확인하세요.",
                    "A static road obstacle was detected repeatedly right after a preceding vehicle passed. Check the video for when it fell and which vehicle dropped it.")
                : new ReviewCopy(
                    "도로 위 정적 장애물(상자·돌·적재물 등)이 연속 감지되었습니다. 영상에서 선행 차량 낙하 여부는 확인되지 않았으므로 전방 구간을 함께 검토하세요.",
                    "A static road obstacle was detected repeatedly on the roadway without an observed drop from a vehicle. Review earlier frames to check its origin.");

            yield return new AutoViolationEvent
            {
                Kind = AutoViolationKind.CargoHazard,
                Subject = hasOrigin ? AutoViolationSubject.OtherVehicle : AutoViolationSubject.RecordingVehicle,
                StartMs = Ms(Math.Max(0, t0 - 1.5)),
                EndMs = Ms(t1 + 1.0),
                AnchorMs = Ms(anchor.Frame.T),
                Confidence = Math.Clamp(conf, 0, 0.85),
                LocalizedTitle = title,
                LocalizedDetail = detail,
                HazardBox = anchor.Box,
                VehicleBox = priorVehicle
            };
        }

        // (b) Unsecured / overloaded truck hazard detections (AI Hub 530)
        var activeCargo = new List<(CargoHazardClass Kind, List<(FrameObs Frame, NormalizedRect Box)> Obs)>();
        var finishedCargo = new List<(CargoHazardClass Kind, List<(FrameObs Frame, NormalizedRect Box)> Obs)>();
        foreach (FrameObs o in f)
        {
            if (o.SceneCut)
            {
                finishedCargo.AddRange(activeCargo);
                activeCargo.Clear();
                continue;
            }
            for (int i = activeCargo.Count - 1; i >= 0; i--)
            {
                if (o.T - activeCargo[i].Obs[^1].Frame.T > 1.5)
                {
                    finishedCargo.Add(activeCargo[i]);
                    activeCargo.RemoveAt(i);
                }
            }
            foreach (var (box, kind) in o.CargoHazards)
            {
                int best = -1;
                double bestIou = 0.25;
                for (int i = 0; i < activeCargo.Count; i++)
                {
                    if (activeCargo[i].Kind != kind) continue;
                    double iou = Iou(activeCargo[i].Obs[^1].Box, box);
                    if (iou > bestIou) { bestIou = iou; best = i; }
                }
                if (best >= 0) activeCargo[best].Obs.Add((o, box));
                else activeCargo.Add((kind, new List<(FrameObs, NormalizedRect)> { (o, box) }));
            }
        }
        finishedCargo.AddRange(activeCargo);

        foreach (var (kind, seq) in finishedCargo)
        {
            if (seq.Count < 3) continue;
            double t0 = seq[0].Frame.T, t1 = seq[^1].Frame.T;
            if (CutBetween(f, t0, t1)) continue;
            var anchor = seq[seq.Count / 2];
            bool unsecured = kind == CargoHazardClass.UnsecuredCargo;
            yield return new AutoViolationEvent
            {
                Kind = AutoViolationKind.CargoHazard,
                Subject = AutoViolationSubject.OtherVehicle,
                StartMs = Ms(t0),
                EndMs = Ms(t1 + 1.0),
                AnchorMs = Ms(anchor.Frame.T),
                Confidence = Math.Clamp(0.45 + (seq.Count >= 5 ? 0.12 : 0), 0, 0.85),
                LocalizedTitle = unsecured
                    ? new ReviewCopy("화물 적재불량·덮개 미조치 의심", "Possible unsecured cargo or open cover")
                    : new ReviewCopy("화물 과적·규격 초과 의심", "Possible overloaded cargo"),
                LocalizedDetail = unsecured
                    ? new ReviewCopy("화물차 적재함 덮개 개방 또는 고정 미비 정황이 연속 관찰되었습니다. 도로교통법 제39조 적재물 추락 방지 조치 여부를 확인하세요.",
                        "An open cargo cover or unsecured load was detected repeatedly. Check compliance with cargo-securing duties (Road Traffic Act, Article 39).")
                    : new ReviewCopy("화물차 적재물 높이·폭·길이 초과 또는 불법 적재 정황이 연속 관찰되었습니다.",
                        "Possible oversized or overloaded cargo was detected repeatedly on a truck."),
                VehicleBox = anchor.Box
            };
        }
    }

    /// <summary>
    /// Rule #5: passing across a railroad crossing (alternating barrier or parallel rail tracks) without stopping.
    /// </summary>
    internal static IEnumerable<AutoViolationEvent> FindRailroadCrossingEvents(List<FrameObs> f, List<Track> tracks)
    {
        var hits = f.Where(o => o.Railroad is not null && !o.SceneCut).ToList();
        int i = 0;
        while (i < hits.Count)
        {
            int j = i;
            while (j + 1 < hits.Count && hits[j + 1].T - hits[j].T <= 1.2) j++;
            double t0 = hits[i].T, t1 = hits[j].T;
            int count = j - i + 1;
            if (count >= 2 && !CutBetween(f, t0 - 2.0, t1 + 0.5))
            {
                FrameObs anchor = hits.Skip(i).Take(count).MaxBy(o => o.Railroad!.BarrierScore + o.Railroad!.TrackScore)!;
                var window = f.Where(o => !o.SceneCut && o.T >= t0 - 2.0 && o.T <= t1 + 0.5).ToList();
                bool hasStopSpeed = window.Any(o => o.SpeedKmh is int sp && sp <= 2);
                double minMotion = window.Count > 0 ? window.Min(o => o.Motion) : 0;
                if (!hasStopSpeed && MovingFraction(f, t0 - 2.0, t1 + 0.5) >= 0.75 && minMotion >= MovingMotion * 0.75)
                {
                    RailroadObs rr = anchor.Railroad!;
                    double conf = 0.48 + (rr.BarrierScore >= 0.55 && rr.TrackScore >= 0.40 ? 0.16 : 0.06) +
                                  (count >= 3 ? 0.08 : 0) + (anchor.StopLine.HasValue ? 0.08 : 0);
                    double ry = rr.RailY;
                    Rect? stopRect = rr.CrossingBox ?? anchor.StopLine;
                    yield return new AutoViolationEvent
                    {
                        Kind = AutoViolationKind.RailroadCrossingViolation,
                        Subject = AutoViolationSubject.RecordingVehicle,
                        StartMs = Ms(Math.Max(0, t0 - 1.5)),
                        EndMs = Ms(t1 + 1.0),
                        AnchorMs = Ms(anchor.T),
                        Confidence = Math.Clamp(conf, 0, 0.84),
                        LocalizedTitle = new ReviewCopy("철길건널목 일시정지 미준수 의심 (촬영 차량)", "Possible failure to stop at railroad crossing (camera car)"),
                        LocalizedDetail = new ReviewCopy(
                            $"철길건널목 차단기·선로 정황({t0:0.0}초~{t1:0.0}초) 접근 중 감속·일시정지 없이 통과한 정황입니다. 도로교통법 제24조 건널목 앞 일시정지 의무 및 차단기 작동 여부를 확인하세요.",
                            $"The camera car appears to pass through a railroad crossing ({t0:0.0}s–{t1:0.0}s) without making a full stop. Check compliance with the mandatory stop before railroad tracks (Road Traffic Act, Article 24)."),
                        StopLineBox = stopRect is Rect sr ? new NormalizedRect(sr.X, sr.Y, sr.Width, sr.Height) : null,
                        LineNormalized = (new Point(0.22, ry), new Point(0.78, ry))
                    };
                }
            }
            i = j + 1;
        }

        foreach (Track tr in tracks)
        {
            if (tr.Obs.Count < 3) continue;
            var rrObs = tr.Obs.Where(o => o.Frame.Railroad is not null && !o.Frame.SceneCut).ToList();
            if (rrObs.Count < 3) continue;
            double railY = rrObs.Average(o => o.Frame.Railroad!.RailY);
            double minBy = rrObs.Min(o => o.Box.Y + o.Box.Height);
            double maxBy = rrObs.Max(o => o.Box.Y + o.Box.Height);
            if (!(minBy <= railY + 0.02 && maxBy >= railY - 0.02)) continue;
            double firstBy = rrObs[0].Box.Y + rrObs[0].Box.Height;
            double lastBy = rrObs[^1].Box.Y + rrObs[^1].Box.Height;
            if (Math.Abs(lastBy - firstBy) < 0.03) continue;

            bool paused = false;
            for (int k = 1; k < rrObs.Count; k++)
            {
                double dt = rrObs[k].Frame.T - rrObs[k - 1].Frame.T;
                double disp = Math.Sqrt(
                    Math.Pow((rrObs[k].Box.X + rrObs[k].Box.Width * 0.5) - (rrObs[k - 1].Box.X + rrObs[k - 1].Box.Width * 0.5), 2) +
                    Math.Pow((rrObs[k].Box.Y + rrObs[k].Box.Height) - (rrObs[k - 1].Box.Y + rrObs[k - 1].Box.Height), 2));
                if (dt >= 0.3 && disp < 0.012) { paused = true; break; }
            }
            if (paused) continue;

            var anchor = rrObs[rrObs.Count / 2];
            double t0 = rrObs[0].Frame.T, t1 = rrObs[^1].Frame.T;
            if (CutBetween(f, t0, t1)) continue;
            yield return new AutoViolationEvent
            {
                Kind = AutoViolationKind.RailroadCrossingViolation,
                Subject = AutoViolationSubject.OtherVehicle,
                StartMs = Ms(Math.Max(0, t0 - 0.5)),
                EndMs = Ms(t1 + 1.0),
                AnchorMs = Ms(anchor.Frame.T),
                Confidence = Math.Clamp(0.46 + (rrObs.Count >= 4 ? 0.10 : 0), 0, 0.82),
                LocalizedTitle = new ReviewCopy("철길건널목 통과 위반 의심 (다른 차량)", "Possible railroad crossing violation (other vehicle)"),
                LocalizedDetail = new ReviewCopy(
                    "전방 차량이 철길건널목 선로 구간을 일시정지 없이 통과한 정황입니다. 정지선 앞 일시정지 여부와 차단기·경보기 상태를 확인하세요.",
                    "A vehicle ahead appears to drive across railroad tracks without stopping before the crossing line."),
                VehicleBox = anchor.Box,
                LineNormalized = (new Point(0.22, railY), new Point(0.78, railY))
            };
        }
    }

    /// <summary>
    /// Rule #9: tracked vehicle or camera car encroaching across a detected sidewalk/curb boundary.
    /// </summary>
    internal static IEnumerable<AutoViolationEvent> FindSidewalkIntrusionEvents(List<FrameObs> f, List<Track> tracks)
    {
        foreach (Track tr in tracks)
        {
            if (tr.Obs.Count < 4) continue;
            var first = tr.Obs[0].Box;
            var last = tr.Obs[^1].Box;
            double totalDisp = Math.Sqrt(
                Math.Pow((last.X + last.Width * 0.5) - (first.X + first.Width * 0.5), 2) +
                Math.Pow((last.Y + last.Height) - (first.Y + first.Height), 2));
            if (totalDisp < 0.035) continue;

            var sides = new List<(FrameObs Frame, NormalizedRect Box, SidewalkObs Curb, double Dx)>();
            foreach (var (frame, box) in tr.Obs)
            {
                if (frame.Sidewalk is not { } curb || frame.SceneCut) continue;
                double by = box.Y + box.Height;
                if (by < 0.50 || by > 0.96 || box.Width > 0.55) continue;
                double cx = box.X + box.Width * 0.5;
                double lx = curb.XAt(by);
                double dx = curb.IsRightSide ? (lx - cx) : (cx - lx);
                sides.Add((frame, box, curb, dx));
            }
            if (sides.Count < 4) continue;

            const double margin = 0.025;
            var sig = sides.Where(s => Math.Abs(s.Dx) > margin).ToList();
            if (sig.Count < 4) continue;

            for (int k = 2; k < sig.Count - 1; k++)
            {
                bool wasRoad = sig[k - 2].Dx > margin && sig[k - 1].Dx > margin;
                bool nowSidewalk = sig[k].Dx < -margin && sig[k + 1].Dx < -margin;
                if (!wasRoad || !nowSidewalk) continue;
                double t0 = sig[k - 2].Frame.T, t1 = sig[k + 1].Frame.T;
                if (t1 - t0 > 5.0 || CutBetween(f, t0, t1)) continue;

                var anchor = sig[k];
                NormalizedRect? nearPed = anchor.Frame.Pedestrians
                    .OrderBy(p => Math.Abs((p.X + p.Width * 0.5) - (anchor.Box.X + anchor.Box.Width * 0.5)))
                    .Cast<NormalizedRect?>()
                    .FirstOrDefault();
                double conf = 0.46 + (anchor.Curb.HasPedestrian ? 0.14 : 0) + (sig[k + 1].Dx < -0.05 ? 0.08 : 0);
                yield return new AutoViolationEvent
                {
                    Kind = AutoViolationKind.SidewalkIntrusion,
                    Subject = AutoViolationSubject.OtherVehicle,
                    StartMs = Ms(t0),
                    EndMs = Ms(t1 + 1.0),
                    AnchorMs = Ms(anchor.Frame.T),
                    Confidence = Math.Clamp(conf, 0, 0.85),
                    LocalizedTitle = new ReviewCopy("보도(인도) 침범 의심 (다른 차량)", "Possible sidewalk intrusion (other vehicle)"),
                    LocalizedDetail = new ReviewCopy(
                        "차도 측에 있던 차량이 보도 경계선(연석)을 넘어 보도 방향으로 진입한 정황입니다. 출입로·주차장 진출입 예외 해당 여부 및 보행자 안전을 확인하세요.",
                        "A moving vehicle appears to cross the curb line from the roadway onto the sidewalk side. Check driveway access rules and pedestrian safety."),
                    VehicleBox = anchor.Box,
                    PedestrianBox = nearPed,
                    LineNormalized = (anchor.Curb.Start, anchor.Curb.End)
                };
                break;
            }
        }

        var curbHits = f.Where(o => o.Sidewalk is not null && o.Crosswalk is null && !o.SceneCut && o.Moving).ToList();
        int i = 0;
        while (i < curbHits.Count)
        {
            int j = i;
            while (j + 1 < curbHits.Count && curbHits[j + 1].T - curbHits[j].T <= 1.2 &&
                   curbHits[j + 1].Sidewalk!.IsRightSide == curbHits[i].Sidewalk!.IsRightSide)
                j++;
            if (j - i + 1 >= 2)
            {
                SidewalkObs sFirst = curbHits[i].Sidewalk!;
                SidewalkObs sLast = curbHits[j].Sidewalk!;
                double xFirst = sFirst.End.X, xLast = sLast.End.X;
                bool sweptInward = sFirst.IsRightSide
                    ? (xLast >= 0.28 && xLast <= 0.72 && xFirst - xLast >= 0.10)
                    : (xLast >= 0.28 && xLast <= 0.72 && xLast - xFirst >= 0.10);
                if (sweptInward && !CutBetween(f, curbHits[i].T, curbHits[j].T))
                {
                    FrameObs anchor = curbHits[j];
                    yield return new AutoViolationEvent
                    {
                        Kind = AutoViolationKind.SidewalkIntrusion,
                        Subject = AutoViolationSubject.RecordingVehicle,
                        StartMs = Ms(Math.Max(0, curbHits[i].T - 0.5)),
                        EndMs = Ms(curbHits[j].T + 1.0),
                        AnchorMs = Ms(anchor.T),
                        Confidence = Math.Clamp(0.45 + (sLast.HasPedestrian ? 0.15 : 0), 0, 0.78),
                        LocalizedTitle = new ReviewCopy("보도(인도) 침범 의심 (촬영 차량)", "Possible sidewalk intrusion (camera car)"),
                        LocalizedDetail = new ReviewCopy(
                            "주행 중 보도 경계선이 차량 전방 중앙부 안쪽으로 진입한 정황입니다. 도로 외 구역(보도·갓길) 횡단 여부를 확인하세요.",
                            "The sidewalk curb boundary moved inside the camera car's central path while moving. Verify whether the vehicle mounted the sidewalk."),
                        LineNormalized = (sLast.Start, sLast.End)
                    };
                }
            }
            i = j + 1;
        }
    }

    /// <summary>
    /// Rule #10: asymmetric single-flank door opening change coupled with vehicle departure motion.
    /// </summary>
    internal static IEnumerable<AutoViolationEvent> FindOpenDoorDepartureEvents(List<FrameObs> f, List<Track> tracks)
    {
        static double PatchL1Diff(float[] a, float[] b)
        {
            if (a.Length == 0 || a.Length != b.Length) return 0;
            double sum = 0;
            for (int k = 0; k < a.Length; k++) sum += Math.Abs(a[k] - b[k]);
            return sum / a.Length;
        }

        foreach (Track tr in tracks)
        {
            if (tr.Obs.Count < 5) continue;
            double tStart = tr.Obs[0].Frame.T, tEnd = tr.Obs[^1].Frame.T;
            if (tEnd - tStart < 1.2 || CutBetween(f, tStart, tEnd)) continue;

            var matched = new List<(FrameObs Frame, NormalizedRect Box, VehicleAppearance App)>();
            foreach (var (frame, box) in tr.Obs)
            {
                VehicleAppearance? best = frame.VehicleAppearances
                    .Where(a => Iou(a.Box, box) >= 0.5)
                    .MaxBy(a => Iou(a.Box, box));
                if (best is not null) matched.Add((frame, box, best));
            }
            if (matched.Count < 5) continue;

            double c0x = matched[0].Box.X + matched[0].Box.Width * 0.5;
            double c0y = matched[0].Box.Y + matched[0].Box.Height * 0.5;
            double initDisp = Math.Sqrt(
                Math.Pow((matched[1].Box.X + matched[1].Box.Width * 0.5) - c0x, 2) +
                Math.Pow((matched[1].Box.Y + matched[1].Box.Height * 0.5) - c0y, 2));
            if (initDisp > 0.030) continue;

            int len = matched[0].App.LeftFlank.Length;
            if (len == 0) continue;
            var baseLeft = new float[len];
            var baseRight = new float[len];
            for (int p = 0; p < len; p++)
            {
                baseLeft[p] = (matched[0].App.LeftFlank[p] + matched[1].App.LeftFlank[p]) * 0.5f;
                baseRight[p] = (matched[0].App.RightFlank[p] + matched[1].App.RightFlank[p]) * 0.5f;
            }
            double ar0 = Math.Max(0.2, (matched[0].Box.Width / Math.Max(0.02, matched[0].Box.Height) +
                                        matched[1].Box.Width / Math.Max(0.02, matched[1].Box.Height)) * 0.5);

            int hitLeft = 0, hitRight = 0;
            double maxDisp = 0;
            (FrameObs Frame, NormalizedRect Box, bool LeftSide)? anchor = null;

            for (int k = 2; k < matched.Count; k++)
            {
                NormalizedRect b = matched[k].Box;
                double leftDiff = PatchL1Diff(baseLeft, matched[k].App.LeftFlank);
                double rightDiff = PatchL1Diff(baseRight, matched[k].App.RightFlank);
                double ar = b.Width / Math.Max(0.02, b.Height);
                double aspectJump = ar / ar0;
                double disp = Math.Sqrt(Math.Pow((b.X + b.Width * 0.5) - c0x, 2) + Math.Pow((b.Y + b.Height * 0.5) - c0y, 2));
                maxDisp = Math.Max(maxDisp, disp);

                bool leftAsym = (leftDiff >= 0.13 && leftDiff >= rightDiff + 0.05) ||
                                (aspectJump >= 1.15 && leftDiff >= 0.09 && rightDiff < leftDiff * 0.75);
                bool rightAsym = (rightDiff >= 0.13 && rightDiff >= leftDiff + 0.05) ||
                                 (aspectJump >= 1.15 && rightDiff >= 0.09 && leftDiff < rightDiff * 0.75);
                if (leftAsym) { hitLeft++; anchor ??= (matched[k].Frame, b, true); }
                if (rightAsym) { hitRight++; anchor ??= (matched[k].Frame, b, false); }
            }

            if (Math.Max(hitLeft, hitRight) < 2 || maxDisp < 0.035 || anchor is null) continue;
            var (ancFrame, ancBox, isLeftDoor) = anchor.Value;
            double doorW = Math.Clamp(ancBox.Width * 0.30, 0.02, ancBox.Width * 0.45);
            NormalizedRect doorBox = new(
                isLeftDoor ? Math.Max(0, ancBox.X - doorW * 0.25) : Math.Min(1.0 - doorW, ancBox.X + ancBox.Width - doorW * 0.75),
                ancBox.Y + ancBox.Height * 0.15,
                doorW,
                ancBox.Height * 0.70);

            NormalizedRect? nearPed = matched.SelectMany(m => m.Frame.Pedestrians)
                .FirstOrDefault(p => Math.Abs((p.X + p.Width * 0.5) - (doorBox.X + doorBox.Width * 0.5)) <= 0.10);
            bool hasPed = nearPed is { Width: > 0 };
            double conf = 0.44 + (maxDisp >= 0.06 ? 0.10 : 0) + (Math.Max(hitLeft, hitRight) >= 3 ? 0.08 : 0) + (hasPed ? 0.14 : 0);

            yield return new AutoViolationEvent
            {
                Kind = AutoViolationKind.OpenDoorDeparture,
                Subject = AutoViolationSubject.OtherVehicle,
                StartMs = Ms(tStart),
                EndMs = Ms(tEnd + 1.0),
                AnchorMs = Ms(ancFrame.T),
                Confidence = Math.Clamp(conf, 0, 0.82),
                LocalizedTitle = new ReviewCopy("개문 발차(문 열림 출발) 의심", "Possible open-door departure"),
                LocalizedDetail = new ReviewCopy(
                    "정차 차량 측면 도어 영역에 비대칭 형태·밝기 변화가 나타난 뒤 차량이 이동을 시작한 정황입니다. 승객 하차·탑승 완료 전 발차(도로교통법 제49조·승객 추락방지 의무) 여부를 확인하세요.",
                    "An asymmetric change on one side of a stopped vehicle was followed by departure motion. Check whether doors were closed before moving (passenger fall prevention)."),
                VehicleBox = ancBox,
                DoorBox = doorBox,
                PedestrianBox = hasPed ? nearPed : null
            };
        }
    }

    /// <summary>
    /// Rule #8 indirect cue: repeated lateral weaving oscillations (>= 3 reversals) of a tracked vehicle.
    /// Never concludes drunk/drowsy driving.
    /// </summary>
    internal static IEnumerable<AutoViolationEvent> FindIrregularWeavingEvents(List<FrameObs> f, List<Track> tracks)
    {
        foreach (Track tr in tracks)
        {
            if (tr.Obs.Count < 8) continue;
            // Subtract the camera's own yaw (estimated from the background) so ego steering is not read as weaving.
            bool hasCamera = tr.CameraAt.Count == tr.Obs.Count;
            var valid = tr.Obs
                .Select((o, i) => (o.Frame, Box: hasCamera ? o.Box with { X = o.Box.X - (tr.CameraAt[i] - tr.CameraAt[0]) } : o.Box))
                .Where(o => !o.Frame.SceneCut && o.Box.Width is >= 0.05 and <= 0.55 && o.Box.Y + o.Box.Height >= 0.45).ToList();
            if (valid.Count < 8) continue;

            AutoViolationEvent? bestForTrack = null;
            for (int start = 0; start <= valid.Count - 8; start++)
            {
                int end = start + 7;
                while (end + 1 < valid.Count && valid[end + 1].Frame.T - valid[start].Frame.T <= 7.5)
                    end++;

                double winT0 = valid[start].Frame.T, winT1 = valid[end].Frame.T;
                if (winT1 - winT0 < 3.0 || CutBetween(f, winT0, winT1)) continue;

                var win = valid.Skip(start).Take(end - start + 1).ToList();
                var motions = win.Select(o => o.Frame.Motion).OrderBy(v => v).ToList();
                if (motions[motions.Count / 2] >= 28.0) continue;
                // In slow queues detector-box jitter looks like weaving; only judge while traffic is actually flowing.
                if (win.Count(o => o.Frame.Moving) < win.Count * 0.7) continue;

                // Reject if ego car itself is steering/changing lanes strongly in this window.
                var egoLanes = win.Where(o => o.Frame.Lane is not null).Select(o => o.Frame.Lane!.BottomX).ToList();
                if (egoLanes.Count >= 3 && egoLanes.Max() - egoLanes.Min() >= 0.08) continue;

                // Require smooth frame-to-frame lateral progression (no bbox/ID snaps or gaps).
                bool smooth = true;
                for (int k = 1; k < win.Count; k++)
                {
                    if (win[k].Frame.T - win[k - 1].Frame.T > 1.5 ||
                        Math.Abs((win[k].Box.X + win[k].Box.Width * 0.5) - (win[k - 1].Box.X + win[k - 1].Box.Width * 0.5)) > 0.085)
                    {
                        smooth = false;
                        break;
                    }
                }
                if (!smooth) continue;

                // Time-based linear detrend so curved lanes or steady lane changes do not look like weaving.
                double meanT = win.Average(o => o.Frame.T);
                double meanX = win.Average(o => o.Box.X + o.Box.Width * 0.5);
                double num = 0, den = 0;
                foreach (var (fr, box) in win)
                {
                    double dt = fr.T - meanT;
                    num += dt * ((box.X + box.Width * 0.5) - meanX);
                    den += dt * dt;
                }
                double slope = den > 1e-6 ? num / den : 0;
                List<double> detrended = win.Select(o => (o.Box.X + o.Box.Width * 0.5) - (meanX + slope * (o.Frame.T - meanT))).ToList();

                double peakToPeak = detrended.Max() - detrended.Min();
                double avgW = win.Average(o => o.Box.Width);
                if (peakToPeak < Math.Max(0.075, avgW * 0.55) || peakToPeak > 0.28) continue;

                double hysteresis = Math.Max(0.032, avgW * 0.30);
                int reversals = 0, lastDir = 0;
                double anchorLat = detrended[0];
                for (int k = 1; k < detrended.Count; k++)
                {
                    double diff = detrended[k] - anchorLat;
                    if (Math.Abs(diff) >= hysteresis)
                    {
                        int dir = diff > 0 ? 1 : -1;
                        if (lastDir != 0 && dir != lastDir) reversals++;
                        lastDir = dir;
                        anchorLat = detrended[k];
                    }
                }

                if (reversals < 3) continue;
                var mid = win[win.Count / 2];
                double conf = Math.Clamp(0.42 + Math.Min(0.18, (reversals - 3) * 0.06) + (peakToPeak >= 0.10 ? 0.10 : 0), 0, 0.75);
                if (bestForTrack is null || conf > bestForTrack.Confidence)
                {
                    bestForTrack = new AutoViolationEvent
                    {
                        Kind = AutoViolationKind.IrregularWeaving,
                        Subject = AutoViolationSubject.OtherVehicle,
                        StartMs = Ms(winT0),
                        EndMs = Ms(winT1 + 0.5),
                        AnchorMs = Ms(mid.Frame.T),
                        Confidence = conf,
                        LocalizedTitle = new ReviewCopy($"반복 사행 주행(좌우 흔들림) 참고 ({reversals}회)", $"Repeated lateral weaving reference ({reversals} reversals)"),
                        LocalizedDetail = new ReviewCopy(
                            $"[간접 행동 정황] 전방 차량이 차로 내에서 좌우로 {reversals}회 반복 흔들린(진폭 {peakToPeak * 100:0.0}%) 정황입니다. 영상만으로 음주·졸음 여부를 단정할 수 없으며 이상 주행 참고 구간입니다.",
                            $"[Indirect behavioral cue] A vehicle ahead oscillated laterally {reversals} times (amplitude {peakToPeak * 100:0.0}%). Video alone cannot prove drunk or drowsy driving."),
                        VehicleBox = mid.Box
                    };
                }
            }
            if (bestForTrack is not null) yield return bestForTrack;
        }
    }

    /// <summary>
    /// Rule #1 (other vehicle): while the camera car waits at a red light, a vehicle ahead drives off straight
    /// through the junction (box moves up and shrinks) past the stop line. Right/left turns and cross traffic are
    /// rejected by the lateral-motion limit; a red+arrow head is ignored (the arrow may apply to that lane).
    /// </summary>
    internal static IEnumerable<AutoViolationEvent> FindOtherVehicleRedLightEvents(List<FrameObs> f, List<Track> tracks)
    {
        foreach (Track tr in tracks)
        {
            var red = tr.Obs.Where(o => !o.Frame.SceneCut && !o.Frame.Moving &&
                                        o.Frame.Signal is { State: TrafficSignalState.Red, ArrowWithRed: false } &&
                                        o.Box.Width is >= 0.035 and <= 0.45 &&
                                        o.Box.X + o.Box.Width * 0.5 is >= 0.25 and <= 0.75).ToList();
            if (red.Count < 3) continue;
            var (f0, b0) = red[0];
            var (f1, b1) = red[^1];
            double t0 = f0.T, t1 = f1.T;
            if (t1 - t0 < 0.8 || t1 - t0 > 8.0 || CutBetween(f, t0, t1)) continue;
            // The camera car must really be waiting and the signal head must be one stable head.
            if (MovingFraction(f, t0, t1) > 0.25) continue;
            var heads = red.Select(o => o.Frame.Signal!.CenterX).ToList();
            if (heads.Max() - heads.Min() > 0.15) continue;
            // No green on that head during the move (the car simply left on green).
            if (f.Any(o => o.T >= t0 && o.T <= t1 && o.Signal is { State: TrafficSignalState.Green })) continue;

            double by0 = b0.Y + b0.Height, by1 = b1.Y + b1.Height;
            double cx0 = b0.X + b0.Width * 0.5, cx1 = b1.X + b1.Width * 0.5;
            if (by0 - by1 < 0.05 || b1.Width > b0.Width * 0.78 || Math.Abs(cx1 - cx0) > 0.10) continue;
            int forward = 0;
            for (int k = 1; k < red.Count; k++)
                if (red[k].Box.Y + red[k].Box.Height < red[k - 1].Box.Y + red[k - 1].Box.Height - 0.003) forward++;
            if (forward < (red.Count - 1) * 0.6) continue;

            Rect? stop = red.Select(o => o.Frame.StopLine).FirstOrDefault(s => s.HasValue);
            bool crossedStop = stop is Rect sl && by0 >= sl.Y - 0.02 && by1 < sl.Y - 0.02;
            // Without a stop line, only a car that started close (queued right ahead) counts.
            if (stop is null && b0.Width < 0.08) continue;
            if (stop is not null && !crossedStop) continue;

            double conf = 0.44 + (crossedStop ? 0.14 : 0) + (red.Count >= 5 ? 0.06 : 0) + (b1.Width <= b0.Width * 0.6 ? 0.06 : 0);
            var anchor = red[red.Count / 2];
            yield return new AutoViolationEvent
            {
                Kind = AutoViolationKind.SignalViolation,
                Subject = AutoViolationSubject.OtherVehicle,
                StartMs = Ms(Math.Max(0, t0 - 0.5)),
                EndMs = Ms(t1 + 1.0),
                AnchorMs = Ms(anchor.Frame.T),
                Confidence = Math.Clamp(conf, 0, 0.8),
                LocalizedTitle = new ReviewCopy("신호위반 의심 (다른 차량, 적색 진행)", "Possible red-light violation (other vehicle)"),
                LocalizedDetail = new ReviewCopy(
                    $"촬영 차량이 적색 신호에 정지해 있는 동안({t0:0.0}초~{t1:0.0}초) 전방 차량이 정지선을 지나 교차로 안쪽으로 진행한 정황입니다. 해당 차로에 적용되는 신호(좌회전·우회전 허용 여부)와 긴급자동차 여부를 확인하세요.",
                    $"While the camera car waited at a red light ({t0:0.0}s–{t1:0.0}s), a vehicle ahead drove past the stop line into the junction. Check which signal applies to that lane and whether it was an emergency vehicle."),
                SignalBox = anchor.Frame.Signal!.Box,
                StopLineBox = stop is Rect s2 ? new NormalizedRect(s2.X, s2.Y, s2.Width, s2.Height) : null,
                VehicleBox = anchor.Box
            };
        }
    }

    /// <summary>x (0..1) of a lane segment at y = LaneRefY, or null for near-horizontal segments.</summary>
    private static double? SegmentXAtRef((Point Start, Point End)? seg)
    {
        if (seg is not { } s) return null;
        double dy = s.End.Y - s.Start.Y;
        if (Math.Abs(dy) < 0.08) return null;
        return s.Start.X + (s.End.X - s.Start.X) / dy * (LaneRefY - s.Start.Y);
    }

    /// <summary>
    /// Rule #4 (camera car): a persistent solid white line slides gradually across the bottom-centre of the view,
    /// i.e. the camera car itself changes lanes over a solid line.
    /// </summary>
    internal static IEnumerable<AutoViolationEvent> FindEgoSolidLineChangeEvents(List<FrameObs> f)
    {
        var xs = new double?[f.Count];
        for (int i = 0; i < f.Count; i++)
        {
            if (f[i].SceneCut || SegmentXAtRef(f[i].SolidWhiteLane) is null) continue;
            var win = new List<double>();
            for (int k = Math.Max(0, i - 1); k <= Math.Min(f.Count - 1, i + 1); k++)
                if (!f[k].SceneCut && SegmentXAtRef(f[k].SolidWhiteLane) is double v) win.Add(v);
            if (win.Count >= 2) xs[i] = win.OrderBy(v => v).ElementAt(win.Count / 2);
        }

        double lastEnd = double.NegativeInfinity;
        for (int a = 0; a < f.Count; a++)
        {
            if (xs[a] is not double xa || Math.Abs(xa - 0.5) < 0.14 || f[a].T <= lastEnd) continue;
            int side = xa < 0.5 ? -1 : 1;
            for (int b = a + 1; b < f.Count && f[b].T - f[a].T <= 4.0; b++)
            {
                if (xs[b] is not double xb) continue;
                if (side * (xb - 0.5) > -0.06) continue;          // not yet clearly on the other side
                double t0 = f[a].T, t1 = f[b].T;
                if (CutBetween(f, t0, t1) || !IsGradual(xs, f, a, b)) break;
                if (MovingFraction(f, t0, t1) < 0.7) break;
                var around = f.Where(o => !o.SceneCut && o.T >= t0 - 1.0 && o.T <= t1 + 1.0).ToList();
                double persist = around.Count == 0 ? 0 : around.Count(o => o.SolidWhiteLane is not null) / (double)around.Count;
                if (persist < 0.6) break;
                // A turn at a junction swings every line across the view: require no crosswalk/stop line nearby.
                if (around.Count(o => o.Crosswalk is not null || o.StopLine.HasValue) >= 2) break;
                // The yellow centre line (if seen) must not also sweep: that is the ego centre-line rule instead.
                var yellow = around.Where(o => o.Lane is not null).Select(o => o.Lane!.BottomX).ToList();
                if (yellow.Count >= 2 && yellow.Max() >= 0.47) break;

                bool noChange = f.Count(o => o.NoLaneChangeLine && !o.SceneCut && o.T >= t0 - 4.0 && o.T <= t1 + 1.5) >= 1;
                double conf = 0.46 + (noChange ? 0.15 : 0) + (persist >= 0.8 ? 0.06 : 0);
                var anchorFrame = f[Enumerable.Range(a, b - a + 1).Where(k => xs[k].HasValue)
                    .MinBy(k => Math.Abs(xs[k]!.Value - 0.5))];
                (Point Start, Point End) line = anchorFrame.SolidWhiteLane ?? f[a].SolidWhiteLane!.Value;
                bool carMovedRight = side > 0;   // line moved right->left under the car => the car moved right
                ReviewCopy detail = new ReviewCopy(
                    $"백색 실선이 차량 아래를 {(carMovedRight ? "오른쪽→왼쪽" : "왼쪽→오른쪽")}으로 지나가 촬영 차량이 {(carMovedRight ? "오른쪽" : "왼쪽")} 차로로 실선을 넘어 진로를 변경한 정황입니다({t0:0.0}초~{t1:0.0}초).",
                    $"A solid white line passed under the car, so the camera car appears to change lanes to the {(carMovedRight ? "right" : "left")} across a solid line ({t0:0.0}s–{t1:0.0}s).");
                if (noChange) detail += new ReviewCopy(" 진로변경제한선 노면 표시도 함께 관찰되었습니다.", " No-lane-change road markings were also detected.");
                detail += new ReviewCopy(" 실선 여부와 진로변경 금지 구간인지 영상에서 확인하세요.", " Verify that the line is solid and lane changes are prohibited here.");
                lastEnd = t1 + 2.0;
                yield return new AutoViolationEvent
                {
                    Kind = AutoViolationKind.OvertakingViolation,
                    Subject = AutoViolationSubject.RecordingVehicle,
                    StartMs = Ms(Math.Max(0, t0 - 0.5)),
                    EndMs = Ms(t1 + 1.0),
                    AnchorMs = Ms(anchorFrame.T),
                    Confidence = Math.Clamp(conf, 0, 0.82),
                    LocalizedTitle = new ReviewCopy("실선 진로변경 의심 (촬영 차량)", "Possible solid-line lane change (camera car)"),
                    LocalizedDetail = detail,
                    LineNormalized = line
                };
                break;
            }
        }
    }

    /// <summary>
    /// Rule #8 indirect cue (camera car): the lane line seen from the camera oscillates side to side
    /// (>= 3 reversals within ~8 s) without a lane change. Never concludes drunk/drowsy driving.
    /// </summary>
    internal static IEnumerable<AutoViolationEvent> FindEgoWeavingEvents(List<FrameObs> f)
    {
        var xs = new double?[f.Count];
        for (int i = 0; i < f.Count; i++)
        {
            if (f[i].SceneCut) continue;
            var win = new List<double>();
            for (int k = Math.Max(0, i - 1); k <= Math.Min(f.Count - 1, i + 1); k++)
                if (!f[k].SceneCut && f[k].Lane is { } l) win.Add(l.BottomX);
            if (f[i].Lane is not null && win.Count >= 2) xs[i] = win.OrderBy(v => v).ElementAt(win.Count / 2);
        }

        double lastEnd = double.NegativeInfinity;
        for (int a = 0; a < f.Count; a++)
        {
            if (xs[a] is null || f[a].T <= lastEnd) continue;
            int b = a;
            while (b + 1 < f.Count && f[b + 1].T - f[a].T <= 8.0) b++;
            double t0 = f[a].T, t1 = f[b].T;
            if (t1 - t0 < 3.0) continue;
            var idx = Enumerable.Range(a, b - a + 1).Where(k => xs[k].HasValue).ToList();
            int span = b - a + 1;
            if (idx.Count < 8 || idx.Count < span * 0.8) continue;
            if (CutBetween(f, t0, t1) || MovingFraction(f, t0, t1) < 0.8) continue;
            var vals = idx.Select(k => xs[k]!.Value).ToList();
            if (vals.Max() >= 0.45) continue;                     // crossing the centre line: separate rule
            // Hough jitter jumps 0.05-0.10 between samples; a real sway moves the line smoothly.
            bool smooth = true;
            for (int n = 1; n < idx.Count && smooth; n++)
                smooth = f[idx[n]].T - f[idx[n - 1]].T <= 0.8 && Math.Abs(vals[n] - vals[n - 1]) <= 0.07;
            if (!smooth) continue;

            double meanT = idx.Average(k => f[k].T), meanX = vals.Average();
            double num = 0, den = 0;
            for (int n = 0; n < idx.Count; n++) { double dt = f[idx[n]].T - meanT; num += dt * (vals[n] - meanX); den += dt * dt; }
            double slope = den > 1e-6 ? num / den : 0;
            var det = idx.Select((k, n) => vals[n] - (meanX + slope * (f[k].T - meanT))).ToList();
            double p2p = det.Max() - det.Min();
            if (p2p < 0.12 || p2p > 0.35) continue;

            // Count direction reversals; each leg must last at least two samples (no single-sample flips).
            const double hysteresis = 0.06;
            int reversals = 0, lastDir = 0, legStart = 0;
            double anchorLat = det[0];
            for (int n = 1; n < det.Count; n++)
            {
                double diff = det[n] - anchorLat;
                if (Math.Abs(diff) < hysteresis) continue;
                int dir = diff > 0 ? 1 : -1;
                if (lastDir != 0 && dir != lastDir)
                {
                    if (n - legStart < 2) { reversals = -99; break; }
                    reversals++;
                    legStart = n;
                }
                else if (lastDir == 0) legStart = n;
                lastDir = dir;
                anchorLat = det[n];
            }
            if (reversals < 3) continue;

            lastEnd = t1;
            double conf = Math.Clamp(0.40 + Math.Min(0.15, (reversals - 3) * 0.05) + (p2p >= 0.12 ? 0.08 : 0), 0, 0.7);
            var mid = f[idx[idx.Count / 2]];
            yield return new AutoViolationEvent
            {
                Kind = AutoViolationKind.IrregularWeaving,
                Subject = AutoViolationSubject.RecordingVehicle,
                StartMs = Ms(t0),
                EndMs = Ms(t1 + 0.5),
                AnchorMs = Ms(mid.T),
                Confidence = conf,
                LocalizedTitle = new ReviewCopy($"반복 사행 주행 참고 (촬영 차량, {reversals}회)", $"Repeated weaving reference (camera car, {reversals} reversals)"),
                LocalizedDetail = new ReviewCopy(
                    $"[간접 행동 정황] 황색 중앙선 기준으로 촬영 차량이 차로 안에서 좌우로 {reversals}회 반복 흔들린(진폭 {p2p * 100:0.0}%) 정황입니다. 영상만으로 음주·졸음 여부를 단정할 수 없습니다.",
                    $"[Indirect behavioral cue] Relative to the yellow centre line, the camera car swayed {reversals} times within its lane (amplitude {p2p * 100:0.0}%). Video alone cannot prove drunk or drowsy driving."),
                LineNormalized = mid.Lane is { } ml ? (new Point(ml.XAt(ml.TopY), ml.TopY), new Point(ml.BottomX, LaneRefY)) : null
            };
        }
    }

    /// <summary>
    /// Rule #11 (camera car): inside a school zone (AI school-zone marking, or red paving seen repeatedly) a
    /// pedestrian stands close in the car's path away from a crosswalk (the crosswalk rule covers those) and the
    /// car keeps going without slowing. Child age and injury are for the reviewer to confirm.
    /// </summary>
    internal static IEnumerable<AutoViolationEvent> FindSchoolZonePedestrianEvents(List<FrameObs> f)
    {
        bool MarkingAt(double t) => f.Count(o => o.SchoolZoneMarking && !o.SceneCut && o.T >= t - 20 && o.T <= t + 2) >= 2;
        bool RedAt(double t) => f.Count(o => o.RedSurface && !o.SceneCut && o.T >= t - 10 && o.T <= t + 2) >= 3;
        static NormalizedRect? InPath(FrameObs o) => o.Pedestrians
            .Where(p => p.Y + p.Height >= 0.62 && p.Height >= 0.10 && p.X + p.Width * 0.5 is >= 0.28 and <= 0.72)
            .OrderByDescending(p => p.Height).Cast<NormalizedRect?>().FirstOrDefault();

        var hits = f.Where(o => !o.SceneCut && o.Crosswalk is null && InPath(o) is not null).ToList();
        int i = 0;
        while (i < hits.Count)
        {
            int j = i;
            while (j + 1 < hits.Count && hits[j + 1].T - hits[j].T <= 1.0) j++;
            double t0 = hits[i].T, t1 = hits[j].T;
            int count = j - i + 1;
            i = j + 1;
            if (count < 2 || CutBetween(f, t0 - 1.0, t1 + 0.5)) continue;
            bool marking = MarkingAt(t0);
            if (!marking && !RedAt(t0)) continue;
            if (MovingFraction(f, t0 - 1.0, t1 + 0.5) < 0.9) continue;      // the car slowed or stopped
            var speeds = f.Where(o => o.T >= t0 - 1.0 && o.T <= t1 + 0.5 && o.SpeedKmh.HasValue).Select(o => o.SpeedKmh!.Value).ToList();
            if (speeds.Count > 0 && speeds.Min() < 15) continue;             // crawling past is not the target
            int? maxSpeed = speeds.Count > 0 ? speeds.Max() : null;

            FrameObs anchor = hits.Skip(i - count).Take(count).MaxBy(o => InPath(o)!.Value.Height)!;
            double conf = 0.40 + (marking ? 0.10 : 0) + (maxSpeed > 30 ? 0.10 : 0) + (count >= 3 ? 0.05 : 0);
            ReviewCopy detail = new ReviewCopy(
                $"{(marking ? "어린이보호구역 노면 표시가 확인된" : "적색 노면이 반복해서 보이는")} 구간에서 진행 경로 가까이에 보행자가 있었으나({t0:0.0}초~{t1:0.0}초) 촬영 차량이 감속·정지 없이 지나간 정황입니다",
                $"In a stretch with {(marking ? "school-zone road markings" : "repeated red paving")}, a pedestrian was close to the car's path ({t0:0.0}s–{t1:0.0}s) and the camera car went on without slowing or stopping");
            detail += maxSpeed is int ms
                ? new ReviewCopy($" (화면 속도 최고 {ms} km/h).", $" (on-screen speed up to {ms} km/h).")
                : new ReviewCopy(".", ".");
            detail += new ReviewCopy(" 어린이보호구역 안전운전의무(12대 중과실) 해당 여부와 보행자가 어린이인지, 보호구역 표지판을 확인하세요.",
                " Check whether the school-zone safe driving duty (a major offense) applies, whether the pedestrian is a child, and the zone signs.");
            yield return new AutoViolationEvent
            {
                Kind = AutoViolationKind.SchoolZonePedestrian,
                Subject = AutoViolationSubject.RecordingVehicle,
                StartMs = Ms(Math.Max(0, t0 - 1.5)),
                EndMs = Ms(t1 + 1.0),
                AnchorMs = Ms(anchor.T),
                Confidence = Math.Clamp(conf, 0, 0.72),
                LocalizedTitle = new ReviewCopy("어린이보호구역 보행자 근접 통과 의심", "Possible unsafe pass by a pedestrian in a school zone"),
                LocalizedDetail = detail,
                PedestrianBox = InPath(anchor),
                HasPossibleSchoolZoneContext = true
            };
        }
    }

    /// <summary>One sample per distinct reading time (the OSD tracker repeats the last value between reads).</summary>
    private static List<(double T, int V)> SpeedSamplesOf(List<FrameObs> f)
    {
        var samples = new List<(double T, int V)>();
        double lastT = double.NegativeInfinity;
        foreach (FrameObs o in f)
        {
            if (o.SpeedKmh is not int v || o.T - lastT < 0.9) continue;
            samples.Add((o.T, v));
            lastT = o.T;
        }
        return samples;
    }

    /// <summary>Consecutive samples (no gap over 2.5 s) that all satisfy <paramref name="pred"/>.</summary>
    private static IEnumerable<List<(double T, int V)>> Runs(List<(double T, int V)> s, Func<(double T, int V), bool> pred, int minSamples)
    {
        var cur = new List<(double T, int V)>();
        foreach (var x in s)
        {
            if (pred(x) && (cur.Count == 0 || x.T - cur[^1].T <= 2.5))
            {
                cur.Add(x);
                continue;
            }
            if (cur.Count >= minSamples) yield return cur;
            cur = pred(x) ? new List<(double T, int V)> { x } : new List<(double T, int V)>();
        }
        if (cur.Count >= minSamples) yield return cur;
    }

    internal static List<AutoViolationEvent> MergeEvents(List<AutoViolationEvent> events)
    {
        var result = new List<AutoViolationEvent>();
        foreach (AutoViolationEvent e in events.OrderBy(e => e.StartMs))
        {
            // The other-vehicle detector emits one event per track. Neighboring tracks can
            // cross the same line simultaneously and must keep their own frames and ROIs.
            if (e.Subject == AutoViolationSubject.OtherVehicle)
            {
                result.Add(e);
                continue;
            }
            AutoViolationEvent? prev = result.LastOrDefault(r => r.Kind == e.Kind && r.Subject == e.Subject && e.StartMs <= r.EndMs + 1500);
            if (prev is null)
            {
                result.Add(e);
                continue;
            }
            prev.EndMs = Math.Max(prev.EndMs, e.EndMs);
            if (e.Confidence > prev.Confidence)
            {
                result[result.IndexOf(prev)] = new AutoViolationEvent
                {
                    Kind = e.Kind, Subject = e.Subject, StartMs = Math.Min(prev.StartMs, e.StartMs), EndMs = prev.EndMs,
                    AnchorMs = e.AnchorMs, Confidence = e.Confidence, Title = e.Title, Detail = e.Detail,
                    LocalizedTitle = e.LocalizedTitle, LocalizedDetail = e.LocalizedDetail,
                    SignalBox = e.SignalBox, StopLineBox = e.StopLineBox, VehicleBox = e.VehicleBox,
                    ComparisonVehicleBox = e.ComparisonVehicleBox, CrosswalkBox = e.CrosswalkBox,
                    PedestrianBox = e.PedestrianBox, HazardBox = e.HazardBox, DoorBox = e.DoorBox,
                    HasPossibleSchoolZoneContext = e.HasPossibleSchoolZoneContext || prev.HasPossibleSchoolZoneContext,
                    LineNormalized = e.LineNormalized
                };
            }
        }
        return result;
    }
}
