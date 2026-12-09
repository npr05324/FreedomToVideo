using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.Engines;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Services;
using FreedomToVideo.ViewModels;
using FreedomToVideo.Views;

namespace AutoScanRunner;

/// <summary>
/// --app-snapshot &lt;clip&gt; &lt;outPrefix&gt;: opens the clip in the real main window, waits for the
/// automatic AI scan, saves the window, activates the first review point and renders the
/// pre-filled forensic workbench. (The video surface is GPU-composited and renders black.)
/// </summary>
internal static class AppSnapshot
{
    public static bool VerifyChannelSwitch(string clip)
    {
        var application = CreateTestApplication();
        var frame = new System.Windows.Threading.DispatcherFrame();
        bool passed = false;
        application.Dispatcher.BeginInvoke(async () =>
        {
            string settingsPath = Path.Combine(Path.GetTempPath(), $"ftv-channels-{Guid.NewGuid():N}.json");
            MainWindow? main = null;
            try
            {
                var settings = new SettingsService(settingsPath);
                settings.Current.HasCompletedTutorial = true;
                settings.Current.ShowBeginnerTips = false;
                main = new MainWindow(settings)
                {
                    WindowState = WindowState.Normal, Width = 1280, Height = 800, ShowInTaskbar = false, ShowActivated = false
                };
                main.Show();
                var vm = (MainViewModel)main.DataContext;
                await vm.OpenFileAsync(clip);
                if (vm.Channels.Count != 2) throw new InvalidOperationException("The app did not open both video channels.");
                if (vm.Channels[0].Track.Ordinal != 0 || vm.Channels[1].Track.Ordinal != 1)
                    throw new InvalidOperationException("Automatic engine selection changed the displayed video stream order.");
                if (FFmpegPrecisionEngine.IsAvailable && !vm.IsPrecisionEngine)
                    throw new InvalidOperationException("Automatic selection did not open the standard clip with the precision engine.");
                await VerifyScanAsync(vm, "CH 1", 0);
                vm.ActivateChannelCommand.Execute(vm.Channels[1]);
                await VerifyScanAsync(vm, "CH 2", 1);
                vm.ActivateChannelCommand.Execute(vm.Channels[0]);
                vm.ActivateChannelCommand.Execute(vm.Channels[1]);
                await VerifyScanAsync(vm, "CH 2", 1);
                Console.WriteLine("PASS: switching cameras updates the app's analysis channel and cancels the displaced scan.");
                if (FFmpegPrecisionEngine.IsAvailable && VlcCompatibilityEngine.IsAvailable)
                    await VerifyEngineSelectionAsync(clip);
                passed = true;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally
            {
                main?.Close();
                File.Delete(settingsPath);
                frame.Continue = false;
            }
        });
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        return passed;
    }

    private static async Task VerifyEngineSelectionAsync(string clip)
    {
        using var router = new MediaEngineRouter(new ProprietaryFormatProcessor());
        if (!await router.OpenAsync(clip, preferredOverride: EngineKind.Compatibility) ||
            router.CurrentKind != EngineKind.Compatibility)
            throw new InvalidOperationException("The compatibility engine did not open the fixture.");
        using (var second = await router.CreateSecondaryAsync(clip, 1, 0))
        {
            if (second?.Kind != EngineKind.Compatibility ||
                second.SelectedTrackId != second.VideoTracks.Single(track => track.Ordinal == 1).Id)
                throw new InvalidOperationException("The compatibility engine did not select the second video stream.");
        }
        if (!await router.OpenAsync(clip) || router.CurrentKind != EngineKind.Precision)
            throw new InvalidOperationException("The next file did not return to automatic engine selection.");

        using var missing = await router.CreateSecondaryAsync(clip, 99, 0);
        if (missing is not null) throw new InvalidOperationException("An invalid stream opened on the secondary engine.");
        string logPath = Path.Combine(AppPaths.LogDirectory, "freedomtovideo.log");
        using var reader = new StreamReader(new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        string log = await reader.ReadToEndAsync();
        int precision = log.LastIndexOf("trying Precision for secondary video stream 99", StringComparison.Ordinal);
        int compatibility = log.LastIndexOf("trying Compatibility for secondary video stream 99", StringComparison.Ordinal);
        if (precision < 0 || compatibility <= precision)
            throw new InvalidOperationException("The secondary stream did not retry with the compatibility engine.");
        Console.WriteLine("PASS: automatic default, verified VLC stream selection and secondary fallback order.");
    }

    private static async Task VerifyScanAsync(MainViewModel vm, string channel, int ordinal)
    {
        if (!vm.IsAutoViolationScanning || vm.AutoViolationChannelBadge != channel)
            throw new InvalidOperationException($"The app did not start scanning {channel}.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (vm.IsAutoViolationScanning) await Task.Delay(50, timeout.Token);
        string logPath = Path.Combine(AppPaths.LogDirectory, "freedomtovideo.log");
        using var reader = new StreamReader(new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        string log = await reader.ReadToEndAsync(timeout.Token);
        string? scan = log.Split('\n').LastOrDefault(line => line.Contains("Auto violation scan: stream=", StringComparison.Ordinal));
        if (vm.AutoViolationStatusText != $"{channel} · 없음" ||
            scan is null || !scan.Contains($"stream={ordinal} frames=6 ", StringComparison.Ordinal))
            throw new InvalidOperationException($"The app did not finish {channel}: {vm.AutoViolationStatusText}; {scan}");
    }

    public static int Run(string clip, string outPrefix)
    {
        Application application = CreateTestApplication();
        var frame = new System.Windows.Threading.DispatcherFrame();
        int exit = 1;
        application.Dispatcher.BeginInvoke(async () =>
        {
            string settingsPath = Path.Combine(Path.GetTempPath(), $"ftv-aisnap-{Guid.NewGuid():N}.json");
            MainWindow? main = null;
            try
            {
                var settings = new SettingsService(settingsPath);
                settings.Current.HasCompletedTutorial = true;
                settings.Current.ShowBeginnerTips = false;
                settings.Current.Theme = AppTheme.Dark;
                settings.Current.EditorLayoutThemeApplied = true;
                main = new MainWindow(settings)
                {
                    WindowState = WindowState.Normal, Width = 1600, Height = 900, ShowInTaskbar = false, ShowActivated = false
                };
                main.Show();
                var vm = (MainViewModel)main.DataContext;
                await vm.OpenFileAsync(Path.GetFullPath(clip));
                for (int i = 0; i < 300 && !vm.IsAutoViolationScanning; i++) await Task.Delay(50);
                for (int i = 0; i < 100 && vm.AutoViolationStatusText is "" or "분석 0%"; i++) await Task.Delay(50);
                SaveWindowPng(main, outPrefix + "_scanning.png");
                Console.WriteLine("status while scanning: " + vm.AutoViolationStatusText);
                for (int i = 0; i < 1200 && (vm.IsAutoViolationScanning || vm.AutoViolationEvents.Count == 0 && vm.AutoViolationStatusText == ""); i++)
                    await Task.Delay(100);
                await Task.Delay(800);
                Console.WriteLine($"events={vm.AutoViolationEvents.Count} status={vm.AutoViolationStatusText}");
                foreach (AutoViolationEvent e in vm.AutoViolationEvents)
                    Console.WriteLine($"  {e.AnchorMs / 1000.0:0.0}s {e.Confidence:0.00} {e.Title}");
                SaveWindowPng(main, outPrefix + "_done.png");

                AutoViolationEvent? target = vm.AutoViolationEvents.FirstOrDefault(e => e.Kind == AutoViolationKind.SignalViolation)
                                             ?? vm.AutoViolationEvents.FirstOrDefault();
                if (target is not null)
                {
                    vm.SetLoopRange(0, 2000);
                    long? originalStart = vm.LoopStartMs, originalEnd = vm.LoopEndMs;
                    vm.JumpToAutoViolation(target);
                    if (!ReferenceEquals(vm.SelectedAutoViolation, target) || vm.NavigatorTabIndex != 2 ||
                        vm.LoopStartMs != originalStart || vm.LoopEndMs != originalEnd)
                        throw new InvalidOperationException("Opening a review candidate changed the user's A–B range.");
                    await Task.Delay(1200);
                    SaveWindowPng(main, outPrefix + "_jump.png");
                    Console.WriteLine($"loop={vm.LoopStartMs}-{vm.LoopEndMs} pos={vm.PositionMs} focus={vm.FindAutoViolationAt(vm.PositionMs)?.Title}");
                    Task open = vm.OpenSelectedAutoViolationAsync();
                    ForensicWorkbenchWindow? wb = null;
                    for (int i = 0; i < 200 && wb is null && !open.IsCompleted; i++)
                    {
                        await Task.Delay(50);
                        wb = application.Windows.OfType<ForensicWorkbenchWindow>().FirstOrDefault(window => window.IsLoaded);
                    }
                    if (wb is null) throw new InvalidOperationException("The selected candidate did not open the workbench.");
                    try
                    {
                        if (target.Kind is AutoViolationKind.Speeding or AutoViolationKind.SchoolZoneSpeeding &&
                            (wb.FindName("MainTabs") is not System.Windows.Controls.TabControl { SelectedIndex: 1 } ||
                             wb.FindName("SpeedReviewText") is not System.Windows.Controls.TextBlock { Visibility: Visibility.Visible } speed ||
                             !speed.Text.Contains("화면 표시 읽음", StringComparison.Ordinal)))
                            throw new InvalidOperationException("The speed candidate did not open its speed review evidence.");
                        if (vm.LoopStartMs != originalStart || vm.LoopEndMs != originalEnd)
                            throw new InvalidOperationException("Opening the workbench changed the user's A–B range.");
                        SaveWindowPng(wb, outPrefix + "_workbench.png");
                    }
                    finally { wb.Close(); }
                    await open;
                    vm.SetSelectedAutoViolationRange();
                    if (vm.LoopStartMs != target.StartMs || vm.LoopEndMs != target.EndMs)
                        throw new InvalidOperationException("The explicit A–B action did not use the candidate range.");
                    Console.WriteLine("PASS: review selection, details, speed evidence and explicit A–B action.");
                }
                exit = 0;
            }
            catch (Exception ex) { Console.WriteLine(ex); }
            finally
            {
                main?.Close();
                try { File.Delete(settingsPath); } catch (IOException) { }
                frame.Continue = false;
            }
        });
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        return exit;
    }

    private static Application CreateTestApplication()
    {
        var application = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Resources.MergedDictionaries.Add(new MaterialDesignThemes.Wpf.BundledTheme
        {
            BaseTheme = MaterialDesignThemes.Wpf.BaseTheme.Light,
            PrimaryColor = MaterialDesignColors.PrimaryColor.Blue,
            SecondaryColor = MaterialDesignColors.SecondaryColor.Blue
        });
        application.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesign2.Defaults.xaml")
        });
        foreach (string resource in new[] { "Themes/KrdsIcons.xaml", "Themes/KrdsTheme.xaml", "Themes/KrdsDarkColors.xaml", "Resources/Strings.ko-KR.xaml" })
            application.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/FreedomToVideo;component/{resource}")
            });
        application.Resources["BoolToVisibility"] = new System.Windows.Controls.BooleanToVisibilityConverter();
        application.Resources["InverseBoolToVisibility"] = new InverseBooleanToVisibilityConverter();
        application.Resources["NullOrEmptyToVisibility"] = new NullOrEmptyToVisibilityConverter();
        application.Resources["CountToVisibility"] = new CountToVisibilityConverter();
        application.Resources["MsToTime"] = new MillisecondsToTimeConverter();
        application.Resources["FileSize"] = new FileSizeConverter();
        application.Resources["ZoomPercent"] = new ZoomPercentConverter();
        application.Resources["PathToFileName"] = new PathToFileNameConverter();
        application.Resources["BoolToBrush"] = new BoolToBrushConverter();
        application.Resources["BoolToPresence"] = new BoolToPresenceConverter();
        application.Resources["CaptureFormatDisplay"] = new CaptureFormatDisplayConverter();
        application.Resources["CaptureModeDisplay"] = new CaptureModeDisplayConverter();
        application.Resources["MultiChannelScopeDisplay"] = new MultiChannelScopeDisplayConverter();
        return application;
    }

    private static void SaveWindowPng(Window window, string path)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        double dpi = VisualTreeHelper.GetDpi(window).PixelsPerInchX;
        double scale = dpi / 96.0;
        var rtb = new RenderTargetBitmap((int)(content.ActualWidth * scale), (int)(content.ActualHeight * scale), dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using FileStream fs = File.Create(path);
        encoder.Save(fs);
    }
}
