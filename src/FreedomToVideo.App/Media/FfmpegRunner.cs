using System.Diagnostics;
using System.Text;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.Media;

/// <summary>
/// Runs the bundled ffmpeg.exe/ffprobe.exe. Arguments are passed through ArgumentList so
/// paths containing spaces or Korean characters are handled correctly.
/// </summary>
public sealed class FfmpegRunner
{
    public sealed class Result
    {
        public int ExitCode { get; init; }
        public string StandardOutput { get; init; } = string.Empty;
        public string StandardError { get; init; } = string.Empty;

        public bool Success => ExitCode == 0;

        public string Message => ExitCode == 0 ? "OK" : ErrorTail;

        public string ErrorTail
        {
            get
            {
                string text = StandardError.Trim();
                if (text.Length <= 4000) return text;
                return text[^4000..];
            }
        }
    }

    public async Task<Result> RunAsync(
        string executable,
        IEnumerable<string> arguments,
        TimeSpan? timeout = null,
        IProgress<ProcessingProgress>? progress = null,
        long durationMs = 0,
        CancellationToken cancellationToken = default,
        string progressStatusKey = "L.Remuxing")
    {
        if (!File.Exists(executable))
            throw new FileNotFoundException("FFmpeg executable not found.", executable);

        var psi = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? AppPaths.BaseDirectory
        };
        foreach (string arg in arguments) psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        if (!process.Start())
            throw new InvalidOperationException("Failed to start " + executable);
        AppLog.Info($"FfmpegRunner: started {Path.GetFileName(executable)} pid={process.Id}");

        using var timeoutCts = new CancellationTokenSource(timeout ?? TimeSpan.FromMinutes(30));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        Task readOut = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardOutput.ReadLineAsync(linked.Token).ConfigureAwait(false) is { } line)
                {
                    if (stdout.Length < 2_000_000) stdout.AppendLine(line);
                    if (progress is not null && durationMs > 0 && TryParseProgress(line, durationMs, out double percent))
                        progress.Report(new ProcessingProgress { Percent = Math.Clamp(percent, 0, 99), StatusKey = progressStatusKey, Detail = line });
                }
            }
            catch (OperationCanceledException) { }
        }, linked.Token);

        Task readErr = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardError.ReadLineAsync(linked.Token).ConfigureAwait(false) is { } line)
                {
                    if (stderr.Length < 2_000_000) stderr.AppendLine(line);
                }
            }
            catch (OperationCanceledException) { }
        }, linked.Token);

        try
        {
            AppLog.Info("FfmpegRunner: waiting for exit");
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            AppLog.Info("FfmpegRunner: exited " + process.ExitCode);
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            if (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                throw new TimeoutException($"{Path.GetFileName(executable)} timed out.");
            throw;
        }
        finally
        {
            try { await Task.WhenAll(readOut, readErr).ConfigureAwait(false); } catch { /* ignore */ }
        }

        return new Result
        {
            ExitCode = process.ExitCode,
            StandardOutput = stdout.ToString(),
            StandardError = stderr.ToString()
        };
    }

    private static bool TryParseProgress(string line, long durationMs, out double percent)
    {
        percent = 0;
        int eq = line.IndexOf('=');
        if (eq <= 0) return false;
        string key = line[..eq].Trim();
        string value = line[(eq + 1)..].Trim();
        if (key is not ("out_time_ms" or "out_time_us" or "out_time")) return false;
        if (key == "out_time")
        {
            if (!TimeSpan.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out TimeSpan ts)) return false;
            percent = ts.TotalMilliseconds / durationMs * 100;
            return true;
        }
        if (!long.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out long micro)) return false;
        percent = micro / 1000d / durationMs * 100;
        return true;
    }

    public static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Failed to kill FFmpeg: " + ex.Message);
        }
    }
}
