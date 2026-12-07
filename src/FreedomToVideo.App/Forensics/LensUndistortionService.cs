using System.Buffers;
using System.Windows;
using System.Windows.Media.Imaging;

namespace FreedomToVideo.Forensics;

/// <summary>
/// Brown-Conrady radial lens distortion correction for wide-angle dashcam frames and pixel coordinates.
/// Pure mathematical inverse mapping with bilinear resampling.
/// </summary>
public static class LensUndistortionService
{
    public static BitmapSource UndistortBitmap(BitmapSource source, LensDistortionParams distortion)
    {
        if (distortion.IsNeutral) return source;

        byte[] src = ForensicMathAndImage.RentBgraSync(source, out int w, out int h, out int stride, out _);
        try
        {
            byte[] dst = UndistortBgra(src, w, h, stride, distortion);
            return ForensicMathAndImage.CreateFrozenBitmap(dst, w, h);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(src);
        }
    }

    public static byte[] UndistortBgra(byte[] src, int w, int h, int stride, LensDistortionParams distortion)
    {
        if (distortion.IsNeutral) return (byte[])src.Clone();

        byte[] dst = new byte[w * h * 4];
        double cx = (w - 1) * 0.5;
        double cy = (h - 1) * 0.5;
        double radiusNorm = Math.Max(1.0, Math.Sqrt(cx * cx + cy * cy));
        double k1 = distortion.K1;
        double k2 = distortion.K2;

        for (int y = 0; y < h; y++)
        {
            double ny = (y - cy) / radiusNorm;
            int rowOffset = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                double nx = (x - cx) / radiusNorm;
                double r2 = nx * nx + ny * ny;
                double factor = 1.0 + k1 * r2 + k2 * r2 * r2;
                double sx = cx + nx * factor * radiusNorm;
                double sy = cy + ny * factor * radiusNorm;

                int di = rowOffset + x * 4;
                if (sx >= 0 && sx < w - 1 && sy >= 0 && sy < h - 1)
                {
                    ForensicMathAndImage.SampleBilinearBgra(src, w, h, stride, sx, sy, dst, di);
                }
                else
                {
                    dst[di] = 0;
                    dst[di + 1] = 0;
                    dst[di + 2] = 0;
                    dst[di + 3] = 255;
                }
            }
        }
        return dst;
    }

    /// <summary>Maps an observed pixel coordinate in the raw distorted frame to the undistorted frame coordinate.</summary>
    public static Point MapDistortedToUndistorted(Point rawPoint, int width, int height, LensDistortionParams distortion)
    {
        if (distortion.IsNeutral) return rawPoint;

        double cx = (width - 1) * 0.5;
        double cy = (height - 1) * 0.5;
        double radiusNorm = Math.Max(1.0, Math.Sqrt(cx * cx + cy * cy));
        double xd = (rawPoint.X - cx) / radiusNorm;
        double yd = (rawPoint.Y - cy) / radiusNorm;

        // Newton-like fixed-point iterations to invert r_d = r_u * (1 + k1*r_u^2 + k2*r_u^4)
        double xu = xd;
        double yu = yd;
        for (int iter = 0; iter < 6; iter++)
        {
            double r2 = xu * xu + yu * yu;
            double radial = 1.0 + distortion.K1 * r2 + distortion.K2 * r2 * r2;
            if (Math.Abs(radial) < 0.1) break;
            xu = xd / radial;
            yu = yd / radial;
        }
        return new Point(cx + xu * radiusNorm, cy + yu * radiusNorm);
    }
}
