using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.Engines;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Views;

namespace FreedomToVideo.Services;

public sealed record AudioSyncEstimate(
    bool Success,
    long OffsetMs,
    double Correlation,
    string Summary);

/// <summary>
/// Helpers for multi-channel (2ch/4ch) dashcam files: automatic sibling discovery,
/// cross-correlation audio synchronization, grid still composition, and grid MP4 export.
/// </summary>
public static class MultiChannelHelper
{
    private static readonly Regex SuffixChannelRegex = new(
        @"(?<sep>[_\-\s])(?<tag>FRONT|REAR|BACK|LEFT|RIGHT|CABIN|IN|OUT|CAM[1-4]|CH[1-4]|F|R|B|L|[1-4])$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PrefixChannelRegex = new(
        @"^(?<tag>FRONT|REAR|BACK|LEFT|RIGHT|CAM[1-4]|CH[1-4])[_\-\s]+(?<rest>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IReadOnlyList<string> DiscoverSiblingChannelFiles(string primaryPath, int maxChannels = 4)
    {
        if (string.IsNullOrWhiteSpace(primaryPath) || !File.Exists(primaryPath))
            return Array.Empty<string>();

        string fullPrimary = Path.GetFullPath(primaryPath);
        string? dir = Path.GetDirectoryName(fullPrimary);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return new[] { fullPrimary };

        var supported = new HashSet<string>(ProprietaryFormatProcessor.SupportedExtensions, StringComparer.OrdinalIgnoreCase);
        (string stem, int order) primaryKey = ExtractStemAndOrder(Path.GetFileNameWithoutExtension(fullPrimary));
        if (string.IsNullOrWhiteSpace(primaryKey.stem))
            return new[] { fullPrimary };

        var matches = new List<(string Path, int Order)> { (fullPrimary, primaryKey.order) };
        foreach (string candidate in Directory.EnumerateFiles(dir))
        {
            if (string.Equals(Path.GetFullPath(candidate), fullPrimary, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!supported.Contains(Path.GetExtension(candidate)))
                continue;

            (string stem, int order) key = ExtractStemAndOrder(Path.GetFileNameWithoutExtension(candidate));
            if (string.Equals(key.stem, primaryKey.stem, StringComparison.OrdinalIgnoreCase) && key.order != primaryKey.order)
            {
                matches.Add((Path.GetFullPath(candidate), key.order));
            }
        }

        if (matches.Count <= 1)
            return new[] { fullPrimary };

        return matches
            .OrderBy(m => m.Order)
            .ThenBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
            .Select(m => m.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(maxChannels, 2, 4))
            .ToList();
    }

    public static string InferChannelLabel(string path, int fallbackIndex)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        Match m = SuffixChannelRegex.Match(name);
        string tag = m.Success ? m.Groups["tag"].Value.ToUpperInvariant() : string.Empty;
        if (string.IsNullOrEmpty(tag))
        {
            Match p = PrefixChannelRegex.Match(name);
            if (p.Success) tag = p.Groups["tag"].Value.ToUpperInvariant();
        }

        return tag switch
        {
            "F" or "FRONT" or "CH1" or "CAM1" or "1" => LanguageManager.Pick("전방 (CH1)", "Front (CH1)"),
            "R" or "REAR" or "B" or "BACK" or "CH2" or "CAM2" or "2" => LanguageManager.Pick("후방 (CH2)", "Rear (CH2)"),
            "L" or "LEFT" or "IN" or "CABIN" or "CH3" or "CAM3" or "3" => LanguageManager.Pick("좌/실내 (CH3)", "Left/interior (CH3)"),
            "RIGHT" or "OUT" or "CH4" or "CAM4" or "4" => LanguageManager.Pick("우/외부 (CH4)", "Right/exterior (CH4)"),
            _ => $"{name}"
        };
    }

    private static (string Stem, int Order) ExtractStemAndOrder(string fileNameNoExt)
    {
        Match m = SuffixChannelRegex.Match(fileNameNoExt);
        if (m.Success)
        {
            string stem = fileNameNoExt[..m.Index];
            return (stem, TagSortOrder(m.Groups["tag"].Value));
        }

        Match pm = PrefixChannelRegex.Match(fileNameNoExt);
        if (pm.Success)
        {
            return (pm.Groups["rest"].Value, TagSortOrder(pm.Groups["tag"].Value));
        }

        return (string.Empty, 99);
    }

    private static int TagSortOrder(string rawTag) => rawTag.ToUpperInvariant() switch
    {
        "F" or "FRONT" or "CH1" or "CAM1" or "1" => 0,
        "R" or "REAR" or "B" or "BACK" or "CH2" or "CAM2" or "2" => 1,
        "L" or "LEFT" or "IN" or "CABIN" or "CH3" or "CAM3" or "3" => 2,
        "RIGHT" or "OUT" or "CH4" or "CAM4" or "4" => 3,
        _ => 10
    };

    /// <summary>
    /// Estimates playback time offset (ms) of secondaryPath relative to primaryPath by correlating
    /// 20ms mono audio energy envelopes within +/- 5000ms.
    /// Positive OffsetMs means the same real-world event appears later in secondaryPath.
    /// </summary>
    public static async Task<AudioSyncEstimate> EstimateAudioSyncOffsetMsAsync(
        string primaryPath,
        string secondaryPath,
        long aroundMs = 0,
        CancellationToken ct = default)
    {
        const int sampleRate = 16000;
        const int hopSamples = 320; // 20 ms per bin
        const int maxLagBins = 250; // +/- 5000 ms

        long windowStart = Math.Max(0, aroundMs - 6000);
        long windowEnd = windowStart + 12000;

        float[] priPcm = await VideoFrameSequenceExtractor
            .ExtractMonoAudioPcmAsync(primaryPath, windowStart, windowEnd, sampleRate, ct).ConfigureAwait(false);
        float[] secPcm = await VideoFrameSequenceExtractor
            .ExtractMonoAudioPcmAsync(secondaryPath, windowStart, windowEnd, sampleRate, ct).ConfigureAwait(false);

        if (priPcm.Length < sampleRate || secPcm.Length < sampleRate)
            return new AudioSyncEstimate(false, 0, 0, LanguageManager.Pick("비교 가능한 오디오 스트림 길이가 부족합니다.", "The audio is too short to compare."));

        double[] envA = BuildRmsEnvelope(priPcm, hopSamples);
        double[] envB = BuildRmsEnvelope(secPcm, hopSamples);
        if (envA.Length < 40 || envB.Length < 40)
            return new AudioSyncEstimate(false, 0, 0, LanguageManager.Pick("오디오 포락선이 부족해 자동 동기화를 건너뜁니다.", "Not enough audio to sync automatically; skipped."));

        double stdA = ComputeStd(envA, out double meanA);
        double stdB = ComputeStd(envB, out double meanB);
        if (stdA < 1e-4 || stdB < 1e-4)
            return new AudioSyncEstimate(false, 0, 0, LanguageManager.Pick("무음 구간이어서 오디오 동기화를 적용하지 않았습니다.", "The audio is silent, so it wasn't used to sync."));

        int bestLag = 0;
        double bestCorr = -1.0;
        int limit = Math.Min(maxLagBins, Math.Min(envA.Length, envB.Length) / 2);

        for (int lag = -limit; lag <= limit; lag++)
        {
            double dot = 0, na = 0, nb = 0;
            int overlap = 0;
            for (int i = 0; i < envA.Length; i++)
            {
                int j = i + lag;
                if (j < 0 || j >= envB.Length) continue;
                double a = envA[i] - meanA;
                double b = envB[j] - meanB;
                dot += a * b;
                na += a * a;
                nb += b * b;
                overlap++;
            }
            if (overlap < 25 || na < 1e-9 || nb < 1e-9) continue;
            double corr = dot / Math.Sqrt(na * nb);
            if (corr > bestCorr)
            {
                bestCorr = corr;
                bestLag = lag;
            }
        }

        if (bestCorr < 0.25)
            return new AudioSyncEstimate(false, 0, bestCorr, LanguageManager.Pick($"오디오 상관도가 낮아({bestCorr:0.00}) 수동 오프셋(0ms)을 유지합니다.", $"The audio match is weak ({bestCorr:0.00}), so the manual offset (0 ms) is kept."));

        long offsetMs = bestLag * 20L;
        string sign = offsetMs >= 0 ? "+" : "";
        return new AudioSyncEstimate(true, offsetMs, bestCorr, LanguageManager.Pick($"오디오 피크 동기화: {sign}{offsetMs}ms (상관도 {bestCorr:0.00})", $"Synced by audio: {sign}{offsetMs} ms (match {bestCorr:0.00})"));
    }

    private static double[] BuildRmsEnvelope(float[] pcm, int hop)
    {
        int bins = pcm.Length / hop;
        double[] env = new double[bins];
        for (int b = 0; b < bins; b++)
        {
            int start = b * hop;
            double sumSq = 0;
            for (int i = 0; i < hop; i++)
            {
                double v = pcm[start + i];
                sumSq += v * v;
            }
            env[b] = Math.Sqrt(sumSq / hop);
        }
        return env;
    }

    private static double ComputeStd(double[] values, out double mean)
    {
        mean = values.Average();
        double varSum = 0;
        foreach (double v in values)
        {
            double d = v - mean;
            varSum += d * d;
        }
        return Math.Sqrt(varSum / Math.Max(1, values.Length));
    }

    /// <summary>
    /// Fallback synchronization for muted dashcam channels: samples decoded frames near <paramref name="aroundMs"/>
    /// from both files, reads burned-in OSD HH:MM:SS timestamps offline via KoreanPlateOcrService, and returns
    /// the frame-pair difference in milliseconds (rounded to seconds; clamped to +/- 30s).
    /// </summary>
    public static async Task<AudioSyncEstimate> EstimateOsdSyncOffsetMsAsync(
        string primaryPath,
        string secondaryPath,
        long aroundMs = 0,
        CancellationToken ct = default)
    {
        if (!File.Exists(primaryPath) || !File.Exists(secondaryPath))
            return new AudioSyncEstimate(false, 0, 0, LanguageManager.Pick("OSD 비교 대상 파일이 존재하지 않습니다.", "The file to compare on-screen times with doesn't exist."));

        long t0 = Math.Max(0, aroundMs);
        long t1 = t0 + 1800;

        var priFrames = await VideoFrameSequenceExtractor
            .ExtractRangeFramesAsync(primaryPath, t0, t1, requestedFps: 1.5, maxFrames: 3, maxWidth: 1280, ct)
            .ConfigureAwait(false);
        var secFrames = await VideoFrameSequenceExtractor
            .ExtractRangeFramesAsync(secondaryPath, t0, t1, requestedFps: 1.5, maxFrames: 3, maxWidth: 1280, ct)
            .ConfigureAwait(false);

        if (priFrames.Count == 0 || secFrames.Count == 0)
            return new AudioSyncEstimate(false, 0, 0, LanguageManager.Pick("OSD 타임스탬프 비교용 프레임을 디코딩하지 못했습니다.", "Couldn't decode frames to compare on-screen times."));

        var ocr = AI.KoreanPlateOcrService.Instance;
        AI.KoreanPlateOcrService.OsdTimestampRead priBest = default;
        double priBestFrameTs = 0;
        foreach (var pf in priFrames)
        {
            var r = await ocr.ExtractOsdTimestampAsync(pf.Bitmap, ct: ct).ConfigureAwait(false);
            if (r.Found && r.Confidence > priBest.Confidence)
            {
                priBest = r;
                priBestFrameTs = pf.TimestampSec;
                if (r.Confidence >= 0.72f) break;
            }
        }

        if (!priBest.Found)
            return new AudioSyncEstimate(false, 0, 0, LanguageManager.Pick("주 채널에서 OSD 시각(HH:MM:SS)을 판독하지 못했습니다.", "Couldn't read an on-screen time (HH:MM:SS) in the main channel."));

        AI.KoreanPlateOcrService.OsdTimestampRead secBest = default;
        double secBestFrameTs = 0;
        foreach (var sf in secFrames)
        {
            var r = await ocr.ExtractOsdTimestampAsync(
                sf.Bitmap,
                preferredStripIndex: priBest.StripIndex,
                preferredInvert: priBest.Inverted,
                ct: ct).ConfigureAwait(false);
            if (r.Found && r.Confidence > secBest.Confidence)
            {
                secBest = r;
                secBestFrameTs = sf.TimestampSec;
                if (r.Confidence >= 0.72f) break;
            }
        }

        if (!secBest.Found)
            return new AudioSyncEstimate(false, 0, priBest.Confidence, LanguageManager.Pick($"보조 채널 OSD 시각 미검출 (주: {priBest.MatchedText})", $"No on-screen time found in the other channel (main: {priBest.MatchedText})"));

        // Subtract each sample frame's local timeline timestamp so early-exit on different frame indices doesn't bias offset.
        double diffSec = (priBest.TimeOfDaySeconds - priBestFrameTs) - (secBest.TimeOfDaySeconds - secBestFrameTs);
        // Handle midnight wrap (23:59:58 vs 00:00:01)
        if (diffSec > 43200) diffSec -= 86400;
        else if (diffSec < -43200) diffSec += 86400;

        if (Math.Abs(diffSec) > 30.0)
            return new AudioSyncEstimate(false, 0, Math.Min(priBest.Confidence, secBest.Confidence),
                LanguageManager.Pick($"OSD 시각 차가 과도({diffSec:+0.#;-0.#;0}s)하여 수동 확인이 필요합니다.", $"The on-screen times differ too much ({diffSec:+0.#;-0.#;0}s); please check manually."));

        long offsetMs = (long)Math.Round(diffSec * 1000.0);
        double conf = Math.Min(priBest.Confidence, secBest.Confidence);
        string sign = offsetMs >= 0 ? "+" : "";
        return new AudioSyncEstimate(true, offsetMs, conf,
            LanguageManager.Pick($"OSD 시각 동기화: {sign}{offsetMs}ms ({priBest.MatchedText} vs {secBest.MatchedText})", $"Synced by on-screen time: {sign}{offsetMs} ms ({priBest.MatchedText} vs {secBest.MatchedText})"));
    }

    /// <summary>Composes 2 (1x2) or 3~4 (2x2) channel bitmaps into one frozen grid image.</summary>
    public static BitmapSource ComposeChannelGridBitmap(
        IReadOnlyList<(string Label, BitmapSource Frame)> tiles,
        string? infoBarText = null)
    {
        if (tiles.Count == 0)
            throw new ArgumentException("At least one channel frame is required.", nameof(tiles));

        BitmapSource result;
        if (tiles.Count == 1)
        {
            result = tiles[0].Frame;
        }
        else
        {
            int cols = 2;
            int rows = tiles.Count <= 2 ? 1 : 2;
            int maxSrcW = tiles.Max(t => t.Frame.PixelWidth);
            int maxSrcH = tiles.Max(t => t.Frame.PixelHeight);
            int cellW = Math.Clamp((maxSrcW / 2) * 2, 320, 960);
            int cellH = Math.Clamp((maxSrcH / 2) * 2, 180, 540);
            int totalW = cols * cellW;
            int totalH = rows * cellH;

            var dv = new DrawingVisual();
            using (DrawingContext dc = dv.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, totalW, totalH));
                var typeface = new Typeface(new FontFamily("Malgun Gothic, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
                var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(45, 58, 76)), 2.0);
                var pillBg = new SolidColorBrush(Color.FromArgb(200, 15, 23, 36));

                for (int i = 0; i < tiles.Count && i < 4; i++)
                {
                    int col = i % cols;
                    int row = i / cols;
                    double ox = col * cellW;
                    double oy = row * cellH;
                    BitmapSource bmp = tiles[i].Frame;

                    double scale = Math.Min((double)cellW / bmp.PixelWidth, (double)cellH / bmp.PixelHeight);
                    double dw = bmp.PixelWidth * scale;
                    double dh = bmp.PixelHeight * scale;
                    double dx = ox + (cellW - dw) * 0.5;
                    double dy = oy + (cellH - dh) * 0.5;

                    dc.DrawImage(bmp, new Rect(dx, dy, dw, dh));
                    dc.DrawRectangle(null, borderPen, new Rect(ox + 1, oy + 1, cellW - 2, cellH - 2));

                    var formatted = new FormattedText(
                        tiles[i].Label,
                        CultureInfo.CurrentUICulture,
                        FlowDirection.LeftToRight,
                        typeface,
                        Math.Max(13, cellH / 28.0),
                        Brushes.White,
                        1.0);
                    dc.DrawRoundedRectangle(pillBg, null, new Rect(ox + 10, oy + 10, formatted.Width + 16, formatted.Height + 8), 5, 5);
                    dc.DrawText(formatted, new Point(ox + 18, oy + 14));
                }
            }

            var rtb = new RenderTargetBitmap(totalW, totalH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            result = rtb;
        }

        return string.IsNullOrWhiteSpace(infoBarText)
            ? result
            : MediaEngineBase.StampInfoBarOnBitmap(result, infoBarText);
    }

