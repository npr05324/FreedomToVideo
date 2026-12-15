using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;

namespace AutoScanRunner;

/// <summary>
/// --eval &lt;manifest.json&gt; [--out report.json] [--fps N]: runs the hands-free scan on every clip of a labelled
/// manifest and reports event-level precision/recall per violation kind, false positives per hour and
/// anchor-time error. Clip paths are relative to the manifest. Manifests and clips stay local (never committed).
///
/// Manifest format:
/// { "clips": [ { "video": "a.mp4", "speedLimitKmh": 50, "labels": [ { "kind": "SignalViolation", "start": 12.0, "end": 14.5 } ] } ] }
/// A clip with an empty "labels" list is a negative clip (every event on it is a false positive).
/// An optional "ignore" list of {start,end} ranges excludes ambiguous moments from scoring.
/// </summary>
internal static class Evaluation
{
    /// <summary>An event matches a label of the same kind when their ranges overlap after widening the label by this many seconds.</summary>
    public const double ToleranceSec = 1.5;

    public sealed class Manifest
    {
        [JsonPropertyName("clips")] public List<Clip> Clips { get; set; } = new();
    }

    public sealed class Clip
    {
        [JsonPropertyName("video")] public string Video { get; set; } = string.Empty;
        [JsonPropertyName("speedLimitKmh")] public int? SpeedLimitKmh { get; set; }
        [JsonPropertyName("labels")] public List<Label> Labels { get; set; } = new();
        [JsonPropertyName("ignore")] public List<Label> Ignore { get; set; } = new();
        /// <summary>When set, only events overlapping these ranges are scored (clips judged only around some moments).</summary>
        [JsonPropertyName("onlyWithin")] public List<Label> OnlyWithin { get; set; } = new();
        [JsonPropertyName("stream")] public int Stream { get; set; }
        [JsonPropertyName("note")] public string? Note { get; set; }
    }

    public sealed class Label
    {
        [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;
        [JsonPropertyName("start")] public double Start { get; set; }
        [JsonPropertyName("end")] public double End { get; set; }
    }

    public sealed class KindScore
    {
        public int Labels { get; set; }
        public int TruePositives { get; set; }
        public int FalsePositives { get; set; }
        public int Duplicates { get; set; }
        public List<double> AnchorErrorsSec { get; } = new();
        public double Precision => TruePositives + FalsePositives == 0 ? double.NaN : TruePositives / (double)(TruePositives + FalsePositives);
        public double Recall => Labels == 0 ? double.NaN : TruePositives / (double)Labels;
        public double F1 => double.IsNaN(Precision) || double.IsNaN(Recall) || Precision + Recall == 0 ? double.NaN : 2 * Precision * Recall / (Precision + Recall);
    }

    public sealed record ClipEvent(string Kind, double Start, double End, double Anchor, double Confidence);

    /// <summary>Pure scoring (unit-tested): greedy one-to-one matching by kind, highest confidence first.</summary>
    public static Dictionary<string, KindScore> Score(IReadOnlyList<Label> labels, IReadOnlyList<Label> ignore,
        IReadOnlyList<ClipEvent> events, Dictionary<string, KindScore>? into = null, IReadOnlyList<Label>? onlyWithin = null)
    {
        var scores = into ?? new Dictionary<string, KindScore>(StringComparer.Ordinal);
        KindScore Get(string kind) => scores.TryGetValue(kind, out var s) ? s : scores[kind] = new KindScore();
        foreach (Label l in labels) Get(l.Kind).Labels++;
        var matched = new HashSet<Label>();
        foreach (ClipEvent e in events.OrderByDescending(e => e.Confidence))
        {
            if (ignore.Any(r => e.End >= r.Start && e.Start <= r.End)) continue;
            if (onlyWithin is { Count: > 0 } && !onlyWithin.Any(r => e.End >= r.Start && e.Start <= r.End)) continue;
            KindScore s = Get(e.Kind);
            var candidates = labels.Where(l => l.Kind == e.Kind && e.End >= l.Start - ToleranceSec && e.Start <= l.End + ToleranceSec).ToList();
            Label? free = candidates.Where(l => !matched.Contains(l))
                .OrderBy(l => DistanceToRange(e.Anchor, l)).FirstOrDefault();
            if (free is not null)
            {
                matched.Add(free);
                s.TruePositives++;
                s.AnchorErrorsSec.Add(DistanceToRange(e.Anchor, free));
            }
            else if (candidates.Count > 0) s.Duplicates++;
            else s.FalsePositives++;
        }
        return scores;
    }

