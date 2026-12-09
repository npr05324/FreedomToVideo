using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.Media;
using FreedomToVideo.Services;

namespace FreedomToVideo.Forensics;

/// <summary>
/// Extracts bounded frame sequences and mono PCM audio windows from read-only source videos
/// via the bundled offline FFmpeg executable.
/// </summary>
public static class VideoFrameSequenceExtractor
{
    public static async Task<IReadOnlyList<SampledVideoFrame>> ExtractWindowFramesAsync(
        string videoPath,
        long centerMs,
        double fps,
        int radiusFrames = 4,
        CancellationToken ct = default,
        int videoStreamOrdinal = 0)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return Array.Empty<SampledVideoFrame>();

        double safeFps = fps is > 1.0 and < 240.0 ? fps : 30.0;
        int radius = Math.Clamp(radiusFrames, 1, 7);
        double halfWindowMs = (radius / safeFps) * 1000.0;
        long startMs = Math.Max(0, (long)Math.Floor(centerMs - halfWindowMs));
        long endMs = (long)Math.Ceiling(centerMs + halfWindowMs + 1000.0 / safeFps);
        return await ExtractRangeFramesAsync(videoPath, startMs, endMs, safeFps, radius * 2 + 1, 0, ct, videoStreamOrdinal).ConfigureAwait(false);
    }

    public static Task<IReadOnlyList<SampledVideoFrame>> ExtractRangeFramesAsync(
        string videoPath,
        long startMs,
        long endMs,
        double requestedFps = 10.0,
        int maxFrames = 90,
        CancellationToken ct = default) =>
        ExtractRangeFramesAsync(videoPath, startMs, endMs, requestedFps, maxFrames, maxWidth: 0, ct);

    public static async Task<IReadOnlyList<SampledVideoFrame>> ExtractRangeFramesAsync(
        string videoPath,
        long startMs,
        long endMs,
        double requestedFps,
        int maxFrames,
        int maxWidth,
        CancellationToken ct = default,
        int videoStreamOrdinal = 0)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return Array.Empty<SampledVideoFrame>();

        string? ffmpeg = AppPaths.FindFfmpeg();
        if (ffmpeg is null)
            throw new FileNotFoundException("FFmpeg executable not found.");

        long safeStartMs = Math.Max(0, startMs);
        long safeEndMs = Math.Max(safeStartMs + 250, endMs);
        double durationSec = (safeEndMs - safeStartMs) / 1000.0;
        int capFrames = Math.Clamp(maxFrames, 2, 720);
        double effectiveFps = Math.Clamp(Math.Min(requestedFps, capFrames / Math.Max(0.1, durationSec)), 0.5, 60.0);

        string tempDir = Path.Combine(Path.GetTempPath(), "ftv-seq-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string pattern = Path.Combine(tempDir, "f_%04d.png");
            string startSecText = (safeStartMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            string durSecText = durationSec.ToString("0.###", CultureInfo.InvariantCulture);
            string fpsFilter = "fps=" + effectiveFps.ToString("0.###", CultureInfo.InvariantCulture);
            string vf = maxWidth > 0
                ? $"{fpsFilter},scale='min({maxWidth},iw)':-2"
                : fpsFilter;

            string safeInput = AppPaths.ToSafeLocalFileInput(videoPath);
            var args = new[]
            {
                "-hide_banner", "-loglevel", "error", "-y",
                "-protocol_whitelist", "file,pipe",
                "-ss", startSecText,
                "-t", durSecText,
                "-i", safeInput,
                "-map", $"0:v:{videoStreamOrdinal}",
                "-vf", vf,
                "-frames:v", capFrames.ToString(CultureInfo.InvariantCulture),
                "-compression_level", "1",
                pattern
            };

            var runner = new FfmpegRunner();
            FfmpegRunner.Result res = await runner.RunAsync(ffmpeg, args, TimeSpan.FromSeconds(45), cancellationToken: ct)
                .ConfigureAwait(false);
            if (!res.Success)
                AppLog.Warn("ExtractRangeFramesAsync ffmpeg warning: " + res.ErrorTail);

            string[] files = Directory.GetFiles(tempDir, "f_*.png")
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();

            var list = new List<SampledVideoFrame>(files.Length);
            double startSec = safeStartMs / 1000.0;
            for (int i = 0; i < files.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                BitmapSource bmp = LoadFrozenPng(files[i]);
                double ts = startSec + i / effectiveFps;
                list.Add(new SampledVideoFrame(i, ts, bmp));
            }
            return list;
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    public static async Task<float[]> ExtractMonoAudioPcmAsync(
        string videoPath,
        long startMs,
        long endMs,
        int sampleRate = 16000,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return Array.Empty<float>();

        string? ffmpeg = AppPaths.FindFfmpeg();
        if (ffmpeg is null)
            throw new FileNotFoundException("FFmpeg executable not found.");

        string tempFile = Path.Combine(Path.GetTempPath(), "ftv-aud-" + Guid.NewGuid().ToString("N") + ".f32");
        try
        {
            long safeStartMs = Math.Max(0, startMs);
            double durationSec = Math.Max(0.2, (Math.Max(safeStartMs + 200, endMs) - safeStartMs) / 1000.0);
            // Cap audio analysis window to 180 seconds so peak memory stays bounded (~11.5 MB).
            durationSec = Math.Min(durationSec, 180.0);

            string safeInput = AppPaths.ToSafeLocalFileInput(videoPath);
            var args = new List<string>
            {
                "-hide_banner", "-loglevel", "error", "-y",
                "-protocol_whitelist", "file,pipe",
                "-ss", (safeStartMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture),
                "-t", durationSec.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", safeInput,
                "-vn", "-ac", "1",
                "-ar", sampleRate.ToString(CultureInfo.InvariantCulture),
                "-f", "f32le",
                tempFile
            };

            var runner = new FfmpegRunner();
            FfmpegRunner.Result res = await runner.RunAsync(ffmpeg, args, TimeSpan.FromSeconds(45), cancellationToken: ct)
                .ConfigureAwait(false);
            if (!res.Success || !File.Exists(tempFile))
                return Array.Empty<float>();

            long fileBytes = new FileInfo(tempFile).Length;
            int sampleCount = (int)Math.Min(int.MaxValue / 4, fileBytes / 4);
            if (sampleCount == 0) return Array.Empty<float>();

            float[] samples = new float[sampleCount];
            using var fs = new FileStream(tempFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            int totalRead = 0;
            int bytesNeeded = sampleCount * 4;
            while (totalRead < bytesNeeded)
            {
                ct.ThrowIfCancellationRequested();
                int read = fs.Read(MemoryMarshal.Cast<float, byte>(samples.AsSpan()).Slice(totalRead, bytesNeeded - totalRead));
                if (read <= 0) break;
                totalRead += read;
            }
            return totalRead == bytesNeeded ? samples : samples[..(totalRead / 4)];
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { /* ignore */ }
        }
    }

    private static BitmapSource LoadFrozenPng(string path)
    {
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.UriSource = new Uri(path, UriKind.Absolute);
        bi.EndInit();
        bi.Freeze();
        if (bi.Format == PixelFormats.Bgra32)
            return bi;

        var conv = new FormatConvertedBitmap(bi, PixelFormats.Bgra32, null, 0);
        conv.Freeze();
        return conv;
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { /* ignore */ }
    }
}
