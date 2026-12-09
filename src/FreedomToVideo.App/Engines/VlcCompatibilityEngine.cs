using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FreedomToVideo.Models;
using FreedomToVideo.Services;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;
using VlcMedia = LibVLCSharp.Shared.Media;
using VlcPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace FreedomToVideo.Engines;

/// <summary>
/// Engine B: LibVLC compatibility/recovery engine. It intentionally injects options that
/// help with damaged dashcam AVI files and exotic codecs, and renders frames into a
/// WriteableBitmap so the WPF shell can apply true hardware-accelerated scale/translate
/// transforms and RenderTargetBitmap captures.
/// </summary>
public sealed class VlcCompatibilityEngine : MediaEngineBase
{
    private const int MaxVideoDimension = 3840;

    private readonly Dispatcher _dispatcher;
    private readonly Grid _surface;
    private readonly Image _image;
    private readonly DispatcherTimer _timer;
    private readonly object _bufferLock = new();
    private readonly object _playerInitLock = new();
    private readonly object _commandChainLock = new();

    private Task _commandChain = Task.CompletedTask;
    private int _pendingCommands;
    private int _refreshInFlight;
    private int _volumePending;
    private ColorAdjustments? _latestColorState;
    private byte[]? _adjustedPixels;
    private int _latestVolume;

    private LibVLC? _libVlc;
    private VlcPlayer? _player;
    private VlcMedia? _media;
    private WriteableBitmap? _bitmap;
    private IntPtr _videoBuffer;
    private IntPtr _frontBuffer;
    private long _bufferBytes;
    private int _framePending;
    private int _videoWidth;
    private int _videoHeight;
    private int _videoPitch;
    private volatile TaskCompletionSource<bool>? _openCompletion;
    private volatile bool _disposed;
    private long _lastReportedPosition = -1;
    private bool _lastReportedPlaying;
    private long _lastReportedDuration = -1;

    public override EngineKind Kind => EngineKind.Compatibility;
    public override string DisplayNameKey => "L.CompatibilityEngine";
    public override UIElement VideoSurface => _surface;
    public override bool SupportsWpfZoom => true;

    public override string HardwareAccelerationInfo
        => _player?.EnableHardwareDecoding == true
            ? "VLC --avcodec-hw=any · D3D11VA/DXVA2 where available"
            : "VLC software decoding";

    public static bool IsAvailable => NativeBootstrap.VlcAvailable;

    public VlcCompatibilityEngine()
    {
        if (!IsAvailable)
            throw new NotSupportedException("LibVLC is not available. Check runtime/native/{arch}/libvlc.");

        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _surface = new Grid { Background = Brushes.Black, ClipToBounds = true };
        _image = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            SnapsToDevicePixels = true
        };
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        _surface.Children.Add(_image);

