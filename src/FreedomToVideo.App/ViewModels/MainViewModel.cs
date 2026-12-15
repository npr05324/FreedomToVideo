using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using FreedomToVideo.AI;
using FreedomToVideo.Engines;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;
using FreedomToVideo.Views;
using Microsoft.Win32;

namespace FreedomToVideo.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly SettingsService _settings;
    private readonly ProprietaryFormatProcessor _processor = new();
    private readonly FfprobeService _ffprobe = new();
    private readonly KeyframeIndexService _keyframes;
    private readonly MediaEngineRouter _router;
    private readonly DispatcherTimer _channelSyncTimer;
    private readonly DispatcherTimer _seekTimer;
    private readonly DispatcherTimer _colorDebounceTimer;
    private readonly EventHandler _languageChangedHandler;

    private ChannelView? _activeChannel;
    private bool _suppressChannelSeek;
    private bool _loopSeekInProgress;
    private long _lastLoopSeekTick;
    private long? _loopStartMs;
    private long? _loopEndMs;
    private bool _isAbLoopEnabled;
    private ColorAdjustments _colorAdjustments = new();
    private bool _isColorPanelOpen;
    private bool _isCaptureOptionsOpen;
    private int _rotationDegrees;
    private bool _flipHorizontal;
    private bool _flipVertical;
    private int _inspectorTabIndex;
    private string _measurementDistanceMetersText = "10";
    private DateTime? _fileStartKst;
    private string _realKstInputText = string.Empty;
    private CancellationTokenSource? _openCts;
    private CancellationTokenSource? _hashCts;
    private CancellationTokenSource? _keyframeCts;
    private CancellationTokenSource? _audioLoudnessCts;
    private CancellationTokenSource? _thumbnailCts;
    private int _navigatorTabIndex = 2;
    private bool _isNavigatorOpen = true;
    private AudioLoudnessProfile? _audioLoudness;
    private bool _isAudioAnalyzing;
    private string _originalPath = string.Empty;
    private string _playbackPath = string.Empty;
    private MediaMetadata? _metadata;
    private string _statusKey = "L.Ready";
    private object?[] _statusArgs = Array.Empty<object?>();
    private string _frameLabel = "Frame";
    private string _keyframeLabel = "I-Frame";
    private string _notKeyframeLabel = "P/B-Frame";
    private bool _isBusy;
    private bool _isIndeterminate;
    private double _busyProgress;
    private string _busyKey = "L.Processing";
    private bool _isMetadataDrawerOpen;
    private bool _hasMultipleChannels;
    private bool _isPlaying;
    private bool _isKeyframe;
    private bool _syncing;
    private long _positionMs;
    private long _pendingSeekMs;
    private bool _hasPendingSeek;
    private bool _seekInProgress;
    private long _durationMs;
    private long _currentFrame;
    private long _totalFrames;
    private double _fps;
    private double _playbackRate = 1.0;
    private int _jumpSeconds = 5;
    private int _volume = 100;
    private bool _isMuted;
    private double _zoom = 1.0;
    private VideoTrackInfo? _selectedTrack;
    private string _lastCapturePath = string.Empty;
    private string? _lastConfirmedPlateSummary;
    private readonly List<string> _pairedCandidatePaths = new();
    private bool _hasPairedChannelCandidates;
    private string _pairedChannelBannerText = string.Empty;
    private bool _disposed;

    public MainViewModel(SettingsService settings)
    {
        _settings = settings;
        _keyframes = new KeyframeIndexService(_ffprobe);
        _router = new MediaEngineRouter(_processor);
        _playbackRate = settings.Current.PlaybackRate;
        _jumpSeconds = settings.Current.JumpSeconds;
        _isMetadataDrawerOpen = settings.Current.ShowMetadataDrawer;
        _isNavigatorOpen = settings.Current.ShowNavigator;
        RefreshLocalizedLabels();

        _router.StateChanged += (_, _) => SyncFromEngine();
        _router.EngineChanged += (_, _) => OnEngineChanged();
        _router.EngineError += (_, e) => SetError(e.Message);
        _languageChangedHandler = (_, _) =>
        {
            RefreshLocalizedLabels();
            RaiseLocalizedProperties();
            OnPropertyChanged(nameof(AudioLevelStatusText));
        };
        LanguageManager.Instance.LanguageChanged += _languageChangedHandler;

        OpenCommand = new AsyncRelayCommand(OpenWithDialogAsync, () => !IsBusy);
        OpenRecentCommand = new AsyncRelayCommand(
            async parameter =>
            {
                if (parameter is RecentFileItem item) await OpenRecentAsync(item.Path);
                else if (parameter is string path) await OpenRecentAsync(path);
            },
            _ => !IsBusy && RecentFiles.Count > 0);
        OpenMostRecentCommand = new AsyncRelayCommand(
            async _ => await OpenMostRecentAsync(),
            _ => !IsBusy && RecentFiles.Count > 0);
        OpenPrevSiblingCommand = new AsyncRelayCommand(() => OpenSiblingAsync(-1), () => HasMedia && !IsBusy);
        OpenNextSiblingCommand = new AsyncRelayCommand(() => OpenSiblingAsync(1), () => HasMedia && !IsBusy);
        ClearRecentCommand = new RelayCommand(ClearRecentFiles, () => RecentFiles.Count > 0);
        WipeOpsecTracesCommand = new RelayCommand(WipeOpsecTraces);
        CloseCommand = new RelayCommand(CloseFile, () => HasMedia);
        PlayPauseCommand = new RelayCommand(PlayPause, () => HasMedia);
        StopCommand = new RelayCommand(Stop, () => HasMedia);
        PrevFrameCommand = new RelayCommand(() => StepFrame(false), () => HasMedia);
        NextFrameCommand = new RelayCommand(() => StepFrame(true), () => HasMedia);
        PrevKeyframeCommand = new RelayCommand(() => SeekKeyframe(false), () => HasMedia);
        NextKeyframeCommand = new RelayCommand(() => SeekKeyframe(true), () => HasMedia);
        SeekRelativeCommand = new RelayCommand((Action<object?>)(parameter => SeekRelative(parameter)), _ => HasMedia);
        JumpToTimeCommand = new RelayCommand(JumpToTime, () => HasMedia);
        CaptureCommand = new AsyncRelayCommand(CaptureAsync, () => HasMedia && !IsBusy);
        CopyFrameToClipboardCommand = new AsyncRelayCommand(CopyFrameToClipboardAsync, () => HasMedia && !IsBusy);
        ToggleCaptureOptionsCommand = new RelayCommand(() => IsCaptureOptionsOpen = !IsCaptureOptionsOpen);
        ResetZoomCommand = new RelayCommand(() => RequestZoomReset?.Invoke(this, EventArgs.Empty), () => HasMedia);
        ToggleMetadataCommand = new RelayCommand(() => IsMetadataDrawerOpen = !IsMetadataDrawerOpen);
        ToggleThemeCommand = new RelayCommand(() => IsDarkTheme = !IsDarkTheme);
        ToggleEngineCommand = new AsyncRelayCommand(ToggleEngineAsync, () => HasMedia && !IsBusy);
        ToggleLanguageCommand = new RelayCommand(ToggleLanguage);
        SaveStandardCommand = new AsyncRelayCommand(SaveStandardAsync, () => HasMedia && !IsBusy);
        AboutCommand = new RelayCommand(ShowAbout);
        SbomCommand = new RelayCommand(OpenSbom);
        SetRateCommand = new RelayCommand((Action<object?>)(parameter => SetRate(parameter)), _ => HasMedia);
        SelectTrackCommand = new RelayCommand((Action<object?>)(parameter => SelectTrack(parameter)), _ => HasMedia);
        CopyHashesCommand = new RelayCommand(CopyHashes, () => Metadata is { HashesReady: true });
        SetLoopACommand = new RelayCommand(SetLoopA, () => HasMedia);
        SetLoopBCommand = new RelayCommand(SetLoopB, () => HasMedia);
        ToggleAbLoopCommand = new RelayCommand(ToggleAbLoop, () => HasMedia);
        ClearLoopCommand = new RelayCommand(ClearLoop, () => HasMedia);
        SaveSegmentCommand = new AsyncRelayCommand(SaveSegmentAsync,
            () => HasMedia && !IsBusy && LoopStartMs is long a && LoopEndMs is long b && b > a);
        ToggleColorPanelCommand = new RelayCommand(() => IsColorPanelOpen = !IsColorPanelOpen);
        ResetColorAdjustmentsCommand = new RelayCommand(ResetColorAdjustments);
        ResetAllAdjustmentsCommand = new RelayCommand(ResetAllAdjustments);
        RotateClockwiseCommand = new RelayCommand(RotateClockwise, () => HasMedia);
        ToggleFlipHorizontalCommand = new RelayCommand(ToggleFlipHorizontal, () => HasMedia);
        ToggleFlipVerticalCommand = new RelayCommand(ToggleFlipVertical, () => HasMedia);
        ResetVideoTransformCommand = new RelayCommand(ResetVideoTransform, () => HasMedia);
        ApplyColorPresetCommand = new RelayCommand(ApplyColorPreset);
        ToggleMuteCommand = new RelayCommand(ToggleMute, () => HasMedia);
        BeginnerGuideCommand = new RelayCommand(ShowBeginnerGuide);
        StartInteractiveTutorialCommand = new RelayCommand(() => RequestStartTutorial?.Invoke(this, EventArgs.Empty));
        HideBeginnerHintCommand = new RelayCommand(() => ShowBeginnerTips = false);
        RepairVideoCommand = new AsyncRelayCommand(RepairVideoAsync, () => !IsBusy);
        SaveAutomaticPersonRedactionCommand = new AsyncRelayCommand(SaveAutomaticPersonRedactionAsync, () => HasMedia && !IsBusy);
        DetectPlatesCommand = new AsyncRelayCommand(() => IsExpertMode ? DetectPlatesAsync() : ReadPlatePanelAsync(), () => HasMedia && !IsBusy);
        OpenDetailedPlateCommand = new AsyncRelayCommand(DetectPlatesAsync, () => HasMedia && !IsBusy);
        OpenForensicWorkbenchCommand = new AsyncRelayCommand(OpenForensicWorkbenchAsync, () => HasMedia && !IsBusy);
        AddBookmarkCommand = new RelayCommand(AddBookmark, () => HasMedia);
        RemoveBookmarkCommand = new RelayCommand<TimelineBookmark>(RemoveBookmark);
        JumpToBookmarkCommand = new RelayCommand<TimelineBookmark>(JumpToBookmark);
        PrevBookmarkCommand = new RelayCommand(() => StepBookmark(-1), () => HasMedia && Bookmarks.Count > 0);
        NextBookmarkCommand = new RelayCommand(() => StepBookmark(1), () => HasMedia && Bookmarks.Count > 0);
        NextLoudEventCommand = new RelayCommand(() => StepLoudEvent(1), () => HasMedia && HasLoudEvents);
        PrevLoudEventCommand = new RelayCommand(() => StepLoudEvent(-1), () => HasMedia && HasLoudEvents);
        JumpToLoudEventCommand = new RelayCommand<LoudAudioEvent>(e => { if (e is not null) JumpToLoudEvent(e); }, e => e is not null && HasMedia);
        ToggleNavigatorCommand = new RelayCommand(() => IsNavigatorOpen = !IsNavigatorOpen);
        ExportBookmarksCommand = new RelayCommand(ExportBookmarks, () => Bookmarks.Count > 0);
        ActivateChannelCommand = new RelayCommand(parameter =>
        {
            if (parameter is ChannelView channel) ActiveChannel = channel;
        }, _ => HasMedia);
        AddChannelCommand = new AsyncRelayCommand(AddChannelFileAsync, () => HasMedia && !IsBusy && Channels.Count < 4);
        OpenPairedChannelsCommand = new AsyncRelayCommand(OpenPairedChannelsAsync, () => !IsBusy && HasPairedChannelCandidates);
        AutoSyncChannelsCommand = new AsyncRelayCommand(AutoSyncChannelOffsetsAsync, () => !IsBusy && Channels.Count > 1);
        AdjustChannelOffsetMinusCommand = new RelayCommand(p => { if (p is ChannelView ch) AdjustChannelOffset(ch, -100); }, _ => HasMedia);
        AdjustChannelOffsetPlusCommand = new RelayCommand(p => { if (p is ChannelView ch) AdjustChannelOffset(ch, +100); }, _ => HasMedia);
        CaptureWithRedactionCommand = new AsyncRelayCommand(CaptureWithRedactionAsync, () => HasMedia && !IsBusy);
        SaveRedactedSegmentCommand = new AsyncRelayCommand(SaveRedactedSegmentAsync,
            () => HasMedia && !IsBusy && LoopStartMs is long a2 && LoopEndMs is long b2 && b2 > a2);
        SaveProjectSessionCommand = new AsyncRelayCommand(SaveProjectSessionAsync, () => HasMedia && !IsBusy);
        LoadProjectSessionCommand = new AsyncRelayCommand(LoadProjectSessionAsync, () => !IsBusy);
        ApplyRealKstReferenceCommand = new RelayCommand(ApplyRealKstReference, () => HasMedia);
        ClearRealKstReferenceCommand = new RelayCommand(ClearRealKstReference, () => HasFileStartKst);
        AutoDetectOsdKstCommand = new AsyncRelayCommand(AutoDetectOsdKstAsync, () => HasMedia && !IsBusy);
        SetBookmarkAsLoopACommand = new RelayCommand<TimelineBookmark>(SetBookmarkAsLoopA, b => b is not null && HasMedia);
        SetBookmarkAsLoopBCommand = new RelayCommand<TimelineBookmark>(SetBookmarkAsLoopB, b => b is not null && HasMedia);

        _channelSyncTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(600)
        };
        _channelSyncTimer.Tick += (_, _) => SyncChannels();

        // Coalesce slider-drag and repeated arrow seeks. A 4K/long-GOP file can take
        // hundreds of milliseconds to seek; issuing every slider ValueChanged event
        // would queue overlapping decoder seeks and freeze or kill the native engine.
        _seekTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(75)
        };
        _seekTimer.Tick += (_, _) => FlushPendingSeek();

        _colorDebounceTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        _colorDebounceTimer.Tick += (_, _) =>
        {
            _colorDebounceTimer.Stop();
            ApplyColorAdjustments();
        };

        Channels.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ChannelColumns));
            OnPropertyChanged(nameof(IsMultiView));
            OnPropertyChanged(nameof(ChannelCount));
            OnPropertyChanged(nameof(CanSwitchVideoTrack));
        };
        Bookmarks.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasBookmarks));
            OnPropertyChanged(nameof(BookmarkCountText));
            PrevBookmarkCommand.RaiseCanExecuteChanged();
            NextBookmarkCommand.RaiseCanExecuteChanged();
            ExportBookmarksCommand.RaiseCanExecuteChanged();
            BookmarksChanged?.Invoke(this, EventArgs.Empty);
        };
        RecentFiles.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasRecentFiles));
            OpenRecentCommand.RaiseCanExecuteChanged();
            OpenMostRecentCommand.RaiseCanExecuteChanged();
            ClearRecentCommand.RaiseCanExecuteChanged();
        };

        LoadRecentFiles();
        UpdateAllCommandStates();
    }

    public event EventHandler? VideoSurfaceChanged;
    public event EventHandler? RequestZoomReset;
    public event EventHandler? RequestFocusVideo;
    public event EventHandler? BookmarksChanged;
    public event EventHandler? RequestStartTutorial;

    public IMediaPlayerEngine? CurrentEngine => _router.Current;
    public MediaEngineRouter Router => _router;

    public ObservableCollection<VideoTrackInfo> VideoTracks { get; } = new();
    public ObservableCollection<ChannelView> Channels { get; } = new();
    public ObservableCollection<RecentFileItem> RecentFiles { get; } = new();
    public ObservableCollection<double> KeyframePositions { get; } = new();
    public ObservableCollection<TimelineBookmark> Bookmarks { get; } = new();
    public MetadataViewModel MetadataVm { get; } = new();
    public IReadOnlyList<double> PlaybackRates { get; } = new[] { 0.1, 0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 3.0, 4.0 };
    public IReadOnlyList<int> JumpUnits { get; } = new[] { 1, 2, 3, 4, 5 };
    public IReadOnlyList<CaptureImageFormat> CaptureFormats { get; } = Enum.GetValues<CaptureImageFormat>();
    public IReadOnlyList<CaptureMode> CaptureModes { get; } = Enum.GetValues<CaptureMode>();
    public IReadOnlyList<MultiChannelCaptureScope> MultiChannelCaptureScopes { get; } = Enum.GetValues<MultiChannelCaptureScope>();

    public bool HasPairedChannelCandidates
    {
        get => _hasPairedChannelCandidates;
        private set
        {
            if (!Set(ref _hasPairedChannelCandidates, value)) return;
            OpenPairedChannelsCommand.RaiseCanExecuteChanged();
        }
    }

    public string PairedChannelBannerText
    {
        get => _pairedChannelBannerText;
        private set => Set(ref _pairedChannelBannerText, value);
    }

    public bool HasExternalMultiChannel => Channels.Any(c => c.IsExternalFile);

    public MultiChannelCaptureScope MultiChannelCaptureScope
    {
        get => _settings.Current.MultiChannelCaptureScope;
        set
        {
            if (_settings.Current.MultiChannelCaptureScope == value) return;
            _settings.Current.MultiChannelCaptureScope = value;
            _settings.SaveDeferred();
            OnPropertyChanged();
        }
    }

    public bool CaptureWithRedaction
    {
        get => _settings.Current.CaptureWithRedaction;
        set
        {
            if (_settings.Current.CaptureWithRedaction == value) return;
            _settings.Current.CaptureWithRedaction = value;
            _settings.SaveDeferred();
            OnPropertyChanged();
        }
    }

    public CaptureImageFormat CaptureFormat
    {
        get => _settings.Current.CaptureFormat;
        set
        {
            if (_settings.Current.CaptureFormat == value) return;
            _settings.Current.CaptureFormat = value;
            _settings.SaveDeferred();
            OnPropertyChanged();
        }
    }

    public CaptureMode CaptureMode
    {
        get => _settings.Current.CaptureMode;
        set
        {
            if (_settings.Current.CaptureMode == value) return;
            _settings.Current.CaptureMode = value;
            _settings.SaveDeferred();
            OnPropertyChanged();
        }
    }

    public bool CaptureIncludeInfoBar
    {
        get => _settings.Current.CaptureIncludeInfoBar;
        set
        {
            if (_settings.Current.CaptureIncludeInfoBar == value) return;
            _settings.Current.CaptureIncludeInfoBar = value;
            _settings.SaveDeferred();
            OnPropertyChanged();
        }
    }

    public bool ExportWriteIntegrityFile
    {
        get => _settings.Current.ExportWriteIntegrityFile;
        set
        {
            if (_settings.Current.ExportWriteIntegrityFile == value) return;
            _settings.Current.ExportWriteIntegrityFile = value;
            _settings.SaveDeferred();
            OnPropertyChanged();
        }
    }

    public bool IsExpertMode
    {
        get => _settings.Current.IsExpertMode;
        set
        {
            if (_settings.Current.IsExpertMode == value) return;
            _settings.Current.IsExpertMode = value;
            OnPropertyChanged(nameof(ShowGammaCompatibility));
            if (!value && (IsColorPanelOpen || IsPlatePanelOpen)) IsMetadataDrawerOpen = false;
            _settings.SaveDeferred();
            OnPropertyChanged();
        }
    }

    public bool ShowBeginnerTips
    {
        get => _settings.Current.ShowBeginnerTips;
        set
        {
            if (_settings.Current.ShowBeginnerTips == value) return;
            _settings.Current.ShowBeginnerTips = value;
            _settings.SaveDeferred();
            OnPropertyChanged();
        }
    }

    public string GuideHintText
    {
        get
        {
            if (!HasMedia) return LanguageManager.Instance.Get("L.GuideHintNoMedia");
            if (LoopStartMs is long a && LoopEndMs is long b && b > a)
                return LanguageManager.Instance.Get("L.GuideHintLoopReady");
            if (LoopStartMs is not null)
                return LanguageManager.Instance.Get("L.GuideHintLoopAOnly");
            return LanguageManager.Instance.Get("L.GuideHintReady");
        }
    }

    public AsyncRelayCommand OpenCommand { get; }
    public AsyncRelayCommand OpenRecentCommand { get; }
    public AsyncRelayCommand OpenMostRecentCommand { get; }
    public AsyncRelayCommand OpenPrevSiblingCommand { get; }
    public AsyncRelayCommand OpenNextSiblingCommand { get; }
    public RelayCommand ClearRecentCommand { get; }
    public RelayCommand WipeOpsecTracesCommand { get; }
    public RelayCommand CloseCommand { get; }
    public RelayCommand PlayPauseCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand PrevFrameCommand { get; }
    public RelayCommand NextFrameCommand { get; }
    public RelayCommand PrevKeyframeCommand { get; }
    public RelayCommand NextKeyframeCommand { get; }
    public RelayCommand SeekRelativeCommand { get; }
    public RelayCommand JumpToTimeCommand { get; }
    public AsyncRelayCommand CaptureCommand { get; }
    public AsyncRelayCommand CopyFrameToClipboardCommand { get; }
    public RelayCommand ToggleCaptureOptionsCommand { get; }
    public RelayCommand ResetZoomCommand { get; }
    public RelayCommand ToggleMetadataCommand { get; }
    public RelayCommand ToggleThemeCommand { get; }
    public AsyncRelayCommand ToggleEngineCommand { get; }
    public RelayCommand ToggleLanguageCommand { get; }
    public AsyncRelayCommand SaveStandardCommand { get; }
    public RelayCommand AboutCommand { get; }
    public RelayCommand SbomCommand { get; }
    public RelayCommand SetRateCommand { get; }
    public RelayCommand SelectTrackCommand { get; }
    public RelayCommand CopyHashesCommand { get; }
    public RelayCommand SetLoopACommand { get; }
    public RelayCommand SetLoopBCommand { get; }
    public RelayCommand ToggleAbLoopCommand { get; }
    public RelayCommand ClearLoopCommand { get; }
    public AsyncRelayCommand SaveSegmentCommand { get; }
    public RelayCommand ToggleColorPanelCommand { get; }
    public RelayCommand ResetColorAdjustmentsCommand { get; }
    public RelayCommand ResetAllAdjustmentsCommand { get; }
    public RelayCommand RotateClockwiseCommand { get; }
    public RelayCommand ToggleFlipHorizontalCommand { get; }
    public RelayCommand ToggleFlipVerticalCommand { get; }
    public RelayCommand ResetVideoTransformCommand { get; }
    public RelayCommand ApplyColorPresetCommand { get; }
    public RelayCommand ToggleMuteCommand { get; }
    public RelayCommand BeginnerGuideCommand { get; }
    public RelayCommand StartInteractiveTutorialCommand { get; }
    public RelayCommand HideBeginnerHintCommand { get; }
    public AsyncRelayCommand RepairVideoCommand { get; }
    public AsyncRelayCommand SaveAutomaticPersonRedactionCommand { get; }
    public AsyncRelayCommand DetectPlatesCommand { get; }
    public AsyncRelayCommand OpenDetailedPlateCommand { get; }
    public AsyncRelayCommand OpenForensicWorkbenchCommand { get; }
    public RelayCommand AddBookmarkCommand { get; }
    public RelayCommand<TimelineBookmark> RemoveBookmarkCommand { get; }
    public RelayCommand<TimelineBookmark> JumpToBookmarkCommand { get; }
    public RelayCommand PrevBookmarkCommand { get; }
    public RelayCommand NextLoudEventCommand { get; }
    public RelayCommand PrevLoudEventCommand { get; }
    public RelayCommand<LoudAudioEvent> JumpToLoudEventCommand { get; }
    public RelayCommand ToggleNavigatorCommand { get; }

    /// <summary>Left navigator panel (loud sounds / bookmarks).</summary>
    public bool IsNavigatorOpen
    {
        get => _isNavigatorOpen;
        set
        {
            if (!Set(ref _isNavigatorOpen, value)) return;
            _settings.Current.ShowNavigator = value;
            _settings.SaveDeferred();
        }
    }

    /// <summary>Navigator tabs in display order: sounds, bookmarks, review candidates.</summary>
    public int NavigatorTabIndex
    {
        get => _navigatorTabIndex;
        set => Set(ref _navigatorTabIndex, Math.Clamp(value, 0, 2));
    }

    /// <summary>Raised (on the UI thread) when the timeline thumbnails are cleared for a new file.</summary>
    public event EventHandler? TimelineThumbnailsReset;
    /// <summary>Raised (on the UI thread) for each extracted timeline thumbnail.</summary>
    public event EventHandler<TimelineThumbnail>? TimelineThumbnailReady;

    private async Task LoadTimelineThumbnailsAsync(string path, long durationMs, int videoStreamOrdinal, long offsetMs)
    {
        _thumbnailCts = ReplaceCts(ref _thumbnailCts);
        CancellationToken ct = _thumbnailCts.Token;
        TimelineThumbnailsReset?.Invoke(this, EventArgs.Empty);
        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || durationMs <= 0) return;
        try
        {
            // Let playback start and the audio scan get going first.
            await Task.Delay(400, ct).ConfigureAwait(false);
            await TimelineThumbnailService.ExtractAsync(path, durationMs, TimelineThumbnailService.DefaultCount, thumb =>
            {
                dispatcher.BeginInvoke(() =>
                {
                    if (!ct.IsCancellationRequested) TimelineThumbnailReady?.Invoke(this, thumb);
                }, DispatcherPriority.Background);
            }, ct, videoStreamOrdinal, offsetMs).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn("Timeline thumbnails failed: " + ex.Message);
        }
    }

    /// <summary>Loudness envelope + loud-sound events of the current file (null until analysed).</summary>
    public AudioLoudnessProfile? AudioLoudness
    {
        get => _audioLoudness;
        private set
        {
            if (!Set(ref _audioLoudness, value)) return;
            OnPropertyChanged(nameof(HasLoudEvents));
            OnPropertyChanged(nameof(AudioLevelStatusText));
            NextLoudEventCommand.RaiseCanExecuteChanged();
            PrevLoudEventCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasLoudEvents => _audioLoudness is { Events.Count: > 0 };

    public bool IsAudioAnalyzing
    {
        get => _isAudioAnalyzing;
        private set
        {
            if (Set(ref _isAudioAnalyzing, value)) OnPropertyChanged(nameof(AudioLevelStatusText));
        }
    }

    /// <summary>Short caption shown on the sound-level strip above the timeline.</summary>
    public string AudioLevelStatusText
    {
        get
        {
            if (IsAudioAnalyzing) return LanguageManager.Instance.Get("L.AudioLevelAnalyzing");
            if (_audioLoudness is null) return string.Empty;
            if (!_audioLoudness.HasAudio) return LanguageManager.Instance.Get("L.AudioLevelNoAudio");
            return _audioLoudness.Events.Count == 0
                ? LanguageManager.Instance.Get("L.AudioLevelNoEvents")
                : LanguageManager.Instance.Format("L.AudioLevelEventCount", _audioLoudness.Events.Count);
        }
    }

    /// <summary>Seeks to a timeline position (used by clicks on the sound-level strip).</summary>
    public void SeekToTimelineMs(long milliseconds)
    {
        if (CurrentEngine is null) return;
        _seekTimer.Stop();
        _hasPendingSeek = false;
        PerformSeek(Math.Clamp(milliseconds, 0, Math.Max(0, DurationMs)));
    }

    /// <summary>Jumps slightly before a loud event so the lead-up is visible.</summary>
    public void JumpToLoudEvent(LoudAudioEvent loudEvent)
        => SeekToTimelineMs(Math.Max(0, loudEvent.OnsetMs - LoudEventPreRollMs));

    public const long LoudEventPreRollMs = 1000;

    private void StepLoudEvent(int direction)
    {
        if (_audioLoudness is not { Events.Count: > 0 } profile || CurrentEngine is null || direction == 0) return;
        long current = CurrentEngine.PositionMs;
        IReadOnlyList<LoudAudioEvent> events = profile.Events;
        LoudAudioEvent? target = direction > 0
            ? events.FirstOrDefault(e => e.OnsetMs - LoudEventPreRollMs > current + 200) ?? events[0]
            : events.LastOrDefault(e => e.OnsetMs - LoudEventPreRollMs < current - 200) ?? events[^1];
        JumpToLoudEvent(target);
        int index = IndexOf(events, target) + 1;
        ToastService.Instance.Show(
            LanguageManager.Instance.Format("L.AudioLevelJumpToast", index, events.Count, FormatClock(target.PeakMs), target.RiseDb.ToString("0", CultureInfo.InvariantCulture)),
            ToastKind.Info);

        static int IndexOf(IReadOnlyList<LoudAudioEvent> list, LoudAudioEvent item)
        {
            for (int i = 0; i < list.Count; i++)
                if (ReferenceEquals(list[i], item)) return i;
            return -1;
        }
    }

    public static string FormatClock(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1
            ? t.ToString(@"h\:mm\:ss\.f", CultureInfo.InvariantCulture)
            : t.ToString(@"mm\:ss\.f", CultureInfo.InvariantCulture);
    }

    private async Task LoadAudioLoudnessAsync(string path)
    {
        _audioLoudnessCts = ReplaceCts(ref _audioLoudnessCts);
        CancellationToken ct = _audioLoudnessCts.Token;
        AudioLoudness = null;
        IsAudioAnalyzing = true;
        try
        {
            AudioLoudnessProfile profile = await Task.Run(() => AudioLoudnessAnalyzer.AnalyzeAsync(path, ct), ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested) return;
            AudioLoudness = profile;
            AppLog.Info($"Audio loudness: windows={profile.LevelsDb.Length} events={profile.Events.Count} hasAudio={profile.HasAudio}");
            if (profile.Events.Count > 0)
                ToastService.Instance.Show(LanguageManager.Instance.Format("L.AudioLevelFoundToast", profile.Events.Count), ToastKind.Info);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn("Audio loudness analysis failed: " + ex.Message);
            if (!ct.IsCancellationRequested) AudioLoudness = AudioLoudnessProfile.NoAudio;
        }
        finally
        {
            if (!ct.IsCancellationRequested) IsAudioAnalyzing = false;
        }
    }
    public RelayCommand NextBookmarkCommand { get; }
    public RelayCommand ExportBookmarksCommand { get; }
    public RelayCommand ActivateChannelCommand { get; }
    public AsyncRelayCommand AddChannelCommand { get; }
    public AsyncRelayCommand OpenPairedChannelsCommand { get; }
    public AsyncRelayCommand AutoSyncChannelsCommand { get; }
    public RelayCommand AdjustChannelOffsetMinusCommand { get; }
    public RelayCommand AdjustChannelOffsetPlusCommand { get; }
    public AsyncRelayCommand CaptureWithRedactionCommand { get; }
    public AsyncRelayCommand SaveRedactedSegmentCommand { get; }
    public AsyncRelayCommand SaveProjectSessionCommand { get; }
    public AsyncRelayCommand LoadProjectSessionCommand { get; }
    public RelayCommand ApplyRealKstReferenceCommand { get; }
    public RelayCommand ClearRealKstReferenceCommand { get; }
    public AsyncRelayCommand AutoDetectOsdKstCommand { get; }
    public RelayCommand<TimelineBookmark> SetBookmarkAsLoopACommand { get; }
    public RelayCommand<TimelineBookmark> SetBookmarkAsLoopBCommand { get; }

    // ------------------------------------------------------------------ state
    public bool HasMedia => CurrentEngine?.IsOpen == true;
    public bool HasRecentFiles => RecentFiles.Count > 0;
    public string CurrentFileName => Metadata?.FileName
        ?? (string.IsNullOrEmpty(_originalPath) ? LanguageManager.Instance.Get("L.NoFile") : Path.GetFileName(_originalPath));
    public string OriginalPath => _originalPath;
    public string PlaybackPath => _playbackPath;
    public MediaMetadata? Metadata => _metadata;

    public MediaMetadata? MetadataValue
    {
        get => _metadata;
        private set
        {
            _metadata = value;
            MetadataVm.Metadata = value;
            OnPropertyChanged(nameof(Metadata));
            OnPropertyChanged(nameof(CurrentFileName));
            OnPropertyChanged(nameof(HasMetadata));
        }
    }

    public bool HasMetadata => _metadata is not null;

    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (!Set(ref _isPlaying, value)) return;
            OnPropertyChanged(nameof(PlayPauseText));
            OnPropertyChanged(nameof(PlayPauseGlyph));
        }
    }

    public string PlayPauseText => LanguageManager.Instance.Get(IsPlaying ? "L.Pause" : "L.Play");
    public string PlayPauseGlyph => IsPlaying ? "⏸" : "▶";

    public long PositionMs
    {
        get => _positionMs;
        set
        {
            if (!Set(ref _positionMs, Math.Max(0, value))) return;
            OnPropertyChanged(nameof(CurrentTimeText));
            OnPropertyChanged(nameof(PositionSeconds));
            OnPropertyChanged(nameof(RealKstPositionText));
            if (!_syncing && !_suppressChannelSeek && CurrentEngine is not null)
                SeekAll(_positionMs);
        }
    }

    public double PositionSeconds
    {
        get => _positionMs / 1000d;
        set => PositionMs = (long)Math.Round(Math.Max(0, value) * 1000);
    }

    public long DurationMs
    {
        get => _durationMs;
        private set
        {
            if (!Set(ref _durationMs, Math.Max(0, value))) return;
            OnPropertyChanged(nameof(DurationText));
            OnPropertyChanged(nameof(DurationSeconds));
            OnPropertyChanged(nameof(TimelineMaximumSeconds));
        }
    }

    public double DurationSeconds => _durationMs / 1000d;
    public double TimelineMaximumSeconds => HasMedia ? Math.Max(1.0, DurationSeconds) : 1.0;

    public long CurrentFrame
    {
        get => _currentFrame;
        private set
        {
            if (!Set(ref _currentFrame, Math.Max(0, value))) return;
            OnPropertyChanged(nameof(FrameText));
        }
    }

    public long TotalFrames
    {
        get => _totalFrames;
        private set
        {
            if (!Set(ref _totalFrames, Math.Max(0, value))) return;
            OnPropertyChanged(nameof(FrameText));
        }
    }

    public double Fps
    {
        get => _fps;
        private set
        {
            if (!Set(ref _fps, value)) return;
            OnPropertyChanged(nameof(FpsText));
            OnPropertyChanged(nameof(FrameText));
        }
    }

    public bool IsKeyframe
    {
        get => _isKeyframe;
        private set
        {
            if (!Set(ref _isKeyframe, value)) return;
            OnPropertyChanged(nameof(FrameText));
            OnPropertyChanged(nameof(FrameTypeText));
        }
    }

    public string CurrentTimeText => FormatTime(_positionMs);
    public string DurationText => FormatTime(_durationMs);
    public string FpsText => _fps > 0 ? _fps.ToString("0.###", CultureInfo.InvariantCulture) + " fps" : "-";
    public string FrameTypeText => _isKeyframe ? _keyframeLabel : _notKeyframeLabel;

    public string FrameText
    {
        get
        {
            if (!HasMedia) return string.Empty;
            string total = _totalFrames > 0 ? _totalFrames.ToString("N0") : "-";
            return $"{_frameLabel}: {_currentFrame:N0} / {total} [{FrameTypeText}]";
        }
    }

    private void RefreshLocalizedLabels()
    {
        _frameLabel = LanguageManager.Instance.Get("L.Frame");
        _keyframeLabel = LanguageManager.Instance.Get("L.Keyframe");
        _notKeyframeLabel = LanguageManager.Instance.Get("L.NotKeyframe");
    }

    public bool IsDarkTheme
    {
        get => _settings.Current.Theme == AppTheme.Dark;
        set
        {
            AppTheme next = value ? AppTheme.Dark : AppTheme.Light;
            if (_settings.Current.Theme == next) return;
            _settings.Current.Theme = next;
            _settings.Save();
            ThemeService.Apply(next);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ThemeGlyph));
            OnPropertyChanged(nameof(ThemeLabel));
        }
    }

    public string ThemeGlyph => IsDarkTheme ? "☀" : "🌙";
    public string ThemeLabel => LanguageManager.Instance.Get(IsDarkTheme ? "L.ThemeLight" : "L.ThemeDark");

    public int Volume
    {
        get => _volume;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (!Set(ref _volume, clamped)) return;
            if (clamped > 0 && _isMuted)
            {
                _isMuted = false;
                OnPropertyChanged(nameof(IsMuted));
            }
            ApplyVolume();
            OnPropertyChanged(nameof(VolumeText));
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (!Set(ref _isMuted, value)) return;
            ApplyVolume();
            OnPropertyChanged(nameof(VolumeText));
        }
    }

    public string VolumeText => _isMuted ? LanguageManager.Instance.Get("L.MutedShort") : $"{_volume}%";

    public int JumpSeconds
    {
        get => _jumpSeconds;
        set
        {
            if (!Set(ref _jumpSeconds, Math.Clamp(value, 1, 5))) return;
            _settings.Current.JumpSeconds = _jumpSeconds;
            _settings.SaveDeferred();
        }
    }

    public double PlaybackRate
    {
        get => _playbackRate;
        set
        {
            if (!Set(ref _playbackRate, Math.Clamp(value, 0.1, 4.0))) return;
            CurrentEngine?.SetPlaybackRate(_playbackRate);
            foreach (ChannelView channel in Channels) channel.Engine.SetPlaybackRate(_playbackRate);
            _settings.Current.PlaybackRate = _playbackRate;
            _settings.SaveDeferred();
            OnPropertyChanged(nameof(RateText));
        }
    }

    public string RateText => $"{_playbackRate:0.##}x";

    public void AdjustPlaybackRate(int direction)
    {
        if (direction == 0) return;
        int current = 0;
        double best = double.MaxValue;
        for (int i = 0; i < PlaybackRates.Count; i++)
        {
            double diff = Math.Abs(PlaybackRates[i] - _playbackRate);
            if (diff < best) { best = diff; current = i; }
        }
        int next = Math.Clamp(current + Math.Sign(direction), 0, PlaybackRates.Count - 1);
        PlaybackRate = PlaybackRates[next];
        ToastService.Instance.Show(
            LanguageManager.Instance.Format("L.RateFormat", PlaybackRate), ToastKind.Info);
    }

    public void ToggleMute()
    {
        IsMuted = !IsMuted;
        ToastService.Instance.Show(
            LanguageManager.Instance.Get(IsMuted ? "L.Muted" : "L.Unmuted"), ToastKind.Info);
    }

    public void AdjustVolume(int delta)
    {
        Volume = Math.Clamp(_volume + delta, 0, 100);
        if (delta > 0 && IsMuted) IsMuted = false;
        ToastService.Instance.Show(
            LanguageManager.Instance.Format("L.VolumeFormat", Volume), ToastKind.Info);
    }

    public void SelectChannel(int index)
    {
        if (index < 0 || index >= Channels.Count) return;
        ActiveChannel = Channels[index];
        ToastService.Instance.Show(
            LanguageManager.Instance.Format("L.ChannelSelected", index + 1), ToastKind.Info);
    }

    public void CycleChannel(int direction)
    {
        if (Channels.Count < 2 || direction == 0) return;
        int current = ActiveChannel is null ? -1 : Channels.IndexOf(ActiveChannel);
        int next = current < 0
            ? (direction > 0 ? 0 : Channels.Count - 1)
            : ((current + Math.Sign(direction)) % Channels.Count + Channels.Count) % Channels.Count;
        SelectChannel(next);
    }

    private void ApplyVolume()
    {
        int level = _isMuted ? 0 : _volume;
        if (Channels.Count == 0)
        {
            CurrentEngine?.SetVolume(level);
            return;
        }
        foreach (ChannelView channel in Channels)
            channel.Engine.SetVolume(ReferenceEquals(channel, ActiveChannel) ? level : 0);
    }

    public double Zoom
    {
        get => _zoom;
        set
        {
            if (!Set(ref _zoom, Math.Clamp(value, 1.0, 15.0))) return;
            OnPropertyChanged(nameof(ZoomText));
        }
    }

    public string ZoomText => LanguageManager.Instance.Format("L.ZoomLevel", (_zoom * 100).ToString("0"));

    private bool _isCompactWorkspace;

    internal void UpdateWorkspaceWidth(double width)
    {
        _isCompactWorkspace = width < 1160;
        if (_isCompactWorkspace && (IsColorPanelOpen || IsPlatePanelOpen))
            IsMetadataDrawerOpen = false;
    }

    private bool UseSingleSidePanel => !IsExpertMode || _isCompactWorkspace;

    public bool IsMetadataDrawerOpen
    {
        get => _isMetadataDrawerOpen;
        set
        {
            if (!Set(ref _isMetadataDrawerOpen, value)) return;
            if (value && UseSingleSidePanel)
            {
                IsColorPanelOpen = false;
                IsPlatePanelOpen = false;
            }
            _settings.Current.ShowMetadataDrawer = value;
            _settings.SaveDeferred();
        }
    }

    public int InspectorTabIndex
    {
        get => _inspectorTabIndex;
        set => Set(ref _inspectorTabIndex, Math.Clamp(value, 0, 1));
    }

    public bool IsCaptureOptionsOpen
    {
        get => _isCaptureOptionsOpen;
        set => Set(ref _isCaptureOptionsOpen, value);
    }

    public ChannelView? ActiveChannel
    {
        get => _activeChannel;
        private set
        {
            if (!Set(ref _activeChannel, value)) return;
            foreach (ChannelView channel in Channels) channel.IsActive = ReferenceEquals(channel, value);
            OnPropertyChanged(nameof(HardwareInfo));
            OnPropertyChanged(nameof(ActiveChannelTitle));
            OnPropertyChanged(nameof(EngineShortText));
            if (value is not null && !ReferenceEquals(_selectedTrack, value.Track))
            {
                _selectedTrack = value.Track;
                OnPropertyChanged(nameof(SelectedVideoTrack));
                _ = LoadKeyframesAsync(value.Track.Ordinal);
            }
            ApplyVolume();
            if (_autoViolationReady && !_autoViolationUserSkipped && value is not null) _ = StartAutoViolationScanAsync();
        }
    }

    public string ActiveChannelTitle => ActiveChannel?.Title ?? "-";
    public string HardwareInfo => ActiveChannel?.Engine.HardwareAccelerationInfo ?? CurrentEngine?.HardwareAccelerationInfo ?? "GPU";
    public int ChannelCount => Channels.Count;
    public bool IsMultiView => Channels.Count > 1;
    public int ChannelColumns => ComputeChannelColumns(Channels.Count, _channelAreaWidth, _channelAreaHeight);

    private double _channelAreaWidth;
    private double _channelAreaHeight;

    /// <summary>Called by the view when the channel area is resized so the grid can pick the layout with the largest pictures.</summary>
    internal void UpdateChannelLayout(double width, double height)
    {
        if (Math.Abs(width - _channelAreaWidth) < 1 && Math.Abs(height - _channelAreaHeight) < 1) return;
        int before = ChannelColumns;
        _channelAreaWidth = width;
        _channelAreaHeight = height;
        if (ChannelColumns != before) OnPropertyChanged(nameof(ChannelColumns));
    }

    /// <summary>
    /// Chooses the column count that gives every channel the biggest 16:9 picture in the available area
    /// (2 channels side by side on wide screens, stacked on tall ones; 4 channels as 2×2 or 4×1).
    /// </summary>
    internal static int ComputeChannelColumns(int count, double width, double height,
        double tileHeaderHeight = 26, double tileMargin = 6, double aspect = 16.0 / 9.0)
    {
        if (count <= 1) return 1;
        if (width < 1 || height < 1)
            return count switch { 2 => 2, <= 4 => 2, <= 9 => 3, _ => 4 };

        int best = Math.Min(count, 2);
        double bestArea = -1;
        for (int columns = 1; columns <= Math.Min(count, 4); columns++)
        {
            int rows = (int)Math.Ceiling(count / (double)columns);
            double tileWidth = width / columns - tileMargin;
            double tileHeight = height / rows - tileMargin - tileHeaderHeight;
            if (tileWidth <= 0 || tileHeight <= 0) continue;
            double pictureWidth = Math.Min(tileWidth, tileHeight * aspect);
            double area = pictureWidth * pictureWidth / aspect;
            // Only switch to more columns when the pictures get clearly (3 %+) bigger.
            if (area > bestArea * 1.03)
            {
                bestArea = area;
                best = columns;
            }
        }
        return best;
    }

    public sealed record WorkspaceHistoryEntry(long PositionMs, int ChannelIndex, string Label)
    {
        public string Display => $"{TimeSpan.FromMilliseconds(PositionMs):hh\\:mm\\:ss\\.fff}  {Label}";
    }

    private string? _lastColorHistory;
    public ObservableCollection<WorkspaceHistoryEntry> WorkspaceHistory { get; } = new();

    private void RecordWorkspaceAction(string label)
    {
        if (!HasMedia) return;
        int channelIndex = ActiveChannel is null ? -1 : Channels.IndexOf(ActiveChannel);
        WorkspaceHistory.Insert(0, new WorkspaceHistoryEntry(PositionMs, channelIndex, label));
        if (WorkspaceHistory.Count > 60) WorkspaceHistory.RemoveAt(WorkspaceHistory.Count - 1);
    }

    public void JumpToWorkspaceHistory(WorkspaceHistoryEntry entry)
    {
        if (!HasMedia) return;
        if (entry.ChannelIndex >= 0) SelectChannel(entry.ChannelIndex);
        PositionMs = entry.PositionMs;
    }

    public ColorAdjustments ColorAdjustments => _colorAdjustments;
    public bool IsColorPanelOpen
    {
        get => _isColorPanelOpen;
        set
        {
            if (!Set(ref _isColorPanelOpen, value)) return;
            if (value)
            {
                IsPlatePanelOpen = false;
                if (UseSingleSidePanel) IsMetadataDrawerOpen = false;
            }
            if (!value) IsComparingOriginal = false;
        }
    }

    private bool _isComparingOriginal;
    public bool IsComparingOriginal
    {
        get => _isComparingOriginal;
        set
        {
            if (Set(ref _isComparingOriginal, value)) ApplyColorAdjustments();
        }
    }

    public bool ShowGammaCompatibility => IsExpertMode && !IsGammaSupported;
    public bool IsGammaSupported => IsCompatibilityEngine;

    public double Brightness
    {
        get => _colorAdjustments.Brightness;
        set
        {
            double clamped = Math.Clamp(value, -100, 100);
            if (Math.Abs(_colorAdjustments.Brightness - clamped) < 0.001) return;
            _colorAdjustments.Brightness = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasVideoAdjustments));
            ScheduleColorAdjustments();
        }
    }

    public double Contrast
    {
        get => _colorAdjustments.Contrast;
        set
        {
            double clamped = Math.Clamp(value, -100, 100);
            if (Math.Abs(_colorAdjustments.Contrast - clamped) < 0.001) return;
            _colorAdjustments.Contrast = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasVideoAdjustments));
            ScheduleColorAdjustments();
        }
    }

    public double Saturation
    {
        get => _colorAdjustments.Saturation;
        set
        {
            double clamped = Math.Clamp(value, -100, 100);
            if (Math.Abs(_colorAdjustments.Saturation - clamped) < 0.001) return;
            _colorAdjustments.Saturation = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasVideoAdjustments));
            ScheduleColorAdjustments();
        }
    }

    public double Hue
    {
        get => _colorAdjustments.Hue;
        set
        {
            double clamped = Math.Clamp(value, -180, 180);
            if (Math.Abs(_colorAdjustments.Hue - clamped) < 0.001) return;
            _colorAdjustments.Hue = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasVideoAdjustments));
            ScheduleColorAdjustments();
        }
    }

    public double Gamma
    {
        get => _colorAdjustments.Gamma;
        set
        {
            double clamped = Math.Clamp(value, 10, 300);
            if (Math.Abs(_colorAdjustments.Gamma - clamped) < 0.001) return;
            _colorAdjustments.Gamma = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasVideoAdjustments));
            ScheduleColorAdjustments();
        }
    }

    public int RotationDegrees
    {
        get => _rotationDegrees;
        private set
        {
            if (!Set(ref _rotationDegrees, value)) return;
            OnPropertyChanged(nameof(HasVideoTransform));
            OnPropertyChanged(nameof(HasVideoAdjustments));
            OnPropertyChanged(nameof(VideoTransformBadgeText));
        }
    }

    public bool FlipHorizontal
    {
        get => _flipHorizontal;
        private set
        {
            if (!Set(ref _flipHorizontal, value)) return;
            OnPropertyChanged(nameof(HasVideoTransform));
            OnPropertyChanged(nameof(HasVideoAdjustments));
            OnPropertyChanged(nameof(VideoTransformBadgeText));
        }
    }

    public bool FlipVertical
    {
        get => _flipVertical;
        private set
        {
            if (!Set(ref _flipVertical, value)) return;
            OnPropertyChanged(nameof(HasVideoTransform));
            OnPropertyChanged(nameof(HasVideoAdjustments));
            OnPropertyChanged(nameof(VideoTransformBadgeText));
        }
    }

    public bool HasVideoTransform => _rotationDegrees != 0 || _flipHorizontal || _flipVertical;

    public bool HasVideoAdjustments => HasVideoTransform || !_colorAdjustments.IsDefault;

    public string VideoTransformBadgeText
    {
        get
        {
            var parts = new List<string>(3);
            if (_rotationDegrees != 0) parts.Add($"{_rotationDegrees}°");
            if (_flipHorizontal) parts.Add("H-Flip");
            if (_flipVertical) parts.Add("V-Flip");
            return string.Join(" · ", parts);
        }
    }

    public bool HasBookmarks => Bookmarks.Count > 0;
    public string BookmarkCountText => Bookmarks.Count > 0 ? $"({Bookmarks.Count})" : string.Empty;

    public string MeasurementDistanceMetersText
    {
        get => _measurementDistanceMetersText;
        set
        {
            if (!Set(ref _measurementDistanceMetersText, value ?? string.Empty)) return;
            OnPropertyChanged(nameof(EstimatedSpeedText));
        }
    }

    public bool IsVfrMedia => _metadata?.VideoStreams.FirstOrDefault()?.IsVariableFrameRate == true;

    public bool HasLoopRange => _loopStartMs is long a && _loopEndMs is long b && b > a;

    public string LoopDeltaText
    {
        get
        {
            if (_loopStartMs is not long a || _loopEndMs is not long b || b <= a) return string.Empty;
            long deltaMs = b - a;
            double fps = _fps > 0 ? _fps : 30.0;
            long deltaFrames = (long)Math.Round(deltaMs / 1000d * fps);
            return $"Δt {deltaMs / 1000d:0.000}s · {deltaFrames:N0}F";
        }
    }

    public string EstimatedSpeedText
    {
        get
        {
            if (_loopStartMs is not long a || _loopEndMs is not long b || b <= a)
                return LanguageManager.Instance.Get("L.SpeedNeedRange");
            if (!double.TryParse(_measurementDistanceMetersText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double meters) &&
                !double.TryParse(_measurementDistanceMetersText.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out meters))
                return LanguageManager.Instance.Get("L.SpeedInvalidDistance");
            if (meters <= 0) return LanguageManager.Instance.Get("L.SpeedInvalidDistance");

            double seconds = (b - a) / 1000.0;
            double kmh = meters / seconds * 3.6;
            double fps = _fps > 0 ? _fps : 30.0;
            double frameSec = 1.0 / fps;
            double minKmh = meters / (seconds + frameSec) * 3.6;
            double maxKmh = seconds > frameSec ? meters / (seconds - frameSec) * 3.6 : kmh;
            double err = Math.Max(Math.Abs(maxKmh - kmh), Math.Abs(kmh - minKmh));
            return $"{kmh:0.1} km/h  (±{err:0.1} @ ±1F)";
        }
    }

    public long? LoopStartMs
    {
        get => _loopStartMs;
        private set
        {
            if (!Set(ref _loopStartMs, value)) return;
            OnPropertyChanged(nameof(LoopText));
            OnPropertyChanged(nameof(LoopStartText));
            OnPropertyChanged(nameof(HasLoopRange));
            OnPropertyChanged(nameof(LoopDeltaText));
            OnPropertyChanged(nameof(EstimatedSpeedText));
            OnPropertyChanged(nameof(GuideHintText));
        }
    }

    public long? LoopEndMs
    {
        get => _loopEndMs;
        private set
        {
            if (!Set(ref _loopEndMs, value)) return;
            OnPropertyChanged(nameof(LoopText));
            OnPropertyChanged(nameof(LoopEndText));
            OnPropertyChanged(nameof(HasLoopRange));
            OnPropertyChanged(nameof(LoopDeltaText));
            OnPropertyChanged(nameof(EstimatedSpeedText));
            OnPropertyChanged(nameof(GuideHintText));
        }
    }

    public bool IsAbLoopEnabled
    {
        get => _isAbLoopEnabled;
        private set
        {
            if (!Set(ref _isAbLoopEnabled, value)) return;
            OnPropertyChanged(nameof(LoopText));
        }
    }

    public string LoopStartText => _loopStartMs is long a ? FormatTime(a) : "--:--:--.---";
    public string LoopEndText => _loopEndMs is long b ? FormatTime(b) : "--:--:--.---";

    public string LoopText
    {
        get
        {
            if (_loopStartMs is not long a || _loopEndMs is not long b || b <= a)
                return LanguageManager.Instance.Get("L.AbLoopNotSet");
            string state = IsAbLoopEnabled ? LanguageManager.Instance.Get("L.AbLoopOn") : LanguageManager.Instance.Get("L.AbLoopOff");
            return $"{state}  {FormatTime(a)} ~ {FormatTime(b)}";
        }
    }

    public bool HasMultipleChannels
    {
        get => _hasMultipleChannels;
        private set
        {
            Set(ref _hasMultipleChannels, value);
            OnPropertyChanged(nameof(CanSwitchVideoTrack));
        }
    }

    /// <summary>
    /// The file has several video tracks but only one tile could be opened, so the track has to be
    /// switched by hand (when every track has its own tile, clicking a tile does the same thing).
    /// </summary>
    public bool CanSwitchVideoTrack => VideoTracks.Count > 1 && Channels.Count <= 1;

    public VideoTrackInfo? SelectedVideoTrack
    {
        get => _selectedTrack;
        set
        {
            if (!Set(ref _selectedTrack, value) || value is null) return;
            if (Channels.Count > 1)
            {
                ChannelView? channel = Channels.FirstOrDefault(c => c.Track.Id == value.Id);
                if (channel is not null) ActiveChannel = channel;
            }
            else
            {
                CurrentEngine?.SelectVideoTrack(value.Id);
                if (_autoViolationReady && !_autoViolationUserSkipped) _ = StartAutoViolationScanAsync();
            }
            _ = LoadKeyframesAsync(value.Ordinal);
        }
    }

    public bool HasHashes => _metadata is { HashesReady: true };

    public string IsPrecisionText => CurrentEngine?.Kind == EngineKind.Precision
        ? LanguageManager.Instance.Get("L.PrecisionEngine")
        : LanguageManager.Instance.Get("L.CompatibilityEngine");

    public bool IsCompatibilityEngine => CurrentEngine?.Kind == EngineKind.Compatibility;
    public bool IsPrecisionEngine => CurrentEngine?.Kind == EngineKind.Precision;
    public string EngineChipText => CurrentEngine is null
        ? LanguageManager.Instance.Get("L.AutomaticEngine")
        : IsPrecisionText;
    public string EngineShortText => (ActiveChannel?.Engine ?? CurrentEngine)?.Kind == EngineKind.Compatibility
        ? LanguageManager.Instance.Get("L.CompatibilityPlayback") + " · " : string.Empty;

    public string StatusMessage
    {
        get
        {
            try { return LanguageManager.Instance.Format(_statusKey, _statusArgs); }
            catch { return LanguageManager.Instance.Get(_statusKey); }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            UpdateAllCommandStates();
        }
    }

    public bool IsBusyIndeterminate
    {
        get => _isIndeterminate;
        private set => Set(ref _isIndeterminate, value);
    }

    public double BusyProgress
    {
        get => _busyProgress;
        private set => Set(ref _busyProgress, Math.Clamp(value, 0, 100));
    }

    public string BusyText => LanguageManager.Instance.Get(_busyKey);

    public string LastCapturePath
    {
        get => _lastCapturePath;
        private set => Set(ref _lastCapturePath, value);
    }

    public string ArchitectureText => AppPaths.ProcessArchitecture;
    public string VersionText => AppPaths.Version;

    // ------------------------------------------------------------------ recent files
    private void LoadRecentFiles()
    {
        RecentFiles.Clear();
        _settings.Current.RecentFiles ??= new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();
        foreach (string path in _settings.Current.RecentFiles)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string full;
            try { full = Path.GetFullPath(path); }
            catch { continue; }
            if (!seen.Add(full)) continue;
            candidates.Add(full);
            if (candidates.Count >= 10) break;
        }
        foreach (string path in candidates)
            RecentFiles.Add(new RecentFileItem { Path = path });

        _ = Task.Run(() =>
        {
            var missing = candidates.Where(p => !File.Exists(p)).ToList();
            if (missing.Count == 0) return;
            Dispatcher? dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted) return;
            dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                var missingSet = new HashSet<string>(missing, StringComparer.OrdinalIgnoreCase);
                for (int i = RecentFiles.Count - 1; i >= 0; i--)
                {
                    if (missingSet.Contains(RecentFiles[i].Path)) RecentFiles.RemoveAt(i);
                }
                _settings.Current.RecentFiles = RecentFiles.Select(r => r.Path).ToList();
                _settings.SaveDeferred();
            });
        });
    }

    public void AddRecentFile(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            _settings.Current.RecentFiles ??= new List<string>();
            _settings.Current.RecentFiles.RemoveAll(p =>
                string.Equals(p, full, StringComparison.OrdinalIgnoreCase));
            _settings.Current.RecentFiles.Insert(0, full);
            if (_settings.Current.RecentFiles.Count > 10)
                _settings.Current.RecentFiles.RemoveRange(10, _settings.Current.RecentFiles.Count - 10);
            _settings.Save();
            LoadRecentFiles();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Could not update recent files: " + ex.Message);
        }
    }

    private void RemoveRecentFile(string path)
    {
        _settings.Current.RecentFiles?.RemoveAll(p =>
            string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        _settings.Save();
        LoadRecentFiles();
    }

    private void ClearRecentFiles()
    {
        _settings.Current.RecentFiles = new List<string>();
        _settings.Save();
        LoadRecentFiles();
        ToastService.Instance.Show(LanguageManager.Instance.Get("L.RecentCleared"), ToastKind.Info);
    }

    private void WipeOpsecTraces()
    {
        OpsecWipeSummary summary = OpsecCleanupService.WipeAllSessionTraces(_settings, includeBookmarks: false);
        LoadRecentFiles();
        ClearRecentCommand.RaiseCanExecuteChanged();
        SaveProjectSessionCommand.RaiseCanExecuteChanged();
        ToastService.Instance.Show(
            LanguageManager.Pick($"사용 흔적 삭제 완료 (캐시 {summary.CacheEntriesRemoved}개·임시 {summary.TempEntriesRemoved}개·로그 {summary.LogFilesCleared}개·최근목록/클립보드 정리)", $"Traces cleared ({summary.CacheEntriesRemoved} cache, {summary.TempEntriesRemoved} temp, {summary.LogFilesCleared} log items; recent list and clipboard cleared)"),
            ToastKind.Success);
    }

    private async Task OpenMostRecentAsync()
    {
        if (RecentFiles.Count == 0)
        {
            ToastService.Instance.Show(LanguageManager.Instance.Get("L.NoRecentFiles"), ToastKind.Warning);
            return;
        }
        await OpenRecentAsync(RecentFiles[0].Path);
    }

    private async Task OpenRecentAsync(string path)
    {
        if (!File.Exists(path))
        {
            RemoveRecentFile(path);
            ToastService.Instance.Show(
                LanguageManager.Instance.Format("L.RecentMissing", Path.GetFileName(path)), ToastKind.Warning);
            return;
        }
        await OpenFileAsync(path, rememberDirectory: true);
    }

    // ------------------------------------------------------------------ open
    private async Task OpenWithDialogAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = LanguageManager.Instance.Get("L.OpenVideo") + LanguageManager.Instance.Get("L.OpenVideoMultiHint"),
            Filter = $"{LanguageManager.Instance.Get("L.VideoFiles")}|{ProprietaryFormatProcessor.BuildOpenFileFilter()}|" +
                     $"{LanguageManager.Instance.Get("L.AllFiles")}|*.*",
            CheckFileExists = true,
            Multiselect = true
        };
        if (dialog.ShowDialog() != true) return;
        if (dialog.FileNames.Length > 1)
            await OpenMultiChannelFilesAsync(dialog.FileNames.Take(4).ToList(), rememberDirectory: true);
        else
            await OpenFileAsync(dialog.FileName, rememberDirectory: true);
    }

    public Task OpenFileAsync(string filePath, bool rememberDirectory = false)
        => OpenFileCoreAsync(filePath, rememberDirectory, discoverSiblings: true);

    private async Task OpenFileCoreAsync(string filePath, bool rememberDirectory, bool discoverSiblings)
    {
        if (string.IsNullOrWhiteSpace(filePath) || IsBusy) return;
        if (!File.Exists(filePath))
        {
            SetError(LanguageManager.Instance.Get("L.FileNotFound"));
            return;
        }

        CloseInternal(keepStatus: true);

        _openCts = ReplaceCts(ref _openCts);
        CancellationToken ct = _openCts.Token;
        _originalPath = Path.GetFullPath(filePath);
        if (rememberDirectory) _settings.Current.LastDirectory = Path.GetDirectoryName(_originalPath) ?? string.Empty;

        IsBusy = true;
        IsBusyIndeterminate = true;
        SetBusy("L.Opening");
        SetStatus("L.Opening");

        try
        {
            AppLog.Info("Open: probing " + _originalPath);
            FormatProbeResult probe = await _processor.ProbeAsync(_originalPath, ct).ConfigureAwait(true);
            AppLog.Info($"Open: probe done requires={probe.RequiresPreprocessing} demuxer={probe.SuggestedDemuxer}");
            string playbackPath = _originalPath;
            EngineKind? engineHint = null;

            if (probe.RequiresPreprocessing)
            {
                IsBusy = false;
                var preprocess = new PreprocessWindow(_processor, _originalPath);
                bool? result = WindowHelper.ShowDialogSafe(preprocess);
                if (result != true || preprocess.Result is null)
                {
                    SetStatus("L.PreprocessCancelled");
                    return;
                }
                if (!preprocess.Result.Success)
                {
                    // Recovery failed: keep the original and let the VLC compatibility engine try it.
                    AppLog.Warn("Preprocessing failed; routing original file to compatibility engine.");
                    playbackPath = _originalPath;
                    engineHint = EngineKind.Compatibility;
                }
                else
                {
                    playbackPath = preprocess.Result.OutputPath;
                }
                IsBusy = true;
                IsBusyIndeterminate = true;
                SetBusy("L.Opening");
            }

            MediaMetadata? preMetadata = null;
            AutoViolationScanResult? preScanResult = null;
            AudioLoudnessProfile? preAudioProfile = null;
            bool userSkippedAnalysis = false;
            bool notTrafficVideo = false;
            PreOpenAnalysisMode preMode = DefaultPreOpenAnalysisMode;

            if (preMode != PreOpenAnalysisMode.BackgroundAfterOpen)
            {
                try { preMetadata = await _ffprobe.AnalyzeAsync(playbackPath, ct).ConfigureAwait(true); }
                catch (OperationCanceledException) { throw; }
                catch { preMetadata = null; }

                var preStream = preMetadata?.VideoStreams.FirstOrDefault();
                long preDurationMs = preMetadata is { DurationMs: > 0 } ? preMetadata.DurationMs : (preStream?.DurationMs ?? 0);
                if (preDurationMs >= 2000)
                {
                    int preW = preStream?.Width ?? 0;
                    int preH = preStream?.Height ?? 0;
                    double preFps = preStream is { AverageFps: > 0 } ? preStream.AverageFps : (preStream?.Fps ?? 0);
                    int preOrdinal = 0;

                    // Only offer the traffic analysis for dashcam / road-traffic footage; other videos open directly
                    // (the analysis can still be started manually from the review panel).
                    if (preMode == PreOpenAnalysisMode.Prompt && !await TrafficVideoClassifier.LooksLikeTrafficVideoAsync(
                            _originalPath, playbackPath, preDurationMs, preOrdinal, ct).ConfigureAwait(true))
                    {
                        userSkippedAnalysis = true;
                        notTrafficVideo = true;
                        AppLog.Info("Open: not a traffic video, analysis prompt skipped");
                    }
                    else if (preMode == PreOpenAnalysisMode.Prompt)
                    {
                        IsBusy = false;
                        IsBusyIndeterminate = false;
                        var prompt = new TimelineAnalysisPromptWindow(
                            playbackPath, Path.GetFileName(_originalPath), preDurationMs, preW, preH, preFps, preOrdinal);
                        WindowHelper.ShowDialogSafe(prompt);
                        if (prompt.Outcome == TimelineAnalysisPromptOutcome.Cancelled)
                        {
                            CloseInternal(keepStatus: false);
                            SetStatus("L.Ready");
                            return;
                        }
                        if (prompt.Outcome == TimelineAnalysisPromptOutcome.AnalyzeCompleted)
                        {
                            preScanResult = prompt.ScanResult;
                            preAudioProfile = prompt.AudioProfile;
                        }
                        else
                        {
                            userSkippedAnalysis = true;
                        }
                        IsBusy = true;
                        IsBusyIndeterminate = true;
                        SetBusy("L.Opening");
                    }
                    else if (preMode == PreOpenAnalysisMode.AnalyzeBeforeOpen)
                    {
                        SetBusy("L.Analyzing");
                        SetStatus("L.Analyzing");
                        Task<AudioLoudnessProfile?> audioTask = Task.Run<AudioLoudnessProfile?>(async () =>
                        {
                            try { return await AudioLoudnessAnalyzer.AnalyzeAsync(playbackPath, ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) { throw; }
                            catch { return null; }
                        }, ct);
                        preScanResult = await Task.Run(() => AutoViolationScanService.ScanAsync(
                            playbackPath, preDurationMs, preW, preH,
                            new AutoViolationScanOptions
                            {
                                VideoStreamOrdinal = preOrdinal,
                                LoudEventsProvider = async token => (await audioTask.ConfigureAwait(false))?.Events ?? Array.Empty<LoudAudioEvent>(),
                                SourceFps = preFps
                            },
                            progress: null, ct), ct).ConfigureAwait(true);
                        try { preAudioProfile = await audioTask.ConfigureAwait(true); }
                        catch (OperationCanceledException) { throw; }
                        catch { preAudioProfile = null; }
                        SetBusy("L.Opening");
                    }
                    else if (preMode == PreOpenAnalysisMode.Skip)
                    {
                        userSkippedAnalysis = true;
                    }
                }
            }

            AppLog.Info("Open: router open " + playbackPath);
            bool opened = await _router.OpenAsync(playbackPath, preferredOverride: engineHint, cancellationToken: ct).ConfigureAwait(true);
            AppLog.Info("Open: router result " + opened);
            if (!opened)
            {
                IsBusy = false;
                IsBusyIndeterminate = false;
                MessageBoxResult answer = MessageBoxResult.No;
                try
                {
                    Window? owner = WindowHelper.ResolveValidOwner();
                    string prompt = LanguageManager.Instance.Get("L.AskRepairOnOpenFailed");
                    string title = LanguageManager.Instance.Get("L.RepairTitle");
                    answer = owner is not null
                        ? MessageBox.Show(owner, prompt, title, MessageBoxButton.YesNo, MessageBoxImage.Question)
                        : MessageBox.Show(prompt, title, MessageBoxButton.YesNo, MessageBoxImage.Question);
                }
                catch { /* ignore headless */ }

                if (answer == MessageBoxResult.Yes)
                {
                    var repair = new RepairVideoWindow(_originalPath, autoStart: true);
                    bool? repaired = WindowHelper.ShowDialogSafe(repair);
                    if (repaired == true && repair.OpenRepairedRequested && repair.Result is { Success: true } rr)
                    {
                        await OpenFileAsync(rr.RepairedPath, rememberDirectory: false);
                        return;
                    }
                }
                SetError(LanguageManager.Instance.Get("L.OpenFailed"));
                return;
            }

            _playbackPath = playbackPath;
            OnEngineChanged();
            SetBusy("L.Analyzing");
            SetStatus("L.Analyzing");

            MediaMetadata metadata = preMetadata ?? await _ffprobe.AnalyzeAsync(playbackPath, ct).ConfigureAwait(true);
            AppLog.Info("Open: metadata done");
            MediaMetadata fileInfo = MediaMetadata.FromFile(_originalPath);
            metadata.FilePath = fileInfo.FilePath;
            metadata.FileName = fileInfo.FileName;
            metadata.FileSize = fileInfo.FileSize;
            metadata.Created = fileInfo.Created;
            metadata.Modified = fileInfo.Modified;
            MetadataValue = metadata;
            AppLog.Info("Open: metadata bound");

            DurationMs = CurrentEngine?.DurationMs ?? metadata.DurationMs;
            Fps = CurrentEngine?.Fps ?? metadata.VideoStreams.FirstOrDefault()?.Fps ?? 0;
            TotalFrames = CurrentEngine?.TotalFrames ?? metadata.VideoStreams.FirstOrDefault()?.TotalFrames ?? 0;

            RebuildTrackList();
            AppLog.Info("Open: tracks " + VideoTracks.Count);
            HasMultipleChannels = VideoTracks.Count > 1;
            await BuildChannelsAsync(ct);
            SelectedVideoTrack = VideoTracks.FirstOrDefault();
            AppLog.Info("Open: selected track " + (SelectedVideoTrack?.Id ?? -1));
            if (SelectedVideoTrack is null) _ = LoadKeyframesAsync(0);
            LoadBookmarksForCurrentFile();
            _ = StartHashComputationAsync(_originalPath);
            _ = StartAiManipulationCheckAsync(_originalPath, _playbackPath);
            if (preAudioProfile is not null)
            {
                AudioLoudness = preAudioProfile;
                IsAudioAnalyzing = false;
            }
            else
            {
                _ = LoadAudioLoudnessAsync(_playbackPath);
            }

            int activeOrd = SelectedVideoTrack?.Ordinal ?? 0;
            if (preScanResult is not null)
            {
                _ = LoadTimelineThumbnailsAsync(_playbackPath, DurationMs, activeOrd, 0);
                _autoViolationUserSkipped = false;
                _autoViolationReady = true;
                ApplyAutoViolationScanResult(preScanResult, activeOrd, offset: 0, timelineDuration: DurationMs, showToast: true);
            }
            else if (userSkippedAnalysis)
            {
                _ = LoadTimelineThumbnailsAsync(_playbackPath, DurationMs, activeOrd, 0);
                _autoViolationUserSkipped = true;
                _autoViolationReady = true;
                SetAutoViolationProgress(-1, notTrafficVideo ? "L.UiReviewNotTraffic" : "L.UiReviewSkipped");
            }
            else
            {
                _autoViolationUserSkipped = false;
                _autoViolationReady = true;
                _ = StartAutoViolationScanAsync();
            }
            AppLog.Info("Open: background tasks started");

            SetStatus("L.OfflineReady");
            AppLog.Info($"Open: ready duration={DurationMs}ms fps={Fps:0.###} frames={TotalFrames} " +
                        $"channels={Channels.Count} engine={CurrentEngine?.Kind}");
            _settings.Current.LastDirectory = Path.GetDirectoryName(_originalPath) ?? _settings.Current.LastDirectory;
            AddRecentFile(_originalPath);
            OnPropertyChanged(nameof(IsVfrMedia));

            if (discoverSiblings && Channels.Count <= 1)
            {
                string targetOrig = _originalPath;
                _ = Task.Run(() => MultiChannelHelper.DiscoverSiblingChannelFiles(targetOrig, 4)).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result.Count > 1 &&
                        string.Equals(_originalPath, targetOrig, StringComparison.OrdinalIgnoreCase))
                    {
                        Application.Current?.Dispatcher.BeginInvoke(() =>
                        {
                            _pairedCandidatePaths.Clear();
                            _pairedCandidatePaths.AddRange(t.Result);
                            HasPairedChannelCandidates = true;
                            PairedChannelBannerText =
                                LanguageManager.Instance.Format("L.PairedChannelsDetected", t.Result.Count,
                                    string.Join(" · ", t.Result.Select((p, idx) => $"CH{idx + 1} {Path.GetFileName(p)}")));
                        });
                    }
                }, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("L.Ready");
        }
        catch (Exception ex)
        {
            AppLog.Error("Open failed", ex);
            SetError(LanguageManager.Instance.Format("L.Failed", ex.Message));
        }
        finally
        {
            IsBusy = false;
            IsBusyIndeterminate = false;
            UpdateAllCommandStates();
            OnEngineChanged();
            VideoSurfaceChanged?.Invoke(this, EventArgs.Empty);
            RequestFocusVideo?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RebuildTrackList()
    {
        VideoTracks.Clear();
        if (CurrentEngine is { } engine)
        {
            foreach (VideoTrackInfo track in engine.VideoTracks) VideoTracks.Add(track);
        }

        if (VideoTracks.Count == 0 && _metadata is not null)
        {
            int ordinal = 0;
            foreach (VideoStreamMetadata stream in _metadata.VideoStreams)
            {
                VideoTracks.Add(new VideoTrackInfo
                {
                    Id = stream.Index,
                    Ordinal = ordinal++,
                    Title = string.IsNullOrWhiteSpace(stream.Title) ? $"Track {ordinal}" : stream.Title,
                    Codec = stream.Codec,
                    Width = stream.Width,
                    Height = stream.Height,
                    Fps = stream.Fps,
                    TotalFrames = stream.TotalFrames,
                    IsDefault = stream.IsDefault
                });
            }
        }

        HasMultipleChannels = VideoTracks.Count > 1;
        OnPropertyChanged(nameof(VideoTracks));
        OnPropertyChanged(nameof(HasMultipleChannels));
    }

    private async Task BuildChannelsAsync(CancellationToken cancellationToken)
    {
        DisposeChannels();
        if (CurrentEngine is not { } primary) return;

        List<VideoTrackInfo> tracks = primary.VideoTracks.Count > 0
            ? primary.VideoTracks.ToList()
            : VideoTracks.ToList();
        if (tracks.Count == 0) return;

        int primaryTrackId = primary.SelectedTrackId;
        VideoTrackInfo primaryTrack = tracks.FirstOrDefault(t => t.Id == primaryTrackId) ?? tracks[0];
        primary.SetColorAdjustments(_colorAdjustments);
        primary.SetVideoTransform(_rotationDegrees, _flipHorizontal, _flipVertical);

        foreach (VideoTrackInfo track in tracks.OrderBy(track => track.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (track.Id == primaryTrack.Id)
            {
                Channels.Add(new ChannelView(Channels.Count, track, primary, ownsEngine: false,
                    sourcePath: _playbackPath, isExternalFile: false));
                continue;
            }
            IMediaPlayerEngine? secondary = await _router.CreateSecondaryAsync(
                _playbackPath, track.Ordinal, primary.PositionMs, cancellationToken).ConfigureAwait(true);
            if (secondary is null) continue;
            secondary.SetColorAdjustments(_colorAdjustments);
            secondary.SetVideoTransform(_rotationDegrees, _flipHorizontal, _flipVertical);
            secondary.SetPlaybackRate(_playbackRate);
            secondary.SetVolume(0);
            Channels.Add(new ChannelView(Channels.Count, track, secondary, ownsEngine: true, sourcePath: _playbackPath, isExternalFile: false));
        }

        AppLog.Info($"Multi-view: {Channels.Count} live channel(s) for '{Path.GetFileName(_playbackPath)}'");
        ActiveChannel = Channels.FirstOrDefault();
        HasMultipleChannels = Channels.Count > 1 || VideoTracks.Count > 1;
        OnPropertyChanged(nameof(ChannelColumns));
        OnPropertyChanged(nameof(IsMultiView));
        OnPropertyChanged(nameof(ChannelCount));
        OnPropertyChanged(nameof(HasExternalMultiChannel));
        OnPropertyChanged(nameof(HardwareInfo));
        if (Channels.Count > 1) _channelSyncTimer.Start();
    }

    public async Task OpenMultiChannelFilesAsync(
        IReadOnlyList<string> filePaths,
        bool rememberDirectory = false,
        IReadOnlyList<long>? initialOffsets = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paired = new List<(string Path, long Offset)>(4);
        for (int idx = 0; idx < filePaths.Count && paired.Count < 4; idx++)
        {
            string? raw = filePaths[idx];
            if (string.IsNullOrWhiteSpace(raw) || !File.Exists(raw)) continue;
            string full = Path.GetFullPath(raw);
            if (!seen.Add(full)) continue;
            long off = initialOffsets is not null && idx < initialOffsets.Count ? initialOffsets[idx] : 0;
            paired.Add((full, off));
        }
        if (paired.Count == 0 || IsBusy) return;

        await OpenFileCoreAsync(paired[0].Path, rememberDirectory, discoverSiblings: false).ConfigureAwait(true);
        if (!IsMediaOpen()) return;
        if (Channels.Count > 0 && paired[0].Offset != 0)
            Channels[0].TimeOffsetMs = paired[0].Offset;
        if (paired.Count == 1) return;

        IsBusy = true;
        IsBusyIndeterminate = true;
        SetBusy("L.Opening");
        try
        {
            for (int i = 1; i < paired.Count; i++)
            {
                await AttachExternalChannelCoreAsync(paired[i].Path, paired[i].Offset, CancellationToken.None).ConfigureAwait(true);
            }
            if (Channels.Count > 1)
                ToastService.Instance.ShowFormat("L.MultiChannelOpened", ToastKind.Success, Channels.Count);
        }
        finally
        {
            IsBusy = false;
            IsBusyIndeterminate = false;
            UpdateAllCommandStates();
        }
    }

    private async Task OpenPairedChannelsAsync()
    {
        if (_pairedCandidatePaths.Count <= 1 || IsBusy) return;
        List<string> paths = _pairedCandidatePaths.ToList();
        HasPairedChannelCandidates = false;
        await OpenMultiChannelFilesAsync(paths, rememberDirectory: false).ConfigureAwait(true);
    }

    private async Task AddChannelFileAsync()
    {
        if (!HasMedia || IsBusy || Channels.Count >= 4) return;
        var dialog = new OpenFileDialog
        {
            Title = LanguageManager.Instance.Format("L.AddChannelDialogTitle", Channels.Count),
            Filter = $"{LanguageManager.Instance.Get("L.VideoFiles")}|{ProprietaryFormatProcessor.BuildOpenFileFilter()}|" +
                     $"{LanguageManager.Instance.Get("L.AllFiles")}|*.*",
            CheckFileExists = true,
            Multiselect = true
        };
        if (dialog.ShowDialog() != true) return;

        IsBusy = true;
        IsBusyIndeterminate = true;
        SetBusy("L.Opening");
        try
        {
            foreach (string path in dialog.FileNames.Take(4 - Channels.Count))
            {
                await AttachExternalChannelCoreAsync(path, 0, CancellationToken.None).ConfigureAwait(true);
            }
        }
        finally
        {
            IsBusy = false;
            IsBusyIndeterminate = false;
            UpdateAllCommandStates();
        }
    }

    private async Task AttachExternalChannelCoreAsync(string filePath, long timeOffsetMs, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || Channels.Count >= 4) return;
        string fullPath = Path.GetFullPath(filePath);
        long seekTarget = Math.Max(0, PositionMs + timeOffsetMs);
        IMediaPlayerEngine? engine = await _router.CreateSecondaryAsync(fullPath, -1, seekTarget, ct).ConfigureAwait(true);
        if (engine is null)
        {
            ToastService.Instance.ShowFormat("L.ChannelOpenFailed", ToastKind.Warning, Path.GetFileName(fullPath));
            return;
        }

        engine.SetColorAdjustments(_colorAdjustments);
        engine.SetVideoTransform(_rotationDegrees, _flipHorizontal, _flipVertical);
        engine.SetPlaybackRate(_playbackRate);
        engine.SetVolume(0);

        VideoTrackInfo track = engine.VideoTracks.FirstOrDefault() ?? new VideoTrackInfo
        {
            Id = Channels.Count,
            Ordinal = 0,
            Title = MultiChannelHelper.InferChannelLabel(fullPath, Channels.Count)
        };
        if (!string.IsNullOrWhiteSpace(track.Title))
        {
            track = new VideoTrackInfo
            {
                Id = track.Id,
                Ordinal = track.Ordinal,
                Title = $"{MultiChannelHelper.InferChannelLabel(fullPath, Channels.Count)} · {Path.GetFileName(fullPath)}",
                Codec = track.Codec,
                Width = track.Width,
                Height = track.Height,
                Fps = track.Fps,
                TotalFrames = track.TotalFrames,
                IsDefault = false
            };
        }

        Channels.Add(new ChannelView(Channels.Count, track, engine, ownsEngine: true,
            sourcePath: fullPath, isExternalFile: true, timeOffsetMs: timeOffsetMs));
        HasPairedChannelCandidates = false;
        HasMultipleChannels = Channels.Count > 1 || VideoTracks.Count > 1;
        OnPropertyChanged(nameof(ChannelColumns));
        OnPropertyChanged(nameof(IsMultiView));
        OnPropertyChanged(nameof(ChannelCount));
        OnPropertyChanged(nameof(HasExternalMultiChannel));
        if (Channels.Count > 1) _channelSyncTimer.Start();
    }

    private void AdjustChannelOffset(ChannelView channel, int deltaMs)
    {
        if (channel is null || !channel.IsExternalFile || ReferenceEquals(channel.Engine, CurrentEngine)) return;
        channel.TimeOffsetMs += deltaMs;
        if (_autoViolationReady && !_autoViolationUserSkipped && ReferenceEquals(channel, ActiveChannel)) _ = StartAutoViolationScanAsync();
        OnPropertyChanged(nameof(TimelinePlateMarkers));
        long target = Math.Max(0, PositionMs + channel.TimeOffsetMs);
        if (channel.Engine.DurationMs > 0) target = Math.Min(target, channel.Engine.DurationMs);
        try { channel.Engine.SeekToMs(target); } catch { /* ignore */ }
    }

    private async Task AutoSyncChannelOffsetsAsync()
    {
        List<ChannelView> externals = Channels.Where(c => c.IsExternalFile && !ReferenceEquals(c.Engine, CurrentEngine)).ToList();
        if (externals.Count == 0 || string.IsNullOrEmpty(_playbackPath))
        {
            ToastService.Instance.ShowLocalized("L.AutoSyncUnavailable", ToastKind.Info);
            return;
        }

        IsBusy = true;
        IsBusyIndeterminate = true;
        SetBusy("L.Analyzing");
        try
        {
            var notes = new List<string>();
            foreach (ChannelView ch in externals)
            {
                if (_disposed || !Channels.Contains(ch)) break;
                AudioSyncEstimate est = await MultiChannelHelper
                    .EstimateAudioSyncOffsetMsAsync(_playbackPath, ch.SourcePath, PositionMs).ConfigureAwait(true);
                if (_disposed || !Channels.Contains(ch)) break;
                if (!est.Success)
                {
                    AudioSyncEstimate osdEst = await MultiChannelHelper
                        .EstimateOsdSyncOffsetMsAsync(_playbackPath, ch.SourcePath, PositionMs).ConfigureAwait(true);
                    if (_disposed || !Channels.Contains(ch)) break;
                    if (osdEst.Success)
                        est = osdEst;
                }
                if (est.Success)
                {
                    ch.TimeOffsetMs = est.OffsetMs;
                    if (_autoViolationReady && !_autoViolationUserSkipped && ReferenceEquals(ch, ActiveChannel)) _ = StartAutoViolationScanAsync();
                    OnPropertyChanged(nameof(TimelinePlateMarkers));
                    long target = Math.Max(0, PositionMs + ch.TimeOffsetMs);
                    if (ch.Engine.DurationMs > 0) target = Math.Min(target, ch.Engine.DurationMs);
                    ch.Engine.SeekToMs(target);
                }
                notes.Add($"{ch.Badge}: {est.Summary}");
            }
            if (!_disposed && notes.Count > 0)
                ToastService.Instance.Show(string.Join(" | ", notes), ToastKind.Info);
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
        finally
        {
            IsBusy = false;
            IsBusyIndeterminate = false;
            UpdateAllCommandStates();
        }
    }

    private void DisposeChannels()
    {
        _channelSyncTimer.Stop();
        if (_plateDetections.Count > 0)
        {
            _plateDetections.Clear();
            OnPropertyChanged(nameof(TimelinePlateMarkers));
        }
        // Clear the active channel while engines are still alive so ApplyVolume()
        // can silence them before disposal; otherwise a disposed engine could be called.
        ActiveChannel = null;
        foreach (ChannelView channel in Channels)
            channel.Dispose();
        Channels.Clear();
        HasMultipleChannels = false;
        OnPropertyChanged(nameof(HasExternalMultiChannel));
    }

    private void SyncChannels()
    {
        if (_seekInProgress || _hasPendingSeek) return;
        if (Channels.Count <= 1 || CurrentEngine is not { } primary) return;

        foreach (ChannelView channel in Channels)
        {
            if (ReferenceEquals(channel.Engine, primary)) continue;
            IMediaPlayerEngine secondary = channel.Engine;
            try
            {
                if (primary.IsPlaying)
                {
                    long chTarget = Math.Max(0, primary.PositionMs + channel.TimeOffsetMs);
                    if (secondary.DurationMs > 0 && chTarget >= secondary.DurationMs - 200)
                    {
                        if (secondary.IsPlaying) secondary.Pause();
                        continue;
                    }
                    if (Math.Abs(secondary.PositionMs - chTarget) > 1200)
                        secondary.SeekToMs(chTarget);
                    if (!secondary.IsPlaying) secondary.Play();
                }
                else if (secondary.IsPlaying)
                {
                    secondary.Pause();
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("Channel sync failed: " + ex.Message);
            }
        }
    }

    private async Task LoadKeyframesAsync(int videoOrdinal)
    {
        if (string.IsNullOrEmpty(_playbackPath)) return;
        _keyframeCts = ReplaceCts(ref _keyframeCts);
        CancellationToken ct = _keyframeCts.Token;
        try
        {
            KeyframeIndex index = await _keyframes.GetAsync(_playbackPath, Math.Max(0, videoOrdinal), ct).ConfigureAwait(true);
            if (!ct.IsCancellationRequested)
            {
                _router.SetKeyframes(index.Timestamps);
                KeyframePositions.Clear();
                foreach (double timestamp in index.Timestamps.Take(5000))
                    KeyframePositions.Add(timestamp);
                OnPropertyChanged(nameof(KeyframePositions));
                SyncFromEngine();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn("Keyframe index failed: " + ex.Message);
        }
    }

    private async Task StartHashComputationAsync(string path)
    {
        _hashCts = ReplaceCts(ref _hashCts);
        CancellationToken ct = _hashCts.Token;
        SetStatus("L.Hashing");
        try
        {
            // Let decoder startup and keyframe probing finish before sequential hash I/O.
            await Task.Delay(600, ct).ConfigureAwait(false);
            FileHashes hashes = await FileHashService.ComputeAsync(path, progress: null, ct).ConfigureAwait(false);
            Dispatcher? dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted) return;
            await dispatcher.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || _metadata is null) return;
                _metadata.Md5 = hashes.Md5;
                _metadata.Sha256 = hashes.Sha256;
                _metadata.HashesReady = true;
                _metadata = CloneMetadataForBinding(_metadata);
                MetadataVm.Metadata = _metadata;
                OnPropertyChanged(nameof(Metadata));
                OnPropertyChanged(nameof(HasHashes));
                CopyHashesCommand.RaiseCanExecuteChanged();
                SetStatus("L.HashDone");
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn("Hash computation failed: " + ex.Message);
            if (ct.IsCancellationRequested) return;
            Dispatcher? dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted) return;
            await dispatcher.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || _metadata is null) return;
                _metadata.HashesFailed = true;
                _metadata = CloneMetadataForBinding(_metadata);
                MetadataVm.Metadata = _metadata;
                OnPropertyChanged(nameof(Metadata));
            });
        }
    }

    private static MediaMetadata CloneMetadataForBinding(MediaMetadata source)
    {
        var clone = new MediaMetadata
        {
            FilePath = source.FilePath,
            FileName = source.FileName,
            FileSize = source.FileSize,
            Created = source.Created,
            Modified = source.Modified,
            Md5 = source.Md5,
            Sha256 = source.Sha256,
            HashesReady = source.HashesReady,
            HashesFailed = source.HashesFailed,
            ContainerFormat = source.ContainerFormat,
            ContainerLongName = source.ContainerLongName,
            WritingApplication = source.WritingApplication,
            DurationMs = source.DurationMs,
            Bitrate = source.Bitrate,
            MediaInfoText = source.MediaInfoText,
            RawFfprobe = source.RawFfprobe,
            ProbeError = source.ProbeError
        };
        clone.VideoStreams.AddRange(source.VideoStreams);
        clone.AudioStreams.AddRange(source.AudioStreams);
        clone.DataStreams.AddRange(source.DataStreams);
        return clone;
    }

    // ------------------------------------------------------------------ playback commands
    private void PlayPause()
    {
        if (CurrentEngine is null) return;
        if (CurrentEngine.IsPlaying)
        {
            foreach (ChannelView channel in Channels) channel.Engine.Pause();
            if (Channels.Count == 0) CurrentEngine.Pause();
        }
        else
        {
            _seekTimer.Stop();
            bool hadPendingSeek = _hasPendingSeek;
            _hasPendingSeek = false;
            long position = hadPendingSeek ? _pendingSeekMs : CurrentEngine.PositionMs;
            // Pressing Play at the end of the file restarts from the beginning instead of
            // "playing" the last frame and stopping again immediately.
            bool restarting = _durationMs > 0 && position >= _durationMs - 250;
            if (restarting) position = 0;

            if (hadPendingSeek || restarting)
            {
                foreach (ChannelView channel in Channels)
                {
                    long chTarget = Math.Max(0, position + channel.TimeOffsetMs);
                    if (channel.Engine.DurationMs > 0) chTarget = Math.Min(chTarget, channel.Engine.DurationMs);
                    channel.Engine.SeekToMs(chTarget);
                }
                if (Channels.Count == 0) CurrentEngine.SeekToMs(position);
            }
            else
            {
                foreach (ChannelView channel in Channels)
                {
                    if (ReferenceEquals(channel.Engine, CurrentEngine)) continue;
                    long expected = Math.Max(0, position + channel.TimeOffsetMs);
                    if (channel.Engine.DurationMs > 0) expected = Math.Min(expected, channel.Engine.DurationMs);
                    if (Math.Abs(channel.Engine.PositionMs - expected) > 100)
                        channel.Engine.SeekToMs(expected);
                }
            }

            foreach (ChannelView channel in Channels) channel.Engine.Play();
            if (Channels.Count == 0) CurrentEngine.Play();
        }
        SyncFromEngine();
        SetStatus(CurrentEngine.IsPlaying ? "L.Playing" : "L.Paused");
    }

    private void Stop()
    {
        _seekTimer.Stop();
        _hasPendingSeek = false;
        bool stoppedCurrent = false;
        foreach (ChannelView channel in Channels)
        {
            channel.Engine.Stop();
            if (ReferenceEquals(channel.Engine, CurrentEngine)) stoppedCurrent = true;
        }
        if (!stoppedCurrent) CurrentEngine?.Stop();

        _syncing = true;
        try
        {
            PositionMs = 0;
            IsPlaying = false;
        }
        finally
        {
            _syncing = false;
        }
        SetStatus("L.Stopped");
    }

    private void StepFrame(bool forward)
    {
        if (CurrentEngine is null) return;
        double fps = CurrentEngine.Fps > 0 ? CurrentEngine.Fps : (_fps > 0 ? _fps : 30.0);
        double frameMs = 1000.0 / fps;
        long basePosition = _hasPendingSeek ? _pendingSeekMs : CurrentEngine.PositionMs;
        long target = basePosition + (forward ? (long)Math.Round(frameMs) : -(long)Math.Round(frameMs));
        foreach (ChannelView channel in Channels) channel.Engine.Pause();
        if (Channels.Count == 0) CurrentEngine.Pause();
        SeekAll(target);
        IsPlaying = false;
        SetStatus("L.Paused");
    }

    private void SeekKeyframe(bool forward)
    {
        if (CurrentEngine is null) return;
        try { CurrentEngine.SeekKeyframe(forward); }
        catch (Exception ex) { AppLog.Warn("Keyframe seek failed: " + ex.Message); }
        long target = CurrentEngine.PositionMs;
        _syncing = true;
        try
        {
            PositionMs = target;
        }
        finally
        {
            _syncing = false;
        }
        foreach (ChannelView channel in Channels)
        {
            if (ReferenceEquals(channel.Engine, CurrentEngine)) continue;
            try
            {
                long chTarget = Math.Max(0, target + channel.TimeOffsetMs);
                if (channel.Engine.DurationMs > 0) chTarget = Math.Min(chTarget, channel.Engine.DurationMs);
                channel.Engine.SeekToMs(chTarget);
            }
            catch (Exception ex) { AppLog.Warn($"Channel {channel.Title} keyframe sync failed: {ex.Message}"); }
        }
        SyncFromEngine();
    }

    private void SeekRelative(object? parameter)
    {
        int seconds = ParseInt(parameter);
        if (seconds == 0 || CurrentEngine is null) return;
        long basePosition = _hasPendingSeek ? _pendingSeekMs : CurrentEngine.PositionMs;
        long target = basePosition + seconds * 1000L;
        SeekAll(target);
    }

    /// <summary>Queues a seek and coalesces bursts (timeline drag, auto-repeat keys).</summary>
    private void SeekAll(long milliseconds)
    {
        long target = _durationMs > 0 ? Math.Clamp(milliseconds, 0, _durationMs) : Math.Max(0, milliseconds);
        _pendingSeekMs = target;
        _hasPendingSeek = true;
        if (!_seekTimer.IsEnabled) _seekTimer.Start();
    }

    private void FlushPendingSeek()
    {
        _seekTimer.Stop();
        if (!_hasPendingSeek || _seekInProgress || CurrentEngine is null) return;

        long target = _pendingSeekMs;
        _hasPendingSeek = false;
        _seekInProgress = true;
        try
        {
            PerformSeek(target);
        }
        catch (Exception ex)
        {
            // A decoder can reject a seek on a damaged/long-GOP file. Never let that
            // tear down the dispatcher; report it and leave the UI responsive.
            AppLog.Warn($"Seek to {target}ms failed: {ex.Message}");
            ToastService.Instance.Show(
                LanguageManager.Instance.Format("L.SeekFailed", FormatTime(target)), ToastKind.Warning);
        }
        finally
        {
            _seekInProgress = false;
            if (_hasPendingSeek) _seekTimer.Start();
        }
    }

    private void PerformSeek(long milliseconds)
    {
        long target = _durationMs > 0 ? Math.Clamp(milliseconds, 0, _durationMs) : Math.Max(0, milliseconds);
        AppLog.Info($"Seek: target={target}ms engine={CurrentEngine?.Kind} channels={Channels.Count}");
        var seekWatch = Stopwatch.StartNew();
        _suppressChannelSeek = true;
        try
        {
            _positionMs = target;
            OnPropertyChanged(nameof(PositionMs));
            OnPropertyChanged(nameof(PositionSeconds));
            OnPropertyChanged(nameof(CurrentTimeText));

            try { CurrentEngine?.SeekToMs(target); }
            catch (Exception ex)
            {
                AppLog.Warn($"Primary seek failed at {target}ms: {ex.Message}");
            }

            foreach (ChannelView channel in Channels)
            {
                if (ReferenceEquals(channel.Engine, CurrentEngine)) continue;
                long chTarget = Math.Max(0, target + channel.TimeOffsetMs);
                if (channel.Engine.DurationMs > 0) chTarget = Math.Min(chTarget, channel.Engine.DurationMs);
                try { channel.Engine.SeekToMs(chTarget); }
                catch (Exception ex)
                {
                    AppLog.Warn($"Channel {channel.Title} seek failed: {ex.Message}");
                }
            }
        }
        finally
        {
            _suppressChannelSeek = false;
            seekWatch.Stop();
            AppLog.Info($"Seek done: target={target}ms elapsed={seekWatch.ElapsedMilliseconds}ms " +
                        $"actual={CurrentEngine?.PositionMs}ms");
        }
    }

    private void SelectTrack(object? parameter)
    {
        VideoTrackInfo? track = parameter as VideoTrackInfo;
        if (track is null && parameter is string id && int.TryParse(id, out int trackId))
            track = VideoTracks.FirstOrDefault(t => t.Id == trackId);
        if (track is not null) SelectedVideoTrack = track;
    }

    private void SetRate(object? parameter)
    {
        double rate = parameter switch
        {
            double d => d,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
            _ => 1.0
        };
        PlaybackRate = rate;
    }

    private static int ParseInt(object? parameter)
    {
        return parameter switch
        {
            int i => i,
            string s when int.TryParse(s, out int i) => i,
            _ => 0
        };
    }

    // ------------------------------------------------------------------ engine / zoom / transform / color
    private async Task ToggleEngineAsync()
    {
        if (!IsExpertMode || CurrentEngine is null || IsBusy) return;
        EngineKind target = CurrentEngine.Kind == EngineKind.Precision ? EngineKind.Compatibility : EngineKind.Precision;
        if (!_router.CanUse(target))
        {
            SetError(LanguageManager.Instance.Get("L.EngineUnavailable"));
            return;
        }

        IsBusy = true;
        IsBusyIndeterminate = true;
        SetBusy("L.Processing");
        SetStatus("L.Processing");
        try
        {
            DisposeChannels();
            bool ok = await _router.SwitchEngineAsync(target).ConfigureAwait(true);
            if (!ok)
            {
                SetError(LanguageManager.Instance.Get("L.EngineUnavailable"));
                await BuildChannelsAsync(CancellationToken.None);
            }
            else
            {
                await BuildChannelsAsync(CancellationToken.None);
                ApplyColorAdjustments();
                ApplyVideoTransform();
                OnEngineChanged();
                SyncFromEngine();
                SetStatus("L.Ready");
            }
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
        finally
        {
            IsBusy = false;
            IsBusyIndeterminate = false;
            UpdateAllCommandStates();
        }
    }

    private async Task WriteIntegrityCertificateAsync(string exportedPath, long? startMs, long? endMs, string method)
    {
        try
        {
            var sources = new List<IntegritySourceEntry>();
            if (!string.IsNullOrWhiteSpace(_originalPath) && File.Exists(_originalPath))
            {
                FileHashes? known = _metadata is { HashesReady: true }
                    ? new FileHashes(_metadata.Md5, _metadata.Sha256, _metadata.FileSize)
                    : null;
                string label = Channels.Count > 1 && ActiveChannel is not null
                    ? $"{ActiveChannel.Badge} {ActiveChannel.Title}"
                    : "원본 파일";
                sources.Add(new IntegritySourceEntry(label, _originalPath, ActiveChannel?.TimeOffsetMs ?? 0, known));
            }

            await IntegritySidecarService.WriteSidecarAsync(new IntegritySidecarRequest
            {
                ExportPath = exportedPath,
                Method = method,
                Sources = sources,
                StartMs = startMs,
                EndMs = endMs,
                FileStartKst = FileStartKst
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Failed to write integrity certificate: " + ex.Message);
        }
    }

    private void OnEngineChanged()
    {
        OnPropertyChanged(nameof(CurrentEngine));
        OnPropertyChanged(nameof(HasMedia));
        OnPropertyChanged(nameof(TimelineMaximumSeconds));
        OnPropertyChanged(nameof(FrameText));
        OnPropertyChanged(nameof(CurrentFileName));
        OnPropertyChanged(nameof(EngineChipText));
        OnPropertyChanged(nameof(EngineShortText));
        OnPropertyChanged(nameof(IsCompatibilityEngine));
        OnPropertyChanged(nameof(IsPrecisionEngine));
        OnPropertyChanged(nameof(IsPrecisionText));
        OnPropertyChanged(nameof(IsGammaSupported));
        OnPropertyChanged(nameof(ShowGammaCompatibility));
        OnPropertyChanged(nameof(HardwareInfo));
        OnPropertyChanged(nameof(GuideHintText));
        UpdateAllCommandStates();
        VideoSurfaceChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateZoomFromContainer(double zoom)
    {
        Zoom = zoom;
    }

    private void ScheduleColorAdjustments()
    {
        _colorDebounceTimer.Stop();
        _colorDebounceTimer.Start();
    }

    private void ApplyColorAdjustments()
    {
        ColorAdjustments displayColor = IsComparingOriginal ? new ColorAdjustments() : _colorAdjustments;
        foreach (ChannelView channel in Channels)
            channel.Engine.SetColorAdjustments(displayColor);
        if (CurrentEngine is not null && Channels.All(c => !ReferenceEquals(c.Engine, CurrentEngine)))
            CurrentEngine.SetColorAdjustments(displayColor);
        if (!HasMedia || IsComparingOriginal) return;
        string values = FormattableString.Invariant(
            $"B {_colorAdjustments.Brightness:0} · C {_colorAdjustments.Contrast:0} · S {_colorAdjustments.Saturation:0} · H {_colorAdjustments.Hue:0} · γ {_colorAdjustments.Gamma:0}%");
        if (_lastColorHistory is null && _colorAdjustments.IsDefault)
        {
            _lastColorHistory = values;
            return;
        }
        if (_lastColorHistory == values) return;
        _lastColorHistory = values;
        RecordWorkspaceAction($"{LanguageManager.Instance.Get("L.VideoAdjust")} · {values}");
    }

    private void ApplyVideoTransform()
    {
        foreach (ChannelView channel in Channels)
            channel.Engine.SetVideoTransform(_rotationDegrees, _flipHorizontal, _flipVertical);
        if (CurrentEngine is not null && Channels.All(c => !ReferenceEquals(c.Engine, CurrentEngine)))
            CurrentEngine.SetVideoTransform(_rotationDegrees, _flipHorizontal, _flipVertical);
    }

    private void RotateClockwise()
    {
        RotationDegrees = (RotationDegrees + 90) % 360;
        ApplyVideoTransform();
        ToastService.Instance.Show(
            LanguageManager.Instance.Format("L.RotatedFormat", RotationDegrees), ToastKind.Info);
    }

    private void ToggleFlipHorizontal()
    {
        FlipHorizontal = !FlipHorizontal;
        ApplyVideoTransform();
        ToastService.Instance.Show(
            LanguageManager.Instance.Get(FlipHorizontal ? "L.FlipHOn" : "L.FlipHOff"), ToastKind.Info);
    }

    private void ToggleFlipVertical()
    {
        FlipVertical = !FlipVertical;
        ApplyVideoTransform();
        ToastService.Instance.Show(
            LanguageManager.Instance.Get(FlipVertical ? "L.FlipVOn" : "L.FlipVOff"), ToastKind.Info);
    }

    private void ResetVideoTransform()
    {
        RotationDegrees = 0;
        FlipHorizontal = false;
        FlipVertical = false;
        ApplyVideoTransform();
    }

    private void ApplyColorPreset(object? parameter)
    {
        string preset = (parameter as string ?? "default").ToLowerInvariant();
        switch (preset)
        {
            case "night":
                _colorAdjustments.Brightness = 28;
                _colorAdjustments.Contrast = 24;
                _colorAdjustments.Saturation = -10;
                _colorAdjustments.Hue = 0;
                _colorAdjustments.Gamma = 165;
                break;
            case "backlight":
                _colorAdjustments.Brightness = 16;
                _colorAdjustments.Contrast = -14;
                _colorAdjustments.Saturation = 8;
                _colorAdjustments.Hue = 0;
                _colorAdjustments.Gamma = 145;
                break;
            case "plate":
                _colorAdjustments.Brightness = 6;
                _colorAdjustments.Contrast = 48;
                _colorAdjustments.Saturation = -85;
                _colorAdjustments.Hue = 0;
                _colorAdjustments.Gamma = 115;
                break;
            default:
                _colorAdjustments.Reset();
                break;
        }
        NotifyColorPropertiesChanged();
        ApplyColorAdjustments();
    }

    private void ResetColorAdjustments()
    {
        _colorAdjustments.Reset();
        NotifyColorPropertiesChanged();
        ApplyColorAdjustments();
        ToastService.Instance.Show(LanguageManager.Instance.Get("L.ColorReset"), ToastKind.Info);
    }

    private void ResetAllAdjustments()
    {
        _colorAdjustments.Reset();
        NotifyColorPropertiesChanged();
        ApplyColorAdjustments();
        ResetVideoTransform();
        ToastService.Instance.Show(LanguageManager.Instance.Get("L.ColorReset"), ToastKind.Info);
    }

    private void NotifyColorPropertiesChanged()
    {
        OnPropertyChanged(nameof(Brightness));
        OnPropertyChanged(nameof(Contrast));
        OnPropertyChanged(nameof(Saturation));
        OnPropertyChanged(nameof(Hue));
        OnPropertyChanged(nameof(Gamma));
        OnPropertyChanged(nameof(HasVideoAdjustments));
    }

    private void SetLoopA()
    {
        LoopStartMs = CurrentEngine?.PositionMs ?? 0;
        if (LoopEndMs is long end && end <= LoopStartMs) LoopEndMs = null;
        SaveSegmentCommand.RaiseCanExecuteChanged();
        SaveRedactedSegmentCommand.RaiseCanExecuteChanged();
        ToastService.Instance.Show(
            LanguageManager.Instance.Format("L.LoopASet", LoopStartText), ToastKind.Info);
    }

    private void SetLoopB()
    {
        if (LoopStartMs is null)
        {
            ToastService.Instance.Show(LanguageManager.Instance.Get("L.LoopNeedA"), ToastKind.Warning);
            return;
        }
        long position = CurrentEngine?.PositionMs ?? 0;
        if (position <= LoopStartMs.Value)
        {
            ToastService.Instance.Show(LanguageManager.Instance.Get("L.LoopInvalid"), ToastKind.Warning);
            return;
        }
        LoopEndMs = position;
        SaveSegmentCommand.RaiseCanExecuteChanged();
        SaveRedactedSegmentCommand.RaiseCanExecuteChanged();
        ToastService.Instance.Show(
            LanguageManager.Instance.Format("L.LoopBSet", LoopEndText), ToastKind.Info);
    }

    /// <summary>Sets an A-B range directly (used by Shift+drag on the timeline).</summary>
    public void SetLoopRange(long startMs, long endMs)
    {
        long max = DurationMs > 0 ? DurationMs : Math.Max(startMs, endMs);
        long a = Math.Clamp(Math.Min(startMs, endMs), 0, max);
        long b = Math.Clamp(Math.Max(startMs, endMs), 0, max);
        if (b - a < 80)
        {
            ToastService.Instance.Show(LanguageManager.Instance.Get("L.LoopInvalid"), ToastKind.Warning);
            return;
        }
        IsAbLoopEnabled = false;
        LoopStartMs = a;
        LoopEndMs = b;
        SaveSegmentCommand.RaiseCanExecuteChanged();
        SaveRedactedSegmentCommand.RaiseCanExecuteChanged();
        SeekAll(a);
        OnPropertyChanged(nameof(LoopText));
        ToastService.Instance.Show(
            LanguageManager.Instance.Format("L.LoopRangeSelected", LoopStartText, LoopEndText, FormatTime(b - a)),
            ToastKind.Success);
    }

    private void ToggleAbLoop()
    {
        if (LoopStartMs is null || LoopEndMs is null)
        {
            ToastService.Instance.Show(LanguageManager.Instance.Get("L.AbLoopNotSet"), ToastKind.Warning);
            return;
        }
        IsAbLoopEnabled = !IsAbLoopEnabled;
        if (IsAbLoopEnabled)
        {
            _seekTimer.Stop();
            _hasPendingSeek = false;
            _lastLoopSeekTick = Environment.TickCount64;
            PerformSeek(LoopStartMs.Value);
            PlayIfPaused();
        }
        OnPropertyChanged(nameof(LoopText));
        OnPropertyChanged(nameof(LoopStartText));
        OnPropertyChanged(nameof(LoopEndText));
        ToastService.Instance.Show(LoopText, ToastKind.Info);
    }

    private void ClearLoop()
    {
        IsAbLoopEnabled = false;
        LoopStartMs = null;
        LoopEndMs = null;
        SaveSegmentCommand.RaiseCanExecuteChanged();
        SaveRedactedSegmentCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(LoopText));
        ToastService.Instance.Show(LanguageManager.Instance.Get("L.LoopCleared"), ToastKind.Info);
    }

    private void PlayIfPaused()
    {
        if (CurrentEngine is null || CurrentEngine.IsPlaying) return;
        foreach (ChannelView channel in Channels) channel.Engine.Play();
        if (Channels.Count == 0) CurrentEngine.Play();
    }

    // ------------------------------------------------------------------ bookmarks / time jump
    private void LoadBookmarksForCurrentFile()
    {
        Bookmarks.Clear();
        if (string.IsNullOrWhiteSpace(_originalPath)) return;
        foreach (TimelineBookmark item in BookmarkStorageService.Load(_originalPath))
            Bookmarks.Add(item);
    }

    public void SaveBookmarksNow()
    {
        if (!string.IsNullOrWhiteSpace(_originalPath))
            BookmarkStorageService.Save(_originalPath, Bookmarks);
    }

    private void AddBookmark()
    {
        if (CurrentEngine is null) return;
        long pos = _hasPendingSeek ? _pendingSeekMs : CurrentEngine.PositionMs;
        double fps = _fps > 0 ? _fps : (CurrentEngine.Fps > 0 ? CurrentEngine.Fps : 30.0);
        long frame = (long)Math.Round(pos / 1000d * fps);
        string channelTitle = ActiveChannel?.ShortTitle ?? "CH 1";

        var bookmark = new TimelineBookmark
        {
            PositionMs = pos,
            FrameNumber = frame,
            ChannelTitle = channelTitle,
            Label = $"#{Bookmarks.Count + 1}"
        };

        int insertAt = 0;
        while (insertAt < Bookmarks.Count && Bookmarks[insertAt].PositionMs <= pos)
            insertAt++;
        Bookmarks.Insert(insertAt, new TimelineBookmark
        {
            PositionMs = bookmark.PositionMs,
            FrameNumber = bookmark.FrameNumber,
            ChannelTitle = bookmark.ChannelTitle,
            ChannelIndex = ActiveChannel?.Index ?? 0,
            Label = bookmark.Label
        });
        ReindexBookmarks();
        SaveBookmarksNow();

        // Bookmarks now live in the left navigator next to the loud-sound list.
        IsNavigatorOpen = true;
        NavigatorTabIndex = 1;
        ToastService.Instance.ShowFormat("L.BookmarkAdded", ToastKind.Success, bookmark.TimeText);
    }

    private void RemoveBookmark(TimelineBookmark? bookmark)
    {
        if (bookmark is null) return;
        if (Bookmarks.Remove(bookmark))
        {
            ReindexBookmarks();
            SaveBookmarksNow();
        }
    }

    private void ReindexBookmarks()
    {
        for (int i = 0; i < Bookmarks.Count; i++)
            Bookmarks[i].Label = $"#{i + 1}";
    }

    private void JumpToBookmark(TimelineBookmark? bookmark)
    {
        if (bookmark is null || CurrentEngine is null) return;
        if (bookmark.ChannelIndex >= 0 && bookmark.ChannelIndex < Channels.Count && ActiveChannel != Channels[bookmark.ChannelIndex])
            ActiveChannel = Channels[bookmark.ChannelIndex];
        _seekTimer.Stop();
        _hasPendingSeek = false;
        PerformSeek(bookmark.PositionMs);
    }

    private void SetBookmarkAsLoopA(TimelineBookmark? bookmark)
    {
        if (bookmark is null || !HasMedia) return;
        LoopStartMs = Math.Max(0, bookmark.PositionMs);
        if (LoopEndMs is long end && end <= LoopStartMs) LoopEndMs = null;
        SaveSegmentCommand.RaiseCanExecuteChanged();
        SaveRedactedSegmentCommand.RaiseCanExecuteChanged();
        ToastService.Instance.Show(LanguageManager.Instance.Format("L.LoopASet", LoopStartText), ToastKind.Info);
    }

    private void SetBookmarkAsLoopB(TimelineBookmark? bookmark)
    {
        if (bookmark is null || !HasMedia) return;
        long target = Math.Max(0, bookmark.PositionMs);
        if (LoopStartMs is null)
        {
            ToastService.Instance.Show(LanguageManager.Instance.Get("L.LoopNeedA"), ToastKind.Warning);
            return;
        }
        if (target <= LoopStartMs.Value)
        {
            LoopEndMs = LoopStartMs.Value;
            LoopStartMs = target;
        }
        else
        {
            LoopEndMs = target;
        }
        SaveSegmentCommand.RaiseCanExecuteChanged();
        SaveRedactedSegmentCommand.RaiseCanExecuteChanged();
        ToastService.Instance.Show(LanguageManager.Instance.Format("L.LoopBSet", LoopEndText), ToastKind.Info);
    }

    private void StepBookmark(int direction)
    {
        if (Bookmarks.Count == 0 || CurrentEngine is null || direction == 0) return;
        long current = CurrentEngine.PositionMs;
        TimelineBookmark? target = direction > 0
            ? Bookmarks.FirstOrDefault(b => b.PositionMs > current + 50) ?? Bookmarks.FirstOrDefault()
            : Bookmarks.LastOrDefault(b => b.PositionMs < current - 50) ?? Bookmarks.LastOrDefault();
        if (target is not null) JumpToBookmark(target);
    }

    private void ExportBookmarks()
    {
        if (Bookmarks.Count == 0 || string.IsNullOrWhiteSpace(_originalPath)) return;
        var dialog = new SaveFileDialog
        {
            Title = LanguageManager.Instance.Get("L.ExportBookmarks"),
            Filter = LanguageManager.Pick("Text (*.txt)|*.txt|CSV (Excel 호환, *.csv)|*.csv", "Text (*.txt)|*.txt|CSV (Excel, *.csv)|*.csv"),
            FileName = Path.GetFileNameWithoutExtension(_originalPath) + "_bookmarks.txt",
            InitialDirectory = Path.GetDirectoryName(_originalPath)
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            bool isCsv = string.Equals(Path.GetExtension(dialog.FileName), ".csv", StringComparison.OrdinalIgnoreCase);
            string report = isCsv
                ? BookmarkStorageService.BuildCsvText(_originalPath, _metadata, Bookmarks, FileStartKst)
                : BookmarkStorageService.BuildReportText(_originalPath, _metadata, Bookmarks, FileStartKst);
            File.WriteAllText(dialog.FileName, report, new UTF8Encoding(true));
            ToastService.Instance.ShowFormat("L.Saved", ToastKind.Success, dialog.FileName);
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    // ------------------------------------------------------------------ KST clock drift calibration
    public DateTime? FileStartKst
    {
        get => _fileStartKst;
        private set
        {
            if (Set(ref _fileStartKst, value))
            {
                OnPropertyChanged(nameof(HasFileStartKst));
                OnPropertyChanged(nameof(FileStartKstSummary));
                OnPropertyChanged(nameof(RealKstPositionText));
                ClearRealKstReferenceCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasFileStartKst => _fileStartKst.HasValue;

    public string FileStartKstSummary => _fileStartKst is DateTime kst
        ? LanguageManager.Pick($"기준 설정됨 · 파일 시작 = {kst:yyyy-MM-dd HH:mm:ss} (+09:00)", $"Set · file starts at {kst:yyyy-MM-dd HH:mm:ss} (+09:00)")
        : LanguageManager.Pick("미설정 (설정 시 캡처·북마크·PDF에 실제 KST 시각 병기)", "Not set (when set, captures, bookmarks and PDFs also show real KST time)");

    public string RealKstInputText
    {
        get => _realKstInputText;
        set => Set(ref _realKstInputText, value ?? string.Empty);
    }

    public string RealKstPositionText => FormatRealKst(PositionMs);

    public string FormatRealKst(long positionMs)
    {
        if (_fileStartKst is not DateTime kst) return string.Empty;
        return kst.AddMilliseconds(Math.Max(0, positionMs)).ToString("yyyy-MM-dd HH:mm:ss.fff") + " KST";
    }

    private void ApplyRealKstReference()
    {
        if (!HasMedia) return;
        string raw = _realKstInputText.Trim();
        if (!TryParseKstInput(raw, out DateTime parsed))
        {
            ToastService.Instance.Show(LanguageManager.Pick("형식 예: 2025-11-15 14:32:10 또는 14:32:10", "Format: 2025-11-15 14:32:10 or 14:32:10"), ToastKind.Warning);
            return;
        }
        long posMs = CurrentEngine?.PositionMs ?? _positionMs;
        FileStartKst = parsed.AddMilliseconds(-Math.Max(0, posMs));
        ToastService.Instance.Show(LanguageManager.Pick($"실제 시각 기준 적용됨 ({FileStartKst:yyyy-MM-dd HH:mm:ss} KST)", $"Real-time reference applied ({FileStartKst:yyyy-MM-dd HH:mm:ss} KST)"), ToastKind.Success);
    }

    private void ClearRealKstReference()
    {
        FileStartKst = null;
        RealKstInputText = string.Empty;
        ToastService.Instance.Show(LanguageManager.Pick("실제 시각(KST) 기준 보정을 초기화했습니다.", "Cleared the real-time (KST) reference."), ToastKind.Info);
    }

    private async Task AutoDetectOsdKstAsync()
    {
        IMediaPlayerEngine? engine = ActiveChannel?.Engine ?? CurrentEngine;
        if (engine is null) return;
        try
        {
            var bmp = await engine.CaptureBitmapAsync(captureZoomedRegion: false, infoBarText: null).ConfigureAwait(true);
            if (bmp is null)
            {
                ToastService.Instance.Show(LanguageManager.Pick("프레임 캡처에 실패했습니다.", "Couldn't capture the frame."), ToastKind.Warning);
                return;
            }
            var osd = await AI.KoreanPlateOcrService.Instance.ExtractOsdTimestampAsync(bmp).ConfigureAwait(true);
            if (!osd.Found)
            {
                ToastService.Instance.Show(LanguageManager.Pick("화면에서 OSD 시각(HH:MM:SS)을 자동 판독하지 못했습니다. 직접 입력하세요.", "Couldn't read an on-screen time (HH:MM:SS). Enter it yourself."), ToastKind.Warning);
                return;
            }

            DateTime baseDate = _metadata is { Created.Year: > 1990 } ? _metadata.Created.Date : DateTime.Today;
            DateTime detected = baseDate.AddSeconds(osd.TimeOfDaySeconds);
            RealKstInputText = detected.ToString("yyyy-MM-dd HH:mm:ss");
            long posMs = engine.PositionMs;
            FileStartKst = detected.AddMilliseconds(-Math.Max(0, posMs));
            ToastService.Instance.Show(LanguageManager.Pick($"OSD 시각 자동 인식: {osd.MatchedText} → 기준 적용 완료", $"On-screen time read: {osd.MatchedText} → reference applied"), ToastKind.Success);
        }
        catch (Exception ex)
        {
            AppLog.Warn("AutoDetectOsdKstAsync failed: " + ex.Message);
            ToastService.Instance.Show(LanguageManager.Pick("OSD 시각 판독 중 오류: ", "Error reading the on-screen time: ") + ex.Message, ToastKind.Warning);
        }
    }

    private bool TryParseKstInput(string raw, out DateTime parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string[] dateTimeFormats =
        {
            "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.fff",
            "yyyy/MM/dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss"
        };
        if (DateTime.TryParseExact(raw, dateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            return true;

        string[] timeFormats = { "HH:mm:ss", "HH:mm:ss.fff", "H:mm:ss", "HH:mm" };
        if (DateTime.TryParseExact(raw, timeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime tod))
        {
            DateTime baseDate = _metadata is { Created.Year: > 1990 } ? _metadata.Created.Date : DateTime.Today;
            parsed = baseDate.Add(tod.TimeOfDay);
            return true;
        }
        return DateTime.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.None, out parsed);
    }

    private void JumpToTime()
    {
        if (CurrentEngine is null) return;
        var dialog = new JumpToTimeWindow(CurrentEngine.PositionMs, DurationMs, Fps);
        if (WindowHelper.ShowDialogSafe(dialog) == true)
        {
            _seekTimer.Stop();
            _hasPendingSeek = false;
            PerformSeek(dialog.TargetMs);
        }
    }

    // ------------------------------------------------------------------ capture / clipboard / siblings
    private string? BuildCaptureInfoBarText(IMediaPlayerEngine engine, ChannelView? channel = null)
    {
        if (!CaptureIncludeInfoBar) return null;
        ChannelView? targetCh = channel ?? ActiveChannel;
        string name = !string.IsNullOrWhiteSpace(targetCh?.SourcePath)
            ? Path.GetFileName(targetCh.SourcePath)
            : (string.IsNullOrWhiteSpace(CurrentFileName) ? "video" : CurrentFileName);
        string time = FormatTime(engine.PositionMs);
        string realKst = FormatRealKst(engine.PositionMs);
        string timeWithKst = string.IsNullOrEmpty(realKst) ? time : $"{time} ({realKst})";
        string frame = $"F{engine.CurrentFrame:N0} [{(engine.IsCurrentFrameKeyframe ? "I" : "P/B")}]";
        string chLabel = targetCh is not null ? $"{targetCh.Badge} {targetCh.ShortTitle}" : "CH 1";
        bool isExternalDiffFile = targetCh is { IsExternalFile: true } &&
                                  !string.IsNullOrWhiteSpace(targetCh.SourcePath) &&
                                  !string.Equals(targetCh.SourcePath, _originalPath, StringComparison.OrdinalIgnoreCase);
        string sha = isExternalDiffFile
            ? LanguageManager.Pick("외부채널", "external")
            : (_metadata is { HashesReady: true } && _metadata.Sha256.Length >= 12
                ? $"SHA256:{_metadata.Sha256[..12]}"
                : "SHA256:pending");
        return $"{name} | {timeWithKst} | {frame} | {chLabel} | {sha}";
    }

    private async Task CopyFrameToClipboardAsync()
    {
        IMediaPlayerEngine? engine = ActiveChannel?.Engine ?? CurrentEngine;
        if (engine is null) return;
        try
        {
            bool zoomed = _settings.Current.CaptureMode == CaptureMode.ZoomedRegion &&
                          engine is MediaEngineBase { ZoomFactor: > 1.0001 };
            string? infoBar = BuildCaptureInfoBarText(engine);
            System.Windows.Media.Imaging.BitmapSource? bitmap =
                await engine.CaptureBitmapAsync(zoomed, infoBar, adjustments: _colorAdjustments.Clone()).ConfigureAwait(true);
            if (bitmap is null)
            {
                SetError(LanguageManager.Instance.Get("L.OpenFailed"));
                return;
            }
            if (!SafeClipboard.TrySetImage(bitmap))
            {
                SetError(LanguageManager.Instance.Get("L.ClipboardBusy"));
                return;
            }
            SetStatus("L.Copied");
            ToastService.Instance.ShowLocalized("L.CaptureCopied", ToastKind.Success);
        }
        catch (Exception ex)
        {
            AppLog.Error("Clipboard frame copy failed", ex);
            SetError(LanguageManager.Instance.Format("L.Failed", ex.Message));
        }
    }

    private async Task CaptureAsync()
    {
        if (CaptureWithRedaction)
        {
            await CaptureWithRedactionAsync().ConfigureAwait(true);
            return;
        }

        IMediaPlayerEngine? engine = ActiveChannel?.Engine ?? CurrentEngine;
        if (engine is null) return;
        ColorAdjustments color = _colorAdjustments.Clone();
        CaptureMode mode = _settings.Current.CaptureMode;
        CaptureImageFormat format = _settings.Current.CaptureFormat;
        MultiChannelCaptureScope scope = Channels.Count > 1
            ? _settings.Current.MultiChannelCaptureScope
            : MultiChannelCaptureScope.ActiveChannelOnly;
        string directory = AppPaths.DefaultCaptureDirectory;
        string? infoBar = BuildCaptureInfoBarText(engine);
        var saved = new List<string>();

        try
        {
            if (scope == MultiChannelCaptureScope.CompositeGrid && Channels.Count > 1)
            {
                System.Windows.Media.Imaging.BitmapSource? gridBmp =
                    await CaptureChannelGridBitmapAsync(infoBar, color).ConfigureAwait(true);
                if (gridBmp is not null)
                {
                    Directory.CreateDirectory(directory);
                    string outPath = MediaEngineBase.MakeUniqueFilePath(
                        Path.Combine(directory, BuildSuggestedCaptureBaseName("grid") + format.ToExtension()));
                    MediaEngineBase.SaveBitmap(gridBmp, outPath, format);
                    saved.Add(outPath);
                }
            }
            else if (scope == MultiChannelCaptureScope.AllChannelsSeparate && Channels.Count > 1)
            {
                foreach (ChannelView ch in Channels)
                {
                    string? chInfo = BuildCaptureInfoBarText(ch.Engine, ch);
                    saved.Add(await ch.Engine.CaptureFrameAsync(directory, format, false, chInfo, color).ConfigureAwait(true));
                }
            }
            else
            {
                bool isZoomed = engine is MediaEngineBase { ZoomFactor: > 1.0001 };
                if (mode is CaptureMode.FullFrame or CaptureMode.Both || (mode == CaptureMode.ZoomedRegion && !isZoomed))
                    saved.Add(await engine.CaptureFrameAsync(directory, format, false, infoBar, color).ConfigureAwait(true));

                if (mode is CaptureMode.ZoomedRegion or CaptureMode.Both && isZoomed)
                    saved.Add(await engine.CaptureFrameAsync(directory, format, true, infoBar, color).ConfigureAwait(true));
            }

            if (saved.Count == 0)
            {
                SetError(LanguageManager.Instance.Get("L.OpenFailed"));
                return;
            }

            LastCapturePath = saved[0];
            RecordWorkspaceAction(LanguageManager.Instance.Get("L.SaveCapture"));
            string summary = string.Join(", ", saved.Select(Path.GetFileName));
            SetStatus("L.CaptureSaved", summary);
            ToastService.Instance.ShowFormat("L.CaptureSaved", ToastKind.Success, summary);
        }
        catch (Exception ex)
        {
            AppLog.Error("Capture failed", ex);
            SetError(LanguageManager.Instance.Format("L.Failed", ex.Message));
        }
    }

    private async Task CaptureWithRedactionAsync()
    {
        IMediaPlayerEngine? engine = ActiveChannel?.Engine ?? CurrentEngine;
        if (engine is null) return;
        string? infoBar = BuildCaptureInfoBarText(engine);
        CaptureImageFormat format = _settings.Current.CaptureFormat;
        string directory = AppPaths.DefaultCaptureDirectory;
        ColorAdjustments color = _colorAdjustments.Clone();
        bool useGrid = Channels.Count > 1 && _settings.Current.MultiChannelCaptureScope != MultiChannelCaptureScope.ActiveChannelOnly;

        try
        {
            System.Windows.Media.Imaging.BitmapSource? frame = useGrid
                ? await CaptureChannelGridBitmapAsync(infoBar: null, color).ConfigureAwait(true)
                : await engine.CaptureBitmapAsync(
                    captureZoomedRegion: _settings.Current.CaptureMode == CaptureMode.ZoomedRegion && engine is MediaEngineBase { ZoomFactor: > 1.0001 },
                    infoBarText: null, adjustments: color).ConfigureAwait(true);

            if (frame is null)
            {
                SetError(LanguageManager.Instance.Get("L.OpenFailed"));
                return;
            }

            string suggested = BuildSuggestedCaptureBaseName(useGrid ? "grid" : (ActiveChannel?.Badge.Replace(" ", "") ?? "CH1"));
            string activeSourcePath = !string.IsNullOrWhiteSpace(ActiveChannel?.SourcePath) ? ActiveChannel!.SourcePath : _playbackPath;
            long activeStartMs = useGrid ? Math.Max(0, PositionMs) : Math.Max(0, PositionMs + (ActiveChannel?.TimeOffsetMs ?? 0));
            List<RedactedChannelSource>? gridSources = useGrid ? BuildRedactedChannelSources() : null;
            var win = new RedactionExportWindow(
                frame,
                RedactionExportKind.ImageCapture,
                suggested,
                directory,
                imageFormat: format,
                infoBarText: infoBar,
                sourceVideoPath: activeSourcePath,
                startMs: activeStartMs,
                multiChannels: gridSources,
                writeIntegrityFile: ExportWriteIntegrityFile,
                fileStartKst: FileStartKst,
                singleChannel: BuildRedactedChannelSource(ActiveChannel, color));

            if (WindowHelper.ShowDialogSafe(win) == true && win.ExportSucceeded && !string.IsNullOrWhiteSpace(win.SavedOutputPath))
            {
                LastCapturePath = win.SavedOutputPath;
                string name = Path.GetFileName(win.SavedOutputPath);
                SetStatus("L.CaptureSaved", name);
                ToastService.Instance.ShowFormat("L.CaptureSaved", ToastKind.Success, name);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("CaptureWithRedactionAsync failed", ex);
            SetError(LanguageManager.Instance.Format("L.Failed", ex.Message));
        }
    }

    private async Task<System.Windows.Media.Imaging.BitmapSource?> CaptureChannelGridBitmapAsync(string? infoBar, ColorAdjustments color)
    {
        if (Channels.Count == 0) return null;
        var tiles = new List<(string Label, System.Windows.Media.Imaging.BitmapSource Frame)>(Channels.Count);
        foreach (ChannelView ch in Channels.Take(4).ToArray())
        {
            System.Windows.Media.Imaging.BitmapSource? bmp =
                await ch.Engine.CaptureBitmapAsync(captureZoomedRegion: false, infoBarText: null, adjustments: color).ConfigureAwait(true);
            if (bmp is null) return null;
            tiles.Add(($"{ch.Badge} {ch.ShortTitle}", bmp));
        }
        return MultiChannelHelper.ComposeChannelGridBitmap(tiles, infoBar);
    }

    private string BuildSuggestedCaptureBaseName(string tag)
    {
        string stem = string.IsNullOrWhiteSpace(_originalPath) ? "capture" : Path.GetFileNameWithoutExtension(_originalPath);
        if (stem.Length > 60) stem = stem[..60];
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, PositionMs));
        return $"{stem}_{(int)ts.TotalHours:00}{ts.Minutes:00}{ts.Seconds:00}_{ts.Milliseconds:000}_{tag}";
    }

    private async Task OpenSiblingAsync(int direction)
    {
        if (string.IsNullOrWhiteSpace(_originalPath) || IsBusy || direction == 0) return;
        string? dir = Path.GetDirectoryName(_originalPath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

        string currentPath = _originalPath;
        string? target = await Task.Run(() =>
        {
            var supported = new HashSet<string>(ProprietaryFormatProcessor.SupportedExtensions, StringComparer.OrdinalIgnoreCase);
            List<string> siblings = Directory.EnumerateFiles(dir)
                .Where(p => supported.Contains(Path.GetExtension(p)))
                .OrderBy(p => NaturalSortKey(Path.GetFileName(p)), StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (siblings.Count < 2) return null;
            int idx = siblings.FindIndex(p => string.Equals(p, currentPath, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return null;
            int nextIdx = idx + Math.Sign(direction);
            if (nextIdx < 0 || nextIdx >= siblings.Count) return null;
            return siblings[nextIdx];
        }).ConfigureAwait(true);

        if (target is null)
        {
            ToastService.Instance.ShowLocalized(direction < 0 ? "L.NoPrevClip" : "L.NoNextClip", ToastKind.Info);
            return;
        }
        await OpenFileAsync(target, rememberDirectory: true);
    }

    private static string NaturalSortKey(string fileName)
        => Regex.Replace(fileName, @"\d+", m => m.Value.PadLeft(12, '0'));

    private void CopyHashes()
    {
        if (_metadata is null) return;
        if (SafeClipboard.TrySetText($"MD5: {_metadata.Md5}{Environment.NewLine}SHA-256: {_metadata.Sha256}"))
            SetStatus("L.Copied");
        else
            SetError(LanguageManager.Instance.Get("L.ClipboardBusy"));
    }

    // ------------------------------------------------------------------ save / external
    private async Task SaveStandardAsync()
    {
        if (!IsMediaOpen()) return;
        var dialog = new SaveFileDialog
        {
            Title = LanguageManager.Instance.Get("L.MenuSaveStandard"),
            Filter = "MP4 (*.mp4)|*.mp4",
            FileName = Path.GetFileNameWithoutExtension(_originalPath) + "_standard.mp4",
            InitialDirectory = Path.GetDirectoryName(_originalPath)
        };
        if (dialog.ShowDialog() != true) return;

        IsBusy = true;
        IsBusyIndeterminate = false;
        BusyProgress = 0;
        SetBusy("L.Remuxing");
        SetStatus("L.Remuxing");
        try
        {
            var progress = new Progress<ProcessingProgress>(p =>
            {
                BusyProgress = p.Percent;
                SetStatus(p.StatusKey);
            });
            ProcessingResult result = await _processor.ConvertToStandardAsync(
                _originalPath, dialog.FileName, _durationMs, progress).ConfigureAwait(true);
            if (result.Success)
            {
                if (ExportWriteIntegrityFile)
                    await WriteIntegrityCertificateAsync(dialog.FileName, null, null, result.UsedRemux ? "Stream copy (lossless)" : "Carved & remuxed").ConfigureAwait(true);
                SetStatus("L.Saved", dialog.FileName);
                ToastService.Instance.ShowFormat("L.Saved", ToastKind.Success, dialog.FileName);
            }
            else
            {
                SetError(LanguageManager.Instance.Format("L.PreprocessFailed") + Environment.NewLine + result.Message);
            }
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
        finally
        {
            IsBusy = false;
            IsBusyIndeterminate = false;
            UpdateAllCommandStates();
        }
    }

    private async Task SaveSegmentAsync()
    {
        if (CaptureWithRedaction)
        {
            await SaveRedactedSegmentAsync().ConfigureAwait(true);
            return;
        }

        if (LoopStartMs is not long start || LoopEndMs is not long end || end <= start)
        {
            ToastService.Instance.Show(LanguageManager.Instance.Get("L.SegmentNeedAb"), ToastKind.Warning);
            return;
        }
        if (string.IsNullOrEmpty(_playbackPath)) return;

        bool exportGrid = Channels.Count > 1 && MultiChannelCaptureScope == MultiChannelCaptureScope.CompositeGrid;
        string exportScope = exportGrid ? LanguageManager.Pick($"전체 채널 격자 ({Math.Min(Channels.Count, 4)}채널)", $"All channels in a grid ({Math.Min(Channels.Count, 4)})")
            : ActiveChannel?.Badge is { } badge ? LanguageManager.Pick($"{badge}만", $"{badge} only") : LanguageManager.Pick("현재 영상", "Current video");
        var dialog = new SaveFileDialog
        {
            Title = LanguageManager.Pick($"{LanguageManager.Instance.Get("L.SaveSegment")} · {exportScope} · {FormatTime(start)}–{FormatTime(end)} · 가림 없음", $"{LanguageManager.Instance.Get("L.SaveSegment")} · {exportScope} · {FormatTime(start)}–{FormatTime(end)} · no masking"),
            Filter = "MP4 (*.mp4)|*.mp4",
            FileName = $"{Path.GetFileNameWithoutExtension(_originalPath)}{(exportGrid ? $"_{Channels.Count}ch_grid" : "")}_segment_{start / 1000}_{end / 1000}.mp4",
            InitialDirectory = Path.GetDirectoryName(_originalPath)
        };
        if (dialog.ShowDialog() != true) return;

        IsBusy = true;
        IsBusyIndeterminate = exportGrid;
        BusyProgress = 0;
        SetBusy("L.SegmentExporting");
        try
        {
            ProcessingResult result;
            if (exportGrid)
            {
                List<RedactedChannelSource> sources = BuildRedactedChannelSources();
                FfmpegRunner.Result gridRes = await MultiChannelHelper
                    .ExportMultiChannelGridVideoAsync(sources, start, end, null, dialog.FileName)
                    .ConfigureAwait(true);
                result = new ProcessingResult
                {
                    Success = gridRes.Success,
                    OutputPath = dialog.FileName,
                    ExtractedChannels = sources.Count,
                    Message = gridRes.Success ? $"{sources.Count}ch grid muxed" : gridRes.Message
                };
            }
            else
            {
                var progress = new Progress<ProcessingProgress>(p =>
                {
                    BusyProgress = p.Percent;
                    SetStatus(p.StatusKey);
                });
                ChannelView? active = ActiveChannel;
                string srcPath = !string.IsNullOrWhiteSpace(active?.SourcePath) ? active.SourcePath : _playbackPath;
                long off = active?.TimeOffsetMs ?? 0;
                int? channelOrdinal = Channels.Count > 1 && active is { IsExternalFile: false } ? active.Track.Ordinal : null;
                result = await _processor.ExportSegmentAsync(
                    srcPath, dialog.FileName, Math.Max(0, start + off), Math.Max(500, end + off), progress,
                    videoStreamOrdinal: channelOrdinal, adjustments: BuildRedactedChannelSource(active).Color).ConfigureAwait(true);
            }

            if (result.Success)
            {
                if (ExportWriteIntegrityFile)
                    await WriteIntegrityCertificateAsync(dialog.FileName, start, end, result.Message).ConfigureAwait(true);
                RecordWorkspaceAction($"{LanguageManager.Instance.Get("L.SaveSegment")} · {Path.GetFileName(dialog.FileName)}");
                ToastService.Instance.ShowFormat("L.SegmentSaved", ToastKind.Success, dialog.FileName);
                SetStatus("L.SegmentSaved", dialog.FileName);
            }
            else
            {
                ToastService.Instance.Show(LanguageManager.Instance.Format("L.Failed", result.Message), ToastKind.Error);
            }
        }
        catch (Exception ex)
        {
            ToastService.Instance.Show(LanguageManager.Instance.Format("L.Failed", ex.Message), ToastKind.Error);
        }
        finally
        {
            IsBusy = false;
            IsBusyIndeterminate = false;
            UpdateAllCommandStates();
        }
    }

    private async Task SaveAutomaticPersonRedactionAsync()
    {
        IMediaPlayerEngine? engine = ActiveChannel?.Engine ?? CurrentEngine;
        if (engine is null || string.IsNullOrWhiteSpace(_playbackPath)) return;

        bool grid = Channels.Count > 1 && MultiChannelCaptureScope == MultiChannelCaptureScope.CompositeGrid;
        IReadOnlyList<RedactedChannelSource> sources = grid
            ? Channels.Select(channel => BuildRedactedChannelSource(channel)).ToList()
            : new[] { BuildRedactedChannelSource(ActiveChannel) with { OffsetMs = 0 } };
        (long Start, long End)? range = null;
        if (LoopStartMs is long start && LoopEndMs is long end && end > start)
        {
            long offset = grid ? 0 : ActiveChannel?.TimeOffsetMs ?? 0;
            long adjustedStart = Math.Max(0, start + offset);
            long adjustedEnd = Math.Min(grid ? DurationMs : engine.DurationMs, end + offset);
            if (adjustedEnd > adjustedStart) range = (adjustedStart, adjustedEnd);
        }
        var window = new AutomaticPersonRedactionWindow(sources, grid ? DurationMs : engine.DurationMs,
            _originalPath, ExportWriteIntegrityFile, range);
        bool openSaved = WindowHelper.ShowDialogSafe(window) == true;
        if (File.Exists(window.SavedPath))
        {
            RecordWorkspaceAction($"{LanguageManager.Instance.Get("L.AutoPersonBlur")} · {Path.GetFileName(window.SavedPath)}");
            if (openSaved) await OpenFileAsync(window.SavedPath).ConfigureAwait(true);
        }
    }

    private async Task SaveRedactedSegmentAsync()
    {
        if (LoopStartMs is not long start || LoopEndMs is not long end || end <= start)
        {
            ToastService.Instance.Show(LanguageManager.Instance.Get("L.SegmentNeedAb"), ToastKind.Warning);
            return;
        }
        IMediaPlayerEngine? engine = ActiveChannel?.Engine ?? CurrentEngine;
        if (engine is null || string.IsNullOrEmpty(_playbackPath)) return;

        ColorAdjustments color = _colorAdjustments.Clone();
        bool useGrid = Channels.Count > 1 && MultiChannelCaptureScope == MultiChannelCaptureScope.CompositeGrid;
        try
        {
            System.Windows.Media.Imaging.BitmapSource? frame = useGrid
                ? await CaptureChannelGridBitmapAsync(infoBar: null, color).ConfigureAwait(true)
                : await engine.CaptureBitmapAsync(captureZoomedRegion: false, infoBarText: null, adjustments: color).ConfigureAwait(true);
            if (frame is null)
            {
                SetError(LanguageManager.Instance.Get("L.OpenFailed"));
                return;
            }

            List<RedactedChannelSource>? gridSources = useGrid ? BuildRedactedChannelSources(color) : null;
            ChannelView? active = ActiveChannel;
            string singlePath = !string.IsNullOrWhiteSpace(active?.SourcePath) ? active.SourcePath : _playbackPath;
            long singleOff = active?.TimeOffsetMs ?? 0;
            long exportStartMs = useGrid ? Math.Max(0, start) : Math.Max(0, start + singleOff);
            long exportEndMs = useGrid
                ? Math.Max(exportStartMs + 500, end)
                : Math.Max(exportStartMs + 500, end + singleOff);

            var win = new RedactionExportWindow(
                frame,
                RedactionExportKind.SegmentVideo,
                $"{Path.GetFileNameWithoutExtension(_originalPath)}_{start / 1000}_{end / 1000}",
                Path.GetDirectoryName(_originalPath) ?? AppPaths.DefaultCaptureDirectory,
                sourceVideoPath: singlePath,
                startMs: exportStartMs,
                endMs: exportEndMs,
                multiChannels: gridSources,
                writeIntegrityFile: ExportWriteIntegrityFile,
                fileStartKst: FileStartKst,
                singleChannel: BuildRedactedChannelSource(active, color));

            if (WindowHelper.ShowDialogSafe(win) == true && win.ExportSucceeded && !string.IsNullOrWhiteSpace(win.SavedOutputPath))
            {
                ToastService.Instance.ShowFormat("L.SegmentSaved", ToastKind.Success, win.SavedOutputPath);
                SetStatus("L.SegmentSaved", win.SavedOutputPath);
            }
        }
        catch (Exception ex)
        {
            ToastService.Instance.Show(LanguageManager.Instance.Format("L.Failed", ex.Message), ToastKind.Error);
        }
    }

    private List<RedactedChannelSource> BuildRedactedChannelSources(ColorAdjustments? color = null) =>
        Channels.Take(4).Select(channel => BuildRedactedChannelSource(channel, color)).ToList();

    private RedactedChannelSource BuildRedactedChannelSource(ChannelView? channel, ColorAdjustments? color = null) => new(
        string.IsNullOrWhiteSpace(channel?.SourcePath) ? _playbackPath : channel.SourcePath,
        channel?.TimeOffsetMs ?? 0,
        channel is { IsExternalFile: false } ? channel.Track.Ordinal : 0,
        channel?.Badge ?? CurrentFileName,
        (color ?? _colorAdjustments).ForOutput((channel?.Engine ?? CurrentEngine) is VlcCompatibilityEngine));

    private Task SaveProjectSessionAsync()
    {
        if (string.IsNullOrWhiteSpace(_originalPath)) return Task.CompletedTask;
        var dialog = new SaveFileDialog
        {
            Title = LanguageManager.Pick("분석 작업 세션 저장 (.ftvproj)", "Save work session (.ftvproj)"),
            Filter = LanguageManager.Pick("FreedomToVideo 작업 (*.ftvproj)|*.ftvproj", "FreedomToVideo session (*.ftvproj)|*.ftvproj"),
            FileName = Path.GetFileNameWithoutExtension(_originalPath) + ".ftvproj",
            InitialDirectory = Path.GetDirectoryName(_originalPath) ?? AppPaths.DefaultCaptureDirectory
        };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;

        try
        {
            var data = new ProjectSessionData
            {
                PrimaryFilePath = _originalPath,
                PositionMs = PositionMs,
                LoopStartMs = LoopStartMs,
                LoopEndMs = LoopEndMs,
                IsAbLoopEnabled = IsAbLoopEnabled,
                ColorAdjustments = _colorAdjustments.Clone(),
                RotationDegrees = RotationDegrees,
                FlipHorizontal = FlipHorizontal,
                FlipVertical = FlipVertical,
                FileStartKst = FileStartKst,
                Bookmarks = Bookmarks.ToList(),
                Channels = Channels.Select(ch => new ProjectChannelEntry
                {
                    FilePath = string.IsNullOrWhiteSpace(ch.SourcePath) ? _originalPath : ch.SourcePath,
                    TimeOffsetMs = ch.TimeOffsetMs,
                    TrackId = ch.Track.Id
                }).ToList()
            };
            ProjectSessionService.Save(dialog.FileName, data);
            ToastService.Instance.ShowFormat("L.Saved", ToastKind.Success, Path.GetFileName(dialog.FileName));
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
        return Task.CompletedTask;
    }

    private async Task LoadProjectSessionAsync()
    {
        if (IsBusy) return;
        var dialog = new OpenFileDialog
        {
            Title = LanguageManager.Pick("분석 작업 세션 불러오기 (.ftvproj)", "Open work session (.ftvproj)"),
            Filter = LanguageManager.Pick("FreedomToVideo 작업 (*.ftvproj)|*.ftvproj", "FreedomToVideo session (*.ftvproj)|*.ftvproj"),
            CheckFileExists = true,
            Multiselect = false,
            InitialDirectory = Directory.Exists(_settings.Current.LastDirectory)
                ? _settings.Current.LastDirectory
                : AppPaths.DefaultCaptureDirectory
        };
        if (dialog.ShowDialog() != true) return;
        await LoadProjectSessionFromPathAsync(dialog.FileName).ConfigureAwait(true);
    }

    public async Task LoadProjectSessionFromPathAsync(string sessionPath)
    {
        if (IsBusy || string.IsNullOrWhiteSpace(sessionPath) || !File.Exists(sessionPath)) return;
        try
        {
            ProjectSessionData data = ProjectSessionService.Load(sessionPath);
            List<string> paths = data.Channels
                .Select(c => c.FilePath)
                .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (paths.Count == 0 && File.Exists(data.PrimaryFilePath))
                paths.Add(data.PrimaryFilePath);
            if (paths.Count == 0)
            {
                ToastService.Instance.Show(LanguageManager.Pick("프로젝트에 연결된 원본 영상 파일을 찾을 수 없습니다.", "Can't find the source video linked to this session."), ToastKind.Warning);
                return;
            }

            List<long> offsets = paths.Select(p =>
                data.Channels.FirstOrDefault(c => string.Equals(c.FilePath, p, StringComparison.OrdinalIgnoreCase))?.TimeOffsetMs ?? 0L).ToList();

            await OpenMultiChannelFilesAsync(paths, rememberDirectory: true, initialOffsets: offsets).ConfigureAwait(true);
            if (!IsMediaOpen()) return;

            _colorAdjustments = data.ColorAdjustments?.Clone() ?? new ColorAdjustments();
            NotifyColorPropertiesChanged();
            ApplyColorAdjustments();
            RotationDegrees = data.RotationDegrees;
            FlipHorizontal = data.FlipHorizontal;
            FlipVertical = data.FlipVertical;
            ApplyVideoTransform();
            LoopStartMs = data.LoopStartMs;
            LoopEndMs = data.LoopEndMs;
            IsAbLoopEnabled = data.IsAbLoopEnabled;
            FileStartKst = data.FileStartKst;
            if (data.FileStartKst is DateTime kst)
                RealKstInputText = kst.ToString("yyyy-MM-dd HH:mm:ss");
            SaveSegmentCommand.RaiseCanExecuteChanged();
            SaveRedactedSegmentCommand.RaiseCanExecuteChanged();
            if (data.Bookmarks is { Count: > 0 })
            {
                Bookmarks.Clear();
                foreach (TimelineBookmark bm in data.Bookmarks) Bookmarks.Add(bm);
                SaveBookmarksNow();
            }
            if (data.PositionMs > 0) PerformSeek(data.PositionMs);
            ToastService.Instance.Show(LanguageManager.Pick($"작업 세션을 복원했습니다: {Path.GetFileName(sessionPath)}", $"Session restored: {Path.GetFileName(sessionPath)}"), ToastKind.Success);
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    public bool HasCompletedTutorial => _settings.Current.HasCompletedTutorial;

    public void MarkTutorialCompleted()
    {
        if (_settings.Current.HasCompletedTutorial) return;
        _settings.Current.HasCompletedTutorial = true;
        _settings.SaveDeferred();
        OnPropertyChanged(nameof(HasCompletedTutorial));
    }

    private void ShowBeginnerGuide()
    {
        var window = new BeginnerGuideWindow(
            ShowBeginnerTips,
            enabled => ShowBeginnerTips = enabled,
            () => RequestStartTutorial?.Invoke(this, EventArgs.Empty));
        WindowHelper.ShowDialogSafe(window);
    }

    private async Task RepairVideoAsync()
    {
        string targetPath = _originalPath;
        if (string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath))
        {
            var dialog = new OpenFileDialog
            {
                Title = LanguageManager.Instance.Get("L.RepairTitle"),
                Filter = $"{LanguageManager.Instance.Get("L.VideoFiles")}|{ProprietaryFormatProcessor.BuildOpenFileFilter()}|" +
                         $"{LanguageManager.Instance.Get("L.AllFiles")}|*.*",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog() != true) return;
            targetPath = dialog.FileName;
        }

        var repairWindow = new RepairVideoWindow(targetPath, autoStart: true);
        if (WindowHelper.ShowDialogSafe(repairWindow) == true &&
            repairWindow.OpenRepairedRequested &&
            repairWindow.Result is { Success: true } repaired)
        {
            await OpenFileAsync(repaired.RepairedPath, rememberDirectory: false);
        }
    }

    private bool _isPlatePanelOpen;
    public bool IsPlatePanelOpen
    {
        get => _isPlatePanelOpen;
        set
        {
            if (!Set(ref _isPlatePanelOpen, value) || !value) return;
            IsColorPanelOpen = false;
            if (UseSingleSidePanel) IsMetadataDrawerOpen = false;
        }
    }

    private string _platePanelStatus = string.Empty;
    public string PlatePanelStatus
    {
        get => _platePanelStatus;
        private set => Set(ref _platePanelStatus, value);
    }

    private string _platePanelContext = string.Empty;
    public string PlatePanelContext
    {
        get => _platePanelContext;
        private set => Set(ref _platePanelContext, value);
    }

    private ObservableCollection<PlateDetection> _plateCandidates = new();
    public ObservableCollection<PlateDetection> PlateCandidates
    {
        get => _plateCandidates;
        private set => Set(ref _plateCandidates, value);
    }

    private readonly Dictionary<(int ChannelIndex, long SourcePositionMs), int> _plateDetections = new();

    internal IReadOnlyList<TimelinePlateMarker> TimelinePlateMarkers => _plateDetections
        .Select(entry =>
        {
            int index = entry.Key.ChannelIndex;
            ChannelView? channel = index >= 0 && index < Channels.Count ? Channels[index] : null;
            long offset = channel is not null && !ReferenceEquals(channel.Engine, CurrentEngine)
                ? channel.TimeOffsetMs : 0;
            return new TimelinePlateMarker(entry.Key.SourcePositionMs - offset, index, entry.Value);
        })
        .OrderBy(marker => marker.PositionMs)
        .ThenBy(marker => marker.ChannelIndex)
        .ToArray();

    internal void JumpToPlateMarker(TimelinePlateMarker marker)
    {
        if (!HasMedia || IsBusy) return;
        if (marker.ChannelIndex >= 0 && marker.ChannelIndex < Channels.Count)
            ActiveChannel = Channels[marker.ChannelIndex];
        SeekToTimelineMs(marker.PositionMs);
    }

    private void RecordPlateDetection(ChannelView? channel, IMediaPlayerEngine engine, long sourcePositionMs,
        int count, CancellationToken cancellationToken)
    {
        if (count == 0 || _disposed || cancellationToken.IsCancellationRequested
            || (channel is null ? !ReferenceEquals(engine, CurrentEngine) : !Channels.Contains(channel))) return;

        var key = (channel?.Index ?? -1, sourcePositionMs);
        if (_plateDetections.TryGetValue(key, out int previous) && previous == count) return;
        _plateDetections[key] = count;
        OnPropertyChanged(nameof(TimelinePlateMarkers));
    }

    private async Task ReadPlatePanelAsync()
    {
        ChannelView? channel = ActiveChannel;
        IMediaPlayerEngine? engine = channel?.Engine ?? CurrentEngine;
        if (engine is null || IsBusy) return;
        long capturePositionMs = engine.PositionMs;
        IsBusy = true;
        IsBusyIndeterminate = true;
        IsPlatePanelOpen = true;
        PlateCandidates.Clear();
        PlatePanelContext = $"{ActiveChannelTitle} · {TimeSpan.FromMilliseconds(PositionMs):hh\\:mm\\:ss\\.fff}";
        PlatePanelStatus = LanguageManager.Instance.Get("L.PlateDetecting");
        CancellationToken ct = _openCts?.Token ?? CancellationToken.None;
        try
        {
            var frame = await engine.CaptureBitmapAsync(false, cancellationToken: ct, adjustments: _colorAdjustments.Clone());
            if (frame is null) throw new InvalidOperationException(LanguageManager.Instance.Get("L.OpenFailed"));
            PlateDetectionResult result = await LicensePlateDetectorService.Instance.DetectAsync(frame, 0.35f, ct);
            RecordPlateDetection(channel, engine, capturePositionMs, result.Detections.Count, ct);
            foreach (PlateDetection plate in result.Detections)
                await KoreanPlateOcrService.Instance.ReadDetectionAsync(frame, plate, ct);
            ct.ThrowIfCancellationRequested();
            PlateCandidates = new ObservableCollection<PlateDetection>(result.Detections);
            PlatePanelStatus = LanguageManager.Instance.Get(result.Detections.Count == 0 ? "L.PlateNoneFound" : "L.PlateCandidateReview");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("Plate panel recognition failed", ex);
            PlatePanelStatus = LanguageManager.Instance.Format("L.Failed", ex.Message);
        }
        finally
        {
            IsBusy = false;
            IsBusyIndeterminate = false;
            UpdateAllCommandStates();
        }
    }

    private async Task DetectPlatesAsync()
    {
        ChannelView? active = ActiveChannel;
        IMediaPlayerEngine? engine = active?.Engine ?? CurrentEngine;
        if (engine is null) return;
        long capturePositionMs = engine.PositionMs;
        CancellationToken ct = _openCts?.Token ?? CancellationToken.None;

        IsBusy = true;
        IsBusyIndeterminate = true;
        SetBusy("L.PlateDetecting");
        try
        {
            System.Windows.Media.Imaging.BitmapSource? frame =
                await engine.CaptureBitmapAsync(captureZoomedRegion: false, infoBarText: null, cancellationToken: ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            if (frame is null)
            {
                SetError(LanguageManager.Instance.Get("L.OpenFailed"));
                return;
            }

            IsBusy = false;
            IsBusyIndeterminate = false;
            string? infoFooter = BuildCaptureInfoBarText(engine);
            string chPath = !string.IsNullOrWhiteSpace(active?.SourcePath) ? active.SourcePath : _playbackPath;
            double chFps = engine.Fps > 0 ? engine.Fps : Fps;
            int ordinal = engine.VideoTracks.FirstOrDefault(t => t.Id == engine.SelectedTrackId)?.Ordinal ?? 0;
            var inspector = new PlateInspectorWindow(frame, CurrentFileName, infoFooter, chPath, capturePositionMs, chFps, ordinal);
            inspector.AutomaticDetectionCompleted += count => RecordPlateDetection(active, engine, capturePositionMs, count, ct);
            WindowHelper.ShowDialogSafe(inspector);
            if (!string.IsNullOrWhiteSpace(inspector.ConfirmedPlateSummary))
                _lastConfirmedPlateSummary = inspector.ConfirmedPlateSummary;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("DetectPlatesAsync failed", ex);
            SetError(LanguageManager.Instance.Format("L.Failed", ex.Message));
        }
        finally
        {
            IsBusy = false;
            IsBusyIndeterminate = false;
            UpdateAllCommandStates();
        }
    }

    private Task OpenForensicWorkbenchAsync() => OpenForensicWorkbenchAsync(null);

    private async Task OpenForensicWorkbenchAsync(AutoViolationEvent? explicitReview)
    {
        if (IsBusy) return;
        IMediaPlayerEngine? engine = ActiveChannel?.Engine ?? CurrentEngine;
        if (engine is null || !engine.IsOpen)
        {
            ToastService.Instance.ShowLocalized("L.NoFile", ToastKind.Info);
            return;
        }

        IsBusy = true;
        IsBusyIndeterminate = true;
        SetBusy("L.Processing");
        try
        {
            ChannelView? active = ActiveChannel;
            RedactedChannelSource source = BuildRedactedChannelSource(active);
            string chPath = source.SourcePath;
            long chOff = source.OffsetMs;
            long dur = Math.Max(1000, engine.DurationMs > 0 ? engine.DurationMs : DurationMs);
            bool hasExplicitRange = LoopStartMs is long loopStart && LoopEndMs is long loopEnd && loopEnd > loopStart;
            AutoViolationEvent? review = explicitReview ?? (hasExplicitRange ? null : FindAutoViolationAt(PositionMs));
            System.Windows.Media.Imaging.BitmapSource? frame = review is null
                ? await engine.CaptureBitmapAsync(captureZoomedRegion: false, infoBarText: null).ConfigureAwait(true)
                : await MediaEngineBase.GrabFrameViaFfmpegAsync(chPath, Math.Max(0, review.AnchorMs + chOff),
                    source.StreamOrdinal ?? 0).ConfigureAwait(true);
            if (frame is null)
            {
                SetError(LanguageManager.Instance.Get("L.OpenFailed"));
                return;
            }

            long startMs = review is not null ? Math.Max(0, review.StartMs + chOff)
                : LoopStartMs is long a && LoopEndMs is long b && b > a
                ? Math.Max(0, a + chOff)
                : Math.Max(0, PositionMs + chOff - 3000);
            long endMs = review is not null ? Math.Min(dur, Math.Max(startMs + 500, review.EndMs + chOff))
                : LoopStartMs is long a2 && LoopEndMs is long b2 && b2 > a2
                ? Math.Max(startMs + 500, b2 + chOff)
                : Math.Min(dur, Math.Max(startMs + 1000, PositionMs + chOff + 3000));

            IsBusy = false;
            IsBusyIndeterminate = false;
            var workbench = new ForensicWorkbenchWindow(
                chPath,
                CurrentFileName,
                frame,
                startMs,
                endMs,
                Metadata,
                Bookmarks.ToList(),
                initialPlateSummary: _lastConfirmedPlateSummary,
                fileStartKst: FileStartKst,
                redactionSource: source,
                autoViolationFocus: review,
                autoSpeedEvidence: review is not null && IsSpeedReview(review) ? SpeedEvidenceFor(review) : null);
            WindowHelper.ShowDialogSafe(workbench);
        }
        catch (Exception ex)
        {
            AppLog.Error("OpenForensicWorkbenchAsync failed", ex);
            SetError(LanguageManager.Instance.Format("L.Failed", ex.Message));
        }
        finally
        {
            IsBusy = false;
            IsBusyIndeterminate = false;
            UpdateAllCommandStates();
        }
    }

    private void ShowAbout()
    {
        WindowHelper.ShowDialogSafe(new AboutWindow());
    }

    private void OpenSbom()
    {
        string path = AppPaths.SbomPdfFile;
        if (!File.Exists(path))
        {
            ToastService.Instance.ShowLocalized("L.SbomMissing", ToastKind.Info);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    // ------------------------------------------------------------------ language / state
    private void ToggleLanguage()
    {
        LanguageManager.Instance.Toggle();
        _settings.Current.Language = LanguageManager.Instance.Current;
        _settings.Save();
    }

    private void RaiseLocalizedProperties()
    {
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(BusyText));
        OnPropertyChanged(nameof(PlayPauseText));
        OnPropertyChanged(nameof(FrameText));
        OnPropertyChanged(nameof(FrameTypeText));
        OnPropertyChanged(nameof(EngineChipText));
        OnPropertyChanged(nameof(EngineShortText));
        OnPropertyChanged(nameof(IsPrecisionText));
        OnPropertyChanged(nameof(ZoomText));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(CurrentFileName));
        OnPropertyChanged(nameof(LoopText));
        OnPropertyChanged(nameof(LoopStartText));
        OnPropertyChanged(nameof(LoopEndText));
        OnPropertyChanged(nameof(EstimatedSpeedText));
        OnPropertyChanged(nameof(ActiveChannelTitle));
        OnPropertyChanged(nameof(ThemeLabel));
        OnPropertyChanged(nameof(CaptureMode));
        OnPropertyChanged(nameof(CaptureFormat));
        OnPropertyChanged(nameof(GuideHintText));
        RefreshAutoViolationLocalization();
    }

    public string Title => LanguageManager.Instance.Get("L.AppTitle");

    private void SetStatus(string key, params object?[] args)
    {
        _statusKey = key;
        _statusArgs = args ?? Array.Empty<object?>();
        OnPropertyChanged(nameof(StatusMessage));
    }

    private void SetError(string message)
    {
        _statusKey = "L.Failed";
        _statusArgs = new object?[] { message };
        OnPropertyChanged(nameof(StatusMessage));
        ToastService.Instance.Show(LanguageManager.Instance.Format("L.Failed", message), ToastKind.Error);
        AppLog.Warn("UI error: " + message);
    }

    private void SetBusy(string key)
    {
        _busyKey = key;
        OnPropertyChanged(nameof(BusyText));
    }

    private void SyncFromEngine()
    {
        if (CurrentEngine is not { } engine) return;
        _syncing = true;
        try
        {
            // While a seek is queued/in flight, do not overwrite the target slider
            // position with the decoder's still-old position. On slower Windows 10
            // machines this made the thumb snap back and made seeking look broken.
            if (!_seekInProgress && !_hasPendingSeek)
                PositionMs = engine.PositionMs;
            DurationMs = engine.DurationMs;
            CurrentFrame = engine.CurrentFrame;
            TotalFrames = engine.TotalFrames;
            Fps = engine.Fps;
            IsKeyframe = engine.IsCurrentFrameKeyframe;
            IsPlaying = engine.IsPlaying;

            if (IsAbLoopEnabled && LoopStartMs is long a && LoopEndMs is long b && b > a &&
                PositionMs >= b && !_loopSeekInProgress && !_seekInProgress && !_hasPendingSeek &&
                Environment.TickCount64 - _lastLoopSeekTick >= 750)
            {
                _loopSeekInProgress = true;
                _lastLoopSeekTick = Environment.TickCount64;
                try { SeekAll(a); }
                finally { _loopSeekInProgress = false; }
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private static string FormatTime(long milliseconds)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return $"{(long)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds:000}";
    }

    private bool IsMediaOpen() => CurrentEngine?.IsOpen == true;

    private void UpdateAllCommandStates()
    {
        OnPropertyChanged(nameof(CanRunAutoViolationScan));
        OpenCommand.RaiseCanExecuteChanged();
        OpenPrevSiblingCommand.RaiseCanExecuteChanged();
        OpenNextSiblingCommand.RaiseCanExecuteChanged();
        CloseCommand.RaiseCanExecuteChanged();
        PlayPauseCommand.RaiseCanExecuteChanged();
        StopCommand.RaiseCanExecuteChanged();
        PrevFrameCommand.RaiseCanExecuteChanged();
        NextFrameCommand.RaiseCanExecuteChanged();
        PrevKeyframeCommand.RaiseCanExecuteChanged();
        NextKeyframeCommand.RaiseCanExecuteChanged();
        SeekRelativeCommand.RaiseCanExecuteChanged();
        JumpToTimeCommand.RaiseCanExecuteChanged();
        CaptureCommand.RaiseCanExecuteChanged();
        CopyFrameToClipboardCommand.RaiseCanExecuteChanged();
        ResetZoomCommand.RaiseCanExecuteChanged();
        ToggleEngineCommand.RaiseCanExecuteChanged();
        SaveStandardCommand.RaiseCanExecuteChanged();
        SetRateCommand.RaiseCanExecuteChanged();
        SelectTrackCommand.RaiseCanExecuteChanged();
        CopyHashesCommand.RaiseCanExecuteChanged();
        SetLoopACommand.RaiseCanExecuteChanged();
        SetLoopBCommand.RaiseCanExecuteChanged();
        ToggleAbLoopCommand.RaiseCanExecuteChanged();
        ClearLoopCommand.RaiseCanExecuteChanged();
        SaveSegmentCommand.RaiseCanExecuteChanged();
        RotateClockwiseCommand.RaiseCanExecuteChanged();
        ToggleFlipHorizontalCommand.RaiseCanExecuteChanged();
        ToggleFlipVerticalCommand.RaiseCanExecuteChanged();
        ResetVideoTransformCommand.RaiseCanExecuteChanged();
        ToggleMuteCommand.RaiseCanExecuteChanged();
        AddBookmarkCommand.RaiseCanExecuteChanged();
        PrevBookmarkCommand.RaiseCanExecuteChanged();
        NextBookmarkCommand.RaiseCanExecuteChanged();
        ExportBookmarksCommand.RaiseCanExecuteChanged();
        ActivateChannelCommand.RaiseCanExecuteChanged();
        AddChannelCommand.RaiseCanExecuteChanged();
        OpenPairedChannelsCommand.RaiseCanExecuteChanged();
        AutoSyncChannelsCommand.RaiseCanExecuteChanged();
        AdjustChannelOffsetMinusCommand.RaiseCanExecuteChanged();
        AdjustChannelOffsetPlusCommand.RaiseCanExecuteChanged();
        CaptureWithRedactionCommand.RaiseCanExecuteChanged();
        SaveRedactedSegmentCommand.RaiseCanExecuteChanged();
        SaveProjectSessionCommand.RaiseCanExecuteChanged();
        LoadProjectSessionCommand.RaiseCanExecuteChanged();
        ApplyRealKstReferenceCommand.RaiseCanExecuteChanged();
        ClearRealKstReferenceCommand.RaiseCanExecuteChanged();
        AutoDetectOsdKstCommand.RaiseCanExecuteChanged();
        SetBookmarkAsLoopACommand.RaiseCanExecuteChanged();
        SetBookmarkAsLoopBCommand.RaiseCanExecuteChanged();
        RepairVideoCommand.RaiseCanExecuteChanged();
        SaveAutomaticPersonRedactionCommand.RaiseCanExecuteChanged();
        DetectPlatesCommand.RaiseCanExecuteChanged();
        OpenDetailedPlateCommand.RaiseCanExecuteChanged();
        OpenForensicWorkbenchCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(GuideHintText));
    }

    private void CloseFile()
    {
        CloseInternal(keepStatus: false);
        SetStatus("L.Ready");
    }

    private void CloseInternal(bool keepStatus)
    {
        _seekTimer.Stop();
        _colorDebounceTimer.Stop();
        _hasPendingSeek = false;
        CancelAndDispose(ref _openCts);
        CancelAndDispose(ref _hashCts);
        CancelAndDispose(ref _keyframeCts);
        CancelAndDispose(ref _audioLoudnessCts);
        CancelAndDispose(ref _thumbnailCts);
        ResetAutoViolationScan();
        CancelAiManipulationCheck();
        TimelineThumbnailsReset?.Invoke(this, EventArgs.Empty);
        AudioLoudness = null;
        IsAudioAnalyzing = false;
        DisposeChannels();
        _router.CloseCurrent();
        _pairedCandidatePaths.Clear();
        HasPairedChannelCandidates = false;
        PairedChannelBannerText = string.Empty;
        _playbackPath = string.Empty;
        _originalPath = string.Empty;
        MetadataValue = null;
        VideoTracks.Clear();
        KeyframePositions.Clear();
        Bookmarks.Clear();
        WorkspaceHistory.Clear();
        _lastColorHistory = null;
        IsPlatePanelOpen = false;
        PlateCandidates.Clear();
        FileStartKst = null;
        RealKstInputText = string.Empty;
        IsAbLoopEnabled = false;
        LoopStartMs = null;
        LoopEndMs = null;
        _colorAdjustments.Reset();
        NotifyColorPropertiesChanged();
        RotationDegrees = 0;
        FlipHorizontal = false;
        FlipVertical = false;
        HasMultipleChannels = false;
        _selectedTrack = null;
        OnPropertyChanged(nameof(SelectedVideoTrack));
        OnPropertyChanged(nameof(IsVfrMedia));
        DurationMs = 0;
        PositionMs = 0;
        TotalFrames = 0;
        CurrentFrame = 0;
        Fps = 0;
        IsPlaying = false;
        IsKeyframe = false;
        if (!keepStatus) SetStatus("L.Ready");
        OnEngineChanged();
    }

    private static CancellationTokenSource ReplaceCts(ref CancellationTokenSource? field)
    {
        CancelAndDispose(ref field);
        field = new CancellationTokenSource();
        return field;
    }

    private static void CancelAndDispose(ref CancellationTokenSource? field)
    {
        CancellationTokenSource? previous = field;
        field = null;
        if (previous is null) return;
        try { previous.Cancel(); } catch { /* ignore */ }
        try { previous.Dispose(); } catch { /* ignore */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelAndDispose(ref _openCts);
        CancelAndDispose(ref _hashCts);
        CancelAndDispose(ref _keyframeCts);
        CancelAndDispose(ref _audioLoudnessCts);
        CancelAndDispose(ref _thumbnailCts);
        CancelAndDispose(ref _autoViolationCts);
        _seekTimer.Stop();
        _colorDebounceTimer.Stop();
        _hasPendingSeek = false;
        _channelSyncTimer.Stop();
        _keyframes.Dispose();
        DisposeChannels();
        _router.Dispose();
        LanguageManager.Instance.LanguageChanged -= _languageChangedHandler;
    }
}
