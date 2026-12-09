using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.Forensics;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.Engines;

public abstract class MediaEngineBase : IMediaPlayerEngine
{
    private readonly List<double> _keyframes = new();
    private bool _disposed;

    protected string FilePath = string.Empty;
    protected long Position = 0;
    protected long Duration = 0;
    protected double FpsValue = 0;
    protected long FramesTotal = 0;
    protected int TrackId = -1;
    protected List<VideoTrackInfo> Tracks = new();
    protected bool Playing;
    protected double Rate = 1.0;
    protected int VolumeValue = 100;
    protected double ZoomValue = 1.0;
    protected double ZoomCenterX = 0.5;
    protected double ZoomCenterY = 0.5;
    protected ColorAdjustments ColorState = new();
    protected int RotationValue;
    protected bool FlipH;
    protected bool FlipV;
    public ColorAdjustments ColorAdjustments => ColorState;
    public int RotationDegrees => RotationValue;
    public bool FlipHorizontal => FlipH;
    public bool FlipVertical => FlipV;
    public abstract string HardwareAccelerationInfo { get; }

    public abstract EngineKind Kind { get; }
    public abstract string DisplayNameKey { get; }
    public string DisplayName => LanguageManager.Instance.Get(DisplayNameKey);
    public abstract System.Windows.UIElement VideoSurface { get; }
    public abstract bool SupportsWpfZoom { get; }

    public bool IsOpen => !string.IsNullOrEmpty(FilePath);
    public bool IsPlaying => Playing;
    public long PositionMs => Position;
    public long DurationMs => Duration;
    public double Fps => FpsValue;
    public long TotalFrames => FramesTotal;
    public long CurrentFrame
    {
        get
        {
            if (FpsValue <= 0) return 0;
            long frame = (long)Math.Round(Position / 1000d * FpsValue);
            if (FramesTotal > 0) frame = Math.Clamp(frame, 0, FramesTotal);
            return frame;
        }
    }

