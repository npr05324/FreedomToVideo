using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using FreedomToVideo.Forensics;

namespace FreedomToVideo.Services;

public enum ReviewVerdict
{
    Correct,
    Wrong
}

/// <summary>One user judgement of an AI review point. Stored locally only; never sent anywhere.</summary>
public sealed class ReviewFeedbackEntry
{
    [JsonPropertyName("utc")] public DateTime Utc { get; init; }
    [JsonPropertyName("video")] public string Video { get; init; } = string.Empty;
    [JsonPropertyName("videoSize")] public long VideoSize { get; init; }
    [JsonPropertyName("stream")] public int Stream { get; init; }
    [JsonPropertyName("kind")] public string Kind { get; init; } = string.Empty;
    [JsonPropertyName("start")] public double Start { get; init; }
    [JsonPropertyName("end")] public double End { get; init; }
    [JsonPropertyName("anchor")] public double Anchor { get; init; }
    [JsonPropertyName("confidence")] public double Confidence { get; init; }
    [JsonPropertyName("verdict")] public string Verdict { get; init; } = string.Empty;
    [JsonPropertyName("appVersion")] public string AppVersion { get; init; } = string.Empty;
}

/// <summary>
/// Records "맞음/틀림" judgements on timeline review points in a local JSON-lines file so they can later be
/// turned into an evaluation set (AutoScanRunner --feedback-manifest). The file lives next to bookmarks and is
/// removed together with them by the trace wipe.
/// </summary>
public static class ReviewFeedbackService
{
    public const string FileName = "review_feedback.jsonl";
    private static readonly object Gate = new();

    /// <summary>Test hook: redirects the feedback file away from the user's profile.</summary>
    internal static string? PathOverride { get; set; }

    public static string FilePath => PathOverride ?? Path.Combine(AppPaths.AnnotationsDirectory, FileName);

    public static void Record(string videoPath, AutoViolationEvent ev, ReviewVerdict verdict, int streamOrdinal = 0)
    {
        var entry = new ReviewFeedbackEntry
        {
            Utc = DateTime.UtcNow,
            Video = Path.GetFullPath(videoPath),
            VideoSize = SafeLength(videoPath),
            Stream = streamOrdinal,
            Kind = ev.Kind.ToString(),
            Start = ev.StartMs / 1000.0,
            End = ev.EndMs / 1000.0,
            Anchor = ev.AnchorMs / 1000.0,
            Confidence = Math.Round(ev.Confidence, 3),
            Verdict = verdict.ToString(),
            AppVersion = typeof(ReviewFeedbackService).Assembly.GetName().Version?.ToString() ?? string.Empty
        };
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.AppendAllText(FilePath, JsonSerializer.Serialize(entry) + Environment.NewLine);
        }
    }

    /// <summary>Latest verdict per review point of one video (later judgements override earlier ones).</summary>
    public static Dictionary<(string Kind, long AnchorMs), ReviewVerdict> LoadFor(string videoPath)
    {
        var map = new Dictionary<(string, long), ReviewVerdict>();
        string full = Path.GetFullPath(videoPath);
        foreach (ReviewFeedbackEntry e in ReadAll())
        {
            if (!string.Equals(e.Video, full, StringComparison.OrdinalIgnoreCase)) continue;
            if (Enum.TryParse(e.Verdict, out ReviewVerdict v))
                map[(e.Kind, (long)Math.Round(e.Anchor * 1000))] = v;
        }
        return map;
    }

    public static IEnumerable<ReviewFeedbackEntry> ReadAll(string? path = null)
    {
        path ??= FilePath;
        if (!File.Exists(path)) yield break;
        string[] lines;
        lock (Gate) lines = File.ReadAllLines(path);
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            ReviewFeedbackEntry? e = null;
            try { e = JsonSerializer.Deserialize<ReviewFeedbackEntry>(line); } catch (JsonException) { }
            if (e is not null) yield return e;
        }
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }
}
