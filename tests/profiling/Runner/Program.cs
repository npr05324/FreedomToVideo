using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using FreedomToVideo.AI;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace DashcamProfileRunner;

internal sealed class StageMetric
{
    public string Video { get; set; } = string.Empty;
    public string Stage { get; set; } = string.Empty;
    public string Status { get; set; } = "PASS";
    public double ElapsedMs { get; set; }
    public double AllocatedMB { get; set; }
    public double WorkingSetBeforeMB { get; set; }
    public double WorkingSetAfterMB { get; set; }
    public double PeakWorkingSetMB { get; set; }
    public double PrivateMB { get; set; }
    public int Gen0 { get; set; }
    public int Gen1 { get; set; }
    public int Gen2 { get; set; }
    public string Detail { get; set; } = string.Empty;
    public string? Error { get; set; }
}

internal sealed class ProfileReport
{
    public string Architecture { get; set; } = string.Empty;
    public DateTimeOffset TimestampUtc { get; set; }
    public string SamplesDir { get; set; } = string.Empty;
    public double ProcessPeakWorkingSetMB { get; set; }
    public double TotalElapsedMs { get; set; }
    public int PassCount { get; set; }
    public int FailCount { get; set; }
    public List<StageMetric> Stages { get; set; } = new();
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        NativeBootstrap.Initialize();

        string samplesDir = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.GetFullPath(".scratch/dashcam_samples");
        string outputJson = args.Length > 1 ? Path.GetFullPath(args[1]) : Path.GetFullPath($".scratch/profile_{(Environment.Is64BitProcess ? "x64" : "x86")}.json");
        bool useAnalysisDownscale = args.Any(a => string.Equals(a, "--downscale-4k", StringComparison.OrdinalIgnoreCase));

        if (!Directory.Exists(samplesDir))
        {
            Console.Error.WriteLine("Samples directory not found: " + samplesDir);
            return 2;
        }

