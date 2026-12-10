using System.Globalization;
using System.IO;
using System.Text;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.Media;

/// <summary>
/// Stage 0: proprietary dashcam / CCTV format processor.
///
/// Detection is based on the extension and the first 32 magic bytes. Raw elementary
/// streams and Dahua DHAV files are fast-remuxed with stream copy; TAT/JDR and severely
/// damaged files are carved at the NAL-unit level and then remuxed. The original file is
/// always opened read-only and is never written to.
/// </summary>
public sealed class ProprietaryFormatProcessor
{
    private readonly FfmpegRunner _runner = new();
    private readonly NalUnitCarver _carver = new();

    private static readonly HashSet<string> StandardExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".avi", ".mkv", ".mov", ".wmv", ".asf", ".ts", ".tp", ".flv", ".webm",
        ".mpg", ".mpeg", ".vob", ".3gp", ".3g2", ".ogv", ".mts", ".m2ts", ".mxf", ".dv"
    };

    private static readonly HashSet<string> ProprietaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tat", ".jdr", ".dav", ".sdv", ".drv", ".sec", ".bvf", ".264", ".h264", ".h265", ".hevc", ".265"
    };

    public static IReadOnlyCollection<string> SupportedExtensions
    {
        get
        {
            var all = new HashSet<string>(StandardExtensions, StringComparer.OrdinalIgnoreCase);
            all.UnionWith(ProprietaryExtensions);
            return all;
        }
    }

    public static string BuildOpenFileFilter()
    {
        var patterns = SupportedExtensions.OrderBy(x => x).Select(e => "*" + e).ToArray();
        return string.Join(";", patterns);
    }

    public Task<FormatProbeResult> ProbeAsync(string filePath, CancellationToken cancellationToken = default)
        => Task.Run(() => ProbeCore(filePath, cancellationToken), cancellationToken);

    private static FormatProbeResult ProbeCore(string filePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AppLog.Info("Probe: enter");
        string extension = Path.GetExtension(filePath);
        AppLog.Info("Probe: ext=" + extension);
        byte[] header = new byte[384];
        int read;

        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 384,
                FileOptions.SequentialScan);
            AppLog.Info("Probe: opened");
            read = stream.Read(header, 0, header.Length);
            AppLog.Info("Probe: read " + read);
        }
        catch (Exception ex)
        {
            AppLog.Error("Probe: file read failed", ex);
            throw;
        }

        int hexLen = Math.Min(32, Math.Max(0, read));
        string magicHex = Convert.ToHexString(header, 0, hexLen).Chunk(2).Select(c => new string(c.ToArray()))
            .Aggregate(new StringBuilder(), (sb, s) => sb.Append(s).Append(' ')).ToString().Trim();

        bool isStandard = StandardExtensions.Contains(extension);
        bool isProprietary = ProprietaryExtensions.Contains(extension);
        bool isRaw = IsRawElementary(extension, header, read);
        bool isKnownContainer = IsKnownContainer(header, read);
        string demuxer = SuggestedDemuxer(extension, header, read);
        bool requires = isProprietary || isRaw || (!isStandard && !isKnownContainer && extension.Length > 0);
        AppLog.Info($"Probe: standard={isStandard} proprietary={isProprietary} raw={isRaw} " +
                    $"container={isKnownContainer} requires={requires} demuxer={(string.IsNullOrEmpty(demuxer) ? "-" : demuxer)}");

        return new FormatProbeResult
        {
            FilePath = filePath,
            Extension = extension,
            MagicHex = magicHex,
            IsSupported = isStandard || isProprietary || isKnownContainer || isRaw,
            RequiresPreprocessing = requires,
            IsRawElementaryStream = isRaw,
            IsProprietaryContainer = isProprietary,
            SuggestedDemuxer = demuxer,
            Description = Describe(extension, header, read)
        };
    }

    /// <summary>
    /// Converts a proprietary/raw/damaged file into a temporary standard MP4. Returns a failed
    /// result instead of throwing for media-level failures so the router can try the VLC engine.
    /// </summary>
    public async Task<ProcessingResult> ProcessAsync(
        string inputPath,
        IProgress<ProcessingProgress>? progress = null,
        long durationMs = 0,
        CancellationToken cancellationToken = default)
    {
        FormatProbeResult probe = await ProbeAsync(inputPath, cancellationToken).ConfigureAwait(false);
        string workDir = Path.Combine(
            AppPaths.CacheDirectory,
            $"{Sanitize(Path.GetFileNameWithoutExtension(inputPath))}_{FileHashService.QuickFingerprint(inputPath)}_{DateTime.Now:HHmmss}");
        Directory.CreateDirectory(workDir);

        string output = Path.Combine(workDir, "standard.mp4");
        progress?.Report(new ProcessingProgress { Percent = 2, StatusKey = "L.FormatProbing", Detail = probe.Description });

        try
        {
            bool carved = false;
            NalCarvingResult? carving = null;

            if (probe.IsProprietaryContainer || probe.IsRawElementaryStream || !probe.IsSupported)
            {
                progress?.Report(new ProcessingProgress { Percent = 5, StatusKey = "L.Carving", Detail = LanguageManager.Pick("영상 데이터 조각(NAL) 찾는 중…", "Scanning video data units (NAL)…") });
                carving = await _carver.CarveAsync(inputPath, workDir, progress, cancellationToken).ConfigureAwait(false);
                carved = carving.Success;
            }

            if (carved && carving is not null)
            {
                progress?.Report(new ProcessingProgress { Percent = 50, StatusKey = "L.Remuxing", Detail = LanguageManager.Pick("찾은 영상 데이터를 파일로 묶는 중…", "Packing the recovered streams…") });
                bool muxed = await MuxChannelsAsync(carving, output, durationMs, progress, cancellationToken).ConfigureAwait(false);
                if (muxed)
                {
                    return new ProcessingResult
                    {
                        OutputPath = output,
                        Success = true,
                        UsedCarving = true,
                        ExtractedChannels = carving.ChannelFiles.Count,
                        Message = $"Carved {carving.NalUnits:N0} NAL units ({carving.IdrFrames:N0} IDR) into {carving.ChannelFiles.Count} channel(s)."
                    };
                }
            }

            // Direct remux path (DHAV, raw Annex-B, or a file where carving was not necessary).
            string? demuxer = probe.SuggestedDemuxer;
            if (!string.IsNullOrEmpty(demuxer) || probe.IsSupported)
            {
                progress?.Report(new ProcessingProgress { Percent = 55, StatusKey = "L.Remuxing", Detail = LanguageManager.Pick("화질 손실 없이 MP4로 옮기는 중…", "Copying streams into MP4 without quality loss…") });
                var remux = await RemuxAsync(inputPath, output, demuxer, durationMs, ignoreErrors: true, progress, cancellationToken)
                    .ConfigureAwait(false);
                if (remux.Success)
                {
                    return new ProcessingResult
                    {
                        OutputPath = output,
                        Success = true,
                        UsedRemux = true,
                        ExtractedChannels = carving?.ChannelFiles.Count ?? 0,
                        Message = "Lossless stream copy completed."
                    };
                }

                TryDeleteDirectory(workDir);
                return new ProcessingResult
                {
                    OutputPath = output,
                    Success = false,
                    UsedCarving = carved,
                    UsedRemux = true,
                    Message = remux.Message
                };
            }

            TryDeleteDirectory(workDir);
            return new ProcessingResult
            {
                OutputPath = output,
                Success = false,
                Message = "No usable demuxer or video stream was found. Try the VLC compatibility engine."
            };
        }
        catch
        {
            TryDeleteDirectory(workDir);
            throw;
        }
    }

    /// <summary>Lossless remux with optional forced demuxer. Used both for preprocessing and "save as MP4".</summary>
    public async Task<FfmpegRunner.Result> RemuxAsync(
        string inputPath,
        string outputPath,
        string? forcedDemuxer,
        long durationMs = 0,
        bool ignoreErrors = true,
        IProgress<ProcessingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string? ffmpeg = AppPaths.FindFfmpeg();
        if (ffmpeg is null)
            return new FfmpegRunner.Result { ExitCode = -1, StandardError = "ffmpeg.exe not found" };

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? AppPaths.CacheDirectory);

        var args = new List<string> { "-hide_banner", "-y", "-nostdin" };
        if (ignoreErrors)
        {
            args.Add("-fflags");
            args.Add("+genpts+discardcorrupt");
            args.Add("-err_detect");
            args.Add("ignore_err");
        }
        if (!string.IsNullOrWhiteSpace(forcedDemuxer))
        {
            args.Add("-f");
            args.Add(forcedDemuxer);
        }

        AppPaths.EnsureNotOverwritingSource(outputPath, inputPath);
        args.AddRange(new[]
        {
            "-protocol_whitelist", "file,pipe",
            "-i", AppPaths.ToSafeLocalFileInput(inputPath),
            "-map", "0:v?",
            "-map", "0:a?",
            "-c", "copy",
            "-avoid_negative_ts", "make_zero",
            "-max_interleave_delta", "0",
            "-movflags", "+faststart",
            "-progress", "pipe:1",
            "-nostats",
            outputPath
        });

        var result = await _runner.RunAsync(ffmpeg, args, TimeSpan.FromMinutes(30), progress, durationMs, cancellationToken)
            .ConfigureAwait(false);

        if (result.ExitCode != 0 && File.Exists(outputPath))
        {
            try { File.Delete(outputPath); } catch { /* best effort */ }
        }
        return result;
    }

    public async Task<ProcessingResult> ConvertToStandardAsync(
        string inputPath,
        string destinationPath,
        long durationMs = 0,
        IProgress<ProcessingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        FormatProbeResult probe = await ProbeAsync(inputPath, cancellationToken).ConfigureAwait(false);
        progress?.Report(new ProcessingProgress { Percent = 5, StatusKey = "L.Remuxing", Detail = LanguageManager.Pick("무손실 MP4 준비 중…", "Preparing a lossless MP4…") });

        if (probe.RequiresPreprocessing && !probe.IsRawElementaryStream && probe.SuggestedDemuxer.Length == 0)
        {
            ProcessingResult temp = await ProcessAsync(inputPath, progress, durationMs, cancellationToken).ConfigureAwait(false);
            if (!temp.Success) return temp;
            string? tempDir = Path.GetDirectoryName(temp.OutputPath);
            try
            {
                File.Copy(temp.OutputPath, destinationPath, overwrite: true);
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
            return new ProcessingResult
            {
                OutputPath = destinationPath,
                Success = true,
                UsedCarving = temp.UsedCarving,
                UsedRemux = true,
                ExtractedChannels = temp.ExtractedChannels,
                Message = temp.Message
            };
        }

        var remux = await RemuxAsync(inputPath, destinationPath, probe.SuggestedDemuxer, durationMs,
            ignoreErrors: true, progress, cancellationToken).ConfigureAwait(false);

        return new ProcessingResult
        {
            OutputPath = destinationPath,
            Success = remux.ExitCode == 0 && File.Exists(destinationPath),
            UsedRemux = true,
            Message = remux.ExitCode == 0 ? "Lossless MP4 created." : remux.ErrorTail
        };
    }

    /// <summary>
    /// Exports a selected A-B range. Stream copy is attempted first (no quality loss);
    /// if the container/range cannot be copied, a high-quality H.264/AAC re-encode is used.
    /// </summary>
    public async Task<ProcessingResult> ExportSegmentAsync(
        string inputPath,
        string outputPath,
        long startMs,
        long endMs,
        IProgress<ProcessingProgress>? progress = null,
        CancellationToken cancellationToken = default,
        int? videoStreamOrdinal = null,
        ColorAdjustments? adjustments = null)
    {
        AppPaths.EnsureNotOverwritingSource(outputPath, inputPath);
        string? ffmpeg = AppPaths.FindFfmpeg();
        if (ffmpeg is null)
            return new ProcessingResult { Success = false, Message = "ffmpeg.exe not found" };

        long start = Math.Max(0, startMs);
        long end = Math.Max(start + 100, endMs);
        double startSeconds = start / 1000d;
        double lengthSeconds = (end - start) / 1000d;
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? AppPaths.CacheDirectory);
        string videoMap = videoStreamOrdinal is int ord && ord >= 0 ? $"0:v:{ord}" : "0:v?";

        var copyArgs = new List<string>
        {
            "-hide_banner", "-y", "-nostdin",
            "-protocol_whitelist", "file,pipe",
            "-ss", startSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", AppPaths.ToSafeLocalFileInput(inputPath),
            "-t", lengthSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-map", videoMap, "-map", "0:a?",
            "-c", "copy",
            "-avoid_negative_ts", "make_zero",
            "-movflags", "+faststart",
            "-progress", "pipe:1", "-nostats",
            outputPath
        };

        string filter = adjustments?.ToFfmpegFilter() ?? string.Empty;
        if (filter.Length == 0)
        {
            var copy = await _runner.RunAsync(ffmpeg, copyArgs, TimeSpan.FromMinutes(20), progress,
                (long)(lengthSeconds * 1000), cancellationToken, "L.SegmentExporting").ConfigureAwait(false);
            if (copy.ExitCode == 0 && File.Exists(outputPath))
            {
                return new ProcessingResult
                {
                    OutputPath = outputPath,
                    Success = true,
                    UsedRemux = true,
                    Message = "A-B segment exported with stream copy."
                };
            }
        }

        try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { /* ignore */ }

        // Fallback re-encode. Try NVIDIA NVENC, then Intel Quick Sync, then the
        // bundled GPL x264 encoder. This is the only place where GPU encoding is
        // relevant; playback already uses D3D11VA/DXVA2 hardware decoding.
        progress?.Report(new ProcessingProgress { Percent = 25, StatusKey = "L.SegmentEncoding", Detail = LanguageManager.Pick("구간 다시 인코딩 중…", "Re-encoding the segment…") });
        var encoders = new (string Name, string[] Options)[]
        {
            ("h264_nvenc", new[] { "-preset", "p4", "-rc", "vbr", "-cq", "19", "-b:v", "0" }),
            ("h264_qsv", new[] { "-preset", "veryfast", "-global_quality", "20" }),
            ("libx264", new[] { "-preset", "veryfast", "-crf", "18" })
        };

        string encodeVideoMap = videoStreamOrdinal is int encodeOrd && encodeOrd >= 0 ? $"0:v:{encodeOrd}" : "0:v:0";
        string lastError = string.Empty;
        foreach ((string encoder, string[] options) in encoders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { /* ignore */ }

            var encodeArgs = new List<string>
            {
                "-hide_banner", "-y", "-nostdin",
                "-protocol_whitelist", "file,pipe",
                "-ss", startSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", AppPaths.ToSafeLocalFileInput(inputPath),
                "-t", lengthSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                "-map", encodeVideoMap, "-map", "0:a?",
                "-c:v", encoder
            };
            encodeArgs.AddRange(options);
            if (filter.Length > 0)
                encodeArgs.AddRange(new[] { "-vf", filter + ",pad=ceil(iw/2)*2:ceil(ih/2)*2" });
            encodeArgs.AddRange(new[]
            {
                "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "192k",
                "-movflags", "+faststart",
                "-progress", "pipe:1", "-nostats",
                outputPath
            });

            var encoded = await _runner.RunAsync(ffmpeg, encodeArgs, TimeSpan.FromMinutes(30), progress,
                (long)(lengthSeconds * 1000), cancellationToken, "L.SegmentEncoding").ConfigureAwait(false);
            if (encoded.ExitCode == 0 && File.Exists(outputPath))
            {
                AppLog.Info($"Segment encoded with {encoder}");
                return new ProcessingResult
                {
                    OutputPath = outputPath,
                    Success = true,
                    UsedRemux = false,
                    Message = $"A-B segment re-encoded with {encoder}."
                };
            }
            lastError = encoded.ErrorTail;
            AppLog.Warn($"{encoder} segment encode failed: {lastError}");
        }

        return new ProcessingResult
        {
            OutputPath = outputPath,
            Success = false,
            UsedRemux = false,
            Message = lastError
        };
    }

    public Task<FileHashes> ComputeHashesAsync(string path, IProgress<double>? progress, CancellationToken ct)
        => FileHashService.ComputeAsync(path, progress, ct);

    private async Task<bool> MuxChannelsAsync(
        NalCarvingResult carving,
        string outputPath,
        long durationMs,
        IProgress<ProcessingProgress>? progress,
        CancellationToken cancellationToken)
    {
        string? ffmpeg = AppPaths.FindFfmpeg();
        if (ffmpeg is null || carving.ChannelFiles.Count == 0) return false;

        var args = new List<string> { "-hide_banner", "-y", "-nostdin", "-fflags", "+genpts" };
        string format = carving.IsHevc ? "hevc" : "h264";
        foreach (string channel in carving.ChannelFiles)
        {
            args.Add("-protocol_whitelist");
            args.Add("file,pipe");
            args.Add("-f");
            args.Add(format);
            args.Add("-i");
            args.Add(AppPaths.ToSafeLocalFileInput(channel));
        }

        for (int i = 0; i < carving.ChannelFiles.Count; i++)
        {
            args.Add("-map");
            args.Add($"{i}:v:0");
        }
        args.AddRange(new[]
        {
            "-c", "copy",
            "-movflags", "+faststart",
            "-avoid_negative_ts", "make_zero",
            "-progress", "pipe:1",
            "-nostats",
            outputPath
        });

        var result = await _runner.RunAsync(ffmpeg, args, TimeSpan.FromMinutes(20), progress, durationMs, cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode == 0) return true;

        // Fallback: mux each channel independently and use the first successful one.
        foreach (string channel in carving.ChannelFiles)
        {
            var single = await RemuxAsync(channel, outputPath, format, durationMs, true, progress, cancellationToken)
                .ConfigureAwait(false);
            if (single.ExitCode == 0) return true;
        }

        AppLog.Warn("Channel mux failed: " + result.ErrorTail);
        return false;
    }

    private static bool IsRawElementary(string extension, byte[] header, int read)
    {
        string ext = extension.ToLowerInvariant();
        if (ext is ".264" or ".h264" or ".h265" or ".hevc" or ".265") return true;

        // A valid MP4/MOV/MKV/AVI must never be treated as raw Annex-B just because
        // its binary header happens to contain a 00 00 01 byte sequence. This false
        // positive used to send ordinary MP4 files through the slow/fragile raw-H264
        // preprocessing path and made timeline seeking appear broken.
        if (IsKnownContainer(header, read)) return false;
        return DetectAnnexBCodec(header, read) is not null;
    }

    private static string? DetectAnnexBCodec(byte[] header, int read)
    {
        if (read < 5) return null;
        for (int i = 0; i + 4 < read; i++)
        {
            if (header[i] == 0 && header[i + 1] == 0 && header[i + 2] == 1)
            {
                byte nalHeader = header[i + 3];
                int h264Type = nalHeader & 0x1F;
                int hevcType = (nalHeader >> 1) & 0x3F;
                if ((nalHeader & 0x80) == 0 && hevcType is 32 or 33 or 34 && i + 4 < read && (header[i + 4] & 0x07) != 0)
                    return "hevc";
                if (h264Type is 1 or 5 or 7 or 8 or 9)
                    return "h264";
            }
        }
        return null;
    }

    private static bool IsKnownContainer(byte[] header, int read)
    {
        if (read >= 12 && header[4] == 'f' && header[5] == 't' && header[6] == 'y' && header[7] == 'p') return true;
        if (read >= 12 && header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F') return true;
        if (read >= 4 && header[0] == 0x1A && header[1] == 0x45 && header[2] == 0xDF && header[3] == 0xA3) return true;
        if (read >= 4 && header[0] == 0x30 && header[1] == 0x26 && header[2] == 0xB2 && header[3] == 0x75) return true;
        if (read >= 4 && header[0] == 'F' && header[1] == 'L' && header[2] == 'V') return true;
        if (read >= 189 && header[0] == 0x47 && (header[188] == 0x47 || (read >= 193 && header[192] == 0x47))) return true;
        if (read >= 4 && header[0] == 0 && header[1] == 0 && header[2] == 1 && header[3] is 0xBA or 0xB3) return true;
        return false;
    }

    private static string SuggestedDemuxer(string extension, byte[] header, int read)
    {
        return extension.ToLowerInvariant() switch
        {
            ".dav" => "dhav",
            ".264" or ".h264" => "h264",
            ".h265" or ".hevc" or ".265" => "hevc",
            ".ts" or ".tp" or ".m2ts" or ".mts" => "mpegts",
            ".mpg" or ".mpeg" or ".vob" => "mpeg",
            ".flv" => "flv",
            ".webm" or ".mkv" => "matroska",
            ".asf" or ".wmv" => "asf",
            ".mxf" => "mxf",
            ".dv" => "dv",
            _ => IsKnownContainer(header, read) ? string.Empty : (DetectAnnexBCodec(header, read) ?? string.Empty)
        };
    }

    private static string Describe(string extension, byte[] header, int read)
    {
        if (read >= 4 && header[0] == 'D' && header[1] == 'H' && header[2] == 'A' && header[3] == 'V')
            return "Dahua DHAV container";
        if (read >= 4 && header[0] == 0x1A && header[1] == 0x45 && header[2] == 0xDF && header[3] == 0xA3)
            return "Matroska / WebM";
        if (read >= 12 && header[4] == 'f' && header[5] == 't' && header[6] == 'y' && header[7] == 'p')
            return "ISO Base Media (MP4/MOV)";
        if (read >= 4 && header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F')
            return "RIFF (AVI)";
        if (DetectAnnexBCodec(header, read) is string codec)
            return $"Raw Annex-B {codec.ToUpperInvariant()} elementary stream";
        return string.IsNullOrEmpty(extension) ? "Unknown binary stream" : $"Extension {extension}";
    }

    private static void TryDeleteDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch { /* best effort */ }
    }

    private static string Sanitize(string value)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            value = value.Replace(c, '_');
        return value.Length > 60 ? value[..60] : value;
    }
}
