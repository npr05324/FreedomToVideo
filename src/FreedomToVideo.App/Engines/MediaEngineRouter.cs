using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.Engines;

/// <summary>
/// Stage 2 smart router. Standard containers go to the precision engine; damaged or
/// proprietary streams go to VLC. If Engine A fails to open a file the router
/// automatically falls back to Engine B. Manual switching preserves position, track,
/// rate and play state.
/// </summary>
public sealed class MediaEngineRouter : IDisposable
{
    private readonly ProprietaryFormatProcessor _processor;
    private bool _disposed;
    private IReadOnlyList<double> _keyframes = Array.Empty<double>();

    public MediaEngineRouter(ProprietaryFormatProcessor processor)
    {
        _processor = processor;
    }

    public IMediaPlayerEngine? Current { get; private set; }
    public string CurrentMediaPath { get; private set; } = string.Empty;
    public EngineKind CurrentKind => Current?.Kind ?? EngineKind.Auto;

    public event EventHandler? EngineChanged;
    public event EventHandler<EngineErrorEventArgs>? EngineError;
    public event EventHandler? StateChanged;

    public bool CanUse(EngineKind kind) => kind switch
    {
        EngineKind.Precision => FFmpegPrecisionEngine.IsAvailable,
        EngineKind.Compatibility => VlcCompatibilityEngine.IsAvailable,
        EngineKind.Auto => true,
        _ => false
    };

    public async Task<FormatProbeResult> ProbeAsync(string path, CancellationToken ct = default)
        => await _processor.ProbeAsync(path, ct).ConfigureAwait(false);

    public async Task<bool> OpenAsync(
        string filePath,
        long positionMs = 0,
        bool playAfterOpen = false,
        EngineKind? preferredOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
        {
            EngineError?.Invoke(this, new EngineErrorEventArgs("File not found: " + filePath));
            return false;
        }

        CloseCurrent();

        foreach (EngineKind candidate in BuildCandidateOrder(preferredOverride ?? EngineKind.Auto))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppLog.Info($"Router: trying {candidate}");
            IMediaPlayerEngine? engine = TryCreate(candidate);
            if (engine is null) { AppLog.Info($"Router: {candidate} unavailable"); continue; }

            bool opened;
            try
            {
                opened = await engine.OpenAsync(filePath, cancellationToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                engine.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"{candidate} engine threw while opening: {ex.Message}");
                opened = false;
            }

            if (!opened)
            {
                engine.Dispose();
                continue;
            }

            Attach(engine);
            Current = engine;
            CurrentMediaPath = filePath;
            engine.SetKeyframes(_keyframes);
            if (positionMs > 0) engine.SeekToMs(positionMs);
            if (playAfterOpen) engine.Play();
            RaiseEngineChanged();
            AppLog.Info($"Opened with {engine.Kind}: {filePath}");
            return true;
        }

