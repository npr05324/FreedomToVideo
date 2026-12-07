using System.Buffers;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.AI;

namespace FreedomToVideo.Forensics;

/// <summary>
/// Shared pixel, geometry, and radix-2 FFT helpers used across all forensic modules.
/// </summary>
internal static class ForensicMathAndImage
{
    public static async Task<(byte[] Bgra, int Width, int Height, int Stride)> ExtractBgraAsync(
        BitmapSource source,
        CancellationToken ct = default)
    {
        BitmapSource frozen = await LicensePlateDetectorService.EnsureFrozenBgra32Async(source, ct).ConfigureAwait(false);
        int w = frozen.PixelWidth;
        int h = frozen.PixelHeight;
        int stride = w * 4;
        byte[] bgra = new byte[stride * h];
        frozen.CopyPixels(bgra, stride, 0);
        return (bgra, w, h, stride);
    }

    public static byte[] ExtractBgraSync(BitmapSource source, out int w, out int h, out int stride)
    {
        BitmapSource bgraBmp = EnsureFrozenBgra32Sync(source);
        w = bgraBmp.PixelWidth;
        h = bgraBmp.PixelHeight;
        stride = w * 4;
        byte[] bgra = new byte[stride * h];
        bgraBmp.CopyPixels(bgra, stride, 0);
        return bgra;
    }

    /// <summary>
    /// Ensures a frozen Bgra32 BitmapSource for lock-free CopyPixels without re-converting when already Bgra32.
    /// </summary>
    public static BitmapSource EnsureFrozenBgra32Sync(BitmapSource source)
    {
        BitmapSource bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        if (!bgra.IsFrozen && bgra.CanFreeze) bgra.Freeze();
        return bgra;
    }

    /// <summary>
    /// Rents a BGRA buffer from ArrayPool and copies full frame pixels. Caller must return the buffer to ArrayPool&lt;byte&gt;.Shared.
    /// </summary>
    public static byte[] RentBgraSync(BitmapSource source, out int w, out int h, out int stride, out int byteLength)
    {
        BitmapSource bgraBmp = EnsureFrozenBgra32Sync(source);
        w = bgraBmp.PixelWidth;
        h = bgraBmp.PixelHeight;
        stride = w * 4;
        byteLength = stride * h;
        byte[] buf = ArrayPool<byte>.Shared.Rent(byteLength);
        bgraBmp.CopyPixels(buf, stride, 0);
        return buf;
    }

    /// <summary>
    /// Copies only the clamped ROI rectangle directly from a BitmapSource (avoids copying multi-megabyte 4K frames).
    /// </summary>
    public static byte[] CopyRoiBgraSync(BitmapSource source, Int32Rect roi, out int rx, out int ry, out int cw, out int ch)
    {
        BitmapSource bgraBmp = EnsureFrozenBgra32Sync(source);
        int sw = bgraBmp.PixelWidth;
        int sh = bgraBmp.PixelHeight;
        rx = Math.Clamp(roi.X, 0, Math.Max(0, sw - 1));
        ry = Math.Clamp(roi.Y, 0, Math.Max(0, sh - 1));
        cw = Math.Clamp(roi.Width, 1, Math.Max(1, sw - rx));
        ch = Math.Clamp(roi.Height, 1, Math.Max(1, sh - ry));
        int stride = cw * 4;
        byte[] dst = new byte[stride * ch];
        bgraBmp.CopyPixels(new Int32Rect(rx, ry, cw, ch), dst, stride, 0);
        return dst;
    }

