using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FreedomToVideo.Engines;
using FreedomToVideo.Services;
using FreedomToVideo.ViewModels;
using FreedomToVideo.Views;

namespace AutoScanRunner;

/// <summary>
/// --demo-video &lt;clip&gt; &lt;outDir&gt; &lt;sceneSeconds csv&gt;: drives the real app off-screen through the user-guide
/// scenes (open → pre-open analysis → review → workbench → adjustments → A–B) and records the composed window
/// at ~10 fps as JPEG frames plus frames.ffconcat (exact per-frame durations) and scenes.txt (scene start seconds).
/// Each scene lasts at least its narration length.
/// </summary>
internal static class DemoRecorder
{
    private const int W = 1600, H = 900;

    public static int Run(string clip, string outDir, string sceneCsv)
    {
        double[] minSec = sceneCsv.Split(',').Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        string frames = Path.Combine(Path.GetFullPath(outDir), "frames");
        Directory.CreateDirectory(frames);
        foreach (string f in Directory.GetFiles(frames)) File.Delete(f);

        Application application = AppSnapshot.CreateTestApplication();
        LanguageManager.Instance.Initialize(AppLanguage.Korean);
        var frame = new DispatcherFrame();
        int exit = 1;
        var clock = Stopwatch.StartNew();
        var frameTimes = new List<(string File, double T)>();
        var sceneStarts = new List<double>();
        var writers = new List<Task>();
        MainWindow? main = null;

        DispatcherTimer timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            if (main is null) return;
            try
            {
                BitmapSource shot = Compose(application, main);
                string name = $"f{frameTimes.Count:D6}.jpg";
                frameTimes.Add((name, clock.Elapsed.TotalSeconds));
                string path = Path.Combine(frames, name);
                writers.Add(Task.Run(() =>
                {
                    var enc = new JpegBitmapEncoder { QualityLevel = 92 };
                    enc.Frames.Add(BitmapFrame.Create(shot));
                    using FileStream fs = File.Create(path);
                    enc.Save(fs);
                }));
            }
            catch (Exception ex) { Console.Error.WriteLine("capture: " + ex.Message); }
        };

