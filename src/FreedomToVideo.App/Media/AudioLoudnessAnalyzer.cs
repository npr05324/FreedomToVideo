using System.Diagnostics;
using FreedomToVideo.Services;

namespace FreedomToVideo.Media;

/// <summary>A sudden loud sound (impact, crash, horn) found in the audio track.</summary>
public sealed class LoudAudioEvent
{
    /// <summary>Where the sound starts rising above its surroundings.</summary>
    public long OnsetMs { get; init; }
    /// <summary>Loudest point of the event.</summary>
    public long PeakMs { get; init; }
    /// <summary>Peak RMS level in dBFS.</summary>
    public double PeakDb { get; init; }
    /// <summary>How far the peak rises above the local background level, in dB.</summary>
    public double RiseDb { get; init; }
    /// <summary>Strong events (large jump above the background) are likely impacts.</summary>
    public bool IsStrong => RiseDb >= AudioLoudnessAnalyzer.StrongRiseDb;
    /// <summary>"mm:ss.f" (or "h:mm:ss.f") of the loudest point, for lists and tooltips.</summary>
    public string TimeText => FormatClock(PeakMs);
    public string RiseText => "+" + RiseDb.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " dB";

    public static string FormatClock(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1
            ? t.ToString(@"h\:mm\:ss\.f", System.Globalization.CultureInfo.InvariantCulture)
            : t.ToString(@"mm\:ss\.f", System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>Per-window loudness of the first audio track plus detected loud events.</summary>
public sealed class AudioLoudnessProfile
{
    public static readonly AudioLoudnessProfile NoAudio = new() { HasAudio = false };

    public bool HasAudio { get; init; } = true;
    public int WindowMs { get; init; }
    /// <summary>RMS level per window in dBFS, clamped to [FloorDb, 0].</summary>
    public float[] LevelsDb { get; init; } = Array.Empty<float>();
    public IReadOnlyList<LoudAudioEvent> Events { get; init; } = Array.Empty<LoudAudioEvent>();
    /// <summary>Typical background level (median) — used as the bottom of the graph.</summary>
    public double BackgroundDb { get; init; } = AudioLoudnessAnalyzer.FloorDb;
    /// <summary>Loudest window in the file — used as the top of the graph.</summary>
    public double MaxDb { get; init; }
    public long DurationMs => (long)LevelsDb.Length * WindowMs;
}

/// <summary>
/// Decodes the first audio stream with the bundled ffmpeg (mono, 8 kHz PCM) and measures the
/// loudness per 50 ms window. A loud event is a window that rises well above both the local
/// background (median of the surrounding ±5 s) and the overall noise level of the file.
/// </summary>
public static class AudioLoudnessAnalyzer
{
    public const int SampleRate = 8000;
    public const int WindowMs = 50;
    public const float FloorDb = -70f;
    public const double MinRiseDb = 12;
    public const double StrongRiseDb = 20;
    public const double MinEventDb = -38;
    public const int MaxEvents = 40;
    private const int MergeGapMs = 1500;
    private const int BackgroundRadiusMs = 5000;

    public static async Task<AudioLoudnessProfile> AnalyzeAsync(string mediaPath, CancellationToken cancellationToken = default)
    {
        string ffmpeg = AppPaths.FindFfmpeg() ?? AppPaths.FfmpegExe;
        if (!File.Exists(ffmpeg)) throw new FileNotFoundException("ffmpeg.exe not found", ffmpeg);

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
                     "-i", mediaPath,
                     "-map", "0:a:0?", "-vn", "-sn", "-dn",
                     "-ac", "1", "-ar", SampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     "-f", "s16le", "pipe:1"
                 })
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        if (!process.Start()) throw new InvalidOperationException("Failed to start ffmpeg");
        using CancellationTokenRegistration reg = cancellationToken.Register(() => FfmpegRunner.KillTree(process));

        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        int samplesPerWindow = SampleRate * WindowMs / 1000;
        var levels = new List<float>(capacity: 1 << 14);
        Stream stdout = process.StandardOutput.BaseStream;
        byte[] buffer = new byte[64 * 1024];
        int carry = 0;           // pending odd byte
        byte carryByte = 0;
        double sumSquares = 0;
        int count = 0;

        while (true)
        {
            int read = await stdout.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read <= 0) break;
            int i = 0;
            if (carry == 1)
            {
                short s = (short)(carryByte | (buffer[0] << 8));
                Accumulate(s);
                i = 1;
                carry = 0;
            }
            for (; i + 1 < read; i += 2)
                Accumulate((short)(buffer[i] | (buffer[i + 1] << 8)));
            if (i < read)
            {
                carryByte = buffer[i];
                carry = 1;
            }
        }
        if (count > samplesPerWindow / 2) levels.Add(ToDb(sumSquares / count));

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        // "-map 0:a:0?" on a file without audio leaves ffmpeg with no output stream at all.
        if (levels.Count == 0 && stderr.Contains("does not contain any stream", StringComparison.OrdinalIgnoreCase))
            return AudioLoudnessProfile.NoAudio;
        if (process.ExitCode != 0 && levels.Count == 0)
            throw new InvalidOperationException("Audio decode failed: " + stderr.Trim());
        if (levels.Count == 0) return AudioLoudnessProfile.NoAudio;

        float[] levelArray = levels.ToArray();
        double[] sorted = levelArray.Select(v => (double)v).ToArray();
        Array.Sort(sorted);
        return new AudioLoudnessProfile
        {
            WindowMs = WindowMs,
            LevelsDb = levelArray,
            BackgroundDb = sorted[sorted.Length / 2],
            MaxDb = sorted[^1],
            Events = DetectEvents(levelArray, WindowMs)
        };

        void Accumulate(short sample)
        {
            double v = sample / 32768.0;
            sumSquares += v * v;
            if (++count == samplesPerWindow)
            {
                levels.Add(ToDb(sumSquares / count));
                sumSquares = 0;
                count = 0;
            }
        }
    }

