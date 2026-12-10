using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using FreedomToVideo.AI;
using FreedomToVideo.Engines;
using FreedomToVideo.Forensics;
using FreedomToVideo.Models;
using FreedomToVideo.Services;
using Microsoft.Win32;

namespace FreedomToVideo.Views;

public partial class PlateInspectorWindow : Window
{
    private readonly BitmapSource _frame;
    private readonly string _sourceFileName;
    private readonly string? _infoFooter;
    private readonly string? _videoFilePath;
    private readonly long _positionMs;
    private readonly double _fps;
    private readonly int _videoStreamOrdinal;
    private readonly DispatcherTimer _enhanceDebounce;
    private readonly List<PlateDetection> _detections = new();
    private CancellationTokenSource? _detectCts;
    private CancellationTokenSource? _ocrCts;
    private CancellationTokenSource? _enhanceCts;
    private BitmapSource? _currentCrop;
    private BitmapSource? _currentEnhanced;
    private BitmapSource? _stackedPlateOverride;
    private PlateDetection? _stackedForDetection;
    private bool _draggingRoi;
    private bool _suppressSliderTrigger;
    private Point _dragStart;
    private Rectangle? _dragPreviewRect;
    private int _manualCount;

    public PlateInspectorWindow(
        BitmapSource frame,
        string sourceFileName,
        string? infoFooter = null,
        string? videoFilePath = null,
        long positionMs = 0,
        double fps = 30.0,
        int videoStreamOrdinal = 0)
    {
        InitializeComponent();
        _frame = frame;
        _sourceFileName = sourceFileName;
        _infoFooter = infoFooter;
        _videoFilePath = videoFilePath;
        _positionMs = positionMs;
        _fps = fps > 1 ? fps : 30.0;
        _videoStreamOrdinal = videoStreamOrdinal;

        bool hasVideo = !string.IsNullOrWhiteSpace(_videoFilePath) && File.Exists(_videoFilePath);
        StackFramesButton.IsEnabled = hasVideo;
        VoteOcrButton.IsEnabled = hasVideo;

        FrameImage.Source = _frame;
        FrameStage.Width = _frame.PixelWidth;
        FrameStage.Height = _frame.PixelHeight;
        OverlayCanvas.Width = _frame.PixelWidth;
        OverlayCanvas.Height = _frame.PixelHeight;

        _enhanceDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _enhanceDebounce.Tick += async (_, _) =>
        {
            _enhanceDebounce.Stop();
            await EnhanceSelectedAsync();
        };

        ConfidenceSlider.ValueChanged += (_, _) =>
            ConfidenceValueText.Text = $"{ConfidenceSlider.Value * 100:0}%";

        Loaded += async (_, _) =>
        {
            ThemeService.ApplyWindowChrome(this);
            await RunDetectionAsync();
        };
        Closed += (_, _) =>
        {
            _enhanceDebounce.Stop();
            _detectCts?.Cancel();
            _detectCts?.Dispose();
            _ocrCts?.Cancel();
            _ocrCts?.Dispose();
            _enhanceCts?.Cancel();
            _enhanceCts?.Dispose();
        };
    }

    internal event Action<int>? AutomaticDetectionCompleted;

    public string? ConfirmedPlateSummary
    {
        get
        {
            List<string> recognized = _detections
                .Where(d => !string.IsNullOrWhiteSpace(d.RecognizedText))
                .Select(d => d.OcrConfidence > 0
                    ? $"{d.RecognizedText} ({d.OcrConfidence * 100f:0}%{(string.IsNullOrEmpty(d.PlateTypeLabel) ? "" : ", " + d.PlateTypeLabel)})"
                    : d.RecognizedText)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return recognized.Count > 0 ? string.Join(" | ", recognized) : null;
        }
    }

    private async void Redetect_Click(object sender, RoutedEventArgs e) => await RunDetectionAsync();

