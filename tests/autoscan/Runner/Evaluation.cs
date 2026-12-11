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
