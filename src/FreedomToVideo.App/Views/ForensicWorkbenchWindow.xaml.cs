using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using FreedomToVideo.Engines;
using FreedomToVideo.Forensics;
using FreedomToVideo.Models;
using FreedomToVideo.Services;
using Microsoft.Win32;

namespace FreedomToVideo.Views;

public partial class ForensicWorkbenchWindow : Window
{
    private readonly string _videoPath;
    private readonly string _fileName;
    private readonly MediaMetadata? _metadata;
    private readonly IReadOnlyList<TimelineBookmark> _bookmarks;
    private readonly DateTime? _fileStartKst;
    private readonly long _startMs;
    private readonly long _endMs;
    private readonly BitmapSource _initialFrame;
    private readonly RedactedChannelSource? _redactionSource;
    private readonly ForensicSessionBundle _session = new();
    private CancellationTokenSource? _workCts;

    private List<SampledVideoFrame> _rangeFrames = new();

    // Tab 1: Violation Assist state
    private enum ViolPickState { None, DragPrimaryRoi, DragDoorRoi, DragVehicle, PickLinePoint1, PickLinePoint2, DragSignal }
    private ViolPickState _violPick;
    private bool _violDragging;
    private bool _nextDragIsDoor;
    private Point _violDragStart;
    private Rectangle? _violPreviewRect;
    private Int32Rect? _primaryRoi;
    private Int32Rect? _doorRoi;
    private Int32Rect? _vehicleRoi;
    private Int32Rect? _signalRoi;
    private (Point Start, Point End)? _crossingLine;
    private Point? _pendingLineStart;
    private IReadOnlyList<FreedomToVideo.AI.RoadObjectDetection> _roadDetections = Array.Empty<FreedomToVideo.AI.RoadObjectDetection>();
    private IReadOnlyList<FreedomToVideo.AI.RoadObjectDetection> _aiCandidateBoxes = Array.Empty<FreedomToVideo.AI.RoadObjectDetection>();
    private IReadOnlyList<double> _activeChartValues = Array.Empty<double>();
    private Color _activeChartColor = Color.FromRgb(0x25, 0x6E, 0xF4);

    // Tab 2: Homography state
    private enum HomogPickMode { None, Calibrate4Points, PickVehiclePoint }
    private HomogPickMode _homogPickMode;
    private readonly List<Point> _homogCalibPts = new();
    private HomographyCalibration? _calibration;
    private readonly List<(double TimeSec, Point Pt)> _trajectoryPts = new();

    // Tab 3: Audio cache
    private AudioAnalysisResult? _audioResult;

    // Tab 5: Redaction state
    private readonly List<RedactionRegion> _redactRegions = new();
    private bool _redactDragging;
    private Point _redactStart;
    private Rectangle? _redactPreviewRect;

    public ForensicWorkbenchWindow(
        string videoPath,
        string fileName,
        BitmapSource currentFrame,
        long startMs,
        long endMs,
        MediaMetadata? metadata,
        IReadOnlyList<TimelineBookmark> bookmarks,
        string? initialPlateSummary = null,
        DateTime? fileStartKst = null,
        RedactedChannelSource? redactionSource = null,
        AutoViolationEvent? autoViolationFocus = null,
        string? autoSpeedEvidence = null)
    {
        InitializeComponent();
        _videoPath = videoPath;
        _fileName = fileName;
        _initialFrame = currentFrame;
        _startMs = Math.Max(0, startMs);
        _endMs = Math.Max(_startMs + 500, endMs);
        _metadata = metadata;
        _bookmarks = bookmarks;
        _fileStartKst = fileStartKst;
        _redactionSource = redactionSource;
        _session.PlateSummary = initialPlateSummary;

        string channel = redactionSource?.Label is { } label && label.StartsWith("CH ", StringComparison.Ordinal) ? $" · {label}" : string.Empty;
        RangeSummaryText.Text =
            $"{_fileName}{channel} · 분석 구간: {_startMs / 1000.0:0.00}초 ~ {_endMs / 1000.0:0.00}초 (길이 {(_endMs - _startMs) / 1000.0:0.00}초)";
        StopLineTimeTextBox.Text = ((_startMs + _endMs) / 2000.0).ToString("0.00", CultureInfo.InvariantCulture);

        SetupStage(ViolStage, ViolFrameImage, ViolOverlayCanvas, _initialFrame);
        SetupStage(HomogStage, HomogFrameImage, HomogOverlayCanvas, _initialFrame);
        SetupStage(RedactStage, RedactFrameImage, RedactOverlayCanvas, _initialFrame);
        HomogFrameTimeText.Text = $"시각: {_startMs / 1000.0:0.00}초";
        HighlightActiveQuickChip(GetSelectedMajorPreset());
        UpdateViolationReadinessUi();

        Loaded += (_, _) =>
        {
            ThemeService.ApplyWindowChrome(this);
            if (autoViolationFocus is not null) ApplyAutoViolationFocus(autoViolationFocus, autoSpeedEvidence);
        };
        Closed += (_, _) =>
        {
            _workCts?.Cancel();
            _workCts?.Dispose();
            _rangeFrames.Clear();
            _roadDetections = Array.Empty<FreedomToVideo.AI.RoadObjectDetection>();
            _audioResult = null;
            _activeChartValues = Array.Empty<double>();
            ViolFrameImage.Source = null;
            HomogFrameImage.Source = null;
            RedactFrameImage.Source = null;
            BirdEyeImage.Source = null;
        };
    }

    private static void SetupStage(Grid stage, Image img, Canvas overlay, BitmapSource bmp)
    {
        img.Source = bmp;
        stage.Width = bmp.PixelWidth;
        stage.Height = bmp.PixelHeight;
        overlay.Width = bmp.PixelWidth;
        overlay.Height = bmp.PixelHeight;
    }

    private CancellationToken ResetWorkToken()
    {
        _workCts?.Cancel();
        _workCts?.Dispose();
        _workCts = new CancellationTokenSource();
        return _workCts.Token;
    }

    private void CancelActiveWork_Click(object sender, RoutedEventArgs e)
    {
        _workCts?.Cancel();
        ToastService.Instance.Show("진행 중이던 분석 작업을 중지했습니다.", ToastKind.Info);
    }

    private async Task<bool> EnsureRangeFramesLoadedAsync(CancellationToken ct)
    {
        if (_rangeFrames.Count >= 2) return true;

        RangeSummaryText.Text = $"{_fileName} · 구간 프레임 불러오는 중…";
        int maxWidth = _initialFrame.PixelWidth > 1280 ? 960 : 0;
        IReadOnlyList<SampledVideoFrame> extracted = await VideoFrameSequenceExtractor.ExtractRangeFramesAsync(
            _videoPath, _startMs, _endMs, requestedFps: 10.0, maxFrames: 80, maxWidth: maxWidth,
            ct, videoStreamOrdinal: _redactionSource?.StreamOrdinal ?? 0).ConfigureAwait(true);
        _rangeFrames = extracted.ToList();
        HomogFrameSlider.Maximum = Math.Max(0, _rangeFrames.Count - 1);
        HomogFrameSlider.Value = 0;
        UpdateHomogFrameDisplay(0);
        RangeSummaryText.Text =
            $"{_fileName} · {_startMs / 1000.0:0.00}초 ~ {_endMs / 1000.0:0.00}초";
        if (_rangeFrames.Count >= 2) return true;
        ToastService.Instance.Show("이 구간에서 분석에 필요한 프레임을 불러오지 못했습니다.", ToastKind.Warning);
        return false;
    }

    // ==================== TAB 1: VIOLATION ASSIST (12 MAJOR VIOLATIONS) ====================
    private MajorViolationPreset GetSelectedMajorPreset()
    {
        if (MajorPresetCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            Enum.TryParse<MajorViolationPreset>(tag, out MajorViolationPreset p))
            return p;
        return MajorViolationPreset.TurnSignalAndBrake;
    }

    private static bool IsLinePreset(MajorViolationPreset p) => p is
        MajorViolationPreset.CenterLineCrossing or
        MajorViolationPreset.SidewalkIntrusion or
        MajorViolationPreset.OverTakingSolidLine or
        MajorViolationPreset.RailroadOrFullStop;