    private static double DistanceToRange(double t, Label l) => t < l.Start ? l.Start - t : t > l.End ? t - l.End : 0;

    public static int Run(string manifestPath, string? outPath, double fps)
    {
        manifestPath = Path.GetFullPath(manifestPath);
        string baseDir = Path.GetDirectoryName(manifestPath)!;
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath))
                       ?? throw new InvalidDataException("Empty manifest.");
        var scores = new Dictionary<string, KindScore>(StringComparer.Ordinal);
        double totalSec = 0, processingSec = 0;
        var perClip = new List<object>();
        foreach (Clip clip in manifest.Clips)
        {
            string path = Path.GetFullPath(Path.Combine(baseDir, clip.Video));
            if (!File.Exists(path)) { Console.WriteLine($"missing: {clip.Video}"); return 2; }
            var meta = new FfprobeService().AnalyzeAsync(path, CancellationToken.None).GetAwaiter().GetResult();
            var vs = meta.VideoStreams.FirstOrDefault();
            var result = AutoViolationScanService.ScanAsync(path, meta.DurationMs, vs?.Width ?? 1920, vs?.Height ?? 1080,
                new AutoViolationScanOptions
                {
                    SampleFps = fps,
                    VideoStreamOrdinal = clip.Stream,
                    SpeedLimitKmh = clip.SpeedLimitKmh,
                    SourceFps = vs?.AverageFps ?? 0,
                    LoudEventsProvider = async ct => (await AudioLoudnessAnalyzer.AnalyzeAsync(path, ct)).Events
                }, null, CancellationToken.None).GetAwaiter().GetResult();
            var events = result.Events.Select(e => new ClipEvent(e.Kind.ToString(), e.StartMs / 1000.0, e.EndMs / 1000.0, e.AnchorMs / 1000.0, e.Confidence)).ToList();
            var clipScores = Score(clip.Labels, clip.Ignore, events, onlyWithin: clip.OnlyWithin);
            Score(clip.Labels, clip.Ignore, events, scores, clip.OnlyWithin);
            totalSec += meta.DurationMs / 1000.0;
            processingSec += result.ProcessingSec;
            int tp = clipScores.Values.Sum(s => s.TruePositives), fp = clipScores.Values.Sum(s => s.FalsePositives), n = clip.Labels.Count;
            Console.WriteLine($"{Path.GetFileName(path),-34} {meta.DurationMs / 1000.0,7:0.0}s labels={n,2} tp={tp,2} fp={fp,2} scan={result.ProcessingSec,6:0.0}s");
            foreach (var e in events)
                Console.WriteLine($"    {e.Anchor,7:0.0}s {e.Kind,-26} conf={e.Confidence:0.00}");
            perClip.Add(new { clip = clip.Video, durationSec = meta.DurationMs / 1000.0, labels = n, tp, fp, events });
        }

        double hours = Math.Max(totalSec / 3600.0, 1e-9);
        var sb = new StringBuilder();
        sb.AppendLine($"=== {manifest.Clips.Count} clips, {totalSec / 60:0.0} min, scan {processingSec:0.0}s ({processingSec / Math.Max(1, totalSec):0.00}x realtime), tolerance ±{ToleranceSec}s");
        sb.AppendLine($"{"kind",-26} {"labels",6} {"tp",4} {"fp",4} {"dup",4} {"prec",6} {"recall",6} {"f1",6} {"fp/h",6} {"anchor",7}");
        foreach (var (kind, s) in scores.OrderBy(k => k.Key, StringComparer.Ordinal))
            sb.AppendLine($"{kind,-26} {s.Labels,6} {s.TruePositives,4} {s.FalsePositives,4} {s.Duplicates,4} {Fmt(s.Precision),6} {Fmt(s.Recall),6} {Fmt(s.F1),6} {s.FalsePositives / hours,6:0.0} {(s.AnchorErrorsSec.Count > 0 ? $"{Median(s.AnchorErrorsSec):0.0}s" : "-"),7}");
        int L = scores.Values.Sum(s => s.Labels), TP = scores.Values.Sum(s => s.TruePositives), FP = scores.Values.Sum(s => s.FalsePositives);
        double P = TP + FP == 0 ? double.NaN : TP / (double)(TP + FP), R = L == 0 ? double.NaN : TP / (double)L;
        sb.AppendLine($"{"ALL",-26} {L,6} {TP,4} {FP,4} {scores.Values.Sum(s => s.Duplicates),4} {Fmt(P),6} {Fmt(R),6} {Fmt(2 * P * R / (P + R)),6} {FP / hours,6:0.0}");
        Console.Write(sb.ToString());

