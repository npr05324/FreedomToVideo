using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using FreedomToVideo.Engines;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;
using Microsoft.Win32;

namespace FreedomToVideo.Views;

public enum RedactionExportKind
{
    ImageCapture,
    SegmentVideo,
    SelectRegions
}

public sealed record RedactedChannelSource(
    string SourcePath,
    long OffsetMs,
    int? StreamOrdinal,
    string Label,
    ColorAdjustments? Color = null);

public partial class RedactionExportWindow : Window
{
    private readonly BitmapSource _sourceFrame;
    private readonly RedactionExportKind _kind;
    private readonly string _suggestedName;
    private readonly string _initialDir;
    private readonly CaptureImageFormat _imageFormat;
    private readonly string? _infoBarText;
    private readonly string? _sourceVideoPath;
    private readonly long _startMs;
    private readonly long _endMs;
    private readonly IReadOnlyList<RedactedChannelSource>? _multiChannels;
    private readonly bool _writeIntegrityFile;
    private readonly DateTime? _fileStartKst;

    private readonly List<RedactionRegion> _regions = new();
    private CancellationTokenSource? _workCts;
    private bool _dragging;
    private Point _dragStart;
    private Rectangle? _previewRect;

    private readonly RedactedChannelSource? _singleChannel;

    public bool ExportSucceeded { get; private set; }
    public string SavedOutputPath { get; private set; } = string.Empty;

    public RedactionExportWindow(
        BitmapSource sourceFrame,
        RedactionExportKind kind,
        string suggestedBaseName,
        string initialDir,
        CaptureImageFormat imageFormat = CaptureImageFormat.Png,
        string? infoBarText = null,
        string? sourceVideoPath = null,
        long startMs = 0,
        long endMs = 0,
        IReadOnlyList<RedactedChannelSource>? multiChannels = null,
        bool writeIntegrityFile = true,
        IReadOnlyList<RedactionRegion>? initialRegions = null,
        DateTime? fileStartKst = null,
        RedactedChannelSource? singleChannel = null)
    {
        InitializeComponent();
        _sourceFrame = sourceFrame;
        _kind = kind;
        _suggestedName = suggestedBaseName;
        _initialDir = initialDir;
        _imageFormat = imageFormat;
        _infoBarText = infoBarText;
        _sourceVideoPath = sourceVideoPath;
        _startMs = Math.Max(0, startMs);
        _endMs = Math.Max(_startMs + 500, endMs);
        _multiChannels = multiChannels;
        _writeIntegrityFile = writeIntegrityFile;
        _fileStartKst = fileStartKst;
        _singleChannel = singleChannel;

        if (initialRegions is { Count: > 0 })
            _regions.AddRange(initialRegions);

        PreviewImage.Source = _sourceFrame;
        StageGrid.Width = _sourceFrame.PixelWidth;
        StageGrid.Height = _sourceFrame.PixelHeight;
        OverlayCanvas.Width = _sourceFrame.PixelWidth;
        OverlayCanvas.Height = _sourceFrame.PixelHeight;

        if (_kind == RedactionExportKind.SelectRegions)
        {
            HeaderTitleText.Text = LanguageManager.Pick("추가로 가릴 영역 지정", "Mark more areas to mask");
            ChkTrackMotion.Visibility = Visibility.Collapsed;
            ChkStripAudio.Visibility = Visibility.Collapsed;
            StyleCombo.Visibility = Visibility.Collapsed;
            BlurStrengthPanel.Visibility = Visibility.Collapsed;
            ExportPrimaryButton.Content = LanguageManager.Pick("영역 적용", "Apply areas");
        }
        else if (_kind == RedactionExportKind.ImageCapture)
        {
            HeaderTitleText.Text = LanguageManager.Pick("사진 개인정보 가리기", "Mask private details in a still image");
            ChkTrackMotion.Visibility = Visibility.Collapsed;
            ChkStripAudio.Visibility = Visibility.Collapsed;
            ExportPrimaryButton.Content = LanguageManager.Pick($"사진 저장 ({_imageFormat.ToDisplayName()})", $"Save image ({_imageFormat.ToDisplayName()})");
        }
        else
        {
            HeaderTitleText.Text = LanguageManager.Pick("영상 구간 개인정보 가리기", "Mask private details in a video segment");
            ChkTrackMotion.Visibility = Visibility.Visible;
            ChkStripAudio.Visibility = Visibility.Visible;
            ExportPrimaryButton.Content = _multiChannels is { Count: > 1 }
                ? LanguageManager.Pick($"분할 영상({_multiChannels.Count}채널) 저장", $"Save split view ({_multiChannels.Count} channels)")
                : LanguageManager.Pick("영상 구간 저장", "Save segment");
        }

        Loaded += (_, _) =>
        {
            ThemeService.ApplyWindowChrome(this);
            StageGrid.LostMouseCapture += StageGrid_LostMouseCapture;
            RefreshUi();
        };
        Closed += (_, _) =>
        {
            StageGrid.LostMouseCapture -= StageGrid_LostMouseCapture;
            _workCts?.Cancel();
            _workCts?.Dispose();
            PreviewImage.Source = null;
        };
    }