    private static float ToDb(double meanSquare)
    {
        if (meanSquare <= 1e-12) return FloorDb;
        return (float)Math.Clamp(10 * Math.Log10(meanSquare), FloorDb, 0);
    }

    /// <summary>Finds windows that jump above the local background and groups them into events.</summary>
    public static IReadOnlyList<LoudAudioEvent> DetectEvents(float[] levelsDb, int windowMs)
    {
        int n = levelsDb.Length;
        if (n == 0) return Array.Empty<LoudAudioEvent>();

        // Local background: median of 1 s blocks, then median of the blocks within ±5 s.
        int perBlock = Math.Max(1, 1000 / windowMs);
        int blockCount = (n + perBlock - 1) / perBlock;
        var blockMedian = new double[blockCount];
        for (int b = 0; b < blockCount; b++)
        {
            int start = b * perBlock;
            int len = Math.Min(perBlock, n - start);
            blockMedian[b] = Median(levelsDb.AsSpan(start, len).ToArray().Select(v => (double)v).ToArray());
        }
        int radius = BackgroundRadiusMs / 1000;
        var background = new double[blockCount];
        for (int b = 0; b < blockCount; b++)
        {
            int lo = Math.Max(0, b - radius);
            int hi = Math.Min(blockCount - 1, b + radius);
            background[b] = Median(blockMedian[lo..(hi + 1)]);
        }

        // Overall noise level of the file: events must also clear it, so a quiet scene with a
        // single cough in silence does not outrank real impacts in a noisy drive.
        double fileNoise = Percentile(levelsDb.Select(v => (double)v).ToArray(), 0.5);
        double absoluteFloor = Math.Max(MinEventDb, fileNoise + 6);

        var events = new List<LoudAudioEvent>();
        int idx = 0;
        while (idx < n)
        {
            double bg = background[idx / perBlock];
            double rise = levelsDb[idx] - bg;
            if (rise < MinRiseDb || levelsDb[idx] < absoluteFloor)
            {
                idx++;
                continue;
            }

            int onset = idx;
            int peak = idx;
            double peakRise = rise;
            int lastHot = idx;
            int gapWindows = MergeGapMs / windowMs;
            int j = idx + 1;
            while (j < n && j - lastHot <= gapWindows)
            {
                double r = levelsDb[j] - background[j / perBlock];
                if (r >= MinRiseDb && levelsDb[j] >= absoluteFloor)
                {
                    lastHot = j;
                    if (levelsDb[j] > levelsDb[peak])
                    {
                        peak = j;
                        peakRise = r;
                    }
                }
                j++;
            }

            // Walk the onset back to where the level began climbing (max 1 s).
            int earliest = Math.Max(0, onset - perBlock);
            while (onset > earliest && levelsDb[onset - 1] < levelsDb[onset] - 1.5) onset--;

            events.Add(new LoudAudioEvent
            {
                OnsetMs = (long)onset * windowMs,
                PeakMs = (long)peak * windowMs,
                PeakDb = levelsDb[peak],
                RiseDb = Math.Round(peakRise, 1)
            });
            idx = lastHot + 1;
        }

        return events
            .OrderByDescending(e => e.RiseDb)
            .Take(MaxEvents)
            .OrderBy(e => e.OnsetMs)
            .ToArray();
    }

    private static double Median(double[] values)
    {
        if (values.Length == 0) return FloorDb;
        double[] copy = (double[])values.Clone();
        Array.Sort(copy);
        int mid = copy.Length / 2;
        return copy.Length % 2 == 1 ? copy[mid] : (copy[mid - 1] + copy[mid]) / 2;
    }

    private static double Percentile(double[] values, double p)
    {
        if (values.Length == 0) return FloorDb;
        Array.Sort(values);
        int k = (int)Math.Clamp(Math.Round(p * (values.Length - 1)), 0, values.Length - 1);
        return values[k];
    }
}