    public static BitmapSource CreateFrozenBitmap(byte[] bgra, int w, int h)
    {
        BitmapSource bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, w * 4);
        bmp.Freeze();
        return bmp;
    }

    public static byte[] CropBgra(byte[] src, int sw, int sh, int stride, Int32Rect roi, out int cw, out int ch)
    {
        int x = Math.Clamp(roi.X, 0, Math.Max(0, sw - 1));
        int y = Math.Clamp(roi.Y, 0, Math.Max(0, sh - 1));
        cw = Math.Clamp(roi.Width, 1, sw - x);
        ch = Math.Clamp(roi.Height, 1, sh - y);
        byte[] dst = new byte[cw * ch * 4];
        for (int row = 0; row < ch; row++)
            Buffer.BlockCopy(src, (y + row) * stride + x * 4, dst, row * cw * 4, cw * 4);
        return dst;
    }

    public static float[] ToLumaFloat(byte[] bgra, int w, int h)
    {
        float[] luma = new float[w * h];
        for (int i = 0, p = 0; p < luma.Length; p++, i += 4)
            luma[p] = (bgra[i + 2] * 0.299f + bgra[i + 1] * 0.587f + bgra[i] * 0.114f) / 255f;
        return luma;
    }

    public static void SampleBilinearBgra(byte[] src, int w, int h, int stride, double x, double y, byte[] dst, int dstOffset)
    {
        int x0 = Math.Clamp((int)Math.Floor(x), 0, w - 1);
        int y0 = Math.Clamp((int)Math.Floor(y), 0, h - 1);
        int x1 = Math.Clamp(x0 + 1, 0, w - 1);
        int y1 = Math.Clamp(y0 + 1, 0, h - 1);
        double wx = Math.Clamp(x - x0, 0.0, 1.0);
        double wy = Math.Clamp(y - y0, 0.0, 1.0);

        int i00 = y0 * stride + x0 * 4;
        int i10 = y0 * stride + x1 * 4;
        int i01 = y1 * stride + x0 * 4;
        int i11 = y1 * stride + x1 * 4;

        for (int c = 0; c < 3; c++)
        {
            double top = src[i00 + c] + (src[i10 + c] - src[i00 + c]) * wx;
            double bot = src[i01 + c] + (src[i11 + c] - src[i01 + c]) * wx;
            dst[dstOffset + c] = (byte)Math.Clamp((int)Math.Round(top + (bot - top) * wy), 0, 255);
        }
        dst[dstOffset + 3] = 255;
    }

    public static void RgbToHsv(byte r, byte g, byte b, out double hue, out double sat, out double val)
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

    public static int NextPowerOfTwo(int n)
    {
        int p = 1;
        while (p < n) p <<= 1;
        return p;
    }

    public static void Fft1D(Complex[] buffer, bool inverse)
    {
        int n = buffer.Length;
        if (n <= 1) return;

        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (buffer[i], buffer[j]) = (buffer[j], buffer[i]);
        }

        double sign = inverse ? 1.0 : -1.0;
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = sign * 2.0 * Math.PI / len;
            var wlen = new Complex(Math.Cos(ang), Math.Sin(ang));
            for (int i = 0; i < n; i += len)
            {
                Complex w = Complex.One;
                int half = len >> 1;
                for (int j = 0; j < half; j++)
                {
                    Complex u = buffer[i + j];
                    Complex v = buffer[i + j + half] * w;
                    buffer[i + j] = u + v;
                    buffer[i + j + half] = u - v;
                    w *= wlen;
                }
            }
        }

        if (inverse)
        {
            double invN = 1.0 / n;
            for (int i = 0; i < n; i++) buffer[i] *= invN;
        }
    }

    public static void Fft2D(Complex[] data, int width, int height, bool inverse)
    {
        var rowBuf = new Complex[width];
        for (int y = 0; y < height; y++)
        {
            int offset = y * width;
            Array.Copy(data, offset, rowBuf, 0, width);
            Fft1D(rowBuf, inverse);
            Array.Copy(rowBuf, 0, data, offset, width);
        }

        var colBuf = new Complex[height];
        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < height; y++) colBuf[y] = data[y * width + x];
            Fft1D(colBuf, inverse);
            for (int y = 0; y < height; y++) data[y * width + x] = colBuf[y];
        }
    }

    /// <summary>Computes normalized 1D frequency magnitude spectrum using Hann window.</summary>
    public static (double PeakHz, double BandPowerRatio) ComputeSignalBandFft(
        IReadOnlyList<double> samples,
        double sampleRateHz,
        double bandLowHz,
        double bandHighHz)
    {
        int n = samples.Count;
        if (n < 8 || sampleRateHz <= 0) return (0, 0);

        double mean = samples.Average();
        int fftLen = NextPowerOfTwo(Math.Max(64, n * 4)); // zero-pad for finer frequency resolution
        var buf = new Complex[fftLen];
        double energy = 0;

        for (int i = 0; i < n; i++)
        {
            double hann = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / Math.Max(1, n - 1)));
            double val = (samples[i] - mean) * hann;
            buf[i] = new Complex(val, 0);
            energy += val * val;
        }
        if (energy < 1e-9) return (0, 0);

        Fft1D(buf, inverse: false);

        double df = sampleRateHz / fftLen;
        int maxBin = fftLen / 2;
        double totalPower = 0;
        double bandPower = 0;
        double peakPower = 0;
        double peakHz = 0;

        for (int k = 1; k < maxBin; k++)
        {
            double freq = k * df;
            double mag2 = buf[k].Real * buf[k].Real + buf[k].Imaginary * buf[k].Imaginary;
            if (freq >= 0.3 && freq <= sampleRateHz * 0.45)
                totalPower += mag2;

            if (freq >= bandLowHz && freq <= bandHighHz)
            {
                bandPower += mag2;
                if (mag2 > peakPower)
                {
                    peakPower = mag2;
                    peakHz = freq;
                }
            }
        }

        double ratio = totalPower > 1e-12 ? bandPower / totalPower : 0;
        return (peakHz, ratio);
    }
}