        EngineError?.Invoke(this, new EngineErrorEventArgs("No playback engine could open the file."));
        return false;
    }

    /// <summary>Switches engines while preserving position, channel, rate, colour, transform and play state.</summary>
    public async Task<bool> SwitchEngineAsync(EngineKind target, CancellationToken cancellationToken = default)
    {
        IMediaPlayerEngine? old = Current;
        if (old is null || old.Kind == target) return old is not null;

        long position = old.PositionMs;
        bool wasPlaying = old.IsPlaying;
        int trackOrdinal = old.VideoTracks.FirstOrDefault(t => t.Id == old.SelectedTrackId)?.Ordinal ?? 0;
        double rate = old.PlaybackRate;
        int volume = old.Volume;
        ColorAdjustments color = old.ColorAdjustments.Clone();
        int rotation = old.RotationDegrees;
        bool flipH = old.FlipHorizontal;
        bool flipV = old.FlipVertical;

        IMediaPlayerEngine? replacement = TryCreate(target);
        if (replacement is null) return false;

        bool opened = false;
        try
        {
            opened = await replacement.OpenAsync(CurrentMediaPath, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Engine switch failed: " + ex.Message);
        }

        if (!opened)
        {
            replacement.Dispose();
            return false;
        }

        replacement.SetKeyframes(_keyframes);
        VideoTrackInfo? matchedTrack = replacement.VideoTracks.FirstOrDefault(t => t.Ordinal == trackOrdinal)
                                       ?? replacement.VideoTracks.FirstOrDefault();
        if (matchedTrack is not null && !await replacement.TrySelectVideoTrackAsync(matchedTrack.Id).ConfigureAwait(true))
        {
            replacement.Dispose();
            return false;
        }
        replacement.SetPlaybackRate(rate);
        replacement.SetVolume(volume);
        replacement.SetColorAdjustments(color);
        replacement.SetVideoTransform(rotation, flipH, flipV);
        replacement.SeekToMs(position);
        if (wasPlaying) replacement.Play();

        Detach(old);
        old.Dispose();
        Current = replacement;
        Attach(replacement);
        RaiseEngineChanged();
        AppLog.Info($"Engine switched to {target} at {position} ms, playing={wasPlaying}");
        return true;
    }

    public async Task<IMediaPlayerEngine?> CreateSecondaryAsync(
        string filePath,
        int videoStreamOrdinal,
        long positionMs,
        CancellationToken cancellationToken = default)
    {
        foreach (EngineKind candidate in BuildCandidateOrder(CurrentKind))
        {
            cancellationToken.ThrowIfCancellationRequested();
            IMediaPlayerEngine? engine = TryCreate(candidate);
            if (engine is null) continue;
            bool accepted = false;
            try
            {
                AppLog.Info($"Router: trying {candidate} for secondary video stream {videoStreamOrdinal}");
                if (!await engine.OpenAsync(filePath, cancellationToken).ConfigureAwait(true))
                {
                    AppLog.Warn($"{candidate} did not open the secondary video.");
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (videoStreamOrdinal >= 0)
                {
                    VideoTrackInfo? track = engine.VideoTracks.FirstOrDefault(t => t.Ordinal == videoStreamOrdinal);
                    if (track is null || !await engine.TrySelectVideoTrackAsync(track.Id).ConfigureAwait(true))
                    {
                        AppLog.Warn($"{candidate} could not select secondary video stream {videoStreamOrdinal}.");
                        continue;
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                engine.SeekToMs(positionMs);
                engine.SetVolume(0);
                engine.SetKeyframes(_keyframes);
                accepted = true;
                return engine;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Warn($"{candidate} secondary engine failed: {ex.Message}");
            }
            finally
            {
                if (!accepted) engine.Dispose();
            }
        }
        return null;
    }

    public void SetKeyframes(IReadOnlyList<double> keyframes)
    {
        _keyframes = keyframes ?? Array.Empty<double>();
        Current?.SetKeyframes(_keyframes);
    }

    public void CloseCurrent()
    {
        if (Current is null) return;
        Detach(Current);
        Current.Dispose();
        Current = null;
        CurrentMediaPath = string.Empty;
        RaiseEngineChanged();
    }

    private IEnumerable<EngineKind> BuildCandidateOrder(EngineKind preferred)
    {
        if (preferred == EngineKind.Precision && FFmpegPrecisionEngine.IsAvailable)
        {
            yield return EngineKind.Precision;
            yield return EngineKind.Compatibility;
            yield break;
        }
        if (preferred == EngineKind.Compatibility)
        {
            yield return EngineKind.Compatibility;
            yield return EngineKind.Precision;
            yield break;
        }

        if (FFmpegPrecisionEngine.IsAvailable) yield return EngineKind.Precision;
        if (VlcCompatibilityEngine.IsAvailable) yield return EngineKind.Compatibility;
    }

    private IMediaPlayerEngine? TryCreate(EngineKind kind)
    {
        try
        {
            return kind switch
            {
                EngineKind.Precision when FFmpegPrecisionEngine.IsAvailable => new FFmpegPrecisionEngine(),
                EngineKind.Compatibility when VlcCompatibilityEngine.IsAvailable => new VlcCompatibilityEngine(),
                _ => null
            };
        }
        catch (Exception ex)
        {
            AppLog.Error($"Unable to create {kind} engine", ex);
            EngineError?.Invoke(this, new EngineErrorEventArgs(LanguageManager.Instance.Get("L.EngineUnavailable") + " " + kind, ex));
            return null;
        }
    }

    private void Attach(IMediaPlayerEngine engine)
    {
        engine.StateChanged += Engine_StateChanged;
        engine.ErrorOccurred += Engine_ErrorOccurred;
    }

    private void Detach(IMediaPlayerEngine engine)
    {
        engine.StateChanged -= Engine_StateChanged;
        engine.ErrorOccurred -= Engine_ErrorOccurred;
    }

    private void Engine_StateChanged(object? sender, EventArgs e)
        => StateChanged?.Invoke(this, EventArgs.Empty);

    private void Engine_ErrorOccurred(object? sender, EngineErrorEventArgs e)
        => EngineError?.Invoke(this, e);

    private void RaiseEngineChanged()
        => EngineChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseCurrent();
    }
}
