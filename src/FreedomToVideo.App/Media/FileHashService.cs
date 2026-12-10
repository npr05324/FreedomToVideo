using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.Media;

public sealed record FileHashes(string Md5, string Sha256, long BytesRead);

/// <summary>
/// Computes MD5 and SHA-256 in a single read-only pass. The source file is opened with
/// FileAccess.Read and FileShare.Read so evidence files can never be modified or locked exclusively.
/// </summary>
public static class FileHashService
{
    public static async Task<FileHashes> ComputeAsync(
        string filePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var fi = new FileInfo(filePath);
        long length = fi.Exists ? fi.Length : 0;
        int bufferSize = length switch
        {
            < 50L * 1024 * 1024 => 256 * 1024,
            < 500L * 1024 * 1024 => 1024 * 1024,
            _ => 2 * 1024 * 1024
        };

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: bufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        long total = 0;
        if (length <= 0) length = stream.Length;
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false)) > 0)
            {
                md5.AppendData(buffer, 0, read);
                sha256.AppendData(buffer, 0, read);
                total += read;
                if (progress is not null && length > 0)
                    progress.Report(total * 100d / length);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return new FileHashes(
            Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant(),
            total);
    }

    public static string QuickFingerprint(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            string seed = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
            return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        }
        catch
        {
            return Guid.NewGuid().ToString("N")[..16];
        }
    }

    public static string? FindSidecarForMedia(string mediaPath)
    {
        if (string.IsNullOrWhiteSpace(mediaPath)) return null;
        string? dir = Path.GetDirectoryName(mediaPath);
        string stem = Path.GetFileNameWithoutExtension(mediaPath);
        string[] candidates =
        {
            string.IsNullOrEmpty(dir) ? stem + "_integrity.txt" : Path.Combine(dir, stem + "_integrity.txt"),
            mediaPath + "_integrity.txt",
            string.IsNullOrEmpty(dir) ? stem + "_repair_report.txt" : Path.Combine(dir, stem + "_repair_report.txt"),
            mediaPath + ".sha256",
            string.IsNullOrEmpty(dir) ? stem + ".sha256" : Path.Combine(dir, stem + ".sha256"),
            mediaPath + ".md5",
            string.IsNullOrEmpty(dir) ? stem + ".md5" : Path.Combine(dir, stem + ".md5")
        };
        foreach (string c in candidates)
        {
            if (File.Exists(c)) return c;
        }
        return null;
    }

    public static HashVerificationResult VerifyAgainstExpected(FileHashes actual, string expectedOrSidecarPath)
    {
        if (string.IsNullOrWhiteSpace(expectedOrSidecarPath))
            return new HashVerificationResult(false, "SHA-256", string.Empty, actual.Sha256, LanguageManager.Pick("빈 입력", "empty input"), LanguageManager.Pick("검증할 해시값 또는 확인서 파일이 비어 있습니다.", "There is no hash or integrity record to verify."));

        string trimmed = expectedOrSidecarPath.Trim();
        if (File.Exists(trimmed))
        {
            long len = new FileInfo(trimmed).Length;
            if (len > 512 * 1024)
                return new HashVerificationResult(false, "SHA-256", string.Empty, actual.Sha256, Path.GetFileName(trimmed), LanguageManager.Pick("사이드카 파일 크기(512KB) 초과로 판독을 거부했습니다.", "The record file is larger than 512 KB, so it wasn't read."));

            string content = File.ReadAllText(trimmed);
            var shaCandidates = new List<(string Label, string Hex)>();
            var md5Candidates = new List<(string Label, string Hex)>();

            foreach (string rawLine in content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                System.Text.RegularExpressions.Match shaMatch = System.Text.RegularExpressions.Regex.Match(rawLine, @"(?<![A-Fa-f0-9])[A-Fa-f0-9]{64}(?![A-Fa-f0-9])");
                if (shaMatch.Success)
                    shaCandidates.Add((ExtractLabel(rawLine), shaMatch.Value.ToLowerInvariant()));

                System.Text.RegularExpressions.Match md5Match = System.Text.RegularExpressions.Regex.Match(rawLine, @"(?<![A-Fa-f0-9])[A-Fa-f0-9]{32}(?![A-Fa-f0-9])");
                if (md5Match.Success)
                    md5Candidates.Add((ExtractLabel(rawLine), md5Match.Value.ToLowerInvariant()));
            }

            string fileName = Path.GetFileName(trimmed);
            if (shaCandidates.Count > 0)
            {
                // Prefer matching derived/exported/repaired entry if present, otherwise any recorded SHA-256 line.
                var ordered = shaCandidates
                    .OrderByDescending(c => c.Label.Contains("반출", StringComparison.Ordinal) || c.Label.Contains("복구", StringComparison.Ordinal))
                    .ToList();

                foreach (var c in ordered)
                {
                    if (string.Equals(c.Hex, actual.Sha256, StringComparison.OrdinalIgnoreCase))
                        return new HashVerificationResult(true, "SHA-256", c.Hex, actual.Sha256, $"{fileName} ({c.Label})", LanguageManager.Pick($"SHA-256 일치 ({c.Label})", $"SHA-256 matches ({c.Label})"));
                }
                return new HashVerificationResult(false, "SHA-256", ordered[0].Hex, actual.Sha256, $"{fileName} ({ordered[0].Label})", LanguageManager.Pick($"SHA-256 불일치! 예상={ordered[0].Hex[..12]}..., 실제={actual.Sha256[..12]}...", $"SHA-256 does not match! expected={ordered[0].Hex[..12]}..., actual={actual.Sha256[..12]}..."));
            }

            if (md5Candidates.Count > 0)
            {
                foreach (var c in md5Candidates)
                {
                    if (string.Equals(c.Hex, actual.Md5, StringComparison.OrdinalIgnoreCase))
                        return new HashVerificationResult(true, "MD5", c.Hex, actual.Md5, $"{fileName} ({c.Label})", LanguageManager.Pick($"MD5 일치 ({c.Label})", $"MD5 matches ({c.Label})"));
                }
                return new HashVerificationResult(false, "MD5", md5Candidates[0].Hex, actual.Md5, $"{fileName} ({md5Candidates[0].Label})", LanguageManager.Pick($"MD5 불일치! 예상={md5Candidates[0].Hex}, 실제={actual.Md5}", $"MD5 does not match! expected={md5Candidates[0].Hex}, actual={actual.Md5}"));
            }

            return new HashVerificationResult(false, "SHA-256", string.Empty, actual.Sha256, fileName, LanguageManager.Pick($"{fileName}에서 SHA-256/MD5 16진수 해시를 찾지 못했습니다.", $"No SHA-256/MD5 hex hash found in {fileName}."));
        }

        string hexOnly = System.Text.RegularExpressions.Regex.Replace(trimmed, @"^0x|\s+|-", string.Empty, System.Text.RegularExpressions.RegexOptions.IgnoreCase).ToLowerInvariant();
        if (hexOnly.Length == 64 && System.Text.RegularExpressions.Regex.IsMatch(hexOnly, "^[0-9a-f]{64}$"))
        {
            bool match = string.Equals(hexOnly, actual.Sha256, StringComparison.OrdinalIgnoreCase);
            return new HashVerificationResult(
                match, "SHA-256", hexOnly, actual.Sha256, LanguageManager.Pick("직접 입력", "typed in"),
                match ? LanguageManager.Pick("SHA-256 일치 확인", "SHA-256 matches") : LanguageManager.Pick($"SHA-256 불일치! 입력={hexOnly[..12]}..., 실제={actual.Sha256[..12]}...", $"SHA-256 does not match! entered={hexOnly[..12]}..., actual={actual.Sha256[..12]}..."));
        }
        if (hexOnly.Length == 32 && System.Text.RegularExpressions.Regex.IsMatch(hexOnly, "^[0-9a-f]{32}$"))
        {
            bool match = string.Equals(hexOnly, actual.Md5, StringComparison.OrdinalIgnoreCase);
            return new HashVerificationResult(
                match, "MD5", hexOnly, actual.Md5, LanguageManager.Pick("직접 입력", "typed in"),
                match ? LanguageManager.Pick("MD5 일치 확인", "MD5 matches") : LanguageManager.Pick($"MD5 불일치! 입력={hexOnly}, 실제={actual.Md5}", $"MD5 does not match! entered={hexOnly}, actual={actual.Md5}"));
        }

        return new HashVerificationResult(false, "UNKNOWN", trimmed, actual.Sha256, LanguageManager.Pick("형식 오류", "invalid format"), LanguageManager.Pick("유효한 SHA-256(64자), MD5(32자) 또는 확인서 경로가 아닙니다.", "This isn't a valid SHA-256 (64 characters), MD5 (32 characters) or record file path."));
    }

    private static string ExtractLabel(string line)
    {
        int colon = line.IndexOf(':');
        if (colon > 0)
        {
            string lbl = line[..colon].Trim();
            if (lbl.Length > 0 && lbl.Length <= 24) return lbl;
        }
        return LanguageManager.Pick("기록 해시", "recorded hash");
    }
}

public sealed record HashVerificationResult(
    bool IsMatch,
    string Algorithm,
    string ExpectedHex,
    string ActualHex,
    string SourceDescription,
    string Summary);
