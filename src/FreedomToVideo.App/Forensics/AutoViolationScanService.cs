using System.Diagnostics;
using System.Globalization;
using System.IO;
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
    SchoolZoneSpeeding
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
public sealed class AutoViolationEvent
{
    public AutoViolationKind Kind { get; init; }
    public AutoViolationSubject Subject { get; init; }
    public long StartMs { get; set; }
    public long EndMs { get; set; }
    /// <summary>Frame the hints below were taken from; jumping here lets the workbench reuse them.</summary>
    public long AnchorMs { get; set; }
    /// <summary>0..1 heuristic score (how many supporting cues agreed).</summary>
    public double Confidence { get; set; }
    public string Title { get; init; } = string.Empty;
    public string Detail { get; set; } = string.Empty;

    public NormalizedRect? SignalBox { get; init; }
    public NormalizedRect? VehicleBox { get; init; }
    public NormalizedRect? CrosswalkBox { get; init; }
    public (Point Start, Point End)? LineNormalized { get; init; }
    public string TimeText => TimeSpan.FromMilliseconds(AnchorMs).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
    public string ReviewKindText => $"{KindLabel} 의심";
    public string ReviewListLabel => $"{TimeText} · {ReviewKindText}";

    public string KindLabel => Kind switch
    {
        AutoViolationKind.SignalViolation => "신호위반",
        AutoViolationKind.CenterLineCrossing => "중앙선 침범",
        AutoViolationKind.CrosswalkPedestrian => "횡단보도 보행자",
        AutoViolationKind.ImpactSuspected => "충격·사고",
        AutoViolationKind.Speeding => "과속",
        AutoViolationKind.SchoolZoneSpeeding => "어린이보호구역 과속",
        _ => Kind.ToString()
    };

    public string SubjectLabel => Subject == AutoViolationSubject.RecordingVehicle ? "촬영 차량" : "다른 차량";
}

