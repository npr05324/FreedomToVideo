namespace FreedomToVideo.Forensics;

/// <summary>Body colour of a detected vehicle, for object search ("빨간 트럭", "white car").</summary>
public enum VehicleColor : byte
{
    Unknown = 0,
    White,
    Black,
    Gray,
    Red,
    Blue,
    Yellow,
    Green,
    Orange
}

/// <summary>
/// Cheap colour vote over the central part of a vehicle box (windows, wheels and road at the edges are skipped).
/// Each sampled pixel votes for an achromatic (white/gray/black by brightness) or hue class; the most voted wins.
/// Samples at most ~400 pixels per box, so it adds microseconds per vehicle.
/// </summary>
internal static class VehicleColorClassifier
{
    public static VehicleColor Classify(byte[] bgra, int w, int h, int bx, int by, int bw, int bh)
    {
        // Central body band: skip 20% at the sides, the top 35% (windscreen/roof glare) and the bottom 15% (wheels/road).
        int x0 = Math.Clamp(bx + bw / 5, 0, w - 1), x1 = Math.Clamp(bx + bw * 4 / 5, x0 + 1, w);
        int y0 = Math.Clamp(by + bh * 35 / 100, 0, h - 1), y1 = Math.Clamp(by + bh * 85 / 100, y0 + 1, h);
        if (x1 - x0 < 4 || y1 - y0 < 3) return VehicleColor.Unknown;
        int stepX = Math.Max(1, (x1 - x0) / 20), stepY = Math.Max(1, (y1 - y0) / 20);
        Span<int> votes = stackalloc int[9];
        int total = 0;
        for (int y = y0; y < y1; y += stepY)
        {
            int row = y * w * 4;
            for (int x = x0; x < x1; x += stepX)
            {
                int i = row + x * 4;
                if (i + 2 >= bgra.Length) continue;
                votes[(int)PixelClass(bgra[i + 2], bgra[i + 1], bgra[i])]++;
                total++;
            }
        }
        if (total < 12) return VehicleColor.Unknown;
        // Chromatic colours are rarer and diluted by shadows/reflections: count them double.
        int best = 0, bestScore = 0;
        for (int c = 1; c < 9; c++)
        {
            int score = votes[c] * ((VehicleColor)c is VehicleColor.White or VehicleColor.Black or VehicleColor.Gray ? 1 : 2);
            if (score > bestScore) { bestScore = score; best = c; }
        }
        return bestScore * 4 >= total ? (VehicleColor)best : VehicleColor.Unknown;
    }

    internal static VehicleColor PixelClass(byte r, byte g, byte b)
    {
        int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        int chroma = max - min;
        if (max < 55) return VehicleColor.Black;
        if (chroma < 28 || chroma * 100 < max * 18)
            return max >= 175 ? VehicleColor.White : max < 80 ? VehicleColor.Black : VehicleColor.Gray;
        double hue;
        if (max == r) hue = 60.0 * (g - b) / chroma;
        else if (max == g) hue = 60.0 * (b - r) / chroma + 120;
        else hue = 60.0 * (r - g) / chroma + 240;
        if (hue < 0) hue += 360;
        return hue switch
        {
            < 15 or >= 330 => VehicleColor.Red,
            < 40 => VehicleColor.Orange,
            < 70 => VehicleColor.Yellow,
            < 165 => VehicleColor.Green,
            < 260 => VehicleColor.Blue,
            _ => VehicleColor.Red   // magenta/purple paint reads as red-ish on dashcams
        };
    }
}