    public bool IsCurrentFrameKeyframe
    {
        get
        {
            if (_keyframes.Count == 0) return false;
            double seconds = Position / 1000d;
            int lo = 0, hi = _keyframes.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                double diff = _keyframes[mid] - seconds;
                if (Math.Abs(diff) <= 0.045) return true;
                if (diff < 0) lo = mid + 1;
                else hi = mid - 1;
            }
            return false;
        }
    }

    public int SelectedTrackId => TrackId;
    public IReadOnlyList<VideoTrackInfo> VideoTracks => Tracks;
    public double PlaybackRate => Rate;
    public int Volume => VolumeValue;
    public double ZoomFactor => ZoomValue;

    public event EventHandler? StateChanged;
    public event EventHandler? TransformChanged;
    public event EventHandler<EngineErrorEventArgs>? ErrorOccurred;

    public abstract Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default);
    public abstract void Play();
    public abstract void Pause();
    public abstract void Stop();
    public abstract void StepForwardFrame();
    public abstract void StepBackwardFrame();
    public void SelectVideoTrack(int trackId) => _ = TrySelectVideoTrackAsync(trackId);
    public abstract Task<bool> TrySelectVideoTrackAsync(int trackId);
    public abstract Task<BitmapSource?> GrabFrameAsync(CancellationToken cancellationToken = default);
    protected abstract void ApplyZoom();
    protected abstract void ApplyPan();
    protected abstract void ApplyRate();
    protected abstract void ApplyVolume();
    protected abstract void ApplyColorAdjustments();
    protected virtual void ApplyVideoTransform() { }

    public virtual void SetColorAdjustments(ColorAdjustments adjustments)
    {
        ColorState = adjustments.Clone();
        ApplyColorAdjustments();
    }

    public virtual void SetVideoTransform(int rotationDegrees, bool flipHorizontal, bool flipVertical)
    {
        int normalized = ((rotationDegrees % 360) + 360) % 360;
        normalized = normalized switch
        {
            >= 45 and < 135 => 90,
            >= 135 and < 225 => 180,
            >= 225 and < 315 => 270,
            _ => 0
        };
        if (RotationValue == normalized && FlipH == flipHorizontal && FlipV == flipVertical) return;
        RotationValue = normalized;
        FlipH = flipHorizontal;
        FlipV = flipVertical;
        ApplyVideoTransform();
        TransformChanged?.Invoke(this, EventArgs.Empty);
    }

    public virtual void ResetVideoTransform()
        => SetVideoTransform(0, false, false);

    public virtual void SeekToMs(long milliseconds)
    {
        if (!IsOpen) return;
        Position = Duration > 0 ? Math.Clamp(milliseconds, 0, Duration) : Math.Max(0, milliseconds);
    }

    public virtual void SeekRelativeSeconds(int seconds)
    {
        if (!IsOpen) return;
        SeekToMs(Position + seconds * 1000L);
    }

    public virtual void SeekKeyframe(bool forward)
    {
        if (_keyframes.Count == 0)
        {
            SeekRelativeSeconds(forward ? 1 : -1);
            return;
        }

        double seconds = Position / 1000d;
        double target;
        if (forward)
        {
            double next = _keyframes.FirstOrDefault(k => k > seconds + 0.0005, double.NaN);
            if (double.IsNaN(next))
            {
                SeekToMs(Duration);
                return;
            }
            target = next;
        }
        else
        {
            double prev = 0;
            bool found = false;
            foreach (double k in _keyframes)
            {
                if (k >= seconds - 0.0005) break;
                prev = k;
                found = true;
            }
            target = found ? prev : 0;
        }

        SeekToMs((long)Math.Round(target * 1000));
    }

    public virtual void SetPlaybackRate(double rate)
    {
        Rate = Math.Clamp(rate, 0.1, 4.0);
        ApplyRate();
        RaiseStateChanged();
    }

    public virtual void SetVolume(int volume)
    {
        VolumeValue = Math.Clamp(volume, 0, 100);
        ApplyVolume();
    }

    public virtual void SetKeyframes(IReadOnlyList<double> keyframeSeconds)
    {
        _keyframes.Clear();
        _keyframes.AddRange(keyframeSeconds.Where(k => k >= 0).OrderBy(k => k));
    }

    protected double DistanceFromPrevKeyframeSeconds(long targetMs)
    {
        if (_keyframes.Count == 0) return double.PositiveInfinity;
        double sec = Math.Max(0, targetMs / 1000.0);
        int lo = 0, hi = _keyframes.Count - 1;
        double prev = _keyframes[0];
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_keyframes[mid] <= sec + 0.001)
            {
                prev = _keyframes[mid];
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return sec >= prev ? sec - prev : double.PositiveInfinity;
    }

    public virtual void SetZoom(double zoom, double centerX, double centerY)
    {
        ZoomValue = Math.Clamp(zoom, 1.0, 15.0);
        if (ZoomValue <= 1.0001)
        {
            ZoomCenterX = 0.5;
            ZoomCenterY = 0.5;
        }
        else
        {
            ZoomCenterX = Math.Clamp(centerX, 0, 1);
            ZoomCenterY = Math.Clamp(centerY, 0, 1);
        }
        ApplyZoom();
    }

    public virtual void PanBy(double deltaX, double deltaY)
    {
        if (ZoomValue <= 1.0001) return;
        // Dragging the image to the right exposes content on the left.
        ZoomCenterX = Math.Clamp(ZoomCenterX - deltaX / ZoomValue, 0, 1);
        ZoomCenterY = Math.Clamp(ZoomCenterY - deltaY / ZoomValue, 0, 1);
        ApplyPan();
    }

    public virtual void ResetZoom()
    {
        ZoomValue = 1.0;
        ZoomCenterX = 0.5;
        ZoomCenterY = 0.5;
        ApplyZoom();
    }

    public async Task<BitmapSource?> CaptureBitmapAsync(
        bool captureZoomedRegion,
        string? infoBarText = null,
        CancellationToken cancellationToken = default,
        ColorAdjustments? adjustments = null)
    {
        bool compatibility = this is VlcCompatibilityEngine;
        ColorAdjustments color = (adjustments ?? ColorState).ForOutput(compatibility);
        string filter = color.ToFfmpegFilter();
        VideoTrackInfo? selectedTrack = Tracks.FirstOrDefault(t => t.Id == TrackId);
        bool hasEmbeddedChannels = Tracks.Count > 1;
        // A renderer may still hold a frame from the previously selected stream.
        // Analysis and redaction must use a frame from the selected stream.
        if (hasEmbeddedChannels && selectedTrack is null) return null;

        BitmapSource? full = null;
        bool applyRawAdjustment = compatibility && !color.IsDefault;
        bool useSnapshot = compatibility || (filter.Length == 0 && (adjustments is null || ColorState.ForOutput(false).IsDefault));
        if (!hasEmbeddedChannels && useSnapshot)
            full = await GrabFrameAsync(cancellationToken).ConfigureAwait(false);
        if (full is null && !string.IsNullOrWhiteSpace(FilePath))
        {
            int ordinal = selectedTrack?.Ordinal ?? 0;
            full = await GrabFrameViaFfmpegAsync(FilePath, Position, ordinal, cancellationToken, filter).ConfigureAwait(false);
            applyRawAdjustment = false;
        }
        if (full is null || full.PixelWidth <= 0 || full.PixelHeight <= 0) return null;

        full = await EnsureFrozenBitmapAsync(full, cancellationToken).ConfigureAwait(false);
        if (full is null || full.PixelWidth <= 0 || full.PixelHeight <= 0) return null;

        BitmapSource output = full;
        if (applyRawAdjustment)
        {
            byte[] pixels = ForensicMathAndImage.ExtractBgraSync(full, out int width, out int height, out int stride);
            color.ApplyToBgra(pixels, width, height, stride);
            output = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            output.Freeze();
        }
        if (captureZoomedRegion && ZoomValue > 1.0001)
            output = Crop(output, ZoomValue, ZoomCenterX, ZoomCenterY);

        if (RotationValue != 0 || FlipH || FlipV)
            output = ApplyTransform(output, RotationValue, FlipH, FlipV);

        if (!string.IsNullOrWhiteSpace(infoBarText))
        {
            try
            {
                output = await AppendInfoBarAsync(output, infoBarText, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Warn("AppendInfoBar failed; capturing frame without info bar: " + ex.Message);
            }
        }

        return output;
    }

    private static async Task<BitmapSource?> EnsureFrozenBitmapAsync(BitmapSource source, CancellationToken cancellationToken)
    {
        if (source.IsFrozen) return source;
        if (source.CanFreeze)
        {
            try
            {
                source.Freeze();
                return source;
            }
            catch { /* marshal to dispatcher below */ }
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return source;
        return await dispatcher.InvokeAsync(() =>
        {
            if (source.IsFrozen) return source;
            BitmapSource clone = source.Clone();
            if (clone.CanFreeze) clone.Freeze();
            return (BitmapSource?)clone;
        }, System.Windows.Threading.DispatcherPriority.Normal, cancellationToken);
    }

    public static async Task<BitmapSource?> GrabFrameViaFfmpegAsync(
        string filePath,
        long positionMs,
        int videoOrdinal,
        CancellationToken cancellationToken = default,
        string? videoFilter = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        string? ffmpeg = AppPaths.FindFfmpeg();
        if (ffmpeg is null) return null;

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        CancellationToken ct = linked.Token;

        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        double sec = Math.Max(0, positionMs) / 1000.0;
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-protocol_whitelist");
        psi.ArgumentList.Add("file,pipe");
        psi.ArgumentList.Add("-ss");
        psi.ArgumentList.Add(sec.ToString("0.###", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(AppPaths.ToSafeLocalFileInput(filePath));
        if (!string.IsNullOrEmpty(videoFilter))
        {
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add(videoFilter);
        }
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add($"0:v:{Math.Max(0, videoOrdinal)}");
        psi.ArgumentList.Add("-frames:v");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("image2pipe");
        psi.ArgumentList.Add("-vcodec");
        psi.ArgumentList.Add("png");
        psi.ArgumentList.Add("-");

        using var process = new System.Diagnostics.Process { StartInfo = psi };
        try
        {
            process.Start();
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginErrorReadLine();
            using var reg = ct.Register(() => Media.FfmpegRunner.KillTree(process));

            using var ms = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(ms, ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (ms.Length == 0) return null;

            ms.Position = 0;
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapSource decoded = decoder.Frames[0];
            if (decoded.Format != PixelFormats.Bgra32)
                decoded = new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
            int stride = checked(decoded.PixelWidth * 4);
            byte[] pixels = new byte[checked(stride * decoded.PixelHeight)];
            decoded.CopyPixels(pixels, stride, 0);
            // Detach from the decoder before handing the frame to a different dispatcher.
            BitmapSource frame = BitmapSource.Create(decoded.PixelWidth, decoded.PixelHeight, 96, 96,
                PixelFormats.Bgra32, null, pixels, stride);
            frame.Freeze();
            return frame;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Media.FfmpegRunner.KillTree(process);
            throw;
        }
        catch (Exception ex)
        {
            Media.FfmpegRunner.KillTree(process);
            AppLog.Warn("FFmpeg frame grab fallback failed: " + ex.Message);
            return null;
        }
    }

    public async Task<string> CaptureFrameAsync(
        string outputDir,
        CaptureImageFormat format,
        bool captureZoomedRegion,
        string? infoBarText = null,
        ColorAdjustments? adjustments = null)
    {
        BitmapSource output = await CaptureBitmapAsync(captureZoomedRegion, infoBarText, adjustments: adjustments).ConfigureAwait(false)
            ?? throw new InvalidOperationException("No video frame is available for capture.");

        Directory.CreateDirectory(outputDir);
        string path = EnsureUniquePath(Path.Combine(outputDir, BuildCaptureFileName(format, captureZoomedRegion)));
        SaveBitmap(output, path, format);
        AppLog.Info("Frame captured: " + path);
        return path;
    }

    public static BitmapSource StampInfoBarOnBitmap(BitmapSource source, string infoText)
        => RenderWithInfoBar(source, infoText);

    public static string MakeUniqueFilePath(string path) => EnsureUniquePath(path);

    private static string EnsureUniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; i < 1000; i++)
        {
            string candidate = Path.Combine(dir, $"{name}_{i}{ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{name}_{Guid.NewGuid():N}{ext}");
    }

    private static BitmapSource ApplyTransform(BitmapSource source, int rotationDegrees, bool flipH, bool flipV)
    {
        var group = new TransformGroup();
        if (flipH || flipV)
            group.Children.Add(new ScaleTransform(flipH ? -1 : 1, flipV ? -1 : 1));
        if (rotationDegrees != 0)
            group.Children.Add(new RotateTransform(rotationDegrees));
        var transformed = new TransformedBitmap(source, group);
        transformed.Freeze();
        return transformed;
    }

    private static async Task<BitmapSource> AppendInfoBarAsync(
        BitmapSource source,
        string infoText,
        CancellationToken cancellationToken)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            return await dispatcher.InvokeAsync(() => RenderWithInfoBar(source, infoText),
                System.Windows.Threading.DispatcherPriority.Normal, cancellationToken);

        return RenderWithInfoBar(source, infoText);
    }

    private static BitmapSource RenderWithInfoBar(BitmapSource source, string infoText)
    {
        int width = source.PixelWidth;
        int height = source.PixelHeight;
        int barHeight = Math.Clamp((int)Math.Round(height * 0.048), 28, 52);
        double fontSize = Math.Clamp(barHeight * 0.44, 11, 20);

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawImage(source, new Rect(0, 0, width, height));
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, height, width, barHeight));

            var typeface = new Typeface(new FontFamily("Consolas, Malgun Gothic, Segoe UI"),
                FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            var formatted = new FormattedText(
                infoText,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                Brushes.White,
                1.0)
            {
                MaxTextWidth = Math.Max(40, width - 20),
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            double textY = height + Math.Max(2, (barHeight - formatted.Height) / 2);
            dc.DrawText(formatted, new Point(10, textY));
        }

        var rtb = new RenderTargetBitmap(width, height + barHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    protected string BuildCaptureFileName(CaptureImageFormat format, bool zoomed)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, Position));
        string baseName = Path.GetFileNameWithoutExtension(FilePath);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "video";
        foreach (char c in Path.GetInvalidFileNameChars()) baseName = baseName.Replace(c, '_');
        if (baseName.Length > 80) baseName = baseName[..80];

        string channel = Tracks.FirstOrDefault(t => t.Id == TrackId)?.Title ?? string.Empty;
        if (string.IsNullOrWhiteSpace(channel)) channel = TrackId >= 0 ? $"Track{TrackId}" : "Video";
        foreach (char c in Path.GetInvalidFileNameChars()) channel = channel.Replace(c, '_');
        if (channel.Length > 30) channel = channel[..30];

        string time = $"{(int)ts.TotalHours:00}{ts.Minutes:00}{ts.Seconds:00}_{ts.Milliseconds:000}";
        string zoomSuffix = zoomed ? "_zoom" : string.Empty;
        string name = $"{baseName}_{time}_F{CurrentFrame}_{channel}{zoomSuffix}{format.ToExtension()}";
        return name;
    }

    public static BitmapSource Crop(BitmapSource source, double zoom, double centerX, double centerY)
    {
        int width = Math.Max(1, (int)Math.Round(source.PixelWidth / zoom));
        int height = Math.Max(1, (int)Math.Round(source.PixelHeight / zoom));
        int x = (int)Math.Round(source.PixelWidth * centerX - width / 2d);
        int y = (int)Math.Round(source.PixelHeight * centerY - height / 2d);
        x = Math.Clamp(x, 0, Math.Max(0, source.PixelWidth - width));
        y = Math.Clamp(y, 0, Math.Max(0, source.PixelHeight - height));
        var cropped = new CroppedBitmap(source, new System.Windows.Int32Rect(x, y, width, height));
        cropped.Freeze();
        return cropped;
    }

    public static void SaveBitmap(BitmapSource bitmap, string path, CaptureImageFormat format)
    {
        BitmapEncoder encoder = format switch
        {
            CaptureImageFormat.Jpeg => new JpegBitmapEncoder { QualityLevel = 95 },
            CaptureImageFormat.Bmp => new BmpBitmapEncoder(),
            _ => new PngBitmapEncoder()
        };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        encoder.Save(stream);
    }

    protected void RaiseStateChanged()
        => StateChanged?.Invoke(this, new EngineStateChangedEventArgs
        {
            IsPlaying = Playing,
            PositionMs = Position,
            DurationMs = Duration
        });

    protected void RaiseError(string message, Exception? ex = null)
    {
        AppLog.Error(message, ex);
        ErrorOccurred?.Invoke(this, new EngineErrorEventArgs(message, ex));
    }

    public virtual void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Playing = false;
        GC.SuppressFinalize(this);
    }
}