/// <summary>Speed the dashcam burned into the picture (GPS km/h), read about once per second.</summary>
public readonly record struct SpeedSample(long TimeMs, int Kmh, SpeedSource Source = SpeedSource.Osd)
{
    public string ReviewText => Source switch
    {
        SpeedSource.Osd => $"{Kmh} km/h · 화면 표시 읽음",
        SpeedSource.LaneDash => $"약 {Kmh} km/h · 차선 점선으로 추정",
        _ => $"약 {Kmh} km/h · 차선 움직임으로 대략 추정"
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
}

/// <summary>
/// Hands-free scan of a whole road video for moments worth reviewing, tuned for Korean roads:
/// horizontal vehicle signals (vertical heads are pedestrian signals and are ignored), yellow
/// centre lines on the left of a right-hand-traffic lane, white/yellow zebra crosswalks and
/// red "school zone" pavement. Decodes a low-rate BGRA stream with the bundled ffmpeg, runs the
/// offline YOLOX-Nano detector per frame and applies explainable rules over the timeline.
/// </summary>
public static class AutoViolationScanService
{
    private const double MovingMotion = 3.2;
    private const double SceneCutMotion = 48;
    private const double LaneRefY = 0.92;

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
        bool detectorReady = koreanModel || RoadObjectDetectorService.Instance.IsReady;
        var sw = Stopwatch.StartNew();
        var frames = new List<FrameObs>();

        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false
        };
        string localInput = AppPaths.ToSafeLocalFileInput(videoPath);
        foreach (string a in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-nostdin",
                     "-protocol_whitelist", "file,pipe",
                     "-i", localInput,
                     "-map", $"0:v:{options.VideoStreamOrdinal}", "-an", "-sn",
                     "-vf", $"fps={fps.ToString("0.###", CultureInfo.InvariantCulture)},scale={w}:{h}:flags=bilinear",
                     "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1"
                 })
            psi.ArgumentList.Add(a);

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

        try
        {
            Stream stdout = proc.StandardOutput.BaseStream;
            byte[] buffer = new byte[frameBytes];
            float[]? prevGrid = null;
            int index = 0;
            var osd = new OsdSpeedTracker(fps);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!await ReadExactAsync(stdout, buffer, ct).ConfigureAwait(false)) break;
                double t = index / fps;
                index++;

                IReadOnlyList<RoadObjectDetection> dets = Array.Empty<RoadObjectDetection>();
                IReadOnlyList<KoreanRoadDetection>? kr = null;
                if (koreanModel)
                {
                    kr = KoreanRoadDetectorService.Instance.Detect(buffer, w, h, 0.35f, ModelSignalConfidence);
                    dets = ToGeneralDetections(kr);
                }
                else if (detectorReady)
                {
                    BitmapSource bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buffer, w * 4);
                    bmp.Freeze();
                    dets = await RoadObjectDetectorService.Instance.DetectTrafficObjectsAsync(bmp, 0.30f, ct).ConfigureAwait(false);
                }

                FrameObs obs = AnalyzeFrame(buffer, w, h, t, dets, kr, ref prevGrid);
                obs.SpeedKmh = osd.Read(buffer, w, h, index - 1);
                if (kr is not null) ReadSpeedSign(buffer, w, h, kr, obs);
                frames.Add(obs);
                progress?.Report(Math.Clamp(t / durationSec * MainPassShare, 0, MainPassShare));
            }

            // EOF also occurs when FFmpeg rejects the input or stops partway through decoding.
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (proc.ExitCode != 0)
            {
                string diagnostic = string.Join(" | ", decodeErrors);
                throw new InvalidDataException(
                    $"Automatic scan decoder failed (FFmpeg exit {proc.ExitCode}, stream {options.VideoStreamOrdinal}, " +
                    $"frames {frames.Count}): {diagnostic}");
            }
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
        }
        ct.ThrowIfCancellationRequested();

        // Speed: the dashcam's on-screen GPS speed when it shows one, otherwise lane-line estimation.
        List<SpeedSample> speeds = SpeedSamplesOf(frames).Select(s => new SpeedSample(Ms(s.T), s.V)).ToList();
        if (speeds.Count < durationSec * 0.3 && options.EstimateSpeedFromLanes)
        {
            try
            {
                var laneProgress = progress is null ? null
                    : new Progress<double>(p => progress.Report(MainPassShare + (0.99 - MainPassShare) * p));
                IReadOnlyList<SpeedSample> lane = await LaneSpeedEstimator.EstimateAsync(
                    videoPath, options.VideoStreamOrdinal, sourceWidth, sourceHeight, options.SourceFps, durationSec,
                    options.CameraHfovDeg, t => RoadHintAt(frames, t), t => MovingAt(frames, t), laneProgress, ct).ConfigureAwait(false);
                if (lane.Count > speeds.Count) speeds = lane.ToList();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { AppLog.Warn("Auto scan: lane speed estimation failed: " + ex.Message); }
        }

        var events = new List<AutoViolationEvent>();
        events.AddRange(FindSignalViolations(frames, fps));
        events.AddRange(FindEgoCenterLineCrossings(frames));
        events.AddRange(FindOtherVehicleCenterLineCrossings(frames));
        events.AddRange(FindCrosswalkPedestrianEvents(frames));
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

        List<AutoViolationEvent> merged = MergeEvents(events)
            .Where(e => e.Confidence >= options.MinConfidence)
            .OrderBy(e => e.StartMs)
            .ToList();
        sw.Stop();
        progress?.Report(1.0);

        return new AutoViolationScanResult
        {
            Events = merged,
            FramesAnalyzed = frames.Count,
            SampleFps = fps,
            ProcessingSec = sw.Elapsed.TotalSeconds,
            DetectorAvailable = detectorReady,
            Cues = options.KeepCues ? frames.Select(f => f.ToCue()).ToList() : Array.Empty<AutoScanFrameCue>(),
            SpeedSamples = speeds
        };
    }

    /// <summary>Share of the progress bar used by the main pass (the lane-speed pass, if needed, takes the rest).</summary>
    private const double MainPassShare = 0.8;

    /// <summary>+1 ordinary road (vehicle signals or crosswalks within 30 s), -1 expressway (a confirmed 90+ limit
    /// sign in the last 5 minutes), 0 unknown.</summary>
    private static int RoadHintAt(List<FrameObs> f, double t)
    {
        if (f.Any(o => o.SpeedLimitSign is >= 90 && o.T <= t && o.T >= t - 300)) return -1;
        if (f.Any(o => Math.Abs(o.T - t) <= 30 && (o.Signal is not null || o.Crosswalk is not null))) return 1;
        return 0;
    }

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
    /// after a hit only that strip is read. Videos without a speed OSD stop being searched after ~12 s.
    /// </summary>
    private sealed class OsdSpeedTracker
    {
        private readonly int _every;
        private int _strip = -1;
        private bool _invert;
        private int _searches;
        private int _misses;
        private int? _last;
        private int _lastFrame = -1;

        public OsdSpeedTracker(double fps) => _every = Math.Max(1, (int)Math.Round(fps));

        public int? Read(byte[] bgra, int w, int h, int frameIndex)
        {
            if (frameIndex % _every != 0)
                return _last is not null && frameIndex - _lastFrame <= _every * 2 ? _last : null;
            if (_strip < 0 && _searches >= 12) return null;
            KoreanPlateOcrService.OsdSpeedRead r;
            try
            {
                r = _strip >= 0
                    ? KoreanPlateOcrService.Instance.ReadOsdSpeed(bgra, w, h, _strip, _invert)
                    : KoreanPlateOcrService.Instance.ReadOsdSpeed(bgra, w, h);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Auto scan: OSD speed read failed: " + ex.Message);
                _searches = int.MaxValue;
                _strip = -1;
                return null;
            }
            if (_strip < 0) _searches++;
            if (!r.Found)
            {
                // Lost the lock for a while (bright sky behind the text, ...): search again a few times.
                if (_strip >= 0 && ++_misses >= 8) { _strip = -1; _searches = 6; _misses = 0; }
                _last = null;
                return null;
            }
            _strip = r.StripIndex; _invert = r.Inverted; _misses = 0;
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

    private sealed class LaneObs
    {
        /// <summary>x (0..1) of the yellow line at y = LaneRefY.</summary>
        public double BottomX;
        /// <summary>dx/dy slope in normalised units (x per y).</summary>
        public double Slope;
        public double TopY;
        /// <summary>Fraction of rows along the line that are painted (solid ≈ 1, dashed ≈ 0.3–0.6).</summary>
        public double Coverage;

        public double XAt(double y) => BottomX + Slope * (y - LaneRefY);
    }

    private sealed class SignalObs
    {
        public NormalizedRect Box;
        public TrafficSignalState State;
        public bool ArrowWithRed;
        public double LampDiameter;
        public double Area => Box.Width * Box.Height;
        public double CenterX => Box.X + Box.Width / 2;
    }

    private sealed class CrosswalkObs
    {
        public double Top, Bottom, Left, Right;
    }

    private sealed class FrameObs
    {
        public double T;
        public double Motion;
        public bool SceneCut;
        public LaneObs? Lane;
        public SignalObs? Signal;
        public CrosswalkObs? Crosswalk;
        public bool RedSurface;
        public int? SpeedKmh;
        public int? SpeedLimitSign;
        public List<NormalizedRect> Vehicles = new();
        public List<NormalizedRect> Pedestrians = new();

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
            SpeedKmh = SpeedKmh,
            SpeedLimitSign = SpeedLimitSign
        };
    }

    private static FrameObs AnalyzeFrame(byte[] bgra, int w, int h, double t,
        IReadOnlyList<RoadObjectDetection> dets, IReadOnlyList<KoreanRoadDetection>? kr, ref float[]? prevGrid)
    {
        var obs = new FrameObs { T = t };
        var exclude = new List<Int32Rect>();
        var lights = new List<RoadObjectDetection>();
        foreach (RoadObjectDetection d in dets)
        {
            var n = new NormalizedRect(d.PixelBox.X / (double)w, d.PixelBox.Y / (double)h,
                d.PixelBox.Width / (double)w, d.PixelBox.Height / (double)h);
            if (d.IsVehicle) { obs.Vehicles.Add(n); exclude.Add(d.PixelBox); }
            else if (d.IsPedestrian) { obs.Pedestrians.Add(n); exclude.Add(d.PixelBox); }
            else if (d.ClassId == 9) lights.Add(d);
        }

        float[] grid = BuildLumaGrid(bgra, w, h, out int gw, out int gh);
        if (prevGrid is not null && prevGrid.Length == grid.Length)
        {
            obs.Motion = GridMotion(prevGrid, grid, gw, gh, w, h, exclude);
            obs.SceneCut = obs.Motion >= SceneCutMotion;
        }
        prevGrid = grid;

        obs.Lane = DetectYellowLine(bgra, w, h, exclude);
        obs.Signal = kr is not null ? PickModelSignal(kr, w, h) : PickVehicleSignal(bgra, w, h, lights, exclude);
        obs.Crosswalk = DetectCrosswalk(bgra, w, h, exclude);
        obs.RedSurface = DetectRedSurface(bgra, w, h, exclude);
        return obs;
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

        FrameObs anchor = tail.First(o => o.Signal!.State == (red ? TrafficSignalState.Red : TrafficSignalState.Yellow));
        string detail = red
            ? $"신호등이 적색인 상태({anchor.T:0.0}초~)에서 감속·정지 없이 신호등 아래를 지나간 정황입니다."
            : $"황색 신호({anchor.T:0.0}초~)에서 정지하지 않고 진입한 정황입니다. 황색 등화 시 정지선·횡단보도 직전 정지 의무(도로교통법 시행규칙 별표 2) 해당 여부를 확인하세요.";
        if (arrow) detail += " 좌회전 화살표가 함께 켜져 있어 직진·좌회전 여부를 확인해야 합니다.";

        return new AutoViolationEvent
        {
            Kind = AutoViolationKind.SignalViolation,
            Subject = AutoViolationSubject.RecordingVehicle,
            StartMs = Ms(Math.Max(0, anchor.T - 2.0)),
            EndMs = Ms(tEnd + 1.5),
            AnchorMs = Ms(anchor.T),
            Confidence = Math.Clamp(conf, 0, 0.95),
            Title = red ? "신호위반 의심 (적색 통과)" : "황색 신호 진입 의심",
            Detail = detail,
            SignalBox = anchor.Signal!.Box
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
                double coverage = laneFrames.Count > 0 ? laneFrames.Average(l => l.Coverage) : 0;
                bool dashed = coverage < 0.55;
                double conf = 0.48 + (maxX >= 0.6 ? 0.17 : 0) + (tEnd - tStart >= 1.0 ? 0.1 : 0) - (dashed ? 0.15 : 0);
                string detail = $"왼쪽에 있던 황색 중앙선이 차량 아래(화면 중앙 {maxX * 100:0}% 위치)까지 넘어왔습니다. 약 {Math.Max(0.3, tEnd - tStart):0.0}초 지속.";
                if (dashed) detail += " 황색 점선으로 보여 앞지르기 허용 구간일 수 있습니다.";
                LaneObs al = anchor.Lane!;
                yield return new AutoViolationEvent
                {
                    Kind = AutoViolationKind.CenterLineCrossing,
                    Subject = AutoViolationSubject.RecordingVehicle,
                    StartMs = Ms(Math.Max(0, anchor.T)),
                    EndMs = Ms(tEnd + 1.0),
                    AnchorMs = Ms(anchor.T),
                    Confidence = Math.Clamp(conf, 0, 0.9),
                    Title = "중앙선 침범 의심 (촬영 차량)",
                    Detail = detail,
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

    private sealed class Track
    {
        public int Id;
        public readonly List<(FrameObs Frame, NormalizedRect Box)> Obs = new();
        public NormalizedRect Last => Obs[^1].Box;
    }

    private static double Iou(NormalizedRect a, NormalizedRect b)
    {
        double x0 = Math.Max(a.X, b.X), y0 = Math.Max(a.Y, b.Y);
        double x1 = Math.Min(a.X + a.Width, b.X + b.Width), y1 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        double inter = Math.Max(0, x1 - x0) * Math.Max(0, y1 - y0);
        double union = a.Width * a.Height + b.Width * b.Height - inter;
        return union <= 0 ? 0 : inter / union;
    }

    private static List<Track> BuildVehicleTracks(List<FrameObs> f)
    {
        var all = new List<Track>();
        var active = new List<Track>();
        int nextId = 1;
        foreach (FrameObs o in f)
        {
            if (o.SceneCut) active.Clear();
            active.RemoveAll(t => o.T - t.Obs[^1].Frame.T > 1.0);
            var used = new HashSet<Track>();
            foreach (NormalizedRect box in o.Vehicles.OrderByDescending(v => v.Width * v.Height))
            {
                Track? match = null;
                double bestIou = 0.2;
                foreach (Track t in active)
                {
                    if (used.Contains(t)) continue;
                    double iou = Iou(t.Last, box);
                    if (iou > bestIou) { bestIou = iou; match = t; }
                }
                if (match is null)
                {
                    match = new Track { Id = nextId++ };
                    active.Add(match);
                    all.Add(match);
                }
                match.Obs.Add((o, box));
                used.Add(match);
            }
        }
        return all;
    }

    /// <summary>
    /// Other vehicles: the bottom-centre of a tracked car changes side of the yellow centre line
    /// (oncoming car drifting into our side, or a car ahead overtaking across it).
    /// </summary>
    private static IEnumerable<AutoViolationEvent> FindOtherVehicleCenterLineCrossings(List<FrameObs> f)
    {
        foreach (Track t in BuildVehicleTracks(f))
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
                double coverage = new[] { sides[k - 1], sides[k] }.Average(s => s.Frame.Lane!.Coverage);
                bool dashed = coverage < 0.55;
                bool intoOurSide = wasLeft;
                double conf = 0.42 + (intoOurSide ? 0.08 : 0) - (dashed ? 0.12 : 0);
                string detail = intoOurSide
                    ? "맞은편(중앙선 왼쪽)에 있던 차량이 촬영 차량 쪽 차로로 넘어온 정황입니다."
                    : "앞쪽 차량이 황색 중앙선을 넘어 반대 차로로 진입한 정황(앞지르기·유턴 등)입니다.";
                if (dashed) detail += " 황색 점선으로 보여 앞지르기 허용 구간일 수 있습니다.";
                LaneObs al = anchor.Frame.Lane!;
                yield return new AutoViolationEvent
                {
                    Kind = AutoViolationKind.CenterLineCrossing,
                    Subject = AutoViolationSubject.OtherVehicle,
                    StartMs = Ms(anchor.Frame.T),
                    EndMs = Ms(sides[k + 1].Frame.T + 1.0),
                    AnchorMs = Ms(anchor.Frame.T),
                    Confidence = Math.Clamp(conf, 0, 0.8),
                    Title = "중앙선 침범 의심 (다른 차량)",
                    Detail = detail,
                    VehicleBox = anchor.Box,
                    LineNormalized = (new Point(al.XAt(al.TopY), al.TopY), new Point(al.BottomX, LaneRefY))
                };
                break;
            }
        }
    }

    /// <summary>
    /// Korean rule since 2022: a driver must stop when a pedestrian is crossing or about to cross a
    /// crosswalk. Flag samples where a person stands on/at the zebra in front while the camera car
    /// keeps moving and passes the crosswalk without stopping.
    /// </summary>
    private static IEnumerable<AutoViolationEvent> FindCrosswalkPedestrianEvents(List<FrameObs> f)
    {
        var hits = new List<(FrameObs Frame, NormalizedRect Ped, bool OnZebra)>();
        foreach (FrameObs o in f)
        {
            if (o.Crosswalk is not { } cw || o.SceneCut || !o.Moving) continue;
            if ((cw.Top + cw.Bottom) / 2 < 0.55) continue;
            foreach (NormalizedRect p in o.Pedestrians)
            {
                double footY = p.Y + p.Height, footX = p.X + p.Width / 2;
                bool nearY = footY >= cw.Top - 0.06 && footY <= cw.Bottom + 0.03;
                bool nearX = footX >= cw.Left - 0.12 && footX <= cw.Right + 0.12;
                if (!nearY || !nearX) continue;
                bool onZebra = footX >= cw.Left && footX <= cw.Right && footY >= cw.Top && footY <= cw.Bottom;
                hits.Add((o, p, onZebra));
                break;
            }
        }

        int i = 0;
        while (i < hits.Count)
        {
            int j = i;
            while (j + 1 < hits.Count && hits[j + 1].Frame.T - hits[j].Frame.T <= 1.2) j++;
            double t0 = hits[i].Frame.T, t1 = hits[j].Frame.T;
            int count = j - i + 1;
            // The car must not stop afterwards (a stop right after the zebra comes into view is compliant).
            if (count >= 2 && MovingFraction(f, t0, t1 + 1.5) >= 0.75)
            {
                bool onZebra = Enumerable.Range(i, count).Any(k => hits[k].OnZebra);
                bool school = f.Any(o => o.RedSurface && o.T >= t0 - 3 && o.T <= t1 + 1);
                double conf = 0.42 + (onZebra ? 0.15 : 0) + (count >= 3 ? 0.08 : 0) + (school ? 0.1 : 0);
                var anchor = hits[i];
                CrosswalkObs cw = anchor.Frame.Crosswalk!;
                string detail = (onZebra
                        ? "횡단보도 위에 보행자가 있는 동안 촬영 차량이 정지하지 않고 통과한 정황입니다."
                        : "횡단보도 부근(건너려는 위치)에 보행자가 있는데 촬영 차량이 일시정지하지 않은 정황입니다.")
                    + " 보행자 통행·통행하려는 때 일시정지 의무(도로교통법 제27조) 해당 여부를 확인하세요.";
                if (school) detail += " 적색 노면이 보여 어린이보호구역일 수 있습니다(미끄럼방지 포장일 수도 있음).";
                yield return new AutoViolationEvent
                {
                    Kind = AutoViolationKind.CrosswalkPedestrian,
                    Subject = AutoViolationSubject.RecordingVehicle,
                    StartMs = Ms(Math.Max(0, t0 - 1.0)),
                    EndMs = Ms(t1 + 1.5),
                    AnchorMs = Ms(t0),
                    Confidence = Math.Clamp(conf, 0, 0.9),
                    Title = school ? "보행자 보호의무 위반 의심 (어린이보호구역 추정)" : "횡단보도 보행자 보호의무 위반 의심",
                    Detail = detail,
                    CrosswalkBox = new NormalizedRect(cw.Left, cw.Top, cw.Right - cw.Left, cw.Bottom - cw.Top)
                };
            }
            i = j + 1;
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
                Title = "충격·사고 의심",
                Detail = $"강한 충격음(+{ev.RiseDb:0} dB)과 화면 급변이 동시에 나타났습니다. 사고 전후 상황을 확인하세요."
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
        var reads = f.Where(o => o.SpeedLimitSign is not null).ToList();
        for (int i = 0; i < reads.Count; i++)
        {
            int v = reads[i].SpeedLimitSign!.Value;
            FrameObs? again = reads.Skip(i + 1).TakeWhile(o => o.T - reads[i].T <= 6).FirstOrDefault(o => o.SpeedLimitSign == v);
            if (again is null) continue;
            if (res.Count > 0 && res[^1].Limit == v) continue;
            res.Add((again.T, v));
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
    private static IEnumerable<AutoViolationEvent> FindSpeedingEvents(List<FrameObs> f, IReadOnlyList<SpeedSample> speeds, int? limitKmh)
    {
        // Rough (ground-motion only) values are for display; rules use GPS or dash-period speeds.
        List<(double T, int V)> samples = speeds.Where(x => x.Source != SpeedSource.Rough)
            .Select(x => (x.TimeMs / 1000.0, x.Kmh)).ToList();
        if (samples.Count < 2) yield break;
        bool estimated = speeds.Any(x => x.Source == SpeedSource.LaneDash);
        string speedNote = estimated
            ? " 속도는 블랙박스 화면 표시가 없어 차선 점선이 지나가는 주기로 추정한 값입니다(점선 규격·도로 종류 판단에 따라 오차가 있을 수 있음)."
            : " 화면 속도는 GPS 값이라 오차가 있을 수 있습니다.";
        string speedWhat = estimated ? "차선으로 추정한 속도가" : "블랙박스 화면의 속도 표시가";

        var redTimes = f.Where(o => o.RedSurface && !o.SceneCut).Select(o => o.T).ToList();
        bool SchoolAt(double t) => redTimes.Count(r => r >= t - 15 && r <= t + 2) >= 2;

        // A limit typed in by the user applies to the whole clip; otherwise each confirmed sign holds until the next.
        var segments = new List<(double From, double To, int Limit, bool FromSign)>();
        if (limitKmh is int u && u > 0)
            segments.Add((double.NegativeInfinity, double.PositiveInfinity, u, false));
        else
        {
            var signs = SignLimitTimeline(f);
            for (int k = 0; k < signs.Count; k++)
                segments.Add((signs[k].From, k + 1 < signs.Count ? signs[k + 1].From : double.PositiveInfinity, signs[k].Limit, true));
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
                    Title = $"과속 의심 (최고 {max} km/h, 제한 {limit} km/h)",
                    Detail = $"{speedWhat} {run.Count}초 동안 제한속도 {limit} km/h보다 20 km/h 넘게 높았습니다" +
                             $" (최고 {max} km/h). 제한속도 20 km/h 초과(12대 중과실) 해당 여부를 확인하세요." +
                             speedNote +
                             (seg.FromSign
                                 ? $" 제한속도는 {seg.From:0}초 무렵 지나간 표지판을 AI가 읽은 값이니 표지판 숫자를 확인하세요."
                                 : " 제한속도는 사용자가 입력한 값입니다.")
                };
            }
        }

        foreach (var run in Runs(samples, s => s.V > SchoolZoneLimitKmh && SchoolAt(s.T), minSamples: 2))
        {
            int max = run.Max(s => s.V);
            double t0 = run[0].T, t1 = run[^1].T;
            double conf = 0.42 + Math.Min(0.15, (max - SchoolZoneLimitKmh) / 60.0) + (run.Count >= 4 ? 0.05 : 0)
                          - (estimated ? 0.05 : 0);
            yield return new AutoViolationEvent
            {
                Kind = AutoViolationKind.SchoolZoneSpeeding,
                Subject = AutoViolationSubject.RecordingVehicle,
                StartMs = Ms(Math.Max(0, t0 - 2)),
                EndMs = Ms(t1 + 1),
                AnchorMs = Ms(run.First(s => s.V == max).T),
                Confidence = Math.Clamp(conf, 0, 0.7),
                Title = $"어린이보호구역 과속 의심 (최고 {max} km/h)",
                Detail = $"적색 노면이 반복해서 보이는 구간에서 {speedWhat} {run.Count}초 동안 30 km/h를 넘었습니다 (최고 {max} km/h)." +
                         " 어린이보호구역 안전운전의무(12대 중과실) 해당 여부를 확인하세요." + (estimated ? speedNote : "") +
                         " 적색 노면은 미끄럼방지 포장일 수도 있으니 보호구역 표지판·노면 문구로 확인이 필요합니다."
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

    private static List<AutoViolationEvent> MergeEvents(List<AutoViolationEvent> events)
    {
        var result = new List<AutoViolationEvent>();
        foreach (AutoViolationEvent e in events.OrderBy(e => e.StartMs))
        {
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
                    SignalBox = e.SignalBox, VehicleBox = e.VehicleBox, CrosswalkBox = e.CrosswalkBox, LineNormalized = e.LineNormalized
                };
            }
        }
        return result;
    }
}