    public static async Task<FfmpegRunner.Result> ExportMultiChannelGridVideoAsync(
        IReadOnlyList<RedactedChannelSource> channels,
        long startMs,
        long endMs,
        IReadOnlyList<RedactionRegion>? gridRedactions,
        string outputPath,
        CancellationToken ct = default,
        int previewGridWidth = 0,
        int previewGridHeight = 0,
        bool stripAudio = false)
    {
        if (channels.Count == 0)
            throw new ArgumentException("At least one channel is required.", nameof(channels));

        foreach (RedactedChannelSource ch in channels)
            AppPaths.EnsureNotOverwritingSource(outputPath, ch.SourcePath);

        if (channels.Count == 1)
        {
            long ch0Start = Math.Max(0, startMs + channels[0].OffsetMs);
            return await PrivacyRedactionService.ExportRedactedVideoAsync(
                channels[0].SourcePath,
                ch0Start,
                Math.Max(ch0Start + 500, endMs + channels[0].OffsetMs),
                gridRedactions ?? Array.Empty<RedactionRegion>(),
                outputPath,
                ct,
                stripAudio, channels[0].StreamOrdinal ?? 0, channels[0].Color).ConfigureAwait(false);
        }

        string? ffmpeg = AppPaths.FindFfmpeg();
        if (ffmpeg is null)
            throw new FileNotFoundException("FFmpeg executable not found.");

        int count = Math.Min(4, channels.Count);
        long safeStart = Math.Max(0, startMs);
        double durationSec = Math.Max(0.5, (Math.Max(safeStart + 500, endMs) - safeStart) / 1000.0);

        if (gridRedactions is { Count: > 0 } && gridRedactions.Any(r => r.TrackMotion))
        {
            return await ExportTrackedMultiChannelGridVideoAsync(
                ffmpeg, channels, count, safeStart, durationSec, gridRedactions, outputPath,
                previewGridWidth, previewGridHeight, stripAudio, ct).ConfigureAwait(false);
        }

        int cellW = Environment.Is64BitProcess ? 960 : 640;
        int cellH = Environment.Is64BitProcess ? 540 : 360;

        List<string> args = BuildGridDecodeInputArgs(channels, count, safeStart, durationSec);
        StringBuilder fc = BuildGridBaseFilter(channels, count, cellW, cellH, durationSec);

        string curLabel = "[gridraw]";
        if (gridRedactions is { Count: > 0 })
        {
            int actualGridW = 2 * cellW;
            int actualGridH = (count <= 2 ? 1 : 2) * cellH;
            double scaleX = previewGridWidth > 0 ? (double)actualGridW / previewGridWidth : 1.0;
            double scaleY = previewGridHeight > 0 ? (double)actualGridH / previewGridHeight : 1.0;

            for (int i = 0; i < gridRedactions.Count; i++)
            {
                Int32Rect b = gridRedactions[i].PixelBox;
                int padX = Math.Max(4, (int)Math.Ceiling(b.Width * 0.08));
                int padY = Math.Max(4, (int)Math.Ceiling(b.Height * 0.08));
                int bx = Math.Clamp((int)Math.Round((b.X - padX) * scaleX), 0, Math.Max(0, actualGridW - 8));
                int by = Math.Clamp((int)Math.Round((b.Y - padY) * scaleY), 0, Math.Max(0, actualGridH - 8));
                int bw = Math.Clamp((int)Math.Round((b.Width + padX * 2) * scaleX), 8, actualGridW - bx);
                int bh = Math.Clamp((int)Math.Round((b.Height + padY * 2) * scaleY), 8, actualGridH - by);
                string nextLbl = i == gridRedactions.Count - 1 ? "[gridredacted]" : $"[gtmp{i}]";

                if (gridRedactions[i].Style == RedactionStyle.SolidMask)
                {
                    fc.Append($"{curLabel}drawbox=x={bx}:y={by}:w={bw}:h={bh}:color=0x181D24@1:t=fill{nextLbl};");
                    curLabel = nextLbl;
                    continue;
                }

                string baseLbl = $"[gbase{i}]";
                string cropLbl = $"[gcrop{i}]";
                string blurLbl = $"[gblur{i}]";
                fc.Append($"{curLabel}split=2{baseLbl}{cropLbl};");
                if (gridRedactions[i].Style is RedactionStyle.IrreversibleMosaic or RedactionStyle.Mosaic)
                {
                    fc.Append(cropLbl).Append(PrivacyRedactionService.BuildMosaicFilter(bx, by, bw, bh)).Append(blurLbl).Append(';');
                }
                else
                {
                    fc.Append(cropLbl).Append(PrivacyRedactionService.BuildBlurFilter(bx, by, bw, bh, gridRedactions[i].BlurStrength))
                        .Append(blurLbl).Append(';');
                }
                fc.Append($"{baseLbl}{blurLbl}overlay={bx}:{by}:shortest=1{nextLbl};");
                curLabel = nextLbl;
            }
        }

        fc.Append($"{curLabel}scale=trunc(iw/2)*2:trunc(ih/2)*2[vout]");
        args.AddRange(stripAudio
            ? new[] { "-filter_complex", fc.ToString(), "-map", "[vout]" }
            : new[] { "-filter_complex", fc.ToString(), "-map", "[vout]", "-map", "0:a?" });
        PrivacyRedactionService.AppendH264OutputArgs(args, outputPath, stripAudio);

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var runner = new FfmpegRunner();
        return await runner.RunAsync(ffmpeg, args, TimeSpan.FromMinutes(6), cancellationToken: ct).ConfigureAwait(false);
    }

