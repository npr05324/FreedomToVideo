using System.Globalization;
using System.IO;
using System.Text;

namespace FreedomToVideo.Models;

public sealed class VideoStreamMetadata
{
    public int Index { get; init; }
    public string Codec { get; init; } = string.Empty;
    public string CodecLongName { get; init; } = string.Empty;
    public string Profile { get; init; } = string.Empty;
    public int? Level { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string AspectRatio { get; init; } = string.Empty;
    public double Fps { get; init; }
    public double AverageFps { get; init; }
    public long DurationMs { get; init; }
    public bool IsVariableFrameRate { get; init; }
    public long Bitrate { get; init; }
    public long TotalFrames { get; init; }
    public bool TotalFramesEstimated { get; init; }
    public string ColorSpace { get; init; } = string.Empty;
    public string ColorRange { get; init; } = string.Empty;
    public string ColorTransfer { get; init; } = string.Empty;
    public string PixelFormat { get; init; } = string.Empty;
    public int Rotation { get; init; }
    public string Language { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public bool IsDefault { get; init; }

    public string ResolutionText => Width > 0 && Height > 0 ? $"{Width} × {Height}" : "-";

    public string FpsText => Fps > 0 ? Fps.ToString("0.###", CultureInfo.InvariantCulture) + " fps" : "-";

    public string FpsModeText => IsVariableFrameRate ? "VFR" : "CFR";

    public string BitrateText => Bitrate > 0 ? $"{Bitrate / 1000d:0.0} kbps" : "-";

    public string ProfileLevelText
    {
        get
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(Profile)) sb.Append(Profile);
            if (Level is > 0) sb.Append(sb.Length > 0 ? " @ " : "Level ").Append(Level.Value);
            return sb.Length > 0 ? sb.ToString() : "-";
        }
    }

    public string DisplayName
    {
        get
        {
            string title = !string.IsNullOrWhiteSpace(Title) ? Title : $"Track {Index + 1}";
            return $"{title} · {Codec} · {ResolutionText}";
        }
    }
}

