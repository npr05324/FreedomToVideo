using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.Engines;

namespace FreedomToVideo.Controls;

public sealed class ZoomViewport
{
    public double Zoom { get; init; } = 1.0;
    public double CenterX { get; init; } = 0.5;
    public double CenterY { get; init; } = 0.5;
    public Rect NormalizedRect
    {
        get
        {
            double width = 1.0 / Zoom;
            double height = 1.0 / Zoom;
            double x = Math.Clamp(CenterX - width / 2, 0, 1 - width);
            double y = Math.Clamp(CenterY - height / 2, 0, 1 - height);
            return new Rect(x, y, width, height);
        }
    }
}

/// <summary>
/// Hardware-accelerated mouse-wheel zoom / drag pan container.
/// For WPF-rendered surfaces (VLC) a ScaleTransform + TranslateTransform is applied to the
/// content presenter; for the native Direct3D surface (Flyleaf) the equivalent viewport
/// operation is forwarded to the engine, because child HWNDs cannot be transformed by WPF.
/// </summary>
public sealed class ZoomPanVideoContainer : ContentControl, INotifyPropertyChanged
{
    public const double MinZoom = 1.0;
    public const double MaxZoom = 15.0;

    private ContentPresenter? _presenter;
    private MatrixTransform? _matrixTransform;
    private Point _dragStart;
    private Point _offset;
    private bool _dragging;
    private double _nativeCenterX = 0.5;
    private double _nativeCenterY = 0.5;