    private static List<string> BuildGridDecodeInputArgs(
        IReadOnlyList<RedactedChannelSource> channels,
        int count,
        long safeStartMs,
        double durationSec)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };
        for (int i = 0; i < count; i++)
        {
            long chStart = Math.Max(0, safeStartMs + channels[i].OffsetMs);
            if (!Environment.Is64BitProcess)
            {
                args.Add("-threads");
                args.Add("2");
            }
            args.Add("-protocol_whitelist");
            args.Add("file,pipe");
            args.Add("-ss");
            args.Add((chStart / 1000.0).ToString("0.###", CultureInfo.InvariantCulture));
            args.Add("-t");
            args.Add(durationSec.ToString("0.###", CultureInfo.InvariantCulture));
            args.Add("-i");
            args.Add(AppPaths.ToSafeLocalFileInput(channels[i].SourcePath));
        }
        return args;
    }

    private static StringBuilder BuildGridBaseFilter(
        IReadOnlyList<RedactedChannelSource> channels,
        int count,
        int cellW,
        int cellH,
        double durationSec)
    {
        var fc = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            int streamIdx = channels[i].StreamOrdinal ?? 0;
            string color = channels[i].Color?.ToFfmpegFilter() ?? string.Empty;
            fc.Append($"[{i}:v:{streamIdx}]");
            if (color.Length > 0) fc.Append(color).Append(',');
            fc.Append($"scale={cellW}:{cellH}:force_original_aspect_ratio=decrease,")
              .Append($"pad={cellW}:{cellH}:(ow-iw)/2:(oh-ih)/2:black,setsar=1[v{i}];");
        }

        if (count == 2)
        {
            fc.Append("[v0][v1]hstack=inputs=2:shortest=1[gridraw];");
        }
        else if (count == 3)
        {
            fc.Append($"color=c=black:s={cellW}x{cellH}:d={durationSec.ToString("0.###", CultureInfo.InvariantCulture)}[vpad];");
            fc.Append("[v0][v1][v2][vpad]xstack=inputs=4:layout=0_0|w0_0|0_h0|w0_h0:shortest=1[gridraw];");
        }
        else
        {
            fc.Append("[v0][v1][v2][v3]xstack=inputs=4:layout=0_0|w0_0|0_h0|w0_h0:shortest=1[gridraw];");
        }
        return fc;
    }

    private static async Task<FfmpegRunner.Result> ExportTrackedMultiChannelGridVideoAsync(
        string ffmpeg,
        IReadOnlyList<RedactedChannelSource> channels,
        int count,
        long safeStartMs,
        double durationSec,
        IReadOnlyList<RedactionRegion> gridRedactions,
        string outputPath,
        int previewGridWidth,
        int previewGridHeight,
        bool stripAudio,
        CancellationToken ct)
    {
        // Streaming dual-FFmpeg pipe (bounded single-frame BGRA buffer) keeps RAM flat for 2ch/4ch tracked exports.
        int cellW = Environment.Is64BitProcess ? 640 : 480;
        int cellH = Environment.Is64BitProcess ? 360 : 270;
        int gridW = 2 * cellW;
        int gridH = (count <= 2 ? 1 : 2) * cellH;
        const double streamFps = 12.0;

        List<string> decArgs = BuildGridDecodeInputArgs(channels, count, safeStartMs, durationSec);
        StringBuilder fc = BuildGridBaseFilter(channels, count, cellW, cellH, durationSec);
        fc.Append($"[gridraw]fps={streamFps.ToString("0.###", CultureInfo.InvariantCulture)},format=bgra[vout]");
        decArgs.AddRange(new[] { "-filter_complex", fc.ToString(), "-map", "[vout]", "-an", "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1" });

        long ch0Start = Math.Max(0, safeStartMs + channels[0].OffsetMs);
        var encArgs = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-protocol_whitelist", "file,pipe",
            "-f", "rawvideo", "-pix_fmt", "bgra",
            "-s", $"{gridW}x{gridH}",
            "-r", streamFps.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", "pipe:0"
        };
        if (!stripAudio)
        {
            encArgs.AddRange(new[]
            {
                "-protocol_whitelist", "file,pipe",
                "-ss", (ch0Start / 1000.0).ToString("0.###", CultureInfo.InvariantCulture),
                "-t", durationSec.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", AppPaths.ToSafeLocalFileInput(channels[0].SourcePath),
                "-map", "0:v:0", "-map", "1:a?", "-shortest"
            });
        }
        else
        {
            encArgs.AddRange(new[] { "-map", "0:v:0" });
        }
        PrivacyRedactionService.AppendH264OutputArgs(encArgs, outputPath, stripAudio);

        string? outDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(outDir)) Directory.CreateDirectory(outDir);

        var decPsi = new ProcessStartInfo { FileName = ffmpeg, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in decArgs) decPsi.ArgumentList.Add(a);
        var encPsi = new ProcessStartInfo { FileName = ffmpeg, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true };
        foreach (string a in encArgs) encPsi.ArgumentList.Add(a);

        using var decProc = new Process { StartInfo = decPsi };
        using var encProc = new Process { StartInfo = encPsi };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(6));
        CancellationToken pipeCt = timeoutCts.Token;

        decProc.Start();
        encProc.Start();

        Task<string> decErrTask = decProc.StandardError.ReadToEndAsync(CancellationToken.None);
        Task<string> encErrTask = encProc.StandardError.ReadToEndAsync(CancellationToken.None);

        int stride = gridW * 4;
        byte[] frameBuf = new byte[stride * gridH];
        double scaleX = previewGridWidth > 0 ? (double)gridW / previewGridWidth : 1.0;
        double scaleY = previewGridHeight > 0 ? (double)gridH / previewGridHeight : 1.0;

        var states = new List<(RedactionRegion Region, float[]? Template, int Bx, int By, int Bw, int Bh, int MinX, int MaxX, int MinY, int MaxY)>(gridRedactions.Count);
        var currentRegions = new List<RedactionRegion>(gridRedactions.Count);
        int frameIndex = 0;

        try
        {
            await using Stream decOut = decProc.StandardOutput.BaseStream;
            await using Stream encIn = encProc.StandardInput.BaseStream;

            while (true)
            {
                pipeCt.ThrowIfCancellationRequested();
                if (!await ReadExactFrameAsync(decOut, frameBuf, pipeCt).ConfigureAwait(false))
                    break;

                if (frameIndex == 0)
                {
                    foreach (RedactionRegion reg in gridRedactions)
                    {
                        int bx = Math.Clamp((int)Math.Round(reg.PixelBox.X * scaleX), 0, Math.Max(0, gridW - 8));
                        int by = Math.Clamp((int)Math.Round(reg.PixelBox.Y * scaleY), 0, Math.Max(0, gridH - 8));
                        int bw = Math.Clamp((int)Math.Round(reg.PixelBox.Width * scaleX), 8, gridW - bx);
                        int bh = Math.Clamp((int)Math.Round(reg.PixelBox.Height * scaleY), 8, gridH - by);
                        // Lock motion tracking to the source grid quadrant so adjacent channels never bleed across borders.
                        int minX = (bx + bw / 2) < cellW ? 0 : cellW;
                        int maxX = Math.Max(minX + bw, Math.Min(gridW, minX + cellW));
                        int minY = count <= 2 || (by + bh / 2) < cellH ? 0 : cellH;
                        int maxY = Math.Max(minY + bh, Math.Min(gridH, minY + cellH));
                        float[]? tmpl = reg.TrackMotion
                            ? ViolationAssistService.ExtractRegionLuma(frameBuf, gridW, gridH, stride, bx, by, bw, bh)
                            : null;
                        states.Add((reg, tmpl, bx, by, bw, bh, minX, maxX, minY, maxY));
                    }
                }

                IReadOnlyList<PrivacyRedactionService.TrackerAnchor> aiBoxes = Array.Empty<PrivacyRedactionService.TrackerAnchor>();
                if (frameIndex > 0 && frameIndex % 6 == 0)
                {
                    var bmp = BitmapSource.Create(gridW, gridH, 96, 96, PixelFormats.Bgra32, null, frameBuf, stride);
                    bmp.Freeze();
                    aiBoxes = await PrivacyRedactionService.DetectTrackerAnchorBoxesAsync(bmp, pipeCt).ConfigureAwait(false);
                }

                currentRegions.Clear();
                for (int r = 0; r < states.Count; r++)
                {
                    var st = states[r];
                    int nx = st.Bx;
                    int ny = st.By;
                    int drawW = st.Bw;
                    int drawH = st.Bh;

                    if (st.Region.TrackMotion && frameIndex > 0 && st.Template is not null)
                    {
                        int radius = Math.Clamp(Math.Max(st.Bw, st.Bh), 24, 68);
                        (nx, ny) = ViolationAssistService.TrackTemplateNcc(
                            frameBuf, gridW, gridH, stride, st.Template, st.Bx, st.By, st.Bw, st.Bh, radius);
                        nx = Math.Clamp(nx, st.MinX, Math.Max(st.MinX, st.MaxX - st.Bw));
                        ny = Math.Clamp(ny, st.MinY, Math.Max(st.MinY, st.MaxY - st.Bh));

                        Int32Rect? snapped = PrivacyRedactionService.FindNearestAnchorBox(
                            aiBoxes, st.Region.Label, nx + st.Bw * 0.5, ny + st.Bh * 0.5, radius * 1.15);
                        if (snapped is Int32Rect sb &&
                            (sb.X + sb.Width * 0.5) >= st.MinX && (sb.X + sb.Width * 0.5) <= st.MaxX &&
                            (sb.Y + sb.Height * 0.5) >= st.MinY && (sb.Y + sb.Height * 0.5) <= st.MaxY)
                        {
                            nx = Math.Clamp(sb.X + (sb.Width - st.Bw) / 2, st.MinX, Math.Max(st.MinX, st.MaxX - st.Bw));
                            ny = Math.Clamp(sb.Y + (sb.Height - st.Bh) / 2, st.MinY, Math.Max(st.MinY, st.MaxY - st.Bh));
                            drawW = Math.Clamp(Math.Max(st.Bw, sb.Width), st.Bw, Math.Max(st.Bw, Math.Min(st.MaxX - nx, (int)(st.Bw * 1.5))));
                            drawH = Math.Clamp(Math.Max(st.Bh, sb.Height), st.Bh, Math.Max(st.Bh, Math.Min(st.MaxY - ny, (int)(st.Bh * 1.5))));
                        }

                        ViolationAssistService.BlendRegionLuma(
                            frameBuf, gridW, gridH, stride, nx, ny, st.Bw, st.Bh, st.Template, alpha: 0.20f);
                        states[r] = (st.Region, st.Template, nx, ny, st.Bw, st.Bh, st.MinX, st.MaxX, st.MinY, st.MaxY);
                    }

                    currentRegions.Add(new RedactionRegion
                    {
                        Index = st.Region.Index,
                        PixelBox = new Int32Rect(
                            Math.Clamp(nx - (drawW - st.Bw) / 2, st.MinX, Math.Max(st.MinX, st.MaxX - drawW)),
                            Math.Clamp(ny - (drawH - st.Bh) / 2, st.MinY, Math.Max(st.MinY, st.MaxY - drawH)),
                            drawW,
                            drawH),
                        Label = st.Region.Label,
                        IsAutoDetected = st.Region.IsAutoDetected,
                        Style = st.Region.Style,
                        BlurStrength = st.Region.BlurStrength
                    });
                }

                PrivacyRedactionService.ApplyRedactionsInPlace(frameBuf, gridW, gridH, stride, currentRegions);
                try
                {
                    await encIn.WriteAsync(frameBuf, pipeCt).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // Encoder exited early (e.g. -shortest audio end or output error); wait & report stderr cleanly.
                    break;
                }
                frameIndex++;
            }

            try { await encIn.FlushAsync(pipeCt).ConfigureAwait(false); } catch (IOException) { /* pipe already closed */ }
            try { encIn.Close(); } catch { /* ignore */ }
        }
        catch
        {
            try { if (!decProc.HasExited) decProc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            try { if (!encProc.HasExited) encProc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            await Task.WhenAll(decErrTask, encErrTask).ConfigureAwait(false);
            throw;
        }

        await Task.WhenAll(decProc.WaitForExitAsync(pipeCt), encProc.WaitForExitAsync(pipeCt)).ConfigureAwait(false);
        string decErr = await decErrTask.ConfigureAwait(false);
        string encErr = await encErrTask.ConfigureAwait(false);
        bool ok = frameIndex > 0 && encProc.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
        string combinedErr = frameIndex == 0 && !string.IsNullOrWhiteSpace(decErr)
            ? decErr
            : (string.IsNullOrWhiteSpace(encErr) ? decErr : encErr);
        return new FfmpegRunner.Result
        {
            ExitCode = ok ? 0 : (encProc.ExitCode != 0 ? encProc.ExitCode : (decProc.ExitCode != 0 ? decProc.ExitCode : 1)),
            StandardOutput = ok ? $"다채널({count}ch) 동적 추적 비가역 반출 완료 ({frameIndex} frames)" : string.Empty,
            StandardError = ok ? string.Empty : combinedErr
        };
    }

    private static async Task<bool> ReadExactFrameAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int readTotal = 0;
        while (readTotal < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(readTotal, buffer.Length - readTotal), ct).ConfigureAwait(false);
            if (n <= 0)
                return false;
            readTotal += n;
        }
        return true;
    }
}
