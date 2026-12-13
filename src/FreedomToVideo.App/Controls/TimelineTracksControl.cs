using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.Controls;

/// <summary>How tall the timeline tracks are; picked from the window height so small screens keep room for the video.</summary>
public enum TimelineDensity
{
    Comfortable,
    Normal,
    Compact
}

/// <summary>
/// Editor-style multi-track timeline: time ruler, marker track (bookmarks + loud sounds),
/// video thumbnail track and audio waveform track, with zoom, scroll, scrubbing and
/// Shift+drag range selection. Static content and the playhead are drawn on separate visuals
/// so playback only redraws a single line.
/// </summary>
public sealed class TimelineTracksControl : FrameworkElement
{
    public const double HeaderWidth = 68;
    private const double MinSpanMs = 2000;

    // Thumbnails arrive one by one from background ffmpeg workers; batching them avoids
    // re-rendering the whole timeline dozens of times while a file is opening.
    private static readonly TimeSpan ThumbnailBatchDelay = TimeSpan.FromMilliseconds(150);
    private static readonly FontFamily LabelFont = new("Malgun Gothic, Segoe UI");
    private static readonly Typeface RegularFace = new(LabelFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface BoldFace = new(LabelFont, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private readonly DrawingVisual _static = new();
    private readonly DrawingVisual _playhead = new();
    private readonly DispatcherTimer _thumbnailBatchTimer;
    private bool _redrawQueued;
    private TimelineDensity _density = TimelineDensity.Comfortable;

    public double RulerHeight { get; private set; } = 22;
    public double MarkerHeight { get; private set; } = 22;
    public double VideoHeight { get; private set; } = 52;
    public double AudioHeight { get; private set; } = 62;
    private const double AiLanePitch = 16;
    private const int MaxAiLanes = 3;
    private double PlateTrackHeight => _plateMarkers.Count > 0 ? MarkerHeight : 0;
    private double AiTrackHeight => _aiEvents.Count == 0 && string.IsNullOrEmpty(_aiStatus) && _aiProgress < 0
        ? 0
        : _aiLaneCount <= 1 ? MarkerHeight : Math.Max(MarkerHeight, _aiLaneCount * AiLanePitch + 6);
    private double SpeedTrackHeight => _speeds.Count > 1 ? Math.Round(MarkerHeight * 1.8) : 0;
    public double TotalHeight => RulerHeight + MarkerHeight + AiTrackHeight + SpeedTrackHeight + PlateTrackHeight + VideoHeight + AudioHeight;

    private long _durationMs;
    private long _positionMs;
    private long? _loopStartMs;
    private long? _loopEndMs;
    private bool _loopActive;
    private AudioLoudnessProfile? _profile;
    private IReadOnlyList<long> _bookmarks = Array.Empty<long>();
    private IReadOnlyList<TimelinePlateMarker> _plateMarkers = Array.Empty<TimelinePlateMarker>();
    private IReadOnlyList<AutoViolationEvent> _aiEvents = Array.Empty<AutoViolationEvent>();
    private AutoViolationEvent? _selectedAiEvent;
    private int _aiLaneCount = 1;
    private readonly List<(AutoViolationEvent Event, int Lane)> _aiLayout = new();
    private readonly List<(double X, int Lane, int ExtraCount)> _aiOverflowBadges = new();
    private IReadOnlyList<SpeedSample> _speeds = Array.Empty<SpeedSample>();
    private int _speedMax;
    private int _speedMin;
    private string _aiStatus = string.Empty;
    private double _aiProgress = -1;
    private readonly List<TimelineThumbnail> _thumbnails = new();
    private double _viewStartMs;
    private double _viewSpanMs;

    private enum DragMode { None, Scrub, Range }
    private DragMode _drag;
    private long _dragAnchorMs;
    private long _dragCurrentMs;
    private long _lastScrubMs = -1;

    public TimelineTracksControl()
    {
        AddVisualChild(_static);
        AddVisualChild(_playhead);
        Height = TotalHeight;
        Focusable = false;
        ClipToBounds = true;
        _thumbnailBatchTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = ThumbnailBatchDelay };
        _thumbnailBatchTimer.Tick += (_, _) =>
        {
            _thumbnailBatchTimer.Stop();
            Redraw();
        };
        SizeChanged += (_, _) =>
        {
            UpdateAiLayout();
            Redraw();
        };
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    /// <summary>Track heights: Comfortable 22/22/52/62, Normal 20/18/42/50, Compact 20/16/30/38 px.</summary>
    public TimelineDensity Density
    {
        get => _density;
        set
        {
            if (_density == value) return;
            _density = value;
            (RulerHeight, MarkerHeight, VideoHeight, AudioHeight) = value switch
            {
                TimelineDensity.Compact => (20d, 16d, 30d, 38d),
                TimelineDensity.Normal => (20d, 18d, 42d, 50d),
                _ => (22d, 22d, 52d, 62d)
            };
            Height = TotalHeight;
            Redraw();
        }
    }

    /// <summary>
    /// Small label drawn under the video/sound track names (for example "CH1") so it is clear which
    /// channel the thumbnails and the sound graph come from when several channels are open.
    /// </summary>
    public string? ChannelBadge { get; set; }
    public string? AutoAnalysisChannelBadge { get; set; }

    // ---------- events ----------
    public event EventHandler<long>? SeekRequested;
    public event EventHandler<(long Start, long End)>? RangeSelected;
    public event EventHandler<LoudAudioEvent>? LoudEventActivated;
    internal event EventHandler<TimelinePlateMarker>? PlateMarkerActivated;
    public event EventHandler<AutoViolationEvent>? AutoViolationActivated;
    public event EventHandler<int>? StepRequested;
    public event EventHandler? ViewChanged;

    // ---------- labels (set from the window so they follow the UI language) ----------
    public string MarkerTrackLabel { get; set; } = "Markers";
    internal string PlateTrackLabel { get; set; } = "Plates";
    public string VideoTrackLabel { get; set; } = "V1";
    public string AudioTrackLabel { get; set; } = "A1";
    public string AudioStatusText { get; set; } = string.Empty;
    public Func<LoudAudioEvent, string>? LoudEventTooltip { get; set; }
    internal Func<TimelinePlateMarker, string>? PlateMarkerTooltip { get; set; }
    public string AiTrackLabel { get; set; } = "AI";
    public string SpeedTrackLabel { get; set; } = "Speed";

    // ---------- data ----------
    public long DurationMs
    {
        get => _durationMs;
        set
        {
            if (_durationMs == value) return;
            _durationMs = Math.Max(0, value);
            FitAll();
        }
    }

    public long PositionMs
    {
        get => _positionMs;
        set
        {
            if (_positionMs == value) return;
            _positionMs = value;
            if (IsZoomed && _drag == DragMode.None && (value < _viewStartMs || value > _viewStartMs + _viewSpanMs))
            {
                SetView(value - _viewSpanMs * 0.1, _viewSpanMs);
                return;
            }
            DrawPlayhead();
        }
    }

    public void SetLoop(long? start, long? end, bool active)
    {
        _loopStartMs = start;
        _loopEndMs = end;
        _loopActive = active;
        Redraw();
    }

    public AudioLoudnessProfile? AudioProfile
    {
        get => _profile;
        set { _profile = value; Redraw(); }
    }

    public IReadOnlyList<long> Bookmarks
    {
        get => _bookmarks;
        set { _bookmarks = value ?? Array.Empty<long>(); Redraw(); }
    }

    internal IReadOnlyList<TimelinePlateMarker> PlateMarkers
    {
        set
        {
            _plateMarkers = value;
            Height = TotalHeight;
            ToolTip = null;
            Redraw();
        }
    }

    private IReadOnlyList<(long Start, long End)> _searchSpans = Array.Empty<(long, long)>();
    private long? _searchSelectedMs;

    /// <summary>Appearances of the object chosen in the object search, drawn as bands on the marker track.</summary>
    internal void SetObjectSearchSpans(IReadOnlyList<(long Start, long End)>? spans, long? selectedAnchorMs)
    {
        _searchSpans = spans ?? Array.Empty<(long, long)>();
        _searchSelectedMs = selectedAnchorMs;
        Redraw();
    }

    /// <summary>AI review points (suspected violations) drawn on their own track under the markers.</summary>
    public IReadOnlyList<AutoViolationEvent> AutoViolations
    {
        set
        {
            _aiEvents = value ?? Array.Empty<AutoViolationEvent>();
            UpdateAiLayout();
            Height = TotalHeight;
            ToolTip = null;
            Redraw();
        }
    }

    public AutoViolationEvent? SelectedAutoViolation
    {
        get => _selectedAiEvent;
        set
        {
            if (ReferenceEquals(_selectedAiEvent, value)) return;
            _selectedAiEvent = value;
            Redraw();
        }
    }

    internal int AiLaneCount => _aiLaneCount;
    internal double CurrentAiTrackHeight => AiTrackHeight;

    /// <summary>Dashcam on-screen speed (from the AI scan) drawn as a graph on its own track under the AI track.</summary>
    public IReadOnlyList<SpeedSample> SpeedSamples
    {
        set
        {
            _speeds = value ?? Array.Empty<SpeedSample>();
            _speedMax = _speeds.Count > 0 ? _speeds.Max(s => s.Kmh) : 0;
            _speedMin = _speeds.Count > 0 ? _speeds.Min(s => s.Kmh) : 0;
            Height = TotalHeight;
            ToolTip = null;
            Redraw();
        }
    }

    /// <summary>Header sub-text of the AI track ("분석 42%", "3건"); a non-empty status keeps the track visible.</summary>
    public string AutoViolationStatus
    {
        set
        {
            string v = value ?? string.Empty;
            if (v == _aiStatus) return;
            bool heightChanged = string.IsNullOrEmpty(v) != string.IsNullOrEmpty(_aiStatus);
            _aiStatus = v;
            if (heightChanged) Height = TotalHeight;
            Redraw();
        }
    }

    /// <summary>0..1 while the AI scan runs (drawn as a bar inside the AI track), negative when idle.</summary>
    public double AutoViolationProgress
    {
        set
        {
            if (Math.Abs(value - _aiProgress) < 0.001) return;
            bool heightChanged = (value >= 0) != (_aiProgress >= 0);
            _aiProgress = value;
            if (heightChanged) Height = TotalHeight;
            Redraw();
        }
    }

    public void ClearThumbnails()
    {
        _thumbnailBatchTimer.Stop();
        _thumbnails.Clear();
        Redraw();
    }

    private static readonly IComparer<TimelineThumbnail> ThumbnailOrder =
        Comparer<TimelineThumbnail>.Create((a, b) => a.PositionMs.CompareTo(b.PositionMs));

    public void AddThumbnail(TimelineThumbnail thumbnail)
    {
        int index = _thumbnails.BinarySearch(thumbnail, ThumbnailOrder);
        _thumbnails.Insert(index < 0 ? ~index : index, thumbnail);
        // The first picture shows up immediately; the rest are drawn at most every 150 ms.
        if (_thumbnails.Count == 1) Redraw();
        else if (!_thumbnailBatchTimer.IsEnabled) _thumbnailBatchTimer.Start();
    }

    // ---------- zoom / view ----------
    public bool IsZoomed => _durationMs > 0 && _viewSpanMs < _durationMs - 1;
    /// <summary>1 = whole file visible.</summary>
    public double Zoom => _viewSpanMs <= 0 ? 1 : _durationMs / _viewSpanMs;
    public double MaxZoom => Math.Max(1, _durationMs / MinSpanMs);

    public void FitAll() => SetView(0, _durationMs);

    public void SetZoom(double zoom, double? anchorMs = null)
    {
        if (_durationMs <= 0) return;
        zoom = Math.Clamp(zoom, 1, MaxZoom);
        double span = _durationMs / zoom;
        double anchor = anchorMs ?? (_positionMs >= _viewStartMs && _positionMs <= _viewStartMs + _viewSpanMs ? _positionMs : _viewStartMs + _viewSpanMs / 2);
        double ratio = _viewSpanMs > 0 ? (anchor - _viewStartMs) / _viewSpanMs : 0.5;
        SetView(anchor - ratio * span, span);
    }

    private void SetView(double start, double span)
    {
        span = Math.Clamp(span, Math.Min(MinSpanMs, Math.Max(1, _durationMs)), Math.Max(1, _durationMs));
        start = Math.Clamp(start, 0, Math.Max(0, _durationMs - span));
        bool changed = Math.Abs(start - _viewStartMs) > 0.5 || Math.Abs(span - _viewSpanMs) > 0.5;
        _viewStartMs = start;
        _viewSpanMs = span;
        UpdateAiLayout();
        Redraw();
        if (changed) ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---------- geometry helpers ----------
    private double ContentLeft => HeaderWidth;
    private double ContentWidth => Math.Max(1, ActualWidth - HeaderWidth);
    private double MsToX(double ms) => ContentLeft + (ms - _viewStartMs) / Math.Max(1, _viewSpanMs) * ContentWidth;
    private long XToMs(double x) => (long)Math.Round(Math.Clamp(_viewStartMs + (x - ContentLeft) / ContentWidth * _viewSpanMs, 0, _durationMs));

    protected override int VisualChildrenCount => 2;
    protected override Visual GetVisualChild(int index) => index == 0 ? _static : _playhead;

    /// <summary>Queues one repaint; several changes in the same dispatcher turn are drawn together.</summary>
    public void Redraw()
    {
        if (_redrawQueued) return;
        _redrawQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            _redrawQueued = false;
            DrawStatic();
            DrawPlayhead();
        }));
    }

