using FreedomToVideo.Services;

namespace FreedomToVideo.Models;

/// <summary>Forensic timeline marker stored in local sidecar JSON without touching source media.</summary>
public sealed class TimelineBookmark : ObservableObject
{
    private string _note = string.Empty;
    private string _label = string.Empty;

    public Guid Id { get; init; } = Guid.NewGuid();
    public long PositionMs { get; init; }
    public long FrameNumber { get; init; }
    public string ChannelTitle { get; init; } = string.Empty;
    public int ChannelIndex { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.Now;

    public string Label
    {
        get => _label;
        set => Set(ref _label, value ?? string.Empty);
    }

    public string Note
    {
        get => _note;
        set => Set(ref _note, value ?? string.Empty);
    }

    public string TimeText
    {
        get
        {
            var ts = TimeSpan.FromMilliseconds(Math.Max(0, PositionMs));
            return $"{(long)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds:000}";
        }
    }

    public string SummaryLine => string.IsNullOrWhiteSpace(Note)
        ? $"{TimeText} · F{FrameNumber:N0}"
        : $"{TimeText} · F{FrameNumber:N0} · {Note}";
}
