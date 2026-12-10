using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FreedomToVideo.AI;
using FreedomToVideo.Engines;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Services;
using FreedomToVideo.ViewModels;
using FreedomToVideo.Views;

namespace AutoScanRunner;

internal static class UiAudit
{
    public static int Run(string source, string output)
    {
        source = Path.GetFullPath(source);
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        var app = AppSnapshot.CreateTestApplication();
        // Keep rendering checks independent of the machine's DirectML driver.
        AiAcceleratorService.Instance.Mode = AiAccelerationMode.CpuOnly;
        var dispatcherFrame = new DispatcherFrame();
        int exit = 1;
        app.Dispatcher.BeginInvoke(async () =>
        {
            string settingsPath = Path.Combine(Path.GetTempPath(), $"ftv-ui-audit-{Guid.NewGuid():N}.json");
            MainWindow? main = null;
            try
            {
                LanguageManager.Instance.Initialize(AppLanguage.Korean);
                var settings = new SettingsService(settingsPath);
                settings.Current.HasCompletedTutorial = true;
                settings.Current.ShowBeginnerTips = false;
                settings.Current.Theme = AppTheme.Dark;
                settings.Current.EditorLayoutThemeApplied = true;
                main = new MainWindow(settings)
                {
                    WindowState = WindowState.Normal, Width = 1024, Height = 640, ShowInTaskbar = false, ShowActivated = false
                };
                main.Show();
                await Snapshot(main, "main-empty-ko", output);
                var vm = (MainViewModel)main.DataContext;
                vm.DefaultPreOpenAnalysisMode = PreOpenAnalysisMode.Skip;
                await vm.OpenFileAsync(source);
                var image = await MediaEngineBase.GrabFrameViaFfmpegAsync(source, 0, 0)
                    ?? throw new InvalidOperationException("Could not load the audit frame.");
                foreach (var (language, theme, suffix) in new[] { (AppLanguage.Korean, AppTheme.Dark, "ko"), (AppLanguage.English, AppTheme.Light, "en") })
                {
                LanguageManager.Instance.SetLanguage(language);
                ThemeService.Apply(theme);
                await Snapshot(main, $"main-player-{suffix}", output);
                vm.IsExpertMode = true;
                vm.ToggleColorPanelCommand.Execute(null);
                await Snapshot(main, $"main-expert-color-{suffix}", output);
                AssertContained(main, "ViewerTransport", "ViewerTimecode", "SeekButtonsArea", "ViewerAudioOptions");
                vm.ToggleColorPanelCommand.Execute(null);
                var channel = new RedactedChannelSource(source, 0, 0, "CH 1");
                string name = Path.GetFileName(source);
                var dialogs = new (string Name, Func<Window> Create)[]
                {
                    ("workbench", () => new ForensicWorkbenchWindow(source, name, image, 0, 2200, vm.Metadata, Array.Empty<FreedomToVideo.Models.TimelineBookmark>())),
                    ("plate", () => new PlateInspectorWindow(image, name, videoFilePath: source)),
                    ("redaction-video", () => new RedactionExportWindow(image, RedactionExportKind.SegmentVideo, "audit", output,
                        sourceVideoPath: source, startMs: 0, endMs: 2200, singleChannel: channel)),
                    ("redaction-image", () => new RedactionExportWindow(image, RedactionExportKind.ImageCapture, "audit", output,
                        sourceVideoPath: source, singleChannel: channel)),
                    ("auto-redaction", () => new AutomaticPersonRedactionWindow(new[] { channel }, vm.DurationMs, source, false, (0, 2200))),
                    ("metadata", () => new MetadataWindow(new MetadataViewModel { Metadata = vm.Metadata })),
                    ("jump", () => new JumpToTimeWindow(0, vm.DurationMs, vm.Fps)),
                    ("guide", () => new BeginnerGuideWindow(true, onLaunchInteractiveTour: () => { })),
                    ("shortcuts", () => new ShortcutsWindow()),
                    ("about", () => new AboutWindow()),
                    ("repair", () => new RepairVideoWindow(source)),
                    ("preprocess", () => new PreprocessWindow(new ProprietaryFormatProcessor(), source)),
                    ("analysis-prompt", () => new TimelineAnalysisPromptWindow(source, name, vm.DurationMs, image.PixelWidth, image.PixelHeight, vm.Fps)),
                    ("diagnostics", () => new DiagnosticReportWindow(DiagnosticReportService.Describe(null, "UiAudit")))
                };
                foreach (var (screenName, create) in dialogs)
                {
                    Window dialog = create();
                    try
                    {
                        dialog.Owner = main;
                        dialog.ShowInTaskbar = false;
                        dialog.Width = Math.Min(dialog.Width, 940);
                        if (double.IsFinite(dialog.Height)) dialog.Height = Math.Min(dialog.Height, 615);
                        dialog.Show();
                        await Snapshot(dialog, $"{screenName}-{suffix}", output);
                        if (dialog is JumpToTimeWindow)
                        {
                            var input = (TextBox)dialog.FindName("InputBox");
                            var error = (TextBlock)dialog.FindName("InputError");
                            input.Text = "1e300";
                            ((Button)dialog.FindName("JumpButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            if (!error.IsVisible || input.Text != "1e300" || FocusManager.GetFocusedElement(dialog) != input)
                                throw new InvalidOperationException("Invalid time did not preserve the input and return focus.");
                            await Snapshot(dialog, $"jump-invalid-{suffix}", output);
                        }
                        if (dialog is RedactionExportWindow)
                        {
                            ((Expander)dialog.FindName("DetailsExpander")).IsExpanded = true;
                            var addRegion = (Button)dialog.FindName("AddRegionButton");
                            var options = (ScrollViewer)dialog.FindName("OptionsScrollViewer");
                            await Task.Delay(250);
                            for (int attempt = 0; attempt < 20; attempt++)
                            {
                                await Task.Delay(50);
                                addRegion.BringIntoView();
                                dialog.UpdateLayout();
                                if (Contains(options, addRegion)) break;
                            }
                            AssertContained(dialog, "OptionsScrollViewer", "AddRegionButton");
                            addRegion.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            if (((RedactionExportWindow)dialog).Regions.Count != 1)
                                throw new InvalidOperationException("Could not add a mask using the expanded options.");
                            await Snapshot(dialog, $"{screenName}-options-{suffix}", output);
                            AssertContained(dialog, null, "ExportPrimaryButton");
                        }
                        if (dialog is PlateInspectorWindow)
                        {
                            ((Expander)dialog.FindName("ManualPlateExpander")).IsExpanded = true;
                            dialog.UpdateLayout();
                            var x = (TextBox)dialog.FindName("ManualX");
                            var add = (Button)dialog.FindName("ManualPlateAddButton");
                            var error = (TextBlock)dialog.FindName("ManualPlateError");
                            x.Text = image.PixelWidth.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            if (error.Visibility != Visibility.Visible) throw new InvalidOperationException("An out-of-bounds plate region was accepted.");
                            x.Text = "12";
                            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            if (error.Visibility != Visibility.Collapsed || ((ListBox)dialog.FindName("DetectionsList")).SelectedItem is null)
                                throw new InvalidOperationException("A valid plate region could not be created via coordinates.");
                            await Snapshot(dialog, $"plate-manual-{suffix}", output);
                        }
                        if (dialog is ForensicWorkbenchWindow)
                        {
                            var presets = (ComboBox)dialog.FindName("MajorPresetCombo");
                            object previous = presets.SelectedItem;
                            presets.SelectedItem = presets.Items.OfType<ComboBoxItem>()
                                .Single(item => Equals(item.Tag, nameof(MajorViolationPreset.OverTakingSolidLine)));
                            if (!((FrameworkElement)dialog.FindName("ComparisonVehiclePanel")).IsVisible)
                                throw new InvalidOperationException("The second vehicle control is missing from the overtaking preset.");
                            await Snapshot(dialog, $"workbench-overtaking-{suffix}", output);
                            presets.SelectedItem = previous;
                        }
                        TabControl? tabs = FindVisibleTabs((DependencyObject)dialog.Content);
                        if (tabs is not null)
                        {
                            for (int index = 1; index < tabs.Items.Count; index++)
                            {
                                tabs.SelectedIndex = index;
                                await Snapshot(dialog, $"{screenName}-tab{index + 1}-{suffix}", output);
                            }
                        }
                    }
                    finally { dialog.Close(); }
                }
                var tour = new TutorialOverlayWindow();
                tour.AttachAndShow(main, new[] { new TutorialStepSpec("L.Open", "L.TipOpen", () => main.FindName("ToolbarOpenButton") as FrameworkElement) }, () => { });
                await Snapshot(tour, $"tutorial-{suffix}", output);
                tour.Close();
                }
                LanguageManager.Instance.SetLanguage(AppLanguage.Korean);
                ThemeService.Apply(AppTheme.Dark);
                Console.WriteLine($"TOTAL wrong-language={_wrongLanguage} clipped={_clipped} low-contrast={_lowContrast}");
                exit = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally
            {
                main?.Close();
                File.Delete(settingsPath);
                dispatcherFrame.Continue = false;
            }
        });
        Dispatcher.PushFrame(dispatcherFrame);
        return exit;
    }

    private static void AssertContained(Window window, string? parentName, params string[] names)
    {
        var parent = (FrameworkElement)(parentName is null ? window.Content : window.FindName(parentName));
        foreach (string name in names)
        {
            var control = (FrameworkElement)window.FindName(name);
            if (!Contains(parent, control))
                throw new InvalidOperationException($"{name} is clipped or hidden in {window.GetType().Name}.");
        }
    }

    private static bool Contains(FrameworkElement parent, FrameworkElement control)
    {
        if (!control.IsVisible || control.ActualWidth < 1 || control.ActualHeight < 1) return false;
        Rect bounds = control.TransformToAncestor(parent).TransformBounds(new Rect(control.RenderSize));
        var available = new Rect(parent.RenderSize);
        available.Inflate(1, 1);
        return available.Contains(bounds);
    }

    private static async Task Snapshot(Window window, string name, string output)
    {
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
        if (window.Content is not FrameworkElement root) throw new InvalidOperationException($"Missing content for {name}.");
        var controls = Descendants(root).OfType<Control>()
            .Where(c => c.IsVisible && c.IsEnabled && c.Focusable && c.Name != "ExpanderButton" &&
                        c is ButtonBase or Slider or ComboBox or TextBox)
            .ToArray();
        string[] unnamed = controls.Where(c => string.IsNullOrWhiteSpace(UIElementAutomationPeer.CreatePeerForElement(c)?.GetName()))
            .Select(c => string.IsNullOrEmpty(c.Name) ? c.GetType().Name : c.Name).Distinct().ToArray();
        Console.WriteLine($"{name}: {root.ActualWidth:0}x{root.ActualHeight:0} controls={controls.Length} unnamed=[{string.Join(", ", unnamed)}]");
        ReportText(root, name);
        AppSnapshot.SaveWindowPng(window, Path.Combine(output, name + ".png"));
    }

    private static int _wrongLanguage, _clipped;
    private static readonly System.Text.RegularExpressions.Regex Hangul = new("[\uAC00-\uD7A3]");
    private static readonly System.Text.RegularExpressions.Regex EnglishWord = new("[A-Za-z]{4,}");
    // Product names, codecs, units and standards that stay in Latin script in Korean UI as well.
    private static readonly string[] KoreanAllowed =
    {
        "Freedom", "Video", "FFmpeg", "Flyleaf", "VLC", "ONNX", "YOLO", "YOLOX", "YOLOv", "DirectML", "Intel", "Boost", "OpenCV",
        "Windows", "SHA-256", "MD5", "SBOM", "Frame", "KRDS", "GPL", "License", "General", "Public", "Tesseract", "PaddleOCR",
        "Space", "Ctrl", "Shift", "Enter", "Home", "Tab", "Delete", "Esc", "MPEG", "H.264", "HEVC", "AVC", "JPEG", "WAVE", "Mono",
        "Stereo", "Main", "High", "Baseline", "progressive", "mp4", "avi", "yuv", "pcm", "aac", "h264", "hevc", "mov", "Lavf",
        "isom", "mp42", "audit", "UiAudit", "Microsoft", "NVIDIA", "GeForce", "Radeon", "Graphics", "Arc", "Core", "Ultra",
        "police", "gmail", "github", "http", "https", "Apache", "MIT", "BSD", "LGPL", "Unlicense", "zlib", "Corporation"
    };

    private static void ReportText(FrameworkElement root, string screen)
    {
        bool english = screen.EndsWith("-en", StringComparison.Ordinal);
        var seen = new HashSet<string>();
        foreach (var element in Descendants(root).OfType<FrameworkElement>().Where(e => e.IsVisible))
        {
            var texts = new List<(string Kind, string Text)>();
            if (element is TextBlock block && !string.IsNullOrWhiteSpace(block.Text) && block.TemplatedParent is not TextBox)
            {
                texts.Add(("text", block.Text));
                if (block.TextWrapping == TextWrapping.NoWrap && block.ActualWidth > 0)
                {
                    var formatted = new FormattedText(block.Text, System.Globalization.CultureInfo.CurrentUICulture, block.FlowDirection,
                        new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch), block.FontSize, Brushes.Black,
                        VisualTreeHelper.GetDpi(block).PixelsPerDip);
                    double available = block.ActualWidth - block.Padding.Left - block.Padding.Right;
                    if (formatted.WidthIncludingTrailingWhitespace > available + 1.5 && seen.Add("clip:" + block.Text))
                    {
                        _clipped++;
                        Console.WriteLine($"  CLIP [{screen}] need={formatted.WidthIncludingTrailingWhitespace:0} have={available:0} \"{Short(block.Text)}\"");
                    }
                }
            }
            if (element is TextBlock shown && !string.IsNullOrWhiteSpace(shown.Text) && shown.TemplatedParent is not TextBox && shown.ActualWidth > 0)
            {
                CheckOffscreen(root, shown, screen, seen);
                CheckContrast(shown, screen, seen);
            }
            if (element.ToolTip is string tip) texts.Add(("tooltip", tip));
            string a11y = System.Windows.Automation.AutomationProperties.GetName(element);
            if (!string.IsNullOrWhiteSpace(a11y)) texts.Add(("a11y", a11y));
            foreach (var (kind, text) in texts)
            {
                bool wrong = english ? Hangul.IsMatch(text) && !text.Contains("한국어", StringComparison.Ordinal)
                    : !Hangul.IsMatch(text) && EnglishWord.Matches(text).Any(m => !KoreanAllowed.Any(a => m.Value.StartsWith(a, StringComparison.OrdinalIgnoreCase)));
                if (wrong && seen.Add(kind + ":" + text))
                {
                    _wrongLanguage++;
                    Console.WriteLine($"  LANG [{screen}] {kind} \"{Short(text)}\"");
                }
            }
        }
    }

    private static int _lowContrast;

    /// <summary>Flags text pushed past the window edge (not inside something the user can scroll).</summary>
    private static void CheckOffscreen(FrameworkElement root, TextBlock block, string screen, HashSet<string> seen)
    {
        // Text keeps its full size but a parent panel or the window cuts it off (combo boxes, check boxes,
        // fixed-width columns, tab strips). Walk up until something the user can scroll.
        var glyphs = new FormattedText(block.Text, System.Globalization.CultureInfo.CurrentUICulture, block.FlowDirection,
            new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch), block.FontSize, Brushes.Black,
            VisualTreeHelper.GetDpi(block).PixelsPerDip)
        { MaxTextWidth = block.TextWrapping == TextWrapping.NoWrap ? 0 : Math.Max(1, block.ActualWidth) };
        double inkWidth = block.TextWrapping == TextWrapping.NoWrap ? glyphs.WidthIncludingTrailingWhitespace : block.ActualWidth;
        for (DependencyObject? p = VisualTreeHelper.GetParent(block); p is not null; p = VisualTreeHelper.GetParent(p))
        {
            if (p is ScrollContentPresenter or Popup or Canvas or Viewbox) return;
            if (p is not FrameworkElement { ActualWidth: > 0 } box) continue;
            Rect bounds;
            try { bounds = block.TransformToAncestor(box).TransformBounds(new Rect(0, 0, inkWidth, block.ActualHeight)); }
            catch (InvalidOperationException) { return; }
            double over = bounds.Right - box.ActualWidth;
            if (over > 2 && seen.Add("off:" + block.Text))
            {
                _clipped++;
                Console.WriteLine($"  CLIP [{screen}] cut by {box.GetType().Name} {over:0}px \"{Short(block.Text)}\"");
                return;
            }
            if (p == root) return;
        }
    }

    /// <summary>WCAG 2.1 AA (also required by KRDS): 4.5:1 for normal text, 3:1 for large text.</summary>
    private static void CheckContrast(TextBlock block, string screen, HashSet<string> seen)
    {
        if (block.Foreground is not SolidColorBrush fg || block.Opacity < 1 || block.Text.Trim() is "●" or "○") return;
        for (DependencyObject? p = block; p is not null; p = VisualTreeHelper.GetParent(p))
            if (p is UIElement { IsEnabled: false } || p is UIElement { Opacity: < 0.99 }) return; // disabled text is exempt
        Color? back = null;
        for (DependencyObject? p = block; p is not null && back is null; p = VisualTreeHelper.GetParent(p))
        {
            Brush? b = p switch { Border bd => bd.Background, Panel pn => pn.Background, CheckBox or RadioButton => null, Control c => c.Background, TextBlock t when t != block => t.Background, _ => null };
            if (b is SolidColorBrush { Color.A: > 200 } s) back = s.Color;
            else if (b is not null and not SolidColorBrush) return; // images/gradients: can't judge
        }
        if (back is null) return;
        double ratio = Contrast(fg.Color, back.Value);
        bool large = block.FontSize >= 24 || (block.FontSize >= 18.66 && block.FontWeight.ToOpenTypeWeight() >= 700);
        if (ratio < (large ? 3.0 : 4.5) && seen.Add("contrast:" + block.Text))
        {
            _lowContrast++;
            Console.WriteLine($"  CONTRAST [{screen}] {ratio:0.00}:1 fg={fg.Color} bg={back} size={block.FontSize:0.#} \"{Short(block.Text)}\"");
        }
    }

    private static double Contrast(Color a, Color b)
    {
        static double Lum(Color c)
        {
            static double Ch(byte v) { double s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
            return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
        }
        double la = Lum(a), lb = Lum(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static string Short(string text) => text.Replace("\n", " ⏎ ").Length > 90 ? text.Replace("\n", " ⏎ ")[..90] + "…" : text.Replace("\n", " ⏎ ");

    private static TabControl? FindVisibleTabs(DependencyObject root) => Descendants(root)
        .OfType<TabControl>().FirstOrDefault(tabs => tabs.IsVisible && tabs.Items.Count > 1);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