        if (outPath is not null)
        {
            var report = new
            {
                manifest = Path.GetFileName(manifestPath),
                clips = manifest.Clips.Count,
                minutes = Math.Round(totalSec / 60, 2),
                scanSec = Math.Round(processingSec, 1),
                toleranceSec = ToleranceSec,
                totals = new { labels = L, tp = TP, fp = FP, precision = Round(P), recall = Round(R), fpPerHour = Math.Round(FP / hours, 2) },
                kinds = scores.ToDictionary(k => k.Key, k => new
                {
                    labels = k.Value.Labels, tp = k.Value.TruePositives, fp = k.Value.FalsePositives, dup = k.Value.Duplicates,
                    precision = Round(k.Value.Precision), recall = Round(k.Value.Recall), f1 = Round(k.Value.F1),
                    fpPerHour = Math.Round(k.Value.FalsePositives / hours, 2),
                    anchorMedianSec = k.Value.AnchorErrorsSec.Count > 0 ? Math.Round(Median(k.Value.AnchorErrorsSec), 2) : (double?)null
                }),
                perClip
            };
            File.WriteAllText(outPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        }
        return 0;
    }

    private static double? Round(double v) => double.IsNaN(v) ? null : Math.Round(v, 3);
    private static string Fmt(double v) => double.IsNaN(v) ? "-" : v.ToString("0.00", CultureInfo.InvariantCulture);
    private static double Median(List<double> v)
    {
        var s = v.OrderBy(x => x).ToList();
        return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }

    /// <summary>
    /// --feedback-manifest &lt;out.json&gt; [--feedback &lt;review_feedback.jsonl&gt;]: turns the app's local "맞음/틀림" judgements
    /// into an evaluation manifest. "맞음" points become labels; scoring on each clip is limited to the judged moments
    /// (±3 s), because unjudged parts of a video have no ground truth.
    /// </summary>
    public static int BuildManifestFromFeedback(string outPath, string? feedbackPath)
    {
        var entries = FreedomToVideo.Services.ReviewFeedbackService.ReadAll(feedbackPath).ToList();
        var manifest = new Manifest();
        foreach (var clipGroup in entries.GroupBy(e => (Video: e.Video.ToUpperInvariant(), e.Stream)))
        {
            // Latest judgement per review point wins.
            var latest = clipGroup.GroupBy(e => (e.Kind, Math.Round(e.Anchor, 1)))
                .Select(g => g.OrderBy(e => e.Utc).Last()).ToList();
            var clip = new Clip { Video = clipGroup.First().Video, Stream = clipGroup.Key.Stream, Note = "from app review feedback" };
            foreach (var e in latest.OrderBy(e => e.Start))
            {
                if (e.Verdict == nameof(FreedomToVideo.Services.ReviewVerdict.Correct))
                    clip.Labels.Add(new Label { Kind = e.Kind, Start = e.Start, End = e.End });
                clip.OnlyWithin.Add(new Label { Start = Math.Max(0, e.Start - 3), End = e.End + 3 });
            }
            manifest.Clips.Add(clip);
        }
        File.WriteAllText(outPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"{entries.Count} judgement(s) -> {manifest.Clips.Count} clip(s), " +
                          $"{manifest.Clips.Sum(c => c.Labels.Count)} confirmed violation(s): {outPath}");
        return manifest.Clips.Count > 0 ? 0 : 1;
    }

