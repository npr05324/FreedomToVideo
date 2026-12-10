using FreedomToVideo.Services;
using System.Buffers;
using System.Diagnostics;
using System.Windows;
using FreedomToVideo.AI;

namespace FreedomToVideo.Forensics;

/// <summary>
/// Offline assistive analysis modules aligned with Korea's 12 major traffic negligence categories:
/// - Crosswalk pedestrian protection &amp; school-zone overlap risk (#6, #11) using YOLOX-Nano
/// - Full-stop compliance before stop-line / railroad crossing (#5, #1, #6)
/// - Open-door departure detection (#10)
/// - Cargo drop / falling-object separation detection (#12)
/// - Lateral weaving behavioral hint (#8 indirect reference only — never concludes intoxication)
/// </summary>
public static class MajorViolationAssistService
{
    public static async Task<CrosswalkPedestrianResult> AnalyzeCrosswalkPedestrianAsync(
        IReadOnlyList<SampledVideoFrame> frames,
        Int32Rect crosswalkRoi,
        bool isSchoolZone = false,
        CancellationToken ct = default)
    {
        if (frames.Count < 2)
            throw new ArgumentException("At least 2 sampled frames are required.", nameof(frames));

        var sw = Stopwatch.StartNew();
        int pedFrames = 0;
        int riskFrames = 0;
        double? firstRiskSec = null;
        double minDistPx = double.MaxValue;
        var distSeries = new List<double>(frames.Count);
        var vehCenters = new List<(double Ts, Point Pt)>();

        Int32Rect expandedZone = new(
            Math.Max(0, crosswalkRoi.X - crosswalkRoi.Width / 6),
            Math.Max(0, crosswalkRoi.Y - crosswalkRoi.Height / 4),
            crosswalkRoi.Width + crosswalkRoi.Width / 3,
            crosswalkRoi.Height + crosswalkRoi.Height / 2);

        foreach (SampledVideoFrame f in frames)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<RoadObjectDetection> objs = await RoadObjectDetectorService.Instance
                .DetectTrafficObjectsAsync(f.Bitmap, 0.30f, ct).ConfigureAwait(false);

            var peds = new List<RoadObjectDetection>(objs.Count);
            var vehicles = new List<RoadObjectDetection>(objs.Count);
            RoadObjectDetection? closestVeh = null;
            double closestVehDist = double.MaxValue;
            foreach (RoadObjectDetection o in objs)
            {
                if (o.IsPedestrian && BoxesOverlap(o.PixelBox, expandedZone))
                    peds.Add(o);
                if (o.IsVehicle)
                {
                    vehicles.Add(o);
                    double dZone = BoxCenterDistance(o.PixelBox, crosswalkRoi);
                    if (dZone < closestVehDist)
                    {
                        closestVehDist = dZone;
                        closestVeh = o;
                    }
                }
            }

            if (peds.Count > 0) pedFrames++;

            double frameMinDist = double.MaxValue;
            bool zoneVehicleInside = false;

            foreach (RoadObjectDetection v in vehicles)
            {
                if (BoxesOverlap(v.PixelBox, crosswalkRoi))
                    zoneVehicleInside = true;

                foreach (RoadObjectDetection p in peds)
                {
                    double d = BoxCenterDistance(v.PixelBox, p.PixelBox);
                    if (d < frameMinDist) frameMinDist = d;
                }
            }

            if (closestVeh is not null)
            {
                vehCenters.Add((f.TimestampSec, new Point(closestVeh.PixelBox.X + closestVeh.PixelBox.Width * 0.5, closestVeh.PixelBox.Y + closestVeh.PixelBox.Height)));
            }

            if (peds.Count > 0 && vehicles.Count > 0 && (zoneVehicleInside || frameMinDist < crosswalkRoi.Width * 0.45))
            {
                riskFrames++;
                firstRiskSec ??= f.TimestampSec;
            }

            if (frameMinDist < double.MaxValue)
            {
                minDistPx = Math.Min(minDistPx, frameMinDist);
                distSeries.Add(frameMinDist);
            }
            else
            {
                distSeries.Add(0);
            }
        }

        // Check if approaching vehicle ever held speed < 10 px/s for >= 0.25s while pedestrian was present
        bool stopped = HasZeroMotionHold(vehCenters);
        sw.Stop();

