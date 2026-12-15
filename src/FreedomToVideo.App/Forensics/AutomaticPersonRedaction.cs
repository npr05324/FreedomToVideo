using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.AI;
using FreedomToVideo.Media;
using FreedomToVideo.Models;
using FreedomToVideo.Services;
using FreedomToVideo.Views;

namespace FreedomToVideo.Forensics;

public static class AutomaticPersonRedaction
{
    public enum Outcome { Saved, NoFaces }

    internal sealed record ReviewMask(Int32Rect Box, double StartSeconds, double EndSeconds);

    internal static async Task PublishReviewedAsync(string draft, string outputPath,
        IReadOnlyList<ReviewMask> masks, CancellationToken ct)
    {
        outputPath = Path.GetFullPath(outputPath);
        AppPaths.EnsureNotOverwritingSource(outputPath, draft);
        string temporaryPath = Path.Combine(Path.GetDirectoryName(outputPath)!, $".ftv-{Guid.NewGuid():N}.mp4");
        try
        {
            if (masks.Count == 0)
            {
                await using var source = File.OpenRead(draft);
                await using var destination = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 65536, useAsync: true);
                await source.CopyToAsync(destination, ct).ConfigureAwait(false);
            }
            else
            {
                string ffmpeg = AppPaths.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg is unavailable.");
                string filters = string.Join(',', masks.Select(m =>
                    $"drawbox=x={m.Box.X}:y={m.Box.Y}:w={m.Box.Width}:h={m.Box.Height}:color=black:t=fill:enable='between(t,{Num(m.StartSeconds)},{Num(m.EndSeconds)})'"));
                var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-n",
                    "-protocol_whitelist", "file,pipe", "-i", AppPaths.ToSafeLocalFileInput(draft),
                    "-map", "0:v:0", "-map", "0:a?", "-vf", filters };
                PrivacyRedactionService.AppendH264OutputArgs(args, temporaryPath);
                var result = await new FfmpegRunner().RunAsync(ffmpeg, args, cancellationToken: ct).ConfigureAwait(false);
                if (!result.Success) throw new IOException(result.Message);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporaryPath, outputPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    public static Task<Outcome> ExportAsync(IReadOnlyList<RedactedChannelSource> sources,
        long gridDurationMs, string outputPath, bool stripAudio,
        IProgress<double>? progress = null, CancellationToken ct = default, long startMs = 0, long? endMs = null, bool keepUndetectedDraft = false,
        RedactionBlurStrength blurStrength = RedactionBlurStrength.Standard)
        => ExportAsync(sources, gridDurationMs, outputPath, stripAudio, DetectFacesAsync, progress, ct, startMs, endMs, keepUndetectedDraft, blurStrength);

    internal static async Task<Outcome> ExportAsync(IReadOnlyList<RedactedChannelSource> sources,
        long gridDurationMs, string outputPath, bool stripAudio,
        Func<BitmapSource, CancellationToken, Task<IReadOnlyList<Int32Rect>>> detect,
        IProgress<double>? progress, CancellationToken ct, long startMs = 0, long? endMs = null, bool keepUndetectedDraft = false,
        RedactionBlurStrength blurStrength = RedactionBlurStrength.Standard)
    {
        if (sources.Count == 0)
            throw new ArgumentException("At least one video source is required.", nameof(sources));

        outputPath = Path.GetFullPath(outputPath);
        AppPaths.EnsureNotOverwritingSource(outputPath, sources.Select(s => s.SourcePath).ToArray());
        string ffmpeg = AppPaths.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg is unavailable.");
        var probe = new FfprobeService();
        VideoStreamMetadata? firstVideo = null;
        foreach (RedactedChannelSource source in sources)
        {
            MediaMetadata metadata = await probe.AnalyzeAsync(source.SourcePath, ct).ConfigureAwait(false);
            VideoStreamMetadata video = metadata.VideoStreams.ElementAtOrDefault(source.StreamOrdinal ?? 0)
                ?? throw new InvalidDataException($"Cannot read video channel {source.Label}.");
            firstVideo ??= video;
        }

        VideoStreamMetadata reference = firstVideo!;
        bool grid = sources.Count > 1;
        long fullDurationMs = grid ? gridDurationMs : reference.DurationMs;
        startMs = Math.Max(0, startMs);
        long durationMs = Math.Min(fullDurationMs, endMs ?? fullDurationMs) - startMs;
        if (durationMs <= 0)
            throw new InvalidDataException("Could not determine the video duration.");
        double duration = durationMs / 1000d;
        double frameRate = reference.AverageFps > 0 ? reference.AverageFps : reference.Fps;
        frameRate = double.IsFinite(frameRate) && frameRate > 0 ? frameRate : 30;

        int columns = grid ? (int)Math.Ceiling(Math.Sqrt(sources.Count)) : 1;
        int rows = (sources.Count + columns - 1) / columns;
        bool rotate = Math.Abs(reference.Rotation % 180) == 90;
        int cellWidth = grid ? (Environment.Is64BitProcess ? 960 : 640) : (rotate ? reference.Height : reference.Width);
        int cellHeight = grid ? (Environment.Is64BitProcess ? 540 : 360) : (rotate ? reference.Width : reference.Height);
        cellWidth = Math.Max(16, (cellWidth + 1) & ~1);
        cellHeight = Math.Max(16, (cellHeight + 1) & ~1);
        int width = checked(cellWidth * columns);
        int height = checked(cellHeight * rows);

        var decodeArgs = new List<string> { "-hide_banner", "-loglevel", "error", "-xerror", "-nostdin", "-filter_complex_threads", "2" };
        var inputs = new List<string>();
        var filters = new List<string>();
        for (int i = 0; i < sources.Count; i++)
        {
            RedactedChannelSource source = sources[i];
            long offset = startMs + (grid ? source.OffsetMs : 0);
            double start = Math.Max(0, offset) / 1000d;
            double lead = Math.Max(0, -offset) / 1000d;
            decodeArgs.AddRange(new[] { "-threads", "2", "-protocol_whitelist", "file,pipe", "-ss", Num(start),
                "-i", AppPaths.ToSafeLocalFileInput(source.SourcePath) });
            // Pad before stacking so a shorter channel cannot truncate the primary timeline.
            string fit = $"scale={cellWidth}:{cellHeight}:force_original_aspect_ratio=decrease,pad={cellWidth}:{cellHeight}:(ow-iw)/2:(oh-ih)/2:black";
            string padding = grid ? $",tpad=start_duration={Num(lead)}:stop_duration={Num(duration)}:color=black" : "";
            filters.Add($"[{i}:v:{source.StreamOrdinal ?? 0}]setpts=PTS-STARTPTS,{fit},setsar=1,fps={Num(frameRate)}{padding},trim=duration={Num(duration)}[tile{i}]");
            inputs.Add($"[tile{i}]");
        }

        if (grid)
        {
            string layout = string.Join('|', sources.Select((_, i) => $"{i % columns * cellWidth}_{i / columns * cellHeight}"));
            filters.Add($"{string.Concat(inputs)}xstack=inputs={sources.Count}:layout={layout}:fill=black:shortest=0[video]");
        }
        decodeArgs.AddRange(new[] { "-filter_complex", string.Join(';', filters), "-map", grid ? "[video]" : "[tile0]",
            "-an", "-t", Num(duration), "-c:v", "rawvideo", "-threads:v", "1", "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1" });

        string temporaryPath = Path.Combine(Path.GetDirectoryName(outputPath)!, $".ftv-{Guid.NewGuid():N}.mp4");
        var encodeArgs = new List<string> { "-hide_banner", "-loglevel", "error", "-n",
            "-f", "rawvideo", "-pixel_format", "bgra", "-video_size", $"{width}x{height}",
            "-framerate", Num(frameRate), "-i", "pipe:0" };
        if (!stripAudio)
        {
            long audioOffset = startMs + (grid ? sources[0].OffsetMs : 0);
            // Input options must precede the corresponding input.
            encodeArgs.AddRange(new[] { "-protocol_whitelist", "file,pipe", "-ss", Num(Math.Max(0, audioOffset) / 1000d),
                "-i", AppPaths.ToSafeLocalFileInput(sources[0].SourcePath) });
            if (audioOffset < 0)
                encodeArgs.AddRange(new[] { "-af", $"adelay={-audioOffset}:all=1" });
        }
        encodeArgs.AddRange(new[] { "-map", "0:v:0" });
        if (!stripAudio) encodeArgs.AddRange(new[] { "-map", "1:a?" });
        if (!grid && sources[0].Color?.ToFfmpegFilter() is { Length: > 0 } color)
            encodeArgs.AddRange(new[] { "-vf", color });
        // 1 s keyframe interval: the review preview seeks backwards and forwards a lot.
        encodeArgs.AddRange(new[] { "-t", Num(duration), "-g", Math.Max(1, (int)Math.Round(frameRate)).ToString(System.Globalization.CultureInfo.InvariantCulture) });
        PrivacyRedactionService.AppendH264OutputArgs(encodeArgs, temporaryPath, stripAudio);

        try
        {
            ct.ThrowIfCancellationRequested();
            using Process decoder = Start(ffmpeg, decodeArgs, input: false);
            using var stopDecoder = ct.Register(() => Kill(decoder));
            Task<string> decodeError = decoder.StandardError.ReadToEndAsync();
            try
            {
                using Process encoder = Start(ffmpeg, encodeArgs, input: true);
                using var stopEncoder = ct.Register(() => Kill(encoder));
                Task<string> encodeError = encoder.StandardError.ReadToEndAsync();
                try
                {
                    int stride = checked(width * 4);
                    byte[] pixels = new byte[checked(stride * height)];
                    var regions = new List<RedactionRegion>();
                    long processed = 0;
                    bool foundFaces = false;
                    await using Stream decoded = decoder.StandardOutput.BaseStream;
                    await using Stream encoded = encoder.StandardInput.BaseStream;
                    while (true)
                    {
                        int size = await decoded.ReadAtLeastAsync(pixels, pixels.Length, false, ct).ConfigureAwait(false);
                        if (size == 0) break;
                        if (size != pixels.Length)
                            throw new InvalidDataException("FFmpeg returned an incomplete video frame.");
                        ct.ThrowIfCancellationRequested();
                        BitmapSource frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
                        frame.Freeze();
                        regions.Clear();
                        for (int i = 0; i < sources.Count; i++)
                        {
                            int x = i % columns * cellWidth;
                            int y = i / columns * cellHeight;
                            BitmapSource tile = frame;
                            if (grid)
                            {
                                tile = new CroppedBitmap(frame, new Int32Rect(x, y, cellWidth, cellHeight));
                                tile.Freeze();
                            }
                            foreach (Int32Rect box in await detect(tile, ct).ConfigureAwait(false))
                            {
                                if (box.IsEmpty) continue;
                                regions.Add(new RedactionRegion
                                {
                                    PixelBox = new Int32Rect(x + box.X, y + box.Y, box.Width, box.Height),
                                    Style = RedactionStyle.IrreversibleBlur,
                                    BlurStrength = blurStrength
                                });
                            }
                        }

                        foundFaces |= regions.Count > 0;
                        PrivacyRedactionService.ApplyRedactionsInPlace(pixels, width, height, stride, regions);
                        if (grid)
                        {
                            for (int i = 0; i < sources.Count; i++)
                                sources[i].Color?.ApplyToBgra(pixels, cellWidth, cellHeight, stride,
                                    i % columns * cellWidth, i / columns * cellHeight);
                        }
                        await encoded.WriteAsync(pixels, ct).ConfigureAwait(false);
                        processed++;
                        if (processed == 1 || processed % 8 == 0)
                            progress?.Report(Math.Min(99, processed / (duration * frameRate) * 100));
                    }
                    await encoded.FlushAsync(ct).ConfigureAwait(false);
                    encoder.StandardInput.Close();
                    await decoder.WaitForExitAsync(ct).ConfigureAwait(false);
                    await encoder.WaitForExitAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (decoder.ExitCode != 0 || encoder.ExitCode != 0 || processed == 0)
                        throw new InvalidDataException($"FFmpeg: {await decodeError.ConfigureAwait(false)} {await encodeError.ConfigureAwait(false)}");
                    if (!foundFaces && !keepUndetectedDraft)
                        return Outcome.NoFaces;

                    AppPaths.EnsureNotOverwritingSource(outputPath, sources.Select(s => s.SourcePath).ToArray());
                    ct.ThrowIfCancellationRequested();
                    File.Move(temporaryPath, outputPath, overwrite: true);
                    progress?.Report(100);
                    return foundFaces ? Outcome.Saved : Outcome.NoFaces;
                }
                finally
                {
                    Kill(encoder);
                    await encoder.WaitForExitAsync().ConfigureAwait(false);
                    await encodeError.ConfigureAwait(false);
                }
            }
            finally
            {
                Kill(decoder);
                await decoder.WaitForExitAsync().ConfigureAwait(false);
                await decodeError.ConfigureAwait(false);
            }
        }
        catch (IOException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static async Task<IReadOnlyList<Int32Rect>> DetectFacesAsync(BitmapSource frame, CancellationToken ct)
    {
        var faces = await FaceDetectorService.Instance.DetectFacesAsync(
            frame, 0.45f, ct, requireModel: true).ConfigureAwait(false);
        return faces.Select(face => face.PixelBox).ToArray();
    }

    private static string Num(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);

    private static Process Start(string ffmpeg, IEnumerable<string> args, bool input)
    {
        var options = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = input,
            RedirectStandardOutput = !input,
            RedirectStandardError = true
        };
        foreach (string arg in args)
            options.ArgumentList.Add(arg);
        return Process.Start(options) ?? throw new InvalidOperationException("Failed to start FFmpeg.");
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
