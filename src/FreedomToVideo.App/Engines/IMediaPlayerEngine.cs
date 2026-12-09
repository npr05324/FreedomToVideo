using System.Windows;
using System.Windows.Media.Imaging;
using FreedomToVideo.Models;

namespace FreedomToVideo.Engines;

public enum EngineKind
{
    Auto,
    Precision,
    Compatibility
}

public sealed class VideoTrackInfo
{
    public int Id { get; init; }
    public int Ordinal { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Codec { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    public double Fps { get; init; }
    public long TotalFrames { get; init; }
    public bool IsDefault { get; init; }

    public string DisplayName
    {
        get
        {
            string name = string.IsNullOrWhiteSpace(Title) ? $"Track {Ordinal + 1}" : Title;
            if (Width > 0 && Height > 0) return $"{name} ({Width}×{Height})";
            return name;
        }
    }
}

public sealed class EngineErrorEventArgs : EventArgs
{
    public EngineErrorEventArgs(string message, Exception? exception = null)
    {
        Message = message;
        Exception = exception;
    }

    public string Message { get; }
    public Exception? Exception { get; }
}

public sealed class EngineStateChangedEventArgs : EventArgs
{
    public bool IsPlaying { get; init; }
    public long PositionMs { get; init; }
    public long DurationMs { get; init; }
}

/// <summary>
/// Common contract for both playback engines. The UI and business logic never depend on
/// FlyleafLib or LibVLCSharp types directly.
/// </summary>
public interface IMediaPlayerEngine : IDisposable
{
    EngineKind Kind { get; }
    string DisplayName { get; }
    string DisplayNameKey { get; }

    /// <summary>The WPF element that renders the video. It is added to the visual tree by the shell.</summary>
    UIElement VideoSurface { get; }

    bool IsOpen { get; }
    bool IsPlaying { get; }
    long PositionMs { get; }
    long DurationMs { get; }
    double Fps { get; }
    long TotalFrames { get; }
    long CurrentFrame { get; }
    bool IsCurrentFrameKeyframe { get; }
    int SelectedTrackId { get; }
    IReadOnlyList<VideoTrackInfo> VideoTracks { get; }
    double PlaybackRate { get; }
    int Volume { get; }
    ColorAdjustments ColorAdjustments { get; }
    int RotationDegrees { get; }
    bool FlipHorizontal { get; }
    bool FlipVertical { get; }
    string HardwareAccelerationInfo { get; }

    /// <summary>True when zoom/pan is performed by the engine renderer (native surface), false for WPF-rendered surfaces.</summary>
    bool SupportsWpfZoom { get; }

    event EventHandler? StateChanged;
    event EventHandler? TransformChanged;
    event EventHandler<EngineErrorEventArgs>? ErrorOccurred;

    Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default);
    void Play();
    void Pause();
    void Stop();
    void StepForwardFrame();
    void StepBackwardFrame();
    void SeekKeyframe(bool forward);
    void SeekRelativeSeconds(int seconds);
    void SeekToMs(long milliseconds);
    void SetPlaybackRate(double rate);
    void SelectVideoTrack(int trackId);
    Task<bool> TrySelectVideoTrackAsync(int trackId);
    void SetVolume(int volume);
    void SetColorAdjustments(ColorAdjustments adjustments);
    void SetVideoTransform(int rotationDegrees, bool flipHorizontal, bool flipVertical);
    void ResetVideoTransform();

    /// <summary>Zoom factor where 1.0 is 100%. centerX/centerY are normalised (0..1) in the video viewport.</summary>
    void SetZoom(double zoom, double centerX, double centerY);
    void PanBy(double deltaX, double deltaY);
    void ResetZoom();

    void SetKeyframes(IReadOnlyList<double> keyframeSeconds);
    Task<BitmapSource?> GrabFrameAsync(CancellationToken cancellationToken = default);
    Task<BitmapSource?> CaptureBitmapAsync(bool captureZoomedRegion, string? infoBarText = null,
        CancellationToken cancellationToken = default, ColorAdjustments? adjustments = null);
    Task<string> CaptureFrameAsync(string outputDir, CaptureImageFormat format, bool captureZoomedRegion,
        string? infoBarText = null, ColorAdjustments? adjustments = null);
}