        application.Dispatcher.BeginInvoke(async () =>
        {
            string settingsPath = Path.Combine(Path.GetTempPath(), $"ftv-demo-{Guid.NewGuid():N}.json");
            try
            {
                var settings = new SettingsService(settingsPath);
                settings.Current.HasCompletedTutorial = true;
                settings.Current.ShowBeginnerTips = false;
                settings.Current.Theme = AppTheme.Light;
                settings.Current.EditorLayoutThemeApplied = true;
                main = new MainWindow(settings)
                {
                    WindowState = WindowState.Normal, Width = W, Height = H,
                    WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = -4000,
                    ShowInTaskbar = false, ShowActivated = false
                };
                main.Show();
                var vm = (MainViewModel)main.DataContext;
                vm.DefaultPreOpenAnalysisMode = PreOpenAnalysisMode.Prompt;
                await Task.Delay(800);
                timer.Start();

                async Task Scene(int i, Func<Task>? action = null)
                {
                    sceneStarts.Add(clock.Elapsed.TotalSeconds);
                    double start = clock.Elapsed.TotalSeconds;
                    if (action is not null) await action();
                    double left = minSec[i] - (clock.Elapsed.TotalSeconds - start);
                    if (left > 0) await Task.Delay(TimeSpan.FromSeconds(left));
                }

                // 1. Start screen
                await Scene(0);
                // 2. Open: the pre-open prompt appears at the end of this scene
                Task openTask = Task.CompletedTask;
                TimelineAnalysisPromptWindow? prompt = null;
                await Scene(1);
                openTask = vm.OpenFileAsync(clip);
                for (int i = 0; i < 200 && prompt is null; i++)
                {
                    await Task.Delay(50);
                    prompt = application.Windows.OfType<TimelineAnalysisPromptWindow>().FirstOrDefault(w => w.IsLoaded);
                }
                if (prompt is null) throw new InvalidOperationException("analysis prompt did not appear");
                prompt.Left = -4000; prompt.Top = -4000;
                // 3. Prompt with estimate
                await Scene(2);
                // 4. Analyse: click the analyse button and wait until the video is open
                await Scene(3, async () =>
                {
                    if (prompt.FindName("AnalyzeButton") is Button analyze)
                        analyze.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    await openTask;
                    await SwitchToVlcAsync(vm);
                    var swv = Stopwatch.StartNew();
                    while (vm.AutoViolationEvents.Count > 0 && swv.ElapsedMilliseconds < 8000) await Task.Delay(100);
                    swv.Restart();
                    while (vm.AutoViolationEvents.Count == 0 && swv.ElapsedMilliseconds < 90000) await Task.Delay(200);
                    await Task.Delay(1500);
                    Console.WriteLine($"after vlc switch events={vm.AutoViolationEvents.Count}");
                });
                // 5. Timeline + review list
                await Scene(4, async () =>
                {
                    vm.NavigatorTabIndex = 2;
                    vm.SeekToTimelineMs(0);
                    await Task.Delay(300);
                });
                // 6. Jump to the first candidate and play around it
                await Scene(5, async () =>
                {
                    var ev = vm.AutoViolationEvents.FirstOrDefault();
                    if (ev is not null) vm.JumpToAutoViolation(ev);
                    await Task.Delay(1200);
                    await StepPlayAsync(vm, 5000);
                });
                // 7. Forensic workbench
                ForensicWorkbenchWindow? wb = null;
                Task wbTask = Task.CompletedTask;
                await Scene(6, async () =>
                {
                    var ev = vm.AutoViolationEvents.FirstOrDefault();
                    if (ev is not null) { vm.JumpToAutoViolation(ev); await Task.Delay(400); vm.SelectedAutoViolation = ev; }
                    Console.WriteLine($"pre-open busy={vm.IsBusy} media={vm.HasMedia} playing={vm.IsPlaying} ev={ev?.Kind}");
                    wbTask = ev is null ? Task.CompletedTask : (Task)typeof(MainViewModel).GetMethod("OpenForensicWorkbenchAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, new[] { typeof(FreedomToVideo.Forensics.AutoViolationEvent) })!.Invoke(vm, new object?[] { ev })!;
                    for (int i = 0; i < 400 && wb is null; i++)
                    {
                        await Task.Delay(50);
                        wb = application.Windows.OfType<ForensicWorkbenchWindow>().FirstOrDefault(w => w.IsLoaded);
                    }
                    Console.WriteLine("task=" + wbTask.Status + " windows=" + string.Join(",", application.Windows.OfType<Window>().Select(w => w.GetType().Name + ":" + w.IsLoaded)));
                    Console.WriteLine($"workbench={(wb is null ? "none" : "open")} selected={vm.SelectedAutoViolation is not null} busy={vm.IsBusy} events={vm.AutoViolationEvents.Count}");
                    if (wb is not null)
                    {
                        wb.WindowStartupLocation = WindowStartupLocation.Manual;
                        wb.Left = -4000; wb.Top = -4000; wb.Width = 1360; wb.Height = 820; wb.ShowInTaskbar = false;
                    }
                });
                wb?.Close();
                await wbTask;
                // 8. Video adjustments
                await Scene(7, async () =>
                {
                    vm.IsColorPanelOpen = true;
                    for (int s = 0; s <= 20; s++) { vm.Brightness = s; vm.Contrast = s * 0.8; await Task.Delay(120); }
                    await Task.Delay(4000);
                    vm.ApplyColorPresetCommand.Execute("default");
                });
                vm.IsColorPanelOpen = false;
                // 9. A–B section
                await Scene(8, async () =>
                {
                    await Task.Delay(1500);
                    vm.SetLoopACommand.Execute(null);
                    await StepPlayAsync(vm, 4500);
                    vm.SetLoopBCommand.Execute(null);
                });
                // 10. Outro: play the section
                await Scene(9, async () => await StepPlayAsync(vm, (int)(minSec[9] * 1000) - 300));
                if (vm.IsPlaying && vm.PlayPauseCommand.CanExecute(null)) vm.PlayPauseCommand.Execute(null);
                sceneStarts.Add(clock.Elapsed.TotalSeconds);
                timer.Stop();
                await Task.WhenAll(writers);
                exit = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally
            {
                timer.Stop();
                main?.Close();
                try { File.Delete(settingsPath); } catch { }
                frame.Continue = false;
            }
        });
        Dispatcher.PushFrame(frame);

        var sb = new StringBuilder("ffconcat version 1.0\n");
        for (int i = 0; i < frameTimes.Count; i++)
        {
            double next = i + 1 < frameTimes.Count ? frameTimes[i + 1].T : frameTimes[i].T + 0.1;
            sb.Append($"file 'frames/{frameTimes[i].File}'\nduration {(next - frameTimes[i].T).ToString("0.###", CultureInfo.InvariantCulture)}\n");
        }
        if (frameTimes.Count > 0) sb.Append($"file 'frames/{frameTimes[^1].File}'\n");
        File.WriteAllText(Path.Combine(outDir, "frames.ffconcat"), sb.ToString());
        double origin = frameTimes.Count > 0 ? frameTimes[0].T : 0;
        File.WriteAllLines(Path.Combine(outDir, "scenes.txt"), sceneStarts.Select(s => Math.Max(0, s - origin).ToString("0.###", CultureInfo.InvariantCulture)));
        Console.WriteLine($"frames={frameTimes.Count} scenes={sceneStarts.Count}");
        return exit;
    }

    private static BitmapSource Compose(Application app, MainWindow main)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            DrawWindow(dc, main, new Rect(0, 0, W, H));
            Window? top = app.Windows.OfType<Window>().FirstOrDefault(w => w.IsLoaded && w.IsVisible &&
                (w is TimelineAnalysisPromptWindow || w is ForensicWorkbenchWindow));
            if (top?.Content is FrameworkElement c && c.ActualWidth > 0)
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(110, 0, 0, 0)), null, new Rect(0, 0, W, H));
                double s = Math.Min(1.0, Math.Min((W - 80) / c.ActualWidth, (H - 60) / c.ActualHeight));
                double w = c.ActualWidth * s, h = c.ActualHeight * s;
                DrawWindow(dc, top, new Rect((W - w) / 2, (H - h) / 2, w, h));
            }
        }
        var rtb = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static void DrawWindow(DrawingContext dc, Window window, Rect target)
    {
        if (window.Content is not FrameworkElement content || content.ActualWidth <= 0) return;
        if (window.Background is Brush bg) dc.DrawRectangle(bg, null, target);
        dc.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.Uniform, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, target);
    }

    /// <summary>Plays for the given time, then pauses.</summary>
    private static async Task StepPlayAsync(MainViewModel vm, int durationMs)
    {
        if (!vm.IsPlaying && vm.PlayPauseCommand.CanExecute(null)) vm.PlayPauseCommand.Execute(null);
        await Task.Delay(durationMs);
        if (vm.IsPlaying && vm.PlayPauseCommand.CanExecute(null)) vm.PlayPauseCommand.Execute(null);
    }

    private static async Task SwitchToVlcAsync(MainViewModel vm)
    {
        if (vm.IsPrecisionEngine && VlcCompatibilityEngine.IsAvailable)
        {
            bool prev = vm.IsExpertMode;
            vm.IsExpertMode = true;
            if (vm.ToggleEngineCommand.CanExecute(null))
            {
                vm.ToggleEngineCommand.Execute(null);
                var sw = Stopwatch.StartNew();
                while ((vm.IsBusy || vm.IsPrecisionEngine) && sw.ElapsedMilliseconds < 15000) await Task.Delay(50);
            }
            vm.IsExpertMode = prev;
        }
        await Task.Delay(600);
    }
}
