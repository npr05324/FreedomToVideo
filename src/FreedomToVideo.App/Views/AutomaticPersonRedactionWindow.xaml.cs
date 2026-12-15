using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Rectangle = System.Windows.Shapes.Rectangle;
using System.Windows.Threading;
using FreedomToVideo.Engines;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Services;
using Microsoft.Win32;

namespace FreedomToVideo.Views;

public partial class AutomaticPersonRedactionWindow : Window
{
    private readonly IReadOnlyList<RedactedChannelSource> _sources;
    private readonly long _durationMs;
    private readonly string _originalPath;
    private readonly bool _writeIntegrity;
    private readonly List<AutomaticPersonRedaction.ReviewMask> _masks = new();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly DispatcherTimer _seek = new() { Interval = TimeSpan.FromMilliseconds(130) };
    // Coalesces slider drags into at most one MediaElement seek per tick; a flood of seeks (especially backwards)
    // left the preview showing stale or out-of-order frames.
    private readonly DispatcherTimer _scrub = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private double? _pendingSeek;
    private CancellationTokenSource? _work;
    private string? _draft;
    private bool _stripAudio;
    private readonly (long Start, long End)? _selectedRange;
    private long _draftStartMs;
    private long _draftEndMs;
    private bool _playing;
    private bool _updatingTimeline;
    private bool _previewFailed;
    private bool _facesDetected;
    private double _frameSeconds = 1d / 25;
    private double? _rangeStart;
    private double? _rangeEnd;

    public string SavedPath { get; private set; } = string.Empty;
    internal Func<string?>? SelectOutputPath { get; init; }

    public AutomaticPersonRedactionWindow(IReadOnlyList<RedactedChannelSource> sources,
        long durationMs, string originalPath, bool writeIntegrity, (long Start, long End)? selectedRange = null)
    {
        InitializeComponent();
        _sources = sources;
        _durationMs = durationMs;
        _originalPath = originalPath;
        _writeIntegrity = writeIntegrity;
        _selectedRange = selectedRange;
        if (selectedRange is { } range)
        {
            SelectedRangeOnly.Content = LanguageManager.Pick($"선택 구간만 처리 ({range.Start / 1000d:0.000}–{range.End / 1000d:0.000}초)", $"Only the selected range ({range.Start / 1000d:0.000}–{range.End / 1000d:0.000}s)");
            SelectedRangeOnly.Visibility = Visibility.Visible;
        }
        ScopeText.Text = $"{LanguageManager.Instance.Get("L.AutoBlurScope")} · {string.Join(", ", sources.Select(s => s.Label))}";
        Loaded += (_, _) => ThemeService.ApplyWindowChrome(this);
        _clock.Tick += (_, _) =>
        {
            if (!_playing) return;
            _updatingTimeline = true;
            ReviewTimeline.Value = PreviewVideo.Position.TotalSeconds;
            _updatingTimeline = false;
            DrawCorrections();
        };
        _scrub.Tick += (_, _) =>
        {
            if (_pendingSeek is not double target) { _scrub.Stop(); return; }
            _pendingSeek = null;
            PreviewVideo.Position = TimeSpan.FromSeconds(target);
        };
        _seek.Tick += async (_, _) =>
        {
            _seek.Stop();
            if (_draft is null || !_previewFailed) return;
            string draft = _draft;
            double time = ReviewTimeline.Value;
            try
            {
                var bitmap = await MediaEngineBase.GrabFrameViaFfmpegAsync(draft, (long)(time * 1000), 0);
                if (_draft == draft && Math.Abs(time - ReviewTimeline.Value) < 0.001)
                    ReviewStill.Source = bitmap;
            }
            catch (Exception ex) { AppLog.Warn("Redaction preview frame: " + ex.Message); }
        };
    }

