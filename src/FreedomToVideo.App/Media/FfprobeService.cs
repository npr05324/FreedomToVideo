using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.Media;

/// <summary>
/// FFprobe based analyser. FFprobe is shipped with the application and is also the
/// fallback when MediaInfoLib is unavailable. No network access is performed.
/// </summary>
public sealed class FfprobeService
{
    private readonly FfmpegRunner _runner = new();

    public async Task<MediaMetadata> AnalyzeAsync(string filePath, CancellationToken cancellationToken = default)
    {
        AppLog.Info("Ffprobe: analyze " + filePath);
        var metadata = MediaMetadata.FromFile(filePath);
        string? ffprobe = AppPaths.FindFfprobe();
        AppLog.Info("Ffprobe: exe=" + (ffprobe ?? "<none>"));
        if (ffprobe is null)
        {
            metadata.ProbeError = "ffprobe.exe not found";
            return metadata;
        }

        string safeInput = AppPaths.ToSafeLocalFileInput(filePath);
        var args = new[]
        {
            "-v", "error",
            "-protocol_whitelist", "file,pipe",
            "-print_format", "json",
            "-show_format",
            "-show_streams",
            "-show_chapters",
            safeInput
        };

        try
        {
            AppLog.Info("Ffprobe: running process");
            var result = await _runner.RunAsync(ffprobe, args, TimeSpan.FromSeconds(20), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            AppLog.Info($"Ffprobe: exit={result.ExitCode} len={result.StandardOutput.Length}");
            if (result.ExitCode != 0)
            {
                metadata.ProbeError = result.ErrorTail;
                return metadata;
            }

            metadata.RawFfprobe = result.StandardOutput;
            ParseJson(metadata, result.StandardOutput);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            metadata.ProbeError = "FFprobe timed out";
            AppLog.Warn("FFprobe timed out after 20s");
        }
        catch (OperationCanceledException)
        {
            metadata.ProbeError = "FFprobe timed out";
            AppLog.Warn("FFprobe timed out after 20s");
        }
        catch (Exception ex)
        {
            metadata.ProbeError = ex.Message;
            AppLog.Warn("FFprobe failed: " + ex.Message);
        }

        AppLog.Info("Ffprobe: enriching with MediaInfo");
        try
        {
            MediaInfoEnrichment? enrichment = await Task.Run(() => ReadMediaInfoSnapshot(filePath), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                .ConfigureAwait(false);
            if (enrichment is not null)
            {
                metadata.MediaInfoText = enrichment.Text;
                if (string.IsNullOrWhiteSpace(metadata.ContainerFormat))
                    metadata.ContainerFormat = enrichment.ContainerFormat;
                if (metadata.DurationMs <= 0 && enrichment.DurationMs > 0)
                    metadata.DurationMs = enrichment.DurationMs;
                if (metadata.Bitrate <= 0 && enrichment.Bitrate > 0)
                    metadata.Bitrate = enrichment.Bitrate;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            AppLog.Warn("MediaInfo analysis timed out after 10s");
        }
        catch (Exception ex)
        {
            AppLog.Warn("MediaInfo enrichment failed: " + ex.Message);
        }
        AppLog.Info("Ffprobe: done");
        return metadata;
    }

    private static void ParseJson(MediaMetadata metadata, string json)
    {
        using var doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        if (root.TryGetProperty("format", out JsonElement format))
        {
            metadata.ContainerFormat = GetString(format, "format_name");
            metadata.ContainerLongName = GetString(format, "format_long_name");
            metadata.DurationMs = ParseDurationMs(GetString(format, "duration"));
            metadata.Bitrate = ParseLong(GetString(format, "bit_rate"));
            if (format.TryGetProperty("tags", out JsonElement tags))
            {
                metadata.WritingApplication = FirstTag(tags, "encoder", "writing_application", "com.apple.quicktime.software");
                if (string.IsNullOrEmpty(metadata.WritingApplication))
                    metadata.WritingApplication = GetString(tags, "handler_name");
                metadata.ContainerCreationTime = FirstTag(tags, "creation_time", "com.apple.quicktime.creationdate");
            }
        }

        if (root.TryGetProperty("streams", out JsonElement streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement stream in streams.EnumerateArray())
            {
                string type = GetString(stream, "codec_type");
                int index = (int)ParseLong(GetString(stream, "index"));
                JsonElement tags = stream.TryGetProperty("tags", out JsonElement t) ? t : default;

                switch (type)
                {
                    case "video":
                        metadata.VideoStreams.Add(ParseVideo(stream, tags, index, metadata.DurationMs));
                        break;
                    case "audio":
                        metadata.AudioStreams.Add(ParseAudio(stream, tags, index));
                        break;
                    default:
                        if (type is "data" or "subtitle" or "attachment")
                        {
                            var data = ParseData(stream, tags, index);
                            if (data is not null) metadata.DataStreams.Add(data);
                        }
                        break;
                }
            }
        }

        if (metadata.VideoStreams.Count == 0 && metadata.DurationMs == 0 && string.IsNullOrEmpty(metadata.ProbeError))
            metadata.ProbeError = "No video stream found";
    }

    private static VideoStreamMetadata ParseVideo(JsonElement s, JsonElement tags, int index, long containerDurationMs)
    {
        double rFps = ParseRational(GetString(s, "r_frame_rate"));
        double avgFps = ParseRational(GetString(s, "avg_frame_rate"));
        double fps = avgFps > 0 ? avgFps : rFps;
        bool vfr = rFps > 0 && avgFps > 0 && Math.Abs(rFps - avgFps) / avgFps > 0.005;

        double durationSec = ParseDouble(GetString(s, "duration"));
        long durationMs = durationSec > 0 ? (long)(durationSec * 1000) : containerDurationMs;

        long frames = ParseLong(GetString(s, "nb_frames"));
        bool estimated = frames <= 0;
        if (frames <= 0 && fps > 0 && durationMs > 0)
            frames = (long)Math.Round(durationMs / 1000d * fps);

        int rotation = 0;
        if (s.TryGetProperty("side_data_list", out JsonElement side) && side.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in side.EnumerateArray())
            {
                if (item.TryGetProperty("rotation", out JsonElement rot) && rot.TryGetInt32(out int r))
                {
                    rotation = r;
                    break;
                }
            }
        }
        if (rotation == 0)
        {
            string rotate = GetString(tags, "rotate");
            if (int.TryParse(rotate, out int r2)) rotation = r2;
        }

        string title = GetString(tags, "title");
        if (string.IsNullOrWhiteSpace(title)) title = GetString(tags, "handler_name");

        return new VideoStreamMetadata
        {
            Index = index,
            Codec = GetString(s, "codec_name"),
            CodecLongName = GetString(s, "codec_long_name"),
            Profile = GetString(s, "profile"),
            Level = int.TryParse(GetString(s, "level"), out int lvl) ? lvl : null,
            Width = (int)ParseLong(GetString(s, "width")),
            Height = (int)ParseLong(GetString(s, "height")),
            AspectRatio = GetString(s, "display_aspect_ratio"),
            Fps = fps,
            AverageFps = avgFps,
            DurationMs = durationMs,
            IsVariableFrameRate = vfr,
            Bitrate = ParseLong(GetString(s, "bit_rate")),
            TotalFrames = frames,
            TotalFramesEstimated = estimated,
            ColorSpace = GetString(s, "color_space"),
            ColorRange = GetString(s, "color_range"),
            ColorTransfer = GetString(s, "color_transfer"),
            PixelFormat = GetString(s, "pix_fmt"),
            Rotation = rotation,
            Language = GetString(tags, "language"),
            Title = title,
            IsDefault = IsDefault(s)
        };
    }

    private static AudioStreamMetadata ParseAudio(JsonElement s, JsonElement tags, int index)
    {
        return new AudioStreamMetadata
        {
            Index = index,
            Codec = GetString(s, "codec_name"),
            Profile = GetString(s, "profile"),
            SampleRate = (int)ParseLong(GetString(s, "sample_rate")),
            Channels = (int)ParseLong(GetString(s, "channels")),
            ChannelLayout = GetString(s, "channel_layout"),
            Bitrate = ParseLong(GetString(s, "bit_rate")),
            Language = GetString(tags, "language"),
            Title = GetString(tags, "title"),
            IsDefault = IsDefault(s)
        };
    }

    private static DataStreamMetadata? ParseData(JsonElement s, JsonElement tags, int index)
    {
        string codec = GetString(s, "codec_name");
        string tag = GetString(s, "codec_tag_string");
        string title = GetString(tags, "title");
        string handler = GetString(tags, "handler_name");
        string language = GetString(tags, "language");
        string haystack = $"{codec} {tag} {title} {handler} {language}".ToLowerInvariant();

        bool gps = haystack.Contains("gps") || haystack.Contains("gpmd") || haystack.Contains("location");
        bool gsensor = haystack.Contains("gsen") || haystack.Contains("gsensor") || haystack.Contains("accel")
                       || haystack.Contains("g-sensor") || haystack.Contains("gyro");

        if (string.IsNullOrWhiteSpace(codec) && string.IsNullOrWhiteSpace(tag) && !gps && !gsensor) return null;

        return new DataStreamMetadata
        {
            Index = index,
            Codec = string.IsNullOrWhiteSpace(codec) ? "data" : codec,
            CodecTag = tag,
            Language = language,
            Title = string.IsNullOrWhiteSpace(title) ? handler : title,
            IsGps = gps,
            IsGSensor = gsensor
        };
    }

    private static bool IsDefault(JsonElement s)
    {
        return s.TryGetProperty("disposition", out JsonElement disp) &&
               disp.TryGetProperty("default", out JsonElement def) &&
               def.TryGetInt32(out int value) && value == 1;
    }

    private sealed record MediaInfoEnrichment(string Text, string ContainerFormat, long DurationMs, long Bitrate);

    private static MediaInfoEnrichment? ReadMediaInfoSnapshot(string filePath)
    {
        if (!NativeBootstrap.MediaInfoAvailable) return null;

        try
        {
#pragma warning disable CS0618 // MediaInfoWrapper is retained for its synchronous one-shot analysis.
            var wrapper = new MediaInfo.MediaInfoWrapper(filePath);
#pragma warning restore CS0618
            if (!wrapper.Success) return null;
            return new MediaInfoEnrichment(
                wrapper.Text ?? string.Empty,
                wrapper.Format ?? string.Empty,
                wrapper.Duration > 0 ? wrapper.Duration : 0,
                wrapper.VideoRate > 0 ? wrapper.VideoRate : 0);
        }
        catch (Exception ex)
        {
            AppLog.Warn("MediaInfo analysis failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>Reads keyframe timestamps (seconds) for a video stream using packet flags.</summary>
    public async Task<IReadOnlyList<double>> ReadKeyframesAsync(
        string filePath,
        int videoOrdinal,
        CancellationToken cancellationToken = default)
    {
        string? ffprobe = AppPaths.FindFfprobe();
        if (ffprobe is null) return Array.Empty<double>();

        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-protocol_whitelist");
        psi.ArgumentList.Add("file,pipe");
        psi.ArgumentList.Add("-select_streams");
        psi.ArgumentList.Add($"v:{Math.Max(0, videoOrdinal)}");
        // Decode only keyframes. The old packet listing emitted every frame of a
        // multi-hour 4K file; this keeps large-file opening and I-frame indexing fast.
        psi.ArgumentList.Add("-skip_frame");
        psi.ArgumentList.Add("nokey");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("frame=best_effort_timestamp_time");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("csv=p=0");
        psi.ArgumentList.Add(AppPaths.ToSafeLocalFileInput(filePath));

        const int MaxKeyframeEntries = 20_000;
        var times = new List<double>();
        bool timedOut = false;
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        CancellationToken effectiveToken = linked.Token;

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
            DrainStandardError(process);
            using var reg = effectiveToken.Register(() => FfmpegRunner.KillTree(process));
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync(effectiveToken).ConfigureAwait(false)) is not null)
            {
                if (line.Length == 0) continue;
                string[] parts = line.Split(',');
                if (parts.Length == 0) continue;
                if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double pts) && pts >= 0)
                {
                    times.Add(pts);
                    if (times.Count >= MaxKeyframeEntries)
                    {
                        FfmpegRunner.KillTree(process);
                        break;
                    }
                }
            }
            if (times.Count < MaxKeyframeEntries)
                await process.WaitForExitAsync(effectiveToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            FfmpegRunner.KillTree(process);
            throw;
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            FfmpegRunner.KillTree(process);
            AppLog.Warn("Keyframe probe timed out after 15s; keeping partial index (" + times.Count + ")");
        }
        catch (Exception ex)
        {
            FfmpegRunner.KillTree(process);
            AppLog.Warn("Keyframe probe failed: " + ex.Message);
        }

        times.Sort();
        IReadOnlyList<double> result = times.Distinct().ToList();
        if (result.Count == 0 && !timedOut && !cancellationToken.IsCancellationRequested)
        {
            // Some damaged/CCTV elementary streams do not expose a decodable frame
            // list. Fall back to the packet flag index used by older builds.
            return await ReadKeyframesByPacketsAsync(filePath, videoOrdinal, cancellationToken)
                .ConfigureAwait(false);
        }
        return result;
    }

    private async Task<IReadOnlyList<double>> ReadKeyframesByPacketsAsync(
        string filePath,
        int videoOrdinal,
        CancellationToken cancellationToken)
    {
        string? ffprobe = AppPaths.FindFfprobe();
        if (ffprobe is null) return Array.Empty<double>();
        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-protocol_whitelist");
        psi.ArgumentList.Add("file,pipe");
        psi.ArgumentList.Add("-select_streams");
        psi.ArgumentList.Add($"v:{Math.Max(0, videoOrdinal)}");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("packet=pts_time,flags");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("csv=p=0");
        psi.ArgumentList.Add(AppPaths.ToSafeLocalFileInput(filePath));

        const int MaxPacketKeyframes = 20_000;
        var times = new List<double>();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        CancellationToken effectiveToken = linked.Token;

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
            DrainStandardError(process);
            using var reg = effectiveToken.Register(() => FfmpegRunner.KillTree(process));
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync(effectiveToken).ConfigureAwait(false)) is not null)
            {
                if (line.Length == 0) continue;
                string[] parts = line.Split(',');
                if (parts.Length < 2 || !parts[^1].Contains('K')) continue;
                if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double pts) && pts >= 0)
                {
                    times.Add(pts);
                    if (times.Count >= MaxPacketKeyframes)
                    {
                        FfmpegRunner.KillTree(process);
                        break;
                    }
                }
            }
            if (times.Count < MaxPacketKeyframes)
                await process.WaitForExitAsync(effectiveToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            FfmpegRunner.KillTree(process);
            throw;
        }
        catch (OperationCanceledException)
        {
            FfmpegRunner.KillTree(process);
            AppLog.Warn("Keyframe packet fallback timed out after 25s; keeping partial index (" + times.Count + ")");
        }
        catch (Exception ex)
        {
            FfmpegRunner.KillTree(process);
            AppLog.Warn("Keyframe packet fallback failed: " + ex.Message);
        }
        times.Sort();
        return times.Distinct().ToList();
    }

    /// <summary>
    /// stderr is redirected, so it has to be consumed. A damaged recording makes ffprobe
    /// print an error per broken packet; once the pipe buffer filled up ffprobe blocked on
    /// its next write and the keyframe scan never finished.
    /// </summary>
    private static void DrainStandardError(Process process)
    {
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginErrorReadLine();
    }

    private static string GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out JsonElement value)) return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.ToString(),
            _ => string.Empty
        };
    }

    private static string FirstTag(JsonElement tags, params string[] names)
    {
        foreach (string name in names)
        {
            string value = GetString(tags, name);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return string.Empty;
    }

    private static long ParseLong(string value)
        => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long result) ? result : 0;

    private static double ParseDouble(string value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) ? result : 0;

    private static long ParseDurationMs(string seconds)
        => double.TryParse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? (long)(value * 1000)
            : 0;

    private static double ParseRational(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        string[] parts = value.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) && den > 0)
            return num / den;
        return ParseDouble(value);
    }
}
