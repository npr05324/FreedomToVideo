using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.Engines;
using FreedomToVideo.Forensics;
using FreedomToVideo.Services;
using FreedomToVideo.ViewModels;
using FreedomToVideo.Views;

namespace AutoScanRunner;

/// <summary>
/// --readme-shots &lt;outDir&gt;: captures privacy-clean README screenshots using public demo clips
/// with VLC WriteableBitmap rendering so actual video frames, thumbnails, waveform, and AI
/// overlays appear cleanly without D3D11 airspace blackness.
/// </summary>
internal static class ReadmeScreenshots
{
    public static int Run(string outDir)
    {
        string targetDir = Path.GetFullPath(outDir);
        Directory.CreateDirectory(targetDir);
        string roadDemoPath = Path.GetFullPath(Path.Combine(".scratch", "readme-capture", "FreedomToVideo-road-demo.mp4"));
        string plateDemoPath = Path.GetFullPath(Path.Combine(".scratch", "readme-capture", "FreedomToVideo-plate-demo.mp4"));
        if (!File.Exists(roadDemoPath) || !File.Exists(plateDemoPath))
        {
            Console.Error.WriteLine("Missing demo videos under .scratch/readme-capture/.");
            return 2;
        }

        Application application = AppSnapshot.CreateTestApplication();
        LanguageManager.Instance.Initialize(AppLanguage.Korean);
        var frame = new System.Windows.Threading.DispatcherFrame();
        int exit = 1;

        application.Dispatcher.BeginInvoke(async () =>
        {
            string settingsPath = Path.Combine(Path.GetTempPath(), $"ftv-readme-{Guid.NewGuid():N}.json");
            MainWindow? main = null;
            try
            {
                // 1. Pre-open timeline analysis prompt window (dark theme active in CreateTestApplication)
                var prompt = new TimelineAnalysisPromptWindow(
                    roadDemoPath,
                    "FreedomToVideo-road-demo.mp4",
                    16_000,
                    1280,
                    720,
                    25.0)
                {
                    Width = 660,
                    Height = 500,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -3000,
                    Top = -3000,
                    ShowInTaskbar = false,
                    ShowActivated = false
                };
                prompt.Show();
                prompt.UpdateLayout();
                await Task.Delay(250);
                SaveWindowJpg(prompt, Path.Combine(targetDir, "analysis-prompt.jpg"));
                prompt.Close();
                Console.WriteLine("Captured analysis-prompt.jpg");

                // Prepare MainWindow
                var settings = new SettingsService(settingsPath);
                settings.Current.HasCompletedTutorial = true;
                settings.Current.ShowBeginnerTips = false;
                settings.Current.Theme = AppTheme.Dark;
                settings.Current.EditorLayoutThemeApplied = true;

                main = new MainWindow(settings)
                {
                    WindowState = WindowState.Normal,
                    Width = 1600,
                    Height = 900,
                    ShowInTaskbar = false,
                    ShowActivated = false
                };
                main.Show();
                var vm = (MainViewModel)main.DataContext;
                vm.DefaultPreOpenAnalysisMode = PreOpenAnalysisMode.Skip;

                int thumbCount = 0;
                vm.TimelineThumbnailReady += (_, _) => thumbCount++;

                // 2. Playback + Multi-track Timeline + AI Review Navigator
                await vm.OpenFileAsync(roadDemoPath);
                await SwitchToVlcAndRenderAsync(vm);
                await WaitForThumbnailsAsync(() => thumbCount, 8);
                await WaitUntilAsync(() => vm.AudioLoudness is not null, 8000);

                vm.SeekToTimelineMs(2000);
                await Task.Delay(350);
                vm.AddBookmarkCommand.Execute(null);
                await Task.Delay(200);

                var cand1 = new AutoViolationEvent
                {
                    Kind = AutoViolationKind.SignalViolation,
                    Subject = AutoViolationSubject.RecordingVehicle,
                    StartMs = 3500,
                    AnchorMs = 5000,
                    EndMs = 7000,
                    Confidence = 0.84,
                    Title = "신호위반 의심",
                    Detail = "적색 신호 구간에서 정지선 부근 통과 여부를 검토하세요.",
                    StopLineBox = new NormalizedRect(0.33, 0.635, 0.56, 0.03),
                    SignalBox = new NormalizedRect(0.053, 0.210, 0.026, 0.075)
                };
                var cand2 = new AutoViolationEvent
                {
                    Kind = AutoViolationKind.CenterLineCrossing,
                    Subject = AutoViolationSubject.OtherVehicle,
                    StartMs = 9500,
                    AnchorMs = 11000,
                    EndMs = 13000,
                    Confidence = 0.78,
                    Title = "중앙선 침범 의심 (상대 차량)",
                    Detail = "황색 실선 중앙선 부근 진입 여부를 검토하세요.",
                    LineNormalized = (new Point(0.73, 0.62), new Point(0.675, 0.48)),
                    VehicleBox = new NormalizedRect(0.758, 0.528, 0.075, 0.095)
                };
                vm.SetAutoViolationEventsForTest(new[] { cand1, cand2 });
                vm.JumpToAutoViolation(cand1);
                vm.NavigatorTabIndex = 2;
                await Task.Delay(900);
                var (r1, g1, b1) = SaveWindowJpg(main, Path.Combine(targetDir, "playback.jpg"), 0.56, 0.35);
                Console.WriteLine($"Captured playback.jpg centerRgb=({r1},{g1},{b1}) thumbs={thumbCount} loud={vm.HasLoudEvents}");

                // 3. Forensic Workbench opened from selected AI review candidate
                Task openWorkbenchTask = vm.OpenSelectedAutoViolationAsync();
                ForensicWorkbenchWindow? wb = null;
                for (int i = 0; i < 200 && wb is null && !openWorkbenchTask.IsCompleted; i++)
                {
                    await Task.Delay(50);
                    wb = application.Windows.OfType<ForensicWorkbenchWindow>().FirstOrDefault(w => w.IsLoaded);
                }
                if (wb is null)
                    throw new InvalidOperationException("ForensicWorkbenchWindow did not open for candidate 1.");

                try
                {
                    wb.WindowStartupLocation = WindowStartupLocation.Manual;
                    wb.Left = -3000;
                    wb.Top = -3000;
                    wb.Width = 1280;
                    wb.Height = 800;
                    wb.ShowInTaskbar = false;
                    wb.UpdateLayout();
                    await Task.Delay(1200);
                    SaveWindowJpg(wb, Path.Combine(targetDir, "ai-review-workbench.jpg"));
                    Console.WriteLine("Captured ai-review-workbench.jpg");
                }
                finally
                {
                    wb.Close();
                }
                await openWorkbenchTask;

                // 4. Video Adjustments panel
                vm.IsColorPanelOpen = true;
                vm.Brightness = 12;
                vm.Contrast = 16;
                await Task.Delay(600);
                var (r4, g4, b4) = SaveWindowJpg(main, Path.Combine(targetDir, "video-adjustments.jpg"), 0.46, 0.35);
                Console.WriteLine($"Captured video-adjustments.jpg centerRgb=({r4},{g4},{b4})");
                vm.ApplyColorPresetCommand.Execute("default");
                vm.IsColorPanelOpen = false;
                await Task.Delay(200);

                // 5. License plate AI reading on public reflective specimen
                thumbCount = 0;
                await vm.OpenFileAsync(plateDemoPath);
                await SwitchToVlcAndRenderAsync(vm);
                await WaitForThumbnailsAsync(() => thumbCount, 8);

                vm.DetectPlatesCommand.Execute(null);
                await WaitUntilAsync(() => !vm.IsBusy && vm.IsPlatePanelOpen && vm.PlateCandidates.Count > 0, 25_000);
                await Task.Delay(500);

                Console.WriteLine($"Plate candidates ({vm.PlateCandidates.Count}): " +
                    string.Join(" | ", vm.PlateCandidates.Select(p => p.DisplayTitle)));
                var (r5, g5, b5) = SaveWindowJpg(main, Path.Combine(targetDir, "plate-reading.jpg"), 0.46, 0.35);
                Console.WriteLine($"Captured plate-reading.jpg centerRgb=({r5},{g5},{b5}) thumbs={thumbCount}");

                exit = 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
            }
            finally
            {
                main?.Close();
                try { File.Delete(settingsPath); } catch { /* ignore */ }
                frame.Continue = false;
            }
        });

        System.Windows.Threading.Dispatcher.PushFrame(frame);
        return exit;
    }

