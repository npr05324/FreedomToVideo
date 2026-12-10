using System.Diagnostics;
using System.Globalization;
using System.Windows;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Services;

namespace FreedomToVideo.Views;

public enum TimelineAnalysisPromptOutcome
{
    Cancelled = 0,
    SkipAndOpen = 1,
    AnalyzeCompleted = 2
}

public partial class TimelineAnalysisPromptWindow : Window
{
    private readonly string _videoPath;
    private readonly long _durationMs;
    private readonly int _width;
    private readonly int _height;
    private readonly double _sourceFps;
    private readonly int _videoStreamOrdinal;
    private readonly bool _autoStart;
    private CancellationTokenSource? _cts;
    private bool _running;

    public TimelineAnalysisPromptWindow(
        string videoPath,
        string displayFileName,
        long durationMs,
        int width,
        int height,
        double sourceFps,
        int videoStreamOrdinal = 0,
        bool autoStart = false)
    {
        InitializeComponent();
        _videoPath = videoPath;
        _durationMs = durationMs;
        _width = width;
        _height = height;
        _sourceFps = sourceFps;
        _videoStreamOrdinal = videoStreamOrdinal;
        _autoStart = autoStart;

        ScanTimeEstimate estimate = AutoViolationScanService.EstimateScanDuration(durationMs);
        EstimatedTimeRange = AutoViolationScanService.FormatEstimatedRange(estimate);

        string durText = TimeSpan.FromMilliseconds(Math.Max(0, durationMs)).ToString(@"mm\:ss", CultureInfo.InvariantCulture);
        string resText = width > 0 && height > 0 ? $"{width}×{height}" : LanguageManager.Pick("해상도 확인 중", "Checking resolution");

        FileNameText.Text = LanguageManager.Pick($"파일: {displayFileName}", $"File: {displayFileName}");
        MediaInfoText.Text = LanguageManager.Pick(
            $"길이 {durText} · {resText} · 약 {estimate.EstimatedFrames:N0}프레임({estimate.SampleFps:0.#} fps) · {estimate.HardwareSummary}",
            $"Duration {durText} · {resText} · ~{estimate.EstimatedFrames:N0} frames ({estimate.SampleFps:0.#} fps) · {estimate.HardwareSummary}");
        EstimatedTimeText.Text = LanguageManager.Pick(
            $"예상 소요 시간: {EstimatedTimeRange}",
            $"Estimated time: {EstimatedTimeRange}");

        Loaded += async (_, _) =>
        {
            Services.ThemeService.ApplyWindowChrome(this);
            if (_autoStart) await StartAnalysisAsync();
        };
        Closing += (_, _) =>
        {
            if (_running) _cts?.Cancel();
        };
        Closed += (_, _) =>
        {
            _cts?.Dispose();
            _cts = null;
        };
    }

    public TimelineAnalysisPromptOutcome Outcome { get; private set; } = TimelineAnalysisPromptOutcome.Cancelled;
    public AutoViolationScanResult? ScanResult { get; private set; }
    public AudioLoudnessProfile? AudioProfile { get; private set; }
    public string EstimatedTimeRange { get; }

    private async void Analyze_Click(object sender, RoutedEventArgs e) => await StartAnalysisAsync();

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        Outcome = TimelineAnalysisPromptOutcome.SkipAndOpen;
        _cts?.Cancel();
        TryClose(true);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Outcome = TimelineAnalysisPromptOutcome.Cancelled;
        _cts?.Cancel();
        TryClose(false);
    }

    private void TryClose(bool dialogResult)
    {
        try { DialogResult = dialogResult; }
        catch (InvalidOperationException) { Close(); }
    }

    private async Task StartAnalysisAsync()
    {
        if (_running) return;
        _running = true;
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;

        AnalyzeButton.IsEnabled = false;
        AnalyzeButton.Visibility = Visibility.Collapsed;
        SkipButton.Content = LanguageManager.Instance.Get("L.AnalysisPromptSkipNow");
        SkipButton.SetValue(System.Windows.Automation.AutomationProperties.NameProperty, SkipButton.Content);
        ProgressPanel.Visibility = Visibility.Visible;
        StatusText.Text = LanguageManager.Instance.Get("L.AnalysisPromptPreparing");
        EtaText.Text = EstimatedTimeText.Text;

        var sw = Stopwatch.StartNew();
        try
        {
            Task<AudioLoudnessProfile?> audioTask = Task.Run<AudioLoudnessProfile?>(async () =>
            {
                try
                {
                    return await AudioLoudnessAnalyzer.AnalyzeAsync(_videoPath, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AppLog.Warn("Pre-open audio analysis failed: " + ex.Message);
                    return null;
                }
            }, ct);

            double lastReported = -1;
            var progress = new Progress<double>(p =>
            {
                if (ct.IsCancellationRequested || (p < 0.99 && p - lastReported < 0.01)) return;
                lastReported = p;
                AnalysisProgressBar.Value = Math.Clamp(p * 100.0, 0, 100);
                StatusText.Text = LanguageManager.Pick($"타임라인 AI 분석 중… {p * 100:0}%", $"Analyzing timeline with AI… {p * 100:0}%");
                if (p >= 0.04)
                {
                    double rem = sw.Elapsed.TotalSeconds * Math.Max(0, 1.0 - p) / p;
                    EtaText.Text = LanguageManager.Pick(
                        $"경과 {sw.Elapsed.TotalSeconds:0}초 · 남은 예상 약 {Math.Max(1, Math.Round(rem)):0}초",
                        $"Elapsed {sw.Elapsed.TotalSeconds:0}s · ~{Math.Max(1, Math.Round(rem)):0}s remaining");
                }
            });

            AutoViolationScanResult scan = await Task.Run(() => AutoViolationScanService.ScanAsync(
                _videoPath,
                _durationMs,
                _width,
                _height,
                new AutoViolationScanOptions
                {
                    VideoStreamOrdinal = _videoStreamOrdinal,
                    LoudEventsProvider = async token => (await audioTask.ConfigureAwait(false))?.Events ?? Array.Empty<LoudAudioEvent>(),
                    SourceFps = _sourceFps
                },
                progress,
                ct), ct).ConfigureAwait(true);

            if (ct.IsCancellationRequested || Outcome == TimelineAnalysisPromptOutcome.SkipAndOpen)
                return;

            try { AudioProfile = await audioTask.ConfigureAwait(true); }
            catch (OperationCanceledException) { /* ignore */ }
            catch { /* already logged */ }

            ScanResult = scan;
            Outcome = TimelineAnalysisPromptOutcome.AnalyzeCompleted;
            TryClose(true);
        }
        catch (OperationCanceledException)
        {
            // Skip_Click or Cancel_Click already set Outcome and closed the dialog.
        }
        catch (Exception ex)
        {
            AppLog.Error("Pre-open timeline analysis failed", ex);
            ToastService.Instance.ShowLocalized("L.AutoScanRecovery", ToastKind.Warning);
            Outcome = TimelineAnalysisPromptOutcome.SkipAndOpen;
            if (IsVisible) TryClose(true);
        }
        finally
        {
            _running = false;
        }
    }
}
