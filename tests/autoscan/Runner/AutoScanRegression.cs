using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FreedomToVideo.Engines;
using FreedomToVideo.Forensics;
using FreedomToVideo.Media;
using FreedomToVideo.Services;
using FreedomToVideo.Views;

namespace AutoScanRunner;

internal static class AutoScanRegression
{
    public static int Run(bool verifyWindow = false)
    {
        string input = Path.Combine(Path.GetTempPath(), $"ftv-autoscan-{Guid.NewGuid():N}.mp4");
        string validInput = Path.ChangeExtension(input, ".y4m");
        string multiInput = Path.ChangeExtension(input, ".mkv");
        string redacted = Path.ChangeExtension(input, ".redacted.mp4");
        string segment = Path.ChangeExtension(input, ".segment.mp4");
        try
        {
            Evaluation.VerifyScoring();
            Evaluation.VerifyTracker();
            Evaluation.VerifyAddedRules();
            Evaluation.VerifyObjectSearch();
            Evaluation.VerifyTrafficVideoClassifier();
            Evaluation.VerifyFeedback();
            File.WriteAllText(input, "This is not a video.");
            var options = new AutoViolationScanOptions { EstimateSpeedFromLanes = false };

            try
            {
                AutoViolationScanService.ScanAsync(input, 1000, 320, 180, options).GetAwaiter().GetResult();
                throw new InvalidOperationException("Corrupt video returned a successful scan.");
            }
            catch (InvalidDataException ex)
            {
                if (!ex.Message.Contains("FFmpeg exit ", StringComparison.Ordinal) ||
                    !ex.Message.Contains("frames 0", StringComparison.Ordinal) ||
                    !ex.Message.Contains("<video>", StringComparison.Ordinal) ||
                    ex.Message.Contains(Path.GetFileName(input), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Missing or unsanitized decoder diagnostic.", ex);
                Console.WriteLine("PASS: corrupt video reports a decoder failure with a redacted path.");
            }

            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            try
            {
                AutoViolationScanService.ScanAsync(input, 1000, 320, 180, options, ct: cancellation.Token)
                    .GetAwaiter().GetResult();
                throw new InvalidOperationException("Canceled scan returned a successful result.");
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancellation.Token)
            {
                Console.WriteLine("PASS: scan honors cancellation before opening the video.");
            }

            const int width = 160;
            const int height = 90;
            using (var video = File.Create(validInput))
            {
                video.Write(Encoding.ASCII.GetBytes($"YUV4MPEG2 W{width} H{height} F2:1 Ip A1:1 C420jpeg\n"));
                byte[] frame = new byte[width * height * 3 / 2];
                Array.Fill(frame, (byte)128);
                for (int i = 0; i < 2; i++)
                {
                    video.Write("FRAME\n"u8);
                    video.Write(frame);
                }
            }
            var reported = new List<double>();
            var result = AutoViolationScanService.ScanAsync(validInput, 1000, width, height,
                new AutoViolationScanOptions { SampleFps = 2, AnalysisWidth = width, EstimateSpeedFromLanes = false },
                new SyncProgress(reported.Add))
                .GetAwaiter().GetResult();
            if (result.FramesAnalyzed != 2 || result.Events.Count != 0)
                throw new InvalidOperationException($"Expected two decoded frames and no events; got {result.FramesAnalyzed} frames and {result.Events.Count} events.");
            if (reported.Count == 0 || reported[^1] != 1.0 || reported.Zip(reported.Skip(1)).Any(p => p.Second < p.First))
                throw new InvalidOperationException($"Scan progress must rise monotonically to 100 %: {string.Join(", ", reported)}");
            Console.WriteLine("PASS: valid video reaches EOF and returns its two decoded frames.");
            if (FreedomToVideo.ViewModels.MainViewModel.FormatRemaining(30) != "1분 이내" || FreedomToVideo.ViewModels.MainViewModel.FormatRemaining(125) != "약 3분 남음" ||
                FreedomToVideo.ViewModels.MainViewModel.FormatRemaining(3 * 3600 + 60) != "약 3시간 1분 남음")
                throw new InvalidOperationException("The remaining-time text of the scan status is wrong.");
            Console.WriteLine("PASS: scan progress is monotonic and the status shows the remaining time.");
            VerifyMultiStream(multiInput, redacted, segment);
            VerifyDiagnosticPrivacy();
            if (verifyWindow && !AppSnapshot.VerifyChannelSwitch(multiInput)) return 1;
            if (verifyWindow && !AppSnapshot.VerifyPreOpenAnalysisFlow(multiInput)) return 1;
            if (verifyWindow && !AiManipulationWarning.Verify()) return 1;
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            File.Delete(input);
            File.Delete(validInput);
            File.Delete(multiInput);
            File.Delete(redacted);
            File.Delete(segment);
        }
    }

    private static void VerifyDiagnosticPrivacy()
    {
        const string privatePath = @"C:\Users\private-user\evidence-407.mp4";
        ErrorDiagnostic diagnostic;
        try { throw new IOException($"Cannot read {privatePath}"); }
        catch (IOException ex) { diagnostic = DiagnosticReportService.Describe(ex, nameof(VerifyDiagnosticPrivacy)); }

        string preview = DiagnosticReportService.Render(diagnostic);
        string mail = Uri.UnescapeDataString(DiagnosticReportService.DraftUri(preview).AbsoluteUri);
        if (!mail.StartsWith("mailto:npr05324@police.go.kr?", StringComparison.Ordinal) ||
            !mail.Contains(preview, StringComparison.Ordinal) ||
            !preview.Contains("System.IO.IOException", StringComparison.Ordinal) ||
            !preview.Contains("HRESULT: 0x", StringComparison.Ordinal) ||
            mail.Contains("evidence-407", StringComparison.Ordinal) ||
            mail.Contains("private-user", StringComparison.Ordinal))
            throw new InvalidOperationException("The diagnostic draft is missing required details or contains private input.");
        Console.WriteLine("PASS: the email draft contains the reviewed diagnostics and omits private input details.");
    }

    private static void VerifyMultiStream(string input, string output, string segment)
    {
        var ffmpeg = AppPaths.FindFfmpeg() ?? throw new FileNotFoundException("FFmpeg is unavailable.");
        var mux = new FfmpegRunner().RunAsync(ffmpeg, new[]
        {
            "-f", "lavfi", "-i", "color=blue:s=160x90:r=2:d=2",
            "-f", "lavfi", "-i", "anullsrc=r=8000:cl=mono:d=2",
            "-f", "lavfi", "-i", "color=0xB03025:s=192x108:r=4:d=2",
            "-map", "0:v", "-map", "1:a", "-map", "2:v", "-c:v", "libx264", "-c:a", "aac", input
        }).GetAwaiter().GetResult();
        if (!mux.Success) throw new InvalidOperationException(mux.Message);

        var metadata = new FfprobeService().AnalyzeAsync(input).GetAwaiter().GetResult();
        if (metadata.VideoStreams.Count != 2 || metadata.VideoStreams[1].Index != 2 || metadata.VideoStreams[1].Width != 192)
            throw new InvalidOperationException("The fixture must have two different video streams with interleaved audio.");
        for (int ordinal = 0; ordinal < 2; ordinal++)
        {
            var track = metadata.VideoStreams[ordinal];
            var scan = AutoViolationScanService.ScanAsync(input, 2000, track.Width, track.Height,
                new AutoViolationScanOptions
                {
                    VideoStreamOrdinal = ordinal, AnalysisWidth = 160, SampleFps = 2,
                    EstimateSpeedFromLanes = false, KeepCues = true
                }).GetAwaiter().GetResult();
            bool red = ordinal == 1;
            if (scan.Cues.Count != 4 || scan.Cues.Any(cue => cue.RedSurface != red))
                throw new InvalidOperationException($"Scan did not read the expected frames for video ordinal {ordinal}.");
            var capture = MediaEngineBase.GrabFrameViaFfmpegAsync(input, 0, ordinal).GetAwaiter().GetResult();
            if (capture is null || capture.PixelWidth != track.Width || IsRed(capture) != red)
                throw new InvalidOperationException($"Capture did not read video ordinal {ordinal}.");
            TimelineThumbnail? thumbnail = null;
            TimelineThumbnailService.ExtractAsync(input, 1000, 1, value => thumbnail = value, videoStreamOrdinal: ordinal)
                .GetAwaiter().GetResult();
            if (thumbnail is null || IsRed(thumbnail.Image) != red)
                throw new InvalidOperationException($"Timeline thumbnail did not read video ordinal {ordinal}.");
        }

        var redaction = AutomaticPersonRedaction.ExportAsync(
            new[] { new RedactedChannelSource(input, 0, 1, "CH 2") }, 2000, output, true,
            (frame, _) => Task.FromResult<IReadOnlyList<Int32Rect>>(IsRed(frame)
                ? new[] { new Int32Rect(2, 2, 12, 12) }
                : throw new InvalidOperationException("Redaction received the wrong camera.")),
            null, default).GetAwaiter().GetResult();
        var exported = MediaEngineBase.GrabFrameViaFfmpegAsync(output, 0, 0).GetAwaiter().GetResult();
        if (redaction != AutomaticPersonRedaction.Outcome.Saved || exported is null ||
            exported.PixelWidth != 192 || !IsRed(exported))
            throw new InvalidOperationException("Redaction export did not preserve the selected camera.");

        var saved = new ProprietaryFormatProcessor().ExportSegmentAsync(input, segment, 0, 1500, videoStreamOrdinal: 1)
            .GetAwaiter().GetResult();
        var segmentMetadata = new FfprobeService().AnalyzeAsync(segment).GetAwaiter().GetResult();
        var segmentCapture = MediaEngineBase.GrabFrameViaFfmpegAsync(segment, 0, 0).GetAwaiter().GetResult();
        if (!saved.Success || segmentMetadata.VideoStreams.Count != 1 || segmentCapture is null || !IsRed(segmentCapture))
            throw new InvalidOperationException("Segment export included the wrong camera.");
        Console.WriteLine("PASS: scan, capture, thumbnails, segment export and person-redaction export select the right video stream.");
    }

    private static bool IsRed(BitmapSource frame)
    {
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        byte[] pixel = new byte[4];
        converted.CopyPixels(new Int32Rect(frame.PixelWidth / 2, frame.PixelHeight / 2, 1, 1), pixel, 4, 0);
        return pixel[2] > pixel[0];
    }
}

/// <summary>IProgress that records values on the reporting thread (Progress&lt;T&gt; would post them later).</summary>
internal sealed class SyncProgress(Action<double> report) : IProgress<double>
{
    public void Report(double value)
    {
        lock (this) report(value);
    }
}