    private async void Find_Click(object sender, RoutedEventArgs e)
    {
        using var work = new CancellationTokenSource();
        _work = work;
        Find.IsEnabled = StripAudio.IsEnabled = SelectedRangeOnly.IsEnabled = BlurStrengthCombo.IsEnabled = false;
        var blurStrength = BlurStrengthCombo.SelectedValue is RedactionBlurStrength strength ? strength : RedactionBlurStrength.Standard;
        var range = SelectedRangeOnly.IsChecked == true ? _selectedRange : null;
        Progress.Value = 0;
        Progress.Visibility = Visibility.Visible;
        Status.Text = LanguageManager.Instance.Get("L.AutoBlurRunning");
        string draft = Path.Combine(AppPaths.CacheDirectory, $"face-review-{Guid.NewGuid():N}.mp4");
        _stripAudio = StripAudio.IsChecked == true;
        try
        {
            var progress = new Progress<double>(percent => Progress.Value = percent);
            var result = await AutomaticPersonRedaction.ExportAsync(_sources, _durationMs,
                draft, _stripAudio, progress, work.Token, range?.Start ?? 0, range?.End,
                keepUndetectedDraft: true, blurStrength: blurStrength);
            _facesDetected = result == AutomaticPersonRedaction.Outcome.Saved;
            Save.IsEnabled = _facesDetected;
            var metadata = await new FfprobeService().AnalyzeAsync(draft, work.Token);
            _draft = draft;
            _draftStartMs = range?.Start ?? 0;
            _draftEndMs = _draftStartMs + metadata.DurationMs;
            ReviewTimeline.Maximum = Math.Max(0.001, metadata.DurationMs / 1000d);
            var stream = metadata.VideoStreams.FirstOrDefault();
            if (stream is { Fps: > 0 }) _frameSeconds = 1 / stream.Fps;
            ReviewTimeline.SmallChange = _frameSeconds;
            if (stream is { Width: > 0, Height: > 0 })
            {
                ReviewStage.Width = stream.Width;
                ReviewStage.Height = stream.Height;
            }
            ReviewPanel.Visibility = Save.Visibility = Visibility.Visible;
            Find.Visibility = Visibility.Collapsed;
            PreviewVideo.Source = new Uri(draft);
            PreviewVideo.Play();
            PreviewVideo.Pause();
            Status.Text = _facesDetected
                ? LanguageManager.Pick("가림 결과를 확인하세요. 빠진 영역이 있으면 시작과 끝을 지정하고 추가할 수 있습니다.", "Review the masking. If something was missed, set a start and end and add an area.")
                : LanguageManager.Pick("자동으로 찾은 얼굴이 없습니다. 가림 영역을 추가한 뒤 저장할 수 있습니다.", "No faces were found automatically. Add masked areas, then save.");
            UpdateRange();
            ReviewTimeline.Focus();
        }
        catch (OperationCanceledException) { Status.Text = LanguageManager.Instance.Get("L.AutoBlurCanceled"); }
        catch (Exception ex) { ShowError(ex); }
        finally
        {
            if (_draft is null) DeleteDraft(draft);
            _work = null;
            Find.IsEnabled = StripAudio.IsEnabled = SelectedRangeOnly.IsEnabled = BlurStrengthCombo.IsEnabled = _draft is null;
            Progress.Visibility = Visibility.Collapsed;
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is null || _work is not null || (!_facesDetected && _masks.Count == 0)) return;
        Pause();
        string? outputPath = SelectOutputPath is null ? ChooseOutputPath() : SelectOutputPath();
        if (string.IsNullOrWhiteSpace(outputPath)) return;

        using var work = new CancellationTokenSource();
        _work = work;
        Save.IsEnabled = ReviewPanel.IsEnabled = false;
        Progress.IsIndeterminate = true;
        Progress.Visibility = Visibility.Visible;
        Status.Text = LanguageManager.Pick("검토한 영상 저장 중…", "Saving the reviewed video…");
        try
        {
            AppPaths.EnsureNotOverwritingSource(outputPath,
                _sources.Select(source => source.SourcePath).Append(_originalPath).ToArray());
            await AutomaticPersonRedaction.PublishReviewedAsync(_draft, outputPath, _masks.ToArray(), work.Token);
            SavedPath = outputPath;
            Status.Text = LanguageManager.Instance.Get("L.AutoBlurSaved");
            Save.Visibility = Visibility.Collapsed;
            if (_writeIntegrity)
            {
                try
                {
                    await IntegritySidecarService.WriteSidecarAsync(new IntegritySidecarRequest
                    {
                        ExportPath = SavedPath,
                        Method = "Automatic face redaction (reviewed)",
                        StartMs = _draftStartMs,
                        EndMs = _draftEndMs > _draftStartMs ? _draftEndMs : null,
                        Sources = _sources.Select(s => new IntegritySourceEntry(s.Label, s.SourcePath, s.OffsetMs)).ToArray(),
                        Regions = _masks.Select(m => new RedactionRegion
                        {
                            PixelBox = m.Box,
                            Label = $"Review {m.StartSeconds:0.###}–{m.EndSeconds:0.###} s",
                            Style = RedactionStyle.SolidMask
                        }).ToArray(),
                        StripAudio = _stripAudio,
                        MaskDirectoryPaths = true
                    }, work.Token);
                }
                catch (Exception ex)
                {
                    AppLog.Warn("Automatic redaction integrity report: " + ex.Message);
                    Status.Text += Environment.NewLine + LanguageManager.Instance.Get("L.AutoBlurSidecar");
                }
            }
        }
        catch (OperationCanceledException) { Status.Text = LanguageManager.Instance.Get("L.AutoBlurCanceled"); }
        catch (Exception ex) { ShowError(ex); }
        finally
        {
            _work = null;
            Progress.IsIndeterminate = false;
            Progress.Visibility = Visibility.Collapsed;
            ReviewPanel.IsEnabled = SavedPath.Length == 0;
            Save.IsEnabled = ReviewPanel.IsEnabled && (_facesDetected || _masks.Count > 0);
            if (SavedPath.Length > 0)
            {
                Review.Visibility = Visibility.Visible;
                Cancel.SetResourceReference(ContentProperty, "L.Close");
                Review.Focus();
            }
        }
    }