    private Brush Res(string key, Color fallback)
    {
        if (TryFindResource(key) is Brush b) return b;
        var created = new SolidColorBrush(fallback);
        created.Freeze();
        return created;
    }

    private static Brush Solid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private FormattedText Text(string s, double size, Brush brush, bool bold = false)
    {
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        return new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            bold ? BoldFace : RegularFace, size, brush, dip);
    }

    private void DrawStatic()
    {
        using DrawingContext dc = _static.RenderOpen();
        double w = ActualWidth, h = ActualHeight;
        if (w < HeaderWidth + 10 || h < 10) return;

        Brush bg = Res("PoliceBackgroundBrush", Color.FromRgb(0x16, 0x1A, 0x1F));
        Brush surface = Res("PoliceSurfaceBrush", Color.FromRgb(0x1F, 0x25, 0x2B));
        Brush line = Res("PoliceBorderBrush", Color.FromRgb(0x3A, 0x43, 0x4D));
        Brush text = Res("PoliceTextBrush", Color.FromRgb(0xF2, 0xF5, 0xF8));
        Brush muted = Res("PoliceSubTextBrush", Color.FromRgb(0xC7, 0xCD, 0xD3));
        Color accent = Res("PolicePrimaryBrush", Color.FromRgb(0x4C, 0x87, 0xF6)) is SolidColorBrush sb ? sb.Color : Color.FromRgb(0x4C, 0x87, 0xF6);
        var linePen = new Pen(line, 1);
        linePen.Freeze();

        double yMarkers = RulerHeight, yAi = yMarkers + MarkerHeight, ySpeed = yAi + AiTrackHeight, yPlates = ySpeed + SpeedTrackHeight;
        double yVideo = yPlates + PlateTrackHeight, yAudio = yVideo + VideoHeight, yEnd = yAudio + AudioHeight;

        dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));
        dc.DrawRectangle(surface, null, new Rect(0, 0, w, RulerHeight));
        dc.DrawRectangle(surface, null, new Rect(0, 0, HeaderWidth, h));

        // track headers (clipped so long translations never spill into the tracks)
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, HeaderWidth - 1, h)));
        DrawHeader(dc, MarkerTrackLabel, null, yMarkers, MarkerHeight, text, muted);
        if (AiTrackHeight > 0)
            DrawHeader(dc, AiTrackLabel, _aiStatus, yAi, AiTrackHeight, text, muted);
        if (SpeedTrackHeight > 0)
            DrawHeader(dc, SpeedTrackLabel, AutoAnalysisChannelBadge ?? (_speeds.Any(s => s.Source == SpeedSource.Osd) ? "km/h" : LanguageManager.Pick("추정", "est.")), ySpeed, SpeedTrackHeight, text, muted);
        if (PlateTrackHeight > 0)
            DrawHeader(dc, PlateTrackLabel, null, yPlates, PlateTrackHeight, text, muted);
        DrawHeader(dc, VideoTrackLabel, ChannelBadge, yVideo, VideoHeight, text, muted);
        DrawHeader(dc, AudioTrackLabel, ChannelBadge, yAudio, AudioHeight, text, muted);
        dc.Pop();
        foreach (double y in new[] { yMarkers, yVideo, yAudio, yEnd })
            dc.DrawLine(linePen, new Point(0, y - 0.5), new Point(w, y - 0.5));
        if (PlateTrackHeight > 0)
            dc.DrawLine(linePen, new Point(0, yPlates - 0.5), new Point(w, yPlates - 0.5));
        if (AiTrackHeight > 0)
            dc.DrawLine(linePen, new Point(0, yAi - 0.5), new Point(w, yAi - 0.5));
        if (SpeedTrackHeight > 0)
            dc.DrawLine(linePen, new Point(0, ySpeed - 0.5), new Point(w, ySpeed - 0.5));
        dc.DrawLine(linePen, new Point(HeaderWidth - 0.5, 0), new Point(HeaderWidth - 0.5, h));

        if (_durationMs <= 0 || _viewSpanMs <= 0) return;

        dc.PushClip(new RectangleGeometry(new Rect(ContentLeft, 0, ContentWidth, h)));
        DrawRuler(dc, muted, line);
        DrawVideoTrack(dc, yVideo, accent);
        DrawAudioTrack(dc, yAudio, accent, muted);
        DrawMarkers(dc, yMarkers, yAudio);
        DrawLoop(dc, yMarkers, yEnd);
        DrawPlateMarkers(dc, yPlates);
        DrawAutoViolations(dc, yAi);
        DrawSpeedTrack(dc, ySpeed, muted);
        dc.Pop();
    }

    private void DrawHeader(DrawingContext dc, string title, string? sub, double y, double height, Brush text, Brush muted)
    {
        const double left = 9;
        FormattedText t = Text(title, height < 20 ? 10.5 : 11.5, text, bold: true);
        if (string.IsNullOrEmpty(sub))
        {
            dc.DrawText(t, new Point(left, y + (height - t.Height) / 2));
            return;
        }
        FormattedText s = Text(sub, 10, muted);
        if (t.Height + s.Height <= height - 2)
        {
            double top = y + (height - t.Height - s.Height) / 2;
            dc.DrawText(t, new Point(left, top));
            dc.DrawText(s, new Point(left, top + t.Height));
        }
        else
        {
            // Compact tracks: put the channel badge on the same line.
            double top = y + (height - t.Height) / 2;
            dc.DrawText(t, new Point(left, top));
            dc.DrawText(s, new Point(left + t.WidthIncludingTrailingWhitespace + 4, top + (t.Height - s.Height) / 2));
        }
    }

    private static readonly double[] TickStepsMs =
    {
        100, 200, 500, 1000, 2000, 5000, 10000, 15000, 30000, 60000, 120000, 300000, 600000, 900000, 1800000, 3600000
    };

    private void DrawRuler(DrawingContext dc, Brush muted, Brush line)
    {
        double pxPerMs = ContentWidth / _viewSpanMs;
        double step = TickStepsMs.FirstOrDefault(s => s * pxPerMs >= 72, TickStepsMs[^1]);
        double minor = step / 5;
        var majorPen = new Pen(muted, 1); majorPen.Freeze();
        var minorPen = new Pen(line, 1); minorPen.Freeze();
        double first = Math.Floor(_viewStartMs / minor) * minor;
        for (double t = first; t <= _viewStartMs + _viewSpanMs + minor; t += minor)
        {
            double x = Math.Round(MsToX(t)) + 0.5;
            bool major = Math.Abs(t / step - Math.Round(t / step)) < 1e-6;
            dc.DrawLine(major ? majorPen : minorPen, new Point(x, RulerHeight - (major ? 8 : 4)), new Point(x, RulerHeight));
            if (major)
                dc.DrawText(Text(FormatRuler((long)t, step), 10, muted), new Point(x + 3, 3));
        }
    }

    private static string FormatRuler(long ms, double step)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        string head = t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : t.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
        return step < 1000 ? head + "." + (t.Milliseconds / 100).ToString(CultureInfo.InvariantCulture) : head;
    }

    private void DrawVideoTrack(DrawingContext dc, double y, Color accent)
    {
        double pad = VideoHeight >= 40 ? 4 : 3;
        double top = y + pad, height = VideoHeight - pad * 2;
        double x0 = Math.Max(ContentLeft, MsToX(0)), x1 = Math.Min(ContentLeft + ContentWidth, MsToX(_durationMs));
        var clipRect = new Rect(x0, top, Math.Max(0, x1 - x0), height);
        dc.DrawRoundedRectangle(Solid(Color.FromArgb(0xFF, 0x20, 0x2A, 0x38)), null, clipRect, 4, 4);

        if (_thumbnails.Count > 0)
        {
            ImageSource first = _thumbnails[0].Image;
            double aspect = first.Height > 0 ? first.Width / first.Height : 16.0 / 9;
            double tileW = Math.Max(24, height * aspect);
            dc.PushClip(new RectangleGeometry(clipRect, 4, 4));
            double pxPerMs = ContentWidth / _viewSpanMs;
            // Anchor tiles to absolute time so they do not swim while scrolling.
            double tileMs = tileW / pxPerMs;
            double startMs = Math.Floor(_viewStartMs / tileMs) * tileMs;
            for (double t = startMs; t < _viewStartMs + _viewSpanMs; t += tileMs)
            {
                TimelineThumbnail thumb = Nearest(t + tileMs / 2);
                double x = MsToX(t);
                dc.DrawImage(thumb.Image, new Rect(x, top, tileW, height));
                dc.DrawLine(ThumbnailSeparatorPen, new Point(x + 0.5, top), new Point(x + 0.5, top + height));
            }
            dc.Pop();
        }
        var border = new Pen(Solid(Color.FromArgb(0xCC, accent.R, accent.G, accent.B)), 1);
        border.Freeze();
        dc.DrawRoundedRectangle(null, border, new Rect(clipRect.X + 0.5, clipRect.Y + 0.5, Math.Max(0, clipRect.Width - 1), clipRect.Height - 1), 4, 4);
    }

    private static readonly Pen ThumbnailSeparatorPen = CreateFrozenPen(Color.FromArgb(0x80, 0, 0, 0), 1);

    private static Pen CreateFrozenPen(Color color, double thickness)
    {
        var pen = new Pen(Solid(color), thickness);
        pen.Freeze();
        return pen;
    }

    private TimelineThumbnail Nearest(double ms)
    {
        int lo = 0, hi = _thumbnails.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (_thumbnails[mid].PositionMs < ms) lo = mid + 1; else hi = mid;
        }
        if (lo > 0 && Math.Abs(_thumbnails[lo - 1].PositionMs - ms) < Math.Abs(_thumbnails[lo].PositionMs - ms)) lo--;
        return _thumbnails[lo];
    }

    private void DrawAudioTrack(DrawingContext dc, double y, Color accent, Brush muted)
    {
        double pad = AudioHeight >= 44 ? 4 : 3;
        double top = y + pad, height = AudioHeight - pad * 2, mid = top + height / 2;
        double x0 = Math.Max(ContentLeft, MsToX(0)), x1 = Math.Min(ContentLeft + ContentWidth, MsToX(_durationMs));
        var bodyRect = new Rect(x0, top, Math.Max(0, x1 - x0), height);
        dc.DrawRoundedRectangle(Solid(Color.FromArgb(0xFF, 0x14, 0x22, 0x35)), null, bodyRect, 4, 4);

        AudioLoudnessProfile? p = _profile;
        if (p is not { HasAudio: true } || p.LevelsDb.Length == 0)
        {
            if (!string.IsNullOrEmpty(AudioStatusText))
            {
                FormattedText t = Text(AudioStatusText, 11, muted);
                dc.DrawText(t, new Point(ContentLeft + 10, mid - t.Height / 2));
            }
            return;
        }

        float[] levels = p.LevelsDb;
        double floorDb = Math.Max(AudioLoudnessAnalyzer.FloorDb, p.BackgroundDb - 8);
        double topDb = Math.Max(p.MaxDb, floorDb + 24);
        int columns = (int)Math.Ceiling(x1 - x0);
        if (columns <= 0) return;
        var amps = new double[columns];
        for (int c = 0; c < columns; c++)
        {
            double t0 = XToMsExact(x0 + c), t1 = XToMsExact(x0 + c + 1);
            int i0 = Math.Max(0, (int)(t0 / p.WindowMs));
            int i1 = Math.Min(levels.Length, Math.Max(i0 + 1, (int)Math.Ceiling(t1 / p.WindowMs)));
            float max = AudioLoudnessAnalyzer.FloorDb;
            for (int i = i0; i < i1; i++) if (levels[i] > max) max = levels[i];
            amps[c] = Math.Clamp((max - floorDb) / (topDb - floorDb), 0.02, 1);
        }
        double half = height / 2 - 1;
        var geom = new StreamGeometry();
        using (StreamGeometryContext ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(x0, mid), true, true);
            for (int c = 0; c < columns; c++) ctx.LineTo(new Point(x0 + c + 0.5, mid - amps[c] * half), true, false);
            for (int c = columns - 1; c >= 0; c--) ctx.LineTo(new Point(x0 + c + 0.5, mid + amps[c] * half), true, false);
        }
        geom.Freeze();

        var fill = new LinearGradientBrush { StartPoint = new Point(0, top), EndPoint = new Point(0, top + height), MappingMode = BrushMappingMode.Absolute };
        fill.GradientStops.Add(new GradientStop(Color.FromRgb(0xEF, 0x44, 0x44), 0.0));
        fill.GradientStops.Add(new GradientStop(Color.FromRgb(0xF5, 0x9E, 0x0B), 0.22));
        fill.GradientStops.Add(new GradientStop(accent, 0.40));
        fill.GradientStops.Add(new GradientStop(accent, 0.60));
        fill.GradientStops.Add(new GradientStop(Color.FromRgb(0xF5, 0x9E, 0x0B), 0.78));
        fill.GradientStops.Add(new GradientStop(Color.FromRgb(0xEF, 0x44, 0x44), 1.0));
        fill.Freeze();
        dc.DrawGeometry(fill, null, geom);
    }

    private double XToMsExact(double x) => _viewStartMs + (x - ContentLeft) / ContentWidth * _viewSpanMs;

    private static readonly Brush StrongBrush = Solid(Color.FromRgb(0xEF, 0x44, 0x44));
    private static readonly Brush MediumBrush = Solid(Color.FromRgb(0xF5, 0x9E, 0x0B));

    private void DrawMarkers(DrawingContext dc, double y, double yAudio)
    {
        Brush bookmark = Res("KrdsTimelineBookmarkBrush", Color.FromRgb(0x5C, 0xB8, 0xFF));
        double loudHeight = Math.Min(16, MarkerHeight - 4);
        double bookmarkHeight = Math.Min(13, MarkerHeight - 6);
        if (_searchSpans.Count > 0)
        {
            Brush band = Solid(Color.FromRgb(0x00, 0xC2, 0xD1));
            foreach (var (start, end) in _searchSpans)
            {
                double x0 = MsToX(start), x1 = Math.Max(MsToX(end), x0 + 3);
                bool sel = _searchSelectedMs is long a && a >= start && a <= end;
                dc.PushOpacity(sel ? 0.95 : 0.55);
                dc.DrawRectangle(band, null, new Rect(x0, y + MarkerHeight - (sel ? 6 : 4), x1 - x0, sel ? 6 : 4));
                dc.Pop();
            }
        }
        foreach (long ms in _bookmarks)
            DrawPin(dc, MsToX(ms), y + (MarkerHeight - bookmarkHeight) / 2, bookmarkHeight * 0.77, bookmarkHeight, bookmark);

        if (_profile is not { } p) return;
        foreach (LoudAudioEvent ev in p.Events)
        {
            double x = MsToX(ev.PeakMs);
            Brush b = ev.IsStrong ? StrongBrush : MediumBrush;
            DrawPin(dc, x, y + (MarkerHeight - loudHeight) / 2, loudHeight * 0.75, loudHeight, b);
            var pen = new Pen(b, 1) { DashStyle = new DashStyle(new double[] { 2, 2 }, 0) };
            pen.Freeze();
            dc.PushOpacity(0.55);
            dc.DrawLine(pen, new Point(Math.Round(x) + 0.5, yAudio + 2), new Point(Math.Round(x) + 0.5, yAudio + AudioHeight - 2));
            dc.Pop();
        }
    }

    private void DrawPlateMarkers(DrawingContext dc, double y)
    {
        Brush plateBrush = Res("KrdsSuccessBrush", Color.FromRgb(0x22, 0x87, 0x38));
        foreach (TimelinePlateMarker marker in _plateMarkers)
        {
            if (!IsPlateMarkerInView(marker)) continue;
            double x = MsToX(marker.PositionMs);
            dc.DrawRoundedRectangle(plateBrush, null, new Rect(x - 6, y + PlateTrackHeight / 2 - 3.5, 12, 7), 2, 2);
        }
    }

    public static Color AutoViolationColor(AutoViolationKind kind)
    {
        var (r, g, b) = AutoViolationEvent.ColorRgb(kind);
        return Color.FromRgb(r, g, b);
    }

    private void UpdateAiLayout()
    {
        _aiLayout.Clear();
        _aiOverflowBadges.Clear();
        if (_aiEvents.Count == 0)
        {
            _aiLaneCount = 1;
            Height = TotalHeight;
            return;
        }

        double contentLeft = HeaderWidth;
        double contentWidth = ActualWidth > HeaderWidth + 20 ? ActualWidth - HeaderWidth : 800;
        double viewStart = _viewSpanMs > 0 ? _viewStartMs : 0;
        double viewSpan = _viewSpanMs > 0 ? _viewSpanMs : Math.Max(1, _durationMs);
        double XOf(double ms) => contentLeft + (ms - viewStart) / Math.Max(1, viewSpan) * contentWidth;

        (double Left, double Right) SpanOf(AutoViolationEvent ev)
        {
            double x0 = XOf(ev.StartMs), x1 = XOf(ev.EndMs);
            if (x1 - x0 < 10)
            {
                double mid = (x0 + x1) / 2;
                x0 = mid - 5;
                x1 = mid + 5;
            }
            return (x0, x1);
        }

        var laneEnds = new double[MaxAiLanes];
        Array.Fill(laneEnds, double.NegativeInfinity);
        int maxLaneUsed = 0;

        foreach (AutoViolationEvent ev in _aiEvents.OrderBy(e => e.StartMs).ThenBy(e => e.AnchorMs).ThenBy(e => e.Kind))
        {
            var (left, right) = SpanOf(ev);
            int chosen = -1;
            for (int lane = 0; lane < MaxAiLanes; lane++)
            {
                if (left > laneEnds[lane] + 2)
                {
                    chosen = lane;
                    break;
                }
            }

            if (chosen >= 0)
            {
                laneEnds[chosen] = right;
                maxLaneUsed = Math.Max(maxLaneUsed, chosen);
                _aiLayout.Add((ev, chosen));
            }
            else
            {
                int overflowLane = MaxAiLanes - 1;
                maxLaneUsed = Math.Max(maxLaneUsed, overflowLane);
                laneEnds[overflowLane] = Math.Max(laneEnds[overflowLane], right);
                _aiLayout.Add((ev, overflowLane));
                int existingIdx = _aiOverflowBadges.FindIndex(b => Math.Abs(b.X - right) <= 18);
                if (existingIdx >= 0)
                    _aiOverflowBadges[existingIdx] = (Math.Max(_aiOverflowBadges[existingIdx].X, right), overflowLane, _aiOverflowBadges[existingIdx].ExtraCount + 1);
                else
                    _aiOverflowBadges.Add((right, overflowLane, 1));
            }
        }

        _aiLaneCount = Math.Max(1, maxLaneUsed + 1);
        Height = TotalHeight;
    }

    private Rect AiLaneRect(AutoViolationEvent ev, int lane, double y, double h)
    {
        double x0 = MsToX(ev.StartMs), x1 = MsToX(ev.EndMs);
        if (x1 - x0 < 10) { double mid = (x0 + x1) / 2; x0 = mid - 5; x1 = mid + 5; }
        if (_aiLaneCount <= 1) return new Rect(x0, y + 3, x1 - x0, Math.Max(4, h - 6));
        double laneTop = y + 3 + lane * AiLanePitch;
        return new Rect(x0, laneTop, x1 - x0, Math.Max(4, AiLanePitch - 2));
    }

    private void DrawAutoViolations(DrawingContext dc, double y)
    {
        if (AiTrackHeight <= 0) return;
        double h = AiTrackHeight;
        if (_aiProgress >= 0)
        {
            double x0 = Math.Max(ContentLeft, MsToX(0)), x1 = Math.Min(ContentLeft + ContentWidth, MsToX(_durationMs));
            double done = MsToX(_durationMs * _aiProgress);
            dc.DrawRectangle(Solid(Color.FromArgb(0x55, 0x4C, 0x87, 0xF6)), null,
                new Rect(x0, y + 4, Math.Max(0, Math.Min(done, x1) - x0), Math.Max(2, h - 8)));
            FormattedText msg = Text(LanguageManager.Pick($"AI가 법규 위반 의심 구간을 찾는 중… {_aiProgress * 100:0}%", $"AI is looking for possible violations… {_aiProgress * 100:0}%"), Math.Min(10.5, h - 6),
                Res("PoliceSubTextBrush", Color.FromRgb(0xC7, 0xCD, 0xD3)));
            dc.DrawText(msg, new Point(ContentLeft + 8, y + (h - msg.Height) / 2));
        }

        if (_aiLayout.Count != _aiEvents.Count) UpdateAiLayout();
        foreach (var (ev, lane) in _aiLayout)
        {
            Rect r = AiLaneRect(ev, lane, y, h);
            if (r.Right < ContentLeft || r.Left > ContentLeft + ContentWidth) continue;
            Color c = AutoViolationColor(ev.Kind);
            bool selected = ReferenceEquals(ev, _selectedAiEvent);
            byte alpha = (byte)Math.Clamp((selected ? 160 : 95) + ev.Confidence * 150, 95, 255);
            var fill = Solid(Color.FromArgb(alpha, c.R, c.G, c.B));
            var pen = selected ? new Pen(Brushes.White, 2) : new Pen(Solid(c), 1);
            pen.Freeze();
            dc.DrawRoundedRectangle(fill, pen, r, 3, 3);
            if (r.Width >= 26)
            {
                FormattedText label = Text(ev.KindLabel, Math.Min(10.0, r.Height - 2), Brushes.White, bold: true);
                if (label.Width + 6 <= r.Width)
                    dc.DrawText(label, new Point(r.X + 4, r.Y + (r.Height - label.Height) / 2));
            }
        }
        foreach (var (ev, lane) in _aiLayout)
        {
            Rect r = AiLaneRect(ev, lane, y, h);
            double x = MsToX(ev.AnchorMs);
            if (x < ContentLeft || x > ContentLeft + ContentWidth) continue;
            bool selected = ReferenceEquals(ev, _selectedAiEvent);
            var pin = new Pen(selected ? Brushes.White : Solid(AutoViolationColor(ev.Kind)), selected ? 2.5 : 2);
            pin.Freeze();
            dc.DrawLine(pin, new Point(x, r.Top - 1), new Point(x, r.Bottom + 1));
            if (selected)
                DrawPin(dc, x, Math.Max(y, r.Top - 4), 6, 5, Brushes.White);
        }
        foreach (var (bx, lane, extra) in _aiOverflowBadges)
        {
            if (bx < ContentLeft || bx > ContentLeft + ContentWidth) continue;
            double laneTop = y + 3 + lane * AiLanePitch;
            FormattedText badgeText = Text($"+{extra}", 9.5, Brushes.White, bold: true);
            double bw = badgeText.Width + 8;
            var badgeRect = new Rect(Math.Min(ContentLeft + ContentWidth - bw - 2, bx + 2), laneTop, bw, Math.Max(12, AiLanePitch - 2));
            var bg = Solid(Color.FromArgb(0xEE, 0x1E, 0x29, 0x3B));
            var border = new Pen(Brushes.White, 1); border.Freeze();
            dc.DrawRoundedRectangle(bg, border, badgeRect, 3, 3);
            dc.DrawText(badgeText, new Point(badgeRect.X + 4, badgeRect.Y + (badgeRect.Height - badgeText.Height) / 2));
        }
    }

    private static readonly Color SpeedColor = Color.FromRgb(0x38, 0xBD, 0xF8);

    /// <summary>Area graph of the on-screen speed plus numbers at readable spacing; gaps over 2.5 s break the line.</summary>
    private void DrawSpeedTrack(DrawingContext dc, double y, Brush muted)
    {
        double h = SpeedTrackHeight;
        if (h <= 0) return;
        // Axis spans the clip's own range (rounded to 20 km/h, at least 40 wide) so changes stay visible.
        double vmax = Math.Max(20, Math.Ceiling(_speedMax / 20.0) * 20);
        double vmin = Math.Max(0, Math.Floor((_speedMin - 5) / 20.0) * 20);
        if (vmax - vmin < 40) vmin = Math.Max(0, vmax - 40);
        double fontSize = Math.Clamp(h * 0.3, 8, 9.5);
        double numberRow = fontSize + 4;          // numbers on their own row so they never hide the line
        double top = y + numberRow + 1, bottom = y + h - 2;
        double Y(int v) => bottom - (bottom - top) * Math.Clamp((v - vmin) / (vmax - vmin), 0, 1);
        double left = ContentLeft, right = ContentLeft + ContentWidth;

        var fill = Solid(Color.FromArgb(0x40, SpeedColor.R, SpeedColor.G, SpeedColor.B));
        var pen = new Pen(Solid(SpeedColor), 1.3);
        pen.Freeze();
        // Rough (ground-motion only) values: faded dashed line, no fill.
        var roughPen = new Pen(Solid(Color.FromArgb(0x90, SpeedColor.R, SpeedColor.G, SpeedColor.B)), 1) { DashStyle = DashStyles.Dash };
        roughPen.Freeze();
        var geo = new StreamGeometry();
        var roughGeo = new StreamGeometry();
        var area = new StreamGeometry();
        using (StreamGeometryContext solidLine = geo.Open())
        using (StreamGeometryContext roughLine = roughGeo.Open())
        using (StreamGeometryContext fillCtx = area.Open())
        {
            int i = 0;
            while (i < _speeds.Count)
            {
                // one continuous run of one kind (measured vs rough)
                int j = i;
                bool rough = _speeds[i].Source == SpeedSource.Rough;
                while (j + 1 < _speeds.Count && _speeds[j + 1].TimeMs - _speeds[j].TimeMs <= 2500
                       && (_speeds[j + 1].Source == SpeedSource.Rough) == rough) j++;
                StreamGeometryContext line = rough ? roughLine : solidLine;
                double x0 = MsToX(_speeds[i].TimeMs), x1 = MsToX(_speeds[j].TimeMs);
                if (x1 >= left - 2 && x0 <= right + 2 && j > i)
                {
                    line.BeginFigure(new Point(x0, Y(_speeds[i].Kmh)), false, false);
                    if (!rough)
                    {
                        fillCtx.BeginFigure(new Point(x0, bottom), true, true);
                        fillCtx.LineTo(new Point(x0, Y(_speeds[i].Kmh)), false, false);
                    }
                    double lastX = x0;
                    for (int k = i + 1; k <= j; k++)
                    {
                        double x = MsToX(_speeds[k].TimeMs);
                        if (x - lastX < 0.75 && k < j) continue; // thin out when zoomed far out
                        var pt = new Point(x, Y(_speeds[k].Kmh));
                        line.LineTo(pt, true, true);
                        if (!rough) fillCtx.LineTo(pt, false, false);
                        lastX = x;
                    }
                    if (!rough) fillCtx.LineTo(new Point(lastX, bottom), false, false);
                }
                i = j + 1;
            }
        }
        geo.Freeze();
        roughGeo.Freeze();
        area.Freeze();
        dc.DrawGeometry(fill, null, area);
        dc.DrawGeometry(null, pen, geo);
        dc.DrawGeometry(null, roughPen, roughGeo);

        // Numbers roughly every 70 px on the top row, each with a tick down to its point on the graph.
        var tickPen = new Pen(Solid(Color.FromArgb(0x70, SpeedColor.R, SpeedColor.G, SpeedColor.B)), 1);
        tickPen.Freeze();
        double nextX = double.NegativeInfinity;
        foreach (SpeedSample s in _speeds)
        {
            double x = MsToX(s.TimeMs);
            if (x < left || x > right || x < nextX) continue;
            bool rough = s.Source == SpeedSource.Rough;
            FormattedText t = Text((rough ? "~" : "") + s.Kmh.ToString(CultureInfo.InvariantCulture), fontSize,
                rough ? muted : Brushes.White, bold: !rough);
            double tx = Math.Min(x - t.Width / 2, right - t.Width - 2);
            dc.DrawText(t, new Point(Math.Max(left + 1, tx), y + 1));
            dc.DrawLine(tickPen, new Point(x, y + numberRow), new Point(x, Y(s.Kmh)));
            nextX = x + Math.Max(70, t.Width + 24);
        }
    }

    private string? HitSpeed(Point p)
    {
        double top = RulerHeight + MarkerHeight + AiTrackHeight;
        if (SpeedTrackHeight <= 0 || p.X < ContentLeft || p.Y < top || p.Y >= top + SpeedTrackHeight) return null;
        long ms = XToMs(p.X);
        SpeedSample? best = null;
        foreach (SpeedSample s in _speeds)
            if (Math.Abs(s.TimeMs - ms) <= 1500 && (best is null || Math.Abs(s.TimeMs - ms) < Math.Abs(best.Value.TimeMs - ms)))
                best = s;
        return best is { } b
            ? $"{FormatRuler(b.TimeMs, 100)} · {b.ReviewText}" +
                (b.Source == SpeedSource.Rough ? LanguageManager.Pick("\n과속 후보 판정에서 제외한 값", "\nNot used for speeding candidates") : string.Empty)
            : null;
    }

    private Rect AutoViolationRect(AutoViolationEvent ev, double y, double h)
    {
        double x0 = MsToX(ev.StartMs), x1 = MsToX(ev.EndMs);
        if (x1 - x0 < 10) { double mid = (x0 + x1) / 2; x0 = mid - 5; x1 = mid + 5; }
        return new Rect(x0, y + 3, x1 - x0, Math.Max(4, h - 6));
    }

    internal IReadOnlyList<AutoViolationEvent> HitAutoViolations(Point p)
    {
        double top = RulerHeight + MarkerHeight;
        if (AiTrackHeight <= 0 || p.X < ContentLeft || p.X > ContentLeft + ContentWidth ||
            p.Y < top || p.Y >= top + AiTrackHeight)
            return Array.Empty<AutoViolationEvent>();
        return _aiEvents
            .Select(ev => (ev, r: AutoViolationRect(ev, top, AiTrackHeight)))
            .Where(t => p.X >= t.r.Left - 3 && p.X <= t.r.Right + 3)
            .OrderBy(t => t.ev.AnchorMs)
            .ThenBy(t => t.ev.Kind)
            .Select(t => t.ev)
            .ToArray();
    }

    private AutoViolationEvent? HitAutoViolationDirect(Point p, IReadOnlyList<AutoViolationEvent> candidates)
    {
        if (candidates.Count == 0) return null;
        if (candidates.Count == 1) return candidates[0];
        double top = RulerHeight + MarkerHeight;
        if (_aiLayout.Count != _aiEvents.Count) UpdateAiLayout();
        if (_aiOverflowBadges.Any(b => p.X >= b.X - 2 && p.X <= b.X + 28)) return null;
        var inLane = _aiLayout
            .Where(t => candidates.Contains(t.Event))
            .Select(t => (t.Event, r: AiLaneRect(t.Event, t.Lane, top, AiTrackHeight)))
            .Where(t => p.X >= t.r.Left - 2 && p.X <= t.r.Right + 2 && p.Y >= t.r.Top - 1 && p.Y <= t.r.Bottom + 1)
            .Select(t => t.Event)
            .ToArray();
        return inLane.Length == 1 ? inLane[0] : null;
    }

    internal ContextMenu BuildAutoViolationMenu(IReadOnlyList<AutoViolationEvent> events)
    {
        var menu = new ContextMenu { PlacementTarget = this, Placement = PlacementMode.MousePoint };
        foreach (AutoViolationEvent candidate in events)
        {
            var item = new MenuItem
            {
                Header = $"{menu.Items.Count + 1}. {FormatRuler(candidate.AnchorMs, 100)} · {candidate.ReviewKindText} · {candidate.SubjectLabel}",
                ToolTip = candidate.Detail
            };
            item.Click += (_, _) => AutoViolationActivated?.Invoke(this, candidate);
            menu.Items.Add(item);
        }
        return menu;
    }

    private bool IsPlateMarkerInView(TimelinePlateMarker marker)
        => marker.PositionMs >= _viewStartMs && marker.PositionMs <= Math.Min(_durationMs, _viewStartMs + _viewSpanMs);

    private static void DrawPin(DrawingContext dc, double x, double top, double width, double height, Brush brush)
    {
        var g = new StreamGeometry();
        using (StreamGeometryContext ctx = g.Open())
        {
            ctx.BeginFigure(new Point(x - width / 2, top), true, true);
            ctx.LineTo(new Point(x + width / 2, top), true, false);
            ctx.LineTo(new Point(x + width / 2, top + height * 0.62), true, false);
            ctx.LineTo(new Point(x, top + height), true, false);
            ctx.LineTo(new Point(x - width / 2, top + height * 0.62), true, false);
        }
        g.Freeze();
        dc.DrawGeometry(brush, null, g);
    }

    private void DrawLoop(DrawingContext dc, double yTop, double yBottom)
    {
        long? a = _drag == DragMode.Range ? Math.Min(_dragAnchorMs, _dragCurrentMs) : _loopStartMs;
        long? b = _drag == DragMode.Range ? Math.Max(_dragAnchorMs, _dragCurrentMs) : _loopEndMs;
        if (a is null || b is null || b.Value - a.Value < 1) return;
        double xa = MsToX(a.Value), xb = MsToX(b.Value);
        Brush band = Solid(Color.FromArgb((byte)(_loopActive ? 0x30 : 0x1C), 0xFA, 0xCC, 0x15));
        dc.DrawRectangle(band, null, new Rect(xa, yTop, Math.Max(1, xb - xa), yBottom - yTop));
        var aPen = new Pen(Res("KrdsTimelineMarkerABrush", Color.FromRgb(0x4C, 0xCB, 0x7A)), 2); aPen.Freeze();
        var bPen = new Pen(Res("KrdsTimelineMarkerBBrush", Color.FromRgb(0xFF, 0xCB, 0x05)), 2); bPen.Freeze();
        dc.DrawLine(aPen, new Point(xa, 0), new Point(xa, yBottom));
        dc.DrawLine(bPen, new Point(xb, 0), new Point(xb, yBottom));
    }

    private static readonly Brush PlayheadBrush = Solid(Color.FromRgb(0xEF, 0x44, 0x44));

    private void DrawPlayhead()
    {
        using DrawingContext dc = _playhead.RenderOpen();
        if (_durationMs <= 0 || ActualWidth < HeaderWidth + 10) return;
        double x = MsToX(_positionMs);
        if (x < ContentLeft - 1 || x > ContentLeft + ContentWidth + 1) return;
        x = Math.Round(x) + 0.5;
        var pen = new Pen(PlayheadBrush, 1.5);
        pen.Freeze();
        dc.DrawLine(pen, new Point(x, 4), new Point(x, ActualHeight));
        var head = new StreamGeometry();
        using (StreamGeometryContext ctx = head.Open())
        {
            ctx.BeginFigure(new Point(x - 6, 0), true, true);
            ctx.LineTo(new Point(x + 6, 0), true, false);
            ctx.LineTo(new Point(x + 6, 8), true, false);
            ctx.LineTo(new Point(x, 14), true, false);
            ctx.LineTo(new Point(x - 6, 8), true, false);
        }
        head.Freeze();
        dc.DrawGeometry(PlayheadBrush, null, head);
    }

    // ---------- input ----------
    private LoudAudioEvent? HitLoudEvent(Point p)
    {
        if (_profile is null || p.Y < RulerHeight || p.Y > RulerHeight + MarkerHeight) return null;
        return _profile.Events
            .Select(e => (e, d: Math.Abs(MsToX(e.PeakMs) - p.X)))
            .Where(t => t.d <= 7)
            .OrderBy(t => t.d)
            .Select(t => t.e)
            .FirstOrDefault();
    }

    private long? HitBookmark(Point p)
    {
        if (p.Y < RulerHeight || p.Y > RulerHeight + MarkerHeight) return null;
        foreach (long ms in _bookmarks)
            if (Math.Abs(MsToX(ms) - p.X) <= 6) return ms;
        return null;
    }

    private TimelinePlateMarker? HitPlateMarker(Point p)
    {
        double top = RulerHeight + MarkerHeight + AiTrackHeight + SpeedTrackHeight;
        if (p.X < ContentLeft || p.Y < top || p.Y >= top + PlateTrackHeight) return null;

        return _plateMarkers.Where(IsPlateMarkerInView)
            .Select(marker => (Marker: marker, Distance: Math.Abs(MsToX(marker.PositionMs) - p.X)))
            .Where(hit => hit.Distance <= 7)
            .OrderBy(hit => hit.Distance)
            .Select(hit => hit.Marker)
            .FirstOrDefault();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_durationMs <= 0) return;
        Point p = e.GetPosition(this);
        if (p.X < ContentLeft) return;

        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && HitAutoViolations(p) is { Count: > 0 } candidates)
        {
            if (HitAutoViolationDirect(p, candidates) is { } direct) AutoViolationActivated?.Invoke(this, direct);
            else BuildAutoViolationMenu(candidates).IsOpen = true;
            e.Handled = true;
            return;
        }
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && HitPlateMarker(p) is { } plate)
        {
            PlateMarkerActivated?.Invoke(this, plate);
            e.Handled = true;
            return;
        }
        if (HitLoudEvent(p) is { } ev)
        {
            LoudEventActivated?.Invoke(this, ev);
            e.Handled = true;
            return;
        }
        if (HitBookmark(p) is { } bm)
        {
            SeekRequested?.Invoke(this, bm);
            e.Handled = true;
            return;
        }

        long ms = XToMs(p.X);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            _drag = DragMode.Range;
            _dragAnchorMs = _dragCurrentMs = ms;
            DrawStatic();
        }
        else
        {
            _drag = DragMode.Scrub;
            _lastScrubMs = ms;
            SeekRequested?.Invoke(this, ms);
        }
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (_durationMs <= 0) return;
        Point p = e.GetPosition(this);
        if (HitAutoViolations(p) is { Count: > 1 } candidates)
        {
            BuildAutoViolationMenu(candidates).IsOpen = true;
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point p = e.GetPosition(this);
        if (_drag != DragMode.None)
        {
            // Auto-scroll when dragging past the edges of a zoomed view.
            if (IsZoomed && (p.X < ContentLeft || p.X > ContentLeft + ContentWidth))
                SetView(_viewStartMs + (p.X < ContentLeft ? -1 : 1) * _viewSpanMs * 0.04, _viewSpanMs);
            long ms = XToMs(Math.Clamp(p.X, ContentLeft, ContentLeft + ContentWidth));
            if (_drag == DragMode.Range)
            {
                if (ms != _dragCurrentMs) { _dragCurrentMs = ms; DrawStatic(); }
            }
            else if (Math.Abs(ms - _lastScrubMs) >= Math.Max(1, _viewSpanMs / ContentWidth))
            {
                _lastScrubMs = ms;
                SeekRequested?.Invoke(this, ms);
            }
            return;
        }

        IReadOnlyList<AutoViolationEvent> candidates = HitAutoViolations(p);
        AutoViolationEvent? directAi = HitAutoViolationDirect(p, candidates);
        AutoViolationEvent? ai = directAi ?? candidates.FirstOrDefault();
        TimelinePlateMarker? plate = ai is null ? HitPlateMarker(p) : null;
        LoudAudioEvent? ev = ai is null && plate is null ? HitLoudEvent(p) : null;
        long? bm = ai is null && plate is null && ev is null ? HitBookmark(p) : null;
        Cursor = ai is not null || plate is not null || ev is not null || bm is not null ? Cursors.Hand : p.X >= ContentLeft ? Cursors.IBeam : null;
        object? tip = candidates.Count > 1
            ? (directAi is not null
                ? AutoViolationTooltip(directAi) + LanguageManager.Pick($"\n(동시 후보 {candidates.Count}건 · 우클릭으로 전체 목록)", $"\n({candidates.Count} overlapping candidates · right-click for all)")
                : LanguageManager.Pick($"검토 후보 {candidates.Count}건 · 클릭해서 선택", $"{candidates.Count} review candidates · click to choose"))
            : ai is not null ? AutoViolationTooltip(ai)
            : plate is not null ? PlateMarkerTooltip?.Invoke(plate)
            : ev is not null ? LoudEventTooltip?.Invoke(ev)
            : bm is null ? HitSpeed(p) : null;
        if (!Equals(ToolTip, tip)) ToolTip = tip;
    }

    private static string AutoViolationTooltip(AutoViolationEvent ev)
        => LanguageManager.Pick($"{FormatRuler(ev.AnchorMs, 100)} · {ev.Title} (신뢰도 {ev.Confidence * 100:0}%)\n{ev.Detail}\n클릭: 이 구간 선택 · AI 참고 표시이며 위반 판정이 아닙니다.", $"{FormatRuler(ev.AnchorMs, 100)} · {ev.Title} (confidence {ev.Confidence * 100:0}%)\n{ev.Detail}\nClick to select this section · AI reference only, not a ruling.");

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag == DragMode.None) return;
        DragMode mode = _drag;
        _drag = DragMode.None;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (mode == DragMode.Range)
        {
            long a = Math.Min(_dragAnchorMs, _dragCurrentMs), b = Math.Max(_dragAnchorMs, _dragCurrentMs);
            if (b - a >= 50) RangeSelected?.Invoke(this, (a, b));
            DrawStatic();
        }
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag == DragMode.None) return;
        _drag = DragMode.None;
        DrawStatic();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_durationMs <= 0) return;
        Point p = e.GetPosition(this);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            double anchor = p.X >= ContentLeft ? XToMsExact(p.X) : _positionMs;
            SetZoom(Zoom * (e.Delta > 0 ? 1.4 : 1 / 1.4), anchor);
        }
        else if (IsZoomed)
        {
            SetView(_viewStartMs - Math.Sign(e.Delta) * _viewSpanMs * 0.15, _viewSpanMs);
        }
        else
        {
            StepRequested?.Invoke(this, e.Delta > 0 ? 1 : -1);
        }
        e.Handled = true;
    }
}
