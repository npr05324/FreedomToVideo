using System.IO;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.ViewModels;

/// <summary>
/// Hands-free "AI review points": after a file opens, the whole video is scanned in the background
/// and suspected traffic-law moments are shown on their own timeline track. Clicking one selects
/// its A-B range so the forensic workbench (Ctrl+F) opens already set up for it.
/// </summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _autoViolationCts;
    private IReadOnlyList<AutoViolationEvent> _autoViolationEvents = Array.Empty<AutoViolationEvent>();
    private double _autoViolationProgress = -1;
    private string _autoViolationNote = string.Empty;
    private bool _autoViolationReady;
    internal string? AutoViolationChannelBadge { get; private set; }
    private AutoViolationEvent? _selectedAutoViolation;

    public AutoViolationEvent? SelectedAutoViolation
    {
        get => _selectedAutoViolation;
        set
        {
            if (value is not null && !AutoViolationEvents.Contains(value)) return;
            if (!Set(ref _selectedAutoViolation, value)) return;
            OnPropertyChanged(nameof(HasSelectedAutoViolation));
            OnPropertyChanged(nameof(SelectedAutoViolationSpeedText));
            if (value is not null && HasMedia && !IsBusy) SeekToTimelineMs(value.AnchorMs);
        }
    }

    public bool HasSelectedAutoViolation => SelectedAutoViolation is not null;
    public string SelectedAutoViolationSpeedText => SelectedAutoViolation is { } review && IsSpeedReview(review)
        ? SpeedEvidenceFor(review) : string.Empty;
    public string AutoReviewStatusText
    {
        get
        {
            string localStatus = IsAutoViolationScanning ? $"분석 중 · {AutoViolationProgress:P0}"
                : !string.IsNullOrEmpty(_autoViolationNote) ? _autoViolationNote == "없음" ? "후보 없음" : _autoViolationNote
                : _autoViolationEvents.Count > 0 ? $"후보 {_autoViolationEvents.Count}건" : "분석 대기";
            return AutoViolationChannelBadge is { } badge ? $"{badge} · {localStatus}" : localStatus;
        }
    }

    /// <summary>Review points of the current file, ordered by time.</summary>
    public IReadOnlyList<AutoViolationEvent> AutoViolationEvents
    {
        get => _autoViolationEvents;
        private set
        {
            if (Set(ref _autoViolationEvents, value))
            {
                SelectedAutoViolation = null;
                OnPropertyChanged(nameof(AutoViolationStatusText));
                OnPropertyChanged(nameof(AutoReviewStatusText));
            }
        }
    }

    private IReadOnlyList<SpeedSample> _autoSpeedSamples = Array.Empty<SpeedSample>();

    /// <summary>Dashcam on-screen speed read by the scan (empty when the video shows none).</summary>
    public IReadOnlyList<SpeedSample> AutoSpeedSamples
    {
        get => _autoSpeedSamples;
        private set
        {
            if (Set(ref _autoSpeedSamples, value)) OnPropertyChanged(nameof(SelectedAutoViolationSpeedText));
        }
    }

    public bool IsAutoViolationScanning => _autoViolationProgress >= 0;

    /// <summary>0..1 while the scan runs, otherwise negative.</summary>
    public double AutoViolationProgress => _autoViolationProgress;

    /// <summary>Short text for the AI track header: "분석 42%", "3건", "없음".</summary>
    public string AutoViolationStatusText
    {
        get
        {
            string status = IsAutoViolationScanning ? string.Empty
                : !string.IsNullOrEmpty(_autoViolationNote) ? _autoViolationNote
                : _autoViolationEvents.Count > 0 ? $"{_autoViolationEvents.Count}건" : string.Empty;
            return AutoViolationChannelBadge is not { } badge ? status
                : status.Length == 0 ? badge : $"{badge} · {status}";
        }
    }

    private void SetAutoViolationProgress(double value, string note = "")
    {
        _autoViolationProgress = value;
        _autoViolationNote = note;
        OnPropertyChanged(nameof(IsAutoViolationScanning));
        OnPropertyChanged(nameof(AutoViolationProgress));
        OnPropertyChanged(nameof(AutoViolationStatusText));
        OnPropertyChanged(nameof(AutoReviewStatusText));
    }

    private void ResetAutoViolationScan()
    {
        _autoViolationReady = false;
        AutoViolationChannelBadge = null;
        CancelAndDispose(ref _autoViolationCts);
        AutoViolationEvents = Array.Empty<AutoViolationEvent>();
        AutoSpeedSamples = Array.Empty<SpeedSample>();
        SetAutoViolationProgress(-1);
    }

    private async Task StartAutoViolationScanAsync()
    {
        _autoViolationCts = ReplaceCts(ref _autoViolationCts);
        CancellationToken ct = _autoViolationCts.Token;
        ChannelView? channel = ActiveChannel;
        bool external = channel?.IsExternalFile == true;
        string path = string.IsNullOrWhiteSpace(channel?.SourcePath) ? _playbackPath : channel.SourcePath;
        var track = Channels.Count > 1 ? channel?.Track : SelectedVideoTrack ?? channel?.Track;
        int ordinal = external
            ? channel!.Engine.VideoTracks.FirstOrDefault(t => t.Id == channel.Engine.SelectedTrackId)?.Ordinal ?? 0
            : track?.Ordinal ?? 0;
        var stream = external ? null : MetadataValue?.VideoStreams.ElementAtOrDefault(ordinal);
        long timelineDuration = DurationMs;
        long durationMs = stream is { DurationMs: > 0 } ? stream.DurationMs
            : channel?.Engine.DurationMs is > 0 and var channelDuration ? channelDuration : timelineDuration;
        long offset = channel?.TimeOffsetMs ?? 0;
        _ = LoadTimelineThumbnailsAsync(path, timelineDuration, ordinal, offset);
        AutoViolationChannelBadge = Channels.Count > 1 || VideoTracks.Count > 1 ? channel?.Badge ?? $"CH {ordinal + 1}" : null;
        AutoViolationEvents = Array.Empty<AutoViolationEvent>();
        AutoSpeedSamples = Array.Empty<SpeedSample>();
        if (string.IsNullOrWhiteSpace(path) || durationMs < 2000)
        {
            SetAutoViolationProgress(-1, "분석할 수 있는 영상 구간이 없습니다");
            return;
        }
        SetAutoViolationProgress(0);
        try
        {
            // Let playback, thumbnails and the sound scan start first.
            await Task.Delay(2500, ct).ConfigureAwait(true);
            double lastShown = 0;
            var progress = new Progress<double>(p =>
            {
                if (ct.IsCancellationRequested || p - lastShown < 0.01) return;
                lastShown = p;
                SetAutoViolationProgress(p);
            });

            AutoViolationScanResult result = await Task.Run(() => AutoViolationScanService.ScanAsync(
                path, durationMs, stream?.Width ?? track?.Width ?? 0, stream?.Height ?? track?.Height ?? 0,
                new AutoViolationScanOptions
                {
                    VideoStreamOrdinal = ordinal,
                    LoudEventsProvider = external
                        ? async token => (await AudioLoudnessAnalyzer.AnalyzeAsync(path, token).ConfigureAwait(false)).Events
                        : WaitForLoudEventsAsync,
                    SourceFps = stream is null ? track?.Fps ?? 0 : stream.AverageFps > 0 ? stream.AverageFps : stream.Fps
                },
                progress, ct), ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested) return;

            AutoViolationEvents = result.Events.Where(e => e.EndMs >= offset && e.StartMs <= timelineDuration + offset)
                .Select(e =>
                {
                    e.StartMs = Math.Clamp(e.StartMs - offset, 0, timelineDuration);
                    e.EndMs = Math.Clamp(e.EndMs - offset, e.StartMs, timelineDuration);
                    e.AnchorMs = Math.Clamp(e.AnchorMs - offset, e.StartMs, e.EndMs);
                    return e;
                }).ToArray();
            AutoSpeedSamples = result.SpeedSamples.Select(s => s with { TimeMs = s.TimeMs - offset })
                .Where(s => s.TimeMs >= 0 && s.TimeMs <= timelineDuration).ToArray();
            SetAutoViolationProgress(-1, AutoViolationEvents.Count == 0 ? "없음" : string.Empty);
            AppLog.Info($"Auto violation scan: stream={ordinal} frames={result.FramesAnalyzed} fps={result.SampleFps} " +
                        $"events={result.Events.Count} detector={result.DetectorAvailable} {result.ProcessingSec:0.0}s");
            if (AutoViolationEvents.Count > 0)
                ToastService.Instance.Show(
                    $"검토할 구간 {AutoViolationEvents.Count}곳을 찾았습니다. 왼쪽 '검토할 구간' 또는 타임라인에서 확인하세요.",
                    ToastKind.Info);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("Auto violation scan failed.", ex);
            if (!ct.IsCancellationRequested) SetAutoViolationProgress(-1, "분석 실패");
        }
    }

    /// <summary>Waits (up to two minutes) for the background sound scan of the same file.</summary>
    private async Task<IReadOnlyList<LoudAudioEvent>> WaitForLoudEventsAsync(CancellationToken ct)
    {
        for (int i = 0; i < 240; i++)
        {
            if (_audioLoudness is { } profile) return profile.Events;
            if (!_isAudioAnalyzing && i > 4) break;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        return Array.Empty<LoudAudioEvent>();
    }

    /// <summary>Moves to a candidate and reveals its evidence without changing the saved A–B range.</summary>
    internal void JumpToAutoViolation(AutoViolationEvent ev)
    {
        if (!HasMedia || IsBusy || !AutoViolationEvents.Contains(ev)) return;
        IsNavigatorOpen = true;
        NavigatorTabIndex = 2;
        if (ReferenceEquals(SelectedAutoViolation, ev)) SeekToTimelineMs(ev.AnchorMs);
        else SelectedAutoViolation = ev;
    }

    internal void SetSelectedAutoViolationRange()
    {
        if (SelectedAutoViolation is { } ev && HasMedia && !IsBusy) SetLoopRange(ev.StartMs, ev.EndMs);
    }

    internal Task OpenSelectedAutoViolationAsync() => SelectedAutoViolation is { } ev
        ? OpenForensicWorkbenchAsync(ev) : Task.CompletedTask;

    private static bool IsSpeedReview(AutoViolationEvent ev) =>
        ev.Kind is AutoViolationKind.Speeding or AutoViolationKind.SchoolZoneSpeeding;

    private string SpeedEvidenceFor(AutoViolationEvent ev) =>
        AutoSpeedSamples.Where(s => s.TimeMs >= ev.StartMs && s.TimeMs <= ev.EndMs && s.Source != SpeedSource.Rough)
            .OrderByDescending(s => s.Kmh).Select(s => s.ReviewText).FirstOrDefault() ?? "구간 내 확인 가능한 속도값 없음";

    /// <summary>The review point whose range contains the given timeline position, if any.</summary>
    internal AutoViolationEvent? FindAutoViolationAt(long positionMs)
        => _autoViolationEvents
            .Where(e => positionMs >= e.AnchorMs - 400 && positionMs <= e.EndMs)
            .OrderBy(e => Math.Abs(positionMs - e.AnchorMs))
            .FirstOrDefault();
}