    private async Task RunDetectionAsync()
    {
        _detectCts?.Cancel();
        _detectCts?.Dispose();
        _detectCts = new CancellationTokenSource();
        CancellationToken ct = _detectCts.Token;

        _ocrCts?.Cancel();
        _ocrCts?.Dispose();
        _ocrCts = null;

        RedetectButton.IsEnabled = false;
        StatusSummaryText.Text = LanguageManager.Instance.Get("L.PlateDetecting");
        try
        {
            float threshold = (float)ConfidenceSlider.Value;
            PlateDetectionResult result = await LicensePlateDetectorService.Instance.DetectAsync(_frame, threshold, ct)
                .ConfigureAwait(true);
            if (ct.IsCancellationRequested) return;

            _detections.Clear();
            _detections.AddRange(result.Detections);
            _manualCount = 0;
            AutomaticDetectionCompleted?.Invoke(result.Detections.Count);

            RefreshDetectionUi();
            StatusSummaryText.Text = string.Format(
                CultureInfo.CurrentCulture,
                LanguageManager.Instance.Get("L.PlateStatusFormat"),
                result.EngineLabel,
                _detections.Count,
                result.InferenceMs);

            if (_detections.Count > 0)
                _ = RunOcrForAllDetectionsAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("Plate detection failed", ex);
            StatusSummaryText.Text = ex.Message;
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
        finally
        {
            RedetectButton.IsEnabled = true;
        }
    }

    private async Task RunOcrForAllDetectionsAsync()
    {
        _ocrCts?.Cancel();
        _ocrCts?.Dispose();
        _ocrCts = new CancellationTokenSource();
        CancellationToken ct = _ocrCts.Token;

        try
        {
            var snapshot = _detections.ToList();
            foreach (PlateDetection det in snapshot)
            {
                if (ct.IsCancellationRequested) return;
                await KoreanPlateOcrService.Instance.ReadDetectionAsync(_frame, det, ct).ConfigureAwait(true);
                if (ct.IsCancellationRequested) return;
                RefreshListPreservingSelection();
                DrawOverlayBoxes();
                if (ReferenceEquals(DetectionsList.SelectedItem, det))
                    UpdateOcrPanel(det);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn("Background Korean OCR pass failed: " + ex.Message);
        }
    }

    private void RefreshDetectionUi()
    {
        DetectionsList.ItemsSource = null;
        DetectionsList.ItemsSource = _detections;
        EmptyDetectionsText.Visibility = _detections.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DrawOverlayBoxes();

        if (_detections.Count > 0 && DetectionsList.SelectedIndex < 0)
            DetectionsList.SelectedIndex = 0;
        else if (_detections.Count == 0)
        {
            OriginalCropImage.Source = null;
            EnhancedCropImage.Source = null;
            _currentCrop = null;
            _currentEnhanced = null;
            EnhancedBadgeText.Text = string.Empty;
            UpdateOcrPanel(null);
        }
        UpdateActionButtons();
    }

    private void RefreshListPreservingSelection()
    {
        object? selected = DetectionsList.SelectedItem;
        DetectionsList.SelectionChanged -= DetectionsList_SelectionChanged;
        DetectionsList.ItemsSource = null;
        DetectionsList.ItemsSource = _detections;
        if (selected is not null && _detections.Contains(selected))
            DetectionsList.SelectedItem = selected;
        DetectionsList.SelectionChanged += DetectionsList_SelectionChanged;
    }

    private void DrawOverlayBoxes()
    {
        OverlayCanvas.Children.Clear();
        double stroke = Math.Clamp(_frame.PixelWidth / 420.0, 2.0, 5.0);
        double fontSize = Math.Clamp(_frame.PixelWidth / 80.0, 12.0, 22.0);
        var selected = DetectionsList.SelectedItem as PlateDetection;

        foreach (PlateDetection det in _detections)
        {
            bool isSelected = ReferenceEquals(det, selected);
            Color baseColor = det.IsManual
                ? Color.FromRgb(0x10, 0xB9, 0x81)
                : det.IsMotorcycleOrTwoLine
                    ? Color.FromRgb(0xF5, 0x9E, 0x0B)
                    : Color.FromRgb(0x25, 0x6E, 0xF4);

            var rect = new Rectangle
            {
                Width = det.PixelBox.Width,
                Height = det.PixelBox.Height,
                Stroke = new SolidColorBrush(baseColor),
                StrokeThickness = isSelected ? stroke * 1.6 : stroke,
                Fill = new SolidColorBrush(Color.FromArgb(isSelected ? (byte)45 : (byte)20, baseColor.R, baseColor.G, baseColor.B))
            };
            Canvas.SetLeft(rect, det.PixelBox.X);
            Canvas.SetTop(rect, det.PixelBox.Y);
            OverlayCanvas.Children.Add(rect);

            string badgeLabel = !string.IsNullOrWhiteSpace(det.RecognizedText)
                ? (det.OcrConfidence > 0
                    ? $"#{det.Index} {det.RecognizedText} ({det.OcrConfidence * 100f:0}%)"
                    : $"#{det.Index} {det.RecognizedText}")
                : (det.IsManual ? LanguageManager.Pick($"#{det.Index} 직접 지정", $"#{det.Index} manual") : $"#{det.Index} {det.Confidence * 100f:0}%");

            var badge = new Border
            {
                Background = new SolidColorBrush(baseColor),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                Child = new TextBlock
                {
                    Text = badgeLabel,
                    Foreground = Brushes.Black,
                    FontSize = fontSize,
                    FontWeight = FontWeights.Bold
                }
            };
            double tagTop = det.PixelBox.Y >= fontSize + 10 ? det.PixelBox.Y - (fontSize + 10) : det.PixelBox.Y + det.PixelBox.Height + 2;
            Canvas.SetLeft(badge, det.PixelBox.X);
            Canvas.SetTop(badge, Math.Clamp(tagTop, 0, Math.Max(0, _frame.PixelHeight - 28)));
            OverlayCanvas.Children.Add(badge);
        }

        if (_dragPreviewRect is not null)
            OverlayCanvas.Children.Add(_dragPreviewRect);
    }

    private async void DetectionsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        DrawOverlayBoxes();
        UpdateOcrPanel(DetectionsList.SelectedItem as PlateDetection);
        await EnhanceSelectedAsync();
    }

    private async void FilterOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        await EnhanceSelectedAsync();
    }

