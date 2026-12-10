using FreedomToVideo.Services;
using System.Windows;
using System.Windows.Media.Imaging;

namespace FreedomToVideo.Forensics;

/// <summary>
/// Inverse Perspective Mapping (IPM) and 2D DLT homography for planar road speed &amp; distance reference estimation.
/// </summary>
public static class HomographyMeasurementService
{
    /// <summary>
    /// Computes planar homography mapping 4 image points (TL, TR, BR, BL in pixels) to a real-world rectangle
    /// (0,0)-(worldWidthMeters, worldLengthMeters).
    /// </summary>
    public static HomographyCalibration Calibrate(Point[] imagePoints4, double worldWidthMeters, double worldLengthMeters)
    {
        if (imagePoints4 is null || imagePoints4.Length != 4)
            throw new ArgumentException("Exactly 4 image points are required.", nameof(imagePoints4));
        if (worldWidthMeters <= 0 || worldLengthMeters <= 0)
            throw new ArgumentException("World width and length must be positive.");

        Point[] worldPts =
        {
            new(0, 0),
            new(worldWidthMeters, 0),
            new(worldWidthMeters, worldLengthMeters),
            new(0, worldLengthMeters)
        };

        double[] hImgToWorld = SolveHomography(imagePoints4, worldPts);
        double[] hWorldToImg = Invert3x3(hImgToWorld);

        // Compute RMS reprojection error back in pixel coordinates
        double errSq = 0;
        for (int i = 0; i < 4; i++)
        {
            Point w = Project(hImgToWorld, imagePoints4[i]);
            Point back = Project(hWorldToImg, w);
            double dx = back.X - imagePoints4[i].X;
            double dy = back.Y - imagePoints4[i].Y;
            errSq += dx * dx + dy * dy;
        }

        return new HomographyCalibration
        {
            ImagePoints = (Point[])imagePoints4.Clone(),
            WorldWidthMeters = worldWidthMeters,
            WorldLengthMeters = worldLengthMeters,
            H = hImgToWorld,
            HInverse = hWorldToImg,
            ReprojectionErrorPx = Math.Sqrt(errSq / 4.0)
        };
    }

    public static Point ImageToWorld(HomographyCalibration cal, Point imagePoint) => Project(cal.H, imagePoint);

    public static BitmapSource RenderBirdEyeView(BitmapSource frame, HomographyCalibration cal, int outW = 360, int outH = 520)
    {
        byte[] src = ForensicMathAndImage.ExtractBgraSync(frame, out int sw, out int sh, out int sStride);
        byte[] dst = new byte[outW * outH * 4];

        // Add small margin around calibrated rectangle so surrounding road markings appear
        double padW = cal.WorldWidthMeters * 0.25;
        double padL = cal.WorldLengthMeters * 0.25;
        double minX = -padW, maxX = cal.WorldWidthMeters + padW;
        double minY = -padL, maxY = cal.WorldLengthMeters + padL;

        for (int y = 0; y < outH; y++)
        {
            double wy = minY + (y / (double)Math.Max(1, outH - 1)) * (maxY - minY);
            int dRow = y * outW * 4;
            for (int x = 0; x < outW; x++)
            {
                double wx = minX + (x / (double)Math.Max(1, outW - 1)) * (maxX - minX);
                Point imgPt = Project(cal.HInverse, new Point(wx, wy));
                int di = dRow + x * 4;

                if (imgPt.X >= 0 && imgPt.X < sw - 1 && imgPt.Y >= 0 && imgPt.Y < sh - 1)
                {
                    ForensicMathAndImage.SampleBilinearBgra(src, sw, sh, sStride, imgPt.X, imgPt.Y, dst, di);
                }
                else
                {
                    dst[di] = 24;
                    dst[di + 1] = 28;
                    dst[di + 2] = 36;
                    dst[di + 3] = 255;
                }
            }
        }
        return ForensicMathAndImage.CreateFrozenBitmap(dst, outW, outH);
    }

