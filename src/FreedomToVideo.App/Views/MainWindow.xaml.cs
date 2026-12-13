using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;
using FreedomToVideo.ViewModels;

namespace FreedomToVideo.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ObservableCollection<ToastMessage> _toasts = new();
    private readonly System.Windows.Shapes.Path _keyframePath;
    private ToastWindow? _toastWindow;
    private ErrorDiagnostic? _visibleDiagnostic;
    private TutorialOverlayWindow? _tutorialOverlay;
    private bool _isFullScreen;
    private bool _isClosing;
    private bool _timelineSelecting;
    private long _timelineSelectStartMs;
    private long _timelineSelectCurrentMs;
    private double _cachedTrackLeft = -1;
    private double _cachedTrackWidth = -1;
    private double _cachedTrackHeight = -1;
    private long _cachedDuration = -1;
    private int _cachedKeyframeCount = -1;
    private WindowState _oldWindowState;
    private WindowStyle _oldWindowStyle;
    private ResizeMode _oldResizeMode;

    private readonly MouseButtonEventHandler _timelineDownHandler;
    private readonly MouseEventHandler _timelineMoveHandler;
    private readonly MouseButtonEventHandler _timelineUpHandler;
    private readonly MouseWheelEventHandler _timelineWheelHandler;
    private readonly EventHandler _themeChangedHandler;

    private readonly SettingsService _settings;

    public MainWindow() : this(App.Settings) { }

    internal MainWindow(SettingsService settings)
    {
        _settings = settings;
        InitializeComponent();
        _viewModel = new MainViewModel(_settings);
        DataContext = _viewModel;

        _keyframePath = new System.Windows.Shapes.Path
        {
            StrokeThickness = 0.9,
            IsHitTestVisible = false,
            SnapsToDevicePixels = true
        };

        _viewModel.RequestZoomReset += ViewModel_RequestZoomReset;
        _viewModel.RequestFocusVideo += ViewModel_RequestFocusVideo;
        _viewModel.RequestStartTutorial += ViewModel_RequestStartTutorial;
        _viewModel.BookmarksChanged += ViewModel_BookmarksChanged;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;

        ToastService.Instance.ToastRequested += OnToastRequested;
        _themeChangedHandler = (_, _) => Dispatcher.BeginInvoke(() =>
        {
            _cachedTrackWidth = -1;
            RedrawTimeline();
            TimelineTracks.Redraw();
        }, DispatcherPriority.Background);
        ThemeService.ThemeChanged += _themeChangedHandler;

        LocationChanged += (_, _) => PositionToastWindow();
        SizeChanged += (_, e) =>
        {
            _viewModel.UpdateWorkspaceWidth(e.NewSize.Width);
            PositionToastWindow();
        };
        StateChanged += (_, _) => PositionToastWindow();
        HeaderActionsHost.SizeChanged += (_, e) => Tag = e.NewSize.Width < 760 ? "IconOnly" : null;
        ViewerTransport.SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            bool compact = e.NewSize.Width < 810;
            bool narrow = e.NewSize.Width < 410;
            Grid.SetColumnSpan(ViewerTimecode, narrow ? 3 : 1);
            Grid.SetRow(SeekButtonsArea, compact ? 1 : 0);
            Grid.SetColumn(SeekButtonsArea, compact ? 0 : 1);
            Grid.SetColumnSpan(SeekButtonsArea, compact ? 3 : 1);
            Grid.SetRow(ViewerAudioOptions, narrow ? 2 : 0);
            Grid.SetColumn(ViewerAudioOptions, narrow ? 0 : compact ? 1 : 2);
            Grid.SetColumnSpan(ViewerAudioOptions, narrow ? 3 : compact ? 2 : 1);
        };
        ChannelItems.SizeChanged += (_, e) => _viewModel.UpdateChannelLayout(e.NewSize.Width, e.NewSize.Height);

        // handledEventsToo: the MaterialDesign Slider template handles the preview mouse
        // events itself, so normal += handlers would never see Shift+drag.
        _timelineDownHandler = new MouseButtonEventHandler(TimelineSlider_PreviewMouseLeftButtonDown);
        _timelineMoveHandler = new MouseEventHandler(TimelineSlider_PreviewMouseMove);
        _timelineUpHandler = new MouseButtonEventHandler(TimelineSlider_PreviewMouseLeftButtonUp);
        _timelineWheelHandler = new MouseWheelEventHandler(TimelineSlider_PreviewMouseWheel);

        TimelineSlider.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, _timelineDownHandler, true);
        TimelineSlider.AddHandler(UIElement.PreviewMouseMoveEvent, _timelineMoveHandler, true);
        TimelineSlider.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, _timelineUpHandler, true);
        TimelineSlider.AddHandler(UIElement.PreviewMouseWheelEvent, _timelineWheelHandler, true);
        TimelineSlider.LostMouseCapture += TimelineSlider_LostMouseCapture;
        TimelineSlider.SizeChanged += (_, _) => RedrawTimeline();
        InitializeTimelineTracks();

        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            ThemeService.ApplyWindowChrome(this);
            RedrawTimeline();
            if (!string.IsNullOrEmpty(_settings.Current.LastDirectory))
                AppLog.Info("Last directory: " + _settings.Current.LastDirectory);

            if (Application.Current is App)
            {
                string[] fileArgs = Environment.GetCommandLineArgs().Skip(1).Where(File.Exists).ToArray();
                AppLog.Info("Command line args: " + string.Join(" | ", Environment.GetCommandLineArgs()) + " ; validFiles=" + fileArgs.Length);
                if (fileArgs.Length > 0 && !_isClosing)
                {
                    string? projFile = fileArgs.FirstOrDefault(p => string.Equals(System.IO.Path.GetExtension(p), ".ftvproj", StringComparison.OrdinalIgnoreCase));
                    if (projFile is not null)
                        await _viewModel.LoadProjectSessionFromPathAsync(projFile);
                    else if (fileArgs.Length > 1)
                        await _viewModel.OpenMultiChannelFilesAsync(fileArgs, rememberDirectory: true);
                    else
                        await _viewModel.OpenFileAsync(fileArgs[0], rememberDirectory: true);
                    if (_isClosing) return;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Startup load failed", ex);
        }
    }

    private void OnToastRequested(object? sender, ToastMessage message)
    {
        if (_isClosing) return;
        if (message.Kind == ToastKind.Error)
        {
            _visibleDiagnostic = message.Diagnostic;
            ErrorNoticeText.Text = message.Text;
            ErrorNoticeText.ToolTip = message.Text;
            ErrorNotice.Visibility = Visibility.Visible;
            Dispatcher.BeginInvoke(() =>
                UIElementAutomationPeer.CreatePeerForElement(ErrorNoticeText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged));
            // Keep immediate feedback for errors in a child window that covers the main-window notice.
            if (!Application.Current.Windows.OfType<Window>().Any(window => window.Owner == this && window.IsActive))
                return;
        }
        try
        {
            _toasts.Add(message);
            EnsureToastWindow();
            if (_toastWindow is null) return;

            _toastWindow.SetItemsSource(_toasts);
            try
            {
                _toastWindow.Show();
            }
            catch (InvalidOperationException)
            {
                // Window handle may have been closed externally; recreate cleanly once.
                _toastWindow = null;
                EnsureToastWindow();
                if (_toastWindow is null) return;
                _toastWindow.SetItemsSource(_toasts);
                _toastWindow.Show();
            }
            _toastWindow.UpdateLayout();
            PositionToastWindow();
            _ = RemoveToastLater(message, TimeSpan.FromSeconds(4.5));
        }
        catch (Exception ex)
        {
            AppLog.Warn("Toast display skipped: " + ex.Message);
        }
    }

    private async Task RemoveToastLater(ToastMessage message, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay).ConfigureAwait(true);
            if (_isClosing) return;
            _toasts.Remove(message);
            if (_toasts.Count == 0 && _toastWindow is { IsVisible: true }) _toastWindow.Hide();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Toast removal failed: " + ex.Message);
        }
    }

    private void EnsureToastWindow()
    {
        if (_toastWindow is not null) return;
        Window? owner = WindowHelper.ResolveValidOwner(this);
        var window = new ToastWindow();
        if (owner is not null) window.Owner = owner;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_toastWindow, window)) _toastWindow = null;
        };
        _toastWindow = window;
        _toastWindow.SetItemsSource(_toasts);
    }

    private void PositionToastWindow()
    {
        if (_isClosing || _toastWindow is null || !_toastWindow.IsVisible) return;
        try
        {
            if (WindowState == WindowState.Minimized)
            {
                _toastWindow.Hide();
                return;
            }
            _toastWindow.UpdateLayout();
            // KRDS feedback pattern: transient notice centered near the bottom of the content.
            _toastWindow.Left = Math.Max(0, Left + (ActualWidth - _toastWindow.ActualWidth) / 2);
            _toastWindow.Top = Math.Max(0, Top + ActualHeight - _toastWindow.ActualHeight - 104);
        }
        catch (Exception ex)
        {
            AppLog.Warn("PositionToastWindow skipped: " + ex.Message);
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.DurationMs)
            or nameof(MainViewModel.LoopStartMs)
            or nameof(MainViewModel.LoopEndMs)
            or nameof(MainViewModel.IsAbLoopEnabled)
            or nameof(MainViewModel.KeyframePositions))
        {
            if (e.PropertyName is nameof(MainViewModel.DurationMs) or nameof(MainViewModel.KeyframePositions))
                _cachedTrackWidth = -1;
            ScheduleRedrawTimeline();
        }
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.PositionMs):
                TimelineTracks.PositionMs = _viewModel.PositionMs;
                break;
            case nameof(MainViewModel.DurationMs):
                TimelineTracks.DurationMs = _viewModel.DurationMs;
                UpdateTimelineZoomUi();
                break;
            case nameof(MainViewModel.LoopStartMs):
            case nameof(MainViewModel.LoopEndMs):
            case nameof(MainViewModel.IsAbLoopEnabled):
                TimelineTracks.SetLoop(_viewModel.LoopStartMs, _viewModel.LoopEndMs, _viewModel.IsAbLoopEnabled);
                break;
            case nameof(MainViewModel.AudioLoudness):
            case nameof(MainViewModel.AudioLevelStatusText):
                TimelineTracks.AudioStatusText = _viewModel.AudioLevelStatusText;
                TimelineTracks.AudioProfile = _viewModel.AudioLoudness;
                break;
            case nameof(MainViewModel.TimelinePlateMarkers):
                TimelineTracks.PlateMarkers = _viewModel.TimelinePlateMarkers;
                break;
            case nameof(MainViewModel.AutoViolationEvents):
            case nameof(MainViewModel.FilteredAutoViolationEvents):
                TimelineTracks.AutoViolations = _viewModel.FilteredAutoViolationEvents;
                break;
            case nameof(MainViewModel.ObjectSearchResults):
            case nameof(MainViewModel.SelectedObjectOccurrence):
                TimelineTracks.SetObjectSearchSpans(_viewModel.ObjectSearchResults.Select(o => (o.StartMs, o.EndMs)).ToArray(),
                    _viewModel.SelectedObjectOccurrence?.AnchorMs);
                break;
            case nameof(MainViewModel.SelectedAutoViolation):
                TimelineTracks.SelectedAutoViolation = _viewModel.SelectedAutoViolation;
                break;
            case nameof(MainViewModel.AutoSpeedSamples):
                TimelineTracks.SpeedSamples = _viewModel.AutoSpeedSamples;
                break;
            case nameof(MainViewModel.AutoViolationStatusText):
                TimelineTracks.AutoAnalysisChannelBadge = _viewModel.AutoViolationChannelBadge;
                TimelineTracks.AutoViolationStatus = _viewModel.AutoViolationChannelBadge ?? _viewModel.AutoViolationStatusText;
                break;
            case nameof(MainViewModel.AutoViolationProgress):
                TimelineTracks.AutoViolationProgress = _viewModel.AutoViolationProgress;
                break;
        }
    }

    // ---------------- editor-style track timeline ----------------
    private bool _syncingZoomSlider;

    private void InitializeTimelineTracks()
    {
        ApplyTimelineLabels();
        TimelineTracks.LoudEventTooltip = ev => LanguageManager.Instance.Format("L.AudioLevelEventTip",
            ev.TimeText, ev.RiseDb.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
        TimelineTracks.PlateMarkerTooltip = marker =>
        {
            TimeSpan time = TimeSpan.FromMilliseconds(marker.PositionMs);
            string tip = LanguageManager.Instance.Format("L.TimelinePlateMarkerTip",
                $"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds:000}",
                marker.DetectionCount);
            return _viewModel.IsMultiView && marker.ChannelIndex >= 0
                ? $"{tip} · CH {marker.ChannelIndex + 1}" : tip;
        };
        TimelineTracks.SeekRequested += (_, ms) => _viewModel.SeekToTimelineMs(ms);
        TimelineTracks.RangeSelected += (_, r) => _viewModel.SetLoopRange(r.Start, r.End);
        TimelineTracks.LoudEventActivated += (_, ev) => _viewModel.JumpToLoudEvent(ev);
        TimelineTracks.PlateMarkerActivated += (_, marker) => _viewModel.JumpToPlateMarker(marker);
        TimelineTracks.AutoViolationActivated += (_, ev) => _viewModel.JumpToAutoViolation(ev);
        TimelineTracks.StepRequested += (_, dir) => _viewModel.SeekRelativeCommand.Execute(dir * _viewModel.JumpSeconds);
        TimelineTracks.ViewChanged += (_, _) => UpdateTimelineZoomUi();
        _viewModel.TimelineThumbnailsReset += (_, _) => TimelineTracks.ClearThumbnails();
        _viewModel.TimelineThumbnailReady += (_, thumb) => TimelineTracks.AddThumbnail(thumb);
        _viewModel.Bookmarks.CollectionChanged += (_, _) => SyncTimelineBookmarks();
        LanguageManager.Instance.LanguageChanged += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            ApplyTimelineLabels();
            TimelineTracks.Redraw();
        });
        TimelineTracks.DurationMs = _viewModel.DurationMs;
        TimelineTracks.PositionMs = _viewModel.PositionMs;
    }

    private void ApplyTimelineLabels()
    {
        TimelineTracks.MarkerTrackLabel = LanguageManager.Instance.Get("L.TrackMarkers");
        TimelineTracks.PlateTrackLabel = LanguageManager.Instance.Get("L.TrackPlates");
        TimelineTracks.AiTrackLabel = LanguageManager.Instance.Get("L.TrackAiReview");
        TimelineTracks.SpeedTrackLabel = LanguageManager.Instance.Get("L.TrackSpeed");
        TimelineTracks.VideoTrackLabel = LanguageManager.Instance.Get("L.TrackVideo");
        TimelineTracks.AudioTrackLabel = LanguageManager.Instance.Get("L.TrackAudio");
        TimelineTracks.AudioStatusText = _viewModel.AudioLevelStatusText;
    }

    private void SyncTimelineBookmarks()
        => TimelineTracks.Bookmarks = _viewModel.Bookmarks.Select(b => b.PositionMs).ToArray();

    private void UpdateTimelineZoomUi()
    {
        double max = TimelineTracks.MaxZoom;
        double zoom = TimelineTracks.Zoom;
        _syncingZoomSlider = true;
        try
        {
            TimelineZoomSlider.Value = max <= 1.0001 ? 0 : Math.Clamp(Math.Log(zoom) / Math.Log(max), 0, 1);
        }
        finally
        {
            _syncingZoomSlider = false;
        }
        TimelineZoomText.Text = zoom < 10 ? zoom.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "×" : zoom.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "×";
    }

    private void TimelineZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingZoomSlider || TimelineTracks is null) return;
        TimelineTracks.SetZoom(Math.Pow(TimelineTracks.MaxZoom, e.NewValue));
    }

    private void TimelineFit_Click(object sender, RoutedEventArgs e) => TimelineTracks.FitAll();

    private void TimelineZoomOut_Click(object sender, RoutedEventArgs e) => ZoomTimeline(-1);

    private void TimelineZoomIn_Click(object sender, RoutedEventArgs e) => ZoomTimeline(1);

    private void JumpUnitMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        foreach (int seconds in _viewModel.JumpUnits)
        {
            if (JumpUnitMenu.ItemContainerGenerator.ContainerFromItem(seconds) is MenuItem item)
                item.IsChecked = seconds == _viewModel.JumpSeconds;
        }
    }

    private void JumpUnitItem_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Header: int seconds } item)
            item.IsChecked = seconds == _viewModel.JumpSeconds;
    }

    private void JumpUnitItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Header: int seconds } item)
        {
            _viewModel.JumpSeconds = seconds;
            item.IsChecked = true;
        }
    }

    private void ChannelTile_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_viewModel.IsMultiView || sender is not FrameworkElement { DataContext: ChannelView channel }
            || channel.IsActive) return;

        for (var element = e.OriginalSource as Visual; element is not null && element != sender;
             element = VisualTreeHelper.GetParent(element) as Visual)
        {
            if (element is ButtonBase) return;
        }

        if (_viewModel.ActivateChannelCommand.CanExecute(channel))
            _viewModel.ActivateChannelCommand.Execute(channel);
    }

    private void ZoomTimeline(int direction)
    {
        if (direction == 0) TimelineTracks.FitAll();
        else TimelineTracks.SetZoom(TimelineTracks.Zoom * (direction > 0 ? 2 : 0.5));
    }



    private void ScheduleRedrawTimeline()
        => Dispatcher.BeginInvoke(new Action(() => RedrawTimeline()), DispatcherPriority.Background);

    private (double Left, double Width) GetTimelineTrack()
    {
        if (TimelineSlider.Template?.FindName("PART_Track", TimelineSlider) is Track track && track.ActualWidth > 0)
        {
            Point origin = track.TranslatePoint(new Point(0, 0), TimelineSlider);
            return (origin.X, track.ActualWidth);
        }
        return (0, TimelineSlider.ActualWidth);
    }

    private long TimelineMsAt(Point point)
    {
        (double left, double width) = GetTimelineTrack();
        if (width <= 0) return 0;
        double ratio = Math.Clamp((point.X - left) / width, 0, 1);
        return (long)Math.Round(ratio * Math.Max(0, _viewModel.DurationMs));
    }

    private void TimelineSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_viewModel.HasMedia) return;
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;

        _timelineSelecting = true;
        _timelineSelectStartMs = TimelineMsAt(e.GetPosition(TimelineSlider));
        _timelineSelectCurrentMs = _timelineSelectStartMs;
        TimelineSlider.CaptureMouse();
        RedrawTimeline(_timelineSelectStartMs, _timelineSelectStartMs);
        e.Handled = true;
    }

    private void TimelineSlider_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_timelineSelecting) return;
        long nextMs = TimelineMsAt(e.GetPosition(TimelineSlider));
        if (nextMs != _timelineSelectCurrentMs)
        {
            _timelineSelectCurrentMs = nextMs;
            RedrawTimeline(_timelineSelectStartMs, _timelineSelectCurrentMs);
        }
        e.Handled = true;
    }

    private void TimelineSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_timelineSelecting) return;
        _timelineSelecting = false;
        if (TimelineSlider.IsMouseCaptured) TimelineSlider.ReleaseMouseCapture();
        _timelineSelectCurrentMs = TimelineMsAt(e.GetPosition(TimelineSlider));
        _viewModel.SetLoopRange(_timelineSelectStartMs, _timelineSelectCurrentMs);
        e.Handled = true;
    }

    private void TimelineSlider_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_timelineSelecting) return;
        _timelineSelecting = false;
        RedrawTimeline();
    }

    private void TimelineSlider_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_viewModel.HasMedia) return;
        int step = _viewModel.JumpSeconds;
        _viewModel.SeekRelativeCommand.Execute(e.Delta > 0 ? step : -step);
        e.Handled = true;
    }

    private Brush ResolveBrush(string key, Color fallback)
    {
        if (TryFindResource(key) is Brush b) return b;
        var created = new SolidColorBrush(fallback);
        created.Freeze();
        return created;
    }

    private void RedrawTimeline(long? previewStart = null, long? previewEnd = null)
    {
        if (TimelineOverlay is null || _isClosing) return;

        double height = TimelineSlider.ActualHeight;
        long duration = _viewModel.DurationMs;
        (double trackLeft, double trackWidth) = GetTimelineTrack();
        if (trackWidth < 2 || height < 2 || duration <= 0)
        {
            TimelineOverlay.Children.Clear();
            return;
        }

        double ToX(double ms) => trackLeft + Math.Clamp(ms / duration * trackWidth, 0, trackWidth);

        // Rebuild the keyframe tick StreamGeometry only when dimensions, duration, or keyframe count change.
        IReadOnlyList<double> keyframes = _viewModel.KeyframePositions;
        if (Math.Abs(trackLeft - _cachedTrackLeft) > 0.5
            || Math.Abs(trackWidth - _cachedTrackWidth) > 0.5
            || Math.Abs(height - _cachedTrackHeight) > 0.5
            || duration != _cachedDuration
            || keyframes.Count != _cachedKeyframeCount)
        {
            _cachedTrackLeft = trackLeft;
            _cachedTrackWidth = trackWidth;
            _cachedTrackHeight = height;
            _cachedDuration = duration;
            _cachedKeyframeCount = keyframes.Count;

            var geom = new StreamGeometry();
            using (StreamGeometryContext ctx = geom.Open())
            {
                int maxTicks = Math.Clamp((int)(trackWidth / 3), 1, 600);
                int stride = Math.Max(1, keyframes.Count / maxTicks);
                double yTop = Math.Max(2, height - 6);
                double yBot = height - 1;
                for (int i = 0; i < keyframes.Count; i += stride)
                {
                    double x = ToX(keyframes[i] * 1000d);
                    ctx.BeginFigure(new Point(x, yTop), false, false);
                    ctx.LineTo(new Point(x, yBot), true, false);
                }
            }
            geom.Freeze();
            _keyframePath.Data = geom;
        }
        _keyframePath.Stroke = ResolveBrush("KrdsTimelineKeyframeBrush", Color.FromArgb(0x99, 0xFF, 0xCB, 0x05));

        TimelineOverlay.Children.Clear();
        TimelineOverlay.Children.Add(_keyframePath);

        // Bookmark pins along the top of the track
        Brush bookmarkBrush = ResolveBrush("KrdsTimelineBookmarkBrush", Color.FromArgb(0xFF, 0x25, 0x6E, 0xF4));
        foreach (TimelineBookmark bm in _viewModel.Bookmarks)
        {
            double bx = ToX(bm.PositionMs);
            var pin = new Polygon
            {
                Points = new PointCollection
                {
                    new Point(bx, 6),
                    new Point(bx - 4, 1),
                    new Point(bx + 4, 1)
                },
                Fill = bookmarkBrush
            };
            TimelineOverlay.Children.Add(pin);
        }

        long? a = previewStart ?? _viewModel.LoopStartMs;
        long? b = previewEnd ?? _viewModel.LoopEndMs;
        if (a is null || b is null) return;
        long start = a.Value;
        long end = b.Value;
        if (end < start) (start, end) = (end, start);
        if (end - start < 1) return;

        double x1 = ToX(start);
        double x2 = ToX(end);
        var band = new Rectangle
        {
            Width = Math.Max(2, x2 - x1),
            Height = Math.Max(6, height - 10),
            RadiusX = 3,
            RadiusY = 3,
            Fill = _viewModel.IsAbLoopEnabled
                ? ResolveBrush("KrdsTimelineLoopActiveBrush", Color.FromArgb(0x55, 0xFF, 0xCB, 0x05))
                : ResolveBrush("KrdsTimelineLoopInactiveBrush", Color.FromArgb(0x2E, 0xFF, 0xCB, 0x05)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(band, x1);
        Canvas.SetTop(band, (height - band.Height) / 2);
        TimelineOverlay.Children.Add(band);

        Brush markerABrush = ResolveBrush("KrdsTimelineMarkerABrush", Color.FromArgb(0xFF, 0x22, 0x87, 0x38));
        Brush markerBBrush = ResolveBrush("KrdsTimelineMarkerBBrush", Color.FromArgb(0xFF, 0xD9, 0x77, 0x06));
        Brush labelBg = ResolveBrush("KrdsTimelineLabelBgBrush", Color.FromArgb(0xD9, 0x0D, 0x14, 0x1F));

        AddTimelineMarker(x1, "A", markerABrush, labelBg, height);
        AddTimelineMarker(x2, "B", markerBBrush, labelBg, height);
    }

    private void AddTimelineMarker(double x, string label, Brush brush, Brush labelBg, double height)
    {
        TimelineOverlay.Children.Add(new Line
        {
            X1 = x,
            X2 = x,
            Y1 = 0,
            Y2 = height,
            Stroke = brush,
            StrokeThickness = 2,
            SnapsToDevicePixels = true
        });
        var text = new TextBlock
        {
            Text = label,
            FontSize = 9,
            FontWeight = FontWeights.Bold,
            Foreground = brush,
            Background = labelBg,
            Padding = new Thickness(2, 0, 2, 0)
        };
        Canvas.SetLeft(text, Math.Clamp(x - 6, 0, Math.Max(0, TimelineOverlay.ActualWidth - 16)));
        Canvas.SetTop(text, 0);
        TimelineOverlay.Children.Add(text);
    }

    private void BookmarkNote_LostFocus(object sender, RoutedEventArgs e)
        => _viewModel.SaveBookmarksNow();

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
            List<string> valid = files.Where(File.Exists).ToList();
            if (valid.Count == 0) return;

            if (valid.Count == 1 && string.Equals(System.IO.Path.GetExtension(valid[0]), ".ftvproj", StringComparison.OrdinalIgnoreCase))
            {
                await _viewModel.LoadProjectSessionFromPathAsync(valid[0]);
            }
            else if (valid.Count > 1)
            {
                await _viewModel.OpenMultiChannelFilesAsync(valid.Take(4).ToList(), rememberDirectory: true);
            }
            else
            {
                await _viewModel.OpenFileAsync(valid[0], rememberDirectory: true);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("File drop failed", ex);
        }
    }

    private void ClosePlatePanel_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.IsPlatePanelOpen = false;
        PlateAiButton.Focus();
    }

    private void CopyPlateCandidate_Click(object sender, RoutedEventArgs e)
    {
        if (PlateCandidatesList.SelectedItem is not AI.PlateDetection { RecognizedText.Length: > 0 } plate) return;
        try
        {
            Clipboard.SetText(plate.RecognizedText);
            ToastService.Instance.ShowFormat("L.PlateTextCopied", ToastKind.Success, plate.RecognizedText);
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
    }

    private void PlateCandidates_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter && !(e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)) return;
        CopyPlateCandidate_Click(sender, e);
        e.Handled = true;
    }

    private void WorkspaceHistory_JumpClick(object sender, RoutedEventArgs e)
    {
        if (WorkspaceHistoryList.SelectedItem is MainViewModel.WorkspaceHistoryEntry entry)
            _viewModel.JumpToWorkspaceHistory(entry);
    }

    private void WorkspaceHistory_DoubleClick(object sender, MouseButtonEventArgs e) =>
        WorkspaceHistory_JumpClick(sender, e);

    private void WorkspaceHistory_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        WorkspaceHistory_JumpClick(sender, e);
        e.Handled = true;
    }

    private void AutoReviewList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: { } item } list) list.ScrollIntoView(item);
    }

    private async void AutoReviewList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        await _viewModel.OpenSelectedAutoViolationAsync();
    }

    private async void AutoReviewList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject hit ||
            ItemsControl.ContainerFromElement(AutoReviewList, hit) is not ListBoxItem) return;
        e.Handled = true;
        await _viewModel.OpenSelectedAutoViolationAsync();
    }

    private async void AutoReviewOpen_Click(object sender, RoutedEventArgs e) =>
        await _viewModel.OpenSelectedAutoViolationAsync();

    private void AutoReviewRunScan_Click(object sender, RoutedEventArgs e) => _viewModel.RunAutoViolationScanNow();

    private void AutoReviewSetRange_Click(object sender, RoutedEventArgs e) => _viewModel.SetSelectedAutoViolationRange();

    private void AutoReviewPrev_Click(object sender, RoutedEventArgs e) => _viewModel.StepAutoViolation(-1);

    private void AutoReviewNext_Click(object sender, RoutedEventArgs e) => _viewModel.StepAutoViolation(1);

    // ---- object search (autocomplete over objects found by the timeline scan)
    private void ObjectSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // TextChanged also fires while the Korean IME is still composing, so partial syllables update the list.
        if (_viewModel.ObjectSearchText != ObjectSearchBox.Text) _viewModel.ObjectSearchText = ObjectSearchBox.Text;
        bool open = ObjectSearchBox.IsKeyboardFocusWithin && _viewModel.HasObjectSuggestions;
        ObjectSuggestPopup.IsOpen = open;
        if (open && ObjectSuggestList.SelectedIndex < 0) ObjectSuggestList.SelectedIndex = 0;
    }

    private void ObjectSearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        int count = ObjectSuggestList.Items.Count;
        switch (e.Key)
        {
            case Key.Down when count > 0:
                ObjectSuggestPopup.IsOpen = true;
                ObjectSuggestList.SelectedIndex = (ObjectSuggestList.SelectedIndex + 1) % count;
                ObjectSuggestList.ScrollIntoView(ObjectSuggestList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up when count > 0:
                ObjectSuggestPopup.IsOpen = true;
                ObjectSuggestList.SelectedIndex = ObjectSuggestList.SelectedIndex <= 0 ? count - 1 : ObjectSuggestList.SelectedIndex - 1;
                ObjectSuggestList.ScrollIntoView(ObjectSuggestList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter:
                AcceptObjectSuggestion(ObjectSuggestList.SelectedItem as FreedomToVideo.Forensics.ObjectSuggestion
                                       ?? (count > 0 ? ObjectSuggestList.Items[0] as FreedomToVideo.Forensics.ObjectSuggestion : null));
                e.Handled = true;
                break;
            case Key.Escape when ObjectSuggestPopup.IsOpen:
                ObjectSuggestPopup.IsOpen = false;
                e.Handled = true;
                break;
        }
    }

    private void ObjectSearchBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is DependencyObject d && ObjectSuggestList.IsAncestorOf(d)) return;
        ObjectSuggestPopup.IsOpen = false;
    }

    private void ObjectSuggestList_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject hit &&
            ItemsControl.ContainerFromElement(ObjectSuggestList, hit) is ListBoxItem item)
            AcceptObjectSuggestion(item.DataContext as FreedomToVideo.Forensics.ObjectSuggestion);
    }

    private void AcceptObjectSuggestion(FreedomToVideo.Forensics.ObjectSuggestion? suggestion)
    {
        ObjectSuggestPopup.IsOpen = false;
        if (suggestion is null) return;
        _viewModel.AcceptObjectSuggestion(suggestion);
        ObjectSearchBox.CaretIndex = ObjectSearchBox.Text.Length;
    }

    private void ObjectSearchClear_Click(object sender, RoutedEventArgs e)
    {
        ObjectSuggestPopup.IsOpen = false;
        _viewModel.ClearObjectSearch();
        ObjectSearchBox.Focus();
    }

    private void ObjectResultList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ObjectResultList.SelectedItem is { } item) ObjectResultList.ScrollIntoView(item);
    }

    private void ObjectResultPrev_Click(object sender, RoutedEventArgs e) => _viewModel.StepObjectOccurrence(-1);

    private void ObjectResultNext_Click(object sender, RoutedEventArgs e) => _viewModel.StepObjectOccurrence(1);

    private void ReportProblem_Click(object sender, RoutedEventArgs e)
    {
        IInputElement? previous = Keyboard.FocusedElement;
        ErrorDiagnostic? diagnostic = ReferenceEquals(sender, ErrorReportButton)
            ? _visibleDiagnostic : DiagnosticReportService.Latest();
        var report = new DiagnosticReportWindow(diagnostic);
        WindowHelper.ShowDialogSafe(report, this);
        if (sender is Button { IsVisible: true } button && button.Focus()) return;
        if (previous is UIElement { IsVisible: true } element && element.Focus()) return;
        HelpMenu.Focus();
    }

    private void DismissErrorNotice_Click(object sender, RoutedEventArgs e)
    {
        ErrorNotice.Visibility = Visibility.Collapsed;
        _visibleDiagnostic = null;
        if (ErrorNotice.IsKeyboardFocusWithin || sender is Button)
            WorkspaceModeToggle.Focus();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F6 && (Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift))
        {
            var regions = new UIElement[]
            {
                WorkspaceModeToggle, AutoReviewList.IsVisible && AutoReviewList.HasItems ? AutoReviewList : NavigatorTabs, TimelineSlider, ErrorReportButton,
                _viewModel.IsColorPanelOpen ? BrightnessSlider : _viewModel.IsPlatePanelOpen ? PlateCandidatesList : PersonRedactionButton,
                InspectorTabs
            };
            UIElement[] available = regions.Where(element => element.IsVisible && element.IsEnabled).ToArray();
            if (available.Length > 0)
            {
                int current = Array.FindIndex(available, element => element.IsKeyboardFocusWithin
                    || (ReferenceEquals(element, BrightnessSlider) && ColorPanelRegion.IsKeyboardFocusWithin)
                    || (ReferenceEquals(element, PlateCandidatesList) && PlatePanelRegion.IsKeyboardFocusWithin));
                int next = Keyboard.Modifiers == ModifierKeys.Shift
                    ? (current < 0 ? available.Length - 1 : (current + available.Length - 1) % available.Length)
                    : (current + 1) % available.Length;
                available[next].Focus();
            }
            e.Handled = true;
            return;
        }
        if (PlateCandidatesList.IsKeyboardFocusWithin && e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
            return;
        if ((Keyboard.FocusedElement is TextBoxBase || Keyboard.FocusedElement is ComboBox)
            && e.Key != Key.F1)
            return;
        if (Keyboard.FocusedElement is Slider
            && e.Key is Key.Up or Key.Down or Key.Left or Key.Right)
            return;
        if ((Keyboard.FocusedElement is ListBoxItem or TreeViewItem)
            && e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)
            return;
        if (Keyboard.FocusedElement is ButtonBase focusedBtn)
        {
            // Enter invokes the focused button; Space only toggles CheckBox/ToggleButton/RadioButton.
            // Regular PushButtons release Space to Play/Pause so users never accidentally re-trigger Open/Capture.
            if (e.Key == Key.Enter ||
                (e.Key == Key.Space && focusedBtn is ToggleButton))
                return;
        }

        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        bool alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);

        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.O when shift:
                    _viewModel.OpenMostRecentCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.O:
                    _viewModel.OpenCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.S when shift:
                    _viewModel.SaveSegmentCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.S:
                    _viewModel.CaptureCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.C:
                    _viewModel.CopyFrameToClipboardCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.G:
                    _viewModel.JumpToTimeCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.B:
                    _viewModel.AddBookmarkCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.R when shift:
                    _viewModel.ResetVideoTransformCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.R:
                    _viewModel.RotateClockwiseCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.K:
                    _viewModel.ToggleColorPanelCommand.Execute(null);
                    if (_viewModel.IsColorPanelOpen)
                        Dispatcher.InvokeAsync(() => BrightnessSlider.Focus(), DispatcherPriority.Input);
                    else if (ColorButton.IsVisible)
                        ColorButton.Focus();
                    e.Handled = true;
                    return;
                case Key.L:
                    _viewModel.DetectPlatesCommand.Execute(null);
                    if (_viewModel.IsPlatePanelOpen)
                        Dispatcher.InvokeAsync(() => PlateCandidatesList.Focus(), DispatcherPriority.Input);
                    e.Handled = true;
                    return;
                case Key.F:
                    _viewModel.OpenForensicWorkbenchCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.M:
                    OpenMetadataWindow();
                    e.Handled = true;
                    return;
                case Key.E:
                    _viewModel.ToggleEngineCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.D:
                    _viewModel.ToggleThemeCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.D1:
                case Key.NumPad1:
                    _viewModel.SelectChannel(0);
                    e.Handled = true;
                    return;
                case Key.D2:
                case Key.NumPad2:
                    _viewModel.SelectChannel(1);
                    e.Handled = true;
                    return;
                case Key.D3:
                case Key.NumPad3:
                    _viewModel.SelectChannel(2);
                    e.Handled = true;
                    return;
                case Key.D4:
                case Key.NumPad4:
                    _viewModel.SelectChannel(3);
                    e.Handled = true;
                    return;
                case Key.Left:
                    _viewModel.CycleChannel(-1);
                    e.Handled = true;
                    return;
                case Key.Right:
                    _viewModel.CycleChannel(1);
                    e.Handled = true;
                    return;
                case Key.D0:
                case Key.NumPad0:
                    _viewModel.PlaybackRate = 1.0;
                    ToastService.Instance.Show(
                        LanguageManager.Instance.Format("L.RateFormat", _viewModel.PlaybackRate), ToastKind.Info);
                    e.Handled = true;
                    return;
            }
        }

        if (alt && !ctrl)
        {
            switch (e.Key)
            {
                case Key.Left:
                    _viewModel.PrevBookmarkCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.Right:
                    _viewModel.NextBookmarkCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.PageUp:
                    _viewModel.OpenPrevSiblingCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.PageDown:
                    _viewModel.OpenNextSiblingCommand.Execute(null);
                    e.Handled = true;
                    return;
            }
        }

        if (e.Key == Key.F1)
        {
            ShowShortcuts();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F11)
        {
            ToggleFullScreen();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_tutorialOverlay is { IsVisible: true })
            {
                _tutorialOverlay.FinishAndClose();
                e.Handled = true;
                return;
            }
            if (_isFullScreen)
            {
                ToggleFullScreen();
                e.Handled = true;
            }
            return;
        }

        if (ctrl) return;
        if (!_viewModel.HasMedia) return;

        switch (e.Key)
        {
            case Key.Space:
            case Key.K:
                _viewModel.PlayPauseCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.S:
                _viewModel.StopCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.M:
                _viewModel.ToggleMute();
                e.Handled = true;
                return;
            case Key.C:
                _viewModel.CaptureCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.OemPlus:
            case Key.Add:
                ZoomTimeline(1);
                e.Handled = true;
                return;
            case Key.OemMinus:
            case Key.Subtract:
                ZoomTimeline(-1);
                e.Handled = true;
                return;
            case Key.Z:
                ZoomTimeline(0);
                e.Handled = true;
                return;
            case Key.N when shift:
                _viewModel.PrevLoudEventCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.N:
                _viewModel.NextLoudEventCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.T:
                _viewModel.AddBookmarkCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.H:
                _viewModel.ToggleFlipHorizontalCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.V:
                _viewModel.ToggleFlipVerticalCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.J:
                _viewModel.AdjustPlaybackRate(-1);
                e.Handled = true;
                return;
            case Key.L:
                _viewModel.AdjustPlaybackRate(1);
                e.Handled = true;
                return;
            case Key.Up:
                _viewModel.AdjustVolume(5);
                e.Handled = true;
                return;
            case Key.Down:
                _viewModel.AdjustVolume(-5);
                e.Handled = true;
                return;
            case Key.D0:
            case Key.NumPad0:
                ResetAllZooms();
                e.Handled = true;
                return;
            case Key.Home:
                _viewModel.PositionMs = 0;
                e.Handled = true;
                return;
            case Key.End:
                _viewModel.PositionMs = _viewModel.DurationMs;
                e.Handled = true;
                return;
            case Key.PageUp:
                _viewModel.SeekRelativeCommand.Execute(10);
                e.Handled = true;
                return;
            case Key.PageDown:
                _viewModel.SeekRelativeCommand.Execute(-10);
                e.Handled = true;
                return;
            case Key.Left when shift:
                _viewModel.PrevKeyframeCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.Right when shift:
                _viewModel.NextKeyframeCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.Left:
                _viewModel.SeekRelativeCommand.Execute(-_viewModel.JumpSeconds);
                e.Handled = true;
                return;
            case Key.Right:
                _viewModel.SeekRelativeCommand.Execute(_viewModel.JumpSeconds);
                e.Handled = true;
                return;
            case Key.OemComma:
            case Key.E:
                _viewModel.PrevFrameCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.OemPeriod:
            case Key.F:
                _viewModel.NextFrameCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.A:
                _viewModel.SetLoopACommand.Execute(null);
                e.Handled = true;
                return;
            case Key.B:
                _viewModel.SetLoopBCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.R:
                _viewModel.ToggleAbLoopCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.OemOpenBrackets:
                _viewModel.SetLoopACommand.Execute(null);
                e.Handled = true;
                return;
            case Key.OemCloseBrackets:
                _viewModel.SetLoopBCommand.Execute(null);
                e.Handled = true;
                return;
            case Key.OemBackslash:
                _viewModel.ToggleAbLoopCommand.Execute(null);
                e.Handled = true;
                return;
        }

        int seconds = e.Key switch
        {
            Key.D1 or Key.NumPad1 => 1,
            Key.D2 or Key.NumPad2 => 2,
            Key.D3 or Key.NumPad3 => 3,
            Key.D4 or Key.NumPad4 => 4,
            Key.D5 or Key.NumPad5 => 5,
            _ => 0
        };

        if (seconds > 0)
        {
            _viewModel.SeekRelativeCommand.Execute(shift || alt ? -seconds : seconds);
            e.Handled = true;
        }
    }

    private void OpenMetadata_Click(object sender, RoutedEventArgs e) => OpenMetadataWindow();

    private void OpenRecent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: RecentFileItem item })
            _viewModel.OpenRecentCommand.Execute(item);
    }

    private void OpenMetadataWindow()
    {
        if (_viewModel.MetadataVm.Metadata is null)
        {
            ToastService.Instance.ShowLocalized("L.NoFile", ToastKind.Info);
            return;
        }
        WindowHelper.ShowDialogSafe(new MetadataWindow(_viewModel.MetadataVm), this);
    }

    private void ShowShortcuts()
    {
        WindowHelper.ShowDialogSafe(new ShortcutsWindow(), this);
    }

    private void Shortcuts_Click(object sender, RoutedEventArgs e) => ShowShortcuts();

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
        => AppPaths.OpenInExplorer(AppPaths.LogDirectory);

    private void ToggleFullScreen()
    {
        if (!_isFullScreen)
        {
            _oldWindowState = WindowState;
            _oldWindowStyle = WindowStyle;
            _oldResizeMode = ResizeMode;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            AppBar.Visibility = Visibility.Collapsed;
            TransportPanel.Visibility = Visibility.Collapsed;
            StatusBar.Visibility = Visibility.Collapsed;
            _isFullScreen = true;
        }
        else
        {
            WindowState = WindowState.Normal;
            WindowStyle = _oldWindowStyle;
            ResizeMode = _oldResizeMode;
            AppBar.Visibility = Visibility.Visible;
            TransportPanel.Visibility = Visibility.Visible;
            StatusBar.Visibility = Visibility.Visible;
            WindowState = _oldWindowState;
            _isFullScreen = false;
        }
    }

    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private void SetKorean_Click(object sender, RoutedEventArgs e) => SetLanguage(AppLanguage.Korean);

    private void SetEnglish_Click(object sender, RoutedEventArgs e) => SetLanguage(AppLanguage.English);

    private void SetLanguage(AppLanguage language)
    {
        LanguageManager.Instance.SetLanguage(language);
        _settings.Current.Language = language;
        _settings.SaveDeferred();
    }

    private void OpenLicense_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(AppPaths.LicenseFile))
                Process.Start(new ProcessStartInfo(AppPaths.LicenseFile) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ToastService.Instance.Show(ex.Message, ToastKind.Error);
        }
    }

    private void ResetAllZooms()
    {
        foreach (Controls.ZoomPanVideoContainer container in FindVisualChildren<Controls.ZoomPanVideoContainer>(this))
            container.ResetZoom();
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (T descendant in FindVisualChildren<T>(child)) yield return descendant;
        }
    }

    private void ViewModel_RequestZoomReset(object? sender, EventArgs e) => ResetAllZooms();
    private void ViewModel_BookmarksChanged(object? sender, EventArgs e)
    {
        ScheduleRedrawTimeline();
        SyncTimelineBookmarks();
    }

    private void ViewModel_RequestFocusVideo(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            Controls.ZoomPanVideoContainer? container = FindVisualChildren<Controls.ZoomPanVideoContainer>(this).FirstOrDefault();
            if (container is not null)
                Keyboard.Focus(container);
            else
                Keyboard.ClearFocus();
        }, DispatcherPriority.Input);
    }

    private void ViewModel_RequestStartTutorial(object? sender, EventArgs e) => StartInteractiveTutorial();

    private void StartInteractiveTutorial()
    {
        if (_isClosing) return;
        if (_tutorialOverlay is { IsVisible: true })
        {
            _tutorialOverlay.Activate();
            return;
        }

        var steps = new List<TutorialStepSpec>
        {
            new("L.TutorialStep1Title", "L.TutorialStep1Desc", () => ToolbarOpenButton, () => _viewModel.HasMedia),
            new("L.TutorialStep2Title", "L.TutorialStep2Desc", () => SeekButtonsArea, () => _viewModel.HasMedia && (_viewModel.IsPlaying || _viewModel.PositionMs > 0)),
            new("L.TutorialStep3Title", "L.TutorialStep3Desc", () => LoopControlArea, () => _viewModel.HasLoopRange),
            new("L.TutorialStep4Title", "L.TutorialStep4Desc", () => ColorButton, () => _viewModel.HasVideoAdjustments),
            new("L.TutorialStep5Title", "L.TutorialStep5Desc", () => ForensicButton, () => !string.IsNullOrEmpty(_viewModel.LastCapturePath))
        };

        var overlay = new TutorialOverlayWindow();
        _tutorialOverlay = overlay;
        overlay.Closed += (_, _) =>
        {
            if (ReferenceEquals(_tutorialOverlay, overlay))
                _tutorialOverlay = null;
        };
        overlay.AttachAndShow(
            this,
            steps,
            () => _viewModel.MarkTutorialCompleted());
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        _isClosing = true;
        ToastService.Instance.ToastRequested -= OnToastRequested;
        ThemeService.ThemeChanged -= _themeChangedHandler;
        _viewModel.RequestZoomReset -= ViewModel_RequestZoomReset;
        _viewModel.RequestFocusVideo -= ViewModel_RequestFocusVideo;
        _viewModel.RequestStartTutorial -= ViewModel_RequestStartTutorial;
        _viewModel.BookmarksChanged -= ViewModel_BookmarksChanged;
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _tutorialOverlay?.FinishAndClose();
        TimelineSlider.LostMouseCapture -= TimelineSlider_LostMouseCapture;
        TimelineSlider.RemoveHandler(UIElement.PreviewMouseLeftButtonDownEvent, _timelineDownHandler);
        TimelineSlider.RemoveHandler(UIElement.PreviewMouseMoveEvent, _timelineMoveHandler);
        TimelineSlider.RemoveHandler(UIElement.PreviewMouseLeftButtonUpEvent, _timelineUpHandler);
        TimelineSlider.RemoveHandler(UIElement.PreviewMouseWheelEvent, _timelineWheelHandler);

        if (_toastWindow is not null)
        {
            _toastWindow.AllowClose = true;
            try { _toastWindow.Close(); } catch { /* ignore */ }
            _toastWindow = null;
        }
        try { _settings.Save(); } catch { /* ignore */ }
        // Tearing down native players joins their threads. If a decoder or driver ever
        // refuses to stop, the window must still go away instead of hanging forever.
        App.ArmExitWatchdog(TimeSpan.FromSeconds(8));
        AppLog.Info("Shutdown: releasing playback engines");
        _viewModel.Dispose();
        AppLog.Info("Shutdown: playback engines released");
    }
}
