using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FlyleafLib;
using FlyleafLib.Controls.WPF;
using FlyleafLib.MediaFramework.MediaStream;
using FlyleafLib.MediaPlayer;
using FreedomToVideo.Models;
using FreedomToVideo.Services;
using FlyPlayer = FlyleafLib.MediaPlayer.Player;

namespace FreedomToVideo.Engines;

/// <summary>
/// Engine A: FFmpeg precision engine built on FlyleafLib. Hardware decoding (D3D11VA/DXVA2),
/// frame-accurate stepping and keyframe navigation are provided by Flyleaf's renderer.
/// The native surface is a child window, therefore zoom/pan is delegated to Flyleaf's
/// GPU viewport (the WPF shell mirrors the gesture and displays the zoom badge).
/// </summary>
public sealed class FFmpegPrecisionEngine : MediaEngineBase
{
    private readonly Dispatcher _dispatcher;
    private readonly FlyleafHost _host;
    private readonly DispatcherTimer _timer;
    private FlyPlayer? _player;
    private volatile bool _disposed;
    private long _lastReportedPosition = -1;
    private bool _lastReportedPlaying;
    private long _lastReportedDuration = -1;
    private long _seekHoldUntilTick;
    private long _seekTargetMs;
    private Task _trackSwitchTask = Task.CompletedTask;

    public override EngineKind Kind => EngineKind.Precision;
    public override string DisplayNameKey => "L.PrecisionEngine";
    public override UIElement VideoSurface => _host;
    public override bool SupportsWpfZoom => false;

    public override string HardwareAccelerationInfo
        => _player?.Video is { VideoAcceleration: true }
            ? "Flyleaf D3D11VA/DXVA2 · D3D11 GPU renderer"
            : "Software decoding (GPU unavailable)";

    public static bool IsAvailable => NativeBootstrap.PrecisionEngineAvailable;

    public FFmpegPrecisionEngine()
    {
        if (!IsAvailable)
            throw new NotSupportedException("The FFmpeg precision engine is not available for this architecture or native payload is missing.");

        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        if (!_dispatcher.CheckAccess())
        {
            FlyPlayer? created = null;
            FlyleafHost? host = null;
            _dispatcher.Invoke(() =>
            {
                InitializeEngine();
                created = CreatePlayer();
                host = CreateHost(created);
            });
            _player = created!;
            _host = host!;
        }
        else
        {
            InitializeEngine();
            _player = CreatePlayer();
            _host = CreateHost(_player);
        }

        _timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        _timer.Tick += (_, _) => RefreshFromPlayer();
        _timer.Start();
    }

    private static void InitializeEngine()
    {
        if (FlyleafLib.Engine.IsLoaded) return;

        AppLog.Info("Flyleaf: starting engine");
        var config = new EngineConfig
        {
            FFmpegPath = AppPaths.FfmpegDirectory,
            UIRefresh = true,
            UIRefreshInterval = 50,
            LogLevel = LogLevel.Warn
        };
        try
        {
            FlyleafLib.Engine.Start(config);
            AppLog.Info("Flyleaf engine started with FFmpeg at " + AppPaths.FfmpegDirectory);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Flyleaf/FFmpeg initialization failed: " + ex.Message, ex);
        }
    }

    private static FlyPlayer CreatePlayer()
    {
        var config = new FlyleafLib.Config();
        config.Player.AutoPlay = false;
        config.Player.SeekAccurate = true;
        config.Player.SnapshotAlways = true;
        config.Player.SnapshotFormat = "png";
        config.Video.VideoAcceleration = true;
        // Choose the shader processor before opening media so paused and playing frames use the same filters.
        config.Video.VideoProcessor = FlyleafLib.VideoProcessors.Flyleaf;
        config.Video.VSync = 0;
        config.Decoder.VideoThreads = Math.Clamp(Environment.ProcessorCount, 2, 8);
        config.Decoder.MaxVideoFrames = 4;
        // Without a working XAudio2 output FlyleafLib still starts its audio thread and
        // then waits on it forever inside Pause()/Stop(), freezing the UI thread.
        // Play video-only on such machines instead.
        config.Audio.Enabled = NativeBootstrap.AudioAvailable;
        return new FlyPlayer(config);
    }

