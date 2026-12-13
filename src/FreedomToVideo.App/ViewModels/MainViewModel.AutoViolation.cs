using System.IO;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.ViewModels;

internal enum PreOpenAnalysisMode
{
    Prompt,
    AnalyzeBeforeOpen,
    BackgroundAfterOpen,
    Skip
}

/// <summary>
/// AI timeline review points: analyzes the video (either before opening via the pre-open prompt
/// or on-demand/background) and displays suspected traffic-law moments on their own timeline track.
/// </summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _autoViolationCts;
    private IReadOnlyList<AutoViolationEvent> _autoViolationEvents = Array.Empty<AutoViolationEvent>();
    private IReadOnlyList<AutoViolationEvent> _filteredAutoViolationEvents = Array.Empty<AutoViolationEvent>();
    private IReadOnlyList<AutoViolationFilterOption> _autoViolationFilterOptions = Array.Empty<AutoViolationFilterOption>();
    private AutoViolationFilterOption? _selectedAutoViolationFilter;
    private AutoViolationKind? _autoViolationFilterKind;
    private double _autoViolationProgress = -1;
    private string? _autoReviewStatusKey;
    private bool _autoViolationReady;
    private bool _autoViolationUserSkipped;
    internal string? AutoViolationChannelBadge { get; private set; }
    private AutoViolationEvent? _selectedAutoViolation;

    internal PreOpenAnalysisMode DefaultPreOpenAnalysisMode { get; set; } = ShouldSkipPromptFromEnvironment()
        ? PreOpenAnalysisMode.Skip
        : PreOpenAnalysisMode.Prompt;

    private static bool ShouldSkipPromptFromEnvironment()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("FTV_SKIP_ANALYSIS_PROMPT"), "1", StringComparison.Ordinal))
            return true;
        try
        {
            return Environment.GetCommandLineArgs().Contains("--no-analysis-prompt", StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public sealed record AutoViolationFilterOption(AutoViolationKind? Kind, string Label, int Count)
    {
        public string DisplayText => $"{Label} ({Count})";
    }

    public AutoViolationEvent? SelectedAutoViolation
    {
        get => _selectedAutoViolation;
        set
        {
            if (value is not null && !AutoViolationEvents.Contains(value)) return;
            if (!Set(ref _selectedAutoViolation, value)) return;
            OnPropertyChanged(nameof(HasSelectedAutoViolation));
            OnPropertyChanged(nameof(SelectedAutoViolationSpeedText));
            OnPropertyChanged(nameof(SelectedAutoViolationIndexText));
            OnSelectedReviewChangedForFeedback();
            if (value is not null && HasMedia && !IsBusy) SeekToTimelineMs(value.AnchorMs);
        }
    }

    public bool HasSelectedAutoViolation => SelectedAutoViolation is not null;
    public bool HasAutoViolations => _autoViolationEvents.Count > 0;
    public bool CanNavigateAutoViolations => _filteredAutoViolationEvents.Count > 0;
    public string SelectedAutoViolationSpeedText => SelectedAutoViolation is { } review && IsSpeedReview(review)
        ? SpeedEvidenceFor(review) : string.Empty;

    public string SelectedAutoViolationIndexText
    {
        get
        {
            if (_filteredAutoViolationEvents.Count == 0) return string.Empty;
            int idx = _selectedAutoViolation is null ? -1 : IndexOf(_filteredAutoViolationEvents, _selectedAutoViolation);
            return $"{(idx >= 0 ? idx + 1 : 0)}/{_filteredAutoViolationEvents.Count}";
        }
    }

    public string AutoReviewStatusText
    {
        get
        {
            string localStatus = IsAutoViolationScanning ? LanguageManager.Pick($"분석 중 · {AutoViolationProgress * 100:0}%", $"Analyzing · {AutoViolationProgress * 100:0}%") + AutoViolationRemainingSuffix()
                : _autoReviewStatusKey is { } key ? LanguageManager.Instance.Get(key)
                : _autoViolationEvents.Count > 0
                    ? (_autoViolationFilterKind.HasValue
                        ? LanguageManager.Pick($"표시 {_filteredAutoViolationEvents.Count}/{_autoViolationEvents.Count}건", $"Showing {_filteredAutoViolationEvents.Count}/{_autoViolationEvents.Count}")
                        : LanguageManager.Pick($"후보 {_autoViolationEvents.Count}건", _autoViolationEvents.Count == 1 ? "1 candidate" : $"{_autoViolationEvents.Count} candidates"))
                    : LanguageManager.Pick("분석 대기", "Waiting to analyze");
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
                _autoViolationFilterKind = null;
                SelectedAutoViolation = null;
                RebuildAutoViolationFilterState();
                OnPropertyChanged(nameof(HasAutoViolations));
                OnPropertyChanged(nameof(AutoViolationStatusText));
                OnPropertyChanged(nameof(AutoReviewStatusText));
            }
        }
    }

    public IReadOnlyList<AutoViolationEvent> FilteredAutoViolationEvents
    {
        get => _filteredAutoViolationEvents;
        private set
        {
            if (Set(ref _filteredAutoViolationEvents, value))
            {
                OnPropertyChanged(nameof(CanNavigateAutoViolations));
                OnPropertyChanged(nameof(SelectedAutoViolationIndexText));
            OnSelectedReviewChangedForFeedback();
                OnPropertyChanged(nameof(AutoReviewStatusText));
            }
        }
    }

    public IReadOnlyList<AutoViolationFilterOption> AutoViolationFilterOptions
    {
        get => _autoViolationFilterOptions;
        private set => Set(ref _autoViolationFilterOptions, value);
    }

    public AutoViolationFilterOption? SelectedAutoViolationFilter
    {
        get => _selectedAutoViolationFilter;
        set
        {
            if (value is null || Equals(_selectedAutoViolationFilter, value)) return;
            _selectedAutoViolationFilter = value;
            _autoViolationFilterKind = value.Kind;
            OnPropertyChanged();
            ApplyAutoViolationFilter();
        }
    }

    internal AutoViolationKind? AutoViolationFilterKind
    {
        get => _autoViolationFilterKind;
        set
        {
            _autoViolationFilterKind = value;
            _selectedAutoViolationFilter = _autoViolationFilterOptions.FirstOrDefault(o => o.Kind == value)
                                           ?? _autoViolationFilterOptions.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedAutoViolationFilter));
            ApplyAutoViolationFilter();
        }
    }

    internal void SetAutoViolationEventsForTest(IReadOnlyList<AutoViolationEvent> events)
    {
        AutoViolationEvents = events;
        if (events.Count > 0) SetAutoViolationProgress(-1, null);
    }

    private void RebuildAutoViolationFilterState()
    {
        if (_autoViolationEvents.Count == 0)
        {
            AutoViolationFilterOptions = Array.Empty<AutoViolationFilterOption>();
            _selectedAutoViolationFilter = null;
            OnPropertyChanged(nameof(SelectedAutoViolationFilter));
            FilteredAutoViolationEvents = Array.Empty<AutoViolationEvent>();
            return;
        }

        var options = new List<AutoViolationFilterOption>
        {
            new(null, LanguageManager.Pick("전체 유형", "All types"), _autoViolationEvents.Count)
        };
        foreach (AutoViolationKind kind in Enum.GetValues<AutoViolationKind>())
        {
            int count = _autoViolationEvents.Count(e => e.Kind == kind);
            if (count > 0) options.Add(new(kind, AutoViolationEvent.KindLabelFor(kind), count));
        }

        if (_autoViolationFilterKind is { } k && options.All(o => o.Kind != k))
            _autoViolationFilterKind = null;

        AutoViolationFilterOptions = options;
        _selectedAutoViolationFilter = options.FirstOrDefault(o => o.Kind == _autoViolationFilterKind) ?? options[0];
        OnPropertyChanged(nameof(SelectedAutoViolationFilter));
        ApplyAutoViolationFilter();
    }

    private void ApplyAutoViolationFilter()
    {
        IReadOnlyList<AutoViolationEvent> filtered = _autoViolationFilterKind is { } kind
            ? _autoViolationEvents.Where(e => e.Kind == kind).ToArray()
            : _autoViolationEvents;
        FilteredAutoViolationEvents = filtered;
        if (_selectedAutoViolation is not null && !filtered.Contains(_selectedAutoViolation))
            SelectedAutoViolation = null;
    }

    internal void RefreshAutoViolationLocalization()
    {
        foreach (AutoViolationEvent review in AutoViolationEvents) review.RefreshLanguage();
        RebuildAutoViolationFilterState();
        OnPropertyChanged(nameof(AutoReviewStatusText));
        OnPropertyChanged(nameof(AutoViolationStatusText));
        OnPropertyChanged(nameof(SelectedAutoViolationSpeedText));
        OnPropertyChanged(nameof(SelectedAutoViolationIndexText));
    }

    private static int IndexOf(IReadOnlyList<AutoViolationEvent> list, AutoViolationEvent item)
    {
        for (int i = 0; i < list.Count; i++)
            if (ReferenceEquals(list[i], item)) return i;
        return -1;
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

    public bool CanRunAutoViolationScan => HasMedia && !IsBusy && !IsAutoViolationScanning;

    /// <summary>0..1 while the scan runs, otherwise negative.</summary>
    public double AutoViolationProgress => _autoViolationProgress;

    /// <summary>Short text for the AI track header: "분석 42%", "3건", "없음".</summary>
    public string AutoViolationStatusText
    {
        get
        {
            string status = IsAutoViolationScanning ? string.Empty
                : _autoReviewStatusKey is "L.UiReviewSkipped" ? string.Empty
                : _autoReviewStatusKey is "L.UiReviewNoCandidates" ? LanguageManager.Pick("없음", "None")
                : _autoReviewStatusKey is { } key ? LanguageManager.Instance.Get(key)
                : _autoViolationEvents.Count > 0 ? LanguageManager.Pick($"{_autoViolationEvents.Count}건", $"{_autoViolationEvents.Count}") : string.Empty;
            return AutoViolationChannelBadge is not { } badge ? status
                : status.Length == 0 ? badge : $"{badge} · {status}";
        }
    }

    private readonly System.Diagnostics.Stopwatch _autoViolationClock = new();

    /// <summary>" · 약 3분 남음" once the scan has run long enough for a stable estimate, otherwise empty.</summary>
    private string AutoViolationRemainingSuffix()
    {
        double p = _autoViolationProgress;
        double elapsed = _autoViolationClock.Elapsed.TotalSeconds;
        if (p < 0.05 || p >= 0.995 || elapsed < 8) return string.Empty;
        return " · " + FormatRemaining(elapsed * (1 - p) / p);
    }

    internal static string FormatRemaining(double seconds)
    {
        if (seconds < 60) return LanguageManager.Pick("1분 이내", "under 1 min");
        int minutes = (int)Math.Ceiling(seconds / 60);
        if (minutes < 60) return LanguageManager.Pick($"약 {minutes}분 남음", $"about {minutes} min left");
        return LanguageManager.Pick($"약 {minutes / 60}시간 {minutes % 60}분 남음", $"about {minutes / 60} h {minutes % 60} min left");
    }

    private void SetAutoViolationProgress(double value, string? statusKey = null)
    {
        if (value == 0 || value < 0) _autoViolationClock.Reset();
        if (value == 0) _autoViolationClock.Start();
        _autoViolationProgress = value;
        _autoReviewStatusKey = statusKey;
        OnPropertyChanged(nameof(IsAutoViolationScanning));
        OnPropertyChanged(nameof(CanRunAutoViolationScan));
        OnPropertyChanged(nameof(AutoViolationProgress));
        OnPropertyChanged(nameof(AutoViolationStatusText));
        OnPropertyChanged(nameof(AutoReviewStatusText));
    }

    public void RunAutoViolationScanNow()
    {
        if (!CanRunAutoViolationScan) return;
        _autoViolationUserSkipped = false;
        _autoViolationReady = true;
        _ = StartAutoViolationScanAsync(initialDelayMs: 0);
    }

    private void ResetAutoViolationScan()
    {
        _autoViolationReady = false;
        _autoViolationUserSkipped = false;
        AutoViolationChannelBadge = null;
        CancelAndDispose(ref _autoViolationCts);
        AutoViolationEvents = Array.Empty<AutoViolationEvent>();
        AutoSpeedSamples = Array.Empty<SpeedSample>();
        SetObjectIndex(null, 0, 0);
        SetAutoViolationProgress(-1);
    }

    private void ApplyAutoViolationScanResult(
        AutoViolationScanResult result,
        int ordinal,
        long offset,
        long timelineDuration,
        bool showToast = true,
        string? sourcePath = null)
    {
        _feedbackSource = (sourcePath ?? _playbackPath, ordinal, offset);
        _feedbackVerdicts = string.IsNullOrWhiteSpace(_feedbackSource.Path) ? new() : ReviewFeedbackService.LoadFor(_feedbackSource.Path);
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
        SetObjectIndex(result.Objects, offset, timelineDuration);
        SetAutoViolationProgress(-1, AutoViolationEvents.Count == 0 ? "L.UiReviewNoCandidates" : null);
        AppLog.Info($"Auto violation scan: stream={ordinal} frames={result.FramesAnalyzed} fps={result.SampleFps} " +
                    $"events={result.Events.Count} detector={result.DetectorAvailable} {result.ProcessingSec:0.0}s");
        if (showToast && AutoViolationEvents.Count > 0)
            ToastService.Instance.Show(
                LanguageManager.Pick($"검토할 구간 {AutoViolationEvents.Count}곳을 찾았습니다. 왼쪽 '검토할 구간' 또는 타임라인에서 확인하세요.", $"Found {AutoViolationEvents.Count} section(s) to review. See 'Review' on the left or the timeline."),
                ToastKind.Info);
    }

    private async Task StartAutoViolationScanAsync(int initialDelayMs = 2500)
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
            SetAutoViolationProgress(-1, "L.UiReviewNoAnalyzableVideo");
            return;
        }
        SetAutoViolationProgress(0);
        try
        {
            if (initialDelayMs > 0)
                await Task.Delay(initialDelayMs, ct).ConfigureAwait(true);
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

            ApplyAutoViolationScanResult(result, ordinal, offset, timelineDuration, showToast: true, sourcePath: path);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("Auto violation scan failed.", ex);
            if (!ct.IsCancellationRequested)
            {
                SetAutoViolationProgress(-1, "L.UiReviewFailed");
                ToastService.Instance.ShowLocalized("L.AutoScanRecovery", ToastKind.Error);
            }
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
        if (!_filteredAutoViolationEvents.Contains(ev))
            AutoViolationFilterKind = null;
        IsNavigatorOpen = true;
        NavigatorTabIndex = 2;
        if (ReferenceEquals(SelectedAutoViolation, ev)) SeekToTimelineMs(ev.AnchorMs);
        else SelectedAutoViolation = ev;
    }

    internal void StepAutoViolation(int delta)
    {
        IReadOnlyList<AutoViolationEvent> list = _filteredAutoViolationEvents;
        if (list.Count == 0) return;
        int current = _selectedAutoViolation is null ? -1 : IndexOf(list, _selectedAutoViolation);
        int next = current < 0
            ? (delta >= 0 ? 0 : list.Count - 1)
            : (current + delta + list.Count) % list.Count;
        AutoViolationEvent target = list[next];
        if (HasMedia && !IsBusy) JumpToAutoViolation(target);
        else SelectedAutoViolation = target;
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
            .OrderByDescending(s => s.Kmh).Select(s => s.ReviewText).FirstOrDefault() ?? LanguageManager.Pick("구간 내 확인 가능한 속도값 없음", "No usable speed reading in this range");

    /// <summary>The review point whose range contains the given timeline position, if any.</summary>
    internal AutoViolationEvent? FindAutoViolationAt(long positionMs)
        => _autoViolationEvents
            .Where(e => positionMs >= e.AnchorMs - 400 && positionMs <= e.EndMs)
            .OrderByDescending(e => ReferenceEquals(e, SelectedAutoViolation))
            .ThenBy(e => Math.Abs(positionMs - e.AnchorMs))
            .FirstOrDefault();
}
