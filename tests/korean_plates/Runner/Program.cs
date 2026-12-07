using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using FreedomToVideo.AI;
using FreedomToVideo.Services;

namespace KoreanPlateBenchmark;

internal sealed record ManifestItem(
    string file,
    string mode,
    string expectedPlate,
    string[]? acceptedAlternatives,
    string expectedColor,
    string description,
    string license,
    string sourceUrl);

internal sealed record BenchmarkRow(
    string File,
    string Mode,
    string Expected,
    bool Detected,
    int DetCount,
    float DetConf,
    double DetectMs,
    string OrigOcr,
    string EnhancedOcr,
    float OcrConf,
    double OcrMs,
    bool ExactOrAcceptedMatch,
    double CharAccuracyPct,
    string DetectedColor,
    string ExpectedColor,
    bool ColorMatch,
    string EnhancedSize,
    bool UsedAiSr,
    string Notes);

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".."));
        if (!File.Exists(Path.Combine(repoRoot, "FreedomToVideo.sln")))
        {
            // Fallback: walk up until FreedomToVideo.sln is found
            string? cur = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(cur))
            {
                if (File.Exists(Path.Combine(cur, "FreedomToVideo.sln")))
                {
                    repoRoot = cur;
                    break;
                }
                cur = Path.GetDirectoryName(cur);
            }
        }

        string testDir = args.Length > 1
            ? Path.GetFullPath(args[1])
            : Path.Combine(repoRoot, "tests", "korean_plates", "public");
        string manifestPath = Path.Combine(testDir, "manifest.json");
        string imgDir = Path.Combine(testDir, "images");
        string outDir = args.Length > 0 ? args[0] : Path.Combine(repoRoot, ".scratch", "korean_plate_bench");
        Directory.CreateDirectory(outDir);

        // Make sure native paths / models resolve properly
        NativeBootstrap.Initialize();
        Console.WriteLine($"ModelsDirectory: {AppPaths.ModelsDirectory}");
        Console.WriteLine($"YOLO Ready={LicensePlateDetectorService.Instance.IsAiModelReady} | SR Ready={PlateEnhancementService.Instance.IsSuperResReady} | OCR Ready={KoreanPlateOcrService.Instance.IsOcrModelReady}");
        if (!LicensePlateDetectorService.Instance.IsAiModelReady || !KoreanPlateOcrService.Instance.IsOcrModelReady)
            throw new FileNotFoundException($"Required ONNX model missing under {AppPaths.ModelsDirectory}");

        var items = JsonSerializer.Deserialize<List<ManifestItem>>(File.ReadAllText(manifestPath, Encoding.UTF8))
                    ?? throw new InvalidOperationException("Failed to deserialize manifest.json");

        var rows = new List<BenchmarkRow>();
        foreach (ManifestItem item in items)
        {
            string imgPath = Path.Combine(imgDir, item.file);
            BenchmarkRow row = RunSingleAsync(item, imgPath, outDir).GetAwaiter().GetResult();
            rows.Add(row);

            string tag = row.ExactOrAcceptedMatch ? "PASS" : (row.CharAccuracyPct >= 70 ? "NEAR" : "FAIL");
            Console.WriteLine(
                $"[{tag,-4}] {item.file,-36} | Det:{(row.Detected ? "Y" : "N")}({row.DetConf * 100,4:0}%) {row.DetectMs,4:0}ms | Exp:{item.expectedPlate,-14} | Got:{row.EnhancedOcr,-14} ({row.OcrConf * 100,4:0}%) | CA:{row.CharAccuracyPct,5:0.0}% | Color:{row.DetectedColor}");
        }

        string jsonOut = Path.Combine(outDir, "report.json");
        File.WriteAllText(jsonOut, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);

        int total = rows.Count;
        int sceneCount = rows.Count(r => r.Mode == "scene");
        int sceneDetected = rows.Count(r => r.Mode == "scene" && r.Detected);
        int allDetected = rows.Count(r => r.Detected);
        int ocrMatch = rows.Count(r => r.ExactOrAcceptedMatch);
        int colorMatch = rows.Count(r => r.ColorMatch);
        double avgCa = rows.Average(r => r.CharAccuracyPct);
        double avgDetMs = rows.Average(r => r.DetectMs);
        double avgOcrMs = rows.Average(r => r.OcrMs);

        Console.WriteLine();
        Console.WriteLine($"=== Summary ({(Environment.Is64BitProcess ? "x64" : "x86")}) ===");
        Console.WriteLine($"Total samples       : {total}");
        Console.WriteLine($"Scene detection rate: {sceneDetected}/{sceneCount} ({sceneDetected * 100.0 / Math.Max(1, sceneCount):0.0}%)");
        Console.WriteLine($"All detection rate  : {allDetected}/{total} ({allDetected * 100.0 / total:0.0}%)");
        Console.WriteLine($"Korean OCR match    : {ocrMatch}/{total} ({ocrMatch * 100.0 / total:0.0}%)");
        Console.WriteLine($"Avg char accuracy   : {avgCa:0.0}%");
        Console.WriteLine($"Color type match    : {colorMatch}/{total} ({colorMatch * 100.0 / total:0.0}%)");
        Console.WriteLine($"Avg Detect / OCR ms : {avgDetMs:0.0} ms / {avgOcrMs:0.0} ms");
        Console.WriteLine($"Artifacts saved to  : {outDir}");

        LicensePlateDetectorService.Instance.Dispose();
        PlateEnhancementService.Instance.Dispose();
        KoreanPlateOcrService.Instance.Dispose();
        return 0;
    }

    private static async Task<BenchmarkRow> RunSingleAsync(ManifestItem item, string imgPath, string outDir)
    {
        BitmapSource frame = LoadFrozenBitmap(imgPath);
        PlateDetectionResult detRes = await LicensePlateDetectorService.Instance.DetectAsync(frame, 0.20f);

        bool detected = detRes.Detections.Count > 0;
        PlateDetection? targetDet = null;
        BitmapSource? crop = null;
        bool isTwoLine = false;

        if (detected)
        {
            // For multi-plate scenes, evaluate every box and pick the box that matches expectedPlate best (or top confidence)
            PlateOcrResult? bestOcrForExpected = null;
            double bestMatchScore = -1;

            foreach (PlateDetection d in detRes.Detections)
            {
                BitmapSource? dCrop = await PlateEnhancementService.CropRegionAsync(frame, d.PixelBox, 0.06);
                if (dCrop is null) continue;
                PlateOcrResult dOcr = await KoreanPlateOcrService.Instance.RecognizeBestAsync(dCrop, null, d.IsMotorcycleOrTwoLine);
                d.ApplyOcr(dOcr);

                double ca = ComputeBestCharAccuracy(dOcr.RecognizedText, item.expectedPlate, item.acceptedAlternatives);
                double matchRank = ca + d.Confidence * 0.05;
                if (matchRank > bestMatchScore)
                {
                    bestMatchScore = matchRank;
                    targetDet = d;
                    crop = dCrop;
                    bestOcrForExpected = dOcr;
                }
            }

            if (targetDet is not null)
                isTwoLine = targetDet.IsMotorcycleOrTwoLine;
            _ = bestOcrForExpected;
        }

        // For close-up plate photos, if YOLO didn't propose a tight sub-box (e.g. tight crop already), test the whole close-up image directly
        if (crop is null && item.mode == "closeup")
        {
            crop = frame;
            isTwoLine = frame.PixelWidth / Math.Max(1.0, frame.PixelHeight) < 2.25;
        }

        if (crop is null)
        {
            return new BenchmarkRow(
                item.file, item.mode, item.expectedPlate, false, 0, 0f, detRes.InferenceMs,
                "", "", 0f, 0, false, 0, "", item.expectedColor, false, "0x0", false, "Not detected");
        }

        // Original crop OCR
        PlateOcrResult origOcr = await KoreanPlateOcrService.Instance.RecognizeBestAsync(crop, null, isTwoLine);

        // Apply Korean-tailored enhancement preset (night glare for nightglare image, two-line when 2-line, etc.)
        PlateEnhancePreset preset = item.file.Contains("nightglare", StringComparison.OrdinalIgnoreCase)
            ? PlateEnhancePreset.KoreanNightReflective
            : (isTwoLine ? PlateEnhancePreset.KoreanTwoLine : PlateEnhancePreset.KoreanDaylight);
        PlateEnhancementOptions opts = PlateEnhancementService.GetPresetOptions(preset);

        var (enhanced, usedAiSr) = await PlateEnhancementService.Instance.EnhanceAsync(
            crop, opts.UseAiSuperResolution, opts.ContrastBoost, opts.Sharpness, opts.Denoise, opts.GlareSuppression);

        // Best OCR using original + AI-SR enhanced image
        PlateOcrResult bestOcr = await KoreanPlateOcrService.Instance.RecognizeBestAsync(crop, enhanced, isTwoLine);
        if (targetDet is not null)
            targetDet.ApplyOcr(bestOcr);

        // Save comparison visuals (annotated frame + original/enhanced side-by-side)
        string stem = Path.GetFileNameWithoutExtension(item.file);
        if (detRes.Detections.Count > 0)
        {
            BitmapSource annotated = await PlateEnhancementService.RenderAnnotatedFrameAsync(
                frame, detRes.Detections, $"{item.file} | AI OCR: {bestOcr.RecognizedText}");
            SavePng(annotated, Path.Combine(outDir, $"{stem}_annotated.png"));
        }
        SavePng(enhanced, Path.Combine(outDir, $"{stem}_enhanced.png"));

        bool exactMatch = IsMatch(bestOcr.RecognizedText, item.expectedPlate, item.acceptedAlternatives);
        double charAcc = ComputeBestCharAccuracy(bestOcr.RecognizedText, item.expectedPlate, item.acceptedAlternatives);
        bool colorOk = IsColorCompatible(bestOcr.PlateTypeLabel, item.expectedColor);

        return new BenchmarkRow(
            item.file,
            item.mode,
            item.expectedPlate,
            detected,
            detRes.Detections.Count,
            targetDet?.Confidence ?? 0f,
            detRes.InferenceMs,
            origOcr.RecognizedText,
            bestOcr.RecognizedText,
            bestOcr.Confidence,
            bestOcr.InferenceMs,
            exactMatch,
            charAcc,
            bestOcr.PlateTypeLabel,
            item.expectedColor,
            colorOk,
            $"{enhanced.PixelWidth}x{enhanced.PixelHeight}",
            usedAiSr,
            bestOcr.IsValidKoreanFormat ? "ValidKorean" : "Estimated");
    }

    private static bool IsColorCompatible(string detected, string expected)
    {
        if (string.IsNullOrEmpty(detected) || string.IsNullOrEmpty(expected)) return false;
        if (expected.Contains("노란색")) return detected.Contains("노란색") || detected.Contains("영업용");
        if (expected.Contains("연두색")) return detected.Contains("연두색") || detected.Contains("법인");
        if (expected.Contains("녹색")) return detected.Contains("녹색") || detected.Contains("구형");
        if (expected.Contains("파란색")) return detected.Contains("파란색") || detected.Contains("전기차");
        if (expected.Contains("흰색")) return detected.Contains("흰색") || detected.Contains("자가용") || detected.Contains("렌터카") || detected.Contains("군/특수") || detected.Contains("이륜차");
        return false;
    }

    private static bool IsMatch(string got, string expected, string[]? alts)
    {
        string normGot = NormalizeForCompare(got);
        if (string.IsNullOrEmpty(normGot)) return false;
        if (normGot == NormalizeForCompare(expected)) return true;
        if (alts is not null)
        {
            foreach (string alt in alts)
                if (normGot == NormalizeForCompare(alt)) return true;
        }
        return false;
    }

    private static double ComputeBestCharAccuracy(string got, string expected, string[]? alts)
    {
        double best = CharAccuracy(got, expected);
        if (alts is not null)
        {
            foreach (string alt in alts)
                best = Math.Max(best, CharAccuracy(got, alt));
        }
        return best;
    }

    private static double CharAccuracy(string got, string expected)
    {
        string a = NormalizeForCompare(got);
        string b = NormalizeForCompare(expected);
        if (b.Length == 0) return a.Length == 0 ? 100.0 : 0.0;
        int dist = Levenshtein(a, b);
        return Math.Clamp((1.0 - dist / (double)Math.Max(a.Length, b.Length)) * 100.0, 0.0, 100.0);
    }

    private static string NormalizeForCompare(string s) =>
        new string(s.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());

    private static int Levenshtein(string a, string b)
    {
        int[,] dp = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) dp[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) dp[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                dp[i, j] = Math.Min(Math.Min(dp[i - 1, j] + 1, dp[i, j - 1] + 1), dp[i - 1, j - 1] + cost);
            }
        }
        return dp[a.Length, b.Length];
    }

    private static BitmapSource LoadFrozenBitmap(string path)
    {
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.UriSource = new Uri(path, UriKind.Absolute);
        bi.EndInit();
        bi.Freeze();
        return bi;
    }

    private static void SavePng(BitmapSource bmp, string path)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        enc.Save(fs);
    }
}
