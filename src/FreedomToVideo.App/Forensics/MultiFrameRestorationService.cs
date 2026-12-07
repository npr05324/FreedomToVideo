using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Windows;
using System.Windows.Media.Imaging;
using FreedomToVideo.AI;

namespace FreedomToVideo.Forensics;

/// <summary>
/// Non-generative physical forensic restoration:
/// 1) Multi-frame subpixel phase-correlation alignment + shift-and-add/median fusion (padded-ROI streaming).
/// 2) Directional linear motion-blur deconvolution (Wiener FFT or Richardson-Lucy).
/// </summary>
public static class MultiFrameRestorationService
{
    public static async Task<MultiFrameStackResult> StackAlignedFramesAsync(
        IReadOnlyList<BitmapSource> frames,
        Int32Rect roi,
        bool useMedian = true,
        int upscaleFactor = 2,
        CancellationToken ct = default)
    {
        if (frames is null || frames.Count == 0)
            throw new ArgumentException("No frames supplied for stacking.", nameof(frames));

        var frozen = new BitmapSource[frames.Count];
        for (int i = 0; i < frames.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            frozen[i] = await LicensePlateDetectorService.EnsureFrozenBgra32Async(frames[i], ct).ConfigureAwait(false);
        }

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();

            BitmapSource refBmp = frozen[frozen.Length / 2];
            int frameW = refBmp.PixelWidth;
            int frameH = refBmp.PixelHeight;
            if (frameW < 8 || frameH < 8)
                throw new InvalidOperationException($"Frame too small for stacking ({frameW}x{frameH}).");

            int rx = Math.Clamp(roi.X, 0, Math.Max(0, frameW - 8));
            int ry = Math.Clamp(roi.Y, 0, Math.Max(0, frameH - 8));
            int rw = Math.Clamp(roi.Width, 8, Math.Max(8, frameW - rx));
            int rh = Math.Clamp(roi.Height, 8, Math.Max(8, frameH - ry));

            int scale = Math.Clamp(upscaleFactor, 1, 3);
            int outW = rw * scale;
            int outH = rh * scale;

            int pad = Math.Clamp((int)Math.Ceiling(Math.Max(rw, rh) * 0.4) + 8, 16, 128);
            int px0 = Math.Max(0, rx - pad);
            int py0 = Math.Max(0, ry - pad);
            int pw = Math.Min(frameW, rx + rw + pad) - px0;
            int ph = Math.Min(frameH, ry + rh + pad) - py0;
            var paddedRect = new Int32Rect(px0, py0, pw, ph);

            byte[] refPadded = ForensicMathAndImage.CopyRoiBgraSync(refBmp, paddedRect, out _, out _, out _, out _);
            int localRx = rx - px0;
            int localRy = ry - py0;
            byte[] refCrop = ForensicMathAndImage.CropBgra(refPadded, pw, ph, pw * 4, new Int32Rect(localRx, localRy, rw, rh), out _, out _);
            float[] refLuma = ForensicMathAndImage.ToLumaFloat(refCrop, rw, rh);

            var alignedCrops = new List<byte[]>(frozen.Length);
            double totalShift = 0;

            for (int i = 0; i < frozen.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                BitmapSource curBmp = frozen[i];
                if (curBmp.PixelWidth != frameW || curBmp.PixelHeight != frameH) continue;

                byte[] curPadded = (i == frozen.Length / 2)
                    ? refPadded
                    : ForensicMathAndImage.CopyRoiBgraSync(curBmp, paddedRect, out _, out _, out _, out _);
                byte[] curCrop = ForensicMathAndImage.CropBgra(curPadded, pw, ph, pw * 4, new Int32Rect(localRx, localRy, rw, rh), out _, out _);
                float[] curLuma = ForensicMathAndImage.ToLumaFloat(curCrop, rw, rh);

                var (dx, dy) = (i == frozen.Length / 2)
                    ? (0.0, 0.0)
                    : EstimateSubpixelShift(refLuma, curLuma, rw, rh);

                // Reject wild outlier shifts (> 35% of ROI dimension)
                if (Math.Abs(dx) > rw * 0.35 || Math.Abs(dy) > rh * 0.35)
                {
                    dx = 0;
                    dy = 0;
                }
                totalShift += Math.Sqrt(dx * dx + dy * dy);

                byte[] warped = new byte[outW * outH * 4];
                int pStride = pw * 4;
                for (int y = 0; y < outH; y++)
                {
                    double srcY = localRy + (y + 0.5) / scale - 0.5 - dy;
                    int dRow = y * outW * 4;
                    for (int x = 0; x < outW; x++)
                    {
                        double srcX = localRx + (x + 0.5) / scale - 0.5 - dx;
                        ForensicMathAndImage.SampleBilinearBgra(curPadded, pw, ph, pStride, srcX, srcY, warped, dRow + x * 4);
                    }
                }
                alignedCrops.Add(warped);
            }

            int count = alignedCrops.Count;
            byte[] fused = new byte[outW * outH * 4];
            if (useMedian && count >= 3)
            {
                byte[] chVals = new byte[count];
                for (int p = 0; p < outW * outH; p++)
                {
                    int pi = p * 4;
                    for (int c = 0; c < 3; c++)
                    {
                        for (int k = 0; k < count; k++) chVals[k] = alignedCrops[k][pi + c];
                        Array.Sort(chVals, 0, count);
                        fused[pi + c] = chVals[count / 2];
                    }
                    fused[pi + 3] = 255;
                }
            }
            else
            {
                for (int p = 0; p < outW * outH; p++)
                {
                    int pi = p * 4;
                    int s0 = 0, s1 = 0, s2 = 0;
                    for (int k = 0; k < count; k++)
                    {
                        s0 += alignedCrops[k][pi];
                        s1 += alignedCrops[k][pi + 1];
                        s2 += alignedCrops[k][pi + 2];
                    }
                    fused[pi] = (byte)(s0 / count);
                    fused[pi + 1] = (byte)(s1 / count);
                    fused[pi + 2] = (byte)(s2 / count);
                    fused[pi + 3] = 255;
                }
            }

            sw.Stop();
            BitmapSource resultBmp = ForensicMathAndImage.CreateFrozenBitmap(fused, outW, outH);
            return new MultiFrameStackResult
            {
                StackedBitmap = resultBmp,
                AlignedFrameCount = count,
                UsedMedian = useMedian && count >= 3,
                AverageShiftPx = count > 1 ? totalShift / (count - 1) : 0,
                ProcessingMs = sw.Elapsed.TotalMilliseconds
            };
        }, ct).ConfigureAwait(false);
    }

    public static BitmapSource ApplyMotionDeconvolution(BitmapSource source, MotionDeblurOptions options)
    {
        if (!options.Enabled || options.LengthPixels < 1.5)
            return source;

        byte[] bgra = ForensicMathAndImage.RentBgraSync(source, out int w, out int h, out int _, out _);
        try
        {
            double[] kernel = BuildLinearMotionPsf(options.LengthPixels, options.AngleDegrees, out int kSize);

            byte[] restored = options.UseWiener
                ? WienerDeconvolveBgra(bgra, w, h, kernel, kSize, Math.Clamp(options.NoiseToSignalRatio, 0.002, 0.25))
                : RichardsonLucyDeconvolveBgra(bgra, w, h, kernel, kSize, Math.Clamp(options.RichardsonLucyIterations, 3, 25));

            return ForensicMathAndImage.CreateFrozenBitmap(restored, w, h);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bgra);
        }
    }

    /// <summary>Phase correlation in FFT domain with quadratic peak refinement.</summary>
    internal static (double Dx, double Dy) EstimateSubpixelShift(float[] refLuma, float[] curLuma, int w, int h)
    {
        int fw = ForensicMathAndImage.NextPowerOfTwo(Math.Max(32, w));
        int fh = ForensicMathAndImage.NextPowerOfTwo(Math.Max(32, h));
        int len = fw * fh;

        var fRef = new Complex[len];
        var fCur = new Complex[len];

        for (int y = 0; y < h; y++)
        {
            double wy = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * y / Math.Max(1, h - 1)));
            for (int x = 0; x < w; x++)
            {
                double wx = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * x / Math.Max(1, w - 1)));
                double window = wx * wy;
                int sIdx = y * w + x;
                int dIdx = y * fw + x;
                fRef[dIdx] = new Complex(refLuma[sIdx] * window, 0);
                fCur[dIdx] = new Complex(curLuma[sIdx] * window, 0);
            }
        }

        ForensicMathAndImage.Fft2D(fRef, fw, fh, inverse: false);
        ForensicMathAndImage.Fft2D(fCur, fw, fh, inverse: false);

        var cross = new Complex[len];
        for (int i = 0; i < len; i++)
        {
            Complex prod = fRef[i] * Complex.Conjugate(fCur[i]);
            double mag = prod.Magnitude + 1e-8;
            cross[i] = prod / mag;
        }

        ForensicMathAndImage.Fft2D(cross, fw, fh, inverse: true);

        int bestX = 0, bestY = 0;
        double bestVal = double.MinValue;
        for (int y = 0; y < fh; y++)
        {
            for (int x = 0; x < fw; x++)
            {
                double val = cross[y * fw + x].Real;
                if (val > bestVal)
                {
                    bestVal = val;
                    bestX = x;
                    bestY = y;
                }
            }
        }

        // Quadratic subpixel peak interpolation
        double vL = cross[bestY * fw + ((bestX - 1 + fw) % fw)].Real;
        double vR = cross[bestY * fw + ((bestX + 1) % fw)].Real;
        double vU = cross[((bestY - 1 + fh) % fh) * fw + bestX].Real;
        double vD = cross[((bestY + 1) % fh) * fw + bestX].Real;

        double subX = 0.5 * (vL - vR) / (vL - 2 * bestVal + vR + (Math.Abs(vL - 2 * bestVal + vR) < 1e-9 ? 1.0 : 0.0));
        double subY = 0.5 * (vU - vD) / (vU - 2 * bestVal + vD + (Math.Abs(vU - 2 * bestVal + vD) < 1e-9 ? 1.0 : 0.0));
        subX = Math.Clamp(subX, -0.5, 0.5);
        subY = Math.Clamp(subY, -0.5, 0.5);

        double shiftX = bestX + subX;
        double shiftY = bestY + subY;
        if (shiftX > fw * 0.5) shiftX -= fw;
        if (shiftY > fh * 0.5) shiftY -= fh;
        return (shiftX, shiftY);
    }

    private static double[] BuildLinearMotionPsf(double length, double angleDegrees, out int kSize)
    {
        int len = Math.Clamp((int)Math.Ceiling(length), 3, 25);
        kSize = (len % 2 == 0) ? len + 1 : len;
        double[] kernel = new double[kSize * kSize];

        double rad = angleDegrees * Math.PI / 180.0;
        double dx = Math.Cos(rad);
        double dy = Math.Sin(rad);
        double half = (kSize - 1) * 0.5;
        double halfLen = length * 0.5;
        int steps = kSize * 4;
        double sum = 0;

        for (int s = 0; s <= steps; s++)
        {
            double t = -halfLen + (length * s) / steps;
            int px = Math.Clamp((int)Math.Round(half + dx * t), 0, kSize - 1);
            int py = Math.Clamp((int)Math.Round(half + dy * t), 0, kSize - 1);
            kernel[py * kSize + px] += 1.0;
            sum += 1.0;
        }

        if (sum > 0)
            for (int i = 0; i < kernel.Length; i++) kernel[i] /= sum;
        else
            kernel[(kSize / 2) * kSize + (kSize / 2)] = 1.0;

        return kernel;
    }

    private static byte[] WienerDeconvolveBgra(byte[] bgra, int w, int h, double[] kernel, int kSize, double nsr)
    {
        int fw = ForensicMathAndImage.NextPowerOfTwo(w + kSize);
        int fh = ForensicMathAndImage.NextPowerOfTwo(h + kSize);
        int len = fw * fh;

        var hFft = new Complex[len];
        int halfK = kSize / 2;
        for (int ky = 0; ky < kSize; ky++)
        {
            int dstY = (ky - halfK + fh) % fh;
            for (int kx = 0; kx < kSize; kx++)
            {
                int dstX = (kx - halfK + fw) % fw;
                hFft[dstY * fw + dstX] = new Complex(kernel[ky * kSize + kx], 0);
            }
        }
        ForensicMathAndImage.Fft2D(hFft, fw, fh, inverse: false);

        var wienerFilter = new Complex[len];
        for (int i = 0; i < len; i++)
        {
            double mag2 = hFft[i].Real * hFft[i].Real + hFft[i].Imaginary * hFft[i].Imaginary;
            wienerFilter[i] = Complex.Conjugate(hFft[i]) / (mag2 + nsr);
        }

        byte[] dst = new byte[w * h * 4];
        var chFft = new Complex[len];
        for (int c = 0; c < 3; c++)
        {
            Array.Clear(chFft, 0, len);
            for (int y = 0; y < fh; y++)
            {
                int sy = Math.Clamp(y, 0, h - 1);
                for (int x = 0; x < fw; x++)
                {
                    int sx = Math.Clamp(x, 0, w - 1);
                    chFft[y * fw + x] = new Complex(bgra[(sy * w + sx) * 4 + c] / 255.0, 0);
                }
            }

            ForensicMathAndImage.Fft2D(chFft, fw, fh, inverse: false);
            for (int i = 0; i < len; i++) chFft[i] *= wienerFilter[i];
            ForensicMathAndImage.Fft2D(chFft, fw, fh, inverse: true);

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    double val = chFft[y * fw + x].Real;
                    dst[(y * w + x) * 4 + c] = (byte)Math.Clamp((int)Math.Round(val * 255.0), 0, 255);
                }
            }
        }

        for (int p = 3; p < dst.Length; p += 4) dst[p] = 255;
        return dst;
    }

    private static byte[] RichardsonLucyDeconvolveBgra(byte[] bgra, int w, int h, double[] kernel, int kSize, int iterations)
    {
        byte[] dst = new byte[w * h * 4];
        double[] img = new double[w * h];
        double[] est = new double[w * h];
        double[] reblur = new double[w * h];
        double[] ratio = new double[w * h];
        double[] corr = new double[w * h];

        double[] flippedKernel = (double[])kernel.Clone();
        Array.Reverse(flippedKernel);

        for (int c = 0; c < 3; c++)
        {
            for (int p = 0; p < w * h; p++)
            {
                double v = Math.Max(1e-4, bgra[p * 4 + c] / 255.0);
                img[p] = v;
                est[p] = v;
            }

            for (int it = 0; it < iterations; it++)
            {
                Convolve(est, reblur, w, h, kernel, kSize);
                for (int p = 0; p < w * h; p++)
                    ratio[p] = img[p] / Math.Max(1e-4, reblur[p]);
                Convolve(ratio, corr, w, h, flippedKernel, kSize);
                for (int p = 0; p < w * h; p++)
                    est[p] = Math.Clamp(est[p] * corr[p], 0.0, 1.0);
            }

            for (int p = 0; p < w * h; p++)
                dst[p * 4 + c] = (byte)Math.Clamp((int)Math.Round(est[p] * 255.0), 0, 255);
        }

        for (int p = 3; p < dst.Length; p += 4) dst[p] = 255;
        return dst;
    }

    private static void Convolve(double[] src, double[] dst, int w, int h, double[] kernel, int kSize)
    {
        int half = kSize / 2;
        for (int y = 0; y < h; y++)
        {
            int yBase = y * w;
            for (int x = 0; x < w; x++)
            {
                double sum = 0;
                for (int ky = 0; ky < kSize; ky++)
                {
                    int sy = Math.Clamp(y + ky - half, 0, h - 1);
                    int sRow = sy * w;
                    int kRow = ky * kSize;
                    for (int kx = 0; kx < kSize; kx++)
                    {
                        int sx = Math.Clamp(x + kx - half, 0, w - 1);
                        sum += src[sRow + sx] * kernel[kRow + kx];
                    }
                }
                dst[yBase + x] = sum;
            }
        }
    }
}