    private void QuickPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        foreach (object item in MajorPresetCombo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag as string, tag, StringComparison.Ordinal))
            {
                MajorPresetCombo.SelectedItem = cbi;
                break;
            }
        }
    }

    private void HighlightActiveQuickChip(MajorViolationPreset preset)
    {
        Button[] chips = { ChipSignal, ChipCenterLine, ChipCrosswalk, ChipLamp };
        string activeTag = preset.ToString();
        Brush subtleBg = TryFindResource("KrdsPrimarySubtleBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xEC, 0xF2, 0xFE));
        Brush defaultBg = TryFindResource("KrdsCanvasBrush") as Brush ?? Brushes.White;
        Brush primaryStroke = TryFindResource("PolicePrimaryBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0x25, 0x6E, 0xF4));
        Brush defaultStroke = TryFindResource("KrdsBorderBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xCD, 0xD1, 0xD5));
        Brush primaryFg = TryFindResource("PolicePrimaryDarkBrush") as Brush ?? primaryStroke;
        Brush defaultFg = TryFindResource("PoliceTextBrush") as Brush ?? Brushes.Black;

        foreach (Button chip in chips)
        {
            bool selected = string.Equals(chip.Tag as string, activeTag, StringComparison.Ordinal);
            chip.Background = selected ? subtleBg : defaultBg;
            chip.BorderBrush = selected ? primaryStroke : defaultStroke;
            chip.Foreground = selected ? primaryFg : defaultFg;
            chip.FontWeight = selected ? FontWeights.Bold : FontWeights.Normal;
        }
    }

    private void UpdateViolationReadinessUi()
    {
        MajorViolationPreset preset = GetSelectedMajorPreset();
        (bool ready, string message) = preset switch
        {
            MajorViolationPreset.TrafficLightRedSync => _signalRoi.HasValue
                ? (true, "● 분석 준비 완료 — 아래 3단계 실행 버튼을 누르세요.")
                : (false, "○ 준비 필요: 왼쪽 화면에서 신호등 영역을 드래그해 지정하세요."),
            MajorViolationPreset.OpenDoorDeparture => (_primaryRoi.HasValue && _doorRoi.HasValue)
                ? (true, "● 분석 준비 완료 — 차량·도어 영역이 모두 지정되었습니다.")
                : (false, !_primaryRoi.HasValue
                    ? "○ 준비 필요: 먼저 차량 전체 영역을 드래그해 지정하세요."
                    : "○ 준비 필요: [도어 영역 지정 전환] 후 문 위치를 드래그하세요."),
            MajorViolationPreset.CenterLineCrossing or MajorViolationPreset.SidewalkIntrusion or
            MajorViolationPreset.OverTakingSolidLine or MajorViolationPreset.RailroadOrFullStop =>
                (_crossingLine.HasValue && _vehicleRoi.HasValue)
                    ? (true, "● 분석 준비 완료 — 기준선과 차량 영역이 모두 지정되었습니다.")
                    : (false, !_crossingLine.HasValue && !_vehicleRoi.HasValue
                        ? "○ 준비 필요: 기준선(2점 긋기/황색선 자동)과 차량 영역을 모두 지정하세요."
                        : !_crossingLine.HasValue
                            ? "○ 준비 필요: 기준선(2점 긋기 또는 황색선 자동 찾기)을 지정하세요."
                            : "○ 준비 필요: 왼쪽 화면에서 대상 차량 영역을 드래그해 지정하세요."),
            MajorViolationPreset.CrosswalkPedestrian or MajorViolationPreset.SchoolZonePedestrian => _primaryRoi.HasValue
                ? (true, "● 분석 준비 완료 — 횡단보도 영역이 지정되었습니다.")
                : (false, "○ 준비 필요: 왼쪽 화면에서 횡단보도 영역을 드래그해 지정하세요."),
            MajorViolationPreset.CargoDropOff => _primaryRoi.HasValue
                ? (true, "● 분석 준비 완료 — 화물차 후방 감시 영역이 지정되었습니다.")
                : (false, "○ 준비 필요: 화물차 후방·하부 영역을 드래그해 지정하세요."),
            MajorViolationPreset.WeavingBehavior => _primaryRoi.HasValue
                ? (true, "● 분석 준비 완료 — 추적 대상 차량 영역이 지정되었습니다.")
                : (false, "○ 준비 필요: 추적할 차량 영역을 드래그해 지정하세요."),
            _ => _primaryRoi.HasValue
                ? (true, "● 분석 준비 완료 — 아래 3단계 실행 버튼을 누르세요.")
                : (false, "○ 준비 필요: 왼쪽 화면에서 차량 램프 영역을 드래그해 지정하세요.")
        };

        ViolReadinessText.Text = message;
        if (ready)
        {
            ViolReadinessBorder.Background = TryFindResource("KrdsSuccessSubtleBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xEC, 0xFD, 0xF3));
            ViolReadinessBorder.BorderBrush = TryFindResource("KrdsSuccessBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0x22, 0x87, 0x38));
            ViolReadinessText.Foreground = TryFindResource("KrdsSuccessBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0x22, 0x87, 0x38));
        }
        else
        {
            ViolReadinessBorder.Background = TryFindResource("PoliceSurfaceBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xF4, 0xF5, 0xF6));
            ViolReadinessBorder.BorderBrush = TryFindResource("PoliceBorderBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xCD, 0xD1, 0xD5));
            ViolReadinessText.Foreground = TryFindResource("KrdsWarningTextBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0x9E, 0x6A, 0x00));
        }
    }

    private void SetStatusBadge(Border badge, TextBlock textBlock, string label, bool isAlert)
    {
        textBlock.Text = label;
        if (isAlert)
        {
            badge.Background = TryFindResource("KrdsDangerSubtleBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xFE, 0xF2, 0xF2));
            textBlock.Foreground = TryFindResource("KrdsDangerBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xDE, 0x34, 0x12));
        }
        else
        {
            badge.Background = TryFindResource("KrdsSuccessSubtleBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xEC, 0xFD, 0xF3));
            textBlock.Foreground = TryFindResource("KrdsSuccessBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0x22, 0x87, 0x38));
        }
        badge.Visibility = Visibility.Visible;
    }

    private void MajorPresetCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        MajorViolationPreset preset = GetSelectedMajorPreset();
        _violPick = ViolPickState.None;
        _nextDragIsDoor = false;

        bool lineMode = IsLinePreset(preset);
        bool signalMode = preset == MajorViolationPreset.TrafficLightRedSync;
        bool primaryMode = !lineMode && !signalMode;

        PrimaryRoiPanel.Visibility = primaryMode ? Visibility.Visible : Visibility.Collapsed;
        LineControlsPanel.Visibility = lineMode ? Visibility.Visible : Visibility.Collapsed;
        SignalControlsPanel.Visibility = signalMode ? Visibility.Visible : Visibility.Collapsed;
        SecondaryDoorPanel.Visibility = preset == MajorViolationPreset.OpenDoorDeparture ? Visibility.Visible : Visibility.Collapsed;

        PrimaryRoiGuideText.Text = preset switch
        {
            MajorViolationPreset.CrosswalkPedestrian => "2단계 · 왼쪽 화면에서 횡단보도 영역을 드래그해 지정하세요. (오프라인 YOLOX AI가 보행자·차량을 자동 감지)",
            MajorViolationPreset.SchoolZonePedestrian => "2단계 · 스쿨존 횡단보도 영역을 드래그해 지정하세요. (보행자·무정지 통과 동시 점검)",
            MajorViolationPreset.OpenDoorDeparture => "2단계 · 먼저 차량 전체 영역을 드래그한 뒤 [도어 영역 지정 전환]으로 문 위치를 지정하세요.",
            MajorViolationPreset.CargoDropOff => "2단계 · 화물차 적재함 후방·하부 감시 영역을 드래그해 지정하세요.",
            MajorViolationPreset.WeavingBehavior => "2단계 · 추적할 대상 차량 영역을 드래그해 지정하세요. (간접 참고용)",
            _ => "2단계 · 왼쪽 화면에서 차량 램프 영역을 드래그해 지정하세요."
        };

        LineGuideText.Text = preset switch
        {
            MajorViolationPreset.SidewalkIntrusion => "2단계 · [2점 직접 긋기]로 보도 경계석(연석) 선을 긋고 차량 영역을 드래그하세요.",
            MajorViolationPreset.RailroadOrFullStop => "2단계 · [2점 직접 긋기]로 건널목/정지선을 긋고 차량 영역을 드래그하세요.",
            MajorViolationPreset.OverTakingSolidLine => "2단계 · [2점 직접 긋기]로 실선(진로변경 금지선)을 긋고 차량 영역을 드래그하세요.",
            _ => "2단계 · 기준선(황색선 자동 또는 화면 2점)과 차량 영역을 지정하세요."
        };

        DrawViolOverlay();
        HighlightActiveQuickChip(preset);
        UpdateViolationReadinessUi();
    }

    private void SelectPreset(MajorViolationPreset preset)
    {
        foreach (object item in MajorPresetCombo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag as string, preset.ToString(), StringComparison.Ordinal))
            {
                MajorPresetCombo.SelectedItem = cbi;
                return;
            }
        }
    }

    /// <summary>Pre-fills the violation tab from a timeline AI review point so only [분석 실행] is left.</summary>
    private void ApplyAutoViolationFocus(AutoViolationEvent ev, string? autoSpeedEvidence)
    {
        if (ev.Kind is AutoViolationKind.Speeding or AutoViolationKind.SchoolZoneSpeeding)
        {
            SpeedReviewText.Text = $"{ev.Title}\n{autoSpeedEvidence ?? "구간 내 확인 가능한 속도값 없음"}\n{ev.Detail}";
            SpeedReviewText.Visibility = Visibility.Visible;
            MainTabs.SelectedIndex = 1;
            return;
        }
        if (ev.Kind == AutoViolationKind.ImpactSuspected)
        {
            AudioSummaryText.Text = $"{ev.Title}\n{ev.Detail}";
            MainTabs.SelectedIndex = 2;
            return;
        }
        int fw = _initialFrame.PixelWidth, fh = _initialFrame.PixelHeight;
        string filled;
        switch (ev.Kind)
        {
            case AutoViolationKind.SignalViolation:
                SelectPreset(MajorViolationPreset.TrafficLightRedSync);
                if (ev.SignalBox is not { } sb)
                {
                    filled = string.Empty;
                    break;
                }
                Int32Rect sr = Inflate(sb.ToPixels(fw, fh), 0.25, fw, fh);
                _signalRoi = sr;
                SignalRoiStatusText.Text = $"신호등 영역 (AI 자동): ({sr.X},{sr.Y}) {sr.Width}×{sr.Height}px";
                // The scan's last sighting of the light ≈ the moment the car passed under it.
                StopLineTimeTextBox.Text = (Math.Max(_startMs, ev.EndMs + (_redactionSource?.OffsetMs ?? 0) - 1500) / 1000.0).ToString("0.00", CultureInfo.InvariantCulture);
                filled = "신호등 영역·통과 시각";
                break;
            case AutoViolationKind.CenterLineCrossing:
                SelectPreset(MajorViolationPreset.CenterLineCrossing);
                if (ev.LineNormalized is { } ln)
                {
                    _crossingLine = (new Point(ln.Start.X * fw, ln.Start.Y * fh), new Point(ln.End.X * fw, ln.End.Y * fh));
                    LineGeometryStatusText.Text = "기준선: AI 자동 (황색 중앙선)";
                }
                if (ev.VehicleBox is { } vb)
                {
                    Int32Rect vr = vb.ToPixels(fw, fh);
                    _vehicleRoi = vr;
                    VehicleRoiStatusText.Text = $"차량 영역 (AI 자동): ({vr.X},{vr.Y}) {vr.Width}×{vr.Height}px";
                }
                filled = ev.VehicleBox is null ? "기준선 (촬영 차량 기준 의심이라 대상 차량 영역은 비어 있음)" : "기준선·차량 영역";
                break;
            case AutoViolationKind.CrosswalkPedestrian:
                SelectPreset(MajorViolationPreset.CrosswalkPedestrian);
                if (ev.CrosswalkBox is not { } cb)
                {
                    filled = string.Empty;
                    break;
                }
                Int32Rect cr = Inflate(cb.ToPixels(fw, fh), 0.1, fw, fh);
                _primaryRoi = cr;
                PrimaryRoiStatusText.Text = $"횡단보도 영역 (AI 자동): ({cr.X},{cr.Y}) {cr.Width}×{cr.Height}px";
                filled = "횡단보도 영역";
                break;
            default:
                filled = string.Empty;
                break;
        }

        DrawViolOverlay();
        UpdateViolationReadinessUi();
        ViolResultSummaryText.Text = $"[AI 자동 표시] {ev.Title} · 신뢰도 {ev.Confidence * 100:0}%\n{ev.Detail}" +
            (filled.Length > 0 ? $"\nAI가 지정한 {filled}을 확인한 뒤 분석을 실행하세요." : "\n필요한 영역과 기준을 지정한 뒤 분석을 실행하세요.");
    }

    private static Int32Rect Inflate(Int32Rect r, double ratio, int fw, int fh)
    {
        int dx = (int)Math.Round(r.Width * ratio), dy = (int)Math.Round(r.Height * ratio);
        int x = Math.Max(0, r.X - dx), y = Math.Max(0, r.Y - dy);
        return new Int32Rect(x, y, Math.Min(fw - x, r.Width + dx * 2), Math.Min(fh - y, r.Height + dy * 2));
    }

    private void PickDoorRoi_Click(object sender, RoutedEventArgs e)
    {
        _nextDragIsDoor = true;
        DoorRoiStatusText.Text = "도어 영역: 지금 왼쪽 화면에서 문 영역을 드래그하세요";
    }

    private void AutoYellowLine_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var found = ViolationAssistService.DetectYellowLaneLines(_initialFrame);
            if (found is null)
            {
                ToastService.Instance.Show("화면에서 명확한 황색 실선 후보를 찾지 못했습니다. [2점 직접 긋기]를 사용해 주세요.", ToastKind.Warning);
                return;
            }
            _crossingLine = found;
            LineGeometryStatusText.Text = $"기준선: 자동검출 ({found.Value.Start.X:0},{found.Value.Start.Y:0})→({found.Value.End.X:0},{found.Value.End.Y:0})";
            DrawViolOverlay();
            UpdateViolationReadinessUi();
        }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
    }

    private async void SuggestAiCandidates_Click(object sender, RoutedEventArgs e)
    {
        SuggestAiCandidatesButton.IsEnabled = false;
        try
        {
            CancellationToken ct = ResetWorkToken();
            _aiCandidateBoxes = await FreedomToVideo.AI.RoadObjectDetectorService.Instance
                .DetectTrafficObjectsAsync(_initialFrame, 0.29f, ct).ConfigureAwait(true);
            List<string> assigned = AutoAssignFromCandidates();
            DrawViolOverlay();
            UpdateViolationReadinessUi();
            ToastService.Instance.Show(
                assigned.Count > 0
                    ? $"AI가 {string.Join(", ", assigned)}을(를) 자동 지정했습니다. 다르면 점선 상자를 클릭하거나 직접 드래그해 바꾸세요."
                    : _aiCandidateBoxes.Count > 0
                        ? $"AI 후보 {_aiCandidateBoxes.Count}개를 점선으로 표시했습니다. 점선 상자를 클릭하면 바로 선택됩니다."
                        : "자동으로 찾지 못했습니다. 왼쪽 화면에서 직접 드래그해 주세요.",
                assigned.Count > 0 || _aiCandidateBoxes.Count > 0 ? ToastKind.Success : ToastKind.Info);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
        finally
        {
            SuggestAiCandidatesButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// One-click setup: fills whatever the selected preset still needs from the AI candidates
    /// (largest vehicle, largest traffic light, yellow centre line). Existing user choices are kept.
    /// </summary>
    private List<string> AutoAssignFromCandidates()
    {
        var assigned = new List<string>();
        MajorViolationPreset preset = GetSelectedMajorPreset();
        FreedomToVideo.AI.RoadObjectDetection? Largest(Func<FreedomToVideo.AI.RoadObjectDetection, bool> pick) => _aiCandidateBoxes
            .Where(pick).OrderByDescending(c => c.PixelBox.Width * (long)c.PixelBox.Height).FirstOrDefault();

        if (IsLinePreset(preset))
        {
            if (_crossingLine is null && preset == MajorViolationPreset.CenterLineCrossing &&
                ViolationAssistService.DetectYellowLaneLines(_initialFrame) is { } line)
            {
                _crossingLine = line;
                LineGeometryStatusText.Text = "기준선: AI 자동 (황색선)";
                assigned.Add("기준선");
            }
            if (_vehicleRoi is null && Largest(c => c.IsVehicle) is { } v)
            {
                _vehicleRoi = v.PixelBox;
                VehicleRoiStatusText.Text = $"차량 영역 (AI 자동): ({v.PixelBox.X},{v.PixelBox.Y}) {v.PixelBox.Width}×{v.PixelBox.Height}px";
                assigned.Add("차량 영역");
            }
        }
        else if (preset == MajorViolationPreset.TrafficLightRedSync)
        {
            if (_signalRoi is null && Largest(c => c.ClassId == 9) is { } t)
            {
                _signalRoi = t.PixelBox;
                SignalRoiStatusText.Text = $"신호등 영역 (AI 자동): ({t.PixelBox.X},{t.PixelBox.Y}) {t.PixelBox.Width}×{t.PixelBox.Height}px";
                assigned.Add("신호등 영역");
            }
        }
        else if (preset is MajorViolationPreset.TurnSignalAndBrake or MajorViolationPreset.WeavingBehavior or MajorViolationPreset.OpenDoorDeparture)
        {
            if (_primaryRoi is null && Largest(c => c.IsVehicle) is { } v)
            {
                _primaryRoi = v.PixelBox;
                PrimaryRoiStatusText.Text = $"지정 영역 (AI 자동 · {v.Label}): ({v.PixelBox.X},{v.PixelBox.Y}) {v.PixelBox.Width}×{v.PixelBox.Height}px";
                assigned.Add("차량 영역");
            }
        }
        return assigned;
    }

    private void StartPickLine_Click(object sender, RoutedEventArgs e)
    {
        _pendingLineStart = null;
        _violPick = ViolPickState.PickLinePoint1;
        LineGeometryStatusText.Text = "기준선: 왼쪽 화면에서 시작점과 끝점을 차례로 클릭하세요 (1/2)";
    }

    private void ViolStage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Point pos = e.GetPosition(ViolStage);
        MajorViolationPreset preset = GetSelectedMajorPreset();

        if (IsLinePreset(preset) && (_violPick == ViolPickState.PickLinePoint1 || _violPick == ViolPickState.PickLinePoint2))
        {
            if (_violPick == ViolPickState.PickLinePoint1)
            {
                _pendingLineStart = pos;
                _violPick = ViolPickState.PickLinePoint2;
                LineGeometryStatusText.Text = $"기준선: 시작점({pos.X:0},{pos.Y:0}) 완료 → 끝점 클릭 (2/2)";
            }
            else if (_pendingLineStart is Point p1)
            {
                _crossingLine = (p1, pos);
                _pendingLineStart = null;
                _violPick = ViolPickState.None;
                LineGeometryStatusText.Text = $"기준선: ({p1.X:0},{p1.Y:0})→({pos.X:0},{pos.Y:0})";
                UpdateViolationReadinessUi();
            }
            DrawViolOverlay();
            return;
        }

        _violPick = IsLinePreset(preset)
            ? ViolPickState.DragVehicle
            : (preset == MajorViolationPreset.TrafficLightRedSync
                ? ViolPickState.DragSignal
                : (_nextDragIsDoor ? ViolPickState.DragDoorRoi : ViolPickState.DragPrimaryRoi));

        _violDragStart = pos;
        _violDragging = true;
        ViolStage.CaptureMouse();

        _violPreviewRect = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
            StrokeThickness = Math.Clamp(_initialFrame.PixelWidth / 400.0, 2, 5),
            StrokeDashArray = new DoubleCollection { 4, 2 },
            Fill = new SolidColorBrush(Color.FromArgb(30, 0xF5, 0x9E, 0x0B))
        };
        Canvas.SetLeft(_violPreviewRect, pos.X);
        Canvas.SetTop(_violPreviewRect, pos.Y);
        ViolOverlayCanvas.Children.Add(_violPreviewRect);
    }

    private void ViolStage_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_violDragging || _violPreviewRect is null) return;
        Point cur = e.GetPosition(ViolStage);
        double x = Math.Clamp(Math.Min(_violDragStart.X, cur.X), 0, _initialFrame.PixelWidth);
        double y = Math.Clamp(Math.Min(_violDragStart.Y, cur.Y), 0, _initialFrame.PixelHeight);
        double w = Math.Clamp(Math.Abs(cur.X - _violDragStart.X), 1, _initialFrame.PixelWidth - x);
        double h = Math.Clamp(Math.Abs(cur.Y - _violDragStart.Y), 1, _initialFrame.PixelHeight - y);
        Canvas.SetLeft(_violPreviewRect, x);
        Canvas.SetTop(_violPreviewRect, y);
        _violPreviewRect.Width = w;
        _violPreviewRect.Height = h;
    }

    private void ViolStage_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_violDragging) return;
        _violDragging = false;
        if (ViolStage.IsMouseCaptured) ViolStage.ReleaseMouseCapture();
        Point end = e.GetPosition(ViolStage);
        _violPreviewRect = null;

        if ((end - _violDragStart).Length < 8 && _aiCandidateBoxes.Count > 0)
        {
            FreedomToVideo.AI.RoadObjectDetection? hit = _aiCandidateBoxes
                .Where(c => end.X >= c.PixelBox.X && end.X <= c.PixelBox.X + c.PixelBox.Width &&
                            end.Y >= c.PixelBox.Y && end.Y <= c.PixelBox.Y + c.PixelBox.Height)
                .OrderByDescending(c => c.IsVehicle)
                .ThenBy(c => c.PixelBox.Width * (long)c.PixelBox.Height)
                .FirstOrDefault();
            if (hit is not null)
            {
                if (_violPick == ViolPickState.DragVehicle)
                {
                    _vehicleRoi = hit.PixelBox;
                    VehicleRoiStatusText.Text = $"차량 영역 (AI 선택): ({hit.PixelBox.X},{hit.PixelBox.Y}) {hit.PixelBox.Width}×{hit.PixelBox.Height}px";
                }
                else if (_violPick == ViolPickState.DragSignal)
                {
                    _signalRoi = hit.PixelBox;
                    SignalRoiStatusText.Text = $"신호등 영역 (AI 선택): ({hit.PixelBox.X},{hit.PixelBox.Y}) {hit.PixelBox.Width}×{hit.PixelBox.Height}px";
                }
                else
                {
                    _primaryRoi = hit.PixelBox;
                    PrimaryRoiStatusText.Text = $"지정 영역 ({hit.Label} AI): ({hit.PixelBox.X},{hit.PixelBox.Y}) {hit.PixelBox.Width}×{hit.PixelBox.Height}px";
                }
                _violPick = ViolPickState.None;
                DrawViolOverlay();
                UpdateViolationReadinessUi();
                return;
            }
        }

        int x = Math.Clamp((int)Math.Floor(Math.Min(_violDragStart.X, end.X)), 0, _initialFrame.PixelWidth - 4);
        int y = Math.Clamp((int)Math.Floor(Math.Min(_violDragStart.Y, end.Y)), 0, _initialFrame.PixelHeight - 4);
        int w = Math.Clamp((int)Math.Ceiling(Math.Abs(end.X - _violDragStart.X)), 10, _initialFrame.PixelWidth - x);
        int h = Math.Clamp((int)Math.Ceiling(Math.Abs(end.Y - _violDragStart.Y)), 8, _initialFrame.PixelHeight - y);
        var box = new Int32Rect(x, y, w, h);

        if (_violPick == ViolPickState.DragPrimaryRoi)
        {
            _primaryRoi = box;
            PrimaryRoiStatusText.Text = $"지정 영역: ({x},{y}) {w}×{h}px";
        }
        else if (_violPick == ViolPickState.DragDoorRoi)
        {
            _doorRoi = box;
            _nextDragIsDoor = false;
            DoorRoiStatusText.Text = $"도어 영역: ({x},{y}) {w}×{h}px";
        }
        else if (_violPick == ViolPickState.DragVehicle)
        {
            _vehicleRoi = box;
            VehicleRoiStatusText.Text = $"차량 영역: ({x},{y}) {w}×{h}px";
        }
        else if (_violPick == ViolPickState.DragSignal)
        {
            _signalRoi = box;
            SignalRoiStatusText.Text = $"신호등 영역: ({x},{y}) {w}×{h}px";
        }
        _violPick = ViolPickState.None;
        DrawViolOverlay();
        UpdateViolationReadinessUi();
    }

    private void DrawViolOverlay()
    {
        ViolOverlayCanvas.Children.Clear();
        double stroke = Math.Clamp(_initialFrame.PixelWidth / 400.0, 2, 5);
        MajorViolationPreset preset = GetSelectedMajorPreset();

        if (!IsLinePreset(preset) && preset != MajorViolationPreset.TrafficLightRedSync)
        {
            if (_primaryRoi is Int32Rect pr)
                AddOverlayRect(ViolOverlayCanvas, pr, Color.FromRgb(0xF5, 0x9E, 0x0B), stroke);
            if (preset == MajorViolationPreset.OpenDoorDeparture && _doorRoi is Int32Rect dr)
                AddOverlayRect(ViolOverlayCanvas, dr, Color.FromRgb(0xEF, 0x44, 0x44), stroke);

            if (preset is MajorViolationPreset.CrosswalkPedestrian or MajorViolationPreset.SchoolZonePedestrian)
            {
                foreach (FreedomToVideo.AI.RoadObjectDetection obj in _roadDetections)
                {
                    Color c = obj.IsPedestrian ? Color.FromRgb(0x10, 0xB9, 0x81) : Color.FromRgb(0x25, 0x6E, 0xF4);
                    AddOverlayRect(ViolOverlayCanvas, obj.PixelBox, c, stroke * 0.8);
                }
            }
        }

        if (IsLinePreset(preset))
        {
            if (_crossingLine is { } line)
            {
                ViolOverlayCanvas.Children.Add(new Line
                {
                    X1 = line.Start.X,
                    Y1 = line.Start.Y,
                    X2 = line.End.X,
                    Y2 = line.End.Y,
                    Stroke = new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x0A)),
                    StrokeThickness = stroke * 1.4
                });
            }
            if (_pendingLineStart is Point p1)
                AddOverlayDot(ViolOverlayCanvas, p1, Color.FromRgb(0xFF, 0xD6, 0x0A), stroke * 2);
            if (_vehicleRoi is Int32Rect vr)
                AddOverlayRect(ViolOverlayCanvas, vr, Color.FromRgb(0x25, 0x6E, 0xF4), stroke);

            if (_session.LineCrossing is { Trajectory.Count: >= 2 } cross)
            {
                var poly = new Polyline
                {
                    Stroke = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81)),
                    StrokeThickness = stroke
                };
                foreach (LineCrossingSample pt in cross.Trajectory) poly.Points.Add(pt.ContactPoint);
                ViolOverlayCanvas.Children.Add(poly);
            }
        }

        if (preset == MajorViolationPreset.TrafficLightRedSync && _signalRoi is Int32Rect sr)
            AddOverlayRect(ViolOverlayCanvas, sr, Color.FromRgb(0xEF, 0x44, 0x44), stroke);

        foreach (FreedomToVideo.AI.RoadObjectDetection cand in _aiCandidateBoxes)
        {
            var dashRect = new Rectangle
            {
                Width = cand.PixelBox.Width,
                Height = cand.PixelBox.Height,
                Stroke = new SolidColorBrush(Color.FromRgb(0x8B, 0x5C, 0xF6)),
                StrokeThickness = Math.Max(1.5, stroke * 0.75),
                StrokeDashArray = new DoubleCollection { 5, 3 },
                Fill = new SolidColorBrush(Color.FromArgb(14, 0x8B, 0x5C, 0xF6))
            };
            Canvas.SetLeft(dashRect, cand.PixelBox.X);
            Canvas.SetTop(dashRect, cand.PixelBox.Y);
            ViolOverlayCanvas.Children.Add(dashRect);
        }
    }

    private (double Sx, double Sy) GetRangeScaleFactors()
    {
        if (_rangeFrames.Count == 0) return (1.0, 1.0);
        BitmapSource rf = _rangeFrames[0].Bitmap;
        double sx = rf.PixelWidth / (double)Math.Max(1, _initialFrame.PixelWidth);
        double sy = rf.PixelHeight / (double)Math.Max(1, _initialFrame.PixelHeight);
        return (sx, sy);
    }

    private Int32Rect ScaleRectToRange(Int32Rect r)
    {
        var (sx, sy) = GetRangeScaleFactors();
        if (Math.Abs(sx - 1.0) < 1e-4 && Math.Abs(sy - 1.0) < 1e-4) return r;
        int rw = _rangeFrames[0].Bitmap.PixelWidth;
        int rh = _rangeFrames[0].Bitmap.PixelHeight;
        int x = Math.Clamp((int)Math.Round(r.X * sx), 0, Math.Max(0, rw - 4));
        int y = Math.Clamp((int)Math.Round(r.Y * sy), 0, Math.Max(0, rh - 4));
        int w = Math.Clamp((int)Math.Round(r.Width * sx), 4, Math.Max(4, rw - x));
        int h = Math.Clamp((int)Math.Round(r.Height * sy), 4, Math.Max(4, rh - y));
        return new Int32Rect(x, y, w, h);
    }

    private Point ScalePointToRange(Point p)
    {
        var (sx, sy) = GetRangeScaleFactors();
        return new Point(p.X * sx, p.Y * sy);
    }

    private Point ScalePointFromRange(Point p)
    {
        var (sx, sy) = GetRangeScaleFactors();
        return new Point(sx > 1e-6 ? p.X / sx : p.X, sy > 1e-6 ? p.Y / sy : p.Y);
    }

    private async void RunViolation_Click(object sender, RoutedEventArgs e)
    {
        MajorViolationPreset preset = GetSelectedMajorPreset();
        RunViolationButton.IsEnabled = false;
        ViolProgressPanel.Visibility = Visibility.Visible;
        ViolResultBadge.Visibility = Visibility.Collapsed;
        try
        {
            CancellationToken ct = ResetWorkToken();

            switch (preset)
            {
                case MajorViolationPreset.TurnSignalAndBrake:
                {
                    if (_primaryRoi is not Int32Rect roi)
                    {
                        ToastService.Instance.Show("왼쪽 화면을 드래그해 램프 영역을 지정하세요.", ToastKind.Warning);
                        return;
                    }
                    if (!await EnsureRangeFramesLoadedAsync(ct).ConfigureAwait(true)) return;
                    SignalLampAnalysisResult res = await ViolationAssistService.AnalyzeLampSignalsAsync(_rangeFrames, ScaleRectToRange(roi), ct).ConfigureAwait(true);
                    _session.LampAnalysis = res;
                    ViolResultSummaryText.Text = res.Summary;
                    SetStatusBadge(ViolResultBadge, ViolResultBadgeText, res.BlinkDetected || res.BrakeOnsetSec.HasValue ? "점등 신호 포착" : "점등 미감지", false);
                    ViolChartTitleText.Text = "호박색(깜빡이) / 적색(제동등) 휘도 시계열";
                    DrawLampChart();
                    break;
                }

                case MajorViolationPreset.CenterLineCrossing:
                case MajorViolationPreset.SidewalkIntrusion:
                case MajorViolationPreset.OverTakingSolidLine:
                {
                    if (_crossingLine is not { } line || _vehicleRoi is not Int32Rect vBox)
                    {
                        ToastService.Instance.Show("기준선과 차량 영역을 모두 지정해 주세요.", ToastKind.Warning);
                        return;
                    }
                    if (!await EnsureRangeFramesLoadedAsync(ct).ConfigureAwait(true)) return;
                    LineCrossingResult rawRes = await ViolationAssistService.AnalyzeLineCrossingAsync(
                        _rangeFrames, ScalePointToRange(line.Start), ScalePointToRange(line.End), ScaleRectToRange(vBox), ct).ConfigureAwait(true);
                    var res = new LineCrossingResult
                    {
                        LineStart = line.Start,
                        LineEnd = line.End,
                        Crossed = rawRes.Crossed,
                        FirstCrossingSec = rawRes.FirstCrossingSec,
                        DwellDurationSec = rawRes.DwellDurationSec,
                        MaxPenetrationPx = rawRes.MaxPenetrationPx,
                        Trajectory = rawRes.Trajectory.Select(t => new LineCrossingSample(t.TimestampSec, ScalePointFromRange(t.ContactPoint), t.SignedDistancePx)).ToList(),
                        ProcessingMs = rawRes.ProcessingMs,
                        Summary = rawRes.Summary
                    };
                    _session.LineCrossing = res;
                    ViolResultSummaryText.Text = res.Summary;
                    SetStatusBadge(ViolResultBadge, ViolResultBadgeText, res.Crossed ? "침범/통과 징후" : "특이 징후 미검출", res.Crossed);
                    ViolChartTitleText.Text = "기준선 대비 차량 접지점 부호 거리 (0선 교차 시 통과)";
                    DrawViolOverlay();
                    DrawLineCrossingChart();
                    break;
                }

                case MajorViolationPreset.TrafficLightRedSync:
                {
                    if (_signalRoi is not Int32Rect roi)
                    {
                        ToastService.Instance.Show("왼쪽 화면에서 신호등 영역을 드래그해 지정하세요.", ToastKind.Warning);
                        return;
                    }
                    if (!await EnsureRangeFramesLoadedAsync(ct).ConfigureAwait(true)) return;
                    double? passSec = double.TryParse(StopLineTimeTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double p) ? p : null;
                    TrafficLightSyncResult res = await ViolationAssistService.AnalyzeTrafficLightSyncAsync(_rangeFrames, ScaleRectToRange(roi), passSec, ct).ConfigureAwait(true);
                    _session.TrafficLightSync = res;
                    ViolResultSummaryText.Text = res.Summary;
                    bool redSuspected = res.DeltaAfterRedSec >= 0;
                    SetStatusBadge(ViolResultBadge, ViolResultBadgeText, redSuspected ? "적색 통과 징후" : "분석 완료", redSuspected);
                    ViolChartTitleText.Text = "신호등 색상 강도 (적·황·녹) 시계열";
                    DrawTrafficLightChart();
                    break;
                }

                case MajorViolationPreset.RailroadOrFullStop:
                {
                    if (_crossingLine is not { } line || _vehicleRoi is not Int32Rect vBox)
                    {
                        ToastService.Instance.Show("정지선과 차량 영역을 모두 지정해 주세요.", ToastKind.Warning);
                        return;
                    }
                    if (!await EnsureRangeFramesLoadedAsync(ct).ConfigureAwait(true)) return;
                    FullStopCheckResult res = await MajorViolationAssistService.AnalyzeFullStopBeforeLineAsync(
                        _rangeFrames, ScalePointToRange(line.Start), ScalePointToRange(line.End), ScaleRectToRange(vBox), ct).ConfigureAwait(true);
                    _session.FullStopCheck = res;
                    ViolResultSummaryText.Text = res.Summary;
                    SetStatusBadge(ViolResultBadge, ViolResultBadgeText, res.StoppedBeforeLine ? "일시정지 확인" : "무정차 통과 징후", !res.StoppedBeforeLine);
                    ViolChartTitleText.Text = "차량 이동 속도 (px/s · 일시정지 12 px/s 미만 기준)";
                    SetSingleSeriesChart(res.SpeedPxPerSecSeries, Color.FromRgb(0x25, 0x6E, 0xF4));
                    break;
                }

                case MajorViolationPreset.CrosswalkPedestrian:
                case MajorViolationPreset.SchoolZonePedestrian:
                {
                    if (_primaryRoi is not Int32Rect cwRoi)
                    {
                        ToastService.Instance.Show("왼쪽 화면에서 횡단보도 영역을 드래그해 지정하세요.", ToastKind.Warning);
                        return;
                    }
                    if (!await EnsureRangeFramesLoadedAsync(ct).ConfigureAwait(true)) return;
                    _roadDetections = await FreedomToVideo.AI.RoadObjectDetectorService.Instance
                        .DetectTrafficObjectsAsync(_initialFrame, 0.32f, ct).ConfigureAwait(true);
                    CrosswalkPedestrianResult res = await MajorViolationAssistService.AnalyzeCrosswalkPedestrianAsync(
                        _rangeFrames, ScaleRectToRange(cwRoi), preset == MajorViolationPreset.SchoolZonePedestrian, ct).ConfigureAwait(true);
                    _session.CrosswalkPedestrian = res;
                    ViolResultSummaryText.Text = res.Summary;
                    bool risk = res.OverlapRiskFrames > 0;
                    SetStatusBadge(ViolResultBadge, ViolResultBadgeText, risk ? "보행자 근접 주의" : "특이 징후 미검출", risk);
                    ViolChartTitleText.Text = "횡단보도 보행자-차량 근접 거리 (px)";
                    DrawViolOverlay();
                    SetSingleSeriesChart(res.DistanceSeries, Color.FromRgb(0x10, 0xB9, 0x81));
                    break;
                }

                case MajorViolationPreset.OpenDoorDeparture:
                {
                    if (_primaryRoi is not Int32Rect vBox || _doorRoi is not Int32Rect dRoi)
                    {
                        ToastService.Instance.Show("차량 영역과 도어 영역을 모두 지정해 주세요.", ToastKind.Warning);
                        return;
                    }
                    if (!await EnsureRangeFramesLoadedAsync(ct).ConfigureAwait(true)) return;
                    OpenDoorDepartureResult res = await MajorViolationAssistService.AnalyzeOpenDoorDepartureAsync(
                        _rangeFrames, ScaleRectToRange(dRoi), ScaleRectToRange(vBox), ct).ConfigureAwait(true);
                    _session.OpenDoorDeparture = res;
                    ViolResultSummaryText.Text = res.Summary;
                    SetStatusBadge(ViolResultBadge, ViolResultBadgeText, res.RiskDetected ? "개문 출발 징후" : "특이 징후 미검출", res.RiskDetected);
                    ViolChartTitleText.Text = "도어 영역 시각 변화율 시계열";
                    SetSingleSeriesChart(res.DoorDeltaSeries, Color.FromRgb(0xEF, 0x44, 0x44));
                    break;
                }

                case MajorViolationPreset.CargoDropOff:
                {
                    if (_primaryRoi is not Int32Rect cRoi)
                    {
                        ToastService.Instance.Show("화물차 후방·하부 감시 영역을 드래그해 지정하세요.", ToastKind.Warning);
                        return;
                    }
                    if (!await EnsureRangeFramesLoadedAsync(ct).ConfigureAwait(true)) return;
                    CargoDropResult res = await MajorViolationAssistService.AnalyzeCargoDropAsync(_rangeFrames, ScaleRectToRange(cRoi), ct).ConfigureAwait(true);
                    _session.CargoDrop = res;
                    ViolResultSummaryText.Text = res.Summary;
                    SetStatusBadge(ViolResultBadge, ViolResultBadgeText, res.DropDetected ? "낙하물 이탈 징후" : "특이 징후 미검출", res.DropDetected);
                    ViolChartTitleText.Text = "후방 감시 영역 이탈 동체 에너지 시계열";
                    SetSingleSeriesChart(res.MotionEnergySeries, Color.FromRgb(0xF5, 0x9E, 0x0B));
                    break;
                }

                case MajorViolationPreset.WeavingBehavior:
                {
                    if (_primaryRoi is not Int32Rect vBox)
                    {
                        ToastService.Instance.Show("추적할 차량 영역을 드래그해 지정하세요.", ToastKind.Warning);
                        return;
                    }
                    if (!await EnsureRangeFramesLoadedAsync(ct).ConfigureAwait(true)) return;
                    WeavingBehaviorResult res = await MajorViolationAssistService.AnalyzeWeavingAsync(_rangeFrames, ScaleRectToRange(vBox), ct).ConfigureAwait(true);
                    _session.WeavingBehavior = res;
                    ViolResultSummaryText.Text = res.Summary;
                    SetStatusBadge(ViolResultBadge, ViolResultBadgeText, res.IrregularWeavingSuspected ? "반복 사행 징후" : "특이 징후 미검출", res.IrregularWeavingSuspected);
                    ViolChartTitleText.Text = "차량 횡방향 진동 편차 (중심선 기준 ±px)";
                    DrawMultiLinePlot(ViolChartCanvas, new[] { (res.LateralSeries, Color.FromRgb(0x8B, 0x5C, 0xF6)) }, drawZeroAxis: true);
                    _activeChartValues = res.LateralSeries;
                    _activeChartColor = Color.FromRgb(0x8B, 0x5C, 0xF6);
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
        finally
        {
            ViolProgressPanel.Visibility = Visibility.Collapsed;
            RunViolationButton.IsEnabled = true;
        }
    }

    private void SetSingleSeriesChart(IReadOnlyList<double> values, Color color)
    {
        _activeChartValues = values;
        _activeChartColor = color;
        DrawMultiLinePlot(ViolChartCanvas, new[] { (values, color) });
    }

    private void ViolChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        MajorViolationPreset preset = GetSelectedMajorPreset();
        if (preset == MajorViolationPreset.TurnSignalAndBrake && _session.LampAnalysis is not null) DrawLampChart();
        else if (IsLinePreset(preset) && preset != MajorViolationPreset.RailroadOrFullStop && _session.LineCrossing is not null) DrawLineCrossingChart();
        else if (preset == MajorViolationPreset.TrafficLightRedSync && _session.TrafficLightSync is not null) DrawTrafficLightChart();
        else if (_activeChartValues.Count >= 2) DrawMultiLinePlot(ViolChartCanvas, new[] { (_activeChartValues, _activeChartColor) }, preset == MajorViolationPreset.WeavingBehavior);
    }

    private void DrawLampChart()
    {
        if (_session.LampAnalysis is not { AmberSeries.Count: >= 2 } res) return;
        DrawMultiLinePlot(ViolChartCanvas, new[]
        {
            (res.AmberSeries, Color.FromRgb(0xF5, 0x9E, 0x0B)),
            (res.RedSeries, Color.FromRgb(0xEF, 0x44, 0x44))
        });
    }

    private void DrawLineCrossingChart()
    {
        if (_session.LineCrossing is not { Trajectory.Count: >= 2 } res) return;
        List<double> vals = res.Trajectory.Select(t => t.SignedDistancePx).ToList();
        DrawMultiLinePlot(ViolChartCanvas, new[] { (vals as IReadOnlyList<double>, Color.FromRgb(0x10, 0xB9, 0x81)) }, drawZeroAxis: true);
    }

    private void DrawTrafficLightChart()
    {
        if (_session.TrafficLightSync is not { Timeline.Count: >= 2 } res) return;
        DrawMultiLinePlot(ViolChartCanvas, new[]
        {
            (res.Timeline.Select(t => t.RedScore).ToList() as IReadOnlyList<double>, Color.FromRgb(0xEF, 0x44, 0x44)),
            (res.Timeline.Select(t => t.YellowScore).ToList() as IReadOnlyList<double>, Color.FromRgb(0xF5, 0x9E, 0x0B)),
            (res.Timeline.Select(t => t.GreenScore).ToList() as IReadOnlyList<double>, Color.FromRgb(0x10, 0xB9, 0x81))
        });
    }

    // ==================== TAB 2: HOMOGRAPHY SPEED ====================
    private void RoadPreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (RoadPresetCombo.SelectedItem is ComboBoxItem { Tag: string tag })
        {
            string[] parts = tag.Split(',');
            if (parts.Length == 2)
            {
                WorldWidthBox.Text = parts[0];
                WorldLengthBox.Text = parts[1];
            }
        }
    }

    private void SpeedLimit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RecalculateHomographyMeasurement();
    }

    private double? GetSelectedSpeedLimit()
    {
        if (SpeedLimitCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) &&
            val > 0)
            return val;
        return null;
    }

    private void RecalculateHomographyMeasurement()
    {
        if (_calibration is null || _trajectoryPts.Count < 2) return;
        HomographyMeasurementResult res = HomographyMeasurementService.MeasureTrajectory(
            _calibration,
            _trajectoryPts,
            birdEyeBitmap: BirdEyeImage.Source as BitmapSource,
            speedLimitKmh: GetSelectedSpeedLimit());
        _session.SpeedMeasurement = res;
        HomogResultText.Text = res.Summary;
    }

    private async void Pick4Pts_Click(object sender, RoutedEventArgs e)
    {
        Pick4PtsButton.IsEnabled = false;
        try
        {
            if (!await EnsureRangeFramesLoadedAsync(ResetWorkToken()).ConfigureAwait(true)) return;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
            return;
        }
        finally
        {
            Pick4PtsButton.IsEnabled = true;
        }

        _homogCalibPts.Clear();
        _calibration = null;
        _homogPickMode = HomogPickMode.Calibrate4Points;
        HomogCalibStatusText.Text = "기준 4점: 도로 기준 영역의 네 모서리를 시계방향으로 클릭하세요 (0/4)";
        DrawHomogOverlay();
    }

    private void PickVehiclePt_Click(object sender, RoutedEventArgs e)
    {
        if (_calibration is null)
        {
            ToastService.Instance.Show("먼저 [도로 모서리 4점 찍기]로 기준 영역을 지정해 주세요.", ToastKind.Warning);
            return;
        }
        _homogPickMode = HomogPickMode.PickVehiclePoint;
        ToastService.Instance.Show("왼쪽 영상에서 차량 바퀴 바닥 위치를 클릭하세요.", ToastKind.Info);
    }

    private void ClearTrajectory_Click(object sender, RoutedEventArgs e)
    {
        _trajectoryPts.Clear();
        _session.SpeedMeasurement = null;
        TrajectoryCountText.Text = "기록된 위치: 0점 (최소 2점 필요)";
        HomogResultText.Text = "기록한 바퀴 위치를 초기화했습니다.";
        DrawHomogOverlay();
    }

    private void HomogStage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Point pos = e.GetPosition(HomogStage);
        if (_homogPickMode == HomogPickMode.Calibrate4Points)
        {
            _homogCalibPts.Add(pos);
            HomogCalibStatusText.Text = $"기준 4점: 모서리 {_homogCalibPts.Count}/4 클릭됨";
            if (_homogCalibPts.Count == 4)
            {
                try
                {
                    double wM = double.TryParse(WorldWidthBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double wv) ? wv : 3.25;
                    double lM = double.TryParse(WorldLengthBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double lv) ? lv : 8.0;
                    _calibration = HomographyMeasurementService.Calibrate(_homogCalibPts.ToArray(), wM, lM);
                    _homogPickMode = HomogPickMode.None;
                    HomogCalibStatusText.Text = $"기준 지정 완료 ({wM:0.##}m×{lM:0.##}m · 맞춤 오차 {_calibration.ReprojectionErrorPx:0.00}px)";
                    BirdEyeImage.Source = HomographyMeasurementService.RenderBirdEyeView(_initialFrame, _calibration);
                }
                catch (Exception ex)
                {
                    _homogCalibPts.Clear();
                    HomogCalibStatusText.Text = ex.Message;
                }
            }
            DrawHomogOverlay();
        }
        else if (_homogPickMode == HomogPickMode.PickVehiclePoint && _calibration is not null)
        {
            int idx = (int)Math.Round(HomogFrameSlider.Value);
            double ts = (_rangeFrames.Count > 0 && idx < _rangeFrames.Count)
                ? _rangeFrames[idx].TimestampSec
                : _startMs / 1000.0;
            _trajectoryPts.Add((ts, pos));
            _homogPickMode = HomogPickMode.None;
            TrajectoryCountText.Text = $"기록된 접지점: {_trajectoryPts.Count}점";

            if (_trajectoryPts.Count >= 2)
                RecalculateHomographyMeasurement();
            DrawHomogOverlay();
        }
    }

    private void HomogFrameSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        UpdateHomogFrameDisplay((int)Math.Round(e.NewValue));
    }

    private void UpdateHomogFrameDisplay(int index)
    {
        if (_rangeFrames.Count == 0 || index < 0 || index >= _rangeFrames.Count) return;
        SampledVideoFrame f = _rangeFrames[index];
        HomogFrameImage.Source = f.Bitmap;
        HomogFrameTimeText.Text = $"프레임 #{index + 1}/{_rangeFrames.Count} · 시각 {f.TimestampSec:0.00}초";
    }

    private void DrawHomogOverlay()
    {
        HomogOverlayCanvas.Children.Clear();
        double stroke = Math.Clamp(_initialFrame.PixelWidth / 400.0, 2, 5);
        foreach (Point p in _homogCalibPts)
            AddOverlayDot(HomogOverlayCanvas, p, Color.FromRgb(0xF5, 0x9E, 0x0B), stroke * 2.2);
        if (_homogCalibPts.Count == 4)
        {
            var poly = new Polygon
            {
                Stroke = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
                StrokeThickness = stroke,
                Fill = new SolidColorBrush(Color.FromArgb(24, 0xF5, 0x9E, 0x0B))
            };
            foreach (Point p in _homogCalibPts) poly.Points.Add(p);
            HomogOverlayCanvas.Children.Add(poly);
        }

        foreach (var (_, pt) in _trajectoryPts)
            AddOverlayDot(HomogOverlayCanvas, pt, Color.FromRgb(0x10, 0xB9, 0x81), stroke * 2.4);
    }

    // ==================== TAB 3: AUDIO FORENSICS ====================
    private async void RunAudioAnalysis_Click(object sender, RoutedEventArgs e)
    {
        RunAudioButton.IsEnabled = false;
        AudioProgressBar.Visibility = Visibility.Visible;
        AudioSummaryText.Text = "오디오 스트림 추출 및 주파수 피크 분석 중...";
        try
        {
            CancellationToken ct = ResetWorkToken();
            float[] pcm = await VideoFrameSequenceExtractor.ExtractMonoAudioPcmAsync(_videoPath, _startMs, _endMs, 16000, ct)
                .ConfigureAwait(true);
            _audioResult = await AudioForensicsService.AnalyzePcmAsync(pcm, 16000, _startMs / 1000.0, ct)
                .ConfigureAwait(true);
            _session.AudioAnalysis = _audioResult;
            AudioSummaryText.Text = _audioResult.Summary;
            AudioPeaksList.ItemsSource = _audioResult.Peaks;
            DrawAudioChart();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AudioSummaryText.Text = ex.Message;
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
        finally
        {
            AudioProgressBar.Visibility = Visibility.Collapsed;
            RunAudioButton.IsEnabled = true;
        }
    }

    private void AudioChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_audioResult is not null) DrawAudioChart();
    }

    private void DrawAudioChart()
    {
        if (_audioResult is null || _audioResult.RmsEnvelope.Count < 2) return;
        DrawMultiLinePlot(AudioChartCanvas, new[]
        {
            (_audioResult.RmsEnvelope, Color.FromRgb(0x25, 0x6E, 0xF4))
        });

        double w = AudioChartCanvas.ActualWidth;
        double h = AudioChartCanvas.ActualHeight;
        if (w < 20 || h < 20 || _audioResult.DurationSec <= 0) return;

        foreach (AudioPeakEvent pk in _audioResult.Peaks)
        {
            double ratio = Math.Clamp((pk.TimestampSec - _audioResult.StartSec) / _audioResult.DurationSec, 0, 1);
            double x = ratio * w;
            AudioChartCanvas.Children.Add(new Line
            {
                X1 = x,
                Y1 = 0,
                X2 = x,
                Y2 = h,
                Stroke = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
                StrokeThickness = 1.5,
                StrokeDashArray = new DoubleCollection { 3, 2 }
            });
        }
    }

    // ==================== TAB 4: TEMPORAL INTEGRITY & AI MANIPULATION ====================
    private async void RunIntegrityCheck_Click(object sender, RoutedEventArgs e)
    {
        RunIntegrityButton.IsEnabled = false;
        RunAiOnlyButton.IsEnabled = false;
        IntegrityProgressBar.Visibility = Visibility.Visible;
        IntegrityResultBadge.Visibility = Visibility.Collapsed;
        AiResultBadge.Visibility = Visibility.Collapsed;
        IntegritySummaryText.Text = "패킷 타임스탬프·GOP·프레임 유사도를 점검하는 중입니다...";
        AiSummaryText.Text = "C2PA·메타·주파수·노이즈·얼굴경계를 분석하는 중입니다...";
        try
        {
            CancellationToken ct = ResetWorkToken();
            IReadOnlyList<SampledVideoFrame>? frames = _rangeFrames.Count >= 2 ? _rangeFrames : null;
            Task<TemporalForensicsResult> tmpTask = TemporalForensicsService.AnalyzeAsync(_videoPath, frames, ct);
            Task<AiManipulationResult> aiTask = AiManipulationDetectorService.AnalyzeAsync(_videoPath, frames, ct);
            await Task.WhenAll(tmpTask, aiTask).ConfigureAwait(true);

            TemporalForensicsResult res = tmpTask.Result;
            AiManipulationResult aiRes = aiTask.Result;
            _session.TemporalForensics = res;
            _session.AiManipulation = aiRes;

            IntegritySummaryText.Text = res.Summary;
            int totalAnomalies = res.PtsDiscontinuityCount + res.GopAnomalyCount + res.DuplicateFrameCount + res.CutJumpCount;
            SetStatusBadge(IntegrityResultBadge, IntegrityResultBadgeText,
                totalAnomalies == 0 ? "시간축 이상 징후 없음" : $"주의 구간 {totalAnomalies}건 발견",
                totalAnomalies > 0);

            ApplyAiResultToUi(aiRes);
            RefreshCombinedIntegrityFindings();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            IntegritySummaryText.Text = ex.Message;
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
        finally
        {
            IntegrityProgressBar.Visibility = Visibility.Collapsed;
            RunIntegrityButton.IsEnabled = true;
            RunAiOnlyButton.IsEnabled = true;
        }
    }

    private async void RunAiCheckOnly_Click(object sender, RoutedEventArgs e)
    {
        RunIntegrityButton.IsEnabled = false;
        RunAiOnlyButton.IsEnabled = false;
        IntegrityProgressBar.Visibility = Visibility.Visible;
        AiResultBadge.Visibility = Visibility.Collapsed;
        AiSummaryText.Text = "오프라인 AI 생성·편집 신호 분석 중...";
        try
        {
            CancellationToken ct = ResetWorkToken();
            IReadOnlyList<SampledVideoFrame>? frames = _rangeFrames.Count >= 2 ? _rangeFrames : null;
            AiManipulationResult aiRes = await AiManipulationDetectorService.AnalyzeAsync(_videoPath, frames, ct)
                .ConfigureAwait(true);
            _session.AiManipulation = aiRes;
            ApplyAiResultToUi(aiRes);
            RefreshCombinedIntegrityFindings();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AiSummaryText.Text = ex.Message;
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
        finally
        {
            IntegrityProgressBar.Visibility = Visibility.Collapsed;
            RunIntegrityButton.IsEnabled = true;
            RunAiOnlyButton.IsEnabled = true;
        }
    }

    private void ApplyAiResultToUi(AiManipulationResult aiRes)
    {
        AiSummaryText.Text = aiRes.Summary;
        SetStatusBadge(AiResultBadge, AiResultBadgeText,
            $"AI 위험도: {aiRes.RiskLevel} ({aiRes.RiskScore}/100)",
            aiRes.RiskScore >= 42);
    }

    private void RefreshCombinedIntegrityFindings()
    {
        var merged = new List<TemporalAnomalyFinding>();
        if (_session.AiManipulation is { Findings: { Count: > 0 } } ai)
        {
            foreach (AiManipulationFinding f in ai.Findings)
                merged.Add(new TemporalAnomalyFinding(f.TimestampSec ?? 0, "[AI] " + f.Layer, f.Severity, f.Detail));
        }
        if (_session.TemporalForensics is { Findings: { Count: > 0 } } tmp)
            merged.AddRange(tmp.Findings);
        IntegrityFindingsList.ItemsSource = merged;
    }

    // ==================== TAB 5: PRIVACY REDACTION ====================
    private RedactionStyle GetSelectedRedactStyle()
    {
        if (RedactStyleCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            Enum.TryParse<RedactionStyle>(tag, out RedactionStyle style))
            return style;
        return RedactionStyle.IrreversibleBlur;
    }

    private async void AutoDetectRedact_Click(object sender, RoutedEventArgs e)
    {
        AutoDetectRedactButton.IsEnabled = false;
        try
        {
            CancellationToken ct = ResetWorkToken();
            RedactionStyle style = GetSelectedRedactStyle();
            bool track = ChkRedactTrackMotion.IsChecked == true;
            IReadOnlyList<RedactionRegion> found = await PrivacyRedactionService.DetectAutoRegionsAsync(
                _initialFrame, includePlates: true, includeFaces: true, includePedestrians: false, defaultStyle: style, ct)
                .ConfigureAwait(true);
            foreach (RedactionRegion r in found)
            {
                r.Index = _redactRegions.Count + 1;
                r.Style = style;
                r.TrackMotion = track;
                _redactRegions.Add(r);
            }
            RefreshRedactionUi();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
        finally
        {
            AutoDetectRedactButton.IsEnabled = true;
        }
    }

    private void ClearRedact_Click(object sender, RoutedEventArgs e)
    {
        _redactRegions.Clear();
        RefreshRedactionUi();
    }

    private void RedactStyle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        RedactionStyle style = GetSelectedRedactStyle();
        bool track = ChkRedactTrackMotion.IsChecked == true;
        foreach (RedactionRegion r in _redactRegions)
        {
            r.Style = style;
            r.TrackMotion = track;
        }
        RefreshRedactionUi();
    }

    private void RedactStage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _redactStart = e.GetPosition(RedactStage);
        _redactDragging = true;
        RedactStage.CaptureMouse();
        _redactPreviewRect = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
            StrokeThickness = Math.Clamp(_initialFrame.PixelWidth / 400.0, 2, 5),
            StrokeDashArray = new DoubleCollection { 4, 2 }
        };
        Canvas.SetLeft(_redactPreviewRect, _redactStart.X);
        Canvas.SetTop(_redactPreviewRect, _redactStart.Y);
        RedactOverlayCanvas.Children.Add(_redactPreviewRect);
    }

    private void RedactStage_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_redactDragging || _redactPreviewRect is null) return;
        Point cur = e.GetPosition(RedactStage);
        double x = Math.Clamp(Math.Min(_redactStart.X, cur.X), 0, _initialFrame.PixelWidth);
        double y = Math.Clamp(Math.Min(_redactStart.Y, cur.Y), 0, _initialFrame.PixelHeight);
        double w = Math.Clamp(Math.Abs(cur.X - _redactStart.X), 1, _initialFrame.PixelWidth - x);
        double h = Math.Clamp(Math.Abs(cur.Y - _redactStart.Y), 1, _initialFrame.PixelHeight - y);
        Canvas.SetLeft(_redactPreviewRect, x);
        Canvas.SetTop(_redactPreviewRect, y);
        _redactPreviewRect.Width = w;
        _redactPreviewRect.Height = h;
    }

    private void RedactStage_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_redactDragging) return;
        _redactDragging = false;
        if (RedactStage.IsMouseCaptured) RedactStage.ReleaseMouseCapture();
        Point end = e.GetPosition(RedactStage);
        _redactPreviewRect = null;

        if ((end - _redactStart).Length < 10) return;

        int x = Math.Clamp((int)Math.Floor(Math.Min(_redactStart.X, end.X)), 0, _initialFrame.PixelWidth - 4);
        int y = Math.Clamp((int)Math.Floor(Math.Min(_redactStart.Y, end.Y)), 0, _initialFrame.PixelHeight - 4);
        int w = Math.Clamp((int)Math.Ceiling(Math.Abs(end.X - _redactStart.X)), 12, _initialFrame.PixelWidth - x);
        int h = Math.Clamp((int)Math.Ceiling(Math.Abs(end.Y - _redactStart.Y)), 10, _initialFrame.PixelHeight - y);

        _redactRegions.Add(new RedactionRegion
        {
            Index = _redactRegions.Count + 1,
            PixelBox = new Int32Rect(x, y, w, h),
            Label = "수동 마스킹 영역",
            Style = GetSelectedRedactStyle(),
            TrackMotion = ChkRedactTrackMotion.IsChecked == true
        });
        RefreshRedactionUi();
    }

    private void RefreshRedactionUi()
    {
        RedactList.ItemsSource = null;
        RedactList.ItemsSource = _redactRegions;
        RedactOverlayCanvas.Children.Clear();
        double stroke = Math.Clamp(_initialFrame.PixelWidth / 420.0, 2, 5);
        foreach (RedactionRegion r in _redactRegions)
            AddOverlayRect(RedactOverlayCanvas, r.PixelBox, Color.FromRgb(0xEF, 0x44, 0x44), stroke);
        RedactFrameImage.Source = PrivacyRedactionService.RenderRedactedImage(_initialFrame, _redactRegions);
    }

    private async void SaveRedactedImage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            BitmapSource img = PrivacyRedactionService.RenderRedactedImage(_initialFrame, _redactRegions);
            string baseName = System.IO.Path.GetFileNameWithoutExtension(_fileName);
            var dialog = new SaveFileDialog
            {
                Filter = "PNG (*.png)|*.png|JPEG (*.jpg)|*.jpg",
                FileName = $"{baseName}_redacted.png",
                InitialDirectory = AppPaths.DefaultCaptureDirectory
            };
            if (dialog.ShowDialog() != true) return;
            var fmt = System.IO.Path.GetExtension(dialog.FileName).Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                ? CaptureImageFormat.Jpeg
                : CaptureImageFormat.Png;
            MediaEngineBase.SaveBitmap(img, dialog.FileName, fmt);
            await WriteWorkbenchRedactionSidecarAsync(dialog.FileName, isVideo: false, CancellationToken.None).ConfigureAwait(true);
            ToastService.Instance.ShowFormat("L.Saved", ToastKind.Success, dialog.FileName);
        }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
    }

    private async void ExportRedactedMp4_Click(object sender, RoutedEventArgs e)
    {
        if (_redactRegions.Count == 0)
        {
            ToastService.Instance.Show("먼저 마스킹할 영역을 1개 이상 추가하세요.", ToastKind.Warning);
            return;
        }
        string baseName = System.IO.Path.GetFileNameWithoutExtension(_fileName);
        var dialog = new SaveFileDialog
        {
            Filter = "MP4 (*.mp4)|*.mp4",
            FileName = $"{baseName}_redacted.mp4",
            InitialDirectory = AppPaths.DefaultCaptureDirectory
        };
        if (dialog.ShowDialog() != true) return;

        ExportRedactedMp4Button.IsEnabled = false;
        RedactProgressBar.Visibility = Visibility.Visible;
        try
        {
            CancellationToken ct = ResetWorkToken();
            var res = await PrivacyRedactionService.ExportRedactedVideoAsync(
                _videoPath, _startMs, _endMs, _redactRegions, dialog.FileName, ct,
                videoOrdinal: _redactionSource?.StreamOrdinal ?? 0, adjustments: _redactionSource?.Color).ConfigureAwait(true);
            if (!res.Success)
                throw new InvalidOperationException(res.Message);
            await WriteWorkbenchRedactionSidecarAsync(dialog.FileName, isVideo: true, ct).ConfigureAwait(true);
            ToastService.Instance.ShowFormat("L.Saved", ToastKind.Success, dialog.FileName);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
        finally
        {
            RedactProgressBar.Visibility = Visibility.Collapsed;
            ExportRedactedMp4Button.IsEnabled = true;
        }
    }

    private async Task WriteWorkbenchRedactionSidecarAsync(string exportPath, bool isVideo, CancellationToken ct)
    {
        try
        {
            var sources = new List<IntegritySourceEntry>();
            if (!string.IsNullOrWhiteSpace(_videoPath) && File.Exists(_videoPath))
            {
                FreedomToVideo.Media.FileHashes? known = _metadata is { HashesReady: true }
                    ? new FreedomToVideo.Media.FileHashes(_metadata.Md5, _metadata.Sha256, _metadata.FileSize)
                    : null;
                sources.Add(new IntegritySourceEntry("원본 파일", _videoPath, 0, known));
            }

            await IntegritySidecarService.WriteSidecarAsync(new IntegritySidecarRequest
            {
                ExportPath = exportPath,
                Method = isVideo ? "포렌식 워크벤치 비가역 MP4 반출" : "포렌식 워크벤치 비가역 이미지 캡처",
                Sources = sources,
                StartMs = _startMs,
                EndMs = isVideo ? _endMs : null,
                FileStartKst = _fileStartKst,
                Regions = _redactRegions
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn("Workbench redaction sidecar failed: " + ex.Message);
        }
    }

    // ==================== TAB 6: REFERENCE PDF ====================
    private void ExportReferencePdf_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string baseName = System.IO.Path.GetFileNameWithoutExtension(_fileName);
            var dialog = new SaveFileDialog
            {
                Filter = "PDF (*.pdf)|*.pdf",
                FileName = $"{baseName}_참고자료.pdf",
                InitialDirectory = AppPaths.DefaultCaptureDirectory
            };
            if (dialog.ShowDialog() != true) return;

            var req = new ForensicReferenceReportRequest
            {
                FileName = _fileName,
                FilePath = _videoPath,
                Metadata = _metadata,
                Bookmarks = _bookmarks,
                Session = _session,
                CaseNumber = PdfCaseNumberBox.Text?.Trim() ?? string.Empty,
                ReviewerName = PdfReviewerBox.Text?.Trim() ?? string.Empty,
                FileStartKst = _fileStartKst,
                OperatorNote = PdfNoteBox.Text ?? string.Empty,
                IncludeMetadata = ChkPdfMeta.IsChecked == true,
                IncludeBookmarks = ChkPdfBookmarks.IsChecked == true,
                IncludeViolationSummary = ChkPdfViolation.IsChecked == true,
                IncludeSpeedMeasurement = ChkPdfSpeed.IsChecked == true,
                IncludeAudioSummary = ChkPdfAudio.IsChecked == true,
                IncludeTemporalIntegrity = ChkPdfIntegrity.IsChecked == true,
                IncludeAcademicReferences = ChkPdfRefs.IsChecked == true
            };

            ForensicReferencePdfExporter.Export(req, dialog.FileName);
            ToastService.Instance.ShowFormat("L.Saved", ToastKind.Success, dialog.FileName);
            try
            {
                Process.Start(new ProcessStartInfo(dialog.FileName) { UseShellExecute = true });
            }
            catch { /* optional preview launch */ }
        }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
    }

    // ==================== CANVAS HELPERS ====================
    private static void AddOverlayRect(Canvas canvas, Int32Rect r, Color c, double stroke)
    {
        var rect = new Rectangle
        {
            Width = r.Width,
            Height = r.Height,
            Stroke = new SolidColorBrush(c),
            StrokeThickness = stroke,
            Fill = new SolidColorBrush(Color.FromArgb(24, c.R, c.G, c.B))
        };
        Canvas.SetLeft(rect, r.X);
        Canvas.SetTop(rect, r.Y);
        canvas.Children.Add(rect);
    }

    private static void AddOverlayDot(Canvas canvas, Point p, Color c, double radius)
    {
        var dot = new Ellipse
        {
            Width = radius * 2,
            Height = radius * 2,
            Fill = new SolidColorBrush(c),
            Stroke = Brushes.White,
            StrokeThickness = 1.5
        };
        Canvas.SetLeft(dot, p.X - radius);
        Canvas.SetTop(dot, p.Y - radius);
        canvas.Children.Add(dot);
    }

    private static void DrawMultiLinePlot(
        Canvas canvas,
        IReadOnlyList<(IReadOnlyList<double> Values, Color Color)> seriesList,
        bool drawZeroAxis = false)
    {
        canvas.Children.Clear();
        double w = canvas.ActualWidth;
        double h = canvas.ActualHeight;
        if (w < 20 || h < 20 || seriesList.Count == 0) return;

        double minVal = seriesList.SelectMany(s => s.Values).DefaultIfEmpty(0).Min();
        double maxVal = seriesList.SelectMany(s => s.Values).DefaultIfEmpty(1).Max();
        if (drawZeroAxis)
        {
            minVal = Math.Min(minVal, -1);
            maxVal = Math.Max(maxVal, 1);
        }
        double span = Math.Max(1e-4, maxVal - minVal);
        double pad = 6;

        if (drawZeroAxis)
        {
            double yZero = h - pad - ((0 - minVal) / span) * (h - pad * 2);
            canvas.Children.Add(new Line
            {
                X1 = 0,
                Y1 = yZero,
                X2 = w,
                Y2 = yZero,
                Stroke = Brushes.Gray,
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 4, 3 }
            });
        }

        foreach (var (vals, color) in seriesList)
        {
            if (vals.Count < 2) continue;
            var poly = new Polyline
            {
                Stroke = new SolidColorBrush(color),
                StrokeThickness = 2.0
            };
            for (int i = 0; i < vals.Count; i++)
            {
                double x = (i / (double)(vals.Count - 1)) * (w - pad * 2) + pad;
                double y = h - pad - ((vals[i] - minVal) / span) * (h - pad * 2);
                poly.Points.Add(new Point(x, y));
            }
            canvas.Children.Add(poly);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
