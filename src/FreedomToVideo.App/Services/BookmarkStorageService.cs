using System.IO;
using System.Text;
using System.Text.Json;
using FreedomToVideo.Media;
using FreedomToVideo.Models;

namespace FreedomToVideo.Services;

/// <summary>
/// Persists forensic bookmarks per source file in %LOCALAPPDATA%\FreedomToVideo\Annotations.
/// Source media is never modified.
/// </summary>
public static class BookmarkStorageService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private sealed class AnnotationSidecar
    {
        public string SourcePath { get; set; } = string.Empty;
        public List<TimelineBookmark> Bookmarks { get; set; } = new();
    }

    public static List<TimelineBookmark> Load(string sourcePath)
    {
        try
        {
            string file = GetSidecarPath(sourcePath);
            if (!File.Exists(file)) return new List<TimelineBookmark>();
            string json = File.ReadAllText(file, Encoding.UTF8);
            AnnotationSidecar? sidecar = JsonSerializer.Deserialize<AnnotationSidecar>(json, JsonOptions);
            return sidecar?.Bookmarks?
                .OrderBy(b => b.PositionMs)
                .ToList() ?? new List<TimelineBookmark>();
        }
        catch (Exception ex)
        {
            AppLog.Warn("Bookmark load failed: " + ex.Message);
            return new List<TimelineBookmark>();
        }
    }

    public static void Save(string sourcePath, IEnumerable<TimelineBookmark> bookmarks)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) return;
        try
        {
            string file = GetSidecarPath(sourcePath);
            var list = bookmarks.OrderBy(b => b.PositionMs).ToList();
            if (list.Count == 0)
            {
                if (File.Exists(file)) File.Delete(file);
                return;
            }

            var payload = new AnnotationSidecar
            {
                SourcePath = sourcePath,
                Bookmarks = list
            };
            string json = JsonSerializer.Serialize(payload, JsonOptions);
            string temp = $"{file}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, file, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Bookmark save failed: " + ex.Message);
        }
    }

    public static string BuildReportText(
        string sourcePath,
        MediaMetadata? metadata,
        IReadOnlyList<TimelineBookmark> bookmarks,
        DateTime? fileStartKst = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine("영상에 자유를 (Freedom to Video) - 타임라인 북마크 보고서");
        sb.AppendLine("============================================================");
        sb.AppendLine($"원본 파일: {sourcePath}");
        if (metadata is not null && metadata.HashesReady)
        {
            sb.AppendLine($"MD5:       {metadata.Md5}");
            sb.AppendLine($"SHA-256:   {metadata.Sha256}");
        }
        sb.AppendLine($"생성 일시: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        if (fileStartKst is DateTime kstBase)
            sb.AppendLine($"KST 기준:  파일 시작 = {kstBase:yyyy-MM-dd HH:mm:ss} (+09:00)");
        sb.AppendLine($"북마크 수: {bookmarks.Count}");
        sb.AppendLine("------------------------------------------------------------");
        int index = 1;
        foreach (TimelineBookmark b in bookmarks.OrderBy(x => x.PositionMs))
        {
            string kstCol = fileStartKst is DateTime kst
                ? $"  |  실제시각 {kst.AddMilliseconds(Math.Max(0, b.PositionMs)):yyyy-MM-dd HH:mm:ss.fff} KST"
                : string.Empty;
            sb.AppendLine($"#{index++:00}  {b.TimeText}  (Frame {b.FrameNumber:N0})  [{b.ChannelTitle}]{kstCol}");
            if (!string.IsNullOrWhiteSpace(b.Note))
                sb.AppendLine($"     메모: {b.Note}");
        }
        return sb.ToString();
    }

    public static string BuildCsvText(
        string sourcePath,
        MediaMetadata? metadata,
        IReadOnlyList<TimelineBookmark> bookmarks,
        DateTime? fileStartKst = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("번호,영상시각,실제시각(KST),프레임,채널,메모");
        int index = 1;
        foreach (TimelineBookmark b in bookmarks.OrderBy(x => x.PositionMs))
        {
            string kstText = fileStartKst is DateTime kst
                ? kst.AddMilliseconds(Math.Max(0, b.PositionMs)).ToString("yyyy-MM-dd HH:mm:ss.fff")
                : string.Empty;
            sb.Append(index++.ToString()).Append(',')
              .Append(CsvEscape(b.TimeText)).Append(',')
              .Append(CsvEscape(kstText)).Append(',')
              .Append(b.FrameNumber).Append(',')
              .Append(CsvEscape(b.ChannelTitle)).Append(',')
              .AppendLine(CsvEscape(b.Note));
        }
        return sb.ToString();
    }

    private static string CsvEscape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        string cleaned = value.Replace("\r", " ").Replace("\n", " ");
        // Guard against spreadsheet formula injection (=, +, -, @) while quoting consistently.
        if (cleaned[0] is '=' or '+' or '-' or '@')
            cleaned = "'" + cleaned;
        return "\"" + cleaned.Replace("\"", "\"\"") + "\"";
    }

    private static string GetSidecarPath(string sourcePath)
    {
        string fingerprint = FileHashService.QuickFingerprint(sourcePath);
        return Path.Combine(AppPaths.AnnotationsDirectory, $"bm_{fingerprint}.json");
    }
}
