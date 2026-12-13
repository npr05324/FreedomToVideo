using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.Controls;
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
                    WindowState = WindowState.Normal, Width = 1024, Height = 640, ShowInTaskbar = false, ShowActivated = false
                };
                main.Show();
                var vm = (MainViewModel)main.DataContext;
                vm.DefaultPreOpenAnalysisMode = PreOpenAnalysisMode.BackgroundAfterOpen;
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
                VerifyObjectSearchUi(main, vm);
                VerifyOverlappingReviewMarkers();
                if (FFmpegPrecisionEngine.IsAvailable && VlcCompatibilityEngine.IsAvailable)
                    await VerifyEngineSelectionAsync(clip);
                await VerifyDiagnosticWindowAsync(main);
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

    private static async Task VerifyDiagnosticWindowAsync(MainWindow main)
    {
        ToastService.Instance.Show("Automatic scan could not finish.", ToastKind.Error);
        if (main.FindName("ErrorReportButton") is not Button { IsVisible: true } button ||
            main.FindName("ErrorNoticeText") is not TextBlock { IsVisible: true } banner ||
            banner.Text != "Automatic scan could not finish.")
            throw new InvalidOperationException("The report action was not shown for an error.");

        var request = main.Dispatcher.InvokeAsync(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        DiagnosticReportWindow? window = null;
        for (int i = 0; i < 100 && window is null && !request.Task.IsCompleted; i++)
        {
            await Task.Delay(50);
            window = Application.Current.Windows.OfType<DiagnosticReportWindow>().FirstOrDefault(w => w.IsLoaded);
        }
        if (window is null) throw new InvalidOperationException("The diagnostic preview did not open.");
        try
        {
            if (window.Owner != main || window.FindName("DiagnosticPreview") is not TextBox { IsReadOnly: true } preview ||
                !preview.Text.Contains("FreedomToVideo", StringComparison.Ordinal) ||
                window.FindName("NoticeScroll") is not ScrollViewer disclosure || FocusManager.GetFocusedElement(window) != disclosure ||
                window.FindName("RetentionText") is not TextBlock retention ||
                !retention.Text.Contains("처리 완료 후 최대 30일", StringComparison.Ordinal) ||
                window.FindName("OpenDraftButton") is not Button { IsEnabled: false } draft ||
                window.FindName("NoticeConfirmed") is not CheckBox confirmation)
                throw new InvalidOperationException("The disclosure did not receive focus or allowed opening a draft before acknowledgement.");
            confirmation.IsChecked = true;
            if (!draft.IsEnabled) throw new InvalidOperationException("Acknowledging the disclosure did not enable the draft action.");
        }
        finally { window.Close(); }
        await request.Task;
        if (FocusManager.GetFocusedElement(main) != button)
            throw new InvalidOperationException("Focus was not returned to the report button.");
        Console.WriteLine("PASS: the persistent error notice opens the diagnostic preview and restores focus.");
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

    private static void VerifyObjectSearchUi(Window main, MainViewModel vm)
    {
        if (!vm.HasObjectIndex)
        {
            Console.WriteLine("INFO: object search skipped (the scan found no indexable objects in this clip).");
            return;
        }
        var box = (System.Windows.Controls.TextBox)main.FindName("ObjectSearchBox");
        var list = (System.Windows.Controls.ListBox)main.FindName("ObjectSuggestList");
        if (box is null || list is null) throw new InvalidOperationException("Object search box is missing from the review panel.");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string[] queries = ["차", "ㅊ", "car", "사람", "신호", "트", "횡단"];
        var found = new List<string>();
        foreach (string q in queries)
        {
            box.Text = q;
            if (list.Items.Count > 0) found.Add($"{q}→{((FreedomToVideo.Forensics.ObjectSuggestion)list.Items[0]).DisplayText}");
        }
        double perQueryMs = sw.Elapsed.TotalMilliseconds / queries.Length;
        if (found.Count == 0) throw new InvalidOperationException("Object search: the index has objects but no query produced a suggestion.");
        string first = found[0].Split('→')[0];
        box.Text = first;
        var pick = (FreedomToVideo.Forensics.ObjectSuggestion)list.Items[0];
        vm.AcceptObjectSuggestion(pick);
        if (!vm.HasObjectSearchResults || vm.SelectedObjectOccurrence is null || vm.ObjectSearchResults.Count != pick.Occurrences.Count)
            throw new InvalidOperationException("Object search: accepting a suggestion did not list and select its appearances.");
        vm.StepObjectOccurrence(1);
        Console.WriteLine($"PASS: object search autocomplete ({perQueryMs:0.0} ms/query): {string.Join(" | ", found)}");
        vm.ClearObjectSearch();
        if (vm.HasObjectSearchResults) throw new InvalidOperationException("Object search: clear did not reset the results.");
    }

    private static void VerifyOverlappingReviewMarkers()
    {
        var first = new AutoViolationEvent { Kind = AutoViolationKind.SignalViolation, StartMs = 3500, AnchorMs = 5000, EndMs = 6200 };
        var second = new AutoViolationEvent { Kind = AutoViolationKind.CrosswalkPedestrian, StartMs = 4500, AnchorMs = 5000, EndMs = 6600 };
        var distant = new AutoViolationEvent { Kind = AutoViolationKind.Speeding, StartMs = 7600, AnchorMs = 8200, EndMs = 9000 };
        var timeline = new TimelineTracksControl { DurationMs = 10000, AutoViolations = new[] { distant, second, first } };
        const double width = 868;
        timeline.Measure(new Size(width, timeline.TotalHeight));
        timeline.Arrange(new Rect(0, 0, width, timeline.TotalHeight));
        double y = timeline.RulerHeight + timeline.MarkerHeight + 4;
        IReadOnlyList<AutoViolationEvent> overlapping = timeline.HitAutoViolations(new Point(468, y));
        IReadOnlyList<AutoViolationEvent> single = timeline.HitAutoViolations(new Point(724, y));
        if (!overlapping.SequenceEqual(new[] { first, second }) || !single.SequenceEqual(new[] { distant }) ||
            timeline.HitAutoViolations(new Point(468, y - 6)).Count != 0)
            throw new InvalidOperationException("Overlapping timeline markers did not preserve each candidate.");
        AutoViolationEvent? activated = null;
        timeline.AutoViolationActivated += (_, candidate) => activated = candidate;
        ContextMenu menu = timeline.BuildAutoViolationMenu(overlapping);
        if (menu.Items.Count != 2 || menu.Items[1] is not MenuItem secondItem)
            throw new InvalidOperationException("The overlap menu must contain both review candidates.");
        secondItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        if (!ReferenceEquals(activated, second))
            throw new InvalidOperationException("Selecting the second overlap menu item activated the wrong review candidate.");
        var left = new AutoViolationEvent
        {
            Kind = AutoViolationKind.CenterLineCrossing, Subject = AutoViolationSubject.OtherVehicle,
            StartMs = 4500, AnchorMs = 5000, EndMs = 6500, VehicleBox = new NormalizedRect(0.3, 0.5, 0.1, 0.1)
        };
        var right = new AutoViolationEvent
        {
            Kind = AutoViolationKind.CenterLineCrossing, Subject = AutoViolationSubject.OtherVehicle,
            StartMs = 4500, AnchorMs = 5000, EndMs = 6500, VehicleBox = new NormalizedRect(0.6, 0.5, 0.1, 0.1)
        };
        if (!AutoViolationScanService.MergeEvents(new() { left, right }).SequenceEqual(new[] { left, right }))
            throw new InvalidOperationException("Simultaneous crossings by separate vehicle tracks were merged.");

        // Multi-lane stacking & overflow check
        if (timeline.AiLaneCount != 2 || timeline.CurrentAiTrackHeight <= timeline.MarkerHeight)
            throw new InvalidOperationException("Overlapping timeline markers did not expand into separate sublanes.");
        timeline.AutoViolations = new[] { first, distant };
        if (timeline.AiLaneCount != 1 || Math.Abs(timeline.CurrentAiTrackHeight - timeline.MarkerHeight) > 0.1)
            throw new InvalidOperationException("Non-overlapping timeline markers should stay compact in 1 lane.");
        var third = new AutoViolationEvent { Kind = AutoViolationKind.OvertakingViolation, StartMs = 4600, AnchorMs = 5000, EndMs = 6300 };
        var fourth = new AutoViolationEvent { Kind = AutoViolationKind.CargoHazard, StartMs = 4700, AnchorMs = 5000, EndMs = 6400 };
        timeline.AutoViolations = new[] { first, second, third, fourth };
        if (timeline.AiLaneCount != 3 || timeline.HitAutoViolations(new Point(468, timeline.RulerHeight + timeline.MarkerHeight + 4)).Count != 4)
            throw new InvalidOperationException("4-way overlapping candidates should cap at 3 visual lanes and keep all 4 selectable.");

        // ViewModel filter, step navigation and language refresh
        string vmSettingsPath = Path.Combine(Path.GetTempPath(), $"ftv-vmfilter-{Guid.NewGuid():N}.json");
        var vmSettings = new SettingsService(vmSettingsPath);
        try
        {
            using var testVm = new MainViewModel(vmSettings);
            testVm.SetAutoViolationEventsForTest(new[] { first, second, distant });
            if (testVm.AutoViolationFilterOptions.Count != 4 || testVm.FilteredAutoViolationEvents.Count != 3)
                throw new InvalidOperationException("AutoViolation filter options did not reflect all detected types.");
            testVm.StepAutoViolation(1);
            if (!ReferenceEquals(testVm.SelectedAutoViolation, first) || testVm.SelectedAutoViolationIndexText != "1/3")
                throw new InvalidOperationException("StepAutoViolation(1) did not select the first candidate.");
            testVm.StepAutoViolation(-1);
            if (!ReferenceEquals(testVm.SelectedAutoViolation, distant) || testVm.SelectedAutoViolationIndexText != "3/3")
                throw new InvalidOperationException("StepAutoViolation(-1) did not wrap to the last candidate.");
            testVm.AutoViolationFilterKind = AutoViolationKind.CrosswalkPedestrian;
            if (testVm.FilteredAutoViolationEvents.Count != 1 || testVm.SelectedAutoViolation is not null)
                throw new InvalidOperationException("Filtering AutoViolations did not narrow list or clear hidden selection.");
            LanguageManager.Instance.SetLanguage(AppLanguage.English);
            try
            {
                if (!testVm.AutoViolationFilterOptions[0].Label.Contains("All", StringComparison.Ordinal))
                    throw new InvalidOperationException("AutoViolation filter options did not refresh on language change.");
            }
            finally { LanguageManager.Instance.SetLanguage(AppLanguage.Korean); }
        }
        finally { try { File.Delete(vmSettingsPath); } catch (IOException) { } }

        Console.WriteLine("PASS: timeline hit testing, multi-lane stacking, filtering and stepping keep review candidates individually selectable.");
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
                vm.DefaultPreOpenAnalysisMode = PreOpenAnalysisMode.BackgroundAfterOpen;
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
                VerifyObjectSearchUi(main, vm);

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
                    string koreanTitle = target.Title;
                    LanguageManager.Instance.SetLanguage(AppLanguage.English);
                    try
                    {
                        if (target.Title == koreanTitle || !ReferenceEquals(vm.SelectedAutoViolation, target) ||
                            target.Detail.Any(c => c is >= '\uAC00' and <= '\uD7A3'))
                            throw new InvalidOperationException("Switching languages did not refresh the selected candidate.");
                    }
                    finally { LanguageManager.Instance.SetLanguage(AppLanguage.Korean); }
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

    public static bool VerifyPreOpenAnalysisFlow(string clip)
    {
        var application = CreateTestApplication();
        var frame = new System.Windows.Threading.DispatcherFrame();
        bool passed = false;
        application.Dispatcher.BeginInvoke(async () =>
        {
            string settingsPath = Path.Combine(Path.GetTempPath(), $"ftv-preopen-{Guid.NewGuid():N}.json");
            MainWindow? main = null;
            try
            {
                LanguageManager.Instance.Initialize(AppLanguage.Korean);
                var koPrompt = new TimelineAnalysisPromptWindow(clip, "sample.mp4", 60_000, 1280, 720, 30.0);
                if (string.IsNullOrWhiteSpace(koPrompt.EstimatedTimeRange) || !koPrompt.EstimatedTimeRange.Contains('약'))
                    throw new InvalidOperationException("Korean timeline analysis prompt did not format estimated time.");
                LanguageManager.Instance.SetLanguage(AppLanguage.English);
                try
                {
                    var enPrompt = new TimelineAnalysisPromptWindow(clip, "sample.mp4", 60_000, 1280, 720, 30.0);
                    if (!enPrompt.EstimatedTimeRange.Contains("about", StringComparison.Ordinal) ||
                        enPrompt.EstimatedTimeRange.Any(c => c is >= '\uAC00' and <= '\uD7A3'))
                        throw new InvalidOperationException("English timeline analysis prompt did not localize cleanly.");
                }
                finally
                {
                    LanguageManager.Instance.SetLanguage(AppLanguage.Korean);
                }

                var settings = new SettingsService(settingsPath);
                settings.Current.HasCompletedTutorial = true;
                settings.Current.ShowBeginnerTips = false;
                main = new MainWindow(settings)
                {
                    WindowState = WindowState.Normal, Width = 1024, Height = 640, ShowInTaskbar = false, ShowActivated = false
                };
                main.Show();
                var vm = (MainViewModel)main.DataContext;

                // 1. AnalyzeBeforeOpen: completes scan before player open and avoids redundant background scan
                vm.DefaultPreOpenAnalysisMode = PreOpenAnalysisMode.AnalyzeBeforeOpen;
                await vm.OpenFileAsync(clip);
                if (!vm.HasMedia || vm.IsAutoViolationScanning)
                    throw new InvalidOperationException("Pre-open analysis did not finish before opening video.");
                if (!vm.AutoViolationStatusText.Contains("없음", StringComparison.Ordinal) && vm.AutoViolationEvents.Count == 0)
                    throw new InvalidOperationException($"Unexpected pre-open status: {vm.AutoViolationStatusText}");

                // 2. Skip: opens immediately with '분석 안 함' status and allows manual RunAutoViolationScanNow
                vm.DefaultPreOpenAnalysisMode = PreOpenAnalysisMode.Skip;
                await vm.OpenFileAsync(clip);
                if (!vm.HasMedia || vm.IsAutoViolationScanning || !vm.CanRunAutoViolationScan ||
                    !vm.AutoReviewStatusText.Contains("분석 안 함", StringComparison.Ordinal))
                    throw new InvalidOperationException($"Skip pre-open state mismatch: status={vm.AutoReviewStatusText}, scanning={vm.IsAutoViolationScanning}, canRun={vm.CanRunAutoViolationScan}");

                Console.WriteLine("PASS: pre-open timeline analysis prompt, AnalyzeBeforeOpen, and Skip modes work end-to-end.");
                passed = true;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally
            {
                main?.Close();
                try { File.Delete(settingsPath); } catch { /* ignore */ }
                frame.Continue = false;
            }
        });
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        return passed;
    }

    internal static Application CreateTestApplication()
    {
        var application = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // Several window checks share one Application; registering the theme again on each call stacks duplicate
        // MaterialDesign dictionaries and breaks its tab behaviours on later windows.
        if (application.Resources.Contains("MultiChannelScopeDisplay"))
            return application;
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

    internal static void SaveWindowPng(Window window, string path)
    {
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        double dpi = VisualTreeHelper.GetDpi(window).PixelsPerInchX;
        double scale = dpi / 96.0;
        var rtb = new RenderTargetBitmap((int)(content.ActualWidth * scale), (int)(content.ActualHeight * scale), dpi, dpi, PixelFormats.Pbgra32);
        // Rendering the element directly applies its Margin offset and cuts off the right/bottom edge.
        // Drawing it through a VisualBrush keeps the capture identical to what is on screen.
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            if (window.Background is Brush background)
                dc.DrawRectangle(background, null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
            dc.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
        }
        rtb.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using FileStream fs = File.Create(path);
        encoder.Save(fs);
    }
}