    private FlyleafHost CreateHost(FlyPlayer player)
    {
        return new FlyleafHost
        {
            Player = player,
            VideoBackground = Brushes.Black,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
    }

    public override async Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (_player is null) return false;
        if (!File.Exists(filePath))
        {
            RaiseError("File not found: " + filePath);
            return false;
        }

        try
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnCompleted(object? sender, OpenCompletedArgs args)
            {
                if (args.Success) tcs.TrySetResult(true);
                else tcs.TrySetResult(false);
            }

            _player.OpenCompleted += OnCompleted;
            try
            {
                await _dispatcher.InvokeAsync(() => _player.OpenAsync(filePath));
                bool opened = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(true);
                if (!opened) return false;
            }
            finally
            {
                _player.OpenCompleted -= OnCompleted;
            }

            FilePath = filePath;
            ReadTracksFromPlayer();
            Duration = _player.Duration / 10_000;
            FpsValue = _player.Video.FPS;
            FramesTotal = _player.Video.FramesTotal;
            if (FpsValue <= 0) FpsValue = Tracks.FirstOrDefault()?.Fps ?? 0;
            if (FramesTotal <= 0 && FpsValue > 0) FramesTotal = (long)Math.Round(Duration / 1000d * FpsValue);
            Position = 0;
            Playing = false;
            _lastReportedPosition = 0;
            _lastReportedPlaying = false;
            _lastReportedDuration = Duration;
            _seekHoldUntilTick = 0;
            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed || _player is null) return;
                // Render the first frame so a paused player is not a black rectangle and
                // snapshot capture works before the user presses Play.
                try { _player.ShowFrame(0); }
                catch (Exception ex) { AppLog.Warn("ShowFrame(0) failed: " + ex.Message); }
                _player.Pause();
                ApplyColorAdjustments();
                ApplyVideoTransform();
            });
            RaiseStateChanged();
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            RaiseError("Precision engine failed to open the file: " + ex.Message, ex);
            return false;
        }
    }

    private void ReadTracksFromPlayer()
    {
        Tracks.Clear();
        if (_player is null) return;

        var streams = _player.VideoDemuxer?.VideoStreams;
        if (streams is null) return;

        int ordinal = 0;
        foreach (VideoStream stream in streams)
        {
            Tracks.Add(new VideoTrackInfo
            {
                Id = stream.StreamIndex,
                Ordinal = ordinal++,
                Title = string.IsNullOrWhiteSpace(stream.Title) ? $"Track {ordinal}" : stream.Title,
                Codec = stream.Codec ?? string.Empty,
                Width = (int)stream.Width,
                Height = (int)stream.Height,
                Fps = stream.FPS > 0 ? stream.FPS : stream.FPS2,
                TotalFrames = stream.TotalFrames,
                IsDefault = stream.Enabled
            });
        }

        TrackId = _player.Video?.StreamIndex ?? Tracks.FirstOrDefault()?.Id ?? -1;
        if (TrackId < 0 && Tracks.Count > 0) TrackId = Tracks[0].Id;
    }

    private void InvokeOnUi(Action<FlyPlayer> action)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || _player is null) return;
        try
        {
            if (_dispatcher.CheckAccess())
            {
                FlyPlayer? p = _player;
                if (!_disposed && p is not null) action(p);
            }
            else
            {
                _dispatcher.Invoke(() =>
                {
                    FlyPlayer? p = _player;
                    if (!_disposed && p is not null) action(p);
                });
            }
        }
        catch (TaskCanceledException) { }
        catch (OperationCanceledException) { }
    }

    public override void Play()
    {
        if (_disposed || _player is null) return;
        InvokeOnUi(p =>
        {
            p.Play();
            Playing = true;
            _lastReportedPlaying = true;
        });
        RaiseStateChanged();
    }

    public override void Pause()
    {
        if (_disposed || _player is null) return;
        InvokeOnUi(p =>
        {
            p.Pause();
            Playing = false;
            _lastReportedPlaying = false;
        });
        RefreshFromPlayer();
        RaiseStateChanged();
    }

    public override void Stop()
    {
        if (_disposed || _player is null) return;
        _seekTargetMs = 0;
        _seekHoldUntilTick = Environment.TickCount64 + 650;
        _lastReportedPosition = 0;
        _lastReportedPlaying = false;
        InvokeOnUi(p =>
        {
            // Player.Stop() unloads the media (CanPlay becomes false), so a later Play()
            // silently did nothing. "Stop" in this application means: halt and rewind.
            p.Pause();
            p.SeekAccurate(0);
            Playing = false;
        });
        Position = 0;
        RaiseStateChanged();
    }

    public override void StepForwardFrame()
    {
        if (_disposed || _player is null) return;
        double fps = FpsValue > 0 ? FpsValue : 30.0;
        if (_player.IsPlaying) Pause();
        double frameMs = 1000.0 / fps;
        SeekToMs((long)Math.Round(Position + frameMs));
    }

    public override void StepBackwardFrame()
    {
        if (_disposed || _player is null) return;
        double fps = FpsValue > 0 ? FpsValue : 30.0;
        if (_player.IsPlaying) Pause();
        double frameMs = 1000.0 / fps;
        SeekToMs((long)Math.Round(Position - frameMs));
    }

    public override void SeekToMs(long milliseconds)
    {
        if (_disposed || _player is null) return;
        long target = Duration > 0 ? Math.Clamp(milliseconds, 0, Duration) : Math.Max(0, milliseconds);
        _seekTargetMs = target;
        _seekHoldUntilTick = Environment.TickCount64 + 650;
        _lastReportedPosition = target;
        InvokeOnUi(p =>
        {
            // Playing timeline drags can use cheap keyframe seek only when a keyframe sits within 1.8s;
            // on long-GOP (5s+) dashcam/MP4 files, fall back to SeekAccurate so playback seeks stay accurate.
            int clampedMs = (int)Math.Min(target, int.MaxValue);
            if (IsPlaying && DistanceFromPrevKeyframeSeconds(target) <= 1.8) p.Seek(clampedMs, false);
            else p.SeekAccurate(clampedMs);
        });
        Position = target;
        RaiseStateChanged();
    }

    public override async Task<bool> TrySelectVideoTrackAsync(int trackId)
    {
        if (_disposed || _player is null) return false;
        // Re-selecting the active track would disable and re-enable the stream in the
        // demuxer for nothing (this happened on every file open).
        if (trackId == TrackId && _trackSwitchTask.IsCompleted) return true;
        var demuxer = _player.VideoDemuxer;
        if (demuxer is null) return false;
        VideoStream? stream = demuxer.VideoStreams.FirstOrDefault(s => s.StreamIndex == trackId);
        if (stream is null) return false;

        Task<bool> selection = _trackSwitchTask.ContinueWith(_ =>
        {
            try
            {
                if (_disposed || _player is null) return false;
                demuxer.SwitchStream(stream);
                return stream.Enabled;
            }
            catch (Exception ex)
            {
                AppLog.Warn("SwitchStream failed: " + ex.Message);
                return false;
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        _trackSwitchTask = selection;
        if (!await selection.ConfigureAwait(true) || _disposed || !ReferenceEquals(_trackSwitchTask, selection)) return false;
        TrackId = trackId;
        VideoTrackInfo? info = Tracks.FirstOrDefault(t => t.Id == trackId);
        if (info is not null)
        {
            FpsValue = info.Fps;
            FramesTotal = info.TotalFrames > 0 ? info.TotalFrames : FramesTotal;
        }
        RaiseStateChanged();
        return true;
    }

    protected override void ApplyRate()
        => InvokeOnUi(p => p.Speed = Rate);

    protected override void ApplyVolume()
        => InvokeOnUi(p => p.Audio.Volume = VolumeValue);

    protected override void ApplyColorAdjustments()
    {
        if (_player?.Config?.Video is null) return;
        InvokeOnUi(p =>
        {
            try
            {
                var filters = p.Config.Video.FLFilters;
                Set(FlyleafLib.FLFilters.Brightness, ColorState.Brightness);
                Set(FlyleafLib.FLFilters.Contrast, ColorState.Contrast);
                Set(FlyleafLib.FLFilters.Saturation, ColorState.Saturation);
                Set(FlyleafLib.FLFilters.Hue, ColorState.Hue);

                void Set(FlyleafLib.FLFilters filter, double value)
                {
                    if (filters.TryGetValue(filter, out var entry))
                        entry.Value = (int)Math.Round(Math.Clamp(value, entry.Minimum, entry.Maximum));
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("Flyleaf colour adjustment failed: " + ex.Message);
            }
        });
    }

    protected override void ApplyVideoTransform()
    {
        if (_player?.Config?.Video is null) return;
        InvokeOnUi(p =>
        {
            try
            {
                p.Config.Video.Rotation = (uint)RotationValue;
                p.Config.Video.HFlip = FlipH;
                p.Config.Video.VFlip = FlipV;
            }
            catch (Exception ex)
            {
                AppLog.Warn("Flyleaf transform failed: " + ex.Message);
            }
        });
    }

    protected override void ApplyZoom()
    {
        if (_player?.Renderer is null) return;
        InvokeOnUi(p =>
        {
            try
            {
                if (ZoomValue <= 1.0001)
                    p.Config.Video.ResetViewport();
                else
                    p.Config.Video.SetZoomAndCenter(ZoomValue * 100, new Point(ZoomCenterX, ZoomCenterY));
            }
            catch (Exception ex)
            {
                AppLog.Warn("Flyleaf zoom failed: " + ex.Message);
            }
        });
    }

    protected override void ApplyPan() => ApplyZoom();

    public override async Task<BitmapSource?> GrabFrameAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _player is null || !IsOpen) return null;
        try
        {
            BitmapSource? frame = await _dispatcher.InvokeAsync(
                () => _disposed || _player is null ? null : _player.TakeSnapshotToBitmapSource(),
                DispatcherPriority.Normal, cancellationToken);
            if (frame is null)
            {
                // Some containers leave the renderer without a snapshot until a seek is
                // processed. Seek to the current position once and retry.
                await _dispatcher.InvokeAsync(
                    () => { if (!_disposed && _player is not null) _player.SeekAccurate((int)Math.Max(0, Position)); },
                    DispatcherPriority.Normal, cancellationToken);
                await Task.Delay(180, cancellationToken);
                frame = await _dispatcher.InvokeAsync(
                    () => _disposed || _player is null ? null : _player.TakeSnapshotToBitmapSource(),
                    DispatcherPriority.Normal, cancellationToken);
            }
            if (frame is null)
            {
                long originalPos = Position;
                bool wasPlaying = _player.IsPlaying;
                await _dispatcher.InvokeAsync(() => { if (!_disposed && _player is not null) _player.Play(); },
                    DispatcherPriority.Normal, cancellationToken);
                await Task.Delay(220, cancellationToken);
                await _dispatcher.InvokeAsync(() =>
                {
                    if (_disposed || _player is null) return;
                    if (!wasPlaying)
                    {
                        _player.Pause();
                        _player.SeekAccurate((int)Math.Max(0, originalPos));
                    }
                }, DispatcherPriority.Normal, cancellationToken);
                frame = await _dispatcher.InvokeAsync(
                    () => _disposed || _player is null ? null : _player.TakeSnapshotToBitmapSource(),
                    DispatcherPriority.Normal, cancellationToken);
            }
            if (frame is null && !string.IsNullOrWhiteSpace(FilePath))
            {
                int ordinal = Tracks.FirstOrDefault(t => t.Id == TrackId)?.Ordinal ?? 0;
                frame = await GrabFrameViaFfmpegAsync(FilePath, Position, ordinal, cancellationToken).ConfigureAwait(false);
            }
            if (frame is null) return null;
            if (frame.CanFreeze && !frame.IsFrozen) frame.Freeze();
            return frame;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn("Flyleaf snapshot failed: " + ex.Message);
            return null;
        }
    }

    private void RefreshFromPlayer()
    {
        if (_player is null || _disposed) return;
        try
        {
            long curTime = _player.CurTime / 10_000;
            bool suppressOldCurTime = Environment.TickCount64 < _seekHoldUntilTick && Math.Abs(curTime - _seekTargetMs) > 250;
            if (!suppressOldCurTime)
            {
                Position = curTime;
                _seekHoldUntilTick = 0;
            }
            else
            {
                Position = _seekTargetMs;
            }

            Duration = _player.Duration / 10_000;
            Playing = _player.IsPlaying;
            if (_player.Video.FPS > 0) FpsValue = _player.Video.FPS;
            if (_player.Video.FramesTotal > 0) FramesTotal = _player.Video.FramesTotal;

            if (Position != _lastReportedPosition || Playing != _lastReportedPlaying || Duration != _lastReportedDuration)
            {
                _lastReportedPosition = Position;
                _lastReportedPlaying = Playing;
                _lastReportedDuration = Duration;
                RaiseStateChanged();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Flyleaf refresh failed: " + ex.Message);
        }
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        FlyPlayer? player = _player;
        _player = null;
        Task pendingTrackSwitch = _trackSwitchTask;

        try
        {
            if (!_dispatcher.HasShutdownStarted)
            {
                void DetachHost()
                {
                    try { _host.Player = null; } catch { /* ignore */ }
                    try { _host.Dispose(); } catch { /* ignore */ }
                }

                if (_dispatcher.CheckAccess()) DetachHost();
                else _dispatcher.Invoke(DetachHost);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Flyleaf host dispose failed: " + ex.Message);
        }

        if (player is not null)
        {
            _ = Task.Run(async () =>
            {
                try { await pendingTrackSwitch.ConfigureAwait(false); } catch { /* ignore */ }
                try { player.Stop(); } catch { /* ignore */ }
                try { player.Dispose(); }
                catch (Exception ex) { AppLog.Warn("Flyleaf dispose failed: " + ex.Message); }
            });
        }

        base.Dispose();
    }
}