public sealed class AudioStreamMetadata
{
    public int Index { get; init; }
    public string Codec { get; init; } = string.Empty;
    public string Profile { get; init; } = string.Empty;
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public string ChannelLayout { get; init; } = string.Empty;
    public long Bitrate { get; init; }
    public string Language { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public bool IsDefault { get; init; }

    public string SampleRateText => SampleRate > 0 ? $"{SampleRate:N0} Hz" : "-";
    public string ChannelsText => Channels > 0 ? $"{Channels} ch" : "-";
    public string BitrateText => Bitrate > 0 ? $"{Bitrate / 1000d:0.0} kbps" : "-";
    public string DisplayName => $"{(string.IsNullOrWhiteSpace(Title) ? $"Track {Index + 1}" : Title)} · {Codec} · {ChannelsText}";
}

public sealed class DataStreamMetadata
{
    public int Index { get; init; }
    public string Codec { get; init; } = string.Empty;
    public string CodecTag { get; init; } = string.Empty;
    public string Language { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public bool IsGps { get; init; }
    public bool IsGSensor { get; init; }
    public string Description => IsGps ? "GPS" : IsGSensor ? "G-Sensor" : Codec;
}

public sealed class MediaMetadata
{
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public DateTime Created { get; set; }
    public DateTime Modified { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime ModifiedUtc { get; set; }

    public string Md5 { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public bool HashesReady { get; set; }
    public bool HashesFailed { get; set; }

    public string ContainerFormat { get; set; } = string.Empty;
    public string ContainerLongName { get; set; } = string.Empty;
    public string WritingApplication { get; set; } = string.Empty;
    public string ContainerCreationTime { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    public long Bitrate { get; set; }
    public string? MediaInfoText { get; set; }
    public string? RawFfprobe { get; set; }
    public string? ProbeError { get; set; }

    public List<VideoStreamMetadata> VideoStreams { get; } = new();
    public List<AudioStreamMetadata> AudioStreams { get; } = new();
    public List<DataStreamMetadata> DataStreams { get; } = new();

    public bool HasGps => DataStreams.Any(d => d.IsGps);
    public bool HasGSensor => DataStreams.Any(d => d.IsGSensor);
    public bool HasAudio => AudioStreams.Count > 0;
    public int PrimaryVideoIndex => VideoStreams.FirstOrDefault(v => v.IsDefault)?.Index ?? VideoStreams.FirstOrDefault()?.Index ?? -1;

    public string DurationText
    {
        get
        {
            var ts = TimeSpan.FromMilliseconds(Math.Max(0, DurationMs));
            return $"{(long)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds:000}";
        }
    }

    public string BitrateText => Bitrate > 0 ? $"{Bitrate / 1000d:0.0} kbps" : "-";

    public string FileSizeText
    {
        get
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double size = FileSize;
            int unit = 0;
            while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
            return unit == 0 ? $"{size:0} {units[unit]}" : $"{size:0.00} {units[unit]}";
        }
    }

    public static MediaMetadata FromFile(string path)
    {
        var fi = new FileInfo(path);
        return new MediaMetadata
        {
            FilePath = fi.FullName,
            FileName = fi.Name,
            FileSize = fi.Exists ? fi.Length : 0,
            Created = fi.Exists ? fi.CreationTime : DateTime.MinValue,
            Modified = fi.Exists ? fi.LastWriteTime : DateTime.MinValue,
            CreatedUtc = fi.Exists ? fi.CreationTimeUtc : DateTime.MinValue,
            ModifiedUtc = fi.Exists ? fi.LastWriteTimeUtc : DateTime.MinValue
        };
    }

    public string ToPlainText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== 파일 정보 / File information ===");
        sb.AppendLine($"파일명 / File name     : {FileName}");
        sb.AppendLine($"전체 경로 / Full path  : {FilePath}");
        sb.AppendLine($"파일 크기 / Size       : {FileSizeText} ({FileSize:N0} bytes)");
        sb.AppendLine($"생성 / Created         : {Created:yyyy-MM-dd HH:mm:ss} (UTC {CreatedUtc:yyyy-MM-dd HH:mm:ss}Z)");
        sb.AppendLine($"수정 / Modified        : {Modified:yyyy-MM-dd HH:mm:ss} (UTC {ModifiedUtc:yyyy-MM-dd HH:mm:ss}Z)");
        sb.AppendLine($"MD5                    : {Md5}");
        sb.AppendLine($"SHA-256                : {Sha256}");
        sb.AppendLine();
        sb.AppendLine("=== 컨테이너 / Container ===");
        sb.AppendLine($"포맷 / Format          : {ContainerFormat} ({ContainerLongName})");
        sb.AppendLine($"재생 시간 / Duration   : {DurationText}");
        sb.AppendLine($"비트레이트 / Bitrate   : {BitrateText}");
        if (!string.IsNullOrWhiteSpace(ContainerCreationTime))
            sb.AppendLine($"컨테이너 생성시각      : {ContainerCreationTime}");
        if (!string.IsNullOrWhiteSpace(WritingApplication))
            sb.AppendLine($"기록 앱 / Writer       : {WritingApplication}");
        sb.AppendLine();

        foreach (var v in VideoStreams)
        {
            sb.AppendLine($"=== 비디오 스트림 / Video stream #{v.Index} ===");
            sb.AppendLine($"코덱 / Codec           : {v.Codec} ({v.CodecLongName})");
            sb.AppendLine($"프로파일 / Profile     : {v.ProfileLevelText}");
            sb.AppendLine($"해상도 / Resolution    : {v.ResolutionText}");
            sb.AppendLine($"화면비 / Aspect        : {v.AspectRatio}");
            sb.AppendLine($"프레임레이트 / FPS     : {v.FpsText} ({v.FpsModeText})");
            sb.AppendLine($"비트레이트 / Bitrate   : {v.BitrateText}");
            sb.AppendLine($"총 프레임 / Frames     : {v.TotalFrames:N0}{(v.TotalFramesEstimated ? " (추정/estimated)" : string.Empty)}");
            sb.AppendLine($"색공간 / Color         : {v.ColorSpace} / {v.ColorRange} / {v.ColorTransfer}");
            sb.AppendLine($"픽셀 포맷 / Pixel      : {v.PixelFormat}");
            sb.AppendLine($"회전 / Rotation        : {v.Rotation}°");
            sb.AppendLine();
        }

        foreach (var a in AudioStreams)
        {
            sb.AppendLine($"=== 오디오 스트림 / Audio stream #{a.Index} ===");
            sb.AppendLine($"코덱 / Codec           : {a.Codec}");
            sb.AppendLine($"샘플레이트 / Rate      : {a.SampleRateText}");
            sb.AppendLine($"채널 / Channels        : {a.ChannelsText} ({a.ChannelLayout})");
            sb.AppendLine($"비트레이트 / Bitrate   : {a.BitrateText}");
            sb.AppendLine();
        }

        sb.AppendLine("=== 부가 데이터 / Additional data ===");
        sb.AppendLine($"GPS 텍스트 트랙        : {(HasGps ? "있음 / present" : "없음 / absent")}");
        sb.AppendLine($"G-Sensor 트랙          : {(HasGSensor ? "있음 / present" : "없음 / absent")}");
        foreach (var d in DataStreams)
            sb.AppendLine($"Data track #{d.Index}    : {d.Description} / {d.Codec} ({d.CodecTag})");

        if (!string.IsNullOrWhiteSpace(MediaInfoText))
        {
            sb.AppendLine();
            sb.AppendLine("=== MediaInfo ===");
            sb.AppendLine(MediaInfoText);
        }

        return sb.ToString();
    }
}

public sealed class FormatProbeResult
{
    public string FilePath { get; init; } = string.Empty;
    public string Extension { get; init; } = string.Empty;
    public string MagicHex { get; init; } = string.Empty;
    public bool IsSupported { get; init; }
    public bool RequiresPreprocessing { get; init; }
    public bool IsRawElementaryStream { get; init; }
    public bool IsProprietaryContainer { get; init; }
    public string SuggestedDemuxer { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
}

public sealed class ProcessingProgress
{
    public double Percent { get; init; }
    public string StatusKey { get; init; } = "L.Processing";
    public string Detail { get; init; } = string.Empty;

    public override string ToString() => $"{Percent:0}% {Detail}";
}

public sealed class ProcessingResult
{
    public string OutputPath { get; init; } = string.Empty;
    public bool Success { get; init; }
    public bool UsedCarving { get; init; }
    public bool UsedRemux { get; init; }
    public int ExtractedChannels { get; init; }
    public string Message { get; init; } = string.Empty;
}