    public static HomographyMeasurementResult MeasureTrajectory(
        HomographyCalibration cal,
        IReadOnlyList<(double TimestampSec, Point ImagePoint)> rawSamples,
        LensDistortionParams? lensDistortion = null,
        int frameWidth = 0,
        int frameHeight = 0,
        BitmapSource? birdEyeBitmap = null,
        double? speedLimitKmh = null)
    {
        if (rawSamples.Count < 2)
            throw new ArgumentException("At least 2 trajectory points are required.", nameof(rawSamples));

        var ordered = rawSamples.OrderBy(s => s.TimestampSec).ToList();
        var worldSamples = new List<SpeedMeasurementSample>(ordered.Count);

        foreach (var (ts, pt) in ordered)
        {
            Point undistorted = (lensDistortion is not null && !lensDistortion.IsNeutral && frameWidth > 0 && frameHeight > 0)
                ? LensUndistortionService.MapDistortedToUndistorted(pt, frameWidth, frameHeight, lensDistortion)
                : pt;
            worldSamples.Add(new SpeedMeasurementSample(ts, undistorted, ImageToWorld(cal, undistorted)));
        }

        var segments = new List<SpeedSegmentResult>();
        double totalDist = 0;

        for (int i = 1; i < worldSamples.Count; i++)
        {
            var a = worldSamples[i - 1];
            var b = worldSamples[i];
            double dt = Math.Max(1e-3, b.TimestampSec - a.TimestampSec);
            double dist = Distance(a.WorldPointMeters, b.WorldPointMeters);
            double speedKmh = (dist / dt) * 3.6;

            // Estimate uncertainty assuming ±2.0 px operator localization tolerance
            double errA = EstimatePixelToleranceMeters(cal, a.ImagePoint, 2.0);
            double errB = EstimatePixelToleranceMeters(cal, b.ImagePoint, 2.0);
            double uncKmh = (Math.Sqrt(errA * errA + errB * errB) / dt) * 3.6;

            totalDist += dist;
            segments.Add(new SpeedSegmentResult(a.TimestampSec, b.TimestampSec, dist, speedKmh, uncKmh));
        }

        double totalDt = Math.Max(1e-3, worldSamples[^1].TimestampSec - worldSamples[0].TimestampSec);
        double avgSpeed = (totalDist / totalDt) * 3.6;
        double avgUnc = segments.Average(s => s.UncertaintyKmh);

        double? decel = null;
        if (segments.Count >= 2)
        {
            double v1 = segments[0].SpeedKmh / 3.6;
            double v2 = segments[^1].SpeedKmh / 3.6;
            double midDt = Math.Max(1e-3, ((segments[^1].StartSec + segments[^1].EndSec) - (segments[0].StartSec + segments[0].EndSec)) * 0.5);
            decel = (v2 - v1) / midDt;
        }

        string decelText = decel is double aVal ? LanguageManager.Pick($" · 가속도 {aVal:+0.00;-0.00;0.00} m/s²", $" · acceleration {aVal:+0.00;-0.00;0.00} m/s²") : string.Empty;
        double? excess = speedLimitKmh is double lim && lim > 0 ? avgSpeed - lim : null;
        bool over20 = excess is double ex && ex > 20.0;
        bool lbOver20 = speedLimitKmh is double lim2 && lim2 > 0 && (avgSpeed - avgUnc - lim2) > 20.0;
        string limitText = speedLimitKmh is double limVal && limVal > 0
            ? (over20
                ? LanguageManager.Pick($" · 제한 {limVal:0}km/h 대비 +{excess:0.0}km/h (12대 중과실 +20km/h 초과 참고{(lbOver20 ? " · 오차하한도 초과" : "")})", $" · +{excess:0.0} km/h over the {limVal:0} km/h limit (major-offense threshold is +20 km/h{(lbOver20 ? " · even at the low end of the error range" : "")})")
                : LanguageManager.Pick($" · 제한 {limVal:0}km/h 대비 {excess:+0.0;-0.0;0.0}km/h", $" · {excess:+0.0;-0.0;0.0} km/h vs. the {limVal:0} km/h limit"))
            : string.Empty;

        string summary = LanguageManager.Pick($"평균 속도 {avgSpeed:0.0} km/h (±{avgUnc:0.0} km/h 오차범위) · 총 이동 {totalDist:0.00} m / {totalDt:0.00}초{decelText}{limitText}", $"Average speed {avgSpeed:0.0} km/h (±{avgUnc:0.0} km/h) · moved {totalDist:0.00} m in {totalDt:0.00}s{decelText}{limitText}");

        return new HomographyMeasurementResult
        {
            Segments = segments,
            TotalDistanceMeters = totalDist,
            AverageSpeedKmh = avgSpeed,
            AverageUncertaintyKmh = avgUnc,
            DecelerationMps2 = decel,
            SpeedLimitKmh = speedLimitKmh,
            ExcessOverLimitKmh = excess,
            Over20KmhSuspected = over20,
            LowerBoundOver20Kmh = lbOver20,
            BirdEyeBitmap = birdEyeBitmap,
            Summary = summary
        };
    }