    /// <summary>Self-test for 맞음/틀림 feedback: record, reload the latest verdict, and convert to an evaluation manifest.</summary>
    public static void VerifyFeedback()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ftv-feedback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string video = Path.Combine(dir, "clip.mp4");
        File.WriteAllBytes(video, new byte[16]);
        string? saved = FreedomToVideo.Services.ReviewFeedbackService.PathOverride;
        try
        {
            FreedomToVideo.Services.ReviewFeedbackService.PathOverride = Path.Combine(dir, "review_feedback.jsonl");
            AutoViolationEvent Ev(AutoViolationKind kind, double t) => new()
            {
                Kind = kind, StartMs = (long)(t * 1000) - 500, EndMs = (long)(t * 1000) + 1500, AnchorMs = (long)(t * 1000), Confidence = 0.6
            };
            var signal = Ev(AutoViolationKind.SignalViolation, 12.0);
            var weave = Ev(AutoViolationKind.IrregularWeaving, 40.0);
            FreedomToVideo.Services.ReviewFeedbackService.Record(video, signal, FreedomToVideo.Services.ReviewVerdict.Wrong);
            FreedomToVideo.Services.ReviewFeedbackService.Record(video, signal, FreedomToVideo.Services.ReviewVerdict.Correct);
            FreedomToVideo.Services.ReviewFeedbackService.Record(video, weave, FreedomToVideo.Services.ReviewVerdict.Wrong);
            var verdicts = FreedomToVideo.Services.ReviewFeedbackService.LoadFor(video);
            if (verdicts.Count != 2 || verdicts[("SignalViolation", 12000)] != FreedomToVideo.Services.ReviewVerdict.Correct ||
                verdicts[("IrregularWeaving", 40000)] != FreedomToVideo.Services.ReviewVerdict.Wrong)
                throw new InvalidOperationException("Review feedback did not reload the latest verdict per review point.");

            string manifestPath = Path.Combine(dir, "manifest.json");
            var oldOut = Console.Out;
            Console.SetOut(TextWriter.Null);
            try { BuildManifestFromFeedback(manifestPath, null); } finally { Console.SetOut(oldOut); }
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath))!;
            var clip = manifest.Clips.Single();
            if (clip.Labels.Count != 1 || clip.Labels[0].Kind != "SignalViolation" || clip.OnlyWithin.Count != 2)
                throw new InvalidOperationException("Feedback manifest must label only confirmed points and limit scoring to judged ranges.");
            Console.WriteLine("PASS: 맞음/틀림 review feedback is stored locally, reloaded per point, and converted to an evaluation set.");
        }
        finally
        {
            FreedomToVideo.Services.ReviewFeedbackService.PathOverride = saved;
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>Self-test for the tracker: low sample rate, no box overlap between samples, camera turning.</summary>
    public static void VerifyTracker()
    {
        // Camera shift estimate: a textured grid moved 3 cells right.
        const int gw = 96, gh = 54;
        var rnd = new Random(7);
        float[] prev = new float[gw * gh], cur = new float[gw * gh];
        for (int y = 0; y < gh; y++)
            for (int x = 0; x < gw; x++)
                prev[y * gw + x] = (float)(rnd.NextDouble() * 120 + 40);
        for (int y = 0; y < gh; y++)
            for (int x = 0; x < gw; x++)
                cur[y * gw + x] = prev[y * gw + Math.Clamp(x - 3, 0, gw - 1)];
        double shift = AutoViolationScanService.GridHorizontalShift(prev, cur, gw, gh);
        if (Math.Abs(shift - 3.0 / gw) > 0.25 / gw)
            throw new InvalidOperationException($"Camera shift estimate {shift * gw:0.00} cells, expected 3.");

        // A car crossing fast (8% of the width per 1/3 s, 6% wide: never overlaps itself) while the camera
        // turns and every scenery point moves 4% per sample, plus a parked car that only moves with the camera.
        var frames = new List<AutoViolationScanService.FrameObs>();
        for (int i = 0; i < 10; i++)
        {
            var o = new AutoViolationScanService.FrameObs { T = i / 3.0, ShiftX = i == 0 ? 0 : 0.04 };
            o.Vehicles.Add(new NormalizedRect(0.10 + i * 0.12, 0.55, 0.06, 0.05));   // own motion 0.08 + camera 0.04
            o.Vehicles.Add(new NormalizedRect(0.05 + i * 0.04, 0.70, 0.10, 0.09));   // parked: camera only
            if (i == 4) o.Vehicles.RemoveAt(0);                                       // one missed detection
            frames.Add(o);
        }
        var tracks = AutoViolationScanService.BuildVehicleTracks(frames);
        if (tracks.Count != 2 || tracks.Any(t => t.Obs.Select(x => x.Frame).Distinct().Count() != t.Obs.Count) ||
            tracks.Select(t => t.Obs.Count).OrderBy(n => n).SequenceEqual(new[] { 9, 10 }) is false)
            throw new InvalidOperationException($"Tracker split or merged vehicles: {tracks.Count} tracks ({string.Join(",", tracks.Select(t => t.Obs.Count))}).");
        Console.WriteLine("PASS: tracker keeps fast, non-overlapping vehicles through a missed detection while the camera turns.");
    }

    /// <summary>Self-test for the added #1/#4/#8 rules: each must fire on its synthetic case and stay quiet on the control.</summary>
    public static void VerifyAddedRules()
    {
        // #1 other vehicle: camera car waits at red, car ahead drives off over the stop line.
        List<AutoViolationScanService.FrameObs> RedScene(TrafficSignalState state)
        {
            var frames = new List<AutoViolationScanService.FrameObs>();
            for (int i = 0; i < 9; i++)
            {
                var o = new AutoViolationScanService.FrameObs
                {
                    T = i / 3.0, Motion = 0.5,
                    Signal = new AutoViolationScanService.SignalObs { Box = new NormalizedRect(0.48, 0.10, 0.04, 0.02), State = state },
                    StopLine = new System.Windows.Rect(0.2, 0.62, 0.6, 0.03)
                };
                double s = i / 8.0;
                double w = 0.16 - 0.09 * s, bottom = 0.68 - 0.18 * s;
                o.Vehicles.Add(new NormalizedRect(0.5 - w / 2, bottom - w * 0.75, w, w * 0.75));
                frames.Add(o);
            }
            return frames;
        }
        var red = RedScene(TrafficSignalState.Red);
        var green = RedScene(TrafficSignalState.Green);
        int redHits = AutoViolationScanService.FindOtherVehicleRedLightEvents(red, AutoViolationScanService.BuildVehicleTracks(red)).Count();
        int greenHits = AutoViolationScanService.FindOtherVehicleRedLightEvents(green, AutoViolationScanService.BuildVehicleTracks(green)).Count();
        if (redHits != 1 || greenHits != 0)
            throw new InvalidOperationException($"Other-vehicle red-light rule: red={redHits} (want 1), green={greenHits} (want 0).");

        // #4 camera car: a solid white line slides from left of centre to right of centre while moving.
        List<AutoViolationScanService.FrameObs> LineScene(bool crossing)
        {
            var frames = new List<AutoViolationScanService.FrameObs>();
            for (int i = 0; i < 15; i++)
            {
                double x = crossing ? Math.Clamp(0.25 + (i - 3) * 0.06, 0.25, 0.75) : 0.25;
                frames.Add(new AutoViolationScanService.FrameObs
                {
                    T = i / 3.0, Motion = 12,
                    SolidWhiteLane = (new System.Windows.Point(0.5 + (x - 0.5) * 0.2, 0.55), new System.Windows.Point(x, 0.92))
                });
            }
            return frames;
        }
        int lineHits = AutoViolationScanService.FindEgoSolidLineChangeEvents(LineScene(true)).Count();
        int lineCtrl = AutoViolationScanService.FindEgoSolidLineChangeEvents(LineScene(false)).Count();
        if (lineHits != 1 || lineCtrl != 0)
            throw new InvalidOperationException($"Ego solid-line rule: crossing={lineHits} (want 1), control={lineCtrl} (want 0).");

        // #8 camera car: yellow line sways +-8% with a 3 s period over 9 s; control only jitters.
        List<AutoViolationScanService.FrameObs> WeaveScene(double amp)
        {
            var frames = new List<AutoViolationScanService.FrameObs>();
            var rnd = new Random(3);
            for (int i = 0; i < 28; i++)
            {
                double t = i / 3.0;
                double x = 0.25 + amp * Math.Sin(2 * Math.PI * t / 3.0) + (rnd.NextDouble() - 0.5) * 0.01;
                frames.Add(new AutoViolationScanService.FrameObs
                {
                    T = t, Motion = 12,
                    Lane = new AutoViolationScanService.LaneObs { BottomX = x, Slope = 0.5, TopY = 0.55, Coverage = 1 }
                });
            }
            return frames;
        }
        int weaveHits = AutoViolationScanService.FindEgoWeavingEvents(WeaveScene(0.08)).Count();
        int weaveCtrl = AutoViolationScanService.FindEgoWeavingEvents(WeaveScene(0.0)).Count();
        if (weaveHits < 1 || weaveCtrl != 0)
            throw new InvalidOperationException($"Ego weaving rule: weaving={weaveHits} (want >=1), control={weaveCtrl} (want 0).");
        // #11 camera car: school-zone marking, pedestrian close in the path, car keeps 35 km/h; control slows to 8 km/h.
        List<AutoViolationScanService.FrameObs> SchoolScene(int speed)
        {
            var frames = new List<AutoViolationScanService.FrameObs>();
            for (int i = 0; i < 12; i++)
            {
                var o = new AutoViolationScanService.FrameObs { T = i / 3.0, Motion = speed > 10 ? 12 : 2, SpeedKmh = speed, SchoolZoneMarking = i < 3 };
                if (i >= 5 && i <= 8) o.Pedestrians.Add(new NormalizedRect(0.46, 0.52, 0.05, 0.16));
                frames.Add(o);
            }
            return frames;
        }
        int schoolHits = AutoViolationScanService.FindSchoolZonePedestrianEvents(SchoolScene(35)).Count();
        int schoolCtrl = AutoViolationScanService.FindSchoolZonePedestrianEvents(SchoolScene(8)).Count();
        if (schoolHits != 1 || schoolCtrl != 0)
            throw new InvalidOperationException($"School-zone pedestrian rule: fast={schoolHits} (want 1), slow={schoolCtrl} (want 0).");
        Console.WriteLine("PASS: added rules (#1 other-vehicle red light, #4 camera-car solid-line change, #8 camera-car weaving, #11 school-zone pedestrian) fire on synthetic cases and stay quiet on controls.");
    }

    /// <summary>Object search: index merging, colour classes, Korean/English autocomplete.</summary>
    public static void VerifyTrafficVideoClassifier()
    {
        foreach (string p in new[] { @"C:\v\EVT_20261212_101500_F.mp4", @"C:\v\20261211_181903_R_005.mp4", @"C:\v\OWD_20261212_181903_F_005.mp4",
                     @"C:\Normal\clip01.mp4", @"C:\v\Event\x.mp4", @"C:\v\블랙박스_원본.mp4", @"C:\v\사고영상\a.mp4", @"C:\v\dashcam 2.mov",
                     @"C:\v\REC_0001.avi", @"C:\v\front.mp4" })
            if (!TrafficVideoClassifier.HasNameHint(p)) throw new InvalidOperationException($"Traffic name hint missed: {p}");
        foreach (string p in new[] { @"C:\Users\me\Videos\VID_20261212_101500.mp4", @"C:\v\IMG_1234.MOV", @"C:\v\회의 녹화.mp4",
                     @"C:\v\Recording 2026-12-12.mp4", @"C:\v\birthday party.mp4", @"C:\v\screen capture.mkv", @"C:\v\romance.mp4" })
            if (TrafficVideoClassifier.HasNameHint(p)) throw new InvalidOperationException($"Traffic name hint false positive: {p}");

        // A synthetic test pattern has no vehicles: the analysis prompt must not be offered.
        string ffmpeg = FreedomToVideo.Services.AppPaths.FindFfmpeg() ?? throw new InvalidOperationException("FFmpeg missing.");
        string clip = Path.Combine(Path.GetTempPath(), $"ftv-pattern-{Guid.NewGuid():N}.mp4");
        try
        {
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ffmpeg,
                       $"-hide_banner -loglevel error -f lavfi -i testsrc2=size=640x360:rate=10 -t 10 -pix_fmt yuv420p \"{clip}\"")
                   { UseShellExecute = false, CreateNoWindow = true })!)
                p.WaitForExit();
            bool traffic = TrafficVideoClassifier.LooksLikeTrafficVideoAsync(clip, clip, 10_000, 0, CancellationToken.None).GetAwaiter().GetResult();
            if (traffic) throw new InvalidOperationException("Traffic classifier: a test pattern was judged a traffic video.");
        }
        finally { try { File.Delete(clip); } catch (IOException) { } }
        Console.WriteLine("PASS: traffic video classifier (dashcam names/folders accepted, ordinary names rejected, test pattern not traffic).");
    }

    public static void VerifyObjectSearch()
    {
        // Colour classifier on solid synthetic boxes.
        var colours = new (VehicleColor Want, byte R, byte G, byte B)[]
        {
            (VehicleColor.White, 240, 240, 240), (VehicleColor.Black, 15, 15, 18), (VehicleColor.Gray, 128, 128, 130),
            (VehicleColor.Red, 200, 30, 30), (VehicleColor.Blue, 30, 60, 200), (VehicleColor.Yellow, 230, 210, 30),
            (VehicleColor.Green, 30, 160, 50), (VehicleColor.Orange, 240, 130, 20)
        };
        foreach (var c in colours)
        {
            const int w = 64, h = 48;
            var bgra = new byte[w * h * 4];
            for (int i = 0; i < w * h; i++) { bgra[i * 4] = c.B; bgra[i * 4 + 1] = c.G; bgra[i * 4 + 2] = c.R; bgra[i * 4 + 3] = 255; }
            VehicleColor got = VehicleColorClassifier.Classify(bgra, w, h, 8, 8, 48, 32);
            if (got != c.Want) throw new InvalidOperationException($"Colour classifier: {c.Want} -> {got}.");
        }

        // A red truck tracked over 3 s, pedestrians for 1 s, a 50 km/h sign.
        var frames = new List<AutoViolationScanService.FrameObs>();
        for (int i = 0; i < 9; i++)
        {
            var o = new AutoViolationScanService.FrameObs { T = i / 3.0, Motion = 8, SpeedLimitSign = i >= 6 ? 50 : null };
            o.Vehicles.Add(new NormalizedRect(0.40 + i * 0.005, 0.45, 0.20, 0.15));
            o.VehicleKinds.Add(7);
            o.VehicleColors.Add(i == 4 ? VehicleColor.Orange : VehicleColor.Red);
            if (i is >= 2 and <= 4) o.Pedestrians.Add(new NormalizedRect(0.1, 0.5, 0.04, 0.12));
            frames.Add(o);
        }
        var index = ObjectSearchService.BuildIndex(frames, AutoViolationScanService.BuildVehicleTracks(frames));
        var trucks = index.Where(o => o.Kind == ObjectKind.Truck).ToList();
        if (trucks.Count != 1 || trucks[0].Color != VehicleColor.Red)
            throw new InvalidOperationException($"Object index: trucks={trucks.Count} (want 1 red), colour={trucks.FirstOrDefault()?.Color}.");
        if (index.Count(o => o.Kind == ObjectKind.Person) != 1 || index.Count(o => o is { Kind: ObjectKind.SpeedLimitSign, Number: 50 }) != 1)
            throw new InvalidOperationException("Object index: expected one pedestrian episode and one 50 km/h sign.");

        // A tracker split (1 s detection dropout) must re-join; a far-away car of another colour must not.
        AutoViolationScanService.FrameObs F(double t) => new() { T = t, Motion = 8 };
        (AutoViolationScanService.FrameObs, NormalizedRect) Car(double t, double x, VehicleColor col, List<AutoViolationScanService.FrameObs> fs)
        {
            var o = F(t); var b = new NormalizedRect(x, 0.5, 0.15, 0.12);
            o.Vehicles.Add(b); o.VehicleKinds.Add(2); o.VehicleColors.Add(col); fs.Add(o); return (o, b);
        }
        var fs2 = new List<AutoViolationScanService.FrameObs>();
        var partA = Enumerable.Range(0, 4).Select(i => Car(i * 0.33, 0.40 + i * 0.005, VehicleColor.White, fs2)).ToList();
        var partB = Enumerable.Range(0, 4).Select(i => Car(2.0 + i * 0.33, 0.43 + i * 0.005, VehicleColor.White, fs2)).ToList();
        var other = Enumerable.Range(0, 4).Select(i => Car(2.0 + i * 0.33, 0.05, VehicleColor.Black, fs2)).ToList();
        var linked = ObjectSearchService.LinkBrokenTracks(new[] { partA, partB, other });
        if (linked.Count != 2 || linked.Max(l => l.Count) != 8)
            throw new InvalidOperationException($"Track linking: {linked.Count} chains (want 2, one with 8 obs).");

        var all = ObjectSearchService.BuildSuggestions(index);
        ObjectSuggestion? First(string q) => ObjectSearchService.Suggest(all, q).FirstOrDefault();
        void Expect(string q, ObjectKind kind, VehicleColor color = VehicleColor.Unknown, int? number = null)
        {
            var s = First(q);
            if (s is null || s.Kind != kind || s.Color != color || s.Number != number)
                throw new InvalidOperationException($"Autocomplete '{q}': got {(s is null ? "nothing" : $"{s.Kind}/{s.Color}/{s.Number}")}, want {kind}/{color}/{number}.");
        }
        Expect("트", ObjectKind.Truck);
        Expect("트러", ObjectKind.Truck);           // IME still composing
        Expect("ㅌㄹ", ObjectKind.Truck);           // initial consonants
        Expect("ㅌ", ObjectKind.Truck);             // a lone consonant prefers the plain kind over "red truck"
        Expect("화물차", ObjectKind.Truck);
        Expect("truck", ObjectKind.Truck);
        Expect("빨간 트럭", ObjectKind.Truck, VehicleColor.Red);
        Expect("red truck", ObjectKind.Truck, VehicleColor.Red);
        Expect("사람", ObjectKind.Person);
        Expect("pedestrian", ObjectKind.Person);
        Expect("제한속도 50", ObjectKind.SpeedLimitSign, number: 50);
        if (First("버스") is { } bus) throw new InvalidOperationException($"Autocomplete '버스' should be empty (no bus), got {bus.Kind}.");
        if (ObjectSearchService.Suggest(all, "파란 트럭").Any(s => s.Color == VehicleColor.Blue))
            throw new InvalidOperationException("Autocomplete '파란 트럭' suggested a colour that never appeared.");
        Console.WriteLine("PASS: object search (8 colour classes, track merged to one red truck, split tracks re-joined, 트/트러/ㅌㄹ/red truck/제한속도 50, absent objects not suggested).");
    }

    /// <summary>Self-test for the matching rules (no video needed).</summary>
    public static void VerifyScoring()
    {
        var labels = new List<Label>
        {
            new() { Kind = "SignalViolation", Start = 10, End = 12 },
            new() { Kind = "CenterLineCrossing", Start = 30, End = 33 }
        };
        var ignore = new List<Label> { new() { Start = 50, End = 55 } };
        var events = new List<ClipEvent>
        {
            new("SignalViolation", 12.8, 13.5, 13.0, 0.8),   // within tolerance -> TP, anchor error 1.0s
            new("SignalViolation", 11.0, 11.5, 11.2, 0.5),   // same label again -> duplicate
            new("CenterLineCrossing", 40, 41, 40.5, 0.7),    // far away -> FP
            new("Speeding", 52, 53, 52.5, 0.9)               // inside ignore range -> not scored
        };
        var s = Score(labels, ignore, events);
        if (s["SignalViolation"] is not { TruePositives: 1, Duplicates: 1, FalsePositives: 0, Labels: 1 } sig ||
            Math.Abs(sig.AnchorErrorsSec.Single() - 1.0) > 1e-9 ||
            s["CenterLineCrossing"] is not { TruePositives: 0, FalsePositives: 1, Labels: 1 } ||
            s.ContainsKey("Speeding"))
            throw new InvalidOperationException("Evaluation matching rules are broken.");
        Console.WriteLine("PASS: evaluation scoring matches by kind and time, counts duplicates and honours ignore ranges.");
    }
}