    public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(
        nameof(Zoom), typeof(double), typeof(ZoomPanVideoContainer),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender, OnZoomChanged));

    public static readonly DependencyProperty EngineProperty = DependencyProperty.Register(
        nameof(Engine), typeof(IMediaPlayerEngine), typeof(ZoomPanVideoContainer),
        new FrameworkPropertyMetadata(null, OnEngineChanged));

    public double Zoom
    {
        get => (double)GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, Math.Clamp(value, MinZoom, MaxZoom));
    }

    public bool IsNativeSurface => Engine is { SupportsWpfZoom: false };

    public IMediaPlayerEngine? Engine
    {
        get => (IMediaPlayerEngine?)GetValue(EngineProperty);
        set => SetValue(EngineProperty, value);
    }

    public System.Windows.Input.ICommand ResetZoomCommand { get; }

    public string ZoomLabel => $"Zoom: {Zoom * 100:0}%";

    public event EventHandler<ZoomViewport>? ViewportChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public ZoomPanVideoContainer()
    {
        ResetZoomCommand = new Services.RelayCommand(ResetZoom);
        ClipToBounds = true;
        Background = Brushes.Black;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Focusable = true;
        Cursor = Cursors.Arrow;
        PreviewMouseWheel += OnMouseWheel;
        MouseLeftButtonDown += OnMouseLeftButtonDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseLeftButtonUp;
        LostMouseCapture += (_, _) => EndDrag();
        PreviewMouseRightButtonDown += (_, e) =>
        {
            ResetZoom();
            e.Handled = true;
        };
        MouseDoubleClick += (_, e) =>
        {
            ResetZoom();
            e.Handled = true;
        };
    }

    public void AttachEngine(IMediaPlayerEngine? engine) => Engine = engine;

    private static void OnEngineChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var container = (ZoomPanVideoContainer)d;
        if (e.OldValue is IMediaPlayerEngine oldEngine)
            oldEngine.TransformChanged -= container.OnEngineTransformChanged;
        if (e.NewValue is IMediaPlayerEngine newEngine)
            newEngine.TransformChanged += container.OnEngineTransformChanged;
        container.ResetZoom();
    }

    private void OnEngineTransformChanged(object? sender, EventArgs e)
        => ApplyWpfTransform();

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _presenter = GetTemplateChild("PART_Presenter") as ContentPresenter;
        if (_presenter is not null)
        {
            _matrixTransform = new MatrixTransform(Matrix.Identity);
            _presenter.RenderTransformOrigin = new Point(0, 0);
            _presenter.RenderTransform = _matrixTransform;
        }
        ApplyWpfTransform();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ClampOffsets();
        ApplyWpfTransform();
    }

    private static void OnZoomChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var container = (ZoomPanVideoContainer)d;
        container.PropertyChanged?.Invoke(container, new PropertyChangedEventArgs(nameof(ZoomLabel)));
        container.RaiseViewportChanged();
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Engine is null) return;
        Point position = e.GetPosition(this);
        double factor = e.Delta > 0 ? 1.2 : 1.0 / 1.2;
        double target = Math.Clamp(Zoom * factor, MinZoom, MaxZoom);

        if (IsNativeSurface)
        {
            double nx = ActualWidth > 0 ? Math.Clamp(position.X / ActualWidth, 0, 1) : 0.5;
            double ny = ActualHeight > 0 ? Math.Clamp(position.Y / ActualHeight, 0, 1) : 0.5;
            Zoom = target;
            if (target <= 1.0001)
            {
                _nativeCenterX = _nativeCenterY = 0.5;
                Engine.ResetZoom();
            }
            else
            {
                _nativeCenterX = nx;
                _nativeCenterY = ny;
                Engine.SetZoom(target, nx, ny);
            }
        }
        else
        {
            ZoomAtPoint(position, target);
        }

        e.Handled = true;
    }

    private void ZoomAtPoint(Point point, double target)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        double oldZoom = Zoom;
        if (Math.Abs(oldZoom - target) < 0.0001) return;

        double contentX = (point.X - _offset.X) / oldZoom;
        double contentY = (point.Y - _offset.Y) / oldZoom;
        Zoom = target;
        _offset.X = point.X - contentX * target;
        _offset.Y = point.Y - contentY * target;
        ClampOffsets();
        ApplyWpfTransform();

        if (target <= 1.0001)
        {
            _nativeCenterX = _nativeCenterY = 0.5;
            Engine?.ResetZoom();
        }
        else
        {
            double cx = Math.Clamp((-_offset.X + ActualWidth / 2) / (ActualWidth * target), 0, 1);
            double cy = Math.Clamp((-_offset.Y + ActualHeight / 2) / (ActualHeight * target), 0, 1);
            _nativeCenterX = cx;
            _nativeCenterY = cy;
            Engine?.SetZoom(target, cx, cy);
        }
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Zoom <= 1.0001) return;
        Focus();
        _dragStart = e.GetPosition(this);
        _dragging = true;
        Cursor = Cursors.Hand;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        Point current = e.GetPosition(this);
        double dx = current.X - _dragStart.X;
        double dy = current.Y - _dragStart.Y;
        if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5) return;

        if (IsNativeSurface)
        {
            if (ActualWidth > 0 && ActualHeight > 0 && Engine is not null)
            {
                _nativeCenterX = Math.Clamp(_nativeCenterX - (dx / ActualWidth) / Zoom, 0, 1);
                _nativeCenterY = Math.Clamp(_nativeCenterY - (dy / ActualHeight) / Zoom, 0, 1);
                Engine.PanBy(dx / ActualWidth, dy / ActualHeight);
            }
        }
        else
        {
            _offset.X += dx;
            _offset.Y += dy;
            ClampOffsets();
            ApplyWpfTransform();
            UpdateCentersFromOffset();
        }

        _dragStart = current;
        RaiseViewportChanged();
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        EndDrag();
        e.Handled = true;
    }

    private void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        Cursor = Cursors.Arrow;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    public void ResetZoom()
    {
        bool changed = Math.Abs(Zoom - 1.0) <= 0.0001;
        Zoom = 1.0;
        _offset = new Point(0, 0);
        _nativeCenterX = _nativeCenterY = 0.5;
        ApplyWpfTransform();
        Engine?.ResetZoom();
        if (changed) RaiseViewportChanged();
    }

    private void ClampOffsets()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        double minX = ActualWidth * (1 - Zoom);
        double minY = ActualHeight * (1 - Zoom);
        _offset.X = Math.Clamp(_offset.X, Math.Min(0, minX), 0);
        _offset.Y = Math.Clamp(_offset.Y, Math.Min(0, minY), 0);
    }

    private void ApplyWpfTransform()
    {
        if (_matrixTransform is null) return;
        if (IsNativeSurface)
        {
            _matrixTransform.Matrix = Matrix.Identity;
            return;
        }

        Matrix m = Matrix.Identity;
        if (Engine is { } engine && ActualWidth > 0 && ActualHeight > 0)
        {
            double cx = ActualWidth / 2;
            double cy = ActualHeight / 2;
            if (engine.FlipHorizontal || engine.FlipVertical)
                m.ScaleAt(engine.FlipHorizontal ? -1 : 1, engine.FlipVertical ? -1 : 1, cx, cy);
            if (engine.RotationDegrees != 0)
                m.RotateAt(engine.RotationDegrees, cx, cy);
        }

        m.Scale(Zoom, Zoom);
        m.Translate(_offset.X, _offset.Y);
        _matrixTransform.Matrix = m;
    }

    private void UpdateCentersFromOffset()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        _nativeCenterX = Math.Clamp((-_offset.X + ActualWidth / 2) / (ActualWidth * Zoom), 0, 1);
        _nativeCenterY = Math.Clamp((-_offset.Y + ActualHeight / 2) / (ActualHeight * Zoom), 0, 1);
    }

    public ZoomViewport GetViewport() => new()
    {
        Zoom = Zoom,
        CenterX = IsNativeSurface ? _nativeCenterX : Math.Clamp((-_offset.X + ActualWidth / 2) / Math.Max(1, ActualWidth * Zoom), 0, 1),
        CenterY = IsNativeSurface ? _nativeCenterY : Math.Clamp((-_offset.Y + ActualHeight / 2) / Math.Max(1, ActualHeight * Zoom), 0, 1)
    };

    private void RaiseViewportChanged()
        => ViewportChanged?.Invoke(this, GetViewport());

    /// <summary>Renders exactly what is visible in the container (used for "capture current view").</summary>
    public BitmapSource? RenderVisibleRegion()
    {
        if (_presenter is null || ActualWidth < 1 || ActualHeight < 1) return null;
        try
        {
            var bitmap = new RenderTargetBitmap(
                (int)Math.Ceiling(ActualWidth),
                (int)Math.Ceiling(ActualHeight),
                96, 96, PixelFormats.Pbgra32);
            bitmap.Render(_presenter);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex)
        {
            Services.AppLog.Warn("RenderTargetBitmap capture failed: " + ex.Message);
            return null;
        }
    }
}