    private string? ChooseOutputPath()
    {
        var dialog = new SaveFileDialog
        {
            Title = Title,
            Filter = "MP4 (*.mp4)|*.mp4",
            FileName = $"{Path.GetFileNameWithoutExtension(_originalPath)}_faces_blurred.mp4",
            InitialDirectory = Path.GetDirectoryName(_originalPath)
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private void PreviewOpened(object sender, RoutedEventArgs e)
    {
        if (!_playing) PreviewVideo.Pause();
    }

    private void PreviewEnded(object sender, RoutedEventArgs e) => Pause();

    private void PreviewFailed(object sender, ExceptionRoutedEventArgs e)
    {
        Pause();
        _previewFailed = true;
        TogglePlayback.IsEnabled = false;
        ReviewStill.Visibility = Visibility.Visible;
        _seek.Start();
    }

    private void ReviewTimelineChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_draft is null || _updatingTimeline) return;
        if (_previewFailed)
        {
            _seek.Stop();
            _seek.Start();
        }
        else if (_playing)
        {
            PreviewVideo.Position = TimeSpan.FromSeconds(e.NewValue);
        }
        else
        {
            // First move seeks at once; further moves within the tick collapse to the latest position.
            if (!_scrub.IsEnabled) { PreviewVideo.Position = TimeSpan.FromSeconds(e.NewValue); _scrub.Start(); }
            else _pendingSeek = e.NewValue;
        }
        DrawCorrections();
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_playing) { Pause(); return; }
        if (ReviewTimeline.Value >= ReviewTimeline.Maximum) ReviewTimeline.Value = 0;
        FlushPendingSeek();
        PreviewVideo.Play();
        _playing = true;
        TogglePlayback.Content = LanguageManager.Pick("일시정지", "Pause");
        _clock.Start();
    }

    private void FlushPendingSeek()
    {
        _scrub.Stop();
        if (_pendingSeek is double target) PreviewVideo.Position = TimeSpan.FromSeconds(target);
        _pendingSeek = null;
    }

    private void Pause()
    {
        bool wasPlaying = _playing;
        _playing = false;
        _clock.Stop();
        PreviewVideo.Pause();
        if (wasPlaying && !_previewFailed)
        {
            _updatingTimeline = true;
            ReviewTimeline.Value = Math.Min(PreviewVideo.Position.TotalSeconds, ReviewTimeline.Maximum);
            _updatingTimeline = false;
            DrawCorrections();
        }
        TogglePlayback.Content = LanguageManager.Pick("재생", "Play");
    }

    private void PreviousFrame_Click(object sender, RoutedEventArgs e) => Step(-1);
    private void NextFrame_Click(object sender, RoutedEventArgs e) => Step(1);

    private void Step(int frames)
    {
        Pause();
        ReviewTimeline.Value = Math.Clamp(ReviewTimeline.Value + frames * _frameSeconds, 0, ReviewTimeline.Maximum);
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        _rangeStart = ReviewTimeline.Value;
        if (_rangeEnd <= _rangeStart) _rangeEnd = null;
        UpdateRange();
    }

    private void End_Click(object sender, RoutedEventArgs e)
    {
        if (_rangeStart is double start && ReviewTimeline.Value <= start)
        {
            Status.Text = LanguageManager.Pick("끝점은 시작점 뒤에서 지정하세요.", "Set the end after the start.");
            return;
        }
        _rangeEnd = ReviewTimeline.Value;
        UpdateRange();
    }

    private void UpdateRange() => ReviewRange.Text =
        $"추가 가림 구간 · {(_rangeStart?.ToString("0.000") ?? LanguageManager.Pick("시작 미지정", "start not set"))} ~ {(_rangeEnd?.ToString("0.000") ?? LanguageManager.Pick("끝 미지정", "end not set"))}";

    private async void AddCorrection_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is null || _work is not null) return;
        if (_rangeStart is not double start || _rangeEnd is not double end || end <= start)
        {
            Status.Text = LanguageManager.Pick("가릴 구간의 시작과 끝을 지정하세요.", "Set the start and end of the range to mask.");
            return;
        }

        Pause();
        using var work = new CancellationTokenSource();
        _work = work;
        AddCorrection.IsEnabled = Save.IsEnabled = false;
        try
        {
            // Use the current review frame if it falls inside the correction range.
            double position = ReviewTimeline.Value >= start && ReviewTimeline.Value < end
                ? ReviewTimeline.Value : start;
            var frame = await MediaEngineBase.GrabFrameViaFfmpegAsync(_draft, (long)(position * 1000), 0, work.Token);
            if (frame is null) throw new InvalidDataException(LanguageManager.Pick("검토 프레임을 열 수 없습니다.", "Couldn't open the review frame."));
            var window = new RedactionExportWindow(frame, RedactionExportKind.SelectRegions, "", "");
            if (WindowHelper.ShowDialogSafe(window, this) != true) return;
            foreach (var region in window.Regions)
            {
                _masks.Add(new AutomaticPersonRedaction.ReviewMask(region.PixelBox, start, end));
                Corrections.Items.Add(LanguageManager.Pick($"{start:0.000}–{end:0.000}초 · {region.PixelBox.X}, {region.PixelBox.Y} · {region.PixelBox.Width}×{region.PixelBox.Height}", $"{start:0.000}–{end:0.000}s · {region.PixelBox.X}, {region.PixelBox.Y} · {region.PixelBox.Width}×{region.PixelBox.Height}"));
            }
            Corrections.SelectedIndex = Corrections.Items.Count - 1;
            DrawCorrections();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowError(ex); }
        finally
        {
            _work = null;
            AddCorrection.IsEnabled = true;
            Save.IsEnabled = _facesDetected || _masks.Count > 0;
            AddCorrection.Focus();
        }
    }

    private void DrawCorrections()
    {
        MaskOverlay.Children.Clear();
        double position = ReviewTimeline.Value;
        foreach (var mask in _masks)
        {
            if (position < mask.StartSeconds || position > mask.EndSeconds) continue;
            var shape = new Rectangle { Width = mask.Box.Width, Height = mask.Box.Height, Fill = Brushes.Black };
            System.Windows.Controls.Canvas.SetLeft(shape, mask.Box.X);
            System.Windows.Controls.Canvas.SetTop(shape, mask.Box.Y);
            MaskOverlay.Children.Add(shape);
        }
    }

    private void RemoveCorrection_Click(object sender, RoutedEventArgs e)
    {
        int index = Corrections.SelectedIndex;
        if (index < 0) return;
        _masks.RemoveAt(index);
        Save.IsEnabled = _facesDetected || _masks.Count > 0;
        Corrections.Items.RemoveAt(index);
        Corrections.SelectedIndex = Math.Min(index, Corrections.Items.Count - 1);
        DrawCorrections();
    }

    private void Review_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_draft is null || _work is not null || !ReviewPanel.IsEnabled
            || Keyboard.Modifiers != ModifierKeys.None || Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase)
            return;
        switch (e.Key)
        {
            case Key.E: Step(-1); break;
            case Key.F: Step(1); break;
            case Key.A: Start_Click(sender, e); break;
            case Key.B: End_Click(sender, e); break;
            case Key.Space when ReviewTimeline.IsKeyboardFocusWithin && !_previewFailed:
                Play_Click(sender, e);
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void Corrections_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Corrections.SelectedIndex >= 0)
        {
            Pause();
            ReviewTimeline.Value = _masks[Corrections.SelectedIndex].StartSeconds;
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Delete) return;
        RemoveCorrection_Click(sender, e);
        e.Handled = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_work is not null)
        {
            _work.Cancel();
            e.Cancel = true;
        }
        base.OnClosing(e);
        if (e.Cancel) return;
        _clock.Stop();
        _seek.Stop();
        _scrub.Stop();
        PreviewVideo.Close();
        if (_draft is not null) DeleteDraft(_draft);
        _draft = null;
    }

    private static void DeleteDraft(string path)
    {
        try { File.Delete(path); }
        catch (IOException ex) { AppLog.Warn("Could not remove review preview: " + ex.Message); }
    }

    private void ShowError(Exception ex)
    {
        AppLog.Error("Automatic face redaction failed", ex);
        Status.Text = LanguageManager.Instance.Format("L.Failed", ex.Message);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
    private void Review_Click(object sender, RoutedEventArgs e)
    {
        if (_work is null) DialogResult = true;
    }
}