    private static async Task SwitchToVlcAndRenderAsync(MainViewModel vm)
    {
        if (vm.IsPrecisionEngine && VlcCompatibilityEngine.IsAvailable)
        {
            bool prevExpert = vm.IsExpertMode;
            vm.IsExpertMode = true;
            if (vm.ToggleEngineCommand.CanExecute(null))
            {
                vm.ToggleEngineCommand.Execute(null);
                await WaitUntilAsync(() => !vm.IsBusy && !vm.IsPrecisionEngine, 15_000);
            }
            vm.IsExpertMode = prevExpert;
        }

        // Wait briefly and kick playback or seek slightly so VLC flushes a crisp WriteableBitmap frame.
        await Task.Delay(800);
        vm.SeekToTimelineMs(1000);
        await Task.Delay(500);
    }

    private static Task WaitForThumbnailsAsync(Func<int> getCount, int targetCount)
        => WaitUntilAsync(() => getCount() >= targetCount, 8000);

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!predicate() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(50);
    }

    private static (byte R, byte G, byte B) SaveWindowJpg(
        Window window, string path, double sampleXRatio = 0.5, double sampleYRatio = 0.5, int quality = 92)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        double dpi = VisualTreeHelper.GetDpi(window).PixelsPerInchX;
        double scale = dpi / 96.0;
        int pixelW = Math.Max(1, (int)(content.ActualWidth * scale));
        int pixelH = Math.Max(1, (int)(content.ActualHeight * scale));
        var rtb = new RenderTargetBitmap(pixelW, pixelH, dpi, dpi, PixelFormats.Pbgra32);

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            if (window.Background is Brush background)
                dc.DrawRectangle(background, null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
            dc.DrawRectangle(
                new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                null,
                new Rect(0, 0, content.ActualWidth, content.ActualHeight));
        }
        rtb.Render(visual);

        int sx = Math.Clamp((int)(pixelW * sampleXRatio), 0, pixelW - 1);
        int sy = Math.Clamp((int)(pixelH * sampleYRatio), 0, pixelH - 1);
        byte[] bgra = new byte[4];
        rtb.CopyPixels(new Int32Rect(sx, sy, 1, 1), bgra, 4, 0);

        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using FileStream fs = File.Create(path);
        encoder.Save(fs);
        return (bgra[2], bgra[1], bgra[0]);
    }
}
