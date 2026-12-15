using System.IO;
using System.Text.RegularExpressions;
using FreedomToVideo.AI;
using FreedomToVideo.Engines;
using FreedomToVideo.Services;

namespace FreedomToVideo.Forensics;

/// <summary>
/// Decides whether a video is a dashcam / road-traffic recording, so the timeline (traffic-violation) analysis prompt is
/// only offered where it makes sense. Dashcam file/folder naming is accepted immediately; otherwise a few frames are
/// sampled and the offline vehicle detector must find vehicles in at least two of them. When it cannot tell (no model,
/// decode failure) it answers "traffic" so the prompt keeps its old behaviour.
/// </summary>
internal static class TrafficVideoClassifier
{
    // Typical dashcam names: EVT/NOR/PARK/MAN prefixes, timestamp + F/R channel suffix, front/rear, and plain words.
    private static readonly Regex NameHint = new(
        @"(^|[_\-\s.])(EVT|EVENT|NOR|NORMAL|PARK|PARKING|PRK|MANUAL|MAN|MAR|DEV|PEV|OWD|OWP|INF|SOS|IMPACT|IMPCT|REC|FRONT|REAR)(?=[_\-\s.\d]|$)" +
        @"|\d{6,8}[_\-]?\d{4,6}.*[_\-](F|R|FR|RR|FRONT|REAR)(?=[_\-\s.\d]|$)" +
        @"|블랙박스|사고|교통|dash\s?cam|black\s?box|accident|crash|collision",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex FolderHint = new(
        @"^(normal|event|parking|manual|motion|impact|front|rear|dashcam|blackbox|블랙박스|사고.*|.*사고)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool HasNameHint(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (NameHint.IsMatch(Path.GetFileNameWithoutExtension(path))) return true;
        string? dir = Path.GetDirectoryName(path);
        for (int i = 0; i < 2 && !string.IsNullOrEmpty(dir); i++)
        {
            if (FolderHint.IsMatch(Path.GetFileName(dir))) return true;
            dir = Path.GetDirectoryName(dir);
        }
        return false;
    }

    /// <param name="originalPath">The file the user opened (used for naming hints).</param>
    /// <param name="playbackPath">A decodable path (may be a preprocessed copy) used for frame sampling.</param>
    internal static async Task<bool> LooksLikeTrafficVideoAsync(string originalPath, string playbackPath,
        long durationMs, int videoOrdinal, CancellationToken ct)
    {
        if (HasNameHint(originalPath)) return true;
        var detector = RoadObjectDetectorService.Instance;
        if (!detector.IsReady || durationMs <= 0) return true;
        const int samples = 7;
        try
        {
            var grabs = Enumerable.Range(0, samples)
                .Select(i => MediaEngineBase.GrabFrameViaFfmpegAsync(playbackPath, (long)(durationMs * (i + 0.5) / samples), videoOrdinal, ct))
                .ToArray();
            int decoded = 0, hits = 0;
            foreach (var grab in grabs)
            {
                var frame = await grab.ConfigureAwait(false);
                if (frame is null) continue;
                decoded++;
                var dets = await detector.DetectTrafficObjectsAsync(frame, 0.3f, ct).ConfigureAwait(false);
                if (dets.Any(d => d.IsVehicle)) hits++;
                if (hits >= 2) return true;
            }
            return decoded < 2; // too few frames to judge: keep prompting
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Warn("Traffic video check failed: " + ex.Message);
            return true;
        }
    }
}
