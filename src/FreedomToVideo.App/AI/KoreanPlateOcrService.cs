using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using FreedomToVideo.Services;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace FreedomToVideo.AI;

/// <summary>
/// Offline Korean license plate OCR and plate-type classifier backed by
/// PaddleOCR PP-OCRv5 Korean mobile recognition ONNX (Apache-2.0) and Korean
/// license plate grammar rules. Runs 100% offline on CPU.
/// </summary>
public sealed class KoreanPlateOcrService : IDisposable
{
    private const int ModelInputHeight = 48;
    private const int MinPaddedWidth = 160;
    private const int MaxResizedWidth = 640;

    private static readonly string[] KoreanRegions =
    {
        "서울", "부산", "대구", "인천", "광주", "대전", "울산", "세종",
        "경기", "강원", "충북", "충남", "전북", "전남", "경북", "경남", "제주"
    };

    private static readonly HashSet<char> ValidPlateHangul = new(
        "가나다라마거너더러머버서어저고노도로모보소오조구누두루무부수우주아바사자배하허호국합육해공외영준협임");

    private static readonly HashSet<char> CommercialHangul = new("아바사자배");
    private static readonly HashSet<char> RentalHangul = new("하허호");
    private static readonly HashSet<char> MilitaryHangul = new("국합육해공");

    private static readonly Regex RegexModern8Or7 = new(
        @"^(?:(?<reg>[가-힣]{2})\s*)?(?<front>\d{2,3})\s*(?<kor>[가-힣])\s*(?<back>\d{4})$",
        RegexOptions.Compiled);

    private static readonly Regex RegexStackedBlobAnd7 = new(
        @"^(?<blob>[가-힣])\s*(?<front>\d{2})\s*(?<kor>[가-힣])\s*(?<back>\d{4})$",
        RegexOptions.Compiled);

    private static readonly Regex RegexMotorcycleOrTwoLine = new(
        @"^(?<prefix>(?:[가-힣]{1,4}\s*){1,2})\s*(?<kor>[가-힣])\s*(?<back>\d{4})$",
        RegexOptions.Compiled);

    private static readonly Regex RegexOsdDateTime = new(
        @"(?<y>20\d{2})\s*[-./]\s*(?<mo>0[1-9]|1[0-2])\s*[-./]\s*(?<d>0[1-9]|[12]\d|3[01])\s+(?<h>[01]\d|2[0-3])\s*[:;.]\s*(?<m>[0-5]\d)\s*[:;.]\s*(?<s>[0-5]\d)",
        RegexOptions.Compiled);

    private static readonly Regex RegexOsdTimeOnly = new(
        @"(?<!\d)(?<h>[01]\d|2[0-3])\s*[:;]\s*(?<m>[0-5]\d)\s*[:;]\s*(?<s>[0-5]\d)(?!\d)",
        RegexOptions.Compiled);

    private static readonly Regex RegexLeadingBoltKor = new(
        @"^[01Ool·•]+(?=[가-힣])",
        RegexOptions.Compiled);

    private static readonly Regex RegexTwoLineNoHangul = new(
        @"^(?<reg>[가-힣]{2})\s+(?<front>\d{2})\s+(?<back>\d{4})$",
        RegexOptions.Compiled);

    private static readonly Regex RegexLegacyDash = new(
        @"^(?<reg>[가-힣]{2})\s*(?<front>\d{1,2})\s*(?<mid>\d)-(?<back>\d{4})$",
        RegexOptions.Compiled);

    public static KoreanPlateOcrService Instance { get; } = new();

    private readonly object _sessionLock = new();
    private readonly object _runLock = new();
    private volatile InferenceSession? _session;
    private string _inputName = "x";
    private string[] _vocab = Array.Empty<string>();
    private bool _initAttempted;
    private volatile bool _disposed;

    private KoreanPlateOcrService() { }

    public bool IsOcrModelReady =>
        File.Exists(AppPaths.PlateOcrModelPath) && File.Exists(AppPaths.PlateOcrDictPath);

    public Task<PlateOcrResult> RecognizeAsync(
        BitmapSource crop,
        bool isTwoLineHint = false,
        CancellationToken ct = default) =>
        RecognizeBestAsync(crop, enhancedCrop: null, isTwoLineHint, ct);