        string zoneTag = isSchoolZone ? LanguageManager.Pick("어린이보호구역 횡단보도", "School-zone crosswalk") : LanguageManager.Pick("횡단보도", "Crosswalk");
        string summary = pedFrames == 0
            ? LanguageManager.Pick($"{zoneTag} 영역 내 보행자 미감지 (YOLOX 오프라인 점검)", $"{zoneTag}: no pedestrians detected (offline YOLOX check)")
            : (riskFrames > 0
                ? LanguageManager.Pick($"{zoneTag} 보행자 감지 {pedFrames}프레임 · 차량 근접/동시진입 의심 {riskFrames}프레임 (최초 {firstRiskSec:0.00}초, 정지유무: {(stopped ? "정지 관찰됨" : "무정지 통과 의심")})", $"{zoneTag}: pedestrians in {pedFrames} frames · vehicle close or entering at the same time in {riskFrames} frames (first at {firstRiskSec:0.00}s, {(stopped ? "stopped" : "possibly passed without stopping")})")
                : LanguageManager.Pick($"{zoneTag} 보행자 감지 {pedFrames}프레임 · 위험 근접 미검출 (정지유무: {(stopped ? "일시정지 관찰" : "관찰중")})", $"{zoneTag}: pedestrians in {pedFrames} frames · no risky approach ({(stopped ? "stopped" : "still watching")})"));

