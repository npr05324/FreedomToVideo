namespace FreedomToVideo.Models;

/// <summary>
/// Real-time colour adjustments. Brightness/Contrast/Saturation/Hue use a -100..100 scale
/// (0 = neutral). Gamma is a percentage (100 = neutral, 10..300).
/// </summary>
public sealed class ColorAdjustments
{
    public double Brightness { get; set; }
    public double Contrast { get; set; }
    public double Saturation { get; set; }
    public double Hue { get; set; }
    public double Gamma { get; set; } = 100;

    public bool IsDefault =>
        Math.Abs(Brightness) < 0.01 &&
        Math.Abs(Contrast) < 0.01 &&
        Math.Abs(Saturation) < 0.01 &&
        Math.Abs(Hue) < 0.01 &&
        Math.Abs(Gamma - 100) < 0.01;

    public ColorAdjustments Clone() => new()
    {
        Brightness = Brightness,
        Contrast = Contrast,
        Saturation = Saturation,
        Hue = Hue,
        Gamma = Gamma
    };

    public ColorAdjustments ForOutput(bool supportsGamma)
    {
        ColorAdjustments copy = Clone();
        if (!supportsGamma) copy.Gamma = 100;
        return copy;
    }

    public string ToFfmpegFilter()
    {
        if (IsDefault) return string.Empty;
        return FormattableString.Invariant(
            $"format=yuv444p,eq=brightness={Brightness / 200:0.####}:contrast={1 + Contrast / 100:0.####}:saturation={1 + Saturation / 100:0.####}:gamma={Gamma / 100:0.####},hue=h={Hue:0.####}");
    }

    public void ApplyToBgra(byte[] pixels, int width, int height, int stride, int left = 0, int top = 0)
    {
        if (IsDefault) return;

        double contrast = 1 + Contrast / 100;
        double brightness = Brightness / 200;
        double saturation = 1 + Saturation / 100;
        double radians = Hue * Math.PI / 180;
        double cos = Math.Cos(radians) * saturation;
        double sin = Math.Sin(radians) * saturation;
        double gamma = 100 / Gamma;
        const int shift = 12;
        const int scale = 1 << shift;
        int blueBlue = Fixed(cos);
        int blueRed = Fixed(-1.772 / 1.402 * sin);
        int greenBlue = Fixed((-0.344136 * cos - 0.714136 * sin) / 1.772);
        int greenRed = Fixed((0.344136 * sin - 0.714136 * cos) / 1.402);
        int redBlue = Fixed(1.402 / 1.772 * sin);
        int redRed = Fixed(cos);
        Span<int> lumaTable = stackalloc int[256];
        for (int i = 0; i < lumaTable.Length; i++)
            lumaTable[i] = Fixed(Math.Pow(Math.Clamp((i / 255d - 0.5) * contrast + 0.5 + brightness, 0, 1), gamma) * 255);

        for (int y = top; y < top + height; y++)
        {
            int start = y * stride + left * 4;
            int end = start + width * 4;
            for (int i = start; i < end; i += 4)
            {
                int blue = pixels[i];
                int green = pixels[i + 1];
                int red = pixels[i + 2];
                int yValue = (77 * red + 150 * green + 29 * blue + 128) >> 8;
                int blueChroma = blue - yValue;
                int redChroma = red - yValue;
                int luma = lumaTable[yValue];
                pixels[i] = Clamp(luma + blueBlue * blueChroma + blueRed * redChroma);
                pixels[i + 1] = Clamp(luma + greenBlue * blueChroma + greenRed * redChroma);
                pixels[i + 2] = Clamp(luma + redBlue * blueChroma + redRed * redChroma);
            }
        }

        static int Fixed(double value) => (int)Math.Round(value * scale);
        static byte Clamp(int value) => (byte)Math.Clamp((value + scale / 2) >> shift, 0, 255);
    }

    public void Reset()
    {
        Brightness = 0;
        Contrast = 0;
        Saturation = 0;
        Hue = 0;
        Gamma = 100;
    }
}
