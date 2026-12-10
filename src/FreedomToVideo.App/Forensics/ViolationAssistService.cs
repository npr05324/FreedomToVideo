using FreedomToVideo.Services;
using System.Buffers;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media.Imaging;
using FreedomToVideo.AI;

namespace FreedomToVideo.Forensics;

/// <summary>
/// Section-based (A-B) traffic violation assistive analysis:
/// - Turn-signal (1.0-2.0 Hz FFT) and brake-light temporal photometry
/// - Yellow lane detection (HSV + Hough) and vehicle contact-point crossing tracking
/// - Traffic signal state timeline synchronization with stop-line passage
/// </summary>
public static class ViolationAssistService
{
    public static async Task<SignalLampAnalysisResult> AnalyzeLampSignalsAsync(
        IReadOnlyList<SampledVideoFrame> frames,
        Int32Rect lampRoi,
        CancellationToken ct = default)
    {
        if (frames.Count < 4)
            throw new ArgumentException("At least 4 sampled frames are required for lamp signal analysis.", nameof(frames));

        var frozen = await PrepareFrozenFramesAsync(frames, ct).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();

            var times = new List<double>(frozen.Length);
            var amberSeries = new List<double>(frozen.Length);
            var redSeries = new List<double>(frozen.Length);

            foreach (var item in frozen)
            {
                ct.ThrowIfCancellationRequested();
                byte[] roiPixels = ForensicMathAndImage.CopyRoiBgraSync(item.Bmp, lampRoi, out _, out _, out int cw, out int ch);
                var (amber, red) = MeasureLampColors(roiPixels, cw, ch, cw * 4, new Int32Rect(0, 0, cw, ch));
                times.Add(item.TimestampSec);
                amberSeries.Add(amber);
                redSeries.Add(red);
            }

            double spanSec = Math.Max(0.25, times[^1] - times[0]);
            double sampleRate = (times.Count - 1) / spanSec;
            var (peakHz, bandRatio) = ForensicMathAndImage.ComputeSignalBandFft(amberSeries, sampleRate, 0.85, 2.25);

            double amberMin = amberSeries.Min();
            double amberMax = amberSeries.Max();
            double modulation = amberMax - amberMin;
            bool blinkDetected = modulation >= 0.045 && bandRatio >= 0.35 && peakHz >= 0.85 && peakHz <= 2.25;

            double? brakeOnset = DetectBrakeOnset(times, redSeries);
            sw.Stop();

            string blinkDesc = blinkDetected
                ? LanguageManager.Pick($"방향지시등 점멸 대역(1~2Hz) 감지 (주파수 {peakHz:0.00} Hz, 대역비 {bandRatio * 100:0}%)", $"Turn signal blinking (1–2 Hz) detected ({peakHz:0.00} Hz, band share {bandRatio * 100:0}%)")
                : LanguageManager.Pick($"1~2Hz 주기적 점멸 신호 미검출 (변동폭 {modulation * 100:0.0}%, 대역비 {bandRatio * 100:0}%)", $"No regular 1–2 Hz blinking (variation {modulation * 100:0.0}%, band share {bandRatio * 100:0}%)");
            string brakeDesc = brakeOnset is double bSec
                ? LanguageManager.Pick($" · 제동등 급상승 {bSec:0.00}초", $" · brake light on at {bSec:0.00}s")
                : LanguageManager.Pick(" · 제동등 급변 미검출", " · no brake light change");

            return new SignalLampAnalysisResult
            {
                SampleTimesSec = times,
                AmberSeries = amberSeries,
                RedSeries = redSeries,
                PeakBlinkHz = peakHz,
                BlinkBandPowerRatio = bandRatio,
                BlinkDetected = blinkDetected,
                BrakeOnsetSec = brakeOnset,
                ProcessingMs = sw.Elapsed.TotalMilliseconds,
                Summary = blinkDesc + brakeDesc
            };
        }, ct).ConfigureAwait(false);
    }

    public static (Point Start, Point End)? DetectYellowLaneLines(BitmapSource frame)
    {
        byte[] bgra = ForensicMathAndImage.RentBgraSync(frame, out int origW, out int origH, out int stride, out _);
        try
        {
            double scale = Math.Min(1.0, 400.0 / Math.Max(1, origW));
            int sw = Math.Max(32, (int)Math.Round(origW * scale));
            int sh = Math.Max(32, (int)Math.Round(origH * scale));

            var edgePts = new List<(int X, int Y)>();
            // Focus on road-surface band (lower 58% of frame) to avoid overhead yellow signs/streetlights
            for (int y = (int)(sh * 0.42); y < sh - 2; y++)
            {
                int sy = Math.Clamp((int)(y / scale), 0, origH - 1);
                int sRow = sy * stride;
                for (int x = 2; x < sw - 2; x++)
                {
                    int sx = Math.Clamp((int)(x / scale), 0, origW - 1);
                    int idx = sRow + sx * 4;
                    ForensicMathAndImage.RgbToHsv(bgra[idx + 2], bgra[idx + 1], bgra[idx], out double h, out double s, out double v);
                    if (h >= 18 && h <= 58 && s >= 0.24 && v >= 0.22)
                        edgePts.Add((x, y));
                }
            }

            if (edgePts.Count < 25) return null;

            // Hough Transform over theta [-75°, +75°] relative to vertical (excludes horizontal banners/curbs)
            int maxRho = (int)Math.Ceiling(Math.Sqrt(sw * sw + sh * sh));
            int numAngles = 180;
            int numRhos = maxRho * 2 + 1;
            int[] accum = new int[numAngles * numRhos];

            double[] cosTbl = new double[numAngles];
            double[] sinTbl = new double[numAngles];
            for (int a = 0; a < numAngles; a++)
            {
                double rad = (a - 90) * Math.PI / 180.0;
                cosTbl[a] = Math.Cos(rad);
                sinTbl[a] = Math.Sin(rad);
            }

            foreach (var (px, py) in edgePts)
            {
                for (int a = 15; a <= 165; a++)
                {
                    int rho = (int)Math.Round(px * cosTbl[a] + py * sinTbl[a]) + maxRho;
                    if (rho >= 0 && rho < numRhos)
                        accum[a * numRhos + rho]++;
                }
            }

            int bestIdx = 0;
            int bestVotes = 0;
            for (int i = 0; i < accum.Length; i++)
            {
                if (accum[i] > bestVotes)
                {
                    bestVotes = accum[i];
                    bestIdx = i;
                }
            }
            if (bestVotes < 18) return null;

            int bestAngle = bestIdx / numRhos;
            double bestRho = (bestIdx % numRhos) - maxRho;
            double cos = cosTbl[bestAngle];
            double sin = sinTbl[bestAngle];

            Point p1, p2;
            if (Math.Abs(sin) > 0.2)
            {
                p1 = new Point(0, (bestRho / sin) / scale);
                p2 = new Point(origW, ((bestRho - sw * cos) / sin) / scale);
            }
            else
            {
                p1 = new Point((bestRho / Math.CopySign(Math.Max(0.01, Math.Abs(cos)), cos)) / scale, origH * 0.25);
                p2 = new Point(((bestRho - sh * sin) / Math.CopySign(Math.Max(0.01, Math.Abs(cos)), cos)) / scale, origH);
            }
            return (p1, p2);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bgra);
        }
    }

    // Image-space order is a review cue for forward-facing views. Sustained separation on
    // both sides avoids treating a single noisy position at an overlap as an order change.
    internal static double? FindImageOrderChange(
        IReadOnlyList<LineCrossingSample> target, IReadOnlyList<LineCrossingSample> other)
    {
        if (target.Count != other.Count) return null;
        int runSide = 0, stableSide = 0, runLength = 0;
        double runStart = 0;
        for (int i = 0; i < target.Count; i++)
        {
            double delta = target[i].ContactPoint.Y - other[i].ContactPoint.Y;
            int side = Math.Abs(delta) >= 6 ? Math.Sign(delta) : 0;
            if (side != runSide)
            {
                runSide = side;
                runStart = target[i].TimestampSec;
                runLength = 0;
            }
            if (side == 0 || ++runLength < 3) continue;
            if (stableSide != 0 && stableSide != side) return runStart;
            stableSide = side;
        }
        return null;
    }

    public static async Task<LineCrossingResult> AnalyzeLineCrossingAsync(
        IReadOnlyList<SampledVideoFrame> frames,
        Point lineStart,
        Point lineEnd,
        Int32Rect vehicleInitialBox,
        CancellationToken ct = default)
    {
        if (frames.Count < 2)
            throw new ArgumentException("At least 2 frames are required for crossing analysis.", nameof(frames));

        var frozen = await PrepareFrozenFramesAsync(frames, ct).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();

            byte[]? pooled = null;
            try
            {
                int fw = frozen[0].Bmp.PixelWidth;
                int fh = frozen[0].Bmp.PixelHeight;
                double lineDx = lineEnd.X - lineStart.X;
                double lineDy = lineEnd.Y - lineStart.Y;
                double lineLen = Math.Max(1.0, Math.Sqrt(lineDx * lineDx + lineDy * lineDy));

                int boxX = Math.Clamp(vehicleInitialBox.X, 0, Math.Max(0, fw - 12));
                int boxY = Math.Clamp(vehicleInitialBox.Y, 0, Math.Max(0, fh - 12));
                int boxW = Math.Clamp(vehicleInitialBox.Width, 12, Math.Max(1, fw - boxX));
                int boxH = Math.Clamp(vehicleInitialBox.Height, 12, Math.Max(1, fh - boxY));

                CopyIntoPooled(frozen[0].Bmp, ref pooled, out _, out _, out int s0);
                float[] template = ExtractRegionLuma(pooled!, fw, fh, s0, boxX, boxY, boxW, boxH);
                var trajectory = new List<LineCrossingSample>(frozen.Length);

                double initialSigned = 0;
                bool hasCrossed = false;
                double? firstCrossSec = null;
                double dwellSec = 0;
                double maxPenetration = 0;

                for (int i = 0; i < frozen.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var cur = frozen[i];
                    if (i > 0 && cur.Bmp.PixelWidth == fw && cur.Bmp.PixelHeight == fh)
                    {
                        CopyIntoPooled(cur.Bmp, ref pooled, out _, out _, out int curStride);
                        int searchR = Math.Clamp(Math.Max(boxW, boxH) / 2, 16, Math.Max(48, fw / 18));
                        (boxX, boxY) = TrackTemplateNcc(pooled!, fw, fh, curStride, template, boxX, boxY, boxW, boxH, searchR);
                        BlendRegionLuma(pooled!, fw, fh, curStride, boxX, boxY, boxW, boxH, template);
                    }

                    // Bottom-center ground contact point of tracked vehicle box
                    var contact = new Point(boxX + boxW * 0.5, boxY + boxH);
                    double signedDist = (lineDx * (contact.Y - lineStart.Y) - lineDy * (contact.X - lineStart.X)) / lineLen;
                    if (i == 0) initialSigned = signedDist;

                    trajectory.Add(new LineCrossingSample(cur.TimestampSec, contact, signedDist));

                    if (Math.Abs(initialSigned) > 2.0 && signedDist * initialSigned < 0 && Math.Abs(signedDist) >= 3.0)
                    {
                        hasCrossed = true;
                        firstCrossSec ??= cur.TimestampSec;
                        maxPenetration = Math.Max(maxPenetration, Math.Abs(signedDist));
                        if (i > 0) dwellSec += Math.Max(0, cur.TimestampSec - frozen[i - 1].TimestampSec);
                    }
                }

                sw.Stop();
                string summary = hasCrossed
                    ? LanguageManager.Pick($"기준선 통과(침범) 의심 시점: {firstCrossSec:0.00}초 · 통과 후 체류 {dwellSec:0.00}초 · 최대 변위 {maxPenetration:0.0}px", $"Possible line crossing at {firstCrossSec:0.00}s · stayed across {dwellSec:0.00}s · max depth {maxPenetration:0.0}px")
                    : LanguageManager.Pick("선택 구간 내 기준선 반대편 통과 미검출", "No crossing of the reference line in this range");

                return new LineCrossingResult
                {
                    LineStart = lineStart,
                    LineEnd = lineEnd,
                    Crossed = hasCrossed,
                    FirstCrossingSec = firstCrossSec,
                    DwellDurationSec = dwellSec,
                    MaxPenetrationPx = maxPenetration,
                    Trajectory = trajectory,
                    ProcessingMs = sw.Elapsed.TotalMilliseconds,
                    Summary = summary
                };
            }
            finally
            {
                if (pooled is not null) ArrayPool<byte>.Shared.Return(pooled);
            }
        }, ct).ConfigureAwait(false);
    }

    public static async Task<TrafficLightSyncResult> AnalyzeTrafficLightSyncAsync(
        IReadOnlyList<SampledVideoFrame> frames,
        Int32Rect trafficLightRoi,
        double? stopLinePassSec = null,
        CancellationToken ct = default)
    {
        if (frames.Count == 0)
            throw new ArgumentException("No frames provided for traffic light analysis.", nameof(frames));

        var frozen = await PrepareFrozenFramesAsync(frames, ct).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();
            var timeline = new List<TrafficLightSample>(frozen.Length);
            double? redOnsetSec = null;
            TrafficSignalState prevState = TrafficSignalState.Unknown;

            foreach (var item in frozen)
            {
                ct.ThrowIfCancellationRequested();
                byte[] roiPixels = ForensicMathAndImage.CopyRoiBgraSync(item.Bmp, trafficLightRoi, out _, out _, out int cw, out int ch);
                var (state, rScore, yScore, gScore) = ClassifyTrafficSignal(roiPixels, cw, ch, cw * 4, new Int32Rect(0, 0, cw, ch));
                timeline.Add(new TrafficLightSample(item.TimestampSec, state, rScore, yScore, gScore));
                if (state == TrafficSignalState.Red && prevState != TrafficSignalState.Red && redOnsetSec is null)
                    redOnsetSec = item.TimestampSec;
                prevState = state;
            }

            double? deltaAfterRed = (redOnsetSec is double rSec && stopLinePassSec is double passSec)
                ? passSec - rSec
                : null;
            sw.Stop();

            string summary = redOnsetSec is double r0
                ? (deltaAfterRed is double d
                    ? LanguageManager.Pick($"적색 등화 시점 {r0:0.00}초 · 정지선 통과 {stopLinePassSec:0.00}초 (적색 점등 대비 {(d >= 0 ? "+" : "")}{d:0.00}초)", $"Red from {r0:0.00}s · stop line crossed at {stopLinePassSec:0.00}s ({(d >= 0 ? "+" : "")}{d:0.00}s after red)")
                    : LanguageManager.Pick($"적색 등화 시점: {r0:0.00}초 (정지선 통과 시점을 함께 지정하면 경과시간 자동 산출)", $"Red from {r0:0.00}s (enter the stop-line time to get the elapsed time)"))
                : LanguageManager.Pick("지정 신호등 영역에서 적색 점등 전환을 검출하지 못했습니다.", "No change to red found in the traffic light area.");

            return new TrafficLightSyncResult
            {
                Timeline = timeline,
                RedOnsetSec = redOnsetSec,
                StopLinePassSec = stopLinePassSec,
                DeltaAfterRedSec = deltaAfterRed,
                ProcessingMs = sw.Elapsed.TotalMilliseconds,
                Summary = summary
            };
        }, ct).ConfigureAwait(false);
    }

    internal static async Task<(double TimestampSec, BitmapSource Bmp)[]> PrepareFrozenFramesAsync(
        IReadOnlyList<SampledVideoFrame> frames,
        CancellationToken ct)
    {
        var arr = new (double, BitmapSource)[frames.Count];
        for (int i = 0; i < frames.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            BitmapSource bmp = await LicensePlateDetectorService.EnsureFrozenBgra32Async(frames[i].Bitmap, ct).ConfigureAwait(false);
            arr[i] = (frames[i].TimestampSec, bmp);
        }
        return arr;
    }

    internal static void CopyIntoPooled(BitmapSource bmp, ref byte[]? pooled, out int w, out int h, out int stride)
    {
        w = bmp.PixelWidth;
        h = bmp.PixelHeight;
        stride = w * 4;
        int needed = stride * h;
        if (pooled is null || pooled.Length < needed)
        {
            if (pooled is not null) ArrayPool<byte>.Shared.Return(pooled);
            pooled = ArrayPool<byte>.Shared.Rent(needed);
        }
        bmp.CopyPixels(pooled, stride, 0);
    }

    internal static void BlendRegionLuma(byte[] bgra, int fw, int fh, int stride, int x, int y, int w, int h, float[] dst, float alpha = 0.22f)
    {
        float keep = 1.0f - alpha;
        for (int dy = 0; dy < h; dy++)
        {
            int sRow = Math.Clamp(y + dy, 0, fh - 1) * stride;
            int dRow = dy * w;
            for (int dx = 0; dx < w; dx++)
            {
                int i = sRow + Math.Clamp(x + dx, 0, fw - 1) * 4;
                float cur = (bgra[i + 2] * 0.299f + bgra[i + 1] * 0.587f + bgra[i] * 0.114f) / 255f;
                int p = dRow + dx;
                dst[p] = dst[p] * keep + cur * alpha;
            }
        }
    }

    internal static void ExtractRegionLumaInto(byte[] bgra, int fw, int fh, int stride, int x, int y, int w, int h, float[] dst)
    {
        for (int dy = 0; dy < h; dy++)
        {
            int sRow = Math.Clamp(y + dy, 0, fh - 1) * stride;
            int dRow = dy * w;
            for (int dx = 0; dx < w; dx++)
            {
                int i = sRow + Math.Clamp(x + dx, 0, fw - 1) * 4;
                dst[dRow + dx] = (bgra[i + 2] * 0.299f + bgra[i + 1] * 0.587f + bgra[i] * 0.114f) / 255f;
            }
        }
    }

    private static (double Amber, double Red) MeasureLampColors(byte[] bgra, int w, int h, int stride, Int32Rect roi)
    {
        int x0 = Math.Clamp(roi.X, 0, Math.Max(0, w - 1));
        int y0 = Math.Clamp(roi.Y, 0, Math.Max(0, h - 1));
        int x1 = Math.Clamp(x0 + roi.Width, x0 + 1, w);
        int y1 = Math.Clamp(y0 + roi.Height, y0 + 1, h);

        double sumAmber = 0, sumRed = 0;
        int n = 0;
        for (int y = y0; y < y1; y++)
        {
            int row = y * stride;
            for (int x = x0; x < x1; x++)
            {
                int i = row + x * 4;
                ForensicMathAndImage.RgbToHsv(bgra[i + 2], bgra[i + 1], bgra[i], out double hue, out double sat, out double val);
                n++;
                if (val < 0.22) continue;

                // Nighttime LED bloom shifts bright lamp cores slightly toward white; relax saturation when val >= 0.80
                double minSat = val >= 0.80 ? 0.16 : 0.30;
                double weight = val * (val >= 0.80 ? (0.4 + 0.6 * sat) : sat);
                if (hue >= 14 && hue <= 55 && sat >= minSat)
                    sumAmber += weight;
                if ((hue <= 18 || hue >= 335) && sat >= (val >= 0.80 ? 0.16 : 0.32))
                    sumRed += weight;
            }
        }
        return n > 0 ? (sumAmber / n, sumRed / n) : (0, 0);
    }

    private static double? DetectBrakeOnset(IReadOnlyList<double> times, IReadOnlyList<double> redSeries)
    {
        if (redSeries.Count < 6) return null;
        int baseCount = Math.Max(2, redSeries.Count / 4);
        var baseline = redSeries.Take(baseCount).ToList();
        double mean = baseline.Average();
        double std = Math.Sqrt(baseline.Sum(v => (v - mean) * (v - mean)) / baseline.Count);
        double threshold = mean + Math.Max(0.08, std * 3.0);

        for (int i = baseCount; i < redSeries.Count - 1; i++)
        {
            if (redSeries[i] >= threshold && redSeries[i + 1] >= threshold)
                return times[i];
        }
        return null;
    }

    internal static float[] ExtractRegionLuma(byte[] bgra, int fw, int fh, int stride, int x, int y, int w, int h)
    {
        float[] res = new float[w * h];
        for (int dy = 0; dy < h; dy++)
        {
            int sRow = Math.Clamp(y + dy, 0, fh - 1) * stride;
            int dRow = dy * w;
            for (int dx = 0; dx < w; dx++)
            {
                int i = sRow + Math.Clamp(x + dx, 0, fw - 1) * 4;
                res[dRow + dx] = (bgra[i + 2] * 0.299f + bgra[i + 1] * 0.587f + bgra[i] * 0.114f) / 255f;
            }
        }
        return res;
    }

    internal static (int X, int Y) TrackTemplateNcc(
        byte[] bgra, int fw, int fh, int stride,
        float[] tmpl, int prevX, int prevY, int bw, int bh, int radius)
    {
        double tmplMean = tmpl.Average();
        double tmplNorm = 0;
        for (int i = 0; i < tmpl.Length; i++)
        {
            double d = tmpl[i] - tmplMean;
            tmplNorm += d * d;
        }
        if (tmplNorm < 1e-6) return (prevX, prevY);

        int minX = Math.Clamp(prevX - radius, 0, Math.Max(0, fw - bw));
        int maxX = Math.Clamp(prevX + radius, 0, Math.Max(0, fw - bw));
        int minY = Math.Clamp(prevY - radius / 2, 0, Math.Max(0, fh - bh));
        int maxY = Math.Clamp(prevY + radius / 2, 0, Math.Max(0, fh - bh));

        int step = Math.Max(1, Math.Min(bw, bh) / 14);
        int bestX = prevX, bestY = prevY;
        double bestNcc = -2.0;

        for (int cy = minY; cy <= maxY; cy += 2)
        {
            for (int cx = minX; cx <= maxX; cx += 2)
            {
                double sumP = 0, sumPP = 0, sumTP = 0;
                int count = 0;
                for (int dy = 0; dy < bh; dy += step)
                {
                    int sRow = (cy + dy) * stride;
                    int tRow = dy * bw;
                    for (int dx = 0; dx < bw; dx += step)
                    {
                        int i = sRow + (cx + dx) * 4;
                        double p = (bgra[i + 2] * 0.299 + bgra[i + 1] * 0.587 + bgra[i] * 0.114) / 255.0;
                        double t = tmpl[tRow + dx] - tmplMean;
                        sumP += p;
                        sumPP += p * p;
                        sumTP += t * p;
                        count++;
                    }
                }
                if (count < 4) continue;
                double meanP = sumP / count;
                double varP = Math.Max(1e-9, sumPP - count * meanP * meanP);
                double ncc = sumTP / Math.Sqrt(tmplNorm * varP);
                if (ncc > bestNcc)
                {
                    bestNcc = ncc;
                    bestX = cx;
                    bestY = cy;
                }
            }
        }
        return (bestX, bestY);
    }

    private static (TrafficSignalState State, double Red, double Yellow, double Green) ClassifyTrafficSignal(
        byte[] bgra, int w, int h, int stride, Int32Rect roi)
    {
        int x0 = Math.Clamp(roi.X, 0, Math.Max(0, w - 1));
        int y0 = Math.Clamp(roi.Y, 0, Math.Max(0, h - 1));
        int x1 = Math.Clamp(x0 + roi.Width, x0 + 1, w);
        int y1 = Math.Clamp(y0 + roi.Height, y0 + 1, h);

        double rSum = 0, ySum = 0, gSum = 0;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            int row = y * stride;
            for (int x = x0; x < x1; x++)
            {
                int i = row + x * 4;
                ForensicMathAndImage.RgbToHsv(bgra[i + 2], bgra[i + 1], bgra[i], out double hue, out double sat, out double val);
                count++;
                if (val < 0.26) continue;
                double minSat = val >= 0.80 ? 0.16 : 0.30;
                if (sat < minSat) continue;

                double weight = val * (val >= 0.80 ? (0.4 + 0.6 * sat) : sat);
                if (hue <= 18 || hue >= 338) rSum += weight;
                else if (hue > 18 && hue <= 62) ySum += weight;
                else if (hue >= 85 && hue <= 175) gSum += weight;
            }
        }
        if (count == 0) return (TrafficSignalState.Unknown, 0, 0, 0);

        double rScore = rSum / count;
        double yScore = ySum / count;
        double gScore = gSum / count;
        double peak = Math.Max(rScore, Math.Max(yScore, gScore));
        if (peak < 0.015) return (TrafficSignalState.Unknown, rScore, yScore, gScore);

        TrafficSignalState state = peak == rScore
            ? TrafficSignalState.Red
            : (peak == yScore ? TrafficSignalState.Yellow : TrafficSignalState.Green);
        return (state, rScore, yScore, gScore);
    }
}