    /// <summary>
    /// Aggregates OCR across multiple temporal plate crops using validity-boosted confidence voting
    /// and positional character consensus for blurry/low-res multi-frame sequences.
    /// </summary>
    public async Task<PlateOcrResult> RecognizeMultiFrameVotingAsync(
        IReadOnlyList<BitmapSource> plateCrops,
        bool isTwoLineHint = false,
        CancellationToken ct = default)
    {
        if (plateCrops is null || plateCrops.Count == 0)
            return new PlateOcrResult { PlateTypeLabel = "프레임 없음" };

        var results = new List<PlateOcrResult>(plateCrops.Count);
        foreach (BitmapSource crop in plateCrops)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await RecognizeAsync(crop, isTwoLineHint, ct).ConfigureAwait(false));
        }

        List<PlateOcrResult> valid = results.Where(r => !string.IsNullOrWhiteSpace(r.RecognizedText)).ToList();
        if (valid.Count == 0) return results[0];
        if (valid.Count == 1) return valid[0];

        var tally = new Dictionary<string, (double Weight, PlateOcrResult Rep)>(StringComparer.Ordinal);
        foreach (PlateOcrResult r in valid)
        {
            double w = r.Confidence + (r.IsValidKoreanFormat ? 0.35 : 0.0);
            if (tally.TryGetValue(r.RecognizedText, out var prev))
            {
                PlateOcrResult rep = r.Confidence > prev.Rep.Confidence ? r : prev.Rep;
                tally[r.RecognizedText] = (prev.Weight + w, rep);
            }
            else
            {
                tally[r.RecognizedText] = (w, r);
            }
        }

        PlateOcrResult winner = tally.Values.OrderByDescending(kv => kv.Weight).First().Rep;
        double avgConf = valid.Where(r => r.RecognizedText == winner.RecognizedText).Average(r => (double)r.Confidence);
        return new PlateOcrResult
        {
            RecognizedText = winner.RecognizedText,
            RawText = winner.RawText,
            IsValidKoreanFormat = winner.IsValidKoreanFormat,
            ColorKind = winner.ColorKind,
            PlateTypeLabel = winner.PlateTypeLabel + $" ({valid.Count}F 투표)",
            Confidence = (float)Math.Clamp(avgConf, 0.0, 0.999),
            InferenceMs = results.Sum(r => r.InferenceMs)
        };
    }

    internal async Task ReadDetectionAsync(BitmapSource frame, PlateDetection detection, CancellationToken ct)
    {
        BitmapSource? crop = await PlateEnhancementService.CropRegionAsync(frame, detection.PixelBox, 0.06, ct)
            .ConfigureAwait(false);
        if (crop is null) return;
        PlateOcrResult result = await RecognizeBestAsync(crop, enhancedCrop: null,
            isTwoLineHint: detection.IsMotorcycleOrTwoLine, ct: ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        detection.ApplyOcr(result);
    }

    public async Task<PlateOcrResult> RecognizeBestAsync(
        BitmapSource originalCrop,
        BitmapSource? enhancedCrop = null,
        bool isTwoLineHint = false,
        CancellationToken ct = default)
    {
        if (originalCrop is null || originalCrop.PixelWidth < 8 || originalCrop.PixelHeight < 6)
        {
            return new PlateOcrResult
            {
                PlateTypeLabel = "영역 부족"
            };
        }

        BitmapSource origBgra = await LicensePlateDetectorService.EnsureFrozenBgra32Async(originalCrop, ct).ConfigureAwait(false);
        byte[] origPixels = CopyBgraPixels(origBgra, out int ow, out int oh, out int oStride);

        BitmapSource? enhBgra = enhancedCrop is not null
            ? await LicensePlateDetectorService.EnsureFrozenBgra32Async(enhancedCrop, ct).ConfigureAwait(false)
            : null;
        byte[]? enhPixels = null;
        int ew = 0, eh = 0, eStride = 0;
        if (enhBgra is not null)
            enhPixels = CopyBgraPixels(enhBgra, out ew, out eh, out eStride);

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();

            var (colorKind, baseColorLabel) = ClassifyPlateColor(origPixels, ow, oh, oStride);
            InferenceSession? session = GetOrCreateSession();
            if (session is null || _vocab.Length == 0)
            {
                sw.Stop();
                return new PlateOcrResult
                {
                    ColorKind = colorKind,
                    PlateTypeLabel = baseColorLabel,
                    InferenceMs = sw.Elapsed.TotalMilliseconds
                };
            }

            var candidates = new List<OcrCandidate>();
            double aspect = ow / Math.Max(1.0, oh);
            // Many 2-line yellow/green plates cropped with modest padding have aspect ratios up to ~2.60
            bool tryTwoLine = isTwoLineHint || aspect < 2.60;

            EvaluateImageCandidates(session, origPixels, ow, oh, oStride, colorKind, tryTwoLine, candidates, ct);

            // Skip second full multi-pass OCR evaluation on enhanced crop if original already produced high-confidence valid plate
            bool hasStrongOrig = candidates.Any(c => c.IsValid && c.Confidence >= 0.93f && HasCompletePrefix(c.FormattedText, colorKind));
            if (!hasStrongOrig && enhPixels is not null && ew >= 12 && eh >= 8)
                EvaluateImageCandidates(session, enhPixels, ew, eh, eStride, colorKind, tryTwoLine, candidates, ct);

            OcrCandidate best = candidates
                .OrderByDescending(c => c.Score)
                .FirstOrDefault();

            string finalText = best.FormattedText ?? string.Empty;
            string rawText = best.RawText ?? string.Empty;
            bool valid = best.IsValid;
            float conf = best.Confidence;

            // Stacked 2-char regional prefix on the left edge of 1-line yellow/green narrow plates (부산, 대구, 경북, etc.)
            if ((colorKind == PlateColorKind.YellowCommercial || colorKind == PlateColorKind.GreenLegacy) &&
                !string.IsNullOrEmpty(finalText))
            {
                Match noReg = RegexModern8Or7.Match(finalText);
                if (noReg.Success && !noReg.Groups["reg"].Success && noReg.Groups["front"].Value.Length == 2)
                {
                    byte[] stackedSrc = enhPixels ?? origPixels;
                    int sW = enhPixels is not null ? ew : ow;
                    int sH = enhPixels is not null ? eh : oh;
                    int sStride = enhPixels is not null ? eStride : oStride;
                    string stackedReg = TryReadStackedRegion(session, stackedSrc, sW, sH, sStride);
                    if (!string.IsNullOrEmpty(stackedReg))
                    {
                        finalText = $"{stackedReg} {finalText}";
                        rawText = $"{stackedReg} {rawText}";
                    }
                }
            }

            string refinedLabel = RefinePlateTypeLabel(colorKind, baseColorLabel, finalText, best.FromTwoLineSplit);
            sw.Stop();
            return new PlateOcrResult
            {
                RecognizedText = finalText,
                RawText = rawText,
                Confidence = conf,
                IsValidKoreanFormat = valid,
                ColorKind = colorKind,
                PlateTypeLabel = refinedLabel,
                InferenceMs = sw.Elapsed.TotalMilliseconds
            };
        }, ct).ConfigureAwait(false);
    }

    private void EvaluateImageCandidates(
        InferenceSession session,
        byte[] bgra,
        int w,
        int h,
        int stride,
        PlateColorKind colorKind,
        bool tryTwoLine,
        List<OcrCandidate> candidates,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 1. Standard 1-line pass
        var (fullRaw, fullConf) = RunSingleLineOcr(session, bgra, w, h, stride, invert: false);
        AddCandidate(candidates, fullRaw, fullConf, isTwoLine: false);

        if (!tryTwoLine && HasStrongCompleteCandidate(candidates, colorKind, 0.93f))
            return;

        // 2. Contrast-normalized 1-line pass early to gauge if ROI contains any text signal at all
        byte[] stretched = CreateContrastNormalizedBgra(bgra, w, h, stride);
        var (stRaw, stConf) = RunSingleLineOcr(session, stretched, w, h, w * 4, invert: false);
        AddCandidate(candidates, stRaw, stConf, isTwoLine: false);

        if (!tryTwoLine && HasStrongCompleteCandidate(candidates, colorKind, 0.93f))
            return;

        // Fast exit on empty road/sky background crops: if neither raw nor contrast-normalized 1-line pass
        // found >= 2 alphanumeric/Hangul characters and confidence < 0.35, skip 2-line / bolt / tilt passes.
        bool hasAnyTextSignal =
            CountPlateSymbols(fullRaw) >= 2 ||
            CountPlateSymbols(stRaw) >= 2 ||
            fullConf >= 0.35f ||
            stConf >= 0.35f;

        if (!hasAnyTextSignal && !tryTwoLine)
            return;

        // 3. Two-line band passes (using both outer framing and tightened interior framing to ignore bumper/bolts)
        if (tryTwoLine)
        {
            EvaluateTwoLinePasses(session, bgra, w, h, stride, invert: false, colorKind, candidates);
            if (!HasStrongCompleteCandidate(candidates, colorKind, 0.93f) &&
                (hasAnyTextSignal || candidates.Count > 0))
            {
                EvaluateTwoLinePasses(session, stretched, w, h, w * 4, invert: false, colorKind, candidates);
            }
        }

        if (HasStrongCompleteCandidate(candidates, colorKind, 0.93f))
            return;

        if (!hasAnyTextSignal && candidates.All(c => CountPlateSymbols(c.RawText) < 2))
            return;

        // 4. Bolt-free horizontal band (y: 26%..94%) for 335x155 plates where hex bolts sit above characters
        if (w >= 48 && h >= 28 && w / Math.Max(1.0, h) < 2.9)
        {
            int bx = (int)Math.Round(w * 0.04);
            int by = (int)Math.Round(h * 0.25);
            int bw = w - bx * 2;
            int bh = h - by - (int)Math.Round(h * 0.05);
            if (bw >= 32 && bh >= 14)
            {
                byte[] boltFree = CropRegion(stretched, w, h, w * 4, bx, by, bw, bh);
                var (bfRaw, bfConf) = RunSingleLineOcr(session, boltFree, bw, bh, bw * 4, invert: false);
                AddCandidate(candidates, bfRaw, bfConf, isTwoLine: false);
            }
        }

        // 5. Right-shifted crop skipping left Euro KOR strip (~12%) or left stacked region (~19%)
        if (w >= 48)
        {
            double skipLeft = colorKind == PlateColorKind.YellowCommercial ? 0.19 : 0.12;
            int trimX = (int)Math.Round(w * skipLeft);
            int trimY = (int)Math.Round(h * 0.08);
            int cw = w - trimX - (int)Math.Round(w * 0.04);
            int ch = h - trimY * 2;
            if (cw >= 32 && ch >= 12)
            {
                byte[] rightCrop = CropRegion(stretched, w, h, w * 4, trimX, trimY, cw, ch);
                var (trimRaw, trimConf) = RunSingleLineOcr(session, rightCrop, cw, ch, cw * 4, invert: false);
                AddCandidate(candidates, trimRaw, trimConf, isTwoLine: false);
            }
        }

        // 6. Inverted pass for dark-background white-letter plates (legacy green / diplomatic blue / deep shadow)
        bool darkBg = colorKind is PlateColorKind.GreenLegacy or PlateColorKind.BlueElectric or PlateColorKind.DiplomaticOrMilitary;
        if (darkBg || candidates.All(c => !c.IsValid || c.Confidence < 0.75f))
        {
            var (invRaw, invConf) = RunSingleLineOcr(session, stretched, w, h, w * 4, invert: true);
            AddCandidate(candidates, invRaw, invConf, isTwoLine: false);

            if (tryTwoLine && (darkBg || CountPlateSymbols(invRaw) >= 2))
                EvaluateTwoLinePasses(session, stretched, w, h, w * 4, invert: true, colorKind, candidates);
        }

        // 7. Fallback tilt-deskew pass (-9° / +9°) when syntax is invalid OR a 2-line crop still lacks its regional prefix
        bool needsDeskew = !candidates.Any(c => c.IsValid) ||
                           (tryTwoLine && !candidates.Any(c => c.IsValid && HasCompletePrefix(c.FormattedText, colorKind)));
        if (needsDeskew &&
            candidates.Any(c => CountPlateSymbols(c.RawText) >= 3) &&
            w >= 40 && h >= 16)
        {
            foreach (double angleDeg in new[] { -9.0, 9.0 })
            {
                ct.ThrowIfCancellationRequested();
                byte[] rot = RotateBgra(stretched, w, h, w * 4, angleDeg);
                var (rRaw, rConf) = RunSingleLineOcr(session, rot, w, h, w * 4, invert: false);
                AddCandidate(candidates, rRaw, rConf, isTwoLine: false);

                if (tryTwoLine)
                    EvaluateTwoLinePasses(session, rot, w, h, w * 4, invert: false, colorKind, candidates);
            }
        }
    }

    private void EvaluateTwoLinePasses(
        InferenceSession session,
        byte[] bgra,
        int w,
        int h,
        int stride,
        bool invert,
        PlateColorKind colorKind,
        List<OcrCandidate> candidates)
    {
        // Pass A: standard upper/lower split
        RunTwoLineSplit(session, bgra, w, h, stride, 0.04, 0.96, 0.05, 0.46, 0.04, 0.96, 0.39, 0.95, invert, false, false, candidates);

        // Pass B: tighter interior split skipping outer frame & corner bolts
        if (w >= 64 && h >= 40)
            RunTwoLineSplit(session, bgra, w, h, stride, 0.09, 0.91, 0.10, 0.45, 0.09, 0.91, 0.42, 0.90, invert, false, false, candidates);

        bool hasSymbol = candidates.Any(c => CountPlateSymbols(c.RawText) >= 2);
        if (!hasSymbol) return;

        // Pass C1: independent top-band horizontal trim (skips left/right bolts flanking top region name on bus/motorcycle plates)
        if (!HasStrongCompleteCandidate(candidates, colorKind, 0.90f) && w >= 36 && h >= 22)
        {
            RunTwoLineSplit(session, bgra, w, h, stride, 0.21, 0.79, 0.10, 0.44, 0.05, 0.95, 0.43, 0.91,
                invert, perBandContrast: true, useRedChannel: false, candidates);
        }

        // Pass C2: blue-ink motorcycle 2-line plate enhancement (Red channel suppresses brown decals/rust & corner bolts)
        if (!invert &&
            colorKind == PlateColorKind.WhitePrivate &&
            !candidates.Any(c => c.IsValid) &&
            w >= 48 && h >= 32)
        {
            RunTwoLineSplit(session, bgra, w, h, stride, 0.30, 0.80, 0.14, 0.43, 0.08, 0.93, 0.45, 0.86,
                invert: false, perBandContrast: false, useRedChannel: true, candidates);
            if (!candidates.Any(c => c.IsValid))
            {
                RunTwoLineSplit(session, bgra, w, h, stride, 0.23, 0.80, 0.12, 0.44, 0.06, 0.94, 0.44, 0.88,
                    invert: false, perBandContrast: false, useRedChannel: true, candidates);
            }
        }
    }

    private void RunTwoLineSplit(
        InferenceSession session,
        byte[] bgra,
        int w,
        int h,
        int stride,
        double topX0Ratio,
        double topX1Ratio,
        double topY0,
        double topY1,
        double botX0Ratio,
        double botX1Ratio,
        double botY0,
        double botY1,
        bool invert,
        bool perBandContrast,
        bool useRedChannel,
        List<OcrCandidate> candidates)
    {
        if (w < 20 || h < 14) return;
        int tx0 = Math.Clamp((int)Math.Round(w * topX0Ratio), 0, Math.Max(0, w - 16));
        int tcw = Math.Clamp((int)Math.Round(w * topX1Ratio) - tx0, 16, w - tx0);
        int ty = Math.Clamp((int)Math.Round(h * topY0), 0, Math.Max(0, h - 8));
        int th = Math.Clamp((int)Math.Round(h * (topY1 - topY0)), 8, h - ty);
        byte[] topBuf = CropRegion(bgra, w, h, stride, tx0, ty, tcw, th);
        if (useRedChannel) topBuf = CreateRedChannelContrastBgra(topBuf, tcw, th, tcw * 4);
        else if (perBandContrast) topBuf = CreateContrastNormalizedBgra(topBuf, tcw, th, tcw * 4);
        var (topTxt, topConf) = RunSingleLineOcr(session, topBuf, tcw, th, tcw * 4, invert);

        int bx0 = Math.Clamp((int)Math.Round(w * botX0Ratio), 0, Math.Max(0, w - 16));
        int bcw = Math.Clamp((int)Math.Round(w * botX1Ratio) - bx0, 16, w - bx0);
        int by = Math.Clamp((int)Math.Round(h * botY0), 0, Math.Max(0, h - 10));
        int bh = Math.Clamp((int)Math.Round(h * (botY1 - botY0)), 10, h - by);
        byte[] botBuf = CropRegion(bgra, w, h, stride, bx0, by, bcw, bh);
        if (useRedChannel) botBuf = CreateRedChannelContrastBgra(botBuf, bcw, bh, bcw * 4);
        else if (perBandContrast) botBuf = CreateContrastNormalizedBgra(botBuf, bcw, bh, bcw * 4);
        var (botTxt, botConf) = RunSingleLineOcr(session, botBuf, bcw, bh, bcw * 4, invert);

        if (string.IsNullOrWhiteSpace(topTxt) || string.IsNullOrWhiteSpace(botTxt))
            return;

        // Guard against single-line plates that span vertically due to camera tilt:
        // a genuine 2-line plate never has 4 consecutive digits on the top line AND 4 digits on the bottom line.
        if (Regex.IsMatch(topTxt, @"\d{4}") && Regex.IsMatch(botTxt, @"\d{3,4}"))
            return;

        string cleanTop = topTxt.Trim();
        string cleanBot = botTxt.Trim();
        float mergedConf = (topConf * 0.42f) + (botConf * 0.58f);
        AddCandidate(candidates, $"{cleanTop} {cleanBot}", mergedConf, isTwoLine: true);

        string strippedTop = RegexLeadingBoltKor.Replace(cleanTop, "").Trim();
        if (!string.IsNullOrEmpty(strippedTop) && strippedTop != cleanTop)
            AddCandidate(candidates, $"{strippedTop} {cleanBot}", mergedConf, isTwoLine: true);
    }

    private string TryReadStackedRegion(InferenceSession session, byte[] bgra, int w, int h, int stride)
    {
        try
        {
            // Try two slightly different left-strip windows to cover tight vs padded crops
            foreach (double xEndRatio in new[] { 0.22, 0.27 })
            {
                int rx = Math.Clamp((int)Math.Round(w * 0.03), 0, w - 8);
                int rw = Math.Clamp((int)Math.Round(w * xEndRatio) - rx, 8, w - rx);
                int topY = Math.Clamp((int)Math.Round(h * 0.08), 0, h - 6);
                int topH = Math.Clamp((int)Math.Round(h * 0.44), 6, h - topY);
                int botY = Math.Clamp((int)Math.Round(h * 0.47), 0, h - 6);
                int botH = Math.Clamp((int)Math.Round(h * 0.45), 6, h - botY);

                byte[] topStrip = CreateContrastNormalizedBgra(CropRegion(bgra, w, h, stride, rx, topY, rw, topH), rw, topH, rw * 4);
                byte[] botStrip = CreateContrastNormalizedBgra(CropRegion(bgra, w, h, stride, rx, botY, rw, botH), rw, botH, rw * 4);

                var (c1, p1) = RunSingleLineOcr(session, topStrip, rw, topH, rw * 4, invert: false);
                var (c2, p2) = RunSingleLineOcr(session, botStrip, rw, botH, rw * 4, invert: false);

                char ch1 = c1.FirstOrDefault(ch => ch >= 0xAC00 && ch <= 0xD7A3);
                char ch2 = c2.FirstOrDefault(ch => ch >= 0xAC00 && ch <= 0xD7A3);
                if (ch1 == '\0' && ch2 == '\0') continue;

                string exact = new string(new[] { ch1, ch2 }).Trim('\0');
                if (KoreanRegions.Contains(exact)) return exact;

                if (exact.Length == 2)
                {
                    string snapped = SnapToKoreanRegion(exact);
                    if (!string.IsNullOrEmpty(snapped)) return snapped;
                }

                if ((p1 >= 0.45f || p2 >= 0.45f) && exact.Length >= 1)
                {
                    var firstMatches = ch1 != '\0' ? KoreanRegions.Where(r => r[0] == ch1).ToList() : new List<string>();
                    if (firstMatches.Count == 1) return firstMatches[0];
                    var secondMatches = ch2 != '\0' ? KoreanRegions.Where(r => r[1] == ch2).ToList() : new List<string>();
                    if (secondMatches.Count == 1) return secondMatches[0];
                }
            }
            return string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private (string Text, float Confidence) RunSingleLineOcr(
        InferenceSession session,
        byte[] bgra,
        int w,
        int h,
        int stride,
        bool invert)
    {
        int scaledW = Math.Clamp((int)Math.Round(w * (ModelInputHeight / (double)Math.Max(1, h))), 24, MaxResizedWidth);
        int paddedW = Math.Max(MinPaddedWidth, ((scaledW + 15) / 16) * 16);
        int plane = ModelInputHeight * paddedW;

        float[] data = ArrayPool<float>.Shared.Rent(3 * plane);
        try
        {
            Span<(int Off0, int Off1, float Wx)> xMap = stackalloc (int, int, float)[scaledW];
            float invScaleX = w / (float)scaledW;
            float invScaleY = h / (float)ModelInputHeight;
            for (int x = 0; x < scaledW; x++)
            {
                float sxf = (x + 0.5f) * invScaleX - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(sxf), 0, w - 1);
                int x1 = Math.Clamp(x0 + 1, 0, w - 1);
                xMap[x] = (x0 * 4, x1 * 4, Math.Clamp(sxf - x0, 0f, 1f));
            }

            Span<float> ch0 = data.AsSpan(0, plane);
            Span<float> ch1 = data.AsSpan(plane, plane);
            Span<float> ch2 = data.AsSpan(plane * 2, plane);
            int rightPad = paddedW - scaledW;
            const float inv1275 = 1f / 127.5f;

            for (int y = 0; y < ModelInputHeight; y++)
            {
                float syf = (y + 0.5f) * invScaleY - 0.5f;
                int y0 = Math.Clamp((int)MathF.Floor(syf), 0, h - 1);
                int y1 = Math.Clamp(y0 + 1, 0, h - 1);
                float wy = Math.Clamp(syf - y0, 0f, 1f);
                int row0 = y0 * stride;
                int row1 = y1 * stride;
                int dstRow = y * paddedW;

                for (int x = 0; x < scaledW; x++)
                {
                    var (ox0, ox1, wx) = xMap[x];
                    int i00 = row0 + ox0;
                    int i10 = row0 + ox1;
                    int i01 = row1 + ox0;
                    int i11 = row1 + ox1;

                    float b = Bilinear(bgra[i00], bgra[i10], bgra[i01], bgra[i11], wx, wy) * inv1275 - 1f;
                    float g = Bilinear(bgra[i00 + 1], bgra[i10 + 1], bgra[i01 + 1], bgra[i11 + 1], wx, wy) * inv1275 - 1f;
                    float r = Bilinear(bgra[i00 + 2], bgra[i10 + 2], bgra[i01 + 2], bgra[i11 + 2], wx, wy) * inv1275 - 1f;

                    if (invert)
                    {
                        b = -b;
                        g = -g;
                        r = -r;
                    }

                    int dst = dstRow + x;
                    ch0[dst] = b;
                    ch1[dst] = g;
                    ch2[dst] = r;
                }
                if (rightPad > 0)
                {
                    // 0.0 == normalized mid-gray padding
                    ch0.Slice(dstRow + scaledW, rightPad).Clear();
                    ch1.Slice(dstRow + scaledW, rightPad).Clear();
                    ch2.Slice(dstRow + scaledW, rightPad).Clear();
                }
            }

            var tensor = new DenseTensor<float>(data.AsMemory(0, 3 * plane), new[] { 1, 3, ModelInputHeight, paddedW });
            lock (_runLock)
            {
                if (_disposed) return (string.Empty, 0f);
                InferenceSession activeSession = _session ?? session;
                using var results = activeSession.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, tensor) });
                Tensor<float> outTensor = results.First().AsTensor<float>();
                int seqLen = outTensor.Dimensions[1];
                int numClasses = outTensor.Dimensions[2];
                if (outTensor is DenseTensor<float> denseOut && outTensor.Strides[1] == numClasses && outTensor.Strides[2] == 1)
                    return DecodeCtcSequence(denseOut.Buffer.Span, seqLen, numClasses);
                return DecodeCtcSequence(outTensor.ToArray(), seqLen, numClasses);
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(data);
        }
    }

    private (string Text, float Confidence) DecodeCtcSequence(ReadOnlySpan<float> flatOut, int seqLen, int numClasses)
    {
        var sb = new StringBuilder();
        int prevIdx = -1;
        double probSum = 0;
        int charCount = 0;

        for (int t = 0; t < seqLen; t++)
        {
            int rowBase = t * numClasses;
            int bestIdx = 0;
            float bestProb = flatOut[rowBase];
            for (int c = 1; c < numClasses; c++)
            {
                float p = flatOut[rowBase + c];
                if (p > bestProb)
                {
                    bestProb = p;
                    bestIdx = c;
                }
            }

            if (bestIdx != 0 && bestIdx != prevIdx && bestIdx < _vocab.Length)
            {
                string tok = _vocab[bestIdx];
                if (!string.IsNullOrEmpty(tok))
                {
                    sb.Append(tok);
                    if (tok != " ")
                    {
                        probSum += bestProb;
                        charCount++;
                    }
                }
            }
            prevIdx = bestIdx;
        }

        float avg = charCount > 0 ? (float)(probSum / charCount) : 0f;
        return (sb.ToString().Trim(), avg);
    }

    private static int CountPlateSymbols(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        int n = 0;
        foreach (char c in text)
        {
            if (char.IsDigit(c) || (c >= 0xAC00 && c <= 0xD7A3))
                n++;
        }
        return n;
    }

    private static bool HasCompletePrefix(string formattedText, PlateColorKind colorKind)
    {
        if (string.IsNullOrWhiteSpace(formattedText)) return false;
        if (colorKind is PlateColorKind.YellowCommercial or PlateColorKind.GreenLegacy)
        {
            Match m = RegexModern8Or7.Match(formattedText);
            if (m.Success && !m.Groups["reg"].Success && m.Groups["front"].Value.Length == 2)
                return false;
        }
        return true;
    }

    private static bool HasStrongCompleteCandidate(
        List<OcrCandidate> candidates,
        PlateColorKind colorKind,
        float threshold) =>
        candidates.Any(c => c.IsValid && c.Confidence >= threshold && HasCompletePrefix(c.FormattedText, colorKind));

    private static void AddCandidate(List<OcrCandidate> list, string raw, float conf, bool isTwoLine)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        var (formatted, valid, completenessBonus) = FormatKoreanPlate(raw, isTwoLine);
        if (string.IsNullOrWhiteSpace(formatted)) return;

        double score = conf + (valid ? 0.50 : 0.0) + completenessBonus;
        list.Add(new OcrCandidate(formatted, raw, conf, valid, isTwoLine, score));
    }

    internal static (string Formatted, bool IsValidKoreanFormat, double CompletenessBonus) FormatKoreanPlate(
        string rawText,
        bool isTwoLine = false)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return (string.Empty, false, 0);

        string s = rawText.Trim();
        s = Regex.Replace(s, @"\bK[O0Q]?R\b", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"[·•_.,:;!@#$%^&*()=+|\\/""'<>?\[\]{}~]", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        s = NormalizeDigitLookalikes(s);

        string compact = Regex.Replace(s, @"[^\d가-힣\- ]", "").Trim();
        compact = Regex.Replace(compact, @"\s+", " ");

        foreach (string probe in BuildFormatProbes(compact))
        {
            Match m8 = RegexModern8Or7.Match(probe);
            if (m8.Success)
            {
                string reg = m8.Groups["reg"].Value;
                string front = m8.Groups["front"].Value;
                char kor = m8.Groups["kor"].Value[0];
                string back = m8.Groups["back"].Value;
                if (!string.IsNullOrEmpty(reg) && !KoreanRegions.Contains(reg))
                    reg = SnapToKoreanRegion(reg);

                bool regionValid = string.IsNullOrEmpty(reg) || KoreanRegions.Contains(reg);
                bool korValid = ValidPlateHangul.Contains(kor);

                if (regionValid)
                {
                    if (!string.IsNullOrEmpty(reg) && front.Length == 3)
                    {
                        // Korean regional plates strictly have 2 front digits; a 3rd digit is usually a bolt ('0'/'1')
                        if (isTwoLine && (front[2] == '0' || front[2] == '1'))
                        {
                            string clampedFront = front[..2];
                            string trimmedFmt = $"{reg} {clampedFront} {kor} {back}";
                            double trimmedBonus = (korValid ? 0.14 : 0.02) + 0.02 + 0.12;
                            return (trimmedFmt, korValid, trimmedBonus);
                        }
                        continue;
                    }
                    string formatted = string.IsNullOrEmpty(reg)
                        ? $"{front}{kor} {back}"
                        : (isTwoLine ? $"{reg} {front} {kor} {back}" : $"{reg} {front}{kor} {back}");
                    double bonus = (korValid ? 0.14 : 0.02) + (front.Length == 3 ? 0.06 : 0.04) + (string.IsNullOrEmpty(reg) ? 0 : 0.12);
                    return (formatted, korValid, bonus);
                }
            }

            // Stacked 2-char region misread as a single blob char (e.g. "댁36바2394" -> strip blob -> "36바 2394" for stacked OCR)
            Match mBlob = RegexStackedBlobAnd7.Match(probe);
            if (mBlob.Success)
            {
                string front = mBlob.Groups["front"].Value;
                char kor = mBlob.Groups["kor"].Value[0];
                string back = mBlob.Groups["back"].Value;
                if (ValidPlateHangul.Contains(kor))
                    return ($"{front}{kor} {back}", true, 0.09);
            }

            Match mMoto = RegexMotorcycleOrTwoLine.Match(probe);
            if (mMoto.Success)
            {
                string prefix = Regex.Replace(mMoto.Groups["prefix"].Value.Trim(), @"\s+", " ");
                char kor = mMoto.Groups["kor"].Value[0];
                string back = mMoto.Groups["back"].Value;
                string prefixNoSpace = prefix.Replace(" ", "");
                if (prefixNoSpace.Length >= 2)
                {
                    string snappedReg = SnapToKoreanRegion(prefixNoSpace[..2]);
                    if (!string.IsNullOrEmpty(snappedReg))
                    {
                        string rest = prefixNoSpace[2..];
                        prefix = string.IsNullOrEmpty(rest) ? snappedReg : $"{snappedReg} {rest}";
                    }
                }
                if (KoreanRegions.Any(r => prefix.StartsWith(r, StringComparison.Ordinal)) && ValidPlateHangul.Contains(kor))
                    return ($"{prefix} {kor} {back}", true, 0.18);
            }

            Match mDash = RegexLegacyDash.Match(probe);
            if (mDash.Success)
            {
                string reg = mDash.Groups["reg"].Value;
                if (!KoreanRegions.Contains(reg)) reg = SnapToKoreanRegion(reg);
                if (KoreanRegions.Contains(reg))
                {
                    string formatted = $"{reg}{mDash.Groups["front"].Value} {mDash.Groups["mid"].Value}-{mDash.Groups["back"].Value}";
                    return (formatted, true, 0.12);
                }
            }

            if (isTwoLine)
            {
                Match mNoKor = RegexTwoLineNoHangul.Match(probe);
                if (mNoKor.Success)
                {
                    string reg = SnapToKoreanRegion(mNoKor.Groups["reg"].Value);
                    if (!string.IsNullOrEmpty(reg))
                        return ($"{reg} {mNoKor.Groups["front"].Value} {mNoKor.Groups["back"].Value}", false, 0.06);
                }
            }
        }

        int digitCount = compact.Count(char.IsDigit);
        int korCount = compact.Count(c => c >= 0xAC00 && c <= 0xD7A3);
        if (digitCount >= 4 && korCount >= 1)
        {
            if (Regex.IsMatch(compact, @"[가-힣]\s*\d{4}$"))
                return (compact, false, 0.12 + 0.01 * Math.Min(4, korCount));
            return (compact, false, 0.02 * Math.Min(6, digitCount));
        }

        return (compact.Length >= 3 ? compact : s, false, 0.0);
    }

    private static string SnapToKoreanRegion(string rawReg)
    {
        if (string.IsNullOrEmpty(rawReg) || rawReg.Length != 2) return string.Empty;
        if (KoreanRegions.Contains(rawReg)) return rawReg;

        string best = string.Empty;
        int bestScore = int.MinValue;
        int secondBest = int.MinValue;

        foreach (string candidate in KoreanRegions)
        {
            int score = JamoSimilarityScore(rawReg, candidate);
            if (score > bestScore)
            {
                secondBest = bestScore;
                bestScore = score;
                best = candidate;
            }
            else if (score > secondBest)
            {
                secondBest = score;
            }
        }

        // Only snap if similarity is strong (>= 8 out of 12 Jamo components match) and clearly better than runner-up
        return (bestScore >= 8 && bestScore - secondBest >= 2) ? best : string.Empty;
    }

    private static int JamoSimilarityScore(string a, string b)
    {
        int score = 0;
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            if (a[i] == b[i]) { score += 6; continue; }
            if (a[i] < 0xAC00 || a[i] > 0xD7A3 || b[i] < 0xAC00 || b[i] > 0xD7A3) continue;
            int ua = a[i] - 0xAC00;
            int ub = b[i] - 0xAC00;
            if (ua / (21 * 28) == ub / (21 * 28)) score += 2; // matching initial consonant
            if ((ua / 28) % 21 == (ub / 28) % 21) score += 2; // matching medial vowel
            if (ua % 28 == ub % 28) score += 1;               // matching final consonant
        }
        return score;
    }

    private static IEnumerable<string> BuildFormatProbes(string compact)
    {
        yield return compact;

        string trimmedEdges = Regex.Replace(compact, @"^(?:[01]\s+)+", "");
        trimmedEdges = Regex.Replace(trimmedEdges, @"(?:\s+[01])+$", "");
        if (trimmedEdges != compact) yield return trimmedEdges;

        string strippedBoltKor = Regex.Replace(compact, @"^[01]+(?=[가-힣])", "");
        if (strippedBoltKor != compact) yield return strippedBoltKor;

        string noSpace = compact.Replace(" ", "");
        if (noSpace != compact) yield return noSpace;
    }

    private static string NormalizeDigitLookalikes(string input)
    {
        char[] chars = input.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            chars[i] = chars[i] switch
            {
                'O' or 'o' or 'D' or 'Q' => '0',
                'I' or 'l' or 'i' => '1',
                'Z' or 'z' => '2',
                'S' or 's' => '5',
                'B' => '8',
                'g' or 'q' => '9',
                _ => chars[i]
            };
        }
        return new string(chars);
    }

    internal static (PlateColorKind Kind, string Label) ClassifyPlateColor(byte[] bgra, int w, int h, int stride)
    {
        int xStart = Math.Clamp((int)(w * 0.20), 0, w - 1);
        int xEnd = Math.Clamp((int)(w * 0.85), xStart + 1, w);
        int yStart = Math.Clamp((int)(h * 0.20), 0, h - 1);
        int yEnd = Math.Clamp((int)(h * 0.80), yStart + 1, h);

        int count = 0;
        double sumYellow = 0, sumBlue = 0, sumNeonGreen = 0, sumDarkGreen = 0, sumWhite = 0;

        int stepX = Math.Max(1, (xEnd - xStart) / 48);
        int stepY = Math.Max(1, (yEnd - yStart) / 24);

        for (int y = yStart; y < yEnd; y += stepY)
        {
            int row = y * stride;
            for (int x = xStart; x < xEnd; x += stepX)
            {
                int i = row + x * 4;
                byte b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
                RgbToHsv(r, g, b, out double hue, out double sat, out double val);

                if (val < 0.20) continue;
                count++;

                if (sat < 0.22 && val >= 0.45)
                    sumWhite++;
                else if (hue >= 28 && hue <= 64 && sat >= 0.25 && val >= 0.26)
                    sumYellow++;
                else if (hue > 64 && hue <= 105 && sat >= 0.36 && val >= 0.50)
                    sumNeonGreen++;
                else if (hue > 95 && hue <= 165 && sat >= 0.28 && val >= 0.16 && val < 0.72)
                    sumDarkGreen++;
                else if (hue >= 185 && hue <= 245 && sat >= 0.32 && val >= 0.32)
                    sumBlue++;
            }
        }

        if (count < 8) return (PlateColorKind.Unknown, "번호판");

        double rYellow = sumYellow / count;
        double rNeon = sumNeonGreen / count;
        double rDarkGreen = sumDarkGreen / count;
        double rBlue = sumBlue / count;
        double rWhite = sumWhite / count;

        if (rYellow >= 0.24) return (PlateColorKind.YellowCommercial, "영업용 (노란색)");
        if (rNeon >= 0.26) return (PlateColorKind.GreenCorporate, "법인 (연두색)");
        if (rDarkGreen >= 0.25) return (PlateColorKind.GreenLegacy, "구형 (녹색)");
        if (rBlue >= 0.28) return (PlateColorKind.BlueElectric, "친환경·전기차 (파란색)");
        if (rWhite >= 0.25) return (PlateColorKind.WhitePrivate, "자가용 (흰색)");

        return (PlateColorKind.WhitePrivate, "자가용 (일반)");
    }

    private static string RefinePlateTypeLabel(PlateColorKind kind, string colorLabel, string text, bool fromTwoLine)
    {
        if (string.IsNullOrWhiteSpace(text))
            return colorLabel;

        char korChar = '\0';
        Match m = Regex.Match(text, @"([가-힣])\s*\d{4}$");
        if (m.Success) korChar = m.Groups[1].Value[0];

        if (korChar != '\0')
        {
            if (MilitaryHangul.Contains(korChar) && kind == PlateColorKind.WhitePrivate)
                return "군/특수 (흰색)";
            if (RentalHangul.Contains(korChar))
                return kind == PlateColorKind.GreenCorporate ? "법인 렌터카 (연두색)" : "렌터카 (흰색)";
            if (CommercialHangul.Contains(korChar) && kind == PlateColorKind.YellowCommercial)
                return fromTwoLine ? "영업용 2줄 (노란색)" : "영업용 (노란색)";
        }

        // Only label as 이륜차/2줄 if it genuinely came from a 2-line motorcycle/regional split (not NN[한글] NNNN car plates)
        if (fromTwoLine && kind == PlateColorKind.WhitePrivate && RegexMotorcycleOrTwoLine.IsMatch(text.Trim()))
            return "이륜차/2줄";

        return colorLabel;
    }

    private static void RgbToHsv(byte r, byte g, byte b, out double hue, out double sat, out double val)
    {
        double rd = r / 255.0, gd = g / 255.0, bd = b / 255.0;
        double max = Math.Max(rd, Math.Max(gd, bd));
        double min = Math.Min(rd, Math.Min(gd, bd));
        double delta = max - min;
        val = max;
        sat = max > 1e-6 ? delta / max : 0.0;
        if (delta < 1e-6) { hue = 0; return; }
        if (max == rd) hue = 60.0 * (((gd - bd) / delta) % 6.0);
        else if (max == gd) hue = 60.0 * (((bd - rd) / delta) + 2.0);
        else hue = 60.0 * (((rd - gd) / delta) + 4.0);
        if (hue < 0) hue += 360.0;
    }

    private static byte[] CopyBgraPixels(BitmapSource bmp, out int w, out int h, out int stride)
    {
        w = bmp.PixelWidth;
        h = bmp.PixelHeight;
        stride = w * 4;
        byte[] buf = new byte[stride * h];
        bmp.CopyPixels(buf, stride, 0);
        return buf;
    }

    private static byte[] CropRegion(byte[] src, int sw, int sh, int stride, int x, int y, int cw, int ch)
    {
        x = Math.Clamp(x, 0, Math.Max(0, sw - 1));
        y = Math.Clamp(y, 0, Math.Max(0, sh - 1));
        cw = Math.Clamp(cw, 1, sw - x);
        ch = Math.Clamp(ch, 1, sh - y);
        byte[] dst = new byte[cw * ch * 4];
        for (int row = 0; row < ch; row++)
            Buffer.BlockCopy(src, (y + row) * stride + x * 4, dst, row * cw * 4, cw * 4);
        return dst;
    }

    private static byte[] CreateContrastNormalizedBgra(byte[] src, int w, int h, int stride)
    {
        byte[] dst = new byte[w * h * 4];
        CreateContrastNormalizedRegion(src, w, h, stride, 0, 0, w, h, dst);
        return dst;
    }

    private static void CreateContrastNormalizedRegion(
        byte[] src, int sw, int sh, int stride,
        int rx, int ry, int cw, int ch, byte[] dst)
    {
        rx = Math.Clamp(rx, 0, Math.Max(0, sw - 1));
        ry = Math.Clamp(ry, 0, Math.Max(0, sh - 1));
        cw = Math.Clamp(cw, 1, sw - rx);
        ch = Math.Clamp(ch, 1, sh - ry);

        Span<int> hist = stackalloc int[256];
        int total = cw * ch;
        for (int y = 0; y < ch; y++)
        {
            int row = (ry + y) * stride + rx * 4;
            for (int x = 0; x < cw; x++)
            {
                int i = row + x * 4;
                int luma = Math.Clamp((src[i + 2] * 77 + src[i + 1] * 150 + src[i] * 29) >> 8, 0, 255);
                hist[luma]++;
            }
        }

        int lo = 0, hi = 255, acc = 0;
        int loCut = Math.Max(1, (int)(total * 0.02));
        int hiCut = Math.Max(1, (int)(total * 0.98));
        for (int k = 0; k < 256; k++) { acc += hist[k]; if (acc >= loCut) { lo = k; break; } }
        acc = 0;
        for (int k = 0; k < 256; k++) { acc += hist[k]; if (acc >= hiCut) { hi = k; break; } }

        double span = Math.Max(16, hi - lo);
        Span<byte> lut = stackalloc byte[256];
        for (int v = 0; v < 256; v++)
            lut[v] = (byte)Math.Clamp((int)Math.Round((v - lo) * 255.0 / span), 0, 255);

        int dstRowBytes = cw * 4;
        for (int y = 0; y < ch; y++)
        {
            int sRow = (ry + y) * stride + rx * 4;
            int dRow = y * dstRowBytes;
            for (int x = 0; x < cw; x++)
            {
                int si = sRow + x * 4;
                int di = dRow + x * 4;
                dst[di] = lut[src[si]];
                dst[di + 1] = lut[src[si + 1]];
                dst[di + 2] = lut[src[si + 2]];
                dst[di + 3] = 255;
            }
        }
    }

    private static byte[] CreateRedChannelContrastBgra(byte[] src, int w, int h, int stride)
    {
        int[] hist = new int[256];
        int total = w * h;
        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
                hist[src[row + x * 4 + 2]]++;
        }

        int lo = 0, hi = 255, acc = 0;
        int loCut = Math.Max(1, (int)(total * 0.02));
        int hiCut = Math.Max(1, (int)(total * 0.98));
        for (int k = 0; k < 256; k++) { acc += hist[k]; if (acc >= loCut) { lo = k; break; } }
        acc = 0;
        for (int k = 0; k < 256; k++) { acc += hist[k]; if (acc >= hiCut) { hi = k; break; } }

        byte[] dst = new byte[w * h * 4];
        double span = Math.Max(16, hi - lo);
        for (int y = 0; y < h; y++)
        {
            int sRow = y * stride;
            int dRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                byte v = (byte)Math.Clamp((int)Math.Round((src[sRow + x * 4 + 2] - lo) * 255.0 / span), 0, 255);
                int di = dRow + x * 4;
                dst[di] = v;
                dst[di + 1] = v;
                dst[di + 2] = v;
                dst[di + 3] = 255;
            }
        }
        return dst;
    }

    public readonly record struct OsdTimestampRead(
        bool Found,
        double TimeOfDaySeconds,
        DateTime? FullDateTime,
        string MatchedText,
        float Confidence,
        int StripIndex,
        bool Inverted);

    private static readonly (double X0, double X1, double Y0, double Y1)[] OsdStrips =
    {
        (0.00, 0.55, 0.88, 1.00), // Bottom-left (most dashcams)
        (0.45, 1.00, 0.88, 1.00), // Bottom-right (rear cam / CCTV)
        (0.00, 0.55, 0.00, 0.12), // Top-left (CCTV / bodycam)
        (0.45, 1.00, 0.00, 0.12), // Top-right
        (0.15, 0.85, 0.82, 0.96), // Bottom-center inset
        (0.00, 0.55, 0.06, 0.18)  // Top-left inset
    };

    public async Task<double?> ExtractOsdTimestampSecondsAsync(BitmapSource frame, CancellationToken ct = default)
    {
        OsdTimestampRead res = await ExtractOsdTimestampAsync(frame, -1, null, ct).ConfigureAwait(false);
        return res.Found ? res.TimeOfDaySeconds : null;
    }

    public async Task<OsdTimestampRead> ExtractOsdTimestampAsync(
        BitmapSource frame,
        int preferredStripIndex = -1,
        bool? preferredInvert = null,
        CancellationToken ct = default)
    {
        if (frame is null || frame.PixelWidth < 64 || frame.PixelHeight < 48)
            return default;

        BitmapSource bgraBmp = await LicensePlateDetectorService.EnsureFrozenBgra32Async(frame, ct).ConfigureAwait(false);
        byte[] bgra = CopyBgraPixels(bgraBmp, out int w, out int h, out int stride);

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            InferenceSession? session = GetOrCreateSession();
            if (session is null || _vocab.Length == 0) return default;

            if (preferredStripIndex >= 0 && preferredStripIndex < OsdStrips.Length && preferredInvert.HasValue)
            {
                OsdTimestampRead fast = TryReadOsdStrip(session, bgra, w, h, stride, preferredStripIndex, preferredInvert.Value);
                if (fast.Found) return fast;
            }

            foreach (bool inv in new[] { true, false })
            {
                for (int i = 0; i < OsdStrips.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (i == preferredStripIndex && preferredInvert == inv) continue;
                    OsdTimestampRead hit = TryReadOsdStrip(session, bgra, w, h, stride, i, inv);
                    if (hit.Found) return hit;
                }
            }
            return default;
        }, ct).ConfigureAwait(false);
    }

    private OsdTimestampRead TryReadOsdStrip(
        InferenceSession session,
        byte[] bgra,
        int w,
        int h,
        int stride,
        int stripIdx,
        bool invert)
    {
        var (x0r, x1r, y0r, y1r) = OsdStrips[stripIdx];
        int rx = Math.Clamp((int)Math.Round(w * x0r), 0, Math.Max(0, w - 32));
        int rw = Math.Clamp((int)Math.Round(w * x1r) - rx, 32, w - rx);
        int ry = Math.Clamp((int)Math.Round(h * y0r), 0, Math.Max(0, h - 14));
        int rh = Math.Clamp((int)Math.Round(h * y1r) - ry, 14, h - ry);

        byte[] crop = CropRegion(bgra, w, h, stride, rx, ry, rw, rh);
        byte[] norm = CreateContrastNormalizedBgra(crop, rw, rh, rw * 4);
        var (raw, conf) = RunSingleLineOcr(session, norm, rw, rh, rw * 4, invert);
        if (string.IsNullOrWhiteSpace(raw) || conf < 0.45f) return default;

        return ParseOsdTimestamp(raw, conf, stripIdx, invert);
    }

    /// <summary>On-screen dashcam speed. <see cref="Unavailable"/> = the OSD shows "---km/h" (no GPS fix).</summary>
    public readonly record struct OsdSpeedRead(
        bool Found,
        bool Unavailable,
        int SpeedKmh,
        string MatchedText,
        float Confidence,
        int StripIndex,
        bool Inverted);

    // "045km/h", "45 km/h", "45KM/H", "--- km/h", "30 MPH". Digit look-alikes are fixed after matching.
    private static readonly Regex RegexOsdSpeed = new(
        @"(?<v>[0-9OoDQIlSB]{1,3}|[-–—]{2,3})\s*(?<u>[kK]\s*[mM]\s*[/|lI1]?\s*[hH]|[mM][pP][hH])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Korean dashcams usually print one full-width status line (e.g. FINEVu: "model ver date-time 045km/h 14.5V ...")
    // at the very top or bottom; corner strips cover the rest.
    private static readonly (double X0, double X1, double Y0, double Y1)[] OsdSpeedStrips =
    {
        (0.00, 1.00, 0.00, 0.08),
        (0.00, 1.00, 0.92, 1.00),
        (0.00, 0.55, 0.88, 1.00),
        (0.45, 1.00, 0.88, 1.00),
        (0.00, 0.55, 0.00, 0.12),
        (0.45, 1.00, 0.00, 0.12),
        (0.15, 0.85, 0.82, 0.96),
        (0.15, 0.85, 0.02, 0.14)
    };

    /// <summary>
    /// Reads the speed the dashcam burned into the picture. Synchronous (call off the UI thread). With a preferred
    /// strip only that strip is tried, so a scan can lock onto the OSD position after the first hit.
    /// </summary>
    public OsdSpeedRead ReadOsdSpeed(byte[] bgra, int w, int h, int preferredStripIndex = -1, bool? preferredInvert = null) =>
        ReadOsdSpeed(bgra, w, h, preferredStripIndex, preferredInvert, -1, out _);

    internal OsdSpeedRead ReadOsdSpeed(
        byte[] bgra, int w, int h, int preferredStripIndex, bool? preferredInvert, int preferredChunkX, out int hitChunkX)
    {
        hitChunkX = -1;
        if (bgra is null || w < 64 || h < 48) return default;
        InferenceSession? session = GetOrCreateSession();
        if (session is null || _vocab.Length == 0) return default;
        int stride = w * 4;
        if (preferredStripIndex >= 0 && preferredStripIndex < OsdSpeedStrips.Length && preferredInvert.HasValue)
        {
            var box = FindSpeedStripTextLine(bgra, w, h, stride, preferredStripIndex);
            return box.Found
                ? TryReadOsdSpeedStrip(session, bgra, w, h, stride, preferredStripIndex, preferredInvert.Value, box,
                    normalizedCrops: null, recognizedCrops: null, preferredChunkX: preferredChunkX, hitChunkX: out hitChunkX)
                : default;
        }

        var stripBoxes = new (bool Found, int Tx, int Ty, int Tw, int Th)[OsdSpeedStrips.Length];
        for (int i = 0; i < OsdSpeedStrips.Length; i++)
            stripBoxes[i] = FindSpeedStripTextLine(bgra, w, h, stride, i);

        // Overlapping strips and opposite polarities share the same normalized contrast crop and OCR calls.
        var normalizedCrops = new Dictionary<(int X, int Y, int Width, int Height), byte[]>();
        var recognizedCrops = new Dictionary<(int X, int Y, int Width, int Height, bool Invert), (string Text, float Confidence)>();
        try
        {
            foreach (bool inv in new[] { true, false })
            {
                for (int i = 0; i < OsdSpeedStrips.Length; i++)
                {
                    if (!stripBoxes[i].Found) continue;
                    OsdSpeedRead hit = TryReadOsdSpeedStrip(session, bgra, w, h, stride, i, inv, stripBoxes[i],
                        normalizedCrops, recognizedCrops, preferredChunkX: -1, hitChunkX: out hitChunkX);
                    if (hit.Found) return hit;
                }
            }
            return default;
        }
        finally
        {
            foreach (byte[] rented in normalizedCrops.Values)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static (bool Found, int Tx, int Ty, int Tw, int Th) FindSpeedStripTextLine(
        byte[] bgra, int w, int h, int stride, int stripIdx)
    {
        var (x0r, x1r, y0r, y1r) = OsdSpeedStrips[stripIdx];
        int rx = Math.Clamp((int)Math.Round(w * x0r), 0, Math.Max(0, w - 32));
        int rw = Math.Clamp((int)Math.Round(w * x1r) - rx, 32, w - rx);
        int ry = Math.Clamp((int)Math.Round(h * y0r), 0, Math.Max(0, h - 14));
        int rh = Math.Clamp((int)Math.Round(h * y1r) - ry, 14, h - ry);
        return FindTextLine(bgra, stride, rx, ry, rw, rh, out int tx, out int ty, out int tw, out int th)
            ? (true, tx, ty, tw, th)
            : default;
    }

    private OsdSpeedRead TryReadOsdSpeedStrip(InferenceSession session, byte[] bgra, int w, int h, int stride,
        int stripIdx, bool invert, (bool Found, int Tx, int Ty, int Tw, int Th) box,
        Dictionary<(int X, int Y, int Width, int Height), byte[]>? normalizedCrops,
        Dictionary<(int X, int Y, int Width, int Height, bool Invert), (string Text, float Confidence)>? recognizedCrops,
        int preferredChunkX,
        out int hitChunkX)
    {
        hitChunkX = -1;
        var (_, tx, ty, tw, th) = box;
        // A full-width status line is ~50x wider than tall; squeezing it into the recognizer's 640 px input
        // shrinks the glyphs below what it can read. Read overlapping chunks (~14x height) instead.
        int chunk = Math.Max(th * 14, 64);
        int step = Math.Max(1, chunk * 2 / 3);
        int skippedX = -1;
        if (preferredChunkX >= tx && preferredChunkX < tx + tw)
        {
            int cw = Math.Min(chunk, tx + tw - preferredChunkX);
            if (cw >= th * 3 || preferredChunkX == tx)
            {
                skippedX = preferredChunkX;
                OsdSpeedRead fast = EvalChunk(preferredChunkX, cw);
                if (fast.Found)
                {
                    hitChunkX = preferredChunkX;
                    return fast;
                }
            }
        }
        for (int cx = tx; ; cx += step)
        {
            int cw = Math.Min(chunk, tx + tw - cx);
            if (cw < th * 3 && cx > tx) break;
            if (cx != skippedX)
            {
                OsdSpeedRead hit = EvalChunk(cx, cw);
                if (hit.Found)
                {
                    hitChunkX = cx;
                    return hit;
                }
            }
            if (cx + cw >= tx + tw) break;
        }
        return default;

        OsdSpeedRead EvalChunk(int cx, int cw)
        {
            var key = (cx, ty, cw, th, invert);
            if (recognizedCrops is null || !recognizedCrops.TryGetValue(key, out var recognition))
            {
                var cropKey = (cx, ty, cw, th);
                byte[]? rentedNorm = null;
                byte[] norm;
                if (normalizedCrops is not null && normalizedCrops.TryGetValue(cropKey, out var cachedNorm))
                {
                    norm = cachedNorm;
                }
                else
                {
                    rentedNorm = ArrayPool<byte>.Shared.Rent(cw * th * 4);
                    CreateContrastNormalizedRegion(bgra, w, h, stride, cx, ty, cw, th, rentedNorm);
                    if (normalizedCrops is not null)
                    {
                        normalizedCrops.Add(cropKey, rentedNorm);
                        norm = rentedNorm;
                        rentedNorm = null;
                    }
                    else
                    {
                        norm = rentedNorm;
                    }
                }
                try
                {
                    recognition = RunSingleLineOcr(session, norm, cw, th, cw * 4, invert);
                }
                finally
                {
                    if (rentedNorm is not null) ArrayPool<byte>.Shared.Return(rentedNorm);
                }
                recognizedCrops?.Add(key, recognition);
            }
            var (raw, conf) = recognition;
            OsdDebugTrace?.Invoke($"strip {stripIdx} inv={invert} [{cx},{ty},{cw},{th}] conf={conf:0.00} '{raw}'");
            if (!string.IsNullOrWhiteSpace(raw) && conf >= 0.40f)
            {
                OsdSpeedRead hit = ParseOsdSpeed(raw, conf, stripIdx, invert);
                if (hit.Found) return hit;
            }
            return default;
        }
    }

    /// <summary>Test hook: receives the raw text of every OSD speed OCR attempt.</summary>
    internal static Action<string>? OsdDebugTrace;

    /// <summary>
    /// Finds the densest single text line inside a strip from horizontal-gradient energy per row, then trims
    /// empty columns. Returns false when the strip holds no text-like structure.
    /// </summary>
    private static bool FindTextLine(byte[] bgra, int stride, int rx, int ry, int rw, int rh,
        out int tx, out int ty, out int tw, out int th)
    {
        tx = ty = tw = th = 0;
        if (rw < 16 || rh < 8) return false;
        var rowE = new float[rh];
        var colE = new float[rw];
        for (int y = 0; y < rh; y++)
        {
            int o = (ry + y) * stride + rx * 4;
            int prev = bgra[o] + 2 * bgra[o + 1] + bgra[o + 2];
            float sum = 0;
            for (int x = 1; x < rw; x++)
            {
                int i = o + x * 4;
                int g = bgra[i] + 2 * bgra[i + 1] + bgra[i + 2];
                int d = Math.Abs(g - prev);
                prev = g;
                if (d < 160) continue; // ~40 gray levels: glyph edges, not sky/asphalt texture
                sum += d;
            }
            rowE[y] = sum;
        }
        // Best band of rows: smoothed peak, then grow while rows stay above 25% of the peak.
        int peak = 0;
        float best = 0;
        for (int y = 0; y < rh; y++)
        {
            float v = rowE[y] + (y > 0 ? rowE[y - 1] : 0) + (y + 1 < rh ? rowE[y + 1] : 0);
            if (v > best) { best = v; peak = y; }
        }
        if (best <= 0) return false;
        float thr = rowE[peak] * 0.25f;
        int y0 = peak, y1 = peak;
        while (y0 > 0 && rowE[y0 - 1] >= thr) y0--;
        while (y1 + 1 < rh && rowE[y1 + 1] >= thr) y1++;
        int lineH = y1 - y0 + 1;
        if (lineH < 6) return false;
        int pad = Math.Max(2, lineH / 4);
        y0 = Math.Max(0, y0 - pad);
        y1 = Math.Min(rh - 1, y1 + pad);

        for (int y = y0; y <= y1; y++)
        {
            int o = (ry + y) * stride + rx * 4;
            int prev = bgra[o] + 2 * bgra[o + 1] + bgra[o + 2];
            for (int x = 1; x < rw; x++)
            {
                int i = o + x * 4;
                int g = bgra[i] + 2 * bgra[i + 1] + bgra[i + 2];
                if (Math.Abs(g - prev) >= 160) colE[x] += 1;
                prev = g;
            }
        }
        int x0 = 0, x1 = rw - 1;
        while (x0 < rw && colE[x0] == 0) x0++;
        while (x1 > x0 && colE[x1] == 0) x1--;
        if (x1 - x0 < lineH * 2) return false;
        int xpad = lineH;
        x0 = Math.Max(0, x0 - xpad);
        x1 = Math.Min(rw - 1, x1 + xpad);

        tx = rx + x0; ty = ry + y0; tw = x1 - x0 + 1; th = y1 - y0 + 1;
        return true;
    }

    /// <summary>
    /// Reads the number on a round speed-limit sign found by the road model. Tries a few inner crops (the red
    /// ring and the sign's rim confuse the recognizer) and both polarities; returns null unless a plausible
    /// limit (10..120, multiple of 10) is read.
    /// </summary>
    public int? ReadSpeedLimitSign(byte[] bgra, int w, int h, System.Windows.Int32Rect box)
    {
        if (bgra is null || box.Width < 10 || box.Height < 10) return null;
        InferenceSession? session = GetOrCreateSession();
        if (session is null || _vocab.Length == 0) return null;
        int stride = w * 4;
        var votes = new Dictionary<int, float>();
        foreach (var (mx, my) in SpeedSignInsets)
        {
            int rx = Math.Clamp(box.X + (int)Math.Round(box.Width * mx), 0, w - 2);
            int ry = Math.Clamp(box.Y + (int)Math.Round(box.Height * my), 0, h - 2);
            int rw = Math.Clamp((int)Math.Round(box.Width * (1 - 2 * mx)), 6, w - rx);
            int rh = Math.Clamp((int)Math.Round(box.Height * (1 - 2 * my)), 6, h - ry);
            byte[] crop = CropRegion(bgra, w, h, stride, rx, ry, rw, rh);
            byte[] norm = CreateContrastNormalizedBgra(crop, rw, rh, rw * 4);
            foreach (bool inv in new[] { false, true })
            {
                var (raw, conf) = RunSingleLineOcr(session, norm, rw, rh, rw * 4, inv);
                SignDebugTrace?.Invoke($"inset({mx:0.00},{my:0.00}) inv={inv} conf={conf:0.00} '{raw}'");
                if (conf < 0.5f || ParseSpeedLimit(raw) is not int v) continue;
                votes[v] = votes.GetValueOrDefault(v) + conf;
            }
        }
        if (votes.Count == 0) return null;
        var best = votes.MaxBy(kv => kv.Value);
        return best.Value >= 0.9f ? best.Key : null; // at least two agreeing reads, or one very sure one
    }

    /// <summary>Test hook: raw text of every speed-limit sign OCR attempt.</summary>
    internal static Action<string>? SignDebugTrace;

    private static readonly (double X, double Y)[] SpeedSignInsets = { (0.16, 0.26), (0.10, 0.20), (0.22, 0.30) };

    internal static int? ParseSpeedLimit(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string digits = new string(NormalizeDigitLookalikes(raw.Trim()).Where(char.IsAsciiDigit).ToArray());
        if (digits.Length is < 2 or > 3) return null;
        int v = int.Parse(digits, CultureInfo.InvariantCulture);
        return v is >= 10 and <= 120 && v % 10 == 0 ? v : null;
    }

    internal static OsdSpeedRead ParseOsdSpeed(string raw, float conf, int stripIdx, bool invert)
    {
        Match m = RegexOsdSpeed.Match(raw);
        if (!m.Success) return default;
        string v = m.Groups["v"].Value;
        if (!char.IsAsciiLetterOrDigit(v[0])) return new OsdSpeedRead(true, true, 0, m.Value, conf, stripIdx, invert);
        if (!int.TryParse(NormalizeDigitLookalikes(v), NumberStyles.None, CultureInfo.InvariantCulture, out int speed)) return default;
        bool mph = m.Groups["u"].Value.StartsWith("m", StringComparison.OrdinalIgnoreCase);
        if (mph) speed = (int)Math.Round(speed * 1.609344);
        if (speed > 250) return default;
        return new OsdSpeedRead(true, false, speed, m.Value, conf, stripIdx, invert);
    }

    private static OsdTimestampRead ParseOsdTimestamp(string raw, float conf, int stripIdx, bool invert)
    {
        string norm = NormalizeDigitLookalikes(raw.Replace(';', ':'));
        Match mFull = RegexOsdDateTime.Match(norm);
        if (mFull.Success &&
            int.TryParse(mFull.Groups["y"].Value, out int y) &&
            int.TryParse(mFull.Groups["mo"].Value, out int mo) &&
            int.TryParse(mFull.Groups["d"].Value, out int d) &&
            int.TryParse(mFull.Groups["h"].Value, out int hh) &&
            int.TryParse(mFull.Groups["m"].Value, out int mm) &&
            int.TryParse(mFull.Groups["s"].Value, out int ss))
        {
            try
            {
                var dt = new DateTime(y, mo, d, hh, mm, ss);
                return new OsdTimestampRead(true, hh * 3600.0 + mm * 60.0 + ss, dt, mFull.Value, conf, stripIdx, invert);
            }
            catch { /* invalid calendar date; fall through to time-only */ }
        }

        Match mTime = RegexOsdTimeOnly.Match(norm);
        if (mTime.Success &&
            int.TryParse(mTime.Groups["h"].Value, out int th) &&
            int.TryParse(mTime.Groups["m"].Value, out int tm) &&
            int.TryParse(mTime.Groups["s"].Value, out int ts))
        {
            return new OsdTimestampRead(true, th * 3600.0 + tm * 60.0 + ts, null, mTime.Value, conf, stripIdx, invert);
        }

        return default;
    }

    private static byte[] RotateBgra(byte[] src, int w, int h, int stride, double angleDeg)
    {
        double rad = angleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double cx = (w - 1) * 0.5;
        double cy = (h - 1) * 0.5;
        byte[] dst = new byte[w * h * 4];

        for (int y = 0; y < h; y++)
        {
            double dy = y - cy;
            int dRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                double dx = x - cx;
                double sx = cos * dx + sin * dy + cx;
                double sy = -sin * dx + cos * dy + cy;

                int x0 = Math.Clamp((int)Math.Floor(sx), 0, w - 1);
                int y0 = Math.Clamp((int)Math.Floor(sy), 0, h - 1);
                int x1 = Math.Clamp(x0 + 1, 0, w - 1);
                int y1 = Math.Clamp(y0 + 1, 0, h - 1);
                float wx = (float)Math.Clamp(sx - x0, 0.0, 1.0);
                float wy = (float)Math.Clamp(sy - y0, 0.0, 1.0);

                int i00 = y0 * stride + x0 * 4;
                int i10 = y0 * stride + x1 * 4;
                int i01 = y1 * stride + x0 * 4;
                int i11 = y1 * stride + x1 * 4;
                int di = dRow + x * 4;

                dst[di] = (byte)Math.Clamp((int)Math.Round(Bilinear(src[i00], src[i10], src[i01], src[i11], wx, wy)), 0, 255);
                dst[di + 1] = (byte)Math.Clamp((int)Math.Round(Bilinear(src[i00 + 1], src[i10 + 1], src[i01 + 1], src[i11 + 1], wx, wy)), 0, 255);
                dst[di + 2] = (byte)Math.Clamp((int)Math.Round(Bilinear(src[i00 + 2], src[i10 + 2], src[i01 + 2], src[i11 + 2], wx, wy)), 0, 255);
                dst[di + 3] = 255;
            }
        }
        return dst;
    }

    private static float Bilinear(byte v00, byte v10, byte v01, byte v11, float wx, float wy)
    {
        float top = v00 + (v10 - v00) * wx;
        float bot = v01 + (v11 - v01) * wx;
        return top + (bot - top) * wy;
    }

    private InferenceSession? GetOrCreateSession()
    {
        if (_disposed) return null;
        if (_session is not null) return _session;

        lock (_sessionLock)
        {
            if (_disposed) return null;
            if (_session is not null) return _session;
            if (_initAttempted) return null;
            _initAttempted = true;

            string modelPath = AppPaths.PlateOcrModelPath;
            string dictPath = AppPaths.PlateOcrDictPath;
            if (!File.Exists(modelPath) || !File.Exists(dictPath))
            {
                AppLog.Warn($"Korean plate OCR model/dict missing: {modelPath}");
                return null;
            }

            try
            {
                string[] lines = File.ReadAllLines(dictPath, Encoding.UTF8);
                var list = new List<string>(lines.Length + 2) { string.Empty };
                list.AddRange(lines);
                list.Add(" ");
                _vocab = list.ToArray();

                // OCR uses dynamic variable sequence widths across multi-pass crops, so stay on CPU
                var session = AiAcceleratorService.Instance.CreateSession(
                    modelPath, allowHardwareAcceleration: false, out _, out _);
                foreach (string key in session.InputMetadata.Keys)
                {
                    _inputName = key;
                    break;
                }
                _session = session;
                AppLog.Info($"Loaded Korean plate OCR ONNX model ({_vocab.Length} tokens): {modelPath}");
                return _session;
            }
            catch (Exception ex)
            {
                AppLog.Warn("Could not initialize Korean plate OCR session: " + ex.Message);
                return null;
            }
        }
    }

    public void ResetSession()
    {
        lock (_runLock)
        {
            lock (_sessionLock)
            {
                _session?.Dispose();
                _session = null;
                _initAttempted = false;
            }
        }
    }

    public void Dispose()
    {
        lock (_runLock)
        {
            lock (_sessionLock)
            {
                if (_disposed) return;
                _disposed = true;
                _session?.Dispose();
                _session = null;
            }
        }
    }

    private readonly record struct OcrCandidate(
        string FormattedText,
        string RawText,
        float Confidence,
        bool IsValid,
        bool FromTwoLineSplit,
        double Score);
}