    private static double EstimatePixelToleranceMeters(HomographyCalibration cal, Point p, double deltaPx)
    {
        Point w0 = ImageToWorld(cal, p);
        Point wx = ImageToWorld(cal, new Point(p.X + deltaPx, p.Y));
        Point wy = ImageToWorld(cal, new Point(p.X, p.Y + deltaPx));
        return Math.Max(Distance(w0, wx), Distance(w0, wy));
    }

    private static double Distance(Point a, Point b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static Point Project(double[] h, Point p)
    {
        double w = h[6] * p.X + h[7] * p.Y + h[8];
        if (Math.Abs(w) < 1e-9) w = Math.CopySign(1e-9, w);
        return new Point(
            (h[0] * p.X + h[1] * p.Y + h[2]) / w,
            (h[3] * p.X + h[4] * p.Y + h[5]) / w);
    }

    private static double[] SolveHomography(Point[] src, Point[] dst)
    {
        double[,] a = new double[8, 9];
        for (int i = 0; i < 4; i++)
        {
            double x = src[i].X, y = src[i].Y;
            double u = dst[i].X, v = dst[i].Y;
            int r0 = i * 2;
            int r1 = r0 + 1;

            a[r0, 0] = x; a[r0, 1] = y; a[r0, 2] = 1;
            a[r0, 6] = -u * x; a[r0, 7] = -u * y; a[r0, 8] = u;

            a[r1, 3] = x; a[r1, 4] = y; a[r1, 5] = 1;
            a[r1, 6] = -v * x; a[r1, 7] = -v * y; a[r1, 8] = v;
        }

        // Gaussian elimination with partial pivoting
        for (int col = 0; col < 8; col++)
        {
            int pivot = col;
            double maxVal = Math.Abs(a[col, col]);
            for (int row = col + 1; row < 8; row++)
            {
                if (Math.Abs(a[row, col]) > maxVal)
                {
                    maxVal = Math.Abs(a[row, col]);
                    pivot = row;
                }
            }
            if (maxVal < 1e-10)
                throw new InvalidOperationException(LanguageManager.Pick("선택한 4개 기준점이 일직선상이거나 호모그래피를 구성할 수 없습니다.", "The 4 reference points are in a line or can't define a perspective correction (homography)."));

            if (pivot != col)
            {
                for (int k = col; k < 9; k++)
                    (a[col, k], a[pivot, k]) = (a[pivot, k], a[col, k]);
            }

            double inv = 1.0 / a[col, col];
            for (int k = col; k < 9; k++) a[col, k] *= inv;

            for (int row = 0; row < 8; row++)
            {
                if (row == col) continue;
                double factor = a[row, col];
                for (int k = col; k < 9; k++) a[row, k] -= factor * a[col, k];
            }
        }

        return new[] { a[0, 8], a[1, 8], a[2, 8], a[3, 8], a[4, 8], a[5, 8], a[6, 8], a[7, 8], 1.0 };
    }

    private static double[] Invert3x3(double[] m)
    {
        double a = m[0], b = m[1], c = m[2];
        double d = m[3], e = m[4], f = m[5];
        double g = m[6], h = m[7], i = m[8];

        double c00 = e * i - f * h;
        double c01 = -(d * i - f * g);
        double c02 = d * h - e * g;
        double c10 = -(b * i - c * h);
        double c11 = a * i - c * g;
        double c12 = -(a * h - b * g);
        double c20 = b * f - c * e;
        double c21 = -(a * f - c * d);
        double c22 = a * e - b * d;

        double det = a * c00 + b * c01 + c * c02;
        if (Math.Abs(det) < 1e-12) det = Math.CopySign(1e-12, det);
        double inv = 1.0 / det;

        return new[]
        {
            c00 * inv, c10 * inv, c20 * inv,
            c01 * inv, c11 * inv, c21 * inv,
            c02 * inv, c12 * inv, c22 * inv
        };
    }
}