        string[] videos = Directory.GetFiles(samplesDir, "*.*")
            .Where(f => f.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (videos.Length == 0)
        {
            Console.Error.WriteLine("No test videos found in: " + samplesDir);
            return 2;
        }

        string tempWork = Path.Combine(Path.GetTempPath(), "ftv-prof-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempWork);

        string arch = Environment.Is64BitProcess ? "x64" : "x86";
        Console.WriteLine($"=== FreedomToVideo Real Dashcam Profiler ({arch}) ===");
        Console.WriteLine($"Samples ({videos.Length}): {samplesDir}");
        var totalSw = Stopwatch.StartNew();
        var stages = new List<StageMetric>();

        try
        {
            var ffprobe = new FfprobeService();
            using var kfService = new KeyframeIndexService(ffprobe);

            foreach (string video in videos)
            {
                string name = Path.GetFileName(video);
                Console.WriteLine();
                Console.WriteLine($">>> Video: {name} ({new FileInfo(video).Length / (1024.0 * 1024.0):0.00} MB)");

                MediaMetadata? meta = null;
                IReadOnlyList<SampledVideoFrame> rangeFrames = Array.Empty<SampledVideoFrame>();
                IReadOnlyList<SampledVideoFrame> windowFrames = Array.Empty<SampledVideoFrame>();
                string sha256 = string.Empty;

                // 1. Probe + Hash + Keyframes
                stages.Add(RunMeasured(name, "01_ProbeAndKeyframes", () =>
                {
                    meta = ffprobe.AnalyzeAsync(video).GetAwaiter().GetResult();
                    if (!string.IsNullOrEmpty(meta.ProbeError))
                        throw new InvalidOperationException("ProbeError: " + meta.ProbeError);

                    using FileStream fs = File.OpenRead(video);
                    sha256 = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();

                    KeyframeIndex idx = kfService.GetAsync(video, 0).GetAwaiter().GetResult();
                    double probeDur = (meta.DurationMs > 0 ? meta.DurationMs / 1000.0 : 10.0);
                    int probeW = meta.VideoStreams.FirstOrDefault()?.Width ?? 0;
                    int probeH = meta.VideoStreams.FirstOrDefault()?.Height ?? 0;
                    double? p = null, n = null;
                    for (int k = 0; k < 1000; k++)
                    {
                        double probeSec = (probeDur * 0.5) + (k % 5) * 0.1;
                        p = idx.Previous(probeSec);
                        n = idx.Next(probeSec);
                    }
                    return $"{probeW}x{probeH} dur={probeDur:0.1}s kf={idx.Timestamps.Count} sha={sha256[..8]}";
                }));

                int vw = Math.Max(320, meta?.VideoStreams.FirstOrDefault()?.Width ?? 1280);
                int vh = Math.Max(240, meta?.VideoStreams.FirstOrDefault()?.Height ?? 720);
                double fps = meta?.VideoStreams.FirstOrDefault()?.Fps ?? 30.0;
                double durSec = Math.Max(2.0, (meta?.DurationMs ?? 10000) / 1000.0);
                long startMs = (long)(Math.Min(1000.0, durSec * 100.0));
                long endMs = (long)Math.Min(durSec * 1000.0, startMs + 4000);

                // Override detail helper via variable below:

                // 2. Range Frame Extraction (40 frames)
                stages.Add(RunMeasured(name, "02_ExtractRangeFrames", () =>
                {
                    int maxW = (useAnalysisDownscale && vw > 1280) ? 960 : 0;
                    rangeFrames = ExtractRangeHelper(video, startMs, endMs, 10.0, 40, maxW);
                    if (rangeFrames.Count == 0)
                        throw new InvalidOperationException("Extracted 0 frames.");
                    var b = rangeFrames[0].Bitmap;
                    return $"frames={rangeFrames.Count} size={b.PixelWidth}x{b.PixelHeight}";
                }));

                // 3. Plate Detection + Enhancement + Korean OCR
                stages.Add(RunMeasured(name, "03_PlateDetectAndOcr", () =>
                {
                    if (rangeFrames.Count == 0) throw new InvalidOperationException("No frames available.");
                    int detTotal = 0;
                    int ocrCount = 0;
                    for (int i = 0; i < Math.Min(3, rangeFrames.Count); i++)
                    {
                        BitmapSource f = rangeFrames[i].Bitmap;
                        PlateDetectionResult det = LicensePlateDetectorService.Instance.DetectAsync(f, 0.22f).GetAwaiter().GetResult();
                        detTotal += det.Detections.Count;

                        Int32Rect roi = det.Detections.Count > 0
                            ? det.Detections[0].PixelBox
                            : new Int32Rect(f.PixelWidth / 3, f.PixelHeight / 2, Math.Min(220, f.PixelWidth / 4), Math.Min(70, f.PixelHeight / 8));
                        BitmapSource? crop = PlateEnhancementService.CropRegionAsync(f, roi).GetAwaiter().GetResult();
                        if (crop is not null)
                        {
                            var enh = PlateEnhancementService.Instance.EnhanceAsync(crop, true).GetAwaiter().GetResult();
                            var ocr = KoreanPlateOcrService.Instance.RecognizeBestAsync(crop, enh.Bitmap, false).GetAwaiter().GetResult();
                            ocrCount++;
                        }
                    }
                    return $"plateDet={detTotal} ocrRuns={ocrCount}";
                }));

                // 4. YOLOX-Nano Road Object Detection (6 sampled frames)
                stages.Add(RunMeasured(name, "04_YoloxRoadObjects", () =>
                {
                    if (rangeFrames.Count == 0) throw new InvalidOperationException("No frames available.");
                    int totalObjs = 0;
                    int pedCount = 0;
                    int vehCount = 0;
                    int step = Math.Max(1, rangeFrames.Count / 6);
                    int runFrames = 0;
                    for (int i = 0; i < rangeFrames.Count && runFrames < 6; i += step)
                    {
                        var objs = RoadObjectDetectorService.Instance.DetectTrafficObjectsAsync(rangeFrames[i].Bitmap, 0.32f).GetAwaiter().GetResult();
                        totalObjs += objs.Count;
                        pedCount += objs.Count(o => o.IsPedestrian);
                        vehCount += objs.Count(o => o.IsVehicle);
                        runFrames++;
                    }
                    return $"frames={runFrames} total={totalObjs} (veh={vehCount}, ped={pedCount})";
                }));

                // 5. Violation & 12-Major Assistive Analytics
                stages.Add(RunMeasured(name, "05_ViolationAndMajorAssist", () =>
                {
                    if (rangeFrames.Count < 6) throw new InvalidOperationException("Need >=6 frames.");
                    var sampleSub = rangeFrames.Take(Math.Min(20, rangeFrames.Count)).ToList();
                    int fw = sampleSub[0].Bitmap.PixelWidth;
                    int fh = sampleSub[0].Bitmap.PixelHeight;
                    var roi = new Int32Rect(fw / 3, fh / 2, Math.Max(48, fw / 5), Math.Max(40, fh / 6));
                    var veh = new Int32Rect(fw / 3, fh / 2, Math.Max(60, fw / 6), Math.Max(48, fh / 6));
                    var lineStart = new Point(fw * 0.25, fh * 0.65);
                    var lineEnd = new Point(fw * 0.75, fh * 0.65);

                    var lamp = ViolationAssistService.AnalyzeLampSignalsAsync(sampleSub, roi).GetAwaiter().GetResult();
                    var yellow = ViolationAssistService.DetectYellowLaneLines(sampleSub[0].Bitmap);
                    var cross = ViolationAssistService.AnalyzeLineCrossingAsync(sampleSub, lineStart, lineEnd, veh).GetAwaiter().GetResult();
                    var sig = ViolationAssistService.AnalyzeTrafficLightSyncAsync(sampleSub, roi, sampleSub[sampleSub.Count / 2].TimestampSec).GetAwaiter().GetResult();

                    var pedFrames = sampleSub.Take(6).ToList();
                    var cw = MajorViolationAssistService.AnalyzeCrosswalkPedestrianAsync(pedFrames, roi, false).GetAwaiter().GetResult();
                    var fs = MajorViolationAssistService.AnalyzeFullStopBeforeLineAsync(sampleSub, lineStart, lineEnd, veh).GetAwaiter().GetResult();
                    var cargo = MajorViolationAssistService.AnalyzeCargoDropAsync(sampleSub, roi).GetAwaiter().GetResult();
                    var door = MajorViolationAssistService.AnalyzeOpenDoorDepartureAsync(sampleSub, roi, veh).GetAwaiter().GetResult();
                    var weave = MajorViolationAssistService.AnalyzeWeavingAsync(sampleSub, veh).GetAwaiter().GetResult();

                    return $"yellow={(yellow is not null)} cross={cross.Crossed} pedFrames={cw.PedestrianDetectedFrames} weaveOsc={weave.OscillationCount}";
                }));

                // 6. Multi-Frame Restoration + Lens Undistortion
                stages.Add(RunMeasured(name, "06_MultiFrameRestoreAndLens", () =>
                {
                    long midMs = (startMs + endMs) / 2;
                    windowFrames = VideoFrameSequenceExtractor.ExtractWindowFramesAsync(video, midMs, fps > 1 ? fps : 30.0, radiusFrames: 3).GetAwaiter().GetResult();
                    if (windowFrames.Count == 0) throw new InvalidOperationException("No window frames.");
                    var b0 = windowFrames[0].Bitmap;
                    var roi = new Int32Rect(b0.PixelWidth / 3, b0.PixelHeight / 2, Math.Min(160, b0.PixelWidth / 6), Math.Min(80, b0.PixelHeight / 8));
                    var stacked = MultiFrameRestorationService.StackAlignedFramesAsync(windowFrames.Select(w => w.Bitmap).ToList(), roi, useMedian: true, upscaleFactor: 2).GetAwaiter().GetResult();
                    var deblur = MultiFrameRestorationService.ApplyMotionDeconvolution(stacked.StackedBitmap, new MotionDeblurOptions(true, 4.0, 0.0, UseWiener: true));
                    var undist = LensUndistortionService.UndistortBitmap(deblur, LensDistortionParams.FromPreset(LensDistortionPreset.Dashcam130));
                    return $"win={windowFrames.Count} stacked={stacked.StackedBitmap.PixelWidth}x{stacked.StackedBitmap.PixelHeight} shift={stacked.AverageShiftPx:0.00}px";
                }));

                // 7. Audio Forensics
                stages.Add(RunMeasured(name, "07_AudioForensics", () =>
                {
                    float[] pcm = VideoFrameSequenceExtractor.ExtractMonoAudioPcmAsync(video, 0, (long)Math.Min(12000, durSec * 1000)).GetAwaiter().GetResult();
                    AudioAnalysisResult aud = AudioForensicsService.AnalyzePcmAsync(pcm, 16000, 0).GetAwaiter().GetResult();
                    return $"samples={pcm.Length} peaks={aud.Peaks.Count} dur={aud.DurationSec:0.1}s";
                }));

                // 8. Temporal Forensics (will reproduce JSON truncation bug on 05_long_dashcam_stress.mp4 in baseline!)
                stages.Add(RunMeasured(name, "08_TemporalForensics", () =>
                {
                    TemporalForensicsResult tmp = TemporalForensicsService.AnalyzeAsync(video, rangeFrames).GetAwaiter().GetResult();
                    if (tmp.TotalVideoPackets == 0)
                        throw new InvalidOperationException("TotalVideoPackets=0");
                    return $"packets={tmp.TotalVideoPackets} dt={tmp.ExpectedFrameIntervalMs:0.1}ms gop={tmp.MedianGopFrames:0} findings={tmp.Findings.Count}";
                }));

                // 9. Privacy Redaction (PNG Mosaic + Blur + Video MP4 Export)
                stages.Add(RunMeasured(name, "09_PrivacyRedaction", () =>
                {
                    if (rangeFrames.Count == 0) throw new InvalidOperationException("No frames available.");
                    BitmapSource f = windowFrames.Count > 0 ? windowFrames[0].Bitmap : rangeFrames[0].Bitmap;
                    int fw = f.PixelWidth;
                    int fh = f.PixelHeight;
                    var regs = new List<RedactionRegion>
                    {
                        new() { Index = 1, PixelBox = new Int32Rect(fw / 4, fh / 2, Math.Min(120, fw / 6), Math.Min(48, fh / 8)), Label = "번호판1", Style = RedactionStyle.Mosaic },
                        new() { Index = 2, PixelBox = new Int32Rect(fw / 2, fh / 2, Math.Min(24, fw / 12), Math.Min(18, fh / 14)), Label = "표지2", Style = RedactionStyle.Blur }
                    };
                    BitmapSource imgOut = PrivacyRedactionService.RenderRedactedImage(f, regs);
                    string outMp4 = Path.Combine(tempWork, Path.GetFileNameWithoutExtension(name) + "_redacted.mp4");
                    FfmpegRunner.Result res = PrivacyRedactionService.ExportRedactedVideoAsync(video, startMs, Math.Min(endMs, startMs + 2000), regs, outMp4).GetAwaiter().GetResult();
                    if (!res.Success || !File.Exists(outMp4) || new FileInfo(outMp4).Length < 1024)
                        throw new InvalidOperationException($"ExportRedactedVideoAsync failed (exit={res.ExitCode}): {res.ErrorTail}");
                    return $"img={imgOut.PixelWidth}x{imgOut.PixelHeight} mp4={new FileInfo(outMp4).Length / 1024.0:0.0}KB";
                }));

                // 10. Reference PDF Export
                stages.Add(RunMeasured(name, "10_ReferencePdfExport", () =>
                {
                    string outPdf = Path.Combine(tempWork, Path.GetFileNameWithoutExtension(name) + "_ref.pdf");
                    var req = new ForensicReferenceReportRequest
                    {
                        FileName = name,
                        FilePath = video,
                        Metadata = meta,
                        Bookmarks = Array.Empty<TimelineBookmark>(),
                        OperatorNote = "실증 블랙박스 프로파일링 자동 테스트 항목"
                    };
                    ForensicReferencePdfExporter.Export(req, outPdf);
                    if (!File.Exists(outPdf) || new FileInfo(outPdf).Length < 2048)
                        throw new InvalidOperationException("Reference PDF was not written properly.");
                    return $"pdf={new FileInfo(outPdf).Length / 1024.0:0.0}KB";
                }));

                rangeFrames = Array.Empty<SampledVideoFrame>();
                windowFrames = Array.Empty<SampledVideoFrame>();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            // Extra 11. Korean Plate OCR timings using public fixtures.
            string platesDir = Path.GetFullPath("tests/korean_plates/public/images");
            if (Directory.Exists(platesDir))
            {
                string[] plateFiles = Directory.GetFiles(platesDir, "*.png").Concat(Directory.GetFiles(platesDir, "*.jpg"))
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
                if (plateFiles.Length > 0)
                {
                    stages.Add(RunMeasured("korean_plate_fixtures", "11_KoreanPlateOcrBatch", () =>
                    {
                        int valid = 0;
                        foreach (string pf in plateFiles)
                        {
                            var bi = new BitmapImage();
                            bi.BeginInit();
                            bi.CacheOption = BitmapCacheOption.OnLoad;
                            bi.UriSource = new Uri(pf, UriKind.Absolute);
                            bi.EndInit();
                            bi.Freeze();
                            PlateDetectionResult det = LicensePlateDetectorService.Instance.DetectAsync(bi, 0.25f).GetAwaiter().GetResult();
                            BitmapSource crop = det.Detections.Count > 0
                                ? (PlateEnhancementService.CropRegionAsync(bi, det.Detections[0].PixelBox).GetAwaiter().GetResult() ?? bi)
                                : bi;
                            var ocr = KoreanPlateOcrService.Instance.RecognizeBestAsync(crop, null, det.Detections.FirstOrDefault()?.IsMotorcycleOrTwoLine ?? false).GetAwaiter().GetResult();
                            if (ocr.IsValidKoreanFormat) valid++;
                        }
                        return $"valid={valid}/{plateFiles.Length}";
                    }));
                }
            }
        }
        finally
        {
            LicensePlateDetectorService.Instance.Dispose();
            PlateEnhancementService.Instance.Dispose();
            KoreanPlateOcrService.Instance.Dispose();
            RoadObjectDetectorService.Instance.Dispose();
            try { Directory.Delete(tempWork, recursive: true); } catch { /* ignore */ }
        }

        totalSw.Stop();
        using Process curProc = Process.GetCurrentProcess();
        curProc.Refresh();

        var report = new ProfileReport
        {
            Architecture = arch,
            TimestampUtc = DateTimeOffset.UtcNow,
            SamplesDir = samplesDir,
            ProcessPeakWorkingSetMB = Math.Round(curProc.PeakWorkingSet64 / (1024.0 * 1024.0), 2),
            TotalElapsedMs = Math.Round(totalSw.Elapsed.TotalMilliseconds, 1),
            PassCount = stages.Count(s => s.Status == "PASS"),
            FailCount = stages.Count(s => s.Status == "FAIL"),
            Stages = stages
        };

        Directory.CreateDirectory(Path.GetDirectoryName(outputJson)!);
        File.WriteAllText(outputJson, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        Console.WriteLine();
        Console.WriteLine($"=== Summary ({arch}) ===");
        Console.WriteLine($"Pass: {report.PassCount}, Fail: {report.FailCount}, PeakWS: {report.ProcessPeakWorkingSetMB:F1} MB, Total: {report.TotalElapsedMs / 1000.0:F2} s");
        Console.WriteLine($"Saved: {outputJson}");
        return report.FailCount == 0 ? 0 : 1;
    }

    private static IReadOnlyList<SampledVideoFrame> ExtractRangeHelper(
        string video, long startMs, long endMs, double fps, int maxFrames, int maxWidth) =>
        VideoFrameSequenceExtractor.ExtractRangeFramesAsync(video, startMs, endMs, fps, maxFrames, maxWidth).GetAwaiter().GetResult();

    private static StageMetric RunMeasured(string video, string stage, Func<string> action)
    {
        using Process proc = Process.GetCurrentProcess();
        proc.Refresh();
        double wsBefore = proc.WorkingSet64 / (1024.0 * 1024.0);
        int g0Before = GC.CollectionCount(0);
        int g1Before = GC.CollectionCount(1);
        int g2Before = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(true);

        var sw = Stopwatch.StartNew();
        string status = "PASS";
        string detail = string.Empty;
        string? error = null;

        try
        {
            detail = action();
        }
        catch (Exception ex)
        {
            status = "FAIL";
            error = $"{ex.GetType().Name}: {ex.Message}";
            detail = error;
        }

        sw.Stop();
        long allocAfter = GC.GetTotalAllocatedBytes(true);
        proc.Refresh();

        var metric = new StageMetric
        {
            Video = video,
            Stage = stage,
            Status = status,
            ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            AllocatedMB = Math.Round((allocAfter - allocBefore) / (1024.0 * 1024.0), 2),
            WorkingSetBeforeMB = Math.Round(wsBefore, 1),
            WorkingSetAfterMB = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1),
            PeakWorkingSetMB = Math.Round(proc.PeakWorkingSet64 / (1024.0 * 1024.0), 1),
            PrivateMB = Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 1),
            Gen0 = GC.CollectionCount(0) - g0Before,
            Gen1 = GC.CollectionCount(1) - g1Before,
            Gen2 = GC.CollectionCount(2) - g2Before,
            Detail = detail,
            Error = error
        };

        Console.WriteLine(
            $"  {metric.Status,-4} {metric.Stage,-28} {metric.ElapsedMs,7:F1} ms | Alloc {metric.AllocatedMB,7:F1} MB | WS {metric.WorkingSetAfterMB,6:F1} MB (Peak {metric.PeakWorkingSetMB,6:F1}) | GC {metric.Gen0}/{metric.Gen1}/{metric.Gen2} | {metric.Detail}");
        return metric;
    }
}
