using System.Collections.Concurrent;
using System.IO;
using FreedomToVideo.Services;

namespace FreedomToVideo.Media;

public sealed class KeyframeIndex
{
    public required string FilePath { get; init; }
    public required int VideoOrdinal { get; init; }
    public required IReadOnlyList<double> Timestamps { get; init; }

    public bool IsEmpty => Timestamps.Count == 0;

    public double? Previous(double currentSeconds)
    {
        int n = Timestamps.Count;
        if (n == 0) return null;

        double target = currentSeconds - 0.0005;
        int lo = 0, hi = n - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (Timestamps[mid] < target)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return ans >= 0 ? Timestamps[ans] : null;
    }

    public double? Next(double currentSeconds)
    {
        int n = Timestamps.Count;
        if (n == 0) return null;

        double target = currentSeconds + 0.0005;
        int lo = 0, hi = n - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (Timestamps[mid] > target)
            {
                ans = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return ans >= 0 ? Timestamps[ans] : null;
    }

    public bool IsKeyframe(double currentSeconds)
    {
        if (Timestamps.Count == 0) return false;
        // binary search nearest
        int lo = 0, hi = Timestamps.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            double diff = Timestamps[mid] - currentSeconds;
            if (Math.Abs(diff) <= 0.04) return true;
            if (diff < 0) lo = mid + 1;
            else hi = mid - 1;
        }
        return false;
    }
}

/// <summary>Builds and caches keyframe indexes; keyframe navigation uses these exact I-frame timestamps.</summary>
public sealed class KeyframeIndexService : IDisposable
{
    private const int MaxCacheEntries = 32;

    private sealed class CacheEntry
    {
        public required Lazy<Task<KeyframeIndex>> Task { get; init; }
        public long LastAccessTick;
    }

    private readonly FfprobeService _ffprobe;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();
    private long _accessCounter;
    private bool _disposed;

    public KeyframeIndexService(FfprobeService ffprobe)
    {
        _ffprobe = ffprobe;
    }

    /// <summary>
    /// Returns the (shared, cached) index build for a file. The caller's token only stops
    /// that caller from waiting. It used to cancel the shared build itself: opening a file
    /// requests the index twice in a row, the second request cancelled the first one's
    /// token, and the cancelled task stayed in the cache, so no index was ever produced.
    /// </summary>
    public async Task<KeyframeIndex> GetAsync(string filePath, int videoOrdinal, CancellationToken cancellationToken = default)
    {
        if (_disposed)
            return new KeyframeIndex { FilePath = filePath, VideoOrdinal = videoOrdinal, Timestamps = Array.Empty<double>() };

        (string key, string fullPath) = await Task.Run(() =>
        {
            var fi = new FileInfo(filePath);
            string cacheKey = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|v{videoOrdinal}";
            return (cacheKey, fi.FullName);
        }, cancellationToken).ConfigureAwait(false);

        long seq = Interlocked.Increment(ref _accessCounter);
        CacheEntry entry = _cache.GetOrAdd(key, k => new CacheEntry
        {
            Task = new Lazy<Task<KeyframeIndex>>(
                () => BuildAsync(k, fullPath, videoOrdinal), LazyThreadSafetyMode.ExecutionAndPublication),
            LastAccessTick = seq
        });
        Volatile.Write(ref entry.LastAccessTick, seq);
        EvictIfNeeded();

        return await entry.Task.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<KeyframeIndex> BuildAsync(string key, string fullPath, int videoOrdinal)
    {
        try
        {
            IReadOnlyList<double> times = await _ffprobe.ReadKeyframesAsync(fullPath, videoOrdinal, _lifetime.Token)
                .ConfigureAwait(false);
            AppLog.Info($"Keyframe index built for {Path.GetFileName(fullPath)} v{videoOrdinal}: {times.Count} entries");
            return new KeyframeIndex { FilePath = fullPath, VideoOrdinal = videoOrdinal, Timestamps = times };
        }
        catch
        {
            // Never keep a failed or cancelled build; the next request must retry.
            _cache.TryRemove(key, out _);
            throw;
        }
    }

    private void EvictIfNeeded()
    {
        if (_cache.Count <= MaxCacheEntries) return;
        foreach (var pair in _cache.OrderBy(p => Volatile.Read(ref p.Value.LastAccessTick)).Take(_cache.Count - MaxCacheEntries))
            _cache.TryRemove(pair.Key, out _);
    }

    /// <summary>Stops every running index build (kills the ffprobe child processes).</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _lifetime.Cancel(); } catch { /* ignore */ }
        try { _lifetime.Dispose(); } catch { /* ignore */ }
        _cache.Clear();
    }
}