    public IReadOnlyList<RedactionRegion> Regions => _regions;

    private RedactionBlurStrength SelectedBlurStrength =>
        BlurStrengthCombo.SelectedValue is RedactionBlurStrength strength ? strength : RedactionBlurStrength.Standard;

    private RedactionStyle GetSelectedStyle()
    {
        if (_kind == RedactionExportKind.SelectRegions) return RedactionStyle.SolidMask;
        if (StyleCombo.SelectedItem is ComboBoxItem { Tag: string tag } &&
            Enum.TryParse<RedactionStyle>(tag, out RedactionStyle parsed))
            return parsed;
        return RedactionStyle.IrreversibleBlur;
    }

    private CancellationToken ResetToken()
    {
        _workCts?.Cancel();
        _workCts?.Dispose();
        _workCts = new CancellationTokenSource();
        return _workCts.Token;
    }

    private void SetOperationBusy(bool busy, string? statusText = null)
    {
        AutoDetectButton.IsEnabled = !busy;
        AddRegionButton.IsEnabled = !busy;
        RegionsList.IsEnabled = !busy;
        ExportPrimaryButton.IsEnabled = !busy;
        StyleCombo.IsEnabled = !busy;
        BlurStrengthCombo.IsEnabled = !busy && GetSelectedStyle() is RedactionStyle.IrreversibleBlur or RedactionStyle.Blur;
        ChkTrackMotion.IsEnabled = !busy;
        BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy && !string.IsNullOrEmpty(statusText))
            BusyTextBlock.Text = statusText;
    }

    private async void AutoDetect_Click(object sender, RoutedEventArgs e)
    {
        SetOperationBusy(true, LanguageManager.Pick("가릴 대상 찾는 중…", "Finding things to mask…"));
        try
        {
            CancellationToken ct = ResetToken();
            RedactionStyle style = GetSelectedStyle();
            IReadOnlyList<RedactionRegion> found = await PrivacyRedactionService.DetectAutoRegionsAsync(
                _sourceFrame,
                includePlates: ChkAutoPlates.IsChecked == true,
                includeFaces: ChkAutoFaces.IsChecked == true,
                includePedestrians: ChkAutoPedestrians.IsChecked == true,
                defaultStyle: style,
                ct: ct).ConfigureAwait(true);

            bool track = ChkTrackMotion.IsChecked == true && _kind == RedactionExportKind.SegmentVideo;
            foreach (RedactionRegion r in found)
            {
                r.Index = _regions.Count + 1;
                r.Style = style;
                r.BlurStrength = SelectedBlurStrength;
                r.TrackMotion = track;
                _regions.Add(r);
            }
            RefreshUi();
            ToastService.Instance.Show(
                found.Count > 0 ? LanguageManager.Pick($"AI가 비식별 후보 {found.Count}개를 추가했습니다.", $"AI added {found.Count} area(s) to mask.") : LanguageManager.Pick("자동 탐지된 후보가 없습니다. 마우스로 직접 드래그해 주세요.", "Nothing was detected. Drag with the mouse to add areas."),
                found.Count > 0 ? ToastKind.Success : ToastKind.Info);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
        finally
        {
            SetOperationBusy(false);
        }
    }

    private void RemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        if (RegionsList.SelectedItem is not RedactionRegion selected) return;
        _regions.Remove(selected);
        ReindexRegions();
        RefreshUi();
    }

    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        _regions.Clear();
        RefreshUi();
    }

    private void StyleCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RedactionStyle style = GetSelectedStyle();
        foreach (RedactionRegion r in _regions) r.Style = style;
        BlurStrengthCombo.IsEnabled = style is RedactionStyle.IrreversibleBlur or RedactionStyle.Blur;
        RefreshUi();
    }

    private void BlurStrength_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        foreach (RedactionRegion region in _regions)
            region.BlurStrength = SelectedBlurStrength;
        PreviewImage.Source = PrivacyRedactionService.RenderRedactedImage(_sourceFrame, _regions);
    }

    private void TrackMotion_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        bool track = ChkTrackMotion.IsChecked == true;
        foreach (RedactionRegion r in _regions) r.TrackMotion = track;
        RefreshUi();
    }

    private void StageGrid_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(StageGrid);
        _dragging = true;
        StageGrid.CaptureMouse();
        _previewRect = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
            StrokeThickness = Math.Clamp(_sourceFrame.PixelWidth / 400.0, 2, 5),
            StrokeDashArray = new DoubleCollection { 4, 2 }
        };
        Canvas.SetLeft(_previewRect, _dragStart.X);
        Canvas.SetTop(_previewRect, _dragStart.Y);
        OverlayCanvas.Children.Add(_previewRect);
    }

    private void StageGrid_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || _previewRect is null) return;
        Point cur = e.GetPosition(StageGrid);
        double sx = Math.Clamp(_dragStart.X, 0, _sourceFrame.PixelWidth);
        double sy = Math.Clamp(_dragStart.Y, 0, _sourceFrame.PixelHeight);
        double ex = Math.Clamp(cur.X, 0, _sourceFrame.PixelWidth);
        double ey = Math.Clamp(cur.Y, 0, _sourceFrame.PixelHeight);
        double x0 = Math.Min(sx, ex);
        double y0 = Math.Min(sy, ey);
        double w = Math.Max(1, Math.Abs(ex - sx));
        double h = Math.Max(1, Math.Abs(ey - sy));
        Canvas.SetLeft(_previewRect, x0);
        Canvas.SetTop(_previewRect, y0);
        _previewRect.Width = w;
        _previewRect.Height = h;
    }

    private void StageGrid_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        if (_previewRect is not null)
        {
            OverlayCanvas.Children.Remove(_previewRect);
            _previewRect = null;
        }
    }

    private void StageGrid_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        if (StageGrid.IsMouseCaptured) StageGrid.ReleaseMouseCapture();
        Point end = e.GetPosition(StageGrid);
        Rectangle? dragPreview = _previewRect;
        _previewRect = null;

        double sx = Math.Clamp(_dragStart.X, 0, _sourceFrame.PixelWidth);
        double sy = Math.Clamp(_dragStart.Y, 0, _sourceFrame.PixelHeight);
        double ex = Math.Clamp(end.X, 0, _sourceFrame.PixelWidth);
        double ey = Math.Clamp(end.Y, 0, _sourceFrame.PixelHeight);

        if (Math.Sqrt((ex - sx) * (ex - sx) + (ey - sy) * (ey - sy)) < 8)
        {
            if (dragPreview is not null)
                OverlayCanvas.Children.Remove(dragPreview);
            return;
        }

        int x0 = Math.Clamp((int)Math.Floor(Math.Min(sx, ex)), 0, Math.Max(0, _sourceFrame.PixelWidth - 4));
        int y0 = Math.Clamp((int)Math.Floor(Math.Min(sy, ey)), 0, Math.Max(0, _sourceFrame.PixelHeight - 4));
        int x1 = Math.Clamp((int)Math.Ceiling(Math.Max(sx, ex)), x0 + 4, _sourceFrame.PixelWidth);
        int y1 = Math.Clamp((int)Math.Ceiling(Math.Max(sy, ey)), y0 + 4, _sourceFrame.PixelHeight);
        AddRegion(new Int32Rect(x0, y0, x1 - x0, y1 - y0));
    }

    private void AddRegion_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(RegionX.Text, out int x) || !int.TryParse(RegionY.Text, out int y)
            || !int.TryParse(RegionWidth.Text, out int width) || !int.TryParse(RegionHeight.Text, out int height)
            || x < 0 || y < 0 || width <= 0 || height <= 0
            || (long)x + width > _sourceFrame.PixelWidth || (long)y + height > _sourceFrame.PixelHeight)
        {
            ToastService.Instance.Show(LanguageManager.Pick($"영상 범위 안의 영역을 입력하세요 ({_sourceFrame.PixelWidth}×{_sourceFrame.PixelHeight}px).", $"Enter an area inside the frame ({_sourceFrame.PixelWidth}×{_sourceFrame.PixelHeight}px)."), ToastKind.Warning);
            RegionX.Focus();
            return;
        }
        AddRegion(new Int32Rect(x, y, width, height));
        RegionsList.Focus();
    }

    private void RegionsList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete) return;
        int index = RegionsList.SelectedIndex;
        if (index < 0) return;
        RemoveSelected_Click(sender, e);
        RegionsList.SelectedIndex = Math.Min(index, _regions.Count - 1);
        e.Handled = true;
    }

    private void AddRegion(Int32Rect box)
    {
        var region = new RedactionRegion
        {
            Index = _regions.Count + 1,
            PixelBox = box,
            Label = LanguageManager.Pick("사용자 지정 영역", "Custom area"),
            Style = GetSelectedStyle(),
            BlurStrength = SelectedBlurStrength,
            TrackMotion = ChkTrackMotion.IsChecked == true && _kind == RedactionExportKind.SegmentVideo
        };
        _regions.Add(region);
        RefreshUi();
        RegionsList.SelectedItem = region;
    }

    private void ReindexRegions()
    {
        for (int i = 0; i < _regions.Count; i++)
            _regions[i].Index = i + 1;
    }

    private void RefreshUi()
    {
        if (_kind != RedactionExportKind.SelectRegions)
        {
            string scope = _multiChannels is { Count: > 1 }
                ? LanguageManager.Pick($"전체 채널 격자 ({_multiChannels.Count}채널)", $"All channels in a grid ({_multiChannels.Count})")
                : _singleChannel?.Label is { } label && label.StartsWith("CH ", StringComparison.Ordinal)
                    ? LanguageManager.Pick($"{label}만", $"{label} only") : LanguageManager.Pick("현재 영상", "Current video");
            string time = _kind == RedactionExportKind.SegmentVideo
                ? LanguageManager.Pick($"{_startMs / 1000d:0.000}–{_endMs / 1000d:0.000}초", $"{_startMs / 1000d:0.000}–{_endMs / 1000d:0.000}s") : LanguageManager.Pick($"{_startMs / 1000d:0.000}초", $"{_startMs / 1000d:0.000}s");
            string masking = _regions.Count == 0 ? LanguageManager.Pick("가림 없음", "no masking") : LanguageManager.Pick($"가림 영역 {_regions.Count}개", $"{_regions.Count} masked area(s)");
            HeaderSubText.Text = $"{scope} · {time} · {masking}";
        }
        RegionsList.ItemsSource = null;
        RegionsList.ItemsSource = _regions;
        OverlayCanvas.Children.Clear();
        double stroke = Math.Clamp(_sourceFrame.PixelWidth / 420.0, 2, 5);
        foreach (RedactionRegion r in _regions)
        {
            var rect = new Rectangle
            {
                Width = r.PixelBox.Width,
                Height = r.PixelBox.Height,
                Stroke = new SolidColorBrush(r.IsAutoDetected ? Color.FromRgb(0xF5, 0x9E, 0x0B) : Color.FromRgb(0xEF, 0x44, 0x44)),
                StrokeThickness = stroke
            };
            Canvas.SetLeft(rect, r.PixelBox.X);
            Canvas.SetTop(rect, r.PixelBox.Y);
            OverlayCanvas.Children.Add(rect);
        }
        PreviewImage.Source = PrivacyRedactionService.RenderRedactedImage(_sourceFrame, _regions);
    }

    private void CancelWork_Click(object sender, RoutedEventArgs e) => _workCts?.Cancel();

    private void CancelClose_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private async void ExportPrimary_Click(object sender, RoutedEventArgs e)
    {
        if (_kind == RedactionExportKind.SelectRegions)
        {
            if (_regions.Count > 0) DialogResult = true;
        }
        else if (_kind == RedactionExportKind.ImageCapture)
        {
            await SaveImageAsync().ConfigureAwait(true);
        }
        else
        {
            await SaveSegmentVideoAsync().ConfigureAwait(true);
        }
    }

    private async Task SaveImageAsync()
    {
        try
        {
            Directory.CreateDirectory(_initialDir);
            string ext = _imageFormat.ToExtension();
            var dialog = new SaveFileDialog
            {
                Filter = "PNG (*.png)|*.png|JPEG (*.jpg)|*.jpg|BMP (*.bmp)|*.bmp",
                FileName = $"{_suggestedName}_redacted{ext}",
                InitialDirectory = _initialDir
            };
            if (dialog.ShowDialog() != true) return;

            BitmapSource redacted = PrivacyRedactionService.RenderRedactedImage(_sourceFrame, _regions);
            BitmapSource finalBmp = string.IsNullOrWhiteSpace(_infoBarText)
                ? redacted
                : MediaEngineBase.StampInfoBarOnBitmap(redacted, _infoBarText);

            CaptureImageFormat chosenFmt = CaptureFormatExtensions.FromExtension(System.IO.Path.GetExtension(dialog.FileName));
            MediaEngineBase.SaveBitmap(finalBmp, dialog.FileName, chosenFmt);

            if (_writeIntegrityFile && ((_multiChannels is { Count: > 1 }) || (!string.IsNullOrWhiteSpace(_sourceVideoPath) && File.Exists(_sourceVideoPath))))
            {
                CancellationToken ct = ResetToken();
                await WriteRedactedIntegritySidecarAsync(_sourceVideoPath ?? _multiChannels![0].SourcePath, dialog.FileName, isVideo: false, stripAudio: false, ct).ConfigureAwait(true);
            }

            SavedOutputPath = dialog.FileName;
            ExportSucceeded = true;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
    }

    private async Task SaveSegmentVideoAsync()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "MP4 (*.mp4)|*.mp4",
            FileName = $"{_suggestedName}_redacted.mp4",
            InitialDirectory = Directory.Exists(_initialDir) ? _initialDir : AppPaths.DefaultCaptureDirectory
        };
        if (dialog.ShowDialog() != true) return;

        SetOperationBusy(true, _regions.Any(r => r.TrackMotion)
            ? LanguageManager.Pick("움직임 추적 + AI 복원 불가 블러 인코딩 중...", "Tracking motion and encoding an unrecoverable blur…")
            : LanguageManager.Pick("비가역 블러 A-B 구간 인코딩 중...", "Encoding the A–B segment with an irreversible blur…"));

        try
        {
            CancellationToken ct = ResetToken();
            bool stripAudio = ChkStripAudio.IsChecked == true;
            FfmpegRunner.Result res;
            if (_multiChannels is { Count: > 1 })
            {
                res = await MultiChannelHelper.ExportMultiChannelGridVideoAsync(
                    _multiChannels,
                    _startMs,
                    _endMs,
                    _regions,
                    dialog.FileName,
                    ct,
                    previewGridWidth: _sourceFrame.PixelWidth,
                    previewGridHeight: _sourceFrame.PixelHeight,
                    stripAudio: stripAudio).ConfigureAwait(true);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(_sourceVideoPath))
                    throw new InvalidOperationException(LanguageManager.Pick("원본 영상 경로가 없습니다.", "The source video path is missing."));

                res = await PrivacyRedactionService.ExportRedactedVideoAsync(
                    _sourceVideoPath, _startMs, _endMs, _regions, dialog.FileName, ct, stripAudio,
                    _singleChannel?.StreamOrdinal ?? 0, _singleChannel?.Color).ConfigureAwait(true);
            }

            if (!res.Success)
                throw new InvalidOperationException(res.Message);

            if (_writeIntegrityFile && ((_multiChannels is { Count: > 1 }) || (!string.IsNullOrWhiteSpace(_sourceVideoPath) && File.Exists(_sourceVideoPath))))
            {
                await WriteRedactedIntegritySidecarAsync(_sourceVideoPath ?? _multiChannels![0].SourcePath, dialog.FileName, isVideo: true, stripAudio: stripAudio, ct).ConfigureAwait(true);
            }

            SavedOutputPath = dialog.FileName;
            ExportSucceeded = true;
            DialogResult = true;
            Close();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ToastService.Instance.ShowFormat("L.Failed", ToastKind.Error, ex.Message);
        }
        finally
        {
            SetOperationBusy(false);
        }
    }

    private async Task WriteRedactedIntegritySidecarAsync(string sourcePath, string exportPath, bool isVideo, bool stripAudio, CancellationToken ct)
    {
        try
        {
            var sources = new List<IntegritySourceEntry>();
            if (_multiChannels is { Count: > 1 })
            {
                for (int i = 0; i < _multiChannels.Count; i++)
                    sources.Add(new IntegritySourceEntry(_multiChannels[i].Label, _multiChannels[i].SourcePath, _multiChannels[i].OffsetMs));
            }
            else if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                sources.Add(new IntegritySourceEntry("원본 파일", sourcePath, 0));
            }

            string method = isVideo
                ? (_multiChannels is { Count: > 1 } ? $"다채널({_multiChannels.Count}ch) 비가역 비식별 MP4 반출" : "비가역 비식별 MP4 구간 반출")
                : "비가역 비식별 프레임 캡처";

            await IntegritySidecarService.WriteSidecarAsync(new IntegritySidecarRequest
            {
                ExportPath = exportPath,
                Method = method,
                Sources = sources,
                StartMs = _startMs,
                EndMs = isVideo ? _endMs : null,
                FileStartKst = _fileStartKst,
                Regions = _regions,
                StripAudio = stripAudio
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn("Redacted sidecar write failed: " + ex.Message);
        }
    }
}