    private void FilterSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        UpdateSliderLabels();
        if (_suppressSliderTrigger) return;
        _enhanceDebounce.Stop();
        _enhanceDebounce.Start();
    }

    private void UpdateSliderLabels()
    {
        GlareValText.Text = $"{GlareSlider.Value * 100:0}%";
        ContrastValText.Text = $"{ContrastSlider.Value * 100:0}%";
        SharpnessValText.Text = $"{SharpnessSlider.Value * 100:0}%";
        DenoiseValText.Text = $"{DenoiseSlider.Value * 100:0}%";
        DeblurAngleValText.Text = $"{DeblurAngleSlider.Value:0}°";
        DeblurLengthValText.Text = $"{DeblurLengthSlider.Value:0}px";
    }

    private async void PhysicsOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        await EnhanceSelectedAsync();
    }

    private async void StackFrames_Click(object sender, RoutedEventArgs e)
    {
        if (DetectionsList.SelectedItem is not PlateDetection det || string.IsNullOrWhiteSpace(_videoFilePath))
            return;

        StackFramesButton.IsEnabled = false;
        EnhancedBadgeText.Text = LanguageManager.Instance.Get("L.PlateStacking");
        try
        {
            var frames = await VideoFrameSequenceExtractor.ExtractWindowFramesAsync(
                _videoFilePath, _positionMs, _fps, radiusFrames: 4, videoStreamOrdinal: _videoStreamOrdinal).ConfigureAwait(true);
            if (frames.Count < 2)
            {
                ToastService.Instance.ShowLocalized("L.PlateStackNeedFrames", ToastKind.Warning);
                return;
            }

            bool useMedian = StackMedianCheckBox.IsChecked == true;
            MultiFrameStackResult stacked = await MultiFrameRestorationService.StackAlignedFramesAsync(
                frames.Select(f => f.Bitmap).ToList(),
                det.PixelBox,
                useMedian: useMedian,
                upscaleFactor: 2).ConfigureAwait(true);

            _stackedPlateOverride = stacked.StackedBitmap;
            _stackedForDetection = det;
            await EnhanceSelectedAsync();
            ToastService.Instance.Show(stacked.Summary, ToastKind.Success);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Multi-frame plate stacking failed: " + ex.Message);
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
        finally
        {
            bool hasVideo = !string.IsNullOrWhiteSpace(_videoFilePath) && File.Exists(_videoFilePath);
            StackFramesButton.IsEnabled = hasVideo;
            VoteOcrButton.IsEnabled = hasVideo;
        }
    }

    private async void VoteOcr_Click(object sender, RoutedEventArgs e)
    {
        if (DetectionsList.SelectedItem is not PlateDetection det || string.IsNullOrWhiteSpace(_videoFilePath))
            return;

        VoteOcrButton.IsEnabled = false;
        StackFramesButton.IsEnabled = false;
        try
        {
            var frames = await VideoFrameSequenceExtractor.ExtractWindowFramesAsync(
                _videoFilePath, _positionMs, _fps, radiusFrames: 4, videoStreamOrdinal: _videoStreamOrdinal).ConfigureAwait(true);
            if (frames.Count < 2)
            {
                ToastService.Instance.ShowLocalized("L.PlateStackNeedFrames", ToastKind.Warning);
                return;
            }

            var crops = new List<BitmapSource>(frames.Count);
            foreach (var f in frames)
            {
                BitmapSource? crop = await PlateEnhancementService.CropRegionAsync(f.Bitmap, det.PixelBox, 0.08).ConfigureAwait(true);
                if (crop is not null) crops.Add(crop);
            }

            PlateOcrResult voted = await KoreanPlateOcrService.Instance
                .RecognizeMultiFrameVotingAsync(crops, det.IsMotorcycleOrTwoLine)
                .ConfigureAwait(true);

            if (!string.IsNullOrWhiteSpace(voted.RecognizedText))
            {
                det.ApplyOcr(voted);
                RefreshListPreservingSelection();
                DrawOverlayBoxes();
                UpdateOcrPanel(det);
                ToastService.Instance.Show(LanguageManager.Pick($"다수결 OCR 결과: {voted.RecognizedText} ({voted.Confidence * 100f:0.0}%)", $"Majority-vote OCR: {voted.RecognizedText} ({voted.Confidence * 100f:0.0}%)"), ToastKind.Success);
            }
            else
            {
                ToastService.Instance.Show(LanguageManager.Pick("연속 프레임에서 판독 가능한 문자를 충분히 얻지 못했습니다.", "Not enough readable characters across consecutive frames."), ToastKind.Info);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Multi-frame voting OCR failed: " + ex.Message);
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
        finally
        {
            bool hasVideo = !string.IsNullOrWhiteSpace(_videoFilePath) && File.Exists(_videoFilePath);
            StackFramesButton.IsEnabled = hasVideo;
            VoteOcrButton.IsEnabled = hasVideo;
        }
    }

    private LensDistortionParams GetSelectedLensDistortion()
    {
        if (LensPresetCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            Enum.TryParse<LensDistortionPreset>(tag, out LensDistortionPreset preset))
        {
            return LensDistortionParams.FromPreset(preset);
        }
        return LensDistortionParams.FromPreset(LensDistortionPreset.None);
    }

    private async void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } ||
            !Enum.TryParse<PlateEnhancePreset>(tag, out PlateEnhancePreset preset))
            return;

        PlateEnhancementOptions opts = PlateEnhancementService.GetPresetOptions(preset);
        _suppressSliderTrigger = true;
        try
        {
            UseAiSrCheckBox.IsChecked = opts.UseAiSuperResolution;
            GlareSlider.Value = opts.GlareSuppression;
            ContrastSlider.Value = opts.ContrastBoost;
            SharpnessSlider.Value = opts.Sharpness;
            DenoiseSlider.Value = opts.Denoise;
            UpdateSliderLabels();
        }
        finally
        {
            _suppressSliderTrigger = false;
        }

        _enhanceDebounce.Stop();
        await EnhanceSelectedAsync();
    }

    private async Task EnhanceSelectedAsync()
    {
        if (DetectionsList.SelectedItem is not PlateDetection det)
        {
            UpdateOcrPanel(null);
            UpdateActionButtons();
            return;
        }

        _enhanceCts?.Cancel();
        _enhanceCts?.Dispose();
        _enhanceCts = new CancellationTokenSource();
        CancellationToken ct = _enhanceCts.Token;

        try
        {
            BitmapSource workingFrame = _frame;
            LensDistortionParams lens = GetSelectedLensDistortion();
            if (!lens.IsNeutral)
                workingFrame = await Task.Run(() => LensUndistortionService.UndistortBitmap(_frame, lens), ct).ConfigureAwait(true);

            BitmapSource? rawCrop = await PlateEnhancementService.CropRegionAsync(workingFrame, det.PixelBox, 0.08, ct).ConfigureAwait(true);
            if (rawCrop is null || ct.IsCancellationRequested) return;
            _currentCrop = ReferenceEquals(_stackedForDetection, det) && _stackedPlateOverride is not null
                ? _stackedPlateOverride
                : rawCrop;
            OriginalCropImage.Source = rawCrop;

            if (string.IsNullOrWhiteSpace(det.RecognizedText))
                OcrMetaBadgeText.Text = LanguageManager.Instance.Get("L.PlateOcrPending");

            bool useAi = UseAiSrCheckBox.IsChecked == true;
            EnhancedBadgeText.Text = LanguageManager.Instance.Get("L.Processing");

            BitmapSource ocrBaseInput = _currentCrop;
            if (MotionDeblurCheckBox.IsChecked == true)
            {
                var deblurOpts = new MotionDeblurOptions(
                    Enabled: true,
                    AngleDegrees: DeblurAngleSlider.Value,
                    LengthPixels: DeblurLengthSlider.Value,
                    UseWiener: true);
                ocrBaseInput = await Task.Run(() => MultiFrameRestorationService.ApplyMotionDeconvolution(ocrBaseInput, deblurOpts), ct)
                    .ConfigureAwait(true);
            }

            var (enhanced, usedAiSr) = await PlateEnhancementService.Instance.EnhanceAsync(
                ocrBaseInput,
                useAi,
                ContrastSlider.Value,
                SharpnessSlider.Value,
                DenoiseSlider.Value,
                GlareSlider.Value,
                ct).ConfigureAwait(true);

            if (ct.IsCancellationRequested) return;
            _currentEnhanced = enhanced;
            EnhancedCropImage.Source = enhanced;
            string prefix = ReferenceEquals(_stackedForDetection, det) && _stackedPlateOverride is not null
                ? LanguageManager.Pick("다중정합 + ", "Multi-frame + ")
                : string.Empty;
            EnhancedBadgeText.Text = usedAiSr
                ? $"{prefix}Real-ESRGAN 4× ({enhanced.PixelWidth}×{enhanced.PixelHeight})"
                : LanguageManager.Pick($"{prefix}물리/고화질 보정 ({enhanced.PixelWidth}×{enhanced.PixelHeight})", $"{prefix}Sharpened ({enhanced.PixelWidth}×{enhanced.PixelHeight})");

            // Refine Korean OCR using both original & AI-enhanced crops
            PlateOcrResult ocr = await KoreanPlateOcrService.Instance.RecognizeBestAsync(
                _currentCrop, enhanced, det.IsMotorcycleOrTwoLine, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested) return;

            bool shouldUpdate = string.IsNullOrWhiteSpace(det.RecognizedText) ||
                                (ocr.IsValidKoreanFormat && !det.IsValidKoreanFormat) ||
                                (ocr.IsValidKoreanFormat == det.IsValidKoreanFormat && ocr.Confidence >= det.OcrConfidence);
            if (shouldUpdate && (!string.IsNullOrWhiteSpace(ocr.RecognizedText) || string.IsNullOrWhiteSpace(det.PlateTypeLabel)))
            {
                det.ApplyOcr(ocr);
                RefreshListPreservingSelection();
                DrawOverlayBoxes();
            }

            UpdateOcrPanel(det);
            UpdateActionButtons();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn("Plate enhancement failed: " + ex.Message);
            EnhancedBadgeText.Text = ex.Message;
        }
    }

    private void UpdateOcrPanel(PlateDetection? det)
    {
        if (det is null)
        {
            OcrResultText.Text = "-";
            OcrTypeBadge.Visibility = Visibility.Collapsed;
            OcrMetaBadgeText.Text = string.Empty;
            CopyOcrButton.IsEnabled = false;
            return;
        }

        if (!string.IsNullOrWhiteSpace(det.RecognizedText))
        {
            OcrResultText.Text = det.RecognizedText;
            string status = det.IsValidKoreanFormat
                ? LanguageManager.Instance.Get("L.PlateFormatValid")
                : LanguageManager.Instance.Get("L.PlateFormatEstimated");
            double pct = Math.Clamp(det.OcrConfidence * 100.0, 0.0, 100.0);
            OcrMetaBadgeText.Text = LanguageManager.Pick($"{status} · 신뢰도 {pct:0.0}%", $"{status} · confidence {pct:0.0}%");
            OcrConfidenceBar.Value = pct;
            OcrTierBadge.Visibility = Visibility.Visible;
            if (pct >= 85.0)
            {
                OcrTierBadge.Background = TryFindResource("KrdsSuccessSubtleBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xEC, 0xFD, 0xF3));
                OcrTierBadgeText.Text = LanguageManager.Pick("높음 (신뢰)", "High (reliable)");
                Brush okBrush = TryFindResource("KrdsSuccessBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0x22, 0x87, 0x38));
                OcrTierBadgeText.Foreground = okBrush;
                OcrConfidenceBar.Foreground = okBrush;
            }
            else if (pct >= 65.0)
            {
                OcrTierBadge.Background = TryFindResource("KrdsWarningSubtleBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xFF, 0xF4, 0xE5));
                OcrTierBadgeText.Text = LanguageManager.Pick("보통 (확인 권장)", "Medium (please check)");
                Brush warnBrush = TryFindResource("KrdsWarningTextBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0x9E, 0x6A, 0x00));
                OcrTierBadgeText.Foreground = warnBrush;
                OcrConfidenceBar.Foreground = warnBrush;
            }
            else
            {
                OcrTierBadge.Background = TryFindResource("KrdsDangerSubtleBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xFE, 0xF2, 0xF2));
                OcrTierBadgeText.Text = LanguageManager.Pick("낮음 (육안 판독 필수)", "Low (read it yourself)");
                Brush dangerBrush = TryFindResource("KrdsDangerBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0xDE, 0x34, 0x12));
                OcrTierBadgeText.Foreground = dangerBrush;
                OcrConfidenceBar.Foreground = dangerBrush;
            }
            CopyOcrButton.IsEnabled = true;
        }
        else
        {
            OcrResultText.Text = "-";
            OcrMetaBadgeText.Text = KoreanPlateOcrService.Instance.IsOcrModelReady
                ? LanguageManager.Instance.Get("L.PlateOcrUnreadable")
                : LanguageManager.Pick("오프라인 OCR 모델이 준비되지 않았습니다.", "The offline OCR model isn't available.");
            OcrConfidenceBar.Value = 0;
            OcrTierBadge.Visibility = Visibility.Collapsed;
            CopyOcrButton.IsEnabled = false;
        }

        string typeLabel = !string.IsNullOrWhiteSpace(det.PlateTypeLabel) ? det.PlateTypeLabel : det.CategoryLabel;
        if (!string.IsNullOrWhiteSpace(typeLabel))
        {
            OcrTypeBadgeText.Text = typeLabel;
            OcrTypeBadge.Visibility = Visibility.Visible;
        }
        else
        {
            OcrTypeBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void CopyOcrText_Click(object sender, RoutedEventArgs e)
    {
        if (DetectionsList.SelectedItem is not PlateDetection det || string.IsNullOrWhiteSpace(det.RecognizedText))
            return;

        if (SafeClipboard.TrySetText(det.RecognizedText))
            ToastService.Instance.ShowFormat("L.PlateTextCopied", ToastKind.Success, det.RecognizedText);
        else
            ToastService.Instance.ShowLocalized("L.ClipboardBusy", ToastKind.Warning);
    }

    private void FrameStage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Point pos = e.GetPosition(FrameStage);
        _dragStart = pos;
        _draggingRoi = true;
        FrameStage.CaptureMouse();
        _dragPreviewRect = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81)),
            StrokeThickness = Math.Clamp(_frame.PixelWidth / 420.0, 2.0, 5.0),
            StrokeDashArray = new DoubleCollection { 4, 2 },
            Fill = new SolidColorBrush(Color.FromArgb(30, 0x10, 0xB9, 0x81))
        };
        Canvas.SetLeft(_dragPreviewRect, pos.X);
        Canvas.SetTop(_dragPreviewRect, pos.Y);
        OverlayCanvas.Children.Add(_dragPreviewRect);
    }

    private void FrameStage_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingRoi || _dragPreviewRect is null) return;
        Point cur = e.GetPosition(FrameStage);
        double x = Math.Clamp(Math.Min(_dragStart.X, cur.X), 0, _frame.PixelWidth);
        double y = Math.Clamp(Math.Min(_dragStart.Y, cur.Y), 0, _frame.PixelHeight);
        double w = Math.Clamp(Math.Abs(cur.X - _dragStart.X), 0, _frame.PixelWidth - x);
        double h = Math.Clamp(Math.Abs(cur.Y - _dragStart.Y), 0, _frame.PixelHeight - y);
        Canvas.SetLeft(_dragPreviewRect, x);
        Canvas.SetTop(_dragPreviewRect, y);
        _dragPreviewRect.Width = w;
        _dragPreviewRect.Height = h;
    }

    private void FrameStage_MouseLeftButtonUp(object sender, MouseEventArgs e)
    {
        if (!_draggingRoi) return;
        _draggingRoi = false;
        if (FrameStage.IsMouseCaptured) FrameStage.ReleaseMouseCapture();
        Point end = e.GetPosition(FrameStage);
        _dragPreviewRect = null;

        double dx = end.X - _dragStart.X;
        double dy = end.Y - _dragStart.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 10)
        {
            PlateDetection? hit = _detections.FirstOrDefault(d =>
                end.X >= d.PixelBox.X && end.X <= d.PixelBox.X + d.PixelBox.Width &&
                end.Y >= d.PixelBox.Y && end.Y <= d.PixelBox.Y + d.PixelBox.Height);
            if (hit is not null) DetectionsList.SelectedItem = hit;
            DrawOverlayBoxes();
            return;
        }

        int x = Math.Clamp((int)Math.Floor(Math.Min(_dragStart.X, end.X)), 0, _frame.PixelWidth);
        int y = Math.Clamp((int)Math.Floor(Math.Min(_dragStart.Y, end.Y)), 0, _frame.PixelHeight);
        int right = Math.Clamp((int)Math.Ceiling(Math.Max(_dragStart.X, end.X)), x, _frame.PixelWidth);
        int bottom = Math.Clamp((int)Math.Ceiling(Math.Max(_dragStart.Y, end.Y)), y, _frame.PixelHeight);
        if (!TryAddManualPlate(x, y, right - x, bottom - y)) DrawOverlayBoxes();
    }

    private void AddManualPlate_Click(object sender, RoutedEventArgs e)
    {
        bool valid = int.TryParse(ManualX.Text, out int x) && int.TryParse(ManualY.Text, out int y) &&
                     int.TryParse(ManualWidth.Text, out int width) && int.TryParse(ManualHeight.Text, out int height) &&
                     TryAddManualPlate(x, y, width, height);
        ManualPlateError.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
        if (!valid) ManualX.Focus();
    }

    private bool TryAddManualPlate(int x, int y, int w, int h)
    {
        if (x < 0 || y < 0 || w < 12 || h < 8 || w > _frame.PixelWidth - x || h > _frame.PixelHeight - y)
            return false;
        _manualCount++;
        var manual = new PlateDetection
        {
            Index = _detections.Count + 1,
            PixelBox = new Int32Rect(x, y, w, h),
            NormalizedBox = new Rect(x / (double)_frame.PixelWidth, y / (double)_frame.PixelHeight, w / (double)_frame.PixelWidth, h / (double)_frame.PixelHeight),
            Confidence = 1.0f,
            IsMotorcycleOrTwoLine = w / Math.Max(1.0, h) < 2.1,
            CategoryLabel = LanguageManager.Pick($"수동 선택 영역 #{_manualCount}", $"Manual area #{_manualCount}"),
            IsManual = true
        };
        _detections.Add(manual);
        RefreshDetectionUi();
        DetectionsList.SelectedItem = manual;
        return true;
    }

    private async void SaveAnnotated_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            BitmapSource annotated = await PlateEnhancementService.RenderAnnotatedFrameAsync(_frame, _detections, _infoFooter)
                .ConfigureAwait(true);
            string baseName = System.IO.Path.GetFileNameWithoutExtension(_sourceFileName);
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "frame";
            var dialog = new SaveFileDialog
            {
                Title = LanguageManager.Instance.Get("L.PlateSaveAnnotated"),
                Filter = "PNG (*.png)|*.png|JPEG (*.jpg)|*.jpg",
                FileName = $"{baseName}_plate_annotated.png",
                InitialDirectory = AppPaths.DefaultCaptureDirectory
            };
            if (dialog.ShowDialog() != true) return;
            var fmt = System.IO.Path.GetExtension(dialog.FileName).Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                ? CaptureImageFormat.Jpeg
                : CaptureImageFormat.Png;
            MediaEngineBase.SaveBitmap(annotated, dialog.FileName, fmt);
            ToastService.Instance.ShowFormat("L.Saved", ToastKind.Success, dialog.FileName);
        }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
    }

    private void SaveEnhanced_Click(object sender, RoutedEventArgs e)
    {
        if (_currentEnhanced is null) return;
        try
        {
            string baseName = System.IO.Path.GetFileNameWithoutExtension(_sourceFileName);
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "plate";
            var dialog = new SaveFileDialog
            {
                Title = LanguageManager.Instance.Get("L.PlateSaveEnhanced"),
                Filter = "PNG (*.png)|*.png|JPEG (*.jpg)|*.jpg",
                FileName = $"{baseName}_plate_ai.png",
                InitialDirectory = AppPaths.DefaultCaptureDirectory
            };
            if (dialog.ShowDialog() != true) return;
            var fmt = System.IO.Path.GetExtension(dialog.FileName).Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                ? CaptureImageFormat.Jpeg
                : CaptureImageFormat.Png;
            MediaEngineBase.SaveBitmap(_currentEnhanced, dialog.FileName, fmt);
            ToastService.Instance.ShowFormat("L.Saved", ToastKind.Success, dialog.FileName);
        }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
    }

    private void CopyEnhanced_Click(object sender, RoutedEventArgs e)
    {
        if (_currentEnhanced is null) return;
        if (SafeClipboard.TrySetImage(_currentEnhanced))
            ToastService.Instance.ShowLocalized("L.CaptureCopied", ToastKind.Success);
        else
            ToastService.Instance.ShowLocalized("L.ClipboardBusy", ToastKind.Warning);
    }

    private void UpdateActionButtons()
    {
        SaveAnnotatedButton.IsEnabled = _detections.Count > 0;
        SavePlateButton.IsEnabled = _currentEnhanced is not null;
        CopyPlateButton.IsEnabled = _currentEnhanced is not null;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