        return new CrosswalkPedestrianResult
        {
            PedestrianDetectedFrames = pedFrames,
            OverlapRiskFrames = riskFrames,
            FirstRiskSec = firstRiskSec,
            MinDistancePx = minDistPx < double.MaxValue ? minDistPx : 0,
            VehicleStoppedBeforeZone = stopped,
            DistanceSeries = distSeries,
            ProcessingMs = sw.Elapsed.TotalMilliseconds,
            Summary = summary
        };
    }

    public static async Task<FullStopCheckResult> AnalyzeFullStopBeforeLineAsync(
        IReadOnlyList<SampledVideoFrame> frames,
        Point lineStart,
        Point lineEnd,
        Int32Rect vehicleInitialBox,
        CancellationToken ct = default)
    {
        if (frames.Count < 3)
            throw new ArgumentException("At least 3 sampled frames are required.", nameof(frames));

        var frozen = await ViolationAssistService.PrepareFrozenFramesAsync(frames, ct).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();

            byte[]? pooled = null;
            try
            {
                int fw = frozen[0].Bmp.PixelWidth;
                int fh = frozen[0].Bmp.PixelHeight;
                double ldx = lineEnd.X - lineStart.X;
                double ldy = lineEnd.Y - lineStart.Y;
                double lLen = Math.Max(1.0, Math.Sqrt(ldx * ldx + ldy * ldy));

                int bx = Math.Clamp(vehicleInitialBox.X, 0, Math.Max(0, fw - 12));
                int by = Math.Clamp(vehicleInitialBox.Y, 0, Math.Max(0, fh - 12));
                int bw = Math.Clamp(vehicleInitialBox.Width, 12, Math.Max(1, fw - bx));
                int bh = Math.Clamp(vehicleInitialBox.Height, 12, Math.Max(1, fh - by));

                ViolationAssistService.CopyIntoPooled(frozen[0].Bmp, ref pooled, out _, out _, out int s0);
                float[] tmpl = ViolationAssistService.ExtractRegionLuma(pooled!, fw, fh, s0, bx, by, bw, bh);
                var speedSeries = new List<double>(frozen.Length);
                double prevX = bx + bw * 0.5, prevY = by + bh;
                double initSigned = (ldx * (prevY - lineStart.Y) - ldy * (prevX - lineStart.X)) / lLen;
                double? passedSec = null;
                double minSpeed = double.MaxValue;
                double currentStopRunSec = 0;
                double maxStopRunSec = 0;

                for (int i = 0; i < frozen.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var cur = frozen[i];
                    if (i > 0 && cur.Bmp.PixelWidth == fw && cur.Bmp.PixelHeight == fh)
                    {
                        ViolationAssistService.CopyIntoPooled(cur.Bmp, ref pooled, out _, out _, out int curStride);
                        int searchR = Math.Clamp(Math.Max(bw, bh) / 2, 16, Math.Max(48, fw / 18));
                        (bx, by) = ViolationAssistService.TrackTemplateNcc(pooled!, fw, fh, curStride, tmpl, bx, by, bw, bh, searchR);
                        ViolationAssistService.BlendRegionLuma(pooled!, fw, fh, curStride, bx, by, bw, bh, tmpl);
                    }

                    double cx = bx + bw * 0.5, cy = by + bh;
                    double signed = (ldx * (cy - lineStart.Y) - ldy * (cx - lineStart.X)) / lLen;
                    if (passedSec is null && Math.Abs(initSigned) > 2.0 && signed * initSigned < 0 && Math.Abs(signed) >= 3.0)
                        passedSec = cur.TimestampSec;

                    if (i == 0)
                    {
                        speedSeries.Add(0);
                        continue;
                    }

                    double dt = Math.Max(0.01, cur.TimestampSec - frozen[i - 1].TimestampSec);
                    double disp = Math.Sqrt((cx - prevX) * (cx - prevX) + (cy - prevY) * (cy - prevY));
                    double speedPx = disp / dt;
                    speedSeries.Add(speedPx);
                    prevX = cx;
                    prevY = cy;

                    if (passedSec is null)
                    {
                        minSpeed = Math.Min(minSpeed, speedPx);
                        if (speedPx <= 12.0)
                        {
                            currentStopRunSec += dt;
                            maxStopRunSec = Math.Max(maxStopRunSec, currentStopRunSec);
                        }
                        else
                        {
                            currentStopRunSec = 0;
                        }
                    }
                }

                bool stopped = maxStopRunSec >= 0.28;
                sw.Stop();

                string summary = stopped
                    ? LanguageManager.Pick($"정지선 전방 일시정지 확인 (정지 유지 {maxStopRunSec:0.00}초 · 최소 이동 {minSpeed:0.0}px/s)", $"Stopped before the stop line (held {maxStopRunSec:0.00}s · slowest {minSpeed:0.0}px/s)")
                    : (passedSec is double pSec
                        ? LanguageManager.Pick($"정지선 전방 일시정지 미확인 — 통과 {pSec:0.00}초 (최소 이동 {(minSpeed < double.MaxValue ? minSpeed : 0):0.0}px/s)", $"No stop before the stop line — crossed at {pSec:0.00}s (slowest {(minSpeed < double.MaxValue ? minSpeed : 0):0.0}px/s)")
                        : LanguageManager.Pick($"구간 내 완전 정지 미확인 (최대 정지유지 {maxStopRunSec:0.00}초, 정지선 미통과)", $"No full stop in range (longest stop {maxStopRunSec:0.00}s, stop line not crossed)"));

                return new FullStopCheckResult
                {
                    StoppedBeforeLine = stopped,
                    MinSpeedPxPerSec = minSpeed < double.MaxValue ? minSpeed : 0,
                    StopDurationSec = maxStopRunSec,
                    PassedLineSec = passedSec,
                    SpeedPxPerSecSeries = speedSeries,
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

    public static async Task<CargoDropResult> AnalyzeCargoDropAsync(
        IReadOnlyList<SampledVideoFrame> frames,
        Int32Rect cargoWatchRoi,
        CancellationToken ct = default)
    {
        if (frames.Count < 4)
            throw new ArgumentException("At least 4 sampled frames are required.", nameof(frames));

        var frozen = await ViolationAssistService.PrepareFrozenFramesAsync(frames, ct).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();

            byte[] baseCrop = ForensicMathAndImage.CopyRoiBgraSync(frozen[0].Bmp, cargoWatchRoi, out int rx, out int ry, out int rw, out int rh);
            float[] baseLuma = ForensicMathAndImage.ToLumaFloat(baseCrop, rw, rh);
            float[] curLuma = new float[rw * rh];
            var motionEnergy = new List<double>(frozen.Length);
            var yCentroids = new List<(double Ts, double Cy, double Energy)>();

            for (int i = 0; i < frozen.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                byte[] curCrop = ForensicMathAndImage.CopyRoiBgraSync(frozen[i].Bmp, new Int32Rect(rx, ry, rw, rh), out _, out _, out int cw, out int ch);
                if (cw != rw || ch != rh) { motionEnergy.Add(0); continue; }
                ViolationAssistService.ExtractRegionLumaInto(curCrop, rw, rh, rw * 4, 0, 0, rw, rh, curLuma);
                double sumDiff = 0;
                double wY = 0;
                double wSum = 0;
                for (int y = 0; y < rh; y++)
                {
                    for (int x = 0; x < rw; x++)
                    {
                        double d = Math.Abs(curLuma[y * rw + x] - baseLuma[y * rw + x]);
                        if (d > 0.14)
                        {
                            sumDiff += d;
                            wY += y * d;
                            wSum += d;
                        }
                    }
                }
                double frac = sumDiff / Math.Max(1, rw * rh);
                motionEnergy.Add(frac);
                if (wSum > 1.0)
                    yCentroids.Add((frozen[i].TimestampSec, ry + wY / wSum, frac));
            }

            double downwardShift = yCentroids.Count >= 3 ? yCentroids[^1].Cy - yCentroids[0].Cy : 0;
            bool dropped = yCentroids.Count >= 3 && downwardShift >= Math.Max(8.0, rh * 0.12);
            double? firstDropSec = dropped ? yCentroids[0].Ts : null;
            Point? dropCenter = dropped ? new Point(rx + rw * 0.5, yCentroids[^1].Cy) : null;
            sw.Stop();

            string summary = dropped
                ? LanguageManager.Pick($"후방 감시 영역 내 하향 이탈 물체 의심 ({firstDropSec:0.00}초 시작, 하향 변위 +{downwardShift:0.0}px)", $"Something may be falling from the rear watch area (from {firstDropSec:0.00}s, down +{downwardShift:0.0}px)")
                : LanguageManager.Pick("지정 후방 영역에서 뚜렷한 화물 하향 낙하 궤적이 검출되지 않았습니다.", "No clear falling-cargo path in the rear watch area.");

            return new CargoDropResult
            {
                DropDetected = dropped,
                FirstDropSec = firstDropSec,
                DropCenter = dropCenter,
                DownwardMotionPx = Math.Max(0, downwardShift),
                MotionEnergySeries = motionEnergy,
                ProcessingMs = sw.Elapsed.TotalMilliseconds,
                Summary = summary
            };
        }, ct).ConfigureAwait(false);
    }

    public static async Task<OpenDoorDepartureResult> AnalyzeOpenDoorDepartureAsync(
        IReadOnlyList<SampledVideoFrame> frames,
        Int32Rect doorRoi,
        Int32Rect vehicleBox,
        CancellationToken ct = default)
    {
        if (frames.Count < 3)
            throw new ArgumentException("At least 3 sampled frames are required.", nameof(frames));

        var frozen = await ViolationAssistService.PrepareFrozenFramesAsync(frames, ct).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();

            byte[]? pooled = null;
            try
            {
                int fw = frozen[0].Bmp.PixelWidth, fh = frozen[0].Bmp.PixelHeight;
                int vx = Math.Clamp(vehicleBox.X, 0, Math.Max(0, fw - 12));
                int vy = Math.Clamp(vehicleBox.Y, 0, Math.Max(0, fh - 12));
                int vw = Math.Clamp(vehicleBox.Width, 12, Math.Max(1, fw - vx));
                int vh = Math.Clamp(vehicleBox.Height, 12, Math.Max(1, fh - vy));

                int relDx = doorRoi.X - vx;
                int relDy = doorRoi.Y - vy;
                int dw = Math.Clamp(doorRoi.Width, 8, Math.Max(8, fw));
                int dh = Math.Clamp(doorRoi.Height, 8, Math.Max(8, fh));

                ViolationAssistService.CopyIntoPooled(frozen[0].Bmp, ref pooled, out _, out _, out int s0);
                float[] vehTmpl = ViolationAssistService.ExtractRegionLuma(pooled!, fw, fh, s0, vx, vy, vw, vh);
                float[] baseDoor = ViolationAssistService.ExtractRegionLuma(pooled!, fw, fh, s0,
                    Math.Clamp(vx + relDx, 0, Math.Max(0, fw - dw)), Math.Clamp(vy + relDy, 0, Math.Max(0, fh - dh)), dw, dh);
                float[] curDoor = new float[dw * dh];

                double startVx = vx, startVy = vy;
                double maxDoorDelta = 0;
                double totalVehMotion = 0;
                double? firstEventSec = null;
                var deltas = new List<double>(frozen.Length);

                for (int i = 0; i < frozen.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var cur = frozen[i];
                    ViolationAssistService.CopyIntoPooled(cur.Bmp, ref pooled, out int cw, out int ch, out int curStride);
                    if (i > 0 && cw == fw && ch == fh)
                    {
                        int searchR = Math.Clamp(Math.Max(vw, vh) / 2, 14, Math.Max(48, fw / 18));
                        (vx, vy) = ViolationAssistService.TrackTemplateNcc(pooled!, fw, fh, curStride, vehTmpl, vx, vy, vw, vh, searchR);
                        ViolationAssistService.BlendRegionLuma(pooled!, fw, fh, curStride, vx, vy, vw, vh, vehTmpl);
                    }

                    double vehDisp = Math.Sqrt((vx - startVx) * (vx - startVx) + (vy - startVy) * (vy - startVy));
                    totalVehMotion = Math.Max(totalVehMotion, vehDisp);

                    int cdx = Math.Clamp(vx + relDx, 0, Math.Max(0, cw - dw));
                    int cdy = Math.Clamp(vy + relDy, 0, Math.Max(0, ch - dh));
                    ViolationAssistService.ExtractRegionLumaInto(pooled!, cw, ch, curStride, cdx, cdy, dw, dh, curDoor);

                    double diff = 0;
                    for (int p = 0; p < curDoor.Length; p++) diff += Math.Abs(curDoor[p] - baseDoor[p]);
                    diff /= Math.Max(1, curDoor.Length);
                    deltas.Add(diff);
                    maxDoorDelta = Math.Max(maxDoorDelta, diff);

                    if (firstEventSec is null && diff >= 0.08 && vehDisp >= 8.0)
                        firstEventSec = cur.TimestampSec;
                }

                bool risk = firstEventSec is not null;
                sw.Stop();

                string summary = risk
                    ? LanguageManager.Pick($"개문·차량 이동 동시 발생 의심 ({firstEventSec:0.00}초, 도어 변화 {maxDoorDelta * 100:0.0}%, 차량 이동 {totalVehMotion:0.0}px)", $"Door open while the vehicle moves ({firstEventSec:0.00}s, door change {maxDoorDelta * 100:0.0}%, vehicle moved {totalVehMotion:0.0}px)")
                    : LanguageManager.Pick($"개문 후 출발 정황 미검출 (도어 최대 변화 {maxDoorDelta * 100:0.0}%, 차량 이동 {totalVehMotion:0.0}px)", $"No departure with the door open (max door change {maxDoorDelta * 100:0.0}%, vehicle moved {totalVehMotion:0.0}px)");

                return new OpenDoorDepartureResult
                {
                    RiskDetected = risk,
                    FirstEventSec = firstEventSec,
                    DoorChangeScore = maxDoorDelta,
                    VehicleMotionPx = totalVehMotion,
                    DoorDeltaSeries = deltas,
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

    public static async Task<WeavingBehaviorResult> AnalyzeWeavingAsync(
        IReadOnlyList<SampledVideoFrame> frames,
        Int32Rect vehicleBox,
        CancellationToken ct = default)
    {
        if (frames.Count < 6)
            throw new ArgumentException("At least 6 sampled frames are required.", nameof(frames));

        var frozen = await ViolationAssistService.PrepareFrozenFramesAsync(frames, ct).ConfigureAwait(false);

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();

            byte[]? pooled = null;
            try
            {
                int fw = frozen[0].Bmp.PixelWidth, fh = frozen[0].Bmp.PixelHeight;
                int bx = Math.Clamp(vehicleBox.X, 0, Math.Max(0, fw - 12));
                int by = Math.Clamp(vehicleBox.Y, 0, Math.Max(0, fh - 12));
                int bw = Math.Clamp(vehicleBox.Width, 12, Math.Max(1, fw - bx));
                int bh = Math.Clamp(vehicleBox.Height, 12, Math.Max(1, fh - by));

                ViolationAssistService.CopyIntoPooled(frozen[0].Bmp, ref pooled, out _, out _, out int s0);
                float[] tmpl = ViolationAssistService.ExtractRegionLuma(pooled!, fw, fh, s0, bx, by, bw, bh);
                var rawX = new List<double>(frozen.Length);

                for (int i = 0; i < frozen.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var cur = frozen[i];
                    if (i > 0 && cur.Bmp.PixelWidth == fw && cur.Bmp.PixelHeight == fh)
                    {
                        ViolationAssistService.CopyIntoPooled(cur.Bmp, ref pooled, out _, out _, out int curStride);
                        int searchR = Math.Clamp(Math.Max(bw, bh) / 2, 16, Math.Max(48, fw / 18));
                        (bx, by) = ViolationAssistService.TrackTemplateNcc(pooled!, fw, fh, curStride, tmpl, bx, by, bw, bh, searchR);
                        ViolationAssistService.BlendRegionLuma(pooled!, fw, fh, curStride, bx, by, bw, bh, tmpl);
                    }
                    rawX.Add(bx + bw * 0.5);
                }

                // Linear detrend to separate weaving oscillations from steady lane drift or camera pan
                double n = rawX.Count;
                double meanT = (n - 1) * 0.5;
                double meanX = rawX.Average();
                double num = 0, den = 0;
                for (int i = 0; i < rawX.Count; i++)
                {
                    num += (i - meanT) * (rawX[i] - meanX);
                    den += (i - meanT) * (i - meanT);
                }
                double slope = den > 1e-6 ? num / den : 0;
                double intercept = meanX - slope * meanT;
                List<double> detrended = rawX.Select((x, i) => x - (intercept + slope * i)).ToList();

                double minLat = detrended.Min(), maxLat = detrended.Max();
                double peakToPeak = maxLat - minLat;

                // Count significant direction reversals (>= 4 px hysteresis)
                int reversals = 0;
                int lastDir = 0;
                double lastAnchor = detrended[0];
                for (int i = 1; i < detrended.Count; i++)
                {
                    double diff = detrended[i] - lastAnchor;
                    if (Math.Abs(diff) >= 5.0)
                    {
                        int dir = diff > 0 ? 1 : -1;
                        if (lastDir != 0 && dir != lastDir) reversals++;
                        lastDir = dir;
                        lastAnchor = detrended[i];
                    }
                }

                bool suspected = reversals >= 2 && peakToPeak >= Math.Max(14.0, bw * 0.25);
                sw.Stop();

                string summary = suspected
                    ? LanguageManager.Pick($"[간접 행동 정황] 좌우 사행 진동 {reversals}회 · 진폭 {peakToPeak:0.0}px 관찰 (음주/졸음 단정 불가 — 생체·현장 측정 별도 필요)", $"[Indirect] Weaving {reversals} times · amplitude {peakToPeak:0.0}px (not proof of drunk or drowsy driving — needs separate testing)")
                    : LanguageManager.Pick($"[간접 행동 정황] 뚜렷한 반복 사행 주행 없음 (진동 {reversals}회, 진폭 {peakToPeak:0.0}px)", $"[Indirect] No clear repeated weaving ({reversals} swings, amplitude {peakToPeak:0.0}px)");

                return new WeavingBehaviorResult
                {
                    OscillationCount = reversals,
                    PeakToPeakPx = peakToPeak,
                    IrregularWeavingSuspected = suspected,
                    LateralSeries = detrended,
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

    private static bool BoxesOverlap(Int32Rect a, Int32Rect b)
    {
        int x1 = Math.Max(a.X, b.X);
        int y1 = Math.Max(a.Y, b.Y);
        int x2 = Math.Min(a.X + a.Width, b.X + b.Width);
        int y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        return x2 > x1 && y2 > y1;
    }

    private static double BoxCenterDistance(Int32Rect a, Int32Rect b)
    {
        double ax = a.X + a.Width * 0.5, ay = a.Y + a.Height * 0.5;
        double bx = b.X + b.Width * 0.5, by = b.Y + b.Height * 0.5;
        return Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
    }

    private static bool HasZeroMotionHold(IReadOnlyList<(double Ts, Point Pt)> samples)
    {
        if (samples.Count < 3) return false;
        double stopRun = 0;
        for (int i = 1; i < samples.Count; i++)
        {
            double dt = Math.Max(0.01, samples[i].Ts - samples[i - 1].Ts);
            double dx = samples[i].Pt.X - samples[i - 1].Pt.X;
            double dy = samples[i].Pt.Y - samples[i - 1].Pt.Y;
            double spd = Math.Sqrt(dx * dx + dy * dy) / dt;
            if (spd <= 12.0)
            {
                stopRun += dt;
                if (stopRun >= 0.25) return true;
            }
            else
            {
                stopRun = 0;
            }
        }
        return false;
    }
}
