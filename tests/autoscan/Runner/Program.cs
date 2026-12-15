using System.IO;
using System.Globalization;
using System.Text;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Services;

namespace AutoScanRunner;

/// <summary>
/// Runs the hands-free violation scan on a video and prints the found review points plus a
/// one-line-per-second cue dump for tuning.
/// Usage: AutoScanRunner &lt;video&gt; [width] [height] [--fps N] [--cues]
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        NativeBootstrap.Initialize();
        if (args is ["--traffic-check", .. var clips])
        {
            // Frame-based check only (naming hints ignored): prints traffic/other per file.
            foreach (string c in clips)
            {
                long ms = new FreedomToVideo.Media.FfprobeService().AnalyzeAsync(c).GetAwaiter().GetResult().DurationMs;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                bool t = FreedomToVideo.Forensics.TrafficVideoClassifier.LooksLikeTrafficVideoAsync("x.mp4", c, ms, 0, CancellationToken.None).GetAwaiter().GetResult();
                Console.WriteLine($"{(t ? "traffic" : "other  ")} {sw.ElapsedMilliseconds,6} ms  {Path.GetFileName(c)}");
            }
            return 0;
        }
        if (args is ["--self-test"]) return AutoScanRegression.Run();
        if (args is ["--self-test", "--with-window"]) return AutoScanRegression.Run(verifyWindow: true);
        if (args is ["--app-snapshot", var sc, var so]) return AppSnapshot.Run(sc, so);
        if (args is ["--readme-shots", var ro]) return ReadmeScreenshots.Run(ro);
        if (args is ["--demo-video", var dvClip, var dvOut, var dvScenes]) return DemoRecorder.Run(dvClip, dvOut, dvScenes);
        if (args is ["--ui-audit", var auditClip, var auditDir]) return UiAudit.Run(auditClip, auditDir);
        if (args is ["--feedback-manifest", var feedbackOut, ..])
        {
            int fbIdx = Array.IndexOf(args, "--feedback");
            return Evaluation.BuildManifestFromFeedback(feedbackOut, fbIdx >= 0 && fbIdx + 1 < args.Length ? args[fbIdx + 1] : null);
        }
        if (args is ["--eval", var manifest, ..])
        {
            int outIdx = Array.IndexOf(args, "--out");
            int fi2 = Array.IndexOf(args, "--fps");
            return Evaluation.Run(manifest, outIdx >= 0 && outIdx + 1 < args.Length ? args[outIdx + 1] : null,
                fi2 >= 0 && fi2 + 1 < args.Length ? double.Parse(args[fi2 + 1], CultureInfo.InvariantCulture) : 0);
        }
        if (args is ["--kr-image", var ki]) return KrImage(ki);
        if (args is ["--osd-image", var oi]) return OsdImage(oi);
        if (args is ["--lane-speed", var lv, ..]) return LaneSpeed(lv, args.Length > 2 ? double.Parse(args[2], CultureInfo.InvariantCulture) : 0);
        if (args is ["--sign-ocr", var sl, ..]) return SignOcr(sl, args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 960, args.Contains("--trace"));
        if (args is ["--probe", var pv, var pout, var pts, ..])
            return Probe.Run(pv, pout, pts.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)),
                args.Length > 4 ? int.Parse(args[4], CultureInfo.InvariantCulture) : 1280);
        if (args.Length < 1 || !File.Exists(args[0]))
        {
            Console.WriteLine("usage: AutoScanRunner <video> [--fps N] [--cues] [--limit KMH]");
            return 2;
        }
        string path = Path.GetFullPath(args[0]);
        double fps = 0;
        int fi = Array.IndexOf(args, "--fps");
        if (fi >= 0 && fi + 1 < args.Length) fps = double.Parse(args[fi + 1], CultureInfo.InvariantCulture);
        bool cues = args.Contains("--cues");
        int li = Array.IndexOf(args, "--limit");
        int? limit = li >= 0 && li + 1 < args.Length ? int.Parse(args[li + 1], CultureInfo.InvariantCulture) : null;

        var ffprobe = new FfprobeService();
        var meta = ffprobe.AnalyzeAsync(path, CancellationToken.None).GetAwaiter().GetResult();
        var vs = meta.VideoStreams.FirstOrDefault();
        Console.WriteLine($"video: {Path.GetFileName(path)} {vs?.Width}x{vs?.Height} {meta.DurationMs / 1000.0:0.0}s");

        AudioLoudnessProfile? loud = null;
        var result = AutoViolationScanService.ScanAsync(path, meta.DurationMs, vs?.Width ?? 1920, vs?.Height ?? 1080,
            new AutoViolationScanOptions
            {
                SampleFps = fps,
                KeepCues = cues,
                SpeedLimitKmh = limit,
                SourceFps = vs?.AverageFps ?? 0,
                LoudEventsProvider = async ct =>
                {
                    try
                    {
                        loud = await AudioLoudnessAnalyzer.AnalyzeAsync(path, ct);
                        return loud.Events;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("loudness failed: " + ex);
                        throw;
                    }
                }
            },
            new Progress<double>(_ => { }), CancellationToken.None).GetAwaiter().GetResult();

        Console.WriteLine($"frames={result.FramesAnalyzed} fps={result.SampleFps} detector={result.DetectorAvailable} " +
                          $"time={result.ProcessingSec:0.0}s ({result.ProcessingSec / Math.Max(1, meta.DurationMs / 1000.0):0.00}x realtime) " +
                          $"loud={loud?.Events.Count ?? -1}");
        if (cues)
        {
            Console.WriteLine("  t     motion  lane(x,cov)   signal                        cw  ped veh red  kmh  sign");
            foreach (AutoScanFrameCue c in result.Cues)
            {
                Console.WriteLine($"{c.TimeSec,6:0.0} {c.Motion,6:0.0}{(c.SceneCut ? "C" : " ")} " +
                                  $"{(c.LaneBottomX is double x ? $"{x:0.00},{c.LaneCoverage:0.00}" : "-"),-12} {c.Signal,-30} " +
                                  $"{(c.Crosswalk ? "CW" : "--")}  {c.Pedestrians,2}  {c.Vehicles,2}  {(c.RedSurface ? "R" : "-")}  {(c.SpeedKmh is int k ? k.ToString() : "-"),3}  {(c.SpeedLimitSign is int lim ? lim.ToString() : "-")}");
            }
        }
        Console.WriteLine($"=== events: {result.Events.Count}");
        foreach (AutoViolationEvent e in result.Events)
        {
            Console.WriteLine($"[{e.StartMs / 1000.0,6:0.0}-{e.EndMs / 1000.0,6:0.0}s anchor {e.AnchorMs / 1000.0:0.0}] " +
                              $"{e.Confidence:0.00} {e.KindLabel}/{e.SubjectLabel} :: {e.Title}");
            Console.WriteLine("      " + e.Detail);
        }
        return 0;
    }

    /// <summary>--kr-image &lt;jpg&gt;: runs the Korean-road model (FTV_KR_ROAD_MODEL) on one image and prints boxes.</summary>
    /// <summary>Speed-limit sign OCR against AI Hub ground truth ("image x0 y0 x1 y1 value" lines, boxes at 1280 wide).</summary>
    private static int SignOcr(string listPath, int analysisWidth, bool trace)
    {
        if (trace) FreedomToVideo.AI.KoreanPlateOcrService.SignDebugTrace = Console.WriteLine;
        var ocr = FreedomToVideo.AI.KoreanPlateOcrService.Instance;
        var rows = File.ReadAllLines(listPath).Where(l => l.Length > 0).Select(l => l.Split(' ')).ToList();
        int ok = 0, wrong = 0, none = 0;
        var bySize = new SortedDictionary<string, int[]>();
        string? curPath = null; byte[] px = Array.Empty<byte>(); int w = 0, h = 0; double sc = 1;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var r in rows)
        {
            if (r[0] != curPath)
            {
                curPath = r[0];
                var dec = System.Windows.Media.Imaging.BitmapDecoder.Create(new Uri(Path.GetFullPath(curPath)),
                    System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                System.Windows.Media.Imaging.BitmapSource src = dec.Frames[0];
                sc = analysisWidth / (double)src.PixelWidth;
                if (Math.Abs(sc - 1) > 0.01)
                    src = new System.Windows.Media.Imaging.TransformedBitmap(src, new System.Windows.Media.ScaleTransform(sc, sc));
                var bmp = new System.Windows.Media.Imaging.FormatConvertedBitmap(src, System.Windows.Media.PixelFormats.Bgra32, null, 0);
                w = bmp.PixelWidth; h = bmp.PixelHeight; px = new byte[w * h * 4];
                bmp.CopyPixels(px, w * 4, 0);
            }
            int x0 = (int)Math.Round(int.Parse(r[1]) * sc), y0 = (int)Math.Round(int.Parse(r[2]) * sc);
            int x1 = (int)Math.Round(int.Parse(r[3]) * sc), y1 = (int)Math.Round(int.Parse(r[4]) * sc);
            int truth = int.Parse(r[5]);
            int? got = ocr.ReadSpeedLimitSign(px, w, h, new System.Windows.Int32Rect(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0)));
            int hgt = y1 - y0;
            string bucket = hgt < 10 ? "a <10px" : hgt < 15 ? "b 10-14px" : hgt < 22 ? "c 15-21px" : "d 22px+";
            if (!bySize.TryGetValue(bucket, out var c)) bySize[bucket] = c = new int[3];
            if (got is null) { none++; c[2]++; }
            else if (got == truth) { ok++; c[0]++; }
            else { wrong++; c[1]++; if (trace || wrong <= 15) Console.WriteLine($"wrong: {truth} -> {got} h={hgt} {Path.GetFileName(curPath)}"); }
        }
        int n = ok + wrong + none;
        Console.WriteLine($"signs={n} correct={ok} ({100.0 * ok / n:0.0}%) wrong={wrong} ({100.0 * wrong / n:0.0}%) unread={none} " +
                          $"avg {sw.ElapsedMilliseconds / (double)n:0} ms/sign @ {analysisWidth}px");
        foreach (var (k, c) in bySize)
            Console.WriteLine($"  {k,-10} n={c.Sum(),4} correct={100.0 * c[0] / c.Sum(),5:0.0}% wrong={100.0 * c[1] / c.Sum(),4:0.0}%");
        return 0;
    }

    private static int LaneSpeed(string path, double hfov)
    {
        path = Path.GetFullPath(path);
        var meta = new FfprobeService().AnalyzeAsync(path, CancellationToken.None).GetAwaiter().GetResult();
        var vs = meta.VideoStreams.FirstOrDefault();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        LaneSpeedEstimator.DebugTrace = Console.WriteLine;
        LaneSpeedEstimator.DebugDumpDir = Environment.GetEnvironmentVariable("FTV_LANE_DUMP");
        if (Environment.GetEnvironmentVariable("FTV_LANE_CYCLES") is { Length: > 0 } cyc)
            LaneSpeedEstimator.DashCycles = cyc.Split(',').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
        var samples = LaneSpeedEstimator.EstimateAsync(path, 0, vs?.Width ?? 1920, vs?.Height ?? 1080, vs?.AverageFps ?? 30,
            meta.DurationMs / 1000.0, hfov).GetAwaiter().GetResult();
        Console.WriteLine($"{Path.GetFileName(path)} fps={vs?.AverageFps:0.##} samples={samples.Count} time={sw.Elapsed.TotalSeconds:0.0}s");
        var truth = new Dictionary<int, double>();
        string tp = path + ".truth.csv";
        if (File.Exists(tp))
            foreach (string l in File.ReadLines(tp).Skip(1))
            {
                var p = l.Split(',');
                double t = double.Parse(p[0], CultureInfo.InvariantCulture);
                if (Math.Abs(t - Math.Round(t)) < 0.001) truth[(int)Math.Round(t)] = double.Parse(p[1], CultureInfo.InvariantCulture);
            }
        var errs = new List<double>();
        foreach (var s in samples)
        {
            int sec = (int)Math.Round(s.TimeMs / 1000.0);
            string tr = truth.TryGetValue(sec, out double v) ? $"{v,5:0}" : "    -";
            if (truth.ContainsKey(sec) && s.Source == SpeedSource.LaneDash) errs.Add(Math.Abs(s.Kmh - v) / v);
            Console.WriteLine($"{sec,4}s  est {s.Kmh,4} {s.Source,-8} truth {tr}");
        }
        if (errs.Count > 0)
            Console.WriteLine($"LaneDash: n={errs.Count} mean abs err {errs.Average() * 100:0.0}% max {errs.Max() * 100:0.0}% " +
                              $"| coverage {samples.Count(x => x.Source == SpeedSource.LaneDash)}/{truth.Count}");
        return 0;
    }

    private static int OsdImage(string path)
    {
        var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(new Uri(Path.GetFullPath(path)),
            System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        var bmp = new System.Windows.Media.Imaging.FormatConvertedBitmap(decoder.Frames[0], System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int w = bmp.PixelWidth, h = bmp.PixelHeight;
        byte[] px = new byte[w * h * 4];
        bmp.CopyPixels(px, w * 4, 0);
        FreedomToVideo.AI.KoreanPlateOcrService.OsdDebugTrace = Console.WriteLine;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = FreedomToVideo.AI.KoreanPlateOcrService.Instance.ReadOsdSpeed(px, w, h);
        Console.WriteLine($"search {sw.ElapsedMilliseconds} ms -> {r}");
        if (r.Found)
        {
            sw.Restart();
            var r2 = FreedomToVideo.AI.KoreanPlateOcrService.Instance.ReadOsdSpeed(px, w, h, r.StripIndex, r.Inverted);
            Console.WriteLine($"locked {sw.ElapsedMilliseconds} ms -> {r2}");
        }
        return 0;
    }

    private static int KrImage(string path)
    {
        var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(new Uri(Path.GetFullPath(path)),
            System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        var bmp = new System.Windows.Media.Imaging.FormatConvertedBitmap(decoder.Frames[0], System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int w = bmp.PixelWidth, h = bmp.PixelHeight;
        byte[] px = new byte[w * h * 4];
        bmp.CopyPixels(px, w * 4, 0);
        var svc = FreedomToVideo.AI.KoreanRoadDetectorService.Instance;
        Console.WriteLine($"model ready={svc.IsReady} {w}x{h}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var dets = svc.Detect(px, w, h, 0.35f, 0.30f);
        Console.WriteLine($"first run {sw.ElapsedMilliseconds} ms, provider={svc.ActiveProvider}");
        sw.Restart();
        for (int i = 0; i < 5; i++) svc.Detect(px, w, h, 0.35f, 0.30f);
        Console.WriteLine($"avg {sw.ElapsedMilliseconds / 5.0:0} ms");
        foreach (var d in dets.OrderBy(d => d.Class))
            Console.WriteLine($"  {d.Class,-16} {d.Confidence:0.00} [{d.PixelBox.X},{d.PixelBox.Y},{d.PixelBox.Width},{d.PixelBox.Height}]");
        return 0;
    }
}
