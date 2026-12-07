namespace FreedomToVideo.Models;

public enum CaptureImageFormat
{
    Png,
    Jpeg,
    Bmp
}

public enum CaptureMode
{
    FullFrame,
    ZoomedRegion,
    Both
}

public enum MultiChannelCaptureScope
{
    ActiveChannelOnly,
    CompositeGrid,
    AllChannelsSeparate
}

public static class CaptureFormatExtensions
{
    public static string ToExtension(this CaptureImageFormat format) => format switch
    {
        CaptureImageFormat.Png => ".png",
        CaptureImageFormat.Jpeg => ".jpg",
        CaptureImageFormat.Bmp => ".bmp",
        _ => ".png"
    };

    public static string ToDisplayName(this CaptureImageFormat format) => format switch
    {
        CaptureImageFormat.Png => "PNG",
        CaptureImageFormat.Jpeg => "JPG",
        CaptureImageFormat.Bmp => "BMP",
        _ => "PNG"
    };

    public static CaptureImageFormat FromExtension(string? extension) => extension?.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => CaptureImageFormat.Jpeg,
        ".bmp" => CaptureImageFormat.Bmp,
        _ => CaptureImageFormat.Png
    };
}
