using System.Diagnostics;
using System.Globalization;
using System.Windows.Media.Imaging;
using FreedomToVideo.Services;

namespace FreedomToVideo.Media;

/// <summary>A small still frame shown on the timeline's video track.</summary>
public sealed record TimelineThumbnail(long PositionMs, BitmapSource Image);

/// <summary>
/// Extracts evenly spaced timeline thumbnails with the bundled ffmpeg. Frames are piped as PNG
/// through stdout and decoded in memory, so nothing is written to disk.
/// </summary>
public static class TimelineThumbnailService
{
    public const int DefaultCount = 48;
    public const int ThumbnailHeight = 54;

    public static async Task ExtractAsync(
        string mediaPath,
        long durationMs,
        int count,
        Action<TimelineThumbnail> onThumbnail,
        CancellationToken cancellationToken = default,
        int videoStreamOrdinal = 0,
        long timeOffsetMs = 0)
    {
        if (durationMs <= 0 || count <= 0) return;
        string ffmpeg = AppPaths.FindFfmpeg() ?? AppPaths.FfmpegExe;
        if (!File.Exists(ffmpeg)) return;

        // Sample at the centre of each slot; visit slots coarse-to-fine so the strip fills in evenly.
        var order = Enumerable.Range(0, count).OrderBy(i => BitReverseRank(i, count)).ToArray();
        using var gate = new SemaphoreSlim(3);
        var tasks = order.Select(async i =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                long ms = (long)((i + 0.5) / count * durationMs);
                long sourceMs = ms + timeOffsetMs;
                if (sourceMs < 0) return;
                BitmapSource? image = await ExtractOneAsync(ffmpeg, mediaPath, sourceMs, videoStreamOrdinal, cancellationToken).ConfigureAwait(false);
                if (image is not null && !cancellationToken.IsCancellationRequested)
                    onThumbnail(new TimelineThumbnail(ms, image));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Warn("Timeline thumbnail failed: " + ex.Message);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static int BitReverseRank(int i, int count)
    {
        // Simple progressive ordering: 0, mid, quarters, eighths ...
        int bits = (int)Math.Ceiling(Math.Log2(Math.Max(2, count)));
        int r = 0;
        for (int b = 0; b < bits; b++)
            if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
        return r;
    }

    private static async Task<BitmapSource?> ExtractOneAsync(string ffmpeg, string mediaPath, long ms, int videoStreamOrdinal, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ffmpeg) ?? AppPaths.BaseDirectory
        };
        foreach (string arg in new[]
                 {
                     "-hide_banner", "-nostdin", "-v", "error",
                     "-ss", (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture),
                     "-protocol_whitelist", "file,pipe", "-i", AppPaths.ToSafeLocalFileInput(mediaPath),
                     "-map", $"0:v:{videoStreamOrdinal}", "-frames:v", "1", "-an", "-sn", "-dn",
                     "-vf", $"scale=-2:{ThumbnailHeight}",
                     "-f", "image2pipe", "-c:v", "png", "pipe:1"
                 })
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        if (!process.Start()) return null;
        using CancellationTokenRegistration reg = ct.Register(() => FfmpegRunner.KillTree(process));
        Task drainErr = process.StandardError.ReadToEndAsync();
        using var buffer = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(buffer, ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        await drainErr.ConfigureAwait(false);
        if (buffer.Length == 0) return null;

        buffer.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = buffer;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
