using System.Windows;
using FreedomToVideo.Engines;
using FreedomToVideo.Services;

namespace FreedomToVideo.ViewModels;

/// <summary>One live tile in the multi-channel grid (embedded track or paired external video file).</summary>
public sealed class ChannelView : ObservableObject, IDisposable
{
    private bool _isActive;
    private double _zoom = 1.0;
    private long _timeOffsetMs;
    private bool _disposed;

    public ChannelView(
        int index,
        VideoTrackInfo track,
        IMediaPlayerEngine engine,
        bool ownsEngine,
        string sourcePath = "",
        bool isExternalFile = false,
        long timeOffsetMs = 0)
    {
        Index = index;
        Track = track;
        Engine = engine;
        OwnsEngine = ownsEngine;
        SourcePath = sourcePath ?? string.Empty;
        IsExternalFile = isExternalFile;
        _timeOffsetMs = Math.Clamp(timeOffsetMs, -30000, 30000);
    }

    public int Index { get; }
    public VideoTrackInfo Track { get; }
    public IMediaPlayerEngine Engine { get; }
    public bool OwnsEngine { get; }
    public string SourcePath { get; }
    public bool IsExternalFile { get; }
    public UIElement Surface => Engine.VideoSurface;
    public string Title => Track.DisplayName;
    public string ShortTitle
    {
        get
        {
            string title = Track.DisplayName?.Trim() ?? string.Empty;
            int parenthesis = title.IndexOf('(');
            return parenthesis > 0 ? title[..parenthesis].Trim() : title;
        }
    }
    public string Badge => $"CH {Index + 1}";

    public long TimeOffsetMs
    {
        get => _timeOffsetMs;
        set
        {
            long clamped = Math.Clamp(value, -30000, 30000);
            if (!Set(ref _timeOffsetMs, clamped)) return;
            OnPropertyChanged(nameof(OffsetLabel));
        }
    }

    public string OffsetLabel => _timeOffsetMs == 0
        ? "0ms"
        : (_timeOffsetMs > 0 ? $"+{_timeOffsetMs}ms" : $"{_timeOffsetMs}ms");

    public bool IsActive
    {
        get => _isActive;
        set => Set(ref _isActive, value);
    }

    /// <summary>Mouse-wheel zoom of this tile (1 = whole picture); pushed from the tile's zoom container.</summary>
    public double Zoom
    {
        get => _zoom;
        set
        {
            if (!Set(ref _zoom, value)) return;
            OnPropertyChanged(nameof(IsZoomed));
            OnPropertyChanged(nameof(ZoomText));
        }
    }

    public bool IsZoomed => _zoom > 1.0001;
    public string ZoomText => $"{_zoom * 100:0}%";

    public string HardwareInfo => Engine.HardwareAccelerationInfo;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (OwnsEngine)
        {
            try { Engine.Dispose(); } catch (Exception ex) { AppLog.Warn("Channel dispose failed: " + ex.Message); }
        }
    }
}
