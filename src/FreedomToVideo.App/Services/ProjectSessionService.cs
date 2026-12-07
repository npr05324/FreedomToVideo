using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using FreedomToVideo.Models;

namespace FreedomToVideo.Services;

public sealed class ProjectChannelEntry
{
    public string FilePath { get; set; } = string.Empty;
    public long TimeOffsetMs { get; set; }
    public int TrackId { get; set; } = -1;
}

public sealed class ProjectSessionData
{
    public int SchemaVersion { get; set; } = 1;
    public DateTime SavedUtc { get; set; } = DateTime.UtcNow;
    public string PrimaryFilePath { get; set; } = string.Empty;
    public List<ProjectChannelEntry> Channels { get; set; } = new();
    public long PositionMs { get; set; }
    public long? LoopStartMs { get; set; }
    public long? LoopEndMs { get; set; }
    public bool IsAbLoopEnabled { get; set; }
    public ColorAdjustments ColorAdjustments { get; set; } = new();
    public int RotationDegrees { get; set; }
    public bool FlipHorizontal { get; set; }
    public bool FlipVertical { get; set; }
    public DateTime? FileStartKst { get; set; }
    public List<TimelineBookmark> Bookmarks { get; set; } = new();
}

/// <summary>
/// Saves and restores analysis sessions (.ftvproj JSON) without touching original evidence videos.
/// Enforces local-path-only hygiene and strict JSON size/depth limits.
/// </summary>
public static class ProjectSessionService
{
    private const long MaxSessionFileBytes = 2 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter() }
    };

    public static void Save(string sessionFilePath, ProjectSessionData data)
    {
        string? dir = Path.GetDirectoryName(sessionFilePath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        string json = JsonSerializer.Serialize(data, JsonOptions);
        string tmp = $"{sessionFilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, sessionFilePath, overwrite: true);
    }

    public static ProjectSessionData Load(string sessionFilePath)
    {
        if (!AppPaths.IsSafeLocalFilePath(sessionFilePath))
            throw new InvalidDataException("보안 정책상 네트워크(UNC) 또는 비로컬 경로의 프로젝트 파일은 열 수 없습니다.");
        if (!File.Exists(sessionFilePath))
            throw new FileNotFoundException("프로젝트 파일을 찾을 수 없습니다.", sessionFilePath);
        long fileLen = new FileInfo(sessionFilePath).Length;
        if (fileLen > MaxSessionFileBytes)
            throw new InvalidDataException($"프로젝트 파일 크기가 허용 한도(2MB)를 초과했습니다: {fileLen:N0} bytes");

        string json = File.ReadAllText(sessionFilePath);
        ProjectSessionData data = JsonSerializer.Deserialize<ProjectSessionData>(json, JsonOptions)
            ?? throw new InvalidDataException("프로젝트 파일 형식이 올바르지 않습니다.");

        // Block any UNC/SMB/HTTP path BEFORE File.Exists probes touch the network (OPSEC air-gap rule).
        if (!AppPaths.IsSafeLocalFilePath(data.PrimaryFilePath))
            data.PrimaryFilePath = string.Empty;

        data.Channels = (data.Channels ?? new List<ProjectChannelEntry>())
            .Where(c => c is not null && AppPaths.IsSafeLocalFilePath(c.FilePath))
            .Take(4)
            .ToList();

        data.Bookmarks = (data.Bookmarks ?? new List<TimelineBookmark>())
            .Where(b => b is not null)
            .Take(2000)
            .ToList();

        return data;
    }
}
