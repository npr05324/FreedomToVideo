using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FreedomToVideo.Services;

namespace FreedomToVideo.Views;

public sealed record TutorialStepSpec(
    string TitleKey,
    string DescriptionKey,
    Func<FrameworkElement?> TargetResolver,
    Func<bool>? IsCompletedCheck = null);

/// <summary>
/// Non-modal transparent spotlight overlay window that floats cleanly above both WPF
/// and Win32 HWND video hosts (avoiding Airspace clipping) and lets users click directly
/// through the spotlight cutout onto the highlighted control.
/// </summary>
public partial class TutorialOverlayWindow : Window
{
    private Window? _ownerWindow;
    private FrameworkElement? _ownerContent;
    private IReadOnlyList<TutorialStepSpec> _steps = Array.Empty<TutorialStepSpec>();
    private Action? _onFinished;
    private DispatcherTimer? _syncTimer;
    private int _stepIndex;
    private bool _closed;

    public TutorialOverlayWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateLayoutAndSpotlight();
    }

    public void AttachAndShow(
        Window owner,
        IReadOnlyList<TutorialStepSpec> steps,
        Action onFinished)
    {
        _ownerWindow = owner;
        _ownerContent = owner.Content as FrameworkElement;
        _steps = steps;
        _onFinished = onFinished;
        Owner = owner;

        owner.LocationChanged += Owner_GeometryChanged;
        owner.SizeChanged += Owner_GeometryChanged;
        owner.StateChanged += Owner_StateChanged;
        owner.Closed += Owner_Closed;

        _syncTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(220)
        };
        _syncTimer.Tick += (_, _) =>
        {
            RefreshCompletionState();
            UpdateLayoutAndSpotlight();
        };
        _syncTimer.Start();

        _stepIndex = 0;
        RenderCurrentStep();
        Show();
        UpdateLayoutAndSpotlight();
    }

    private void Owner_GeometryChanged(object? sender, EventArgs e) => UpdateLayoutAndSpotlight();

    private void Owner_StateChanged(object? sender, EventArgs e)
    {
        if (_ownerWindow is null || _closed) return;
        Visibility = _ownerWindow.WindowState == WindowState.Minimized ? Visibility.Hidden : Visibility.Visible;
        if (Visibility == Visibility.Visible) UpdateLayoutAndSpotlight();
    }

    private void Owner_Closed(object? sender, EventArgs e) => FinishAndClose();

    private void RenderCurrentStep()
    {
        if (_steps.Count == 0) return;
        _stepIndex = Math.Clamp(_stepIndex, 0, _steps.Count - 1);
        TutorialStepSpec step = _steps[_stepIndex];

        StepBadgeText.Text = $"{_stepIndex + 1} / {_steps.Count}";
        StepTitleText.Text = LanguageManager.Instance.Get(step.TitleKey);
        StepDescText.Text = LanguageManager.Instance.Get(step.DescriptionKey);

        PrevButton.IsEnabled = _stepIndex > 0;
        bool isLast = _stepIndex == _steps.Count - 1;
        NextButton.Content = LanguageManager.Instance.Get(isLast ? "L.TutorialFinish" : "L.TutorialNext");

        RefreshCompletionState();
        CalloutCard.UpdateLayout();
        UpdateLayoutAndSpotlight();
    }

    private void RefreshCompletionState()
    {
        if (_steps.Count == 0 || _stepIndex >= _steps.Count) return;
        TutorialStepSpec step = _steps[_stepIndex];
        bool done = step.IsCompletedCheck?.Invoke() == true;
        DoneBadge.Visibility = done ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateLayoutAndSpotlight()
    {
        if (_closed || _ownerWindow is null || _ownerContent is null || !IsVisible) return;
        if (_ownerWindow.WindowState == WindowState.Minimized || _ownerContent.ActualWidth <= 40 || _ownerContent.ActualHeight <= 40)
            return;

        try
        {
            PresentationSource? src = PresentationSource.FromVisual(_ownerContent);
            Matrix fromDevice = src?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            Point topLeftPx = _ownerContent.PointToScreen(new Point(0, 0));
            Point topLeftDip = fromDevice.Transform(topLeftPx);

            Left = topLeftDip.X;
            Top = topLeftDip.Y;
            Width = _ownerContent.ActualWidth;
            Height = _ownerContent.ActualHeight;
        }
        catch
        {
            return;
        }

        double totalW = Math.Max(100, Width);
        double totalH = Math.Max(100, Height);

        Rect spot = new(totalW * 0.35, totalH * 0.35, Math.Min(320, totalW * 0.3), 60);
        if (_steps.Count > 0 && _stepIndex < _steps.Count)
        {
            FrameworkElement? target = _steps[_stepIndex].TargetResolver();
            if (target is not null && target.IsVisible && target.ActualWidth > 4 && target.ActualHeight > 4 &&
                target.IsDescendantOf(_ownerContent))
            {
                try
                {
                    Point p = target.TranslatePoint(new Point(0, 0), _ownerContent);
                    const double pad = 6.0;
                    double sx = Math.Clamp(p.X - pad, 0, Math.Max(0, totalW - 24));
                    double sy = Math.Clamp(p.Y - pad, 0, Math.Max(0, totalH - 24));
                    double sw = Math.Clamp(target.ActualWidth + pad * 2, 24, totalW - sx);
                    double sh = Math.Clamp(target.ActualHeight + pad * 2, 24, totalH - sy);
                    spot = new Rect(sx, sy, sw, sh);
                }
                catch { /* fallback */ }
            }
        }

        // Update 4 surrounding dark masks so the spotlight cutout lets clicks pass straight through
        SetRect(MaskTop, 0, 0, totalW, spot.Top);
        SetRect(MaskBottom, 0, spot.Bottom, totalW, Math.Max(0, totalH - spot.Bottom));
        SetRect(MaskLeft, 0, spot.Top, spot.Left, spot.Height);
        SetRect(MaskRight, spot.Right, spot.Top, Math.Max(0, totalW - spot.Right), spot.Height);

        Canvas.SetLeft(SpotlightRing, spot.Left);
        Canvas.SetTop(SpotlightRing, spot.Top);
        SpotlightRing.Width = spot.Width;
        SpotlightRing.Height = spot.Height;

        // Place callout card cleanly without clipping outside window edges
        CalloutCard.Measure(new Size(430, totalH));
        double cardW = CalloutCard.DesiredSize.Width > 0 ? CalloutCard.DesiredSize.Width : 430;
        double cardH = CalloutCard.DesiredSize.Height > 0 ? CalloutCard.DesiredSize.Height : 230;
        const double margin = 16.0;

        double cx = Math.Clamp(spot.Left, margin, Math.Max(margin, totalW - cardW - margin));
        double cy;
        if (spot.Bottom + margin + cardH <= totalH - margin)
            cy = spot.Bottom + margin;
        else if (spot.Top - margin - cardH >= margin)
            cy = spot.Top - margin - cardH;
        else
        {
            // Target spans vertically; place card neatly at top-right or center-right
            cy = Math.Clamp((totalH - cardH) * 0.5, margin, Math.Max(margin, totalH - cardH - margin));
            if (spot.Right + margin + cardW <= totalW - margin)
                cx = spot.Right + margin;
        }

        Canvas.SetLeft(CalloutCard, cx);
        Canvas.SetTop(CalloutCard, cy);
    }

    private static void SetRect(UIElement rect, double x, double y, double w, double h)
    {
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        if (rect is FrameworkElement fe)
        {
            fe.Width = Math.Max(0, w);
            fe.Height = Math.Max(0, h);
        }
    }

    private void Prev_Click(object sender, RoutedEventArgs e)
    {
        if (_stepIndex > 0)
        {
            _stepIndex--;
            RenderCurrentStep();
        }
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_stepIndex < _steps.Count - 1)
        {
            _stepIndex++;
            RenderCurrentStep();
        }
        else
        {
            FinishAndClose();
        }
    }

    private void Skip_Click(object sender, RoutedEventArgs e) => FinishAndClose();

    private void Overlay_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            FinishAndClose();
            e.Handled = true;
        }
        else if (e.Key == Key.Right && _stepIndex < _steps.Count - 1)
        {
            _stepIndex++;
            RenderCurrentStep();
            e.Handled = true;
        }
        else if (e.Key == Key.Left && _stepIndex > 0)
        {
            _stepIndex--;
            RenderCurrentStep();
            e.Handled = true;
        }
    }

    public void FinishAndClose()
    {
        if (_closed) return;
        _closed = true;
        _syncTimer?.Stop();
        if (_ownerWindow is not null)
        {
            _ownerWindow.LocationChanged -= Owner_GeometryChanged;
            _ownerWindow.SizeChanged -= Owner_GeometryChanged;
            _ownerWindow.StateChanged -= Owner_StateChanged;
            _ownerWindow.Closed -= Owner_Closed;
        }
        try { Close(); } catch { /* ignore */ }
        _onFinished?.Invoke();
    }
}
