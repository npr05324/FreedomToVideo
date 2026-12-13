using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.AI;
using FreedomToVideo.Engines;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace ForensicSuiteRunner;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        NativeBootstrap.Initialize();
        if (args is ["--playback-color"]) return RunPlaybackColorTest();
        if (args is ["--workspace-input"]) return RunWorkspaceInputTest();
        if (args is ["--layout-snapshot", var snapClip, var snapOut]) return RunLayoutSnapshot(snapClip, snapOut);
        // --layout-shots <out-prefix> <W>x<H> <clip1> [clip2..4]: multi-channel aware layout check at a given window size
        if (args.Length >= 4 && args[0] == "--layout-shots") return RunLayoutShots(args[1], args[2], args[3..]);

        string workDir = args.Length > 0
            ? args[0]
            : Path.Combine(Path.GetTempPath(), "ftv-forensic-suite-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        Console.WriteLine($"=== FreedomToVideo Forensic Reference Suite ({(Environment.Is64BitProcess ? "x64" : "x86")}) ===");
        Console.WriteLine($"FFmpeg : {AppPaths.FindFfmpeg()}");
        Console.WriteLine($"FFprobe: {AppPaths.FindFfprobe()}");

        try
        {
            RunTest("T01 Turn-signal 1.5Hz FFT & Brake Onset", TestTurnSignalAndBrake);
            RunTest("T02 Yellow Lane Hough & Line Crossing", TestLaneCrossing);
            RunTest("T03 Traffic Light Red Sync Delta", TestTrafficLightSync);
            RunTest("T04 Homography 4-Pt Calibration & 54 km/h", TestHomographySpeed);
            RunTest("T05 Brown-Conrady Lens Undistortion", TestLensUndistortion);
            RunTest("T06 Multi-Frame Stacking + Motion Deblur + OCR", TestMultiFrameAndDeblur);
            RunTest("T07 Audio Impact Shock & 440Hz Horn Peaks", TestAudioForensics);
            RunTest("T08 Temporal PTS/GOP/SSIM Integrity Check", () => TestTemporalForensics(workDir));
            RunTest("T09 Privacy Redaction PNG & MP4 Export", () => TestPrivacyRedaction(workDir));
            RunTest("T10 Reference Material PDF Export", () => TestReferencePdf(workDir));
            RunTest("T11 Academic Citations Catalog Integrity", TestAcademicCatalog);
            RunTest("T12 YOLOX-Nano Offline Road Object Detection", TestYoloxRoadScene);
            RunTest("T13 Crosswalk Pedestrian Protection (#6/#11)", TestCrosswalkPedestrian);
            RunTest("T14 Full-Stop Compliance Before Line (#5)", TestFullStopCheck);
            RunTest("T15 Speed Limit +20km/h Over Threshold (#3/#11)", TestSpeedLimit20Over);
            RunTest("T16 Cargo Drop & Open-Door Departure (#12/#10)", TestCargoDropAndOpenDoor);
            RunTest("T17 Lateral Weaving Indirect Hint (#8)", TestWeavingBehavior);
            RunTest("T18 Irreversible Blur/Mosaic/Solid Blocks AI OCR", () => TestIrreversibleRedactionBlocksOcr(workDir));
            RunTest("T19 YuNet Offline Face AI & Tracked Redact MP4", () => TestYuNetAndTrackedRedaction(workDir));
            RunTest("T20 Multi-Channel 2ch/4ch Pairing, Sync & Grid Export", () => TestMultiChannelWorkflow(workDir));
            RunTest("T21 Project Session (.ftvproj) & Multi-Frame Vote OCR", () => TestSessionAndMultiFrameVote(workDir));
            RunTest("T22 DirectML GPU/NPU Accelerator & CPU Fallback", TestDirectMlAcceleratorAndFallback);
            RunTest("T23 2ch TrackMotion Grid MP4 & Silent OSD Timestamp Sync", () => TestTwoChTrackedGridAndSilentOsdSync(workDir));
            RunTest("T24 Synthetic Privacy-Free Face Dataset YuNet + Irreversible Blur", TestSyntheticFaceDatasetAndBlur);
            RunTest("T25 VideoRepairService Recovery & Original Integrity", () => TestVideoRepairAndIntegrity(workDir));
            RunTest("T26 Offline AI Manipulation Detector (C2PA/Metadata/Signal/PDF)", () => TestOfflineAiManipulationDetector(workDir));
            RunTest("T27 IntegritySidecar BOM/Masking & Hash Verification", () => TestIntegritySidecarAndHashVerification(workDir));
            RunTest("T28 OPSEC Metadata/Audio Strip, Overwrite Guard & UNC Block", () => TestOpsecRedactionAndGuards(workDir));
            RunTest("T29 B-Frame Temporal Accuracy & Traceable PDF Filtering", () => TestBFrameTemporalAndTraceablePdf(workDir));
            RunTest("T30 License & DirectML GPL-3.0 Safety", () => TestComplianceDirectMlAndDemo(workDir));
            RunTest("T31 Full-video automatic face redaction", () => TestAutomaticPersonRedaction(workDir));
            RunTest("T32 Playback color conversion and adjusted exports", () => TestColorExport(workDir));
            RunTest("T33 Review range, manual masks and atomic save", () => TestRedactionReview(workDir));
            RunTest("T34 Audio loudness graph & loud-sound (impact) detection", () => TestAudioLoudnessEvents(workDir));
            RunTest("T35 Embedded channels select the correct frame for OCR and redaction", () => TestEmbeddedChannelCapture(workDir));
            RunTest("T36 Blur strength changes image captures and automatic video exports", () => TestBlurStrength(workDir));
            RunTest("T37 Extended 12-major AI decoders & timeline violation rules", TestExtendedMajorViolationDetectorsAndRules);
        }
        finally
        {
            LicensePlateDetectorService.Instance.Dispose();
            PlateEnhancementService.Instance.Dispose();
            KoreanPlateOcrService.Instance.Dispose();
            RoadObjectDetectorService.Instance.Dispose();
            FaceDetectorService.Instance.Dispose();
            try { Directory.Delete(workDir, recursive: true); } catch { /* ignore */ }
        }

        Console.WriteLine();
        Console.WriteLine($"Result: {_passed}/{_passed + _failed} PASSED ({_failed} FAILED)");
        return _failed == 0 ? 0 : 1;
    }

    private static Application CreateTestApplication(bool darkTheme)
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
        foreach (string resource in (darkTheme ? new[] { "Themes/KrdsIcons.xaml", "Themes/KrdsTheme.xaml", "Themes/KrdsDarkColors.xaml", "Resources/Strings.ko-KR.xaml" } : new[] { "Themes/KrdsIcons.xaml", "Themes/KrdsTheme.xaml", "Resources/Strings.ko-KR.xaml" }))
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

    /// <summary>
    /// Opens a clip in the real main window (dark theme, 1600×900), waits for the sound analysis and
    /// timeline thumbnails, and renders the window to PNG files (full view + zoomed timeline).
    /// The video surface itself is GPU-composited and appears black in these renders.
    /// </summary>
    private static int RunLayoutSnapshot(string clip, string outPng)
    {
        Application application = CreateTestApplication(darkTheme: true);
        var frame = new System.Windows.Threading.DispatcherFrame();
        int exit = 1;
        application.Dispatcher.BeginInvoke(async () =>
        {
            string settingsPath = Path.Combine(Path.GetTempPath(), $"ftv-snap-{Guid.NewGuid():N}.json");
            FreedomToVideo.Views.MainWindow? main = null;
            try
            {
                var settings = new SettingsService(settingsPath);
                settings.Current.HasCompletedTutorial = true;
                settings.Current.ShowBeginnerTips = false;
                settings.Current.Theme = AppTheme.Dark;
                settings.Current.EditorLayoutThemeApplied = true;
                main = new FreedomToVideo.Views.MainWindow(settings)
                {
                    WindowState = WindowState.Normal, Width = 1600, Height = 900, ShowInTaskbar = false, ShowActivated = false
                };
                main.Show();
                var vm = (FreedomToVideo.ViewModels.MainViewModel)main.DataContext;
                await vm.OpenFileAsync(clip);
                for (int i = 0; i < 300 && vm.AudioLoudness is null; i++) await Task.Delay(100);
                Assert(vm.AudioLoudness is not null, "Sound analysis did not finish.");
                await Task.Delay(6000);
                vm.SeekToTimelineMs(33000);
                await Task.Delay(500);
                vm.AddBookmarkCommand.Execute(null);
                await Task.Delay(300);
                vm.SetLoopRange(38000, 46000);
                vm.SeekToTimelineMs(41000);
                await Task.Delay(800);
                SaveWindowPng(main, Path.ChangeExtension(outPng, null) + "_bookmarks.png");
                vm.NavigatorTabIndex = 0;
                await Task.Delay(300);
                SaveWindowPng(main, outPng);
                var tracks = (FreedomToVideo.Controls.TimelineTracksControl)main.FindName("TimelineTracks");
                tracks.SetZoom(6, 41000);
                await Task.Delay(500);
                SaveWindowPng(main, Path.ChangeExtension(outPng, null) + "_zoom.png");
                Console.WriteLine($"snapshot ok: events={vm.AudioLoudness!.Events.Count}");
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

    /// <summary>
    /// Layout regression shots: opens one clip (or 2–4 clips as synchronized channels) in the real
    /// main window at the requested size and writes a PNG, then prints layout metrics (video area,
    /// clipped panels) so single- and multi-channel layouts can be compared automatically.
    /// </summary>
    private static int RunLayoutShots(string outPrefix, string size, string[] clips)
    {
        string[] wh = size.Split('x');
        double width = double.Parse(wh[0], CultureInfo.InvariantCulture);
        double height = double.Parse(wh[1], CultureInfo.InvariantCulture);
        Application application = CreateTestApplication(darkTheme: true);
        var frame = new System.Windows.Threading.DispatcherFrame();
        int exit = 1;
        application.Dispatcher.BeginInvoke(async () =>
        {
            string settingsPath = Path.Combine(Path.GetTempPath(), $"ftv-shot-{Guid.NewGuid():N}.json");
            FreedomToVideo.Views.MainWindow? main = null;
            try
            {
                var settings = new SettingsService(settingsPath);
                settings.Current.HasCompletedTutorial = true;
                settings.Current.ShowBeginnerTips = false;
                settings.Current.Theme = AppTheme.Dark;
                settings.Current.EditorLayoutThemeApplied = true;
                main = new FreedomToVideo.Views.MainWindow(settings)
                {
                    WindowState = WindowState.Normal, Width = width, Height = height, ShowInTaskbar = false, ShowActivated = false
                };
                main.Show();
                var vm = (FreedomToVideo.ViewModels.MainViewModel)main.DataContext;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                if (clips.Length == 1) await vm.OpenFileAsync(clips[0]);
                else await vm.OpenMultiChannelFilesAsync(clips);
                long openMs = sw.ElapsedMilliseconds;
                for (int i = 0; i < 300 && vm.AudioLoudness is null; i++) await Task.Delay(100);
                long audioMs = sw.ElapsedMilliseconds;
                await Task.Delay(5000);
                vm.SeekToTimelineMs(41000);
                await Task.Delay(1200);
                main.UpdateLayout();
                SaveWindowPng(main, outPrefix + ".png");

                // Layout metrics: every channel tile must be visible with a usable video area.
                var items = (System.Windows.Controls.ItemsControl)main.FindName("ChannelItems");
                var root = (FrameworkElement)main.Content;
                Console.WriteLine($"window={width}x{height} channels={vm.Channels.Count} tracks={vm.VideoTracks.Count} open={openMs}ms audio={audioMs}ms events={vm.AudioLoudness?.Events.Count}");
                Console.WriteLine($"channelArea={items.ActualWidth:0}x{items.ActualHeight:0}");
                for (int i = 0; i < items.Items.Count; i++)
                {
                    if (items.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement tile) continue;
                    Point p = tile.TranslatePoint(new Point(0, 0), root);
                    Console.WriteLine($"tile{i + 1}={tile.ActualWidth:0}x{tile.ActualHeight:0} at {p.X:0},{p.Y:0}");
                }
                foreach (string name in new[] { "AppBar", "ToolBar", "NavigatorPanel", "ViewerTransport", "TransportPanel", "TimelineTracks", "StatusBar" })
                {
                    if (main.FindName(name) is not FrameworkElement el || el.Visibility != Visibility.Visible) { Console.WriteLine($"{name}=hidden"); continue; }
                    Point p = el.TranslatePoint(new Point(0, 0), root);
                    bool clipped = p.X + el.ActualWidth > root.ActualWidth + 1 || p.Y + el.ActualHeight > root.ActualHeight + 1;
                    Console.WriteLine($"{name}={el.ActualWidth:0}x{el.ActualHeight:0} at {p.X:0},{p.Y:0}{(clipped ? " CLIPPED" : "")}");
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

    private static int RunWorkspaceInputTest()
    {
        Application application = CreateTestApplication(darkTheme: false);
        var dispatcherFrame = new System.Windows.Threading.DispatcherFrame();
        int exit = 1;
        application.Dispatcher.BeginInvoke(async () =>
        {
            string stem = Path.Combine(Path.GetTempPath(), $"ftv-input-{Guid.NewGuid():N}");
            string sample = stem + ".mp4";
            string settingsPath = stem + ".json";
            FreedomToVideo.Views.MainWindow? main = null;
            try
            {
                var encoded = await new FfmpegRunner().RunAsync(AppPaths.FindFfmpeg()!, new[]
                {
                    "-y", "-f", "lavfi", "-i", "testsrc2=s=320x192:r=12:d=4",
                    "-c:v", "libx264", sample
                });
                Assert(encoded.Success, encoded.Message);
                var settings = new SettingsService(settingsPath);
                settings.Current.HasCompletedTutorial = true;
                settings.Current.ShowBeginnerTips = false;
                main = new FreedomToVideo.Views.MainWindow(settings) { WindowState = WindowState.Normal, ShowInTaskbar = false, ShowActivated = false };
                main.Show();
                var vm = (FreedomToVideo.ViewModels.MainViewModel)main.DataContext;
                await vm.OpenFileAsync(sample);
                Assert(vm.HasMedia, "The workspace did not open the test clip.");
                main.Activate();
                var timeline = (System.Windows.Controls.Slider)main.FindName("TimelineSlider");
                var mode = (System.Windows.Controls.CheckBox)main.FindName("WorkspaceModeToggle");
                var brightness = (System.Windows.Controls.Slider)main.FindName("BrightnessSlider");
                var tracks = (FreedomToVideo.Controls.TimelineTracksControl)main.FindName("TimelineTracks");
                Assert(tracks.IsVisible && tracks.DurationMs == vm.DurationMs && vm.DurationMs > 0, "Track timeline is not bound to the open clip.");
                Assert(((UIElement)main.FindName("NavigatorPanel")).IsVisible, "Left navigator panel is not shown for an open clip.");
                // A 4 s clip allows up to 2× (the closest zoom shows 2 s).
                tracks.SetZoom(tracks.MaxZoom);
                Assert(tracks.MaxZoom > 1.5 && tracks.IsZoomed && Math.Abs(tracks.Zoom - tracks.MaxZoom) < 0.01, "Timeline zoom did not apply.");
                tracks.FitAll();
                Assert(!tracks.IsZoomed, "Fit-all did not reset the timeline zoom.");

                vm.PositionMs = 400;
                await Task.Delay(200);
                SendKey(main, timeline, System.Windows.Input.Key.A);
                vm.PositionMs = 1500;
                await Task.Delay(200);
                SendKey(main, timeline, System.Windows.Input.Key.B);
                Assert(vm.LoopStartMs.HasValue && vm.LoopEndMs > vm.LoopStartMs, "A/B could not mark a range from the timeline.");
                long? selectedStart = vm.LoopStartMs;
                long? selectedEnd = vm.LoopEndMs;
                vm.IsColorPanelOpen = true;
                vm.Brightness = 22;
                await Task.Delay(120);
                Assert(brightness.IsVisible && !vm.IsMetadataDrawerOpen, "Easy mode did not show color as the active side panel.");
                Assert(timeline.Focus(), "The timeline could not take keyboard focus.");
                SendKey(main, timeline, System.Windows.Input.Key.F6);
                Assert(brightness.IsKeyboardFocused, "F6 did not move focus from the timeline to the color panel.");
                mode.IsChecked = true;
                await Task.Delay(100);
                Assert(vm.IsExpertMode && vm.Brightness == 22 && vm.LoopStartMs == selectedStart && vm.LoopEndMs == selectedEnd,
                    "Mode switch lost active work.");
                var history = (System.Windows.Controls.ListBox)main.FindName("WorkspaceHistoryList");
                Assert(history.IsVisible && vm.WorkspaceHistory.Count > 0, "Expert mode did not expose processing history.");
                history.SelectedIndex = 0;
                SendKey(main, history, System.Windows.Input.Key.Enter);
                await Task.Delay(120);
                Assert(Math.Abs(vm.PositionMs - vm.WorkspaceHistory[0].PositionMs) < 500, "History did not return to its frame.");
                settings.Save();
                var reloaded = new SettingsService(settingsPath);
                reloaded.Load();
                Assert(reloaded.Current.IsExpertMode, "The selected workspace mode was not persisted.");
                vm.UpdateWorkspaceWidth(1000);
                vm.IsMetadataDrawerOpen = true;
                Assert(!vm.IsColorPanelOpen && vm.IsMetadataDrawerOpen, "Compact expert mode overlaid two side panels.");
                vm.IsColorPanelOpen = true;
                Assert(!vm.IsMetadataDrawerOpen, "Compact expert mode did not reserve space for the viewer.");
                vm.IsComparingOriginal = true;
                Assert(vm.Brightness == 22, "Original comparison changed the stored correction.");
                vm.IsColorPanelOpen = false;
                Assert(!vm.IsComparingOriginal && settings.Current.IsExpertMode, "Closing the panel failed to restore color or mode preference.");

                var patch = DrawSolidPatchFrame(320, 192, Array.Empty<(Rect, Color)>());
                var maskEditor = new FreedomToVideo.Views.RedactionExportWindow(patch,
                    FreedomToVideo.Views.RedactionExportKind.SelectRegions, "", "") { Owner = main, ShowInTaskbar = false };
                maskEditor.Show();
                try
                {
                    var add = (System.Windows.Controls.Button)maskEditor.FindName("AddRegionButton");
                    var list = (System.Windows.Controls.ListBox)maskEditor.FindName("RegionsList");
                    for (DependencyObject? parent = add; parent is not null; parent = LogicalTreeHelper.GetParent(parent))
                    {
                        if (parent is not System.Windows.Controls.Expander expander) continue;
                        expander.IsExpanded = true;
                        break;
                    }
                    ((System.Windows.Controls.TextBox)maskEditor.FindName("RegionX")).Text = "18";
                    ((System.Windows.Controls.TextBox)maskEditor.FindName("RegionY")).Text = "19";
                    add.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, add));
                    Assert(maskEditor.Regions.Count == 1 && maskEditor.Regions[0].PixelBox.X == 18
                        && maskEditor.Regions[0].Style == RedactionStyle.SolidMask, "Coordinate entry did not create the selected mask.");
                    SendKey(maskEditor, list, System.Windows.Input.Key.Delete);
                    Assert(maskEditor.Regions.Count == 0, "Delete did not remove the selected region.");
                }
                finally { maskEditor.Close(); }
                mode.IsChecked = false;
                await Task.Delay(100);
                var plateButton = (System.Windows.Controls.Button)main.FindName("PlateAiButton");
                var platePeer = new System.Windows.Automation.Peers.ButtonAutomationPeer(plateButton);
                ((System.Windows.Automation.Provider.IInvokeProvider)platePeer).Invoke();
                await WaitFor(() => vm.IsPlatePanelOpen && !vm.IsBusy, "Easy plate reading did not complete in its side panel.");
                Assert(((UIElement)main.FindName("PlateCandidatesList")).IsVisible
                    && !Application.Current.Windows.OfType<FreedomToVideo.Views.PlateInspectorWindow>().Any(),
                    "Easy plate reading opened a separate dialog.");
                Console.WriteLine("PASS workspace input routing, mode state, docked plate reading and coordinate-based mask editing");
                foreach (bool keyboard in new[] { true, false })
                    await CheckReview(main, sample, stem + (keyboard ? "-keyboard.mp4" : "-mouse.mp4"), keyboard);
                exit = 0;
            }
            catch (Exception ex) { Console.WriteLine(ex); }
            finally
            {
                try
                {
                    main?.Close();
                    await Task.Delay(500);
                    try { File.Delete(sample); } catch (IOException) { }
                    File.Delete(settingsPath);
                }
                finally { dispatcherFrame.Continue = false; }
            }
        });
        System.Windows.Threading.Dispatcher.PushFrame(dispatcherFrame);
        return exit;

        static async Task CheckReview(Window owner, string sample, string output, bool keyboard)
        {
            var review = new FreedomToVideo.Views.AutomaticPersonRedactionWindow(
                new[] { new FreedomToVideo.Views.RedactedChannelSource(sample, 0, 0, "front") }, 4000, sample, false, (500, 2100))
            {
                Owner = owner,
                ShowInTaskbar = false,
                SelectOutputPath = () => output
            };
            review.Show();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            try
            {
                ((System.Windows.Controls.CheckBox)review.FindName("SelectedRangeOnly")).IsChecked = true;
                Click(review, "Find");
                var timeline = (System.Windows.Controls.Slider)review.FindName("ReviewTimeline");
                var save = (System.Windows.Controls.Button)review.FindName("Save");
                await WaitFor(() => save.IsVisible, "Preview never appeared.");
                Assert(!File.Exists(output) && timeline.Maximum < 2, "Preview was published early or used the wrong range.");
                timeline.Value = 0.25;
                if (keyboard) SendKey(review, timeline, System.Windows.Input.Key.A);
                else Click(review, "MarkStart");
                timeline.Value = 0.75;
                if (keyboard) SendKey(review, timeline, System.Windows.Input.Key.B);
                else Click(review, "MarkEnd");

                timer.Tick += (_, _) =>
                {
                    var editor = Application.Current.Windows.OfType<FreedomToVideo.Views.RedactionExportWindow>()
                        .LastOrDefault(candidate => candidate.IsVisible);
                    if (editor is null) return;
                    timer.Stop();
                    Click(editor, "AddRegionButton");
                    Click(editor, "ExportPrimaryButton");
                };
                timer.Start();
                Click(review, "AddCorrection");
                var list = (System.Windows.Controls.ListBox)review.FindName("Corrections");
                await WaitFor(() => list.Items.Count == 1 && save.IsEnabled, "Review did not accept a correction.");
                if (keyboard)
                {
                    list.SelectedIndex = 0;
                    SendKey(review, list, System.Windows.Input.Key.Enter);
                    Assert(Math.Abs(timeline.Value - 0.25) < 0.001, "Enter did not jump to the correction.");
                }
                Click(review, "Save");
                await WaitFor(() => review.SavedPath == output, "Reviewed video did not finish saving.");
                Assert(File.Exists(output), "Reviewed video file is missing.");
                Console.WriteLine($"PASS review range, manual correction and MP4 save ({(keyboard ? "keyboard range controls" : "mouse range controls")})");
            }
            finally
            {
                timer.Stop();
                review.Close();
                try { File.Delete(output); } catch (IOException) { }
            }
        }

        static void Click(Window window, string name)
        {
            var button = (System.Windows.Controls.Button)window.FindName(name);
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, button));
        }

        static async Task WaitFor(Func<bool> predicate, string message)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(25);
            while (!predicate())
            {
                Assert(DateTime.UtcNow < deadline, message);
                await Task.Delay(100);
            }
        }

        static void SendKey(Window window, UIElement target, System.Windows.Input.Key key)
        {
            var args = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(window)!, Environment.TickCount, key)
            {
                RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent
            };
            target.RaiseEvent(args);
        }
    }

    private static int RunPlaybackColorTest()
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Startup += async (_, _) =>
        {
            string sample = Path.Combine(Path.GetTempPath(), $"ftv-color-{Guid.NewGuid():N}.mp4");
            int exitCode = 0;
            try
            {
                var generated = await new FfmpegRunner().RunAsync(AppPaths.FindFfmpeg()!, new[]
                {
                    "-y", "-f", "lavfi", "-i", "color=c=0x644619:s=320x192:r=25:d=12",
                    "-c:v", "libx264", sample
                });
                Assert(generated.Success, generated.Message);
                using (var vlc = new VlcCompatibilityEngine())
                    await CheckEngine(vlc, sample);
                if (FFmpegPrecisionEngine.IsAvailable)
                {
                    using var flyleaf = new FFmpegPrecisionEngine();
                    await CheckEngine(flyleaf, sample);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
                exitCode = 1;
            }
            finally
            {
                // Native engines release media handles asynchronously.
                for (int attempt = 0; attempt < 20 && File.Exists(sample); attempt++)
                {
                    try { File.Delete(sample); }
                    catch (IOException) { await Task.Delay(100); }
                }
                application.Shutdown(exitCode);
            }
        };
        return application.Run();

        static async Task CheckEngine(IMediaPlayerEngine engine, string sample)
        {
            var window = new Window
            {
                Width = 400, Height = 260, ShowInTaskbar = false, ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -800, Top = -500,
                Content = engine.VideoSurface, WindowStyle = WindowStyle.ToolWindow
            };
            window.Show();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
                Assert(await engine.OpenAsync(sample, timeout.Token), $"Open failed for {engine.Kind}.");
                await Task.Delay(450, timeout.Token);
                byte[] initial = await ReadPixel();
                var color = new ColorAdjustments { Brightness = 40, Saturation = -100 };
                engine.SetColorAdjustments(color);
                await Task.Delay(450, timeout.Token);
                byte[] paused = await ReadPixel();
                Assert(paused.Max() - paused.Min() <= 5 && paused.Min() > initial.Min() + 20,
                    $"{engine.Kind} paused initial={string.Join(',', initial)} adjusted={string.Join(',', paused)}");

                byte[] captured = ReadBitmapPixel((await engine.CaptureBitmapAsync(false, cancellationToken: timeout.Token))!);
                Assert(captured.Max() - captured.Min() <= 5 && captured.Min() > initial.Min() + 20,
                    $"{engine.Kind} captured frame did not include the adjustment.");

                color.Reset();
                engine.SetColorAdjustments(color);
                await Task.Delay(400, timeout.Token);
                Assert(PixelDifference(await ReadPixel(), initial) <= 5, $"{engine.Kind} paused reset did not restore the color.");

                engine.Play();
                await Task.Delay(350, timeout.Token);
                engine.SetColorAdjustments(new ColorAdjustments { Contrast = 60 });
                await Task.Delay(350, timeout.Token);
                Assert(PixelDifference(await ReadPixel(), initial) >= 15, $"{engine.Kind} contrast had no effect while playing.");
                engine.SetColorAdjustments(new ColorAdjustments { Hue = 100 });
                await Task.Delay(350, timeout.Token);
                Assert(PixelDifference(await ReadPixel(), initial) >= 15, $"{engine.Kind} hue had no effect while playing.");
                if (engine is VlcCompatibilityEngine)
                {
                    engine.SetColorAdjustments(new ColorAdjustments { Gamma = 180 });
                    await Task.Delay(350, timeout.Token);
                    Assert((await ReadPixel()).Average(value => value) > initial.Average(value => value) + 20,
                        "VLC gamma had no effect while playing.");
                }
                engine.SetColorAdjustments(color);
                await Task.Delay(350, timeout.Token);
                Assert(PixelDifference(await ReadPixel(), initial) <= 5, $"{engine.Kind} playback did not reset the color.");
                Console.WriteLine($"PASS {engine.Kind} paused adjustment, capture, and playback controls");

                static int PixelDifference(byte[] a, byte[] b) => a.Zip(b, (x, y) => Math.Abs(x - y)).Max();

                async Task<byte[]> ReadPixel()
                {
                    BitmapSource? bitmap = engine.VideoSurface is System.Windows.Controls.Grid grid
                        ? grid.Children.OfType<System.Windows.Controls.Image>().Single().Source as BitmapSource
                        : await engine.GrabFrameAsync(timeout.Token);
                    return ReadBitmapPixel(bitmap);
                }

                static byte[] ReadBitmapPixel(BitmapSource? bitmap)
                {
                    if (bitmap is null) throw new Exception("The player did not render a frame.");
                    var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0);
                    byte[] pixel = new byte[3];
                    converted.CopyPixels(new Int32Rect(bitmap.PixelWidth / 2, bitmap.PixelHeight / 2, 1, 1), pixel, 3, 0);
                    return pixel;
                }
            }
            finally
            {
                window.Close();
            }
        }
    }

    private static void TestBlurStrength(string workDir)
    {
        string ffmpeg = AppPaths.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg missing");
        string source = Path.Combine(workDir, "blur-strength.mp4");
        var generated = new FfmpegRunner().RunAsync(ffmpeg, new[]
        {
            "-y", "-f", "lavfi", "-i", "color=black:s=160x96:r=10:d=1",
            "-vf", "drawbox=x=54:y=0:w=106:h=96:color=white:t=fill", "-c:v", "libx264", source
        }).GetAwaiter().GetResult();
        Assert(generated.Success, generated.Message);

        BitmapSource ReadFrame(string path) => MediaEngineBase.GrabFrameViaFfmpegAsync(path, 300, 0).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException("Blur strength test could not decode a frame.");

        var area = new Int32Rect(0, 0, 160, 96);
        var region = new RedactionRegion { PixelBox = area, Style = RedactionStyle.IrreversibleBlur };
        Assert(region.BlurStrength == RedactionBlurStrength.Standard, "The default blur strength changed.");
        BitmapSource original = ReadFrame(source);
        double previousImageContrast = EdgeContrast(original);
        double previousVideoContrast = previousImageContrast;
        var channels = new[] { new FreedomToVideo.Views.RedactedChannelSource(source, 0, 0, "CH1") };
        foreach (RedactionBlurStrength strength in new[] { RedactionBlurStrength.Light, RedactionBlurStrength.Standard, RedactionBlurStrength.Strong })
        {
            region.BlurStrength = strength;
            double imageContrast = EdgeContrast(PrivacyRedactionService.RenderRedactedImage(original, new[] { region }));
            Assert(imageContrast < previousImageContrast, $"Image edge contrast at {strength}: {imageContrast:0.0}, previous {previousImageContrast:0.0}.");
            previousImageContrast = imageContrast;

            string output = Path.Combine(workDir, $"blur-{strength}.mp4");
            var result = AutomaticPersonRedaction.ExportAsync(channels, 1000, output, true,
                (_, _) => Task.FromResult<IReadOnlyList<Int32Rect>>(new[] { area }), null, default, blurStrength: strength)
                .GetAwaiter().GetResult();
            Assert(result == AutomaticPersonRedaction.Outcome.Saved, $"Video was not saved at {strength}.");
            double videoContrast = EdgeContrast(ReadFrame(output));
            Assert(videoContrast < previousVideoContrast, $"Video edge contrast at {strength}: {videoContrast:0.0}, previous {previousVideoContrast:0.0}.");
            previousVideoContrast = videoContrast;
        }

        static double EdgeContrast(BitmapSource bitmap)
        {
            byte[] pixels = new byte[16 * 4 * 20];
            bitmap.CopyPixels(new Int32Rect(46, 38, 16, 20), pixels, 16 * 4, 0);
            double contrast = 0;
            for (int row = 0; row < 20; row++)
                contrast += pixels[(row * 16 + 15) * 4] - pixels[row * 16 * 4];
            return contrast / 20;
        }
    }

    private static void TestAutomaticPersonRedaction(string workDir)
    {
        string ffmpeg = AppPaths.FindFfmpeg()!;
        string source = Path.Combine(workDir, "person_source.mp4");
        var generated = new FfmpegRunner().RunAsync(ffmpeg, new[]
        {
            "-y", "-f", "lavfi", "-i", "testsrc2=s=160x96:r=8:d=2",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
            "-c:v", "libx264", "-c:a", "aac", source
        }).GetAwaiter().GetResult();
        Assert(generated.Success, generated.Message);
        byte[] original = File.ReadAllBytes(source);
        var channels = new[] { new FreedomToVideo.Views.RedactedChannelSource(source, 0, 0, "A") };
        var boxes = new[] { new Int32Rect(0, 0, 80, 60), new Int32Rect(110, 50, 50, 46) };
        int frames = 0;
        string output = Path.Combine(workDir, "person_export.mp4");
        var result = AutomaticPersonRedaction.ExportAsync(channels, 2000, output, false,
            (_, _) => Task.FromResult<IReadOnlyList<Int32Rect>>(++frames > 8 ? boxes : Array.Empty<Int32Rect>()),
            null, default).GetAwaiter().GetResult();
        Assert(result == AutomaticPersonRedaction.Outcome.Saved && frames == 16, $"Expected 16 processed frames, got {frames}");
        var metadata = new FfprobeService().AnalyzeAsync(output).GetAwaiter().GetResult();
        Assert(metadata.HasAudio && Math.Abs(metadata.DurationMs - 2000) <= 125, "Audio or video duration changed.");

        BitmapSource before = MediaEngineBase.GrabFrameViaFfmpegAsync(source, 1500, 0).GetAwaiter().GetResult()!;
        BitmapSource after = MediaEngineBase.GrabFrameViaFfmpegAsync(output, 1500, 0).GetAwaiter().GetResult()!;
        foreach (Int32Rect box in boxes)
        {
            var originalCrop = new CroppedBitmap(before, box);
            var redactedCrop = new CroppedBitmap(after, box);
            Assert(ComputeEdgeSharpness(redactedCrop) < ComputeEdgeSharpness(originalCrop) * 0.8,
                "A late-arriving person or a frame-edge region was not blurred.");
        }

        string gridPath = Path.Combine(workDir, "person_grid.mp4");
        int gridTiles = 0;
        var grid = new[] { channels[0], channels[0] with { OffsetMs = -250, Label = "B" } };
        result = AutomaticPersonRedaction.ExportAsync(grid, 2000, gridPath, true,
            (_, _) =>
            {
                gridTiles++;
                return Task.FromResult<IReadOnlyList<Int32Rect>>(boxes);
            }, null, default).GetAwaiter().GetResult();
        metadata = new FfprobeService().AnalyzeAsync(gridPath).GetAwaiter().GetResult();
        Assert(result == AutomaticPersonRedaction.Outcome.Saved && gridTiles == 32
            && metadata.VideoStreams[0].Width == (Environment.Is64BitProcess ? 1920 : 1280)
            && !metadata.HasAudio && Math.Abs(metadata.DurationMs - 2000) <= 125, "Grid timing, tiles, or audio removal is wrong.");

        string noPeople = Path.Combine(workDir, "no_people.mp4");
        result = AutomaticPersonRedaction.ExportAsync(channels, 2000, noPeople, true,
            (_, _) => Task.FromResult<IReadOnlyList<Int32Rect>>(Array.Empty<Int32Rect>()),
            null, default).GetAwaiter().GetResult();
        Assert(result == AutomaticPersonRedaction.Outcome.NoFaces && !File.Exists(noPeople), "An empty result was published.");

        string failed = Path.Combine(workDir, "person_failed.mp4");
        try
        {
            AutomaticPersonRedaction.ExportAsync(channels, 2000, failed, true,
                (_, _) => throw new InvalidOperationException("Injected detector failure"),
                null, default).GetAwaiter().GetResult();
            throw new Exception("Detector error was swallowed.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Injected detector failure") { }
        Assert(!File.Exists(failed), "A failed export was published.");

        using var cts = new CancellationTokenSource();
        try
        {
            AutomaticPersonRedaction.ExportAsync(channels, 2000, failed, true,
                (_, token) => { cts.Cancel(); token.ThrowIfCancellationRequested(); return Task.FromResult<IReadOnlyList<Int32Rect>>(boxes); },
                null, cts.Token).GetAwaiter().GetResult();
            throw new Exception("Cancellation was swallowed.");
        }
        catch (OperationCanceledException) { }
        Assert(!File.Exists(failed) && !Directory.EnumerateFiles(workDir, ".ftv-*.mp4").Any(),
            "Cancel or failure left a partial export.");
        Assert(original.AsSpan().SequenceEqual(File.ReadAllBytes(source)), "Source video changed.");

        string faceClip = Path.Combine(workDir, "person_face.mp4");
        string face = FindRepoSampleFile("forensics", "synth_face_front.jpg")!;
        generated = new FfmpegRunner().RunAsync(ffmpeg, new[]
        {
            "-y", "-loop", "1", "-framerate", "2", "-i", face, "-t", "1",
            "-vf", "scale=640:-2,pad=iw:ih+96:0:0:gray,drawbox=x=160:y=ih-88:w=120:h=80:color=white:t=fill,drawbox=x=352:y=ih-88:w=120:h=80:color=black:t=fill",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", faceClip
        }).GetAwaiter().GetResult();
        Assert(generated.Success, generated.Message);
        string detectedFace = Path.Combine(workDir, "person_face_blurred.mp4");
        result = AutomaticPersonRedaction.ExportAsync(
            new[] { channels[0] with { SourcePath = faceClip } }, 1000, detectedFace, true).GetAwaiter().GetResult();
        Assert(result == AutomaticPersonRedaction.Outcome.Saved && File.Exists(detectedFace), "The face model did not produce a redacted copy.");
        BitmapSource originalFace = MediaEngineBase.GrabFrameViaFfmpegAsync(faceClip, 0, 0).GetAwaiter().GetResult()!;
        BitmapSource blurredFace = MediaEngineBase.GrabFrameViaFfmpegAsync(detectedFace, 0, 0).GetAwaiter().GetResult()!;
        var detected = FaceDetectorService.Instance.DetectFacesAsync(originalFace, 0.45f).GetAwaiter().GetResult();
        Assert(detected.Count > 0, "The fixture must contain a detected face.");
        var faceBox = detected[0].PixelBox;
        Assert(ComputeEdgeSharpness(new CroppedBitmap(blurredFace, faceBox))
            < ComputeEdgeSharpness(new CroppedBitmap(originalFace, faceBox)) * 0.65, "The face was not blurred.");
        var outsideFace = new Int32Rect(96, originalFace.PixelHeight - 90, 448, 84);
        double initialDetail = ComputeEdgeSharpness(new CroppedBitmap(originalFace, outsideFace));
        double savedDetail = ComputeEdgeSharpness(new CroppedBitmap(blurredFace, outsideFace));
        Assert(initialDetail > 0 && Math.Abs(savedDetail - initialDetail) < initialDetail * 0.15,
            $"Detail outside the face was changed by the blur ({initialDetail:0.000} to {savedDetail:0.000}).");

        string variableRate = Path.Combine(workDir, "person_vfr.mp4");
        generated = new FfmpegRunner().RunAsync(ffmpeg, new[]
        {
            "-y", "-f", "lavfi", "-i", "testsrc2=s=160x96:r=16:d=2",
            "-itsoffset", "0.25", "-f", "lavfi", "-i", "sine=frequency=440:duration=1.75",
            "-vf", "select='not(eq(mod(n,3),1))'", "-fps_mode", "vfr",
            "-c:v", "libx264", "-c:a", "aac", variableRate
        }).GetAwaiter().GetResult();
        Assert(generated.Success, generated.Message);
        string fixedRate = Path.Combine(workDir, "person_cfr.mp4");
        result = AutomaticPersonRedaction.ExportAsync(
            new[] { channels[0] with { SourcePath = variableRate } }, 2000, fixedRate, false,
            (_, _) => Task.FromResult<IReadOnlyList<Int32Rect>>(boxes), null, default).GetAwaiter().GetResult();
        Assert(result == AutomaticPersonRedaction.Outcome.Saved, "VFR export failed.");
        var cfr = new FfprobeService().AnalyzeAsync(fixedRate).GetAwaiter().GetResult();
        Assert(!cfr.VideoStreams[0].IsVariableFrameRate && cfr.HasAudio && Math.Abs(cfr.DurationMs - 2000) <= 150,
            "VFR export did not maintain the timeline on conversion to CFR.");
        var timestamps = new FfmpegRunner().RunAsync(AppPaths.FindFfprobe()!, new[]
        {
            "-v", "error", "-select_streams", "a:0", "-show_entries", "stream=start_time",
            "-of", "default=noprint_wrappers=1:nokey=1", fixedRate
        }).GetAwaiter().GetResult();
        Assert(timestamps.Success && double.TryParse(timestamps.StandardOutput.Trim(), CultureInfo.InvariantCulture, out double delay)
            && Math.Abs(delay - 0.25) < 0.08, "The delayed audio track fell out of sync.");
    }

    private static void TestRedactionReview(string workDir)
    {
        string source = Path.Combine(workDir, "person_source.mp4");
        string draft = Path.Combine(workDir, "review_draft.mp4");
        string output = Path.Combine(workDir, "reviewed_final.mp4");
        var channels = new[] { new FreedomToVideo.Views.RedactedChannelSource(source, 0, 0, "front") };
        var outcome = AutomaticPersonRedaction.ExportAsync(channels, 2000, draft, false,
            (_, _) => Task.FromResult<IReadOnlyList<Int32Rect>>(Array.Empty<Int32Rect>()),
            null, default, 500, 1500, keepUndetectedDraft: true).GetAwaiter().GetResult();
        Assert(outcome == AutomaticPersonRedaction.Outcome.NoFaces && File.Exists(draft),
            "No detection must still allow local manual review.");
        Assert(!File.Exists(output), "An unreviewed draft was published.");
        var masks = new[]
        {
            new AutomaticPersonRedaction.ReviewMask(new Int32Rect(0, 0, 100, 80), 0.4, 0.8)
        };
        AutomaticPersonRedaction.PublishReviewedAsync(draft, output, masks, default).GetAwaiter().GetResult();
        var metadata = new FfprobeService().AnalyzeAsync(output).GetAwaiter().GetResult();
        Assert(metadata.HasAudio && Math.Abs(metadata.DurationMs - 1000) <= 125,
            "The review output must respect the selected range and audio setting.");
        Assert(ReadPixel(output, 625).Max() < 12, "The timed manual mask was not baked into the saved MP4.");
        Assert(ReadPixel(output, 125).Max() > 35, "A frame outside the correction range was covered.");
        string copy = Path.Combine(workDir, "reviewed_copy.mp4");
        AutomaticPersonRedaction.PublishReviewedAsync(draft, copy, Array.Empty<AutomaticPersonRedaction.ReviewMask>(), default)
            .GetAwaiter().GetResult();
        Assert(File.ReadAllBytes(draft).AsSpan().SequenceEqual(File.ReadAllBytes(copy)),
            "An unmodified review should preserve the draft bit for bit.");

        static byte[] ReadPixel(string path, int ms)
        {
            var frame = MediaEngineBase.GrabFrameViaFfmpegAsync(path, ms, 0).GetAwaiter().GetResult()!;
            var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Bgr24, null, 0);
            byte[] pixel = new byte[3];
            bitmap.CopyPixels(new Int32Rect(40, 40, 1, 1), pixel, 3, 0);
            return pixel;
        }
    }

    private static void TestColorExport(string workDir)
    {
        var adjustments = new ColorAdjustments { Brightness = 38, Saturation = -100 };
        byte[] patch = { 25, 70, 100, 255 };
        adjustments.ApplyToBgra(patch, 1, 1, 4);
        Assert(patch[0] == patch[1] && patch[1] == patch[2] && patch[0] > 100, "VLC color transform has the wrong direction.");

        string source = Path.Combine(workDir, "color_source.mp4");
        string adjusted = Path.Combine(workDir, "color_adjusted.mp4");
        var result = new FfmpegRunner().RunAsync(AppPaths.FindFfmpeg()!, new[]
        {
            "-y", "-f", "lavfi", "-i", "color=c=0x644619:s=160x96:r=12:d=2",
            "-c:v", "libx264", source
        }).GetAwaiter().GetResult();
        Assert(result.Success, result.Message);

        byte[] Original() => Pixel(MediaEngineBase.GrabFrameViaFfmpegAsync(source, 500, 0).GetAwaiter().GetResult()!);
        byte[] initial = Original();
        var processor = new ProprietaryFormatProcessor();
        ProcessingResult saved = processor.ExportSegmentAsync(source, adjusted, 250, 1250,
            adjustments: adjustments).GetAwaiter().GetResult();
        Assert(saved.Success && !saved.UsedRemux, saved.Message);
        byte[] output = Pixel(MediaEngineBase.GrabFrameViaFfmpegAsync(adjusted, 250, 0).GetAwaiter().GetResult()!);
        byte[] capture = Pixel(MediaEngineBase.GrabFrameViaFfmpegAsync(source, 500, 0,
            videoFilter: adjustments.ToFfmpegFilter()).GetAwaiter().GetResult()!);
        Assert(output.Max() - output.Min() <= 3 && output.Min() > initial.Max(), "Color settings did not reach the saved video.");
        Assert(output.Zip(capture, (a, b) => Math.Abs(a - b)).Max() <= 4, "Capture and video colors differ.");
        adjustments.Reset();
        string neutral = Path.Combine(workDir, "color_neutral.mp4");
        saved = processor.ExportSegmentAsync(source, neutral, 0, 1000, adjustments: adjustments).GetAwaiter().GetResult();
        Assert(saved.Success && saved.UsedRemux && initial.SequenceEqual(Original()), "Neutral settings altered the source or bypassed stream copy.");

        static byte[] Pixel(BitmapSource bitmap)
        {
            var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0);
            byte[] pixel = new byte[3];
            converted.CopyPixels(new Int32Rect(40, 40, 1, 1), pixel, 3, 0);
            return pixel;
        }
    }

    private static void RunTest(string name, Action action)
    {
        try
        {
            action();
            _passed++;
            Console.WriteLine($"PASS  {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"FAIL  {name} :: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void TestTurnSignalAndBrake()
    {
        // 30 frames at 10 Hz (3.0 s): amber blinks at 1.5 Hz, red brake turns on at t = 1.5 s
        var blinkFrames = new List<SampledVideoFrame>();
        var steadyFrames = new List<SampledVideoFrame>();
        var lampRoi = new Int32Rect(100, 100, 60, 40);

        for (int i = 0; i < 30; i++)
        {
            double ts = i * 0.1;
            bool amberOn = Math.Sin(2.0 * Math.PI * 1.5 * ts) > 0;
            bool brakeOn = ts >= 1.5;

            BitmapSource bFrame = DrawSolidPatchFrame(320, 240, new[]
            {
                (new Rect(100, 100, 60, 40), amberOn ? Color.FromRgb(255, 165, 0) : Color.FromRgb(40, 35, 30)),
                (new Rect(110, 105, 25, 25), brakeOn ? Color.FromRgb(255, 20, 20) : Color.FromRgb(40, 20, 20))
            });
            blinkFrames.Add(new SampledVideoFrame(i, ts, bFrame));

            BitmapSource sFrame = DrawSolidPatchFrame(320, 240, new[]
            {
                (new Rect(100, 100, 60, 40), Color.FromRgb(50, 45, 40))
            });
            steadyFrames.Add(new SampledVideoFrame(i, ts, sFrame));
        }

        SignalLampAnalysisResult pos = ViolationAssistService.AnalyzeLampSignalsAsync(blinkFrames, lampRoi).GetAwaiter().GetResult();
        Assert(pos.BlinkDetected, $"Expected 1.5 Hz blink detection, got false (Hz={pos.PeakBlinkHz:0.00}, ratio={pos.BlinkBandPowerRatio:0.00})");
        Assert(pos.PeakBlinkHz is >= 1.25 and <= 1.75, $"Unexpected PeakBlinkHz={pos.PeakBlinkHz:0.00}");
        Assert(pos.BrakeOnsetSec is >= 1.2 and <= 1.8, $"Unexpected BrakeOnsetSec={pos.BrakeOnsetSec}");

        SignalLampAnalysisResult neg = ViolationAssistService.AnalyzeLampSignalsAsync(steadyFrames, lampRoi).GetAwaiter().GetResult();
        Assert(!neg.BlinkDetected, "Steady unlit lamp falsely flagged as blinking.");
    }

    private static void TestLaneCrossing()
    {
        var frames = new List<SampledVideoFrame>();
        for (int i = 0; i < 20; i++)
        {
            double ts = i * 0.1;
            double carX = 80 + i * 11; // moves right across center yellow line at x=200
            BitmapSource bmp = DrawSolidPatchFrame(400, 240, new[]
            {
                (new Rect(197, 40, 7, 200), Color.FromRgb(255, 210, 0)), // solid yellow centerline
                (new Rect(carX, 110, 44, 34), Color.FromRgb(30, 110, 220))
            });
            frames.Add(new SampledVideoFrame(i, ts, bmp));
        }

        var line = ViolationAssistService.DetectYellowLaneLines(frames[0].Bitmap);
        Assert(line is not null, "Yellow lane Hough detector failed to detect clear yellow line.");

        LineCrossingResult cross = ViolationAssistService.AnalyzeLineCrossingAsync(
            frames, new Point(200, 40), new Point(200, 240), new Int32Rect(80, 110, 44, 34)).GetAwaiter().GetResult();
        Assert(cross.Crossed, "Expected car trajectory crossing yellow centerline.");
        Assert(cross.FirstCrossingSec is >= 0.7 and <= 1.3, $"Unexpected crossing time {cross.FirstCrossingSec}");

        static LineCrossingSample[] Contacts(params double[] positions) => positions
            .Select((y, index) => new LineCrossingSample(index * 0.5, new Point(0, y), 0))
            .ToArray();
        LineCrossingSample[] otherVehicle = Contacts(100, 100, 100, 100, 100, 100, 100);
        Assert(ViolationAssistService.FindImageOrderChange(
            Contacts(85, 85, 85, 101, 110, 112, 114), otherVehicle) == 2,
            "Sustained change in image order should be reported at its first sample.");
        Assert(ViolationAssistService.FindImageOrderChange(
            Contacts(85, 85, 85, 113, 85, 85, 85), otherVehicle) is null,
            "One tracking outlier must not count as an order change.");

        var logits = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(new[] { 1, 8, 288, 512 });
        logits.Buffer.Span.Fill(-8);
        Assert(RoadSceneDetector.Decode(logits) == default, "An empty scene must not generate marking geometry.");
        for (int y = 180; y < 201; y++)
            for (int x = 180; x < 320; x++)
                logits[0, 2, y, x] = 8;
        for (int y = 250; y < 270; y++)
            for (int x = 25; x < 175; x++)
                logits[0, 2, y, x] = 8;
        for (int y = 215; y < 218; y++)
            for (int x = 150; x < 360; x++)
                logits[0, 1, y, x] = 8;
        RoadSceneGeometry geometry = RoadSceneDetector.Decode(logits);
        Assert(geometry.Crosswalk == new Rect(180 / 512.0, 180 / 288.0, 140 / 512.0, 21 / 288.0),
            "Crosswalk decoding should select the central marking and exclude the side-road marking.");
        Assert(geometry.StopLine == new Rect(150 / 512.0, 215 / 288.0, 210 / 512.0, 3 / 288.0),
            "Stop-line decoding must retain the source-normalized marking bounds.");
        // Same scene from a 640x352 model: the decoder follows the tensor size and scales its thresholds.
        var big = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(new[] { 1, 8, 352, 640 });
        big.Buffer.Span.Fill(-8);
        for (int y = 220; y < 246; y++)
            for (int x = 225; x < 400; x++)
                big[0, 2, y, x] = 8;
        for (int y = 263; y < 267; y++)
            for (int x = 188; x < 450; x++)
                big[0, 1, y, x] = 8;
        RoadSceneGeometry bigGeometry = RoadSceneDetector.Decode(big);
        Assert(bigGeometry.Crosswalk == new Rect(225 / 640.0, 220 / 352.0, 175 / 640.0, 26 / 352.0) &&
               bigGeometry.StopLine == new Rect(188 / 640.0, 263 / 352.0, 262 / 640.0, 4 / 352.0),
            "640x352 logits must decode to the same normalized crosswalk and stop line.");
        RoadSceneDetector.Decode(logits);   // back to 512x288 for the checks below
        var reference = (new Point(0.5, 0.5), new Point(0.5, 0.9));
        for (int y = 150; y < 220; y++)
        {
            logits[0, 0, y, 256] = 8;
            logits[0, 7, y, 256] = 8;
        }
        Assert(RoadSceneDetector.Decode(logits, reference).YellowLaneDashed is null,
            "A dotted line without yellow classification must not influence the center-line rule.");
        for (int y = 150; y < 220; y++)
            logits[0, 4, y, 256] = 8;
        Assert(RoadSceneDetector.Decode(logits, reference).YellowLaneDashed is true,
            "Aligned yellow dotted pixels should corroborate the center-line style.");
    }

    private static void TestTrafficLightSync()
    {
        var frames = new List<SampledVideoFrame>();
        var roi = new Int32Rect(140, 40, 40, 90);
        for (int i = 0; i < 20; i++)
        {
            double ts = i * 0.1;
            Color light = ts >= 1.0 ? Color.FromRgb(255, 20, 20) : Color.FromRgb(20, 235, 60);
            BitmapSource bmp = DrawSolidPatchFrame(320, 240, new[]
            {
                (new Rect(145, 50, 30, 70), light)
            });
            frames.Add(new SampledVideoFrame(i, ts, bmp));
        }

        TrafficLightSyncResult res = ViolationAssistService.AnalyzeTrafficLightSyncAsync(frames, roi, stopLinePassSec: 1.50)
            .GetAwaiter().GetResult();
        Assert(res.RedOnsetSec is >= 0.9 and <= 1.1, $"Expected RedOnsetSec ~1.0, got {res.RedOnsetSec}");
        Assert(res.DeltaAfterRedSec is >= 0.4 and <= 0.6, $"Expected DeltaAfterRedSec ~0.5, got {res.DeltaAfterRedSec}");
    }

    private static void TestHomographySpeed()
    {
        // Known projective trapezoid: TL(140,120), TR(260,120), BR(320,360), BL(80,360) -> 3.25m x 8.0m
        Point[] img4 =
        {
            new(140, 120),
            new(260, 120),
            new(320, 360),
            new(80, 360)
        };
        HomographyCalibration cal = HomographyMeasurementService.Calibrate(img4, 3.25, 8.0);
        Assert(cal.ReprojectionErrorPx < 0.5, $"High reprojection error {cal.ReprojectionErrorPx:0.00}px");

        // Move across the calibrated 8.0m length in 0.5333s => exactly 54.0 km/h
        Point pStart = new(200, 360);
        Point pEnd = new(200, 120);
        var samples = new List<(double, Point)>
        {
            (0.0, pStart),
            (8.0 / 15.0, pEnd)
        };

        BitmapSource bg = DrawSolidPatchFrame(400, 400, new[] { (new Rect(140, 120, 120, 240), Colors.DimGray) });
        BitmapSource bev = HomographyMeasurementService.RenderBirdEyeView(bg, cal, 240, 320);
        HomographyMeasurementResult res = HomographyMeasurementService.MeasureTrajectory(cal, samples, birdEyeBitmap: bev);
        Assert(Math.Abs(res.AverageSpeedKmh - 54.0) <= 3.0, $"Expected ~54 km/h, got {res.AverageSpeedKmh:0.0} km/h");
        Assert(res.BirdEyeBitmap is { PixelWidth: 240, PixelHeight: 320 }, "Bird's-eye view bitmap invalid.");
    }

    private static void TestLensUndistortion()
    {
        BitmapSource grid = DrawSolidPatchFrame(320, 240, new[]
        {
            (new Rect(40, 40, 240, 160), Colors.White)
        });
        LensDistortionParams lens = LensDistortionParams.FromPreset(LensDistortionPreset.Wide150);
        BitmapSource undist = LensUndistortionService.UndistortBitmap(grid, lens);
        Assert(undist.PixelWidth == 320 && undist.PixelHeight == 240, "Undistorted image size mismatch.");
        Point mapped = LensUndistortionService.MapDistortedToUndistorted(new Point(280, 200), 320, 240, lens);
        Assert(mapped.X > 280, $"Expected barrel undistortion corner expansion, got {mapped.X:0.1}");
    }

    private static void TestMultiFrameAndDeblur()
    {
        // Render 9 noisy subpixel-shifted Korean plate frames ("123가 4567")
        var frames = new List<BitmapSource>();
        var rng = new Random(42);
        for (int f = 0; f < 9; f++)
        {
            double ox = (f % 3 - 1) * 0.6;
            double oy = (f / 3 - 1) * 0.4;
            BitmapSource clean = RenderKoreanPlateBitmap("123가 4567", 280, 80, ox, oy);
            frames.Add(AddSaltPepperAndGaussianNoise(clean, rng, sigma: 18));
        }

        MultiFrameStackResult stacked = MultiFrameRestorationService.StackAlignedFramesAsync(
            frames, new Int32Rect(10, 8, 260, 64), useMedian: true, upscaleFactor: 2).GetAwaiter().GetResult();
        Assert(stacked.AlignedFrameCount == 9, $"Expected 9 aligned frames, got {stacked.AlignedFrameCount}");

        PlateOcrResult ocr = KoreanPlateOcrService.Instance.RecognizeAsync(stacked.StackedBitmap).GetAwaiter().GetResult();
        Assert(ocr.RecognizedText.Replace(" ", "") == "123가4567", $"Expected OCR '123가 4567' after stacking, got '{ocr.RecognizedText}'");

        // Motion deblur check: apply synthetic 7px horizontal smear, verify Wiener deconvolution restores contrast/sharpness
        BitmapSource cleanPlate = RenderKoreanPlateBitmap("123가 4567", 280, 80, 0, 0);
        BitmapSource smeared = ApplyHorizontalBlur(cleanPlate, 7);
        double blurGrad = ComputeEdgeSharpness(smeared);
        BitmapSource deblurred = MultiFrameRestorationService.ApplyMotionDeconvolution(
            smeared, new MotionDeblurOptions(true, AngleDegrees: 0, LengthPixels: 7, UseWiener: true, NoiseToSignalRatio: 0.03));
        double restGrad = ComputeEdgeSharpness(deblurred);
        Assert(restGrad > blurGrad * 1.15, $"Expected Wiener deblur sharpness increase (blur={blurGrad:0.00}, rest={restGrad:0.00})");
    }

    private static void TestAudioForensics()
    {
        const int sr = 16000;
        float[] pcm = new float[sr * 5]; // 5 seconds
        // Low-frequency impact burst at t = 2.0s (120 Hz)
        for (int i = 0; i < sr / 6; i++)
        {
            double env = Math.Exp(-i / 600.0);
            pcm[2 * sr + i] = (float)(0.85 * env * Math.Sin(2.0 * Math.PI * 120.0 * i / sr));
        }
        // Horn tone at t = 4.0s (440 Hz)
        for (int i = 0; i < sr / 3; i++)
        {
            pcm[4 * sr + i] = (float)(0.65 * Math.Sin(2.0 * Math.PI * 440.0 * i / sr));
        }

        AudioAnalysisResult res = AudioForensicsService.AnalyzePcmAsync(pcm, sr, 0.0).GetAwaiter().GetResult();
        bool hasImpact = res.Peaks.Any(p => p.Kind.Contains("충격") && Math.Abs(p.TimestampSec - 2.0) <= 0.20);
        bool hasHorn = res.Peaks.Any(p => p.Kind.Contains("경적") && Math.Abs(p.TimestampSec - 4.0) <= 0.25);
        Assert(hasImpact, "Missing audio impact peak around 2.0s");
        Assert(hasHorn, "Missing 440Hz horn peak around 4.0s");
    }

    private static void TestTemporalForensics(string workDir)
    {
        string ffmpeg = AppPaths.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg missing");
        string cleanMp4 = Path.Combine(workDir, "clean_temporal.mp4");

        // Normal clip
        RunFfmpegSync(ffmpeg, $"-loglevel error -y -f lavfi -i testsrc=duration=3:size=320x240:rate=30 -c:v libx264 -pix_fmt yuv420p -g 15 \"{cleanMp4}\"");
        TemporalForensicsResult cleanRes = TemporalForensicsService.AnalyzeAsync(cleanMp4).GetAwaiter().GetResult();
        Assert(cleanRes.TotalVideoPackets >= 80, $"Unexpected low packet count: {cleanRes.TotalVideoPackets}");

        // Generate clip with an intentional freeze/duplicate block + GOP jump via concat
        string seg1 = Path.Combine(workDir, "seg1.mp4");
        string seg2 = Path.Combine(workDir, "seg2.mp4");
        string concatList = Path.Combine(workDir, "concat.txt");
        string tamperedMp4 = Path.Combine(workDir, "spliced.mp4");

        RunFfmpegSync(ffmpeg, $"-loglevel error -y -f lavfi -i testsrc=duration=1.5:size=320x240:rate=30 -c:v libx264 -pix_fmt yuv420p -g 30 \"{seg1}\"");
        RunFfmpegSync(ffmpeg, $"-loglevel error -y -f lavfi -i smptebars=duration=1.5:size=320x240:rate=30 -c:v libx264 -pix_fmt yuv420p -g 5 \"{seg2}\"");
        File.WriteAllLines(concatList, new[] { $"file '{seg1}'", $"file '{seg2}'" });
        RunFfmpegSync(ffmpeg, $"-loglevel error -y -f concat -safe 0 -i \"{concatList}\" -c copy \"{tamperedMp4}\"");

        IReadOnlyList<SampledVideoFrame> seq = VideoFrameSequenceExtractor.ExtractRangeFramesAsync(tamperedMp4, 0, 3000, 10, 40)
            .GetAwaiter().GetResult();
        TemporalForensicsResult splicedRes = TemporalForensicsService.AnalyzeAsync(tamperedMp4, seq).GetAwaiter().GetResult();
        Assert(splicedRes.Findings.Count > 0, "Expected GOP/cut anomaly findings on spliced video.");
    }

    private static void TestPrivacyRedaction(string workDir)
    {
        string ffmpeg = AppPaths.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg missing");
        string srcMp4 = Path.Combine(workDir, "src_redact.mp4");
        string outMp4 = Path.Combine(workDir, "out_redact.mp4");
        RunFfmpegSync(ffmpeg, $"-loglevel error -y -f lavfi -i testsrc=duration=2:size=320x240:rate=15 -c:v libx264 -pix_fmt yuv420p \"{srcMp4}\"");

        BitmapSource plateImg = RenderKoreanPlateBitmap("123가 4567", 320, 240, 0, 0);
        var regs = new List<RedactionRegion>
        {
            new() { Index = 1, PixelBox = new Int32Rect(40, 60, 240, 110), Label = "테스트 마스킹", Style = RedactionStyle.Mosaic }
        };
        BitmapSource redacted = PrivacyRedactionService.RenderRedactedImage(plateImg, regs);
        Assert(ComputeEdgeSharpness(redacted) < ComputeEdgeSharpness(plateImg) * 0.85, "Mosaic did not reduce high-frequency detail.");

        FfmpegRunner.Result vidRes = PrivacyRedactionService.ExportRedactedVideoAsync(srcMp4, 0, 1500, regs, outMp4).GetAwaiter().GetResult();
        Assert(vidRes.Success && File.Exists(outMp4) && new FileInfo(outMp4).Length > 2000,
            $"Redacted MP4 export failed: {vidRes.Message}");
    }

    private static void TestReferencePdf(string workDir)
    {
        string pdfPath = Path.Combine(workDir, "ref_test.pdf");
        var req = new ForensicReferenceReportRequest
        {
            FileName = "sample_dashcam.mp4",
            FilePath = @"C:\Evidence\sample_dashcam.mp4",
            Session = new ForensicSessionBundle
            {
                PlateSummary = "123가 4567 (자가용 흰색, 다중프레임 정합 복원)",
                LampAnalysis = new SignalLampAnalysisResult { Summary = "1.50Hz 방향지시등 점멸 신호 검출" }
            },
            OperatorNote = "검토용 참고자료 자동 생성 검증",
            IncludeMetadata = true,
            IncludeViolationSummary = true,
            IncludeAcademicReferences = true
        };

        ForensicReferencePdfExporter.Export(req, pdfPath);
        Assert(File.Exists(pdfPath), "Reference PDF not created.");
        byte[] bytes = File.ReadAllBytes(pdfPath);
        Assert(bytes.Length > 4000, $"Reference PDF unexpectedly small: {bytes.Length} bytes");
        string header = Encoding.ASCII.GetString(bytes, 0, Math.Min(8, bytes.Length));
        Assert(header.StartsWith("%PDF-"), $"Invalid PDF header: {header}");
    }

    private static void TestAcademicCatalog()
    {
        Assert(AcademicReferences.All.Count >= 14, $"Expected >= 14 academic references, got {AcademicReferences.All.Count}");
        foreach (AcademicReference r in AcademicReferences.All)
        {
            Assert(!string.IsNullOrWhiteSpace(r.Category) &&
                   !string.IsNullOrWhiteSpace(r.FeatureName) &&
                   !string.IsNullOrWhiteSpace(r.Citation) &&
                   !string.IsNullOrWhiteSpace(r.AppliedModule),
                "Incomplete academic reference entry.");
        }
        Assert(AcademicReferences.DisclaimerText.Contains("참고자료"), "Disclaimer must clarify reference-only usage.");
        Assert(AcademicReferences.FormatAllCitations().Length > 500, "Formatted bibliography unexpectedly short.");
    }

    private static string ResolveRepoRoot()
    {
        string? cur = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(cur))
        {
            if (File.Exists(Path.Combine(cur, "FreedomToVideo.sln"))) return cur;
            cur = Path.GetDirectoryName(cur);
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void TestYoloxRoadScene()
    {
        var bmp = LoadFrozenBitmap(FindRepoSampleFile("forensics", "anonymized-road.png")
            ?? throw new FileNotFoundException("Missing anonymized road fixture."));

        IReadOnlyList<RoadObjectDetection> dets = RoadObjectDetectorService.Instance
            .DetectTrafficObjectsAsync(bmp, 0.35f).GetAwaiter().GetResult();
        int vehicleCount = dets.Count(d => d.IsVehicle);
        Assert(vehicleCount >= 2, $"Expected >= 2 vehicles in street scene, got {vehicleCount}");
    }

    private static void TestCrosswalkPedestrian()
    {
        var bmp = LoadFrozenBitmap(FindRepoSampleFile("forensics", "anonymized-road.png")
            ?? throw new FileNotFoundException("Missing anonymized road fixture."));

        // Check if real photo has pedestrians; if present, run directly over full road/shelter band
        var dets = RoadObjectDetectorService.Instance.DetectTrafficObjectsAsync(bmp, 0.30f).GetAwaiter().GetResult();
        int pedCount = dets.Count(d => d.IsPedestrian);
        var frames = new List<SampledVideoFrame>
        {
            new(0, 0.0, bmp),
            new(1, 0.2, bmp),
            new(2, 0.4, bmp)
        };
        var zone = new Int32Rect(0, (int)(bmp.PixelHeight * 0.45), bmp.PixelWidth, (int)(bmp.PixelHeight * 0.50));
        CrosswalkPedestrianResult res = MajorViolationAssistService.AnalyzeCrosswalkPedestrianAsync(frames, zone, isSchoolZone: true)
            .GetAwaiter().GetResult();
        Assert(res.PedestrianDetectedFrames == (pedCount > 0 ? 3 : 0),
            $"Crosswalk pedestrian count mismatch: pedCount={pedCount}, detectedFrames={res.PedestrianDetectedFrames}");
        if (pedCount > 0)
            Assert(res.OverlapRiskFrames > 0, "Expected overlap risk when pedestrian & vehicles share zone.");
    }

    private static void TestFullStopCheck()
    {
        // Case A: Non-stop crossing at constant 150 px/s across y=140
        var noStopFrames = new List<SampledVideoFrame>();
        for (int i = 0; i < 12; i++)
        {
            double ts = i * 0.1;
            double carY = 200 - i * 14;
            noStopFrames.Add(new SampledVideoFrame(i, ts, DrawSolidPatchFrame(320, 260, new[] { (new Rect(130, carY, 50, 40), Colors.SteelBlue) })));
        }
        FullStopCheckResult noStop = MajorViolationAssistService.AnalyzeFullStopBeforeLineAsync(
            noStopFrames, new Point(40, 140), new Point(280, 140), new Int32Rect(130, 200, 50, 40)).GetAwaiter().GetResult();
        Assert(!noStop.StoppedBeforeLine, $"Expected non-stop crossing, got StoppedBeforeLine=true (dur={noStop.StopDurationSec:0.00}s)");

        // Case B: Vehicle holds still for 0.6s (frames 2..8) before crossing y=140
        var stopFrames = new List<SampledVideoFrame>();
        for (int i = 0; i < 14; i++)
        {
            double ts = i * 0.1;
            double carY = i switch { <= 2 => 200 - i * 10, <= 8 => 180, _ => 180 - (i - 8) * 18 };
            stopFrames.Add(new SampledVideoFrame(i, ts, DrawSolidPatchFrame(320, 260, new[] { (new Rect(130, carY, 50, 40), Colors.SteelBlue) })));
        }
        FullStopCheckResult stopped = MajorViolationAssistService.AnalyzeFullStopBeforeLineAsync(
            stopFrames, new Point(40, 140), new Point(280, 140), new Int32Rect(130, 200, 50, 40)).GetAwaiter().GetResult();
        Assert(stopped.StoppedBeforeLine && stopped.StopDurationSec >= 0.4,
            $"Expected full-stop detection, got Stopped={stopped.StoppedBeforeLine} dur={stopped.StopDurationSec:0.00}s");
    }

    private static void TestSpeedLimit20Over()
    {
        Point[] img4 = { new(140, 120), new(260, 120), new(320, 360), new(80, 360) };
        HomographyCalibration cal = HomographyMeasurementService.Calibrate(img4, 3.25, 8.0);
        var samples = new List<(double, Point)> { (0.0, new Point(200, 360)), (8.0 / 15.0, new Point(200, 120)) }; // 54 km/h
        HomographyMeasurementResult res = HomographyMeasurementService.MeasureTrajectory(cal, samples, speedLimitKmh: 30.0);
        Assert(res.Over20KmhSuspected && res.LowerBoundOver20Kmh,
            $"Expected +20km/h over 30km/h limit flag (avg={res.AverageSpeedKmh:0.0}, excess={res.ExcessOverLimitKmh:0.0})");
    }

    private static void TestCargoDropAndOpenDoor()
    {
        // Cargo drop: bright parcel falls from y=60 down to y=170 inside ROI (80,50,120,160)
        var cargoFrames = new List<SampledVideoFrame>();
        var cargoRoi = new Int32Rect(80, 50, 120, 160);
        for (int i = 0; i < 8; i++)
        {
            double ts = i * 0.12;
            var patches = i == 0
                ? Array.Empty<(Rect, Color)>()
                : new[] { (new Rect(120, 55 + i * 16, 30, 24), Colors.Orange) };
            cargoFrames.Add(new SampledVideoFrame(i, ts, DrawSolidPatchFrame(320, 240, patches)));
        }
        CargoDropResult drop = MajorViolationAssistService.AnalyzeCargoDropAsync(cargoFrames, cargoRoi).GetAwaiter().GetResult();
        Assert(drop.DropDetected && drop.DownwardMotionPx >= 20,
            $"Expected cargo drop detection (detected={drop.DropDetected}, dy={drop.DownwardMotionPx:0.0})");

        // Open-door departure: vehicle drives right while bright door patch protrudes out
        var doorFrames = new List<SampledVideoFrame>();
        for (int i = 0; i < 8; i++)
        {
            double ts = i * 0.1;
            double vx = 60 + i * 12;
            var list = new List<(Rect, Color)> { (new Rect(vx, 80, 80, 60), Colors.DarkSlateGray) };
            if (i >= 2) list.Add((new Rect(vx + 20, 85, 25, 35), Colors.White)); // door opened
            doorFrames.Add(new SampledVideoFrame(i, ts, DrawSolidPatchFrame(320, 220, list.ToArray())));
        }
        OpenDoorDepartureResult doorRes = MajorViolationAssistService.AnalyzeOpenDoorDepartureAsync(
            doorFrames, new Int32Rect(78, 84, 30, 40), new Int32Rect(60, 80, 80, 60)).GetAwaiter().GetResult();
        Assert(doorRes.RiskDetected, $"Expected open-door departure detection (motion={doorRes.VehicleMotionPx:0.0})");
    }

    private static void TestWeavingBehavior()
    {
        var zigZag = new List<SampledVideoFrame>();
        for (int i = 0; i < 20; i++)
        {
            double ts = i * 0.1;
            double cx = 140 + Math.Sin(i * 0.85) * 35.0; // clear multi-cycle lateral weaving
            zigZag.Add(new SampledVideoFrame(i, ts, DrawSolidPatchFrame(340, 200, new[] { (new Rect(cx, 80, 48, 36), Colors.CornflowerBlue) })));
        }
        WeavingBehaviorResult wRes = MajorViolationAssistService.AnalyzeWeavingAsync(zigZag, new Int32Rect(140, 80, 48, 36))
            .GetAwaiter().GetResult();
        Assert(wRes.IrregularWeavingSuspected && wRes.OscillationCount >= 2,
            $"Expected lateral weaving detection (osc={wRes.OscillationCount}, ptp={wRes.PeakToPeakPx:0.0})");
    }

    private static void RunFfmpegSync(string exe, string argLine)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exe, argLine)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        using var proc = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch ffmpeg");
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30000);
        if (proc.ExitCode != 0) throw new InvalidOperationException("FFmpeg failed: " + err);
    }

    private static BitmapSource DrawSolidPatchFrame(int w, int h, (Rect Box, Color Color)[] patches)
    {
        var vis = new DrawingVisual();
        using (DrawingContext dc = vis.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, w, h));
            foreach (var (box, c) in patches)
                dc.DrawRectangle(new SolidColorBrush(c), null, box);
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(vis);
        rtb.Freeze();
        return rtb;
    }

    private static BitmapSource RenderKoreanPlateBitmap(string plateText, int w, int h, double offsetX, double offsetY)
    {
        var vis = new DrawingVisual();
        using (DrawingContext dc = vis.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(40, 44, 52)), null, new Rect(0, 0, w, h));
            dc.DrawRectangle(Brushes.White, new Pen(Brushes.Black, 3), new Rect(14 + offsetX, 10 + offsetY, w - 28, h - 20));
            var tf = new Typeface(new FontFamily("Malgun Gothic"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            var ft = new FormattedText(plateText, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, tf, 34, Brushes.Black, 1.0);
            dc.DrawText(ft, new Point((w - ft.Width) * 0.5 + offsetX, (h - ft.Height) * 0.5 + offsetY));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(vis);
        rtb.Freeze();
        return rtb;
    }

    private static BitmapSource AddSaltPepperAndGaussianNoise(BitmapSource src, Random rng, int sigma)
    {
        var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = conv.PixelWidth, h = conv.PixelHeight;
        byte[] buf = new byte[w * h * 4];
        conv.CopyPixels(buf, w * 4, 0);
        for (int i = 0; i < buf.Length; i += 4)
        {
            int n = rng.Next(-sigma, sigma + 1);
            buf[i] = (byte)Math.Clamp(buf[i] + n, 0, 255);
            buf[i + 1] = (byte)Math.Clamp(buf[i + 1] + n, 0, 255);
            buf[i + 2] = (byte)Math.Clamp(buf[i + 2] + n, 0, 255);
        }
        BitmapSource outBmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buf, w * 4);
        outBmp.Freeze();
        return outBmp;
    }

    private static BitmapSource ApplyHorizontalBlur(BitmapSource src, int length)
    {
        var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = conv.PixelWidth, h = conv.PixelHeight, stride = w * 4;
        byte[] buf = new byte[stride * h];
        byte[] dst = new byte[stride * h];
        conv.CopyPixels(buf, stride, 0);
        int half = length / 2;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int s0 = 0, s1 = 0, s2 = 0;
                for (int dx = -half; dx <= half; dx++)
                {
                    int sx = Math.Clamp(x + dx, 0, w - 1);
                    int si = y * stride + sx * 4;
                    s0 += buf[si];
                    s1 += buf[si + 1];
                    s2 += buf[si + 2];
                }
                int di = y * stride + x * 4;
                dst[di] = (byte)(s0 / length);
                dst[di + 1] = (byte)(s1 / length);
                dst[di + 2] = (byte)(s2 / length);
                dst[di + 3] = 255;
            }
        }
        BitmapSource outBmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, dst, stride);
        outBmp.Freeze();
        return outBmp;
    }

    private static double ComputeEdgeSharpness(BitmapSource src)
    {
        var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = conv.PixelWidth, h = conv.PixelHeight, stride = w * 4;
        byte[] buf = new byte[stride * h];
        conv.CopyPixels(buf, stride, 0);
        double sum = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 1; x < w; x++)
            {
                int a = y * stride + (x - 1) * 4;
                int b = y * stride + x * 4;
                int lA = (buf[a + 2] * 77 + buf[a + 1] * 150 + buf[a] * 29) >> 8;
                int lB = (buf[b + 2] * 77 + buf[b + 1] * 150 + buf[b] * 29) >> 8;
                sum += Math.Abs(lB - lA);
            }
        }
        return sum / Math.Max(1, w * h);
    }

    private static string? FindRepoSampleFile(string subFolder, string fileName)
    {
        string? cur = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(cur); i++)
        {
            string candidate = Path.Combine(cur, "tests", subFolder, "samples", fileName);
            if (File.Exists(candidate)) return candidate;
            cur = Path.GetDirectoryName(cur);
        }
        return null;
    }

    private static BitmapSource LoadFrozenBitmap(string path)
    {
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.UriSource = new Uri(path, UriKind.Absolute);
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.EndInit();
        bi.Freeze();
        return bi;
    }

    private static void TestIrreversibleRedactionBlocksOcr(string workDir)
    {
        string samplePath = Path.Combine(ResolveRepoRoot(), "tests", "korean_plates", "public", "images", "reflective-specimen.png");
        BitmapSource src;
        Int32Rect roi;
        if (File.Exists(samplePath))
        {
            src = LoadFrozenBitmap(samplePath);
            PlateDetectionResult det = LicensePlateDetectorService.Instance.DetectAsync(src, 0.25f).GetAwaiter().GetResult();
            roi = det.Detections.Count > 0 ? det.Detections[0].PixelBox : new Int32Rect(0, 0, src.PixelWidth, src.PixelHeight);
            PlateOcrResult baseline = KoreanPlateOcrService.Instance.RecognizeAsync(src).GetAwaiter().GetResult();
            Assert(baseline.RecognizedText.Contains("4568", StringComparison.Ordinal),
                $"Expected baseline OCR to read 4568, got '{baseline.RecognizedText}'");
        }
        else
        {
            src = RenderKoreanPlateBitmap("123가 4568", 260, 80, 0, 0);
            roi = new Int32Rect(14, 10, 232, 60);
        }

        foreach (var (style, strength) in new[]
        {
            (RedactionStyle.IrreversibleBlur, RedactionBlurStrength.Light),
            (RedactionStyle.IrreversibleBlur, RedactionBlurStrength.Standard),
            (RedactionStyle.IrreversibleBlur, RedactionBlurStrength.Strong),
            (RedactionStyle.IrreversibleMosaic, RedactionBlurStrength.Standard),
            (RedactionStyle.SolidMask, RedactionBlurStrength.Standard)
        })
        {
            var reg = new RedactionRegion { Index = 1, PixelBox = roi, Label = style.ToString(), Style = style, BlurStrength = strength };
            BitmapSource redacted = PrivacyRedactionService.RenderRedactedImage(src, new[] { reg });
            PlateOcrResult after = KoreanPlateOcrService.Instance.RecognizeAsync(redacted).GetAwaiter().GetResult();
            Assert(!after.RecognizedText.Contains("4568", StringComparison.Ordinal) &&
                   !after.RecognizedText.Contains("123가", StringComparison.Ordinal),
                $"Redaction {style} ({strength}) leaked recoverable OCR text: '{after.RecognizedText}'");
        }
        if (File.Exists(samplePath))
        {
            string ffmpeg = AppPaths.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg missing");
            string input = Path.Combine(workDir, "specimen_input.mp4");
            string output = Path.Combine(workDir, "specimen_mosaic.mp4");
            RunFfmpegSync(ffmpeg,
                $"-loglevel error -y -loop 1 -i \"{samplePath}\" -t 1 -vf \"scale=trunc(iw/2)*2:trunc(ih/2)*2\" -c:v libx264 -pix_fmt yuv420p \"{input}\"");
            var region = new RedactionRegion { PixelBox = roi, Style = RedactionStyle.IrreversibleMosaic };
            var export = PrivacyRedactionService.ExportRedactedVideoAsync(input, 0, 1000, new[] { region }, output)
                .GetAwaiter().GetResult();
            Assert(export.Success, $"Mosaic video export failed: {export.Message}");
            var frames = VideoFrameSequenceExtractor.ExtractRangeFramesAsync(output, 0, 1000, 2, 2)
                .GetAwaiter().GetResult();
            Assert(frames.Count > 0, "No frames could be decoded from the mosaic export.");
            foreach (var frame in frames)
            {
                var readback = KoreanPlateOcrService.Instance.RecognizeAsync(frame.Bitmap).GetAwaiter().GetResult();
                Assert(!readback.RecognizedText.Contains("4568", StringComparison.Ordinal),
                    "Mosaic video retained readable specimen text.");
            }
        }
    }

    private static void TestYuNetAndTrackedRedaction(string workDir)
    {
        Assert(FaceDetectorService.Instance.IsReady, "YuNet ONNX model should be bundled and ready.");
        BitmapSource probeImg = DrawSolidPatchFrame(640, 480, new[] { (new Rect(240, 120, 140, 170), Color.FromRgb(220, 185, 160)) });
        IReadOnlyList<FaceDetection> faces = FaceDetectorService.Instance.DetectFacesAsync(probeImg, 0.50f).GetAwaiter().GetResult();
        Assert(faces is not null, "FaceDetectorService returned null.");

        string? ffmpeg = AppPaths.FindFfmpeg();
        Assert(ffmpeg is not null, "FFmpeg missing.");

        string movingClip = Path.Combine(workDir, "moving_obj.mp4");
        var runner = new FfmpegRunner();
        FfmpegRunner.Result gen = runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "color=c=0x1E293B:s=480x270:r=15:d=1.6",
            "-vf", "drawbox=x='40+120*t':y=90:w=80:h=50:color=white:t=fill",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", movingClip
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult();
        Assert(gen.Success, $"Moving object clip failed: {gen.Message}");

        string outMp4 = Path.Combine(workDir, "tracked_redacted.mp4");
        var reg = new RedactionRegion
        {
            Index = 1,
            PixelBox = new Int32Rect(36, 86, 88, 58),
            Label = "동적 추적",
            Style = RedactionStyle.IrreversibleBlur,
            TrackMotion = true
        };
        FfmpegRunner.Result exp = PrivacyRedactionService
            .ExportRedactedVideoAsync(movingClip, 0, 1500, new[] { reg }, outMp4)
            .GetAwaiter().GetResult();
        Assert(exp.Success && File.Exists(outMp4), $"Tracked redaction failed: {exp.Message}");

        MediaMetadata meta = new FfprobeService().AnalyzeAsync(outMp4).GetAwaiter().GetResult();
        Assert(meta.VideoStreams.Count >= 1 && meta.DurationMs >= 800, "Tracked MP4 invalid metadata.");
    }

    private static void TestEmbeddedChannelCapture(string workDir)
    {
        string ffmpeg = AppPaths.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg missing");
        string plate = Path.Combine(ResolveRepoRoot(), "tests", "korean_plates", "public", "images", "reflective-specimen.png");
        string input = Path.Combine(workDir, "two-streams.mp4");
        var generated = new FfmpegRunner().RunAsync(ffmpeg, new[]
        {
            "-y", "-f", "lavfi", "-i", "color=c=red:s=320x180:r=25",
            "-loop", "1", "-i", plate, "-map", "0:v", "-map", "1:v",
            "-filter:v:1", "scale=640:-2", "-t", "2", "-c:v", "libx264", "-pix_fmt", "yuv420p", input
        }, TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        Assert(generated.Success, generated.ErrorTail);

        using var engine = new EmbeddedCaptureTestEngine(input, DrawSolidPatchFrame(320, 180, Array.Empty<(Rect, Color)>()));
        BitmapSource first = engine.CaptureBitmapAsync(false).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException("Missing first video stream.");
        engine.SelectVideoTrack(42);
        BitmapSource second = engine.CaptureBitmapAsync(false).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException("Missing second video stream.");
        Assert(first.PixelWidth == 320 && second.PixelWidth == 640,
            $"Expected distinct stream frames, got {first.PixelWidth} and {second.PixelWidth}.");
        var samples = VideoFrameSequenceExtractor.ExtractWindowFramesAsync(input, 1000, 25, videoStreamOrdinal: 1)
            .GetAwaiter().GetResult();
        Assert(samples.Count > 1 && samples.All(sample => sample.Bitmap.PixelWidth == 640),
            "Detailed plate recognition sampled the wrong stream.");

        var detected = LicensePlateDetectorService.Instance.DetectAsync(second, 0.35f).GetAwaiter().GetResult();
        Assert(detected.Detections.Count > 0, "No plate found in the selected stream.");
        PlateOcrResult before = KoreanPlateOcrService.Instance.RecognizeAsync(second).GetAwaiter().GetResult();
        Assert(before.RecognizedText.Contains("4568", StringComparison.Ordinal), $"Unexpected OCR: {before.RecognizedText}");
        var region = new RedactionRegion { PixelBox = detected.Detections[0].PixelBox, Style = RedactionStyle.IrreversibleBlur };
        BitmapSource redacted = PrivacyRedactionService.RenderRedactedImage(second, new[] { region });
        string output = Path.Combine(workDir, "stream-two-blurred.png");
        MediaEngineBase.SaveBitmap(redacted, output, CaptureImageFormat.Png);
        PlateOcrResult after = KoreanPlateOcrService.Instance.RecognizeAsync(LoadFrozenBitmap(output)).GetAwaiter().GetResult();
        Assert(!after.RecognizedText.Contains("4568", StringComparison.Ordinal), "Blurred capture retained readable plate text.");

        BitmapSource grid = MultiChannelHelper.ComposeChannelGridBitmap(new[] { ("CH1", first), ("CH2", second) });
        int cellWidth = grid.PixelWidth / 2;
        var gridRegion = new RedactionRegion
        {
            PixelBox = new Int32Rect(cellWidth, 0, cellWidth, grid.PixelHeight),
            Style = RedactionStyle.SolidMask
        };
        BitmapSource maskedGrid = PrivacyRedactionService.RenderRedactedImage(grid, new[] { gridRegion });
        Assert(SamplePixel(grid, cellWidth / 2, grid.PixelHeight / 2).SequenceEqual(
                   SamplePixel(maskedGrid, cellWidth / 2, grid.PixelHeight / 2)),
            "Masking the second tile changed the first tile.");
        Assert(SamplePixel(maskedGrid, cellWidth + 30, grid.PixelHeight / 2).SequenceEqual(new byte[] { 0x24, 0x1D, 0x18, 255 }),
            "The second tile was not masked.");

        static byte[] SamplePixel(BitmapSource image, int x, int y)
        {
            byte[] pixel = new byte[4];
            image.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
            return pixel;
        }
    }

    private sealed class EmbeddedCaptureTestEngine : MediaEngineBase
    {
        private readonly BitmapSource _staleSnapshot;

        public EmbeddedCaptureTestEngine(string input, BitmapSource staleSnapshot)
        {
            FilePath = input;
            Position = 1000;
            TrackId = 17;
            Tracks.Add(new VideoTrackInfo { Id = 17, Ordinal = 0 });
            Tracks.Add(new VideoTrackInfo { Id = 42, Ordinal = 1 });
            _staleSnapshot = staleSnapshot;
        }

        public override EngineKind Kind => EngineKind.Precision;
        public override string HardwareAccelerationInfo => "";
        public override string DisplayNameKey => "";
        public override UIElement VideoSurface => throw new NotSupportedException();
        public override bool SupportsWpfZoom => false;
        public override Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public override void Play() => throw new NotSupportedException();
        public override void Pause() => throw new NotSupportedException();
        public override void Stop() => throw new NotSupportedException();
        public override void StepForwardFrame() => throw new NotSupportedException();
        public override void StepBackwardFrame() => throw new NotSupportedException();
        public override Task<bool> TrySelectVideoTrackAsync(int trackId)
        {
            if (!Tracks.Any(track => track.Id == trackId)) return Task.FromResult(false);
            TrackId = trackId;
            return Task.FromResult(true);
        }
        public override Task<BitmapSource?> GrabFrameAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<BitmapSource?>(_staleSnapshot);
        protected override void ApplyZoom() { }
        protected override void ApplyPan() { }
        protected override void ApplyRate() { }
        protected override void ApplyVolume() { }
        protected override void ApplyColorAdjustments() { }
    }

    private static void TestMultiChannelWorkflow(string workDir)
    {
        string? ffmpeg = AppPaths.FindFfmpeg();
        Assert(ffmpeg is not null, "FFmpeg missing.");
        string mcDir = Path.Combine(workDir, "multich");
        Directory.CreateDirectory(mcDir);

        string fPath = Path.Combine(mcDir, "dash_2026_F.mp4");
        string rPath = Path.Combine(mcDir, "dash_2026_R.mp4");
        string lPath = Path.Combine(mcDir, "dash_2026_L.mp4");
        string bPath = Path.Combine(mcDir, "dash_2026_B.mp4");

        var runner = new FfmpegRunner();
        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "color=c=0x1D4ED8:s=320x180:r=15:d=2.2",
            "-f", "lavfi", "-i", "sine=frequency=520:sample_rate=16000:duration=0.25",
            "-af", "adelay=400|400,apad=pad_dur=2", "-t", "2.2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", fPath
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen F failed");

        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "color=c=0xB91C1C:s=320x180:r=15:d=2.2",
            "-f", "lavfi", "-i", "sine=frequency=520:sample_rate=16000:duration=0.25",
            "-af", "adelay=900|900,apad=pad_dur=2", "-t", "2.2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", rPath
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen R failed");

        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "color=c=0x047857:s=320x180:r=15:d=2.2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", lPath
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen L failed");

        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "color=c=0x7C3AED:s=320x180:r=15:d=2.2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", bPath
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen B failed");

        IReadOnlyList<string> discovered = MultiChannelHelper.DiscoverSiblingChannelFiles(fPath, 4);
        Assert(discovered.Count == 4 && string.Equals(discovered[0], Path.GetFullPath(fPath), StringComparison.OrdinalIgnoreCase),
            $"Expected 4 paired channels starting with F, got {discovered.Count}");

        AudioSyncEstimate est = MultiChannelHelper.EstimateAudioSyncOffsetMsAsync(fPath, rPath, 500).GetAwaiter().GetResult();
        Assert(est.Success && est.OffsetMs is >= 350 and <= 650,
            $"Expected ~+500ms offset estimate, got success={est.Success} offset={est.OffsetMs} corr={est.Correlation:0.00}");

        BitmapSource fBmp = DrawSolidPatchFrame(320, 180, Array.Empty<(Rect, Color)>());
        BitmapSource grid4 = MultiChannelHelper.ComposeChannelGridBitmap(new[]
        {
            ("CH1 전방", fBmp), ("CH2 후방", fBmp), ("CH3 좌측", fBmp), ("CH4 우측", fBmp)
        }, "TEST GRID");
        Assert(grid4.PixelWidth == 640 && grid4.PixelHeight > 360, $"Unexpected 4ch grid size {grid4.PixelWidth}x{grid4.PixelHeight}");

        string outGrid4 = Path.Combine(workDir, "grid_4ch_redacted.mp4");
        var sources = new[]
        {
            new FreedomToVideo.Views.RedactedChannelSource(fPath, 0, 0, "CH1"),
            new FreedomToVideo.Views.RedactedChannelSource(rPath, est.OffsetMs, 0, "CH2"),
            new FreedomToVideo.Views.RedactedChannelSource(lPath, 0, 0, "CH3"),
            new FreedomToVideo.Views.RedactedChannelSource(bPath, 0, 0, "CH4")
        };
        var mask = new RedactionRegion
        {
            Index = 1,
            PixelBox = new Int32Rect(40, 40, 120, 60),
            Label = "그리드 블러",
            Style = RedactionStyle.IrreversibleBlur
        };
        FfmpegRunner.Result gridRes = MultiChannelHelper.ExportMultiChannelGridVideoAsync(
            sources, 0, 1200, new[] { mask }, outGrid4, previewGridWidth: 640, previewGridHeight: 360)
            .GetAwaiter().GetResult();
        Assert(gridRes.Success && File.Exists(outGrid4), $"4ch grid export failed: {gridRes.Message}");
    }

    private static void TestSessionAndMultiFrameVote(string workDir)
    {
        string projPath = Path.Combine(workDir, "case_check.ftvproj");
        var data = new ProjectSessionData
        {
            PrimaryFilePath = @"C:\dummy\front.mp4",
            PositionMs = 4320,
            LoopStartMs = 2000,
            LoopEndMs = 6000,
            IsAbLoopEnabled = true,
            RotationDegrees = 90,
            FlipHorizontal = true,
            Channels =
            {
                new ProjectChannelEntry { FilePath = @"C:\dummy\front.mp4", TimeOffsetMs = 0 },
                new ProjectChannelEntry { FilePath = @"C:\dummy\rear.mp4", TimeOffsetMs = 480 }
            },
            Bookmarks =
            {
                new TimelineBookmark { PositionMs = 3100, FrameNumber = 93, ChannelTitle = "CH1", Label = "충돌" }
            }
        };
        ProjectSessionService.Save(projPath, data);
        ProjectSessionData loaded = ProjectSessionService.Load(projPath);
        Assert(loaded.Channels.Count == 2 && loaded.Channels[1].TimeOffsetMs == 480 && loaded.LoopEndMs == 6000 && loaded.Bookmarks.Count == 1,
            "ProjectSession round-trip mismatch.");

        var rng = new Random(7);
        var crops = new List<BitmapSource>();
        for (int i = 0; i < 4; i++)
            crops.Add(AddSaltPepperAndGaussianNoise(RenderKoreanPlateBitmap("123가 4568", 240, 74, (i - 1.5) * 1.5, 0), rng, 8));
        PlateOcrResult voted = KoreanPlateOcrService.Instance.RecognizeMultiFrameVotingAsync(crops).GetAwaiter().GetResult();
        Assert(voted.RecognizedText.Contains("4568", StringComparison.Ordinal),
            $"Multi-frame vote OCR expected 4568, got '{voted.RecognizedText}'");
    }

    private static void TestDirectMlAcceleratorAndFallback()
    {
        HardwareProbeSnapshot hw = AiAcceleratorService.Instance.GetHardwareSnapshot();
        string summary = hw.DeviceSummaryText;
        Assert(!string.IsNullOrWhiteSpace(summary), "AiAcceleratorService hardware summary is empty.");
        Assert(hw.Gpus.All(g => g.VendorId != AiAcceleratorService.MicrosoftAdapterVendorId),
            $"Microsoft software/virtual display adapters must not be listed as GPUs [{summary}].");

        // Windows 10 1803 (17134) has no inbox DirectML: CPU only, and the UI must say why.
        var win10v1803 = new HardwareProbeSnapshot { OsBuild = 17134 };
        Assert(!win10v1803.SupportsDirectMl && win10v1803.DeviceSummaryText.Contains("1903", StringComparison.Ordinal),
            $"Windows 10 1803 snapshot must be CPU-only with the 1903 requirement, got '{win10v1803.DeviceSummaryText}'.");

        string yunetModel = Path.Combine(AppContext.BaseDirectory, "runtime", "models", "face_detection_yunet_2023mar.onnx");
        Assert(File.Exists(yunetModel), $"YuNet model missing at {yunetModel}");

        AiAccelerationMode prevMode = AiAcceleratorService.Instance.Mode;
        try
        {
            AiAcceleratorService.Instance.Mode = AiAccelerationMode.Auto;
            using Microsoft.ML.OnnxRuntime.InferenceSession autoSess = AiAcceleratorService.Instance.CreateSession(
                yunetModel, allowHardwareAcceleration: true, out string autoProvider, out bool autoUsingDml);
            Assert(autoSess is not null && !string.IsNullOrWhiteSpace(autoProvider),
                "Auto provider name missing.");
            if (Environment.Is64BitProcess && hw.SupportsDirectMl)
                Assert(autoUsingDml, $"Expected x64 DirectML active on GPU/NPU host [{summary}], got '{autoProvider}'");

            if (!hw.HasNpu)
            {
                AiAcceleratorService.Instance.Mode = AiAccelerationMode.PreferNpu;
                using Microsoft.ML.OnnxRuntime.InferenceSession preferNpuSess = AiAcceleratorService.Instance.CreateSession(
                    yunetModel, allowHardwareAcceleration: true, out string preferNpuProvider, out bool preferNpuUsingDml);
                Assert(preferNpuProvider == autoProvider && preferNpuUsingDml == autoUsingDml,
                    $"Expected NPU preference without an NPU to match Auto fallback ('{autoProvider}'), got '{preferNpuProvider}'.");
            }

            AiAcceleratorService.Instance.Mode = AiAccelerationMode.CpuOnly;
            using Microsoft.ML.OnnxRuntime.InferenceSession cpuSess = AiAcceleratorService.Instance.CreateSession(
                yunetModel, allowHardwareAcceleration: true, out string cpuProvider, out bool cpuUsingDml);
            Assert(!cpuUsingDml && cpuProvider.StartsWith("CPU", StringComparison.OrdinalIgnoreCase),
                $"Expected CpuOnly mode to force CPU provider, got '{cpuProvider}' (dml={cpuUsingDml})");

            FaceDetectorService.Instance.ResetSession();
            BitmapSource probeImg = DrawSolidPatchFrame(640, 480, new[] { (new Rect(220, 120, 140, 170), Color.FromRgb(210, 175, 150)) });
            IReadOnlyList<FaceDetection> faces = FaceDetectorService.Instance.DetectFacesAsync(probeImg, 0.50f).GetAwaiter().GetResult();
            Assert(faces is not null, "FaceDetectorService failed under CpuOnly fallback.");
        }
        finally
        {
            AiAcceleratorService.Instance.Mode = prevMode;
            AiAcceleratorService.Instance.ResetRuntimeFailureFlag();
            FaceDetectorService.Instance.ResetSession();
        }
    }

    private static BitmapSource RenderOsdFrameBitmap(string timestampText)
    {
        const int w = 1280;
        const int h = 720;
        var dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(24, 34, 48)), null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(8, 10, 14)), null, new Rect(0, 632, w, 88));
            var ft = new FormattedText(
                timestampText,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Arial"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                36,
                Brushes.White,
                1.0);
            dc.DrawText(ft, new Point(28, 650));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static void TestTwoChTrackedGridAndSilentOsdSync(string workDir)
    {
        string? ffmpeg = AppPaths.FindFfmpeg();
        Assert(ffmpeg is not null, "FFmpeg missing.");
        var runner = new FfmpegRunner();

        // 1) Silent 2ch OSD HH:MM:SS sync (2026-06-15 14:23:12 vs 14:23:10 => +2000ms)
        string osdPngA = Path.Combine(workDir, "osd_a.png");
        string osdPngB = Path.Combine(workDir, "osd_b.png");
        MediaEngineBase.SaveBitmap(RenderOsdFrameBitmap("2026-06-15 14:23:12"), osdPngA, CaptureImageFormat.Png);
        MediaEngineBase.SaveBitmap(RenderOsdFrameBitmap("2026-06-15 14:23:10"), osdPngB, CaptureImageFormat.Png);

        string silentA = Path.Combine(workDir, "silent_a.mp4");
        string silentB = Path.Combine(workDir, "silent_b.mp4");
        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-loop", "1", "-i", osdPngA, "-t", "2.0", "-r", "10",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-an", silentA
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen silent_a failed");
        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-loop", "1", "-i", osdPngB, "-t", "2.0", "-r", "10",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-an", silentB
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen silent_b failed");

        AudioSyncEstimate audioEst = MultiChannelHelper.EstimateAudioSyncOffsetMsAsync(silentA, silentB, 200).GetAwaiter().GetResult();
        Assert(!audioEst.Success, "Expected silent channels to skip audio sync.");

        AudioSyncEstimate osdEst = MultiChannelHelper.EstimateOsdSyncOffsetMsAsync(silentA, silentB, 200).GetAwaiter().GetResult();
        Assert(osdEst.Success && Math.Abs(osdEst.OffsetMs - 2000) <= 1000,
            $"Expected silent OSD sync ~+2000ms, got success={osdEst.Success} offset={osdEst.OffsetMs} ({osdEst.Summary})");

        // 2) 2ch moving-object tracked grid MP4 export
        string ch1 = Path.Combine(workDir, "trk_ch1.mp4");
        string ch2 = Path.Combine(workDir, "trk_ch2.mp4");
        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "color=c=0x1E293B:s=640x360:r=15:d=1.6",
            "-vf", "drawbox=x='40+100*t':y=100:w=70:h=50:color=white:t=fill",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", ch1
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen trk_ch1 failed");
        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "color=c=0x0F172A:s=640x360:r=15:d=1.6",
            "-vf", "drawbox=x='80+90*t':y=140:w=70:h=50:color=yellow:t=fill",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", ch2
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen trk_ch2 failed");

        string gridTrackedOut = Path.Combine(workDir, "grid_2ch_tracked.mp4");
        var sources = new[]
        {
            new FreedomToVideo.Views.RedactedChannelSource(ch1, 0, 0, "CH1"),
            new FreedomToVideo.Views.RedactedChannelSource(ch2, 0, 0, "CH2")
        };
        var regions = new[]
        {
            new RedactionRegion { Index = 1, PixelBox = new Int32Rect(36, 96, 78, 58), Label = "CH1 추적", Style = RedactionStyle.IrreversibleBlur, TrackMotion = true },
            new RedactionRegion { Index = 2, PixelBox = new Int32Rect(640 + 76, 136, 78, 58), Label = "CH2 추적", Style = RedactionStyle.IrreversibleBlur, TrackMotion = true }
        };
        FfmpegRunner.Result exp = MultiChannelHelper.ExportMultiChannelGridVideoAsync(
            sources, 0, 1500, regions, gridTrackedOut, previewGridWidth: 1280, previewGridHeight: 360)
            .GetAwaiter().GetResult();
        Assert(exp.Success && File.Exists(gridTrackedOut), $"2ch tracked export failed: {exp.Message}");

        MediaMetadata meta = new FfprobeService().AnalyzeAsync(gridTrackedOut).GetAwaiter().GetResult();
        Assert(meta.VideoStreams.Count >= 1 && meta.VideoStreams[0].Width >= 960 && meta.DurationMs >= 800,
            $"Unexpected 2ch tracked output metadata: {meta.DurationMs}ms, width={meta.VideoStreams.FirstOrDefault()?.Width}");

        FfmpegRunner.Result dec = runner.RunAsync(ffmpeg!, new[]
        {
            "-hide_banner", "-loglevel", "error", "-i", gridTrackedOut, "-frames:v", "1", "-f", "null", "-"
        }, TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        Assert(dec.Success, $"2ch tracked MP4 decode failed: {dec.Message}");
    }

    private static void TestSyntheticFaceDatasetAndBlur()
    {
        Assert(FaceDetectorService.Instance.IsReady, "YuNet model not ready.");
        string? frontPath = FindRepoSampleFile("forensics", "synth_face_front.jpg");
        string? multiPath = FindRepoSampleFile("forensics", "synth_face_multi.jpg");
        string? nightPath = FindRepoSampleFile("forensics", "synth_face_night.jpg");
        Assert(frontPath is not null && multiPath is not null && nightPath is not null,
            "Synthetic privacy-free face samples missing under tests/forensics/samples/.");

        BitmapSource frontBmp = LoadFrozenBitmap(frontPath!);
        BitmapSource multiBmp = LoadFrozenBitmap(multiPath!);
        BitmapSource nightBmp = LoadFrozenBitmap(nightPath!);

        IReadOnlyList<FaceDetection> frontFaces = FaceDetectorService.Instance.DetectFacesAsync(frontBmp, 0.50f).GetAwaiter().GetResult();
        IReadOnlyList<FaceDetection> multiFaces = FaceDetectorService.Instance.DetectFacesAsync(multiBmp, 0.50f).GetAwaiter().GetResult();
        IReadOnlyList<FaceDetection> nightFaces = FaceDetectorService.Instance.DetectFacesAsync(nightBmp, 0.50f).GetAwaiter().GetResult();

        Assert(frontFaces.Count >= 1, $"Expected >=1 face in synth_face_front.jpg, got {frontFaces.Count}");
        Assert(multiFaces.Count >= 2, $"Expected >=2 faces in synth_face_multi.jpg, got {multiFaces.Count}");
        Assert(nightFaces.Count >= 1, $"Expected >=1 face in synth_face_night.jpg, got {nightFaces.Count}");

        foreach (var (bmp, faces, name) in new[] { (frontBmp, frontFaces, "synth_face_front"), (multiBmp, multiFaces, "synth_face_multi") })
        {
            var regions = faces.Select((f, idx) => new RedactionRegion
            {
                Index = idx + 1,
                PixelBox = f.PixelBox,
                Label = "AI 얼굴",
                Style = RedactionStyle.IrreversibleBlur
            }).ToList();
            BitmapSource redacted = PrivacyRedactionService.RenderRedactedImage(bmp, regions);
            IReadOnlyList<FaceDetection> remaining = FaceDetectorService.Instance.DetectFacesAsync(redacted, 0.50f).GetAwaiter().GetResult();
            Assert(remaining.Count == 0, $"{name}: Expected 0 YuNet faces after IrreversibleBlur, still detected {remaining.Count}");
        }
    }

    private static void TestVideoRepairAndIntegrity(string workDir)
    {
        string? ffmpeg = AppPaths.FindFfmpeg();
        Assert(ffmpeg is not null, "FFmpeg missing.");
        var runner = new FfmpegRunner();
        var svc = new VideoRepairService();
        var cleanupDirs = new List<string>();

        string fullInlineMp4 = Path.Combine(workDir, "src_inline.mp4");
        string fullNoSpsMp4 = Path.Combine(workDir, "src_nosps.mp4");
        string fullAvi = Path.Combine(workDir, "src_avi.avi");

        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24:duration=2.2",
            "-c:v", "libx264", "-x264-params", "repeat-headers=1:keyint=24", "-pix_fmt", "yuv420p", fullInlineMp4
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen inline MP4 failed");

        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24:duration=2.2",
            "-c:v", "libx264", "-x264-params", "repeat-headers=0:keyint=24", "-pix_fmt", "yuv420p", fullNoSpsMp4
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen no-SPS MP4 failed");

        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=20:duration=2.0",
            "-c:v", "mpeg4", "-q:v", "4", fullAvi
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen AVI failed");

        static string TruncateCopy(string src, string dst, double keepRatio)
        {
            byte[] raw = File.ReadAllBytes(src);
            int keep = Math.Max(4096, (int)(raw.Length * keepRatio));
            File.WriteAllBytes(dst, raw.AsSpan(0, Math.Min(raw.Length, keep)).ToArray());
            return dst;
        }

        string truncInline = TruncateCopy(fullInlineMp4, Path.Combine(workDir, "trunc_inline.mp4"), 0.75);
        string truncNoSps = TruncateCopy(fullNoSpsMp4, Path.Combine(workDir, "trunc_nosps.mp4"), 0.75);
        string truncAvi = TruncateCopy(fullAvi, Path.Combine(workDir, "trunc_broken.avi"), 0.75);

        try
        {
            string h1Before = FileHashService.ComputeAsync(truncInline).GetAwaiter().GetResult().Sha256;
            string h2Before = FileHashService.ComputeAsync(truncNoSps).GetAwaiter().GetResult().Sha256;
            string h3Before = FileHashService.ComputeAsync(truncAvi).GetAwaiter().GetResult().Sha256;

            VideoRepairResult r1 = svc.RepairAsync(truncInline).GetAwaiter().GetResult();
            if (!string.IsNullOrWhiteSpace(r1.RepairedPath)) cleanupDirs.Add(Path.GetDirectoryName(r1.RepairedPath)!);
            VideoRepairResult r2 = svc.RepairAsync(truncNoSps).GetAwaiter().GetResult();
            if (!string.IsNullOrWhiteSpace(r2.RepairedPath)) cleanupDirs.Add(Path.GetDirectoryName(r2.RepairedPath)!);
            VideoRepairResult r3 = svc.RepairAsync(truncAvi).GetAwaiter().GetResult();
            if (!string.IsNullOrWhiteSpace(r3.RepairedPath)) cleanupDirs.Add(Path.GetDirectoryName(r3.RepairedPath)!);

            string h1After = FileHashService.ComputeAsync(truncInline).GetAwaiter().GetResult().Sha256;
            string h2After = FileHashService.ComputeAsync(truncNoSps).GetAwaiter().GetResult().Sha256;
            string h3After = FileHashService.ComputeAsync(truncAvi).GetAwaiter().GetResult().Sha256;
            Assert(h1Before == h1After && h2Before == h2After && h3Before == h3After,
                "Original corrupted source SHA-256 modified during repair!");

            Assert(r1.Success && File.Exists(r1.RepairedPath), $"Inline-SPS truncated MP4 recovery failed: {r1.DetailReport}");
            Assert(r3.Success && File.Exists(r3.RepairedPath), $"Truncated AVI recovery failed: {r3.DetailReport}");

            MediaMetadata m1 = new FfprobeService().AnalyzeAsync(r1.RepairedPath).GetAwaiter().GetResult();
            MediaMetadata m3 = new FfprobeService().AnalyzeAsync(r3.RepairedPath).GetAwaiter().GetResult();
            Assert(m1.VideoStreams.Count >= 1 && m3.VideoStreams.Count >= 1, "Repaired output missing video stream.");

            Assert(r2.Success || r2.DetailReport.Contains("SPS", StringComparison.OrdinalIgnoreCase),
                $"No-SPS truncated MP4 neither recovered nor reported SPS diagnostic: {r2.DetailReport}");
        }
        finally
        {
            foreach (string d in cleanupDirs)
            {
                try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { /* ignore */ }
            }
        }
    }

    private static void TestOfflineAiManipulationDetector(string workDir)
    {
        string? ffmpeg = AppPaths.FindFfmpeg();
        Assert(ffmpeg is not null, "FFmpeg missing.");
        var runner = new FfmpegRunner();

        // Case 1: Clean camera-like textured H.264 clip (uniform sensor noise + motion)
        string cleanMp4 = Path.Combine(workDir, "ai_clean.mp4");
        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=15:duration=2.0",
            "-vf", "noise=alls=8:allf=u",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", cleanMp4
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen ai_clean.mp4 failed");

        AiManipulationResult cleanRes = AiManipulationDetectorService.AnalyzeAsync(cleanMp4).GetAwaiter().GetResult();
        Assert(cleanRes.RiskScore < 35 && !cleanRes.C2paAiDeclared && cleanRes.ProcessingMs < 5000,
            $"Clean clip false positive: score={cleanRes.RiskScore} level={cleanRes.RiskLevel} summary={cleanRes.Summary}");

        // Case 2: MP4 with C2PA JUMBF uuid box declaring trainedAlgorithmicMedia + Google Veo
        string c2paMp4 = Path.Combine(workDir, "ai_c2pa_veo.mp4");
        File.Copy(cleanMp4, c2paMp4, overwrite: true);
        byte[] c2paPayloadText = Encoding.UTF8.GetBytes("jumb c2pa c2pa.actions trainedAlgorithmicMedia Google Veo");
        byte[] uuidHeader = new byte[]
        {
            0x00, 0x00, 0x00, 0x00,
            (byte)'u', (byte)'u', (byte)'i', (byte)'d',
            0xD8, 0xFE, 0xC3, 0xD6, 0x1B, 0x0E, 0x48, 0x3C,
            0x92, 0x97, 0x58, 0x28, 0x87, 0x7E, 0xC4, 0x81
        };
        uint totalBoxLen = (uint)(uuidHeader.Length + c2paPayloadText.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(uuidHeader.AsSpan(0, 4), totalBoxLen);
        using (var fs = new FileStream(c2paMp4, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            fs.Write(uuidHeader);
            fs.Write(c2paPayloadText);
        }

        string c2paHashBefore = FileHashService.ComputeAsync(c2paMp4).GetAwaiter().GetResult().Sha256;
        AiManipulationResult c2paRes = AiManipulationDetectorService.AnalyzeAsync(c2paMp4).GetAwaiter().GetResult();
        string c2paHashAfter = FileHashService.ComputeAsync(c2paMp4).GetAwaiter().GetResult().Sha256;
        Assert(c2paHashBefore == c2paHashAfter, "AI detector mutated source SHA-256!");
        Assert(c2paRes.C2paDetected && c2paRes.C2paAiDeclared && c2paRes.RiskScore >= 70,
            $"Expected C2PA AI declaration >=70, got c2pa={c2paRes.C2paDetected} ai={c2paRes.C2paAiDeclared} score={c2paRes.RiskScore}");
        Assert(c2paRes.DetectedAiTools.Any(t => t.Contains("Veo", StringComparison.OrdinalIgnoreCase)),
            $"Expected Google Veo tool match, got [{string.Join(", ", c2paRes.DetectedAiTools)}]");

        // Case 3: AI software provenance tag in container metadata
        string metaMp4 = Path.Combine(workDir, "ai_meta_tagged.mp4");
        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "testsrc2=size=480x270:rate=15:duration=1.5",
            "-metadata", "comment=Topaz Video AI / Runway Gen-3",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", metaMp4
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen ai_meta_tagged.mp4 failed");

        AiManipulationResult metaRes = AiManipulationDetectorService.AnalyzeAsync(metaMp4).GetAwaiter().GetResult();
        Assert(metaRes.DetectedAiTools.Count >= 1 && metaRes.RiskScore >= 60,
            $"Expected AI metadata detection >=60, got score={metaRes.RiskScore} tools={metaRes.DetectedAiTools.Count}");

        // Case 4: Localized over-smoothed AI inpainted center patch inside noisy textured frame
        string inpaintMp4 = Path.Combine(workDir, "ai_inpainted_patch.mp4");
        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=15:duration=1.6",
            "-vf", "noise=alls=26:allf=u,drawbox=x=200:y=100:w=220:h=150:color=0x506070:t=fill",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", inpaintMp4
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen ai_inpainted_patch.mp4 failed");

        AiManipulationResult sigRes = AiManipulationDetectorService.AnalyzeAsync(inpaintMp4).GetAwaiter().GetResult();
        Assert(sigRes.NoiseInconsistencyScore > 0 && sigRes.Findings.Count >= 1,
            $"Expected spatial noise-residual mismatch on smooth center patch, got score={sigRes.RiskScore} noise={sigRes.NoiseInconsistencyScore}");

        // Case 5: PDF export including AiManipulation summary
        string pdfOut = Path.Combine(workDir, "ai_manipulation_report.pdf");
        var pdfReq = new ForensicReferenceReportRequest
        {
            FileName = Path.GetFileName(c2paMp4),
            FilePath = c2paMp4,
            IncludeTemporalIntegrity = true,
            Session = new ForensicSessionBundle { AiManipulation = c2paRes }
        };
        ForensicReferencePdfExporter.Export(pdfReq, pdfOut);
        Assert(File.Exists(pdfOut) && File.ReadAllBytes(pdfOut).AsSpan(0, 4).SequenceEqual("%PDF"u8),
            "PDF with AI manipulation report invalid.");
    }

    private static void TestIntegritySidecarAndHashVerification(string workDir)
    {
        string subDir = Path.Combine(workDir, "secret_case_dir");
        Directory.CreateDirectory(subDir);
        string srcDummy = Path.Combine(subDir, "source_clip.mp4");
        string outPng = Path.Combine(subDir, "capture_out.png");
        File.WriteAllBytes(srcDummy, Encoding.UTF8.GetBytes("ORIGINAL_EVIDENCE_BYTES_V1"));
        File.WriteAllBytes(outPng, Encoding.UTF8.GetBytes("DERIVED_PNG_BYTES_V1"));

        var req = new IntegritySidecarRequest
        {
            ExportPath = outPng,
            Method = "테스트 비가역 캡처",
            Sources = new[] { new IntegritySourceEntry("CH1", srcDummy) },
            StartMs = 1500,
            FileStartKst = new DateTime(2025, 11, 15, 14, 30, 0),
            Regions = new[]
            {
                new RedactionRegion
                {
                    Index = 1,
                    PixelBox = new Int32Rect(10, 20, 100, 40),
                    Label = "테스트 번호판",
                    IsAutoDetected = true,
                    Style = RedactionStyle.IrreversibleBlur
                }
            },
            MaskDirectoryPaths = true
        };

        string sidecarPath = IntegritySidecarService.WriteSidecarAsync(req).GetAwaiter().GetResult();
        Assert(sidecarPath == IntegritySidecarService.GetSidecarPath(outPng) && File.Exists(sidecarPath),
            "Unexpected or missing sidecar path.");

        byte[] raw = File.ReadAllBytes(sidecarPath);
        Assert(raw.Length > 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF,
            "Sidecar missing UTF-8 BOM.");
        string text = Encoding.UTF8.GetString(raw);
        Assert(text.Contains("+09:00", StringComparison.Ordinal) &&
               text.Contains("UTC", StringComparison.Ordinal) &&
               text.Contains("테스트 번호판", StringComparison.Ordinal) &&
               text.Contains("상위 경로 마스킹", StringComparison.Ordinal) &&
               !text.Contains(subDir, StringComparison.OrdinalIgnoreCase),
            "Sidecar missing expected fields or leaked masked parent path.");

        Assert(string.Equals(FileHashService.FindSidecarForMedia(outPng), sidecarPath, StringComparison.OrdinalIgnoreCase),
            "FindSidecarForMedia failed to locate unified sidecar.");

        FileHashes actual = FileHashService.ComputeAsync(outPng).GetAwaiter().GetResult();
        Assert(FileHashService.VerifyAgainstExpected(actual, sidecarPath).IsMatch, "Sidecar verification should pass.");
        Assert(FileHashService.VerifyAgainstExpected(actual, actual.Sha256).IsMatch, "Direct SHA-256 verification should pass.");

        string flipped = (actual.Sha256[0] == 'a' ? 'b' : 'a') + actual.Sha256[1..];
        Assert(!FileHashService.VerifyAgainstExpected(actual, flipped).IsMatch, "Mismatched hex verification should fail.");
    }

    private static void TestAudioLoudnessEvents(string workDir)
    {
        string? ffmpeg = AppPaths.FindFfmpeg();
        Assert(ffmpeg is not null, "FFmpeg missing.");
        var runner = new FfmpegRunner();

        // 20 s of quiet road-like noise, a mild +6 dB bump at 5 s (should be ignored)
        // and a loud 0.4 s crash at 12 s (should be detected as a strong event).
        string crashMp4 = Path.Combine(workDir, "audio_crash_12s.mp4");
        FfmpegRunner.Result gen = runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "anoisesrc=color=pink:amplitude=0.02:duration=20:sample_rate=48000:seed=7",
            "-f", "lavfi", "-i", "anoisesrc=color=white:amplitude=0.7:duration=0.4:sample_rate=48000:seed=8",
            "-f", "lavfi", "-i", "anoisesrc=color=pink:amplitude=0.04:duration=0.5:sample_rate=48000:seed=9",
            "-f", "lavfi", "-i", "testsrc2=size=160x90:rate=10:duration=20",
            "-filter_complex", "[1:a]adelay=delays=12000:all=1[c];[2:a]adelay=delays=5000:all=1[m];[0:a][c][m]amix=inputs=3:duration=first:normalize=0[a]",
            "-map", "3:v", "-map", "[a]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", crashMp4
        }, TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
        Assert(gen.Success && File.Exists(crashMp4), "Gen audio_crash_12s.mp4 failed: " + gen.Message);

        AudioLoudnessProfile profile = AudioLoudnessAnalyzer.AnalyzeAsync(crashMp4).GetAwaiter().GetResult();
        Assert(profile.HasAudio, "Audio track not detected.");
        Assert(Math.Abs(profile.DurationMs - 20000) < 600, $"Envelope duration {profile.DurationMs} ms, expected ~20000.");
        Assert(profile.Events.Count >= 1, "Crash at 12 s not detected.");
        LoudAudioEvent strongest = profile.Events.OrderByDescending(e => e.RiseDb).First();
        Assert(strongest.PeakMs is >= 11800 and <= 12600, $"Strongest event at {strongest.PeakMs} ms, expected ~12000.");
        Assert(strongest.OnsetMs is >= 11500 and <= 12200, $"Onset at {strongest.OnsetMs} ms, expected ~12000.");
        Assert(strongest.IsStrong, $"Crash rise only {strongest.RiseDb} dB.");
        Assert(!profile.Events.Any(e => Math.Abs(e.PeakMs - 5000) < 800), "Mild +6 dB bump at 5 s was wrongly flagged.");
        Assert(profile.Events.Count <= 2, $"Too many events on a single-crash clip: {profile.Events.Count}.");
        Console.WriteLine($"    events={profile.Events.Count} crash peak={strongest.PeakMs}ms onset={strongest.OnsetMs}ms rise={strongest.RiseDb}dB");

        // Video without audio → HasAudio=false, no exception.
        string silentMp4 = Path.Combine(workDir, "audio_none.mp4");
        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "testsrc2=size=160x90:rate=10:duration=2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", silentMp4
        }, TimeSpan.FromSeconds(30)).GetAwaiter().GetResult().Success, "Gen audio_none.mp4 failed");
        AudioLoudnessProfile none = AudioLoudnessAnalyzer.AnalyzeAsync(silentMp4).GetAwaiter().GetResult();
        Assert(!none.HasAudio && none.Events.Count == 0, "Video without audio should report HasAudio=false.");
    }

    private static void TestOpsecRedactionAndGuards(string workDir)
    {
        string? ffmpeg = AppPaths.FindFfmpeg();
        Assert(ffmpeg is not null, "FFmpeg missing.");
        var runner = new FfmpegRunner();

        string srcMp4 = Path.Combine(workDir, "opsec_secret_src.mp4");
        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=15:duration=1.5",
            "-f", "lavfi", "-i", "sine=frequency=880:duration=1.5",
            "-metadata", "comment=SECRET_DEVICE_123",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", srcMp4
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen opsec_secret_src.mp4 failed");

        string outMp4 = Path.Combine(workDir, "opsec_redacted_clean.mp4");
        var res = PrivacyRedactionService.ExportRedactedVideoAsync(
            srcMp4, 0, 1200,
            new[]
            {
                new RedactionRegion
                {
                    Index = 1,
                    PixelBox = new Int32Rect(20, 20, 80, 40),
                    Label = "영역1",
                    Style = RedactionStyle.SolidMask
                }
            },
            outMp4,
            stripAudio: true).GetAwaiter().GetResult();
        Assert(res.Success && File.Exists(outMp4), "Redacted stripAudio MP4 failed: " + res.Message);

        MediaMetadata outMeta = new FfprobeService().AnalyzeAsync(outMp4).GetAwaiter().GetResult();
        Assert(outMeta.AudioStreams.Count == 0, $"Expected 0 audio streams with -an, got {outMeta.AudioStreams.Count}");
        Assert(string.IsNullOrEmpty(outMeta.RawFfprobe) || !outMeta.RawFfprobe.Contains("SECRET_DEVICE_123", StringComparison.Ordinal),
            "Secret metadata comment survived -map_metadata -1!");

        bool threwOverwrite = false;
        try { AppPaths.EnsureNotOverwritingSource(srcMp4, srcMp4); }
        catch (InvalidOperationException) { threwOverwrite = true; }
        Assert(threwOverwrite, "EnsureNotOverwritingSource did not block self-overwrite.");

        string badProj = Path.Combine(workDir, "unc_test.ftvproj");
        File.WriteAllText(badProj, """
        {
          "PrimaryFilePath": "\\\\127.0.0.1\\share\\evil.mp4",
          "Channels": [{ "FilePath": "\\\\server\\share\\ch2.mp4", "TimeOffsetMs": 0, "TrackId": 0 }]
        }
        """, Encoding.UTF8);
        ProjectSessionData loaded = ProjectSessionService.Load(badProj);
        Assert(string.IsNullOrEmpty(loaded.PrimaryFilePath) && loaded.Channels.Count == 0,
            "ProjectSessionService failed to strip UNC paths.");
    }

    private static void TestBFrameTemporalAndTraceablePdf(string workDir)
    {
        string? ffmpeg = AppPaths.FindFfmpeg();
        Assert(ffmpeg is not null, "FFmpeg missing.");
        var runner = new FfmpegRunner();

        string bframeMp4 = Path.Combine(workDir, "bframe_valid.mp4");
        Assert(runner.RunAsync(ffmpeg!, new[]
        {
            "-y", "-f", "lavfi", "-i", "testsrc2=size=480x270:rate=15:duration=2.0",
            "-c:v", "libx264", "-bf", "2", "-pix_fmt", "yuv420p", bframeMp4
        }, TimeSpan.FromSeconds(25)).GetAwaiter().GetResult().Success, "Gen bframe_valid.mp4 failed");

        TemporalForensicsResult tmp = TemporalForensicsService.AnalyzeAsync(bframeMp4).GetAwaiter().GetResult();
        Assert(tmp.PtsDiscontinuityCount == 0 && !tmp.SsimCheckPerformed,
            $"B-frame false PTS reversal or SSIM flag mismatch: ptsDisc={tmp.PtsDiscontinuityCount}, ssim={tmp.SsimCheckPerformed}");

        var pdfReq = new ForensicReferenceReportRequest
        {
            FileName = Path.GetFileName(bframeMp4),
            FilePath = bframeMp4,
            CaseNumber = "2026-TRAFFIC-001",
            ReviewerName = "감식담당관A",
            FileStartKst = new DateTime(2025, 11, 15, 14, 30, 0),
            Session = new ForensicSessionBundle { TemporalForensics = tmp }
        };

        IReadOnlyList<AcademicReference> refs = ForensicReferencePdfExporter.SelectRelevantReferences(pdfReq);
        Assert(refs.Count > 0 &&
               refs.All(r => !string.Equals(r.Category, "UI/UX 인간공학", StringComparison.Ordinal)) &&
               refs.Any(r => string.Equals(r.Category, "영상 무결성 진단", StringComparison.Ordinal)),
            "Filtered academic references invalid.");

        string pdfOut = Path.Combine(workDir, "traceable_bframe.pdf");
        ForensicReferencePdfExporter.Export(pdfReq, pdfOut);
        Assert(File.Exists(pdfOut) && new FileInfo(pdfOut).Length > 2048 &&
               File.ReadAllBytes(pdfOut).AsSpan(0, 4).SequenceEqual("%PDF"u8),
            "Traceable B-frame PDF export invalid.");
    }

    private static void TestComplianceDirectMlAndDemo(string workDir)
    {
        string appDml = Path.Combine(AppContext.BaseDirectory, "DirectML.dll");
        Assert(!File.Exists(appDml), "Proprietary DirectML.dll must not be bundled in output directory.");

        string licDir = Path.Combine(AppContext.BaseDirectory, "licenses");
        Assert(File.Exists(Path.Combine(licDir, "GPL-3.0.txt")), "Missing GPL-3.0.txt.");
        Assert(File.Exists(Path.Combine(licDir, "BSD-3-Clause.txt")), "Missing BSD-3-Clause.txt.");
        Assert(File.Exists(Path.Combine(licDir, "ONNXRUNTIME-THIRD-PARTY-NOTICES.txt")), "Missing ONNXRUNTIME-THIRD-PARTY-NOTICES.txt.");

        string noticesPath = Path.Combine(licDir, "THIRD-PARTY-NOTICES.md");
        Assert(File.Exists(noticesPath), "Missing THIRD-PARTY-NOTICES.md.");
        string notices = File.ReadAllText(noticesPath, Encoding.UTF8);
        Assert(notices.Contains("GPL-3.0 제6조", StringComparison.Ordinal) &&
               !notices.Contains("제10조", StringComparison.Ordinal) &&
               notices.Contains("OpenSSL", StringComparison.Ordinal) &&
               notices.Contains("Brotli", StringComparison.Ordinal) &&
               notices.Contains("YuNet", StringComparison.Ordinal) &&
               notices.Contains("SIL Open Font License 1.1", StringComparison.Ordinal),
            "THIRD-PARTY-NOTICES.md missing required license disclosures or still cites Article 10.");

        // Verify ONNX Runtime DirectML/CPU works using Windows OS System32 inbox DirectML.dll or CPU fallback
        var snap = AiAcceleratorService.Instance.GetHardwareSnapshot();
        var dummyBmp = BitmapSource.Create(128, 96, 96, 96, PixelFormats.Bgra32, null, new byte[128 * 96 * 4], 128 * 4);
        dummyBmp.Freeze();
        var det = LicensePlateDetectorService.Instance.DetectAsync(dummyBmp).GetAwaiter().GetResult();
        Assert(det is not null && !string.IsNullOrEmpty(snap.DeviceSummaryText),
            "AI hardware probe / ONNX inference check failed without bundled DirectML.dll.");

    }

    private static void TestExtendedMajorViolationDetectorsAndRules()
    {
        // 1. RoadSceneDetector solid white line & yellow centerline fitting
        var logits = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(new[] { 1, 8, 288, 512 });
        logits.Buffer.Span.Fill(-8);
        for (int y = 140; y < 250; y++)
        {
            logits[0, 0, y, 360] = 8;
            logits[0, 3, y, 360] = 8;
            logits[0, 6, y, 360] = 8;
        }
        RoadSceneGeometry solidGeom = RoadSceneDetector.Decode(logits);
        Assert(solidGeom.SolidWhiteLane is { } sl && Math.Abs(sl.Start.X - 360.0 / 512.0) < 0.03,
            "Solid white lane was not extracted from channels 0+3+6.");
        for (int y = 140; y < 250; y++) logits[0, 7, y, 360] = 8;
        Assert(RoadSceneDetector.Decode(logits).SolidWhiteLane is null,
            "Dotted white line should not be reported as a solid white lane.");

        // Sessions of the same size share letterboxed pixels, while mixed model sizes stay independent.
        var bgra = new byte[16 * 8 * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 7;
            bgra[i + 1] = 19;
            bgra[i + 2] = 101;
        }
        using (var input = new YoloxTinyOnnxHelper.FrameInput(bgra, 16, 8))
        {
            var results = new (Memory<float> Pixels, float Scale)[3];
            Parallel.For(0, results.Length, i => results[i] = input.GetLetterbox(16));
            var (pixels, scale) = results[0];
            Assert(results.All(result => result.Pixels.Equals(pixels) && result.Scale == 1f),
                "Same-size auxiliary sessions must share the prepared pixels.");
            var (smaller, smallerScale) = input.GetLetterbox(8);
            Assert(!smaller.Equals(pixels) && smaller.Length == 3 * 64 && smallerScale == 0.5f,
                "Different model resolutions must receive separate tensors.");
            Assert(scale == 1f && pixels.Span[0] == 7f && pixels.Span[256] == 19f &&
                   pixels.Span[512] == 101f && pixels.Span[128] == 114f && smaller.Span[32] == 114f,
                "The shared tensor must preserve BGR channel order and letterbox padding.");
        }

        // 2. YOLOX-Tiny raw decoders: debris (1 class), landmark (7 classes), cargo hazard (2 classes)
        static Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float> MakeYolox(int classes, params (int gx, int gy, int cls, float obj, float prob, float wExp, float hExp)[] items)
        {
            var t = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(new[] { 1, 8400, 5 + classes });
            foreach (var (gx, gy, cls, obj, prob, wExp, hExp) in items)
            {
                int row = gy * 80 + gx;
                t[0, row, 0] = 0.5f;
                t[0, row, 1] = 0.5f;
                t[0, row, 2] = MathF.Log(wExp);
                t[0, row, 3] = MathF.Log(hExp);
                t[0, row, 4] = obj;
                t[0, row, 5 + cls] = prob;
            }
            return t;
        }

        var debrisOut = MakeYolox(1, (40, 30, 0, 0.9f, 0.9f, 6f, 4f));
        var debris = RoadDebrisDetector.Decode(debrisOut, 640, 0.5f, 1280, 720);
        Assert(debris.Count == 1 && debris[0].PixelBox.Width > 80 && debris[0].PixelBox.Height > 50,
            "RoadDebrisDetector failed to decode synthetic YOLOX output.");

        var reversed = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(new[] { 1, 8400, 6 }, reverseStride: true);
        const int debrisRow = 30 * 80 + 40;
        for (int col = 0; col < 6; col++) reversed[0, debrisRow, col] = debrisOut[0, debrisRow, col];
        Assert(debris.SequenceEqual(RoadDebrisDetector.Decode(reversed, 640, 0.5f, 1280, 720)),
            "YOLOX decoding must respect the strides of the output tensor.");

        var lmOut = MakeYolox(7, (20, 45, 0, 0.9f, 0.85f, 8f, 6f), (30, 55, 2, 0.85f, 0.80f, 4f, 12f), (50, 50, 3, 0.85f, 0.80f, 6f, 6f));
        var landmarks = RoadLandmarkDetector.Decode(lmOut, 640, 1.0f, 640, 480);
        Assert(landmarks.Count == 3 &&
               landmarks.Any(l => l.Class == RoadLandmarkClass.SchoolZoneMarking) &&
               landmarks.Any(l => l.Class == RoadLandmarkClass.NoLaneChangeLine) &&
               landmarks.Any(l => l.Class == RoadLandmarkClass.UTurnZone),
            "RoadLandmarkDetector failed to decode expected 7-class detections.");

        var cargoOut = MakeYolox(2, (35, 35, 0, 0.9f, 0.9f, 12f, 12f), (35, 35, 1, 0.7f, 0.8f, 12f, 12f));
        var cargo = CargoHazardDetector.Decode(cargoOut, 640, 1.0f, 640, 480);
        Assert(cargo.Count == 1 && cargo[0].Class == CargoHazardClass.UnsecuredCargo,
            "CargoHazardDetector class-agnostic NMS should retain only the highest-confidence cargo hazard.");

        // 3. Overtaking (solid-line crossing & two-vehicle depth-order reversal)
        var solidFrames = new List<AutoViolationScanService.FrameObs>();
        for (int i = 0; i < 6; i++)
        {
            double x = 0.55 - i * 0.04;
            solidFrames.Add(new AutoViolationScanService.FrameObs
            {
                T = i * 0.5,
                Motion = 8,
                SolidWhiteLane = (new Point(0.47, 0.45), new Point(0.47, 0.92)),
                NoLaneChangeLine = true,
                Vehicles = { new NormalizedRect(x - 0.06, 0.62, 0.12, 0.15) }
            });
        }
        var solidTracks = AutoViolationScanService.BuildVehicleTracks(solidFrames);
        var solidEv = AutoViolationScanService.FindOvertakingEvents(solidFrames, solidTracks).ToList();
        Assert(solidEv.Count == 1 && solidEv[0].Kind == AutoViolationKind.OvertakingViolation &&
               solidEv[0].LineNormalized.HasValue && solidEv[0].VehicleBox.HasValue,
            "Solid-line lane-change event was not detected.");

        static List<AutoViolationScanService.FrameObs> PassFrames(bool solidBetweenLanes)
        {
        var passFrames = new List<AutoViolationScanService.FrameObs>();
        for (int i = 0; i < 6; i++)
        {
            double p = i / 5.0;
            // Vehicle A starts closer/left (0.34, bottom 0.86) and pulls ahead into B's corridor (0.52, bottom 0.60)
            double ax = 0.34 + p * 0.18, ay = 0.70 - p * 0.24;
            // Vehicle B stays around center (0.54, bottom 0.75..0.72)
            double bx = 0.54, by = 0.58 - p * 0.03;
            passFrames.Add(new AutoViolationScanService.FrameObs
            {
                T = i * 0.5,
                Motion = 8,
                SolidWhiteLane = solidBetweenLanes ? (new Point(0.43, 0.45), new Point(0.43, 0.92)) : null,
                Vehicles = { new NormalizedRect(ax - 0.06, ay, 0.12, 0.16), new NormalizedRect(bx - 0.06, by, 0.12, 0.15) }
            });
        }
        return passFrames;
        }
        var passFrames = PassFrames(solidBetweenLanes: true);
        var passTracks = AutoViolationScanService.BuildVehicleTracks(passFrames);
        var passEv = AutoViolationScanService.FindOvertakingEvents(passFrames, passTracks).ToList();
        Assert(passEv.Any(e => e.Kind == AutoViolationKind.OvertakingViolation && e.ComparisonVehicleBox.HasValue),
            "Two-vehicle overtaking depth-order swap across a solid line was not detected.");
        var legalPass = PassFrames(solidBetweenLanes: false);
        Assert(!AutoViolationScanService.FindOvertakingEvents(legalPass, AutoViolationScanService.BuildVehicleTracks(legalPass)).Any(),
            "Passing across a dashed line (no solid line or no-lane-change marking) must not be flagged as overtaking.");

        // 4. Other-vehicle crosswalk failure-to-yield & School-zone AI marking speeding
        var cwFrames = new List<AutoViolationScanService.FrameObs>();
        for (int i = 0; i < 3; i++)
        {
            cwFrames.Add(new AutoViolationScanService.FrameObs
            {
                T = i * 0.5,
                Motion = 0, // camera car stopped while other car drives through crosswalk with pedestrian
                SchoolZoneMarking = true,
                Crosswalk = new AutoViolationScanService.CrosswalkObs { Left = 0.2, Right = 0.8, Top = 0.62, Bottom = 0.78 },
                Pedestrians = { new NormalizedRect(0.45, 0.54, 0.05, 0.14) },
                Vehicles = { new NormalizedRect(0.28 + i * 0.04, 0.58, 0.12, 0.14) }
            });
        }
        var cwTracks = AutoViolationScanService.BuildVehicleTracks(cwFrames);
        var cwOther = AutoViolationScanService.FindCrosswalkPedestrianEvents(cwFrames, cwTracks).ToList();
        Assert(cwOther.Any(e => e.Subject == AutoViolationSubject.OtherVehicle && e.HasPossibleSchoolZoneContext && e.VehicleBox.HasValue),
            "Other-vehicle crosswalk violation with school-zone context was not detected.");

        var szSpeeds = new[] { new SpeedSample(0, 42), new SpeedSample(1000, 44) };
        var szEv = AutoViolationScanService.FindSpeedingEvents(cwFrames, szSpeeds, null).ToList();
        Assert(szEv.Any(e => e.Kind == AutoViolationKind.SchoolZoneSpeeding && e.HasPossibleSchoolZoneContext),
            "AI school-zone road marking did not trigger SchoolZoneSpeeding over 30 km/h.");

        // 5. Cargo hazard: debris with preceding vehicle vs standalone debris + unsecured truck
        var cargoFrames = new List<AutoViolationScanService.FrameObs>
        {
            new() { T = 0.0, Motion = 6, Vehicles = { new NormalizedRect(0.42, 0.48, 0.16, 0.18) },
                    CargoHazards = { (new NormalizedRect(0.42, 0.48, 0.16, 0.18), CargoHazardClass.UnsecuredCargo) } },
            new() { T = 0.5, Motion = 6, Vehicles = { new NormalizedRect(0.42, 0.47, 0.16, 0.18) },
                    CargoHazards = { (new NormalizedRect(0.42, 0.47, 0.16, 0.18), CargoHazardClass.UnsecuredCargo) } },
            new() { T = 1.0, Motion = 6, Debris = { new NormalizedRect(0.48, 0.68, 0.06, 0.06) },
                    CargoHazards = { (new NormalizedRect(0.42, 0.46, 0.16, 0.18), CargoHazardClass.UnsecuredCargo) } },
            new() { T = 1.5, Motion = 6, Debris = { new NormalizedRect(0.48, 0.69, 0.06, 0.06) } },
            // Separate later debris with no preceding vehicle
            new() { T = 10.0, Motion = 6, Debris = { new NormalizedRect(0.50, 0.72, 0.06, 0.06) } },
            new() { T = 10.5, Motion = 6, Debris = { new NormalizedRect(0.50, 0.73, 0.06, 0.06) } }
        };
        var cargoTracks = AutoViolationScanService.BuildVehicleTracks(cargoFrames);
        var cargoEv = AutoViolationScanService.FindCargoHazardEvents(cargoFrames, cargoTracks).ToList();
        Assert(cargoEv.Any(e => e.HazardBox.HasValue && e.VehicleBox.HasValue && e.Subject == AutoViolationSubject.OtherVehicle),
            "Debris following a preceding vehicle should link its VehicleBox.");
        Assert(cargoEv.Any(e => e.StartMs >= 8000 && e.HazardBox.HasValue && !e.VehicleBox.HasValue),
            "Standalone road debris must not fabricate a VehicleBox origin.");
        Assert(cargoEv.Any(e => !e.HazardBox.HasValue && e.VehicleBox.HasValue && e.Subject == AutoViolationSubject.OtherVehicle),
            "Repeated unsecured-cargo truck detections were not flagged.");

        // 6. MergeEvents preserves ComparisonVehicleBox & HazardBox & DoorBox
        var mergedEv = AutoViolationScanService.MergeEvents(new List<AutoViolationEvent>
        {
            new() { Kind = AutoViolationKind.CargoHazard, Subject = AutoViolationSubject.RecordingVehicle, StartMs = 1000, AnchorMs = 1000, EndMs = 2000, Confidence = 0.4 },
            new() { Kind = AutoViolationKind.CargoHazard, Subject = AutoViolationSubject.RecordingVehicle, StartMs = 1500, AnchorMs = 1500, EndMs = 2500, Confidence = 0.7, HazardBox = new NormalizedRect(0.1, 0.7, 0.05, 0.05), DoorBox = new NormalizedRect(0.2, 0.5, 0.04, 0.10) }
        });
        Assert(mergedEv.Count == 1 && mergedEv[0].HazardBox.HasValue && mergedEv[0].DoorBox.HasValue, "MergeEvents dropped HazardBox/DoorBox.");

        // 7. Railroad crossing (#5): moving without stop (positive) vs full stop before tracks (negative) + pixel detector
        var rrGo = new List<AutoViolationScanService.FrameObs>();
        for (int i = 0; i < 4; i++)
        {
            rrGo.Add(new AutoViolationScanService.FrameObs
            {
                T = i * 0.5,
                Motion = 8.0,
                SpeedKmh = 35,
                Railroad = new AutoViolationScanService.RailroadObs { BarrierScore = 0.80, TrackScore = 0.72, RailY = 0.70, CrossingBox = new Rect(0.2, 0.35, 0.6, 0.04) }
            });
        }
        var rrGoEv = AutoViolationScanService.FindRailroadCrossingEvents(rrGo, AutoViolationScanService.BuildVehicleTracks(rrGo)).ToList();
        Assert(rrGoEv.Any(e => e.Kind == AutoViolationKind.RailroadCrossingViolation && e.LineNormalized.HasValue && e.StopLineBox.HasValue),
            "Moving camera car crossing railroad without stopping was not flagged.");

        var rrStop = new List<AutoViolationScanService.FrameObs>();
        for (int i = 0; i < 4; i++)
        {
            rrStop.Add(new AutoViolationScanService.FrameObs
            {
                T = i * 0.5,
                Motion = i is 1 or 2 ? 0.0 : 5.0,
                SpeedKmh = i is 1 or 2 ? 0 : 12,
                Railroad = new AutoViolationScanService.RailroadObs { BarrierScore = 0.80, TrackScore = 0.72, RailY = 0.70 }
            });
        }
        Assert(AutoViolationScanService.FindRailroadCrossingEvents(rrStop, AutoViolationScanService.BuildVehicleTracks(rrStop)).Count() == 0,
            "Vehicle stopping at railroad crossing must not be flagged.");

        // Synthetic pixel test for yellow/dark barrier bars + parallel horizontal tracks
        {
            const int pw = 160, ph = 90;
            byte[] buf = new byte[pw * ph * 4];
            for (int y = 30; y <= 39; y++)
            {
                for (int x = 24; x < 136; x++)
                {
                    bool yellow = ((x - 24) / 14) % 2 == 0;
                    int idx = (y * pw + x) * 4;
                    buf[idx] = yellow ? (byte)20 : (byte)25;
                    buf[idx + 1] = yellow ? (byte)200 : (byte)25;
                    buf[idx + 2] = yellow ? (byte)240 : (byte)25;
                    buf[idx + 3] = 255;
                }
            }
            for (int x = 24; x < 136; x++)
            {
                foreach (int ry in new[] { 58, 59, 60, 68, 69, 70 })
                {
                    int idx = (ry * pw + x) * 4;
                    buf[idx] = 160; buf[idx + 1] = 160; buf[idx + 2] = 160; buf[idx + 3] = 255;
                }
            }
            var rrPxObs = new AutoViolationScanService.FrameObs();
            AutoViolationScanService.DetectRailroadCrossing(buf, pw, ph, rrPxObs, new List<Int32Rect>());
            Assert(rrPxObs.Railroad is { BarrierScore: >= 0.55, TrackScore: >= 0.40 },
                $"Synthetic railroad barrier + parallel track pixel detector failed (barrier={rrPxObs.Railroad?.BarrierScore}, track={rrPxObs.Railroad?.TrackScore}).");
        }

        // 8. Sidewalk intrusion (#9): moving vehicle crossing curb vs stationary parked vehicle
        var swMove = new List<AutoViolationScanService.FrameObs>();
        for (int i = 0; i < 6; i++)
        {
            double cx = 0.54 + i * 0.055; // crosses right curb (~0.66) moving onto sidewalk side
            swMove.Add(new AutoViolationScanService.FrameObs
            {
                T = i * 0.5,
                Motion = 5.0,
                Sidewalk = new AutoViolationScanService.SidewalkObs { IsRightSide = true, Start = new Point(0.56, 0.58), End = new Point(0.72, 0.92), HasPedestrian = true },
                Vehicles = { new NormalizedRect(cx - 0.06, 0.62, 0.12, 0.16) }
            });
        }
        var swMoveEv = AutoViolationScanService.FindSidewalkIntrusionEvents(swMove, AutoViolationScanService.BuildVehicleTracks(swMove)).ToList();
        Assert(swMoveEv.Any(e => e.Kind == AutoViolationKind.SidewalkIntrusion && e.LineNormalized.HasValue && e.VehicleBox.HasValue),
            "Moving vehicle crossing onto sidewalk was not flagged.");

        var swParked = new List<AutoViolationScanService.FrameObs>();
        for (int i = 0; i < 6; i++)
        {
            swParked.Add(new AutoViolationScanService.FrameObs
            {
                T = i * 0.5,
                Motion = 0.0,
                Sidewalk = new AutoViolationScanService.SidewalkObs { IsRightSide = true, Start = new Point(0.56, 0.58), End = new Point(0.72, 0.92) },
                Vehicles = { new NormalizedRect(0.68, 0.62, 0.12, 0.16) }
            });
        }
        Assert(!AutoViolationScanService.FindSidewalkIntrusionEvents(swParked, AutoViolationScanService.BuildVehicleTracks(swParked)).Any(),
            "Stationary parked vehicle near curb must not be flagged as sidewalk intrusion.");

        // 9. Open-door departure (#10): asymmetric flank jump + departure vs symmetric lighting flash
        static float[] ConstPatch(float v) => Enumerable.Repeat(v, 36).ToArray();
        var odFrames = new List<AutoViolationScanService.FrameObs>();
        for (int i = 0; i < 6; i++)
        {
            bool opened = i >= 2;
            double x = i < 2 ? 0.35 : 0.35 + (i - 1) * 0.025;
            double y = i < 2 ? 0.55 : 0.55 - (i - 1) * 0.01;
            double w = opened ? 0.165 : 0.13;
            var box = new NormalizedRect(x, y, w, 0.18);
            odFrames.Add(new AutoViolationScanService.FrameObs
            {
                T = i * 0.4,
                Motion = 0.5,
                Vehicles = { box },
                VehicleAppearances =
                {
                    new AutoViolationScanService.VehicleAppearance
                    {
                        Box = box,
                        LeftFlank = ConstPatch(0.30f),
                        RightFlank = ConstPatch(opened ? 0.62f : 0.30f)
                    }
                }
            });
        }
        var odEv = AutoViolationScanService.FindOpenDoorDepartureEvents(odFrames, AutoViolationScanService.BuildVehicleTracks(odFrames)).ToList();
        Assert(odEv.Any(e => e.Kind == AutoViolationKind.OpenDoorDeparture && e.VehicleBox.HasValue && e.DoorBox.HasValue),
            "Asymmetric door opening followed by departure was not detected.");

        var odSym = new List<AutoViolationScanService.FrameObs>();
        for (int i = 0; i < 6; i++)
        {
            double x = i < 2 ? 0.35 : 0.35 + (i - 1) * 0.02;
            var box = new NormalizedRect(x, 0.55, 0.13, 0.18);
            float patchVal = i >= 2 ? 0.55f : 0.30f; // global symmetric lighting change on BOTH sides
            odSym.Add(new AutoViolationScanService.FrameObs
            {
                T = i * 0.4,
                Motion = 0.5,
                Vehicles = { box },
                VehicleAppearances =
                {
                    new AutoViolationScanService.VehicleAppearance
                    {
                        Box = box,
                        LeftFlank = ConstPatch(patchVal),
                        RightFlank = ConstPatch(patchVal)
                    }
                }
            });
        }
        Assert(!AutoViolationScanService.FindOpenDoorDepartureEvents(odSym, AutoViolationScanService.BuildVehicleTracks(odSym)).Any(),
            "Symmetric illumination change on both flanks must not trigger OpenDoorDeparture.");

        // 10. Irregular weaving (#8 indirect): >= 3 oscillations vs smooth single lane change
        var wvPos = new List<AutoViolationScanService.FrameObs>();
        double[] wvOffsets = { 0.46, 0.50, 0.54, 0.50, 0.45, 0.50, 0.55, 0.50, 0.45, 0.50, 0.54, 0.50, 0.46 };
        for (int i = 0; i < wvOffsets.Length; i++)
        {
            wvPos.Add(new AutoViolationScanService.FrameObs
            {
                T = i * 0.35,
                Motion = 6.0,
                Vehicles = { new NormalizedRect(wvOffsets[i] - 0.07, 0.58, 0.14, 0.16) }
            });
        }
        var wvPosEv = AutoViolationScanService.FindIrregularWeavingEvents(wvPos, AutoViolationScanService.BuildVehicleTracks(wvPos)).ToList();
        Assert(wvPosEv.Any(e => e.Kind == AutoViolationKind.IrregularWeaving && e.VehicleBox.HasValue),
            "Repeated lateral weaving (>= 3 reversals) was not detected.");

        var wvNeg = new List<AutoViolationScanService.FrameObs>();
        for (int i = 0; i < 10; i++)
        {
            wvNeg.Add(new AutoViolationScanService.FrameObs
            {
                T = i * 0.45,
                Motion = 6.0,
                Vehicles = { new NormalizedRect(0.35 + i * 0.015, 0.58, 0.12, 0.16) }
            });
        }
        Assert(!AutoViolationScanService.FindIrregularWeavingEvents(wvNeg, AutoViolationScanService.BuildVehicleTracks(wvNeg)).Any(),
            "Smooth single lane change must not be flagged as IrregularWeaving.");

        // 11. Scan duration estimator sanity
        var estShort = AutoViolationScanService.EstimateScanDuration(60_000);
        var estLong = AutoViolationScanService.EstimateScanDuration(1_800_000);
        Assert(estShort.EstimatedFrames == 180 && estShort.MinSeconds > 0 && estShort.MaxSeconds > estShort.MinSeconds &&
               estLong.EstimatedFrames == 3600 && estLong.MaxSeconds > estShort.MaxSeconds &&
               !string.IsNullOrWhiteSpace(AutoViolationScanService.FormatEstimatedRange(estShort)),
            "EstimateScanDuration produced invalid bounds or frame counts.");
    }
}