        _timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        _timer.Tick += (_, _) => RefreshFromPlayer();
        _timer.Start();
    }

    private void EnsurePlayerCreated()
    {
        if (_disposed || _player is not null) return;
        lock (_playerInitLock)
        {
            if (_disposed || _player is not null) return;
            AppLog.Info("VLC: acquiring shared LibVLC");
            _libVlc = VlcRuntime.Instance;
            AppLog.Info("VLC: new MediaPlayer");
            var player = new VlcPlayer(_libVlc)
            {
                EnableHardwareDecoding = true
            };
            AppLog.Info("VLC: set video callbacks");
            player.SetVideoFormatCallbacks(VideoFormatCallback, VideoCleanupCallback);
            player.SetVideoCallbacks(VideoLockCallback, VideoUnlockCallback, VideoDisplayCallback);
            AppLog.Info("VLC: callbacks set");
            player.Playing += (_, _) => _openCompletion?.TrySetResult(true);
            player.EncounteredError += (_, _) => _openCompletion?.TrySetResult(false);
            _player = player;
        }
    }

    private void EnqueuePlayerAction(Action<VlcPlayer> action, string operationName)
    {
        if (_disposed || _player is null) return;
        Interlocked.Increment(ref _pendingCommands);
        lock (_commandChainLock)
        {
            _commandChain = _commandChain.ContinueWith(_ =>
            {
                try
                {
                    VlcPlayer? player = _player;
                    if (_disposed || player is null) return;
                    action(player);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"VLC {operationName} failed: {ex.Message}");
                }
                finally
                {
                    Interlocked.Decrement(ref _pendingCommands);
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private Task<T> EnqueuePlayerFunc<T>(Func<VlcPlayer, T> func, T fallback, string operationName)
    {
        if (_disposed || _player is null) return Task.FromResult(fallback);
        lock (_commandChainLock)
        {
            Task<T> next = _commandChain.ContinueWith(_ =>
            {
                try
                {
                    VlcPlayer? player = _player;
                    if (_disposed || player is null) return fallback;
                    return func(player);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"VLC {operationName} failed: {ex.Message}");
                    return fallback;
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _commandChain = next;
            return next;
        }
    }

    public override async Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
        {
            RaiseError("File not found: " + filePath);
            return false;
        }

        bool startedPlayback = false;
        VlcPlayer? player = null;
        try
        {
            if (_player is null || _libVlc is null)
                await Task.Run(EnsurePlayerCreated, cancellationToken).ConfigureAwait(true);

            player = _player;
            LibVLC? libVlc = _libVlc;
            if (player is null || libVlc is null || _disposed)
            {
                RaiseError("VLC engine is not initialized.");
                return false;
            }

            VlcMedia media = await Task.Run(() =>
            {
                VlcMedia? previous = _media;
                var created = new VlcMedia(libVlc, filePath, FromType.FromPath);
                player.Media = created;
                _media = created;
                previous?.Dispose();
                return created;
            }, cancellationToken).ConfigureAwait(true);

            try
            {
                await media.Parse(MediaParseOptions.ParseLocal, 3000).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                AppLog.Warn("VLC media parse failed (playback may still work): " + ex.Message);
            }

            _openCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            startedPlayback = await Task.Run(() => player.Play(), cancellationToken).ConfigureAwait(true);
            if (!startedPlayback)
            {
                RaiseError("LibVLC rejected playback of this file.");
                return false;
            }

            bool playing = await _openCompletion.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(true);
            if (!playing || _disposed)
            {
                await Task.Run(() => { try { player.Stop(); } catch { /* ignore */ } }, CancellationToken.None).ConfigureAwait(true);
                return false;
            }

            // Let VLC reveal length/tracks off the UI thread, then pause on the first frame.
            (long length, float playerFps, List<VideoTrackInfo> tracks, int currentTrack) = await Task.Run(async () =>
            {
                for (int i = 0; i < 20 && player.Length <= 0 && !_disposed; i++)
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);

                player.SetPause(true);
                long len = Math.Max(0, player.Length);
                float fpsVal = player.Fps;
                List<VideoTrackInfo> parsedTracks = ReadTracksSnapshot(player, media, len);
                return (len, fpsVal, parsedTracks, player.VideoTrack);
            }, cancellationToken).ConfigureAwait(true);

            if (_disposed) return false;

            FilePath = filePath;
            Duration = length;
            FramesTotal = 0;
            Tracks.Clear();
            Tracks.AddRange(tracks);
            TrackId = Tracks.Any(t => t.Id == currentTrack) ? currentTrack : Tracks.FirstOrDefault()?.Id ?? -1;
            FpsValue = playerFps > 0 ? playerFps : TrackFps();
            if (FpsValue > 0 && Duration > 0) FramesTotal = (long)Math.Round(Duration / 1000d * FpsValue);
            Position = 0;
            Playing = false;
            _lastReportedPosition = 0;
            _lastReportedPlaying = false;
            _lastReportedDuration = Duration;
            ApplyColorAdjustments();
            RaiseStateChanged();
            return true;
        }
        catch (OperationCanceledException)
        {
            if (startedPlayback && player is not null)
                _ = Task.Run(() => { try { player.Stop(); } catch { /* ignore */ } });
            throw;
        }
        catch (Exception ex)
        {
            if (startedPlayback && player is not null)
                _ = Task.Run(() => { try { player.Stop(); } catch { /* ignore */ } });
            RaiseError("VLC engine failed to open the file: " + ex.Message, ex);
            return false;
        }
        finally
        {
            _openCompletion = null;
        }
    }

    private static List<VideoTrackInfo> ReadTracksSnapshot(VlcPlayer player, VlcMedia media, long durationMs)
    {
        var tracks = new List<VideoTrackInfo>();
        TrackDescription[] descriptions = player.VideoTrackDescription ?? Array.Empty<TrackDescription>();
        MediaTrack[] mediaTracks = media.Tracks ?? Array.Empty<MediaTrack>();
        int ordinal = 0;

        foreach (TrackDescription description in descriptions)
        {
            if (description.Id < 0) continue;
            MediaTrack match = mediaTracks.FirstOrDefault(t => t.Id == description.Id && t.TrackType == TrackType.Video);
            int width = (int)match.Data.Video.Width;
            int height = (int)match.Data.Video.Height;
            double fps = 0;
            if (match.Data.Video.FrameRateDen > 0)
                fps = match.Data.Video.FrameRateNum / (double)match.Data.Video.FrameRateDen;

            tracks.Add(new VideoTrackInfo
            {
                Id = description.Id,
                Ordinal = ordinal++,
                Title = string.IsNullOrWhiteSpace(description.Name) ? $"Track {ordinal}" : description.Name,
                Codec = string.Empty,
                Width = width,
                Height = height,
                Fps = fps,
                TotalFrames = fps > 0 && durationMs > 0 ? (long)Math.Round(durationMs / 1000d * fps) : 0,
                IsDefault = description.Id == player.VideoTrack
            });
        }

        if (tracks.Count == 0)
        {
            // Fallback: some damaged files expose media tracks but no track descriptions.
            foreach (MediaTrack track in mediaTracks.Where(t => t.TrackType == TrackType.Video))
            {
                tracks.Add(new VideoTrackInfo
                {
                    Id = track.Id,
                    Ordinal = ordinal++,
                    Title = string.IsNullOrWhiteSpace(track.Description) ? $"Track {ordinal}" : track.Description,
                    Width = (int)track.Data.Video.Width,
                    Height = (int)track.Data.Video.Height,
                    Fps = track.Data.Video.FrameRateDen > 0
                        ? track.Data.Video.FrameRateNum / (double)track.Data.Video.FrameRateDen
                        : 0,
                    IsDefault = ordinal == 1
                });
            }
        }

        return tracks;
    }

    private double TrackFps() => Tracks.FirstOrDefault(t => t.Fps > 0)?.Fps ?? 0;

    public override void Play()
    {
        if (_player is null) return;
        Playing = true;
        RaiseStateChanged();
        EnqueuePlayerAction(player =>
        {
            if (IsFinished(player))
            {
                // LibVLC 3 ignores Play() once the media has ended; it must be stopped first.
                player.Stop();
                player.Play();
            }
            else if (!player.IsPlaying)
            {
                player.Play();
            }
        }, "play");
    }

    private static bool IsFinished(VlcPlayer player)
        => player.State is VLCState.Ended or VLCState.Stopped or VLCState.Error;

    public override void Pause()
    {
        if (_player is null) return;
        Playing = false;
        RaiseStateChanged();
        EnqueuePlayerAction(player => player.SetPause(true), "pause");
    }

    public override void Stop()
    {
        if (_player is null) return;
        // libvlc_media_player_stop() joins VLC's input/output threads; keep Stop as
        // pause + rewind and always execute LibVLC calls off the UI thread.
        Playing = false;
        Position = 0;
        RaiseStateChanged();
        EnqueuePlayerAction(player =>
        {
            if (IsFinished(player)) return;
            player.SetPause(true);
            player.SeekTo(TimeSpan.Zero);
        }, "stop");
    }

    public override void StepForwardFrame() => StepFrame(forward: true);

    public override void StepBackwardFrame() => StepFrame(forward: false);

    private void StepFrame(bool forward)
    {
        if (_player is null) return;
        double fps = FpsValue > 0 ? FpsValue : 25.0;
        long delta = (long)Math.Round(1000.0 / fps);
        long target = Math.Clamp(Position + (forward ? delta : -delta), 0, Math.Max(0, Duration));
        Playing = false;
        Position = target;
        RaiseStateChanged();
        EnqueuePlayerAction(player =>
        {
            if (player.IsPlaying) player.SetPause(true);
            player.SeekTo(TimeSpan.FromMilliseconds(target));
        }, forward ? "step forward" : "step backward");
    }

    public override void SeekToMs(long milliseconds)
    {
        if (_player is null) return;
        long target = Duration > 0 ? Math.Clamp(milliseconds, 0, Duration) : Math.Max(0, milliseconds);
        Position = target;
        RaiseStateChanged();
        EnqueuePlayerAction(player => player.SeekTo(TimeSpan.FromMilliseconds(target)), "seek");
    }

    public override async Task<bool> TrySelectVideoTrackAsync(int trackId)
    {
        if (_disposed || _player is null) return false;
        if (trackId == TrackId) return true;
        VideoTrackInfo? info = Tracks.FirstOrDefault(t => t.Id == trackId);
        if (info is null) return false;
        if (!await EnqueuePlayerFunc(player => player.SetVideoTrack(trackId) && player.VideoTrack == trackId,
            false, "select track").ConfigureAwait(true) || _disposed) return false;
        TrackId = trackId;
        if (info.Fps > 0) FpsValue = info.Fps;
        RaiseStateChanged();
        return true;
    }

    protected override void ApplyRate()
    {
        if (_player is null) return;
        float rate = (float)Rate;
        EnqueuePlayerAction(player => player.SetRate(rate), "rate");
    }

    protected override void ApplyVolume()
    {
        if (_player is null) return;
        Volatile.Write(ref _latestVolume, VolumeValue);
        if (Interlocked.Exchange(ref _volumePending, 1) == 1) return;
        EnqueuePlayerAction(player =>
        {
            Interlocked.Exchange(ref _volumePending, 0);
            player.Volume = Volatile.Read(ref _latestVolume);
        }, "volume");
    }

    protected override void ApplyColorAdjustments()
    {
        Volatile.Write(ref _latestColorState, ColorState.Clone());
        QueuePresentFrame();
    }

    // VLC zoom/pan is applied by ZoomPanVideoContainer with WPF transforms;
    // the engine only tracks the viewport for zoomed-region captures.
    protected override void ApplyZoom() { }
    protected override void ApplyPan() { }

    public override async Task<BitmapSource?> GrabFrameAsync(CancellationToken cancellationToken = default)
    {
        if (!IsOpen || _disposed) return null;
        if (_bitmap is null)
        {
            // A paused VLC player may not have created the video output yet. Run for a
            // short moment to force the first frame, then restore the pause state.
            bool wasPlaying = await EnqueuePlayerFunc(p => p.IsPlaying, false, "check playing").WaitAsync(cancellationToken).ConfigureAwait(true);
            if (!wasPlaying)
                await EnqueuePlayerFunc(p => { if (!p.IsPlaying) p.Play(); return true; }, false, "wake video").WaitAsync(cancellationToken).ConfigureAwait(true);
            await Task.Delay(300, cancellationToken).ConfigureAwait(true);
            if (!wasPlaying)
                await EnqueuePlayerFunc(p => { p.SetPause(true); return true; }, false, "restore pause").WaitAsync(cancellationToken).ConfigureAwait(true);
        }
        if (_bitmap is null || _disposed)
        {
            if (!_disposed && !string.IsNullOrWhiteSpace(FilePath))
            {
                int ordinal = Tracks.FirstOrDefault(t => t.Id == TrackId)?.Ordinal ?? 0;
                return await GrabFrameViaFfmpegAsync(FilePath, Position, ordinal, cancellationToken).ConfigureAwait(false);
            }
            return null;
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_bufferLock)
            {
                if (!_disposed && _frontBuffer != IntPtr.Zero && _videoWidth > 0 && _videoHeight > 0)
                {
                    int length = checked(_videoPitch * _videoHeight);
                    byte[] pixels = new byte[length];
                    Marshal.Copy(_frontBuffer, pixels, 0, length);
                    BitmapSource frame = BitmapSource.Create(_videoWidth, _videoHeight, 96, 96,
                        PixelFormats.Bgra32, null, pixels, _videoPitch);
                    frame.Freeze();
                    return frame;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn("VLC frame grab failed: " + ex.Message);
        }

        if (!_disposed && !string.IsNullOrWhiteSpace(FilePath))
        {
            int ordinal = Tracks.FirstOrDefault(t => t.Id == TrackId)?.Ordinal ?? 0;
            return await GrabFrameViaFfmpegAsync(FilePath, Position, ordinal, cancellationToken).ConfigureAwait(false);
        }
        return null;
    }

    private uint VideoFormatCallback(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
    {
        try
        {
            // RV32 = 32-bit BGRA little-endian.
            Marshal.WriteByte(chroma, 0, (byte)'R');
            Marshal.WriteByte(chroma, 1, (byte)'V');
            Marshal.WriteByte(chroma, 2, (byte)'3');
            Marshal.WriteByte(chroma, 3, (byte)'2');

            uint rawW = Math.Max(1u, width);
            uint rawH = Math.Max(1u, height);
            if (rawW > (uint)MaxVideoDimension || rawH > 2160u)
            {
                double scale = Math.Min((double)MaxVideoDimension / rawW, 2160.0 / rawH);
                rawW = Math.Max(2u, ((uint)Math.Round(rawW * scale)) & ~1u);
                rawH = Math.Max(2u, ((uint)Math.Round(rawH * scale)) & ~1u);
            }
            uint w = rawW;
            uint h = rawH;
            uint pitch = w * 4;
            long bytes = (long)pitch * h;
            if (bytes <= 0 || bytes > int.MaxValue / 2)
                throw new InvalidOperationException($"Unsupported VLC frame dimensions: {w}x{h}");

            width = w;
            height = h;
            pitches = pitch;
            lines = h;

            IntPtr newVideo = Marshal.AllocHGlobal((nint)bytes);
            IntPtr newFront;
            try
            {
                newFront = Marshal.AllocHGlobal((nint)bytes);
            }
            catch
            {
                Marshal.FreeHGlobal(newVideo);
                throw;
            }

            lock (_bufferLock)
            {
                FreeBuffersLocked();
                _videoBuffer = newVideo;
                _frontBuffer = newFront;
                _bufferBytes = bytes;
                _videoWidth = (int)w;
                _videoHeight = (int)h;
                _videoPitch = (int)pitch;
            }

            // The WriteableBitmap is created lazily on the UI thread by PresentFrame();
            // this callback runs on a VLC thread and must not block on the dispatcher.
            AppLog.Info($"VLC video format: {w}x{h}, pitch {pitch}");
            return 1;
        }
        catch (Exception ex)
        {
            AppLog.Error("VLC video format callback failed", ex);
            return 0;
        }
    }

    private void VideoCleanupCallback(ref IntPtr opaque)
    {
        lock (_bufferLock) FreeBuffersLocked();
    }

    /// <summary>Caller must hold <see cref="_bufferLock"/>.</summary>
    private void FreeBuffersLocked()
    {
        if (_videoBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_videoBuffer);
            _videoBuffer = IntPtr.Zero;
        }
        if (_frontBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_frontBuffer);
            _frontBuffer = IntPtr.Zero;
        }
        _bufferBytes = 0;
        _videoWidth = 0;
        _videoHeight = 0;
        _videoPitch = 0;
    }

    private IntPtr VideoLockCallback(IntPtr opaque, IntPtr planes)
    {
        lock (_bufferLock)
        {
            if (_videoBuffer == IntPtr.Zero) return IntPtr.Zero;
            Marshal.WriteIntPtr(planes, _videoBuffer);
            return _videoBuffer;
        }
    }

    /// <summary>
    /// Copies the finished picture out of the decoder buffer as soon as LibVLC unlocks it,
    /// before the decoder can reuse <see cref="_videoBuffer"/> for the next frame.
    /// </summary>
    private void VideoUnlockCallback(IntPtr opaque, IntPtr picture, IntPtr planes)
    {
        if (_disposed) return;
        try
        {
            lock (_bufferLock)
            {
                if (_videoBuffer == IntPtr.Zero || _frontBuffer == IntPtr.Zero || _bufferBytes <= 0) return;
                unsafe
                {
                    Buffer.MemoryCopy((void*)_videoBuffer, (void*)_frontBuffer, _bufferBytes, _bufferBytes);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("VLC frame unlock copy failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Runs on VLC's video output thread. Notifies the UI thread asynchronously;
    /// bursts are coalesced into one pending present so UI/VLC threads never deadlock.
    /// </summary>
    private void VideoDisplayCallback(IntPtr opaque, IntPtr picture) => QueuePresentFrame();

    private void QueuePresentFrame()
    {
        if (_disposed || _dispatcher.HasShutdownStarted) return;
        try
        {
            if (Interlocked.Exchange(ref _framePending, 1) == 1) return;
            _dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(PresentFrame));
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _framePending, 0);
            AppLog.Warn("VLC frame display failed: " + ex.Message);
        }
    }

    /// <summary>UI thread: uploads the most recent completed frame to the WPF bitmap.</summary>
    private void PresentFrame()
    {
        Interlocked.Exchange(ref _framePending, 0);
        if (_disposed) return;
        try
        {
            int width;
            int height;
            int pitch;
            lock (_bufferLock)
            {
                width = _videoWidth;
                height = _videoHeight;
                pitch = _videoPitch;
                if (_frontBuffer == IntPtr.Zero || width <= 0 || height <= 0 || pitch <= 0) return;
            }

            WriteableBitmap? bitmap = _bitmap;
            if (bitmap is null || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
            {
                bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                _bitmap = bitmap;
                _image.Source = bitmap;
            }

            ColorAdjustments? color = Volatile.Read(ref _latestColorState);
            var rect = new Int32Rect(0, 0, width, height);
            lock (_bufferLock)
            {
                if (_frontBuffer == IntPtr.Zero || width != _videoWidth || height != _videoHeight || pitch != _videoPitch)
                    return;
                if (color is null || color.IsDefault)
                {
                    bitmap.WritePixels(rect, _frontBuffer, (int)_bufferBytes, pitch);
                    return;
                }
                int length = checked(pitch * height);
                if (_adjustedPixels?.Length != length) _adjustedPixels = new byte[length];
                Marshal.Copy(_frontBuffer, _adjustedPixels, 0, length);
            }
            color.ApplyToBgra(_adjustedPixels, width, height, pitch);
            bitmap.WritePixels(rect, _adjustedPixels, pitch, 0);
        }
        catch (Exception ex)
        {
            AppLog.Warn("VLC frame present failed: " + ex.Message);
        }
    }

    private void RefreshFromPlayer()
    {
        VlcPlayer? player = _player;
        if (_disposed || player is null || _openCompletion is not null) return;
        if (Interlocked.CompareExchange(ref _refreshInFlight, 1, 0) != 0) return;

        _ = EnqueuePlayerFunc(p =>
        {
            try
            {
                if (_disposed || !ReferenceEquals(p, _player)) return false;
                long time = Math.Max(0, p.Time);
                long length = p.Length;
                bool isPlaying = p.IsPlaying;
                float fps = p.Fps;

                if (_disposed || _dispatcher.HasShutdownStarted) return false;
                _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (_disposed || _player is null || _openCompletion is not null) return;
                    bool suppressPosition = Volatile.Read(ref _pendingCommands) > 0;
                    if (!suppressPosition)
                    {
                        Position = time;
                        Playing = isPlaying;
                    }
                    if (length > 0) Duration = length;
                    if (fps > 0) FpsValue = fps;

                    if (Position != _lastReportedPosition || Playing != _lastReportedPlaying || Duration != _lastReportedDuration)
                    {
                        _lastReportedPosition = Position;
                        _lastReportedPlaying = Playing;
                        _lastReportedDuration = Duration;
                        RaiseStateChanged();
                    }
                }));
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Warn("VLC refresh failed: " + ex.Message);
                return false;
            }
            finally
            {
                Interlocked.Exchange(ref _refreshInFlight, 0);
            }
        }, false, "refresh");
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        VlcPlayer? player = _player;
        VlcMedia? media = _media;
        _player = null;
        _media = null;
        // LibVLC itself is process-wide and intentionally not disposed here.
        _libVlc = null;
        try
        {
            if (!_dispatcher.HasShutdownStarted)
            {
                void ClearSurface()
                {
                    _image.Source = null;
                    _bitmap = null;
                }
                if (_dispatcher.CheckAccess()) ClearSurface();
                else _dispatcher.Invoke(ClearSurface);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("VLC surface release failed: " + ex.Message);
        }

        Task pendingChain;
        lock (_commandChainLock) pendingChain = _commandChain;

        // Stopping/destroying a LibVLC player joins its threads. Never do that on the UI
        // thread: tear the native player down in the background after queued commands and
        // inflight polls drain, and free the frame buffers only after VLC can no longer call back.
        _ = Task.Run(async () =>
        {
            try
            {
                try { await pendingChain.ConfigureAwait(false); } catch { /* ignore */ }
                try { player?.Stop(); } catch { /* ignore */ }
                player?.Dispose();
                media?.Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Warn("VLC dispose failed: " + ex.Message);
            }
            finally
            {
                lock (_bufferLock) FreeBuffersLocked();
            }
        });
        base.Dispose();
    }
}
