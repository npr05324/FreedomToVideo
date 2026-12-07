using System.Buffers;
using System.Security.Cryptography;
using FreedomToVideo.Models;
using FreedomToVideo.Services;

namespace FreedomToVideo.Media;

public sealed class NalCarvingResult
{
    public List<string> ChannelFiles { get; } = new();
    public bool IsHevc { get; set; }
    public long NalUnits { get; set; }
    public long IdrFrames { get; set; }
    public long SpsCount { get; set; }
    public long PpsCount { get; set; }
    public long BytesWritten { get; set; }
    public bool Success => ChannelFiles.Count > 0 && NalUnits > 0;
}

/// <summary>
/// Streaming H.264/HEVC Annex-B carver. It scans for 00 00 01 / 00 00 00 01 start codes,
/// keeps SPS/PPS/IDR and slice NAL units, and separates interleaved channels when their
/// SPS parameter sets differ (front/rear/interior cameras frequently use different SPS).
/// All I/O is read-only on the source; output is written to a temporary directory.
/// </summary>
public sealed class NalUnitCarver
{
    private const int BufferSize = 4 * 1024 * 1024;
    private const int MaxChannels = 4;
    private const int MaxNalSize = 16 * 1024 * 1024;
    private static readonly byte[] StartCode3 = { 0, 0, 1 };

    private enum CodecKind { Unknown, H264, Hevc }

    public async Task<NalCarvingResult> CarveAsync(
        string inputPath,
        string outputDirectory,
        IProgress<ProcessingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var result = new NalCarvingResult();

        var channelStreams = new List<FileStream?>();
        var spsToChannel = new Dictionary<string, int>(StringComparer.Ordinal);
        var channelPaths = new List<string?>();
        var currentSpsHash = string.Empty;
        CodecKind codec = CodecKind.Unknown;

        await using var input = new FileStream(
            inputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize + 8);
        int leftover = 0;
        long totalRead = 0;
        long lastProgress = -1;
        bool oversized = false;
        using var current = new MemoryStream(1024 * 1024);

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = await input.ReadAsync(buffer.AsMemory(leftover, BufferSize), cancellationToken).ConfigureAwait(false);
                int available = leftover + read;
                if (available == 0) break;

                if (read == 0)
                {
                    int tailPos = 0;
                    while (tailPos < available)
                    {
                        int start = FindStartCode(buffer, tailPos, available, out int scLength);
                        if (start < 0)
                        {
                            AppendCurrent(buffer.AsSpan(tailPos, available - tailPos));
                            break;
                        }
                        if (start > tailPos) AppendCurrent(buffer.AsSpan(tailPos, start - tailPos));
                        if (current.Length > 0 && !oversized) FlushNal();
                        oversized = false;
                        current.SetLength(0);
                        AppendCurrent(buffer.AsSpan(start, scLength));
                        tailPos = start + scLength;
                    }
                    break;
                }

                if (available <= 4)
                {
                    leftover = available;
                    continue;
                }

                totalRead += read;
                int limit = available - 4;
                int pos = 0;

                while (pos < limit)
                {
                    int start = FindStartCode(buffer, pos, limit, out int scLength);
                    if (start < 0)
                    {
                        // Preserve up to 3 trailing 0x00 bytes before limit so split 00 00 | 01 start codes aren't broken.
                        int flushEnd = limit;
                        while (flushEnd > pos && (limit - flushEnd) < 3 && buffer[flushEnd - 1] == 0x00)
                            flushEnd--;
                        if (flushEnd > pos)
                            AppendCurrent(buffer.AsSpan(pos, flushEnd - pos));
                        pos = flushEnd;
                        break;
                    }

                    if (start > pos) AppendCurrent(buffer.AsSpan(pos, start - pos));
                    if (current.Length > 0 && !oversized) FlushNal();
                    oversized = false;
                    current.SetLength(0);
                    AppendCurrent(buffer.AsSpan(start, scLength));
                    pos = start + scLength;
                }

                // If the loop exited cleanly via FindStartCode near limit, hold back any trailing zeros after pos up to limit.
                int tailStart = Math.Min(pos, limit);
                leftover = available - tailStart;
                if (leftover > 0)
                    Buffer.BlockCopy(buffer, tailStart, buffer, 0, leftover);

                long fileLength = Math.Max(1, input.Length);
                long percent = totalRead * 100 / fileLength;
                if (progress is not null && percent != lastProgress && percent % 2 == 0)
                {
                    lastProgress = percent;
                    progress.Report(new ProcessingProgress
                    {
                        Percent = Math.Min(45, percent * 0.45),
                        StatusKey = "L.Carving",
                        Detail = $"NAL {result.NalUnits:N0} · IDR {result.IdrFrames:N0} · {percent}%"
                    });
                }
            }

            if (current.Length > 0 && !oversized) FlushNal();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            foreach (var stream in channelStreams)
            {
                if (stream is null) continue;
                try
                {
                    await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch { /* best effort */ }
                finally
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        for (int i = 0; i < channelPaths.Count; i++)
        {
            string? path = channelPaths[i];
            if (path is null) continue;
            var fi = new FileInfo(path);
            if (fi.Exists && fi.Length > 0)
            {
                result.ChannelFiles.Add(path);
                result.BytesWritten += fi.Length;
            }
            else if (fi.Exists)
            {
                try { fi.Delete(); } catch { /* best effort */ }
            }
        }

        result.IsHevc = codec == CodecKind.Hevc;
        AppLog.Info($"NAL carving: {result.NalUnits} NALs, {result.IdrFrames} IDR, " +
                    $"{result.ChannelFiles.Count} channel(s), {result.BytesWritten:N0} bytes");

        progress?.Report(new ProcessingProgress
        {
            Percent = 45,
            StatusKey = "L.Carving",
            Detail = $"NAL {result.NalUnits:N0} · IDR {result.IdrFrames:N0} · {result.ChannelFiles.Count}ch"
        });
        return result;

        void AppendCurrent(ReadOnlySpan<byte> slice)
        {
            if (oversized || slice.IsEmpty) return;
            if (current.Length + slice.Length > MaxNalSize)
            {
                oversized = true;
                current.SetLength(0);
                return;
            }
            current.Write(slice);
        }

        void FlushNal()
        {
            ReadOnlySpan<byte> data = current.GetBuffer().AsSpan(0, (int)current.Length);
            int scLen = StartCodeLength(data);
            if (scLen <= 0 || data.Length <= scLen)
            {
                current.SetLength(0);
                return;
            }

            byte header = data[scLen];
            if (codec == CodecKind.Unknown)
            {
                int h264Type = header & 0x1F;
                int hevcType = (header >> 1) & 0x3F;
                if ((header & 0x80) == 0 && hevcType is 32 or 33 && data.Length > scLen + 1 && (data[scLen + 1] & 0x07) != 0)
                    codec = CodecKind.Hevc;
                else if (h264Type == 7)
                    codec = CodecKind.H264;
            }

            int nalType = codec == CodecKind.Hevc
                ? (header >> 1) & 0x3F
                : header & 0x1F;

            bool isSps = codec == CodecKind.Hevc ? nalType == 33 : nalType == 7;
            bool isPps = codec == CodecKind.Hevc ? nalType == 34 : nalType == 8;
            bool isIdr = codec == CodecKind.Hevc ? nalType is >= 16 and <= 21 : nalType == 5;
            bool isVps = codec == CodecKind.Hevc && nalType == 32;

            if (isSps)
            {
                string hash = Convert.ToHexString(SHA256.HashData(data[(scLen + 1)..])).Substring(0, 16);
                if (!spsToChannel.TryGetValue(hash, out int channel))
                {
                    channel = spsToChannel.Count;
                    if (channel >= MaxChannels) channel = 0;
                    spsToChannel[hash] = channel;
                    EnsureChannel(channel);
                }
                currentSpsHash = hash;
                result.SpsCount++;
                Write(data, channel);
            }
            else if (isVps || isPps)
            {
                result.PpsCount += isPps ? 1 : 0;
                Write(data, CurrentChannel());
            }
            else
            {
                // Keep VCL, SEI and AUD units. Filler / reserved data is ignored.
                bool keep = codec == CodecKind.Hevc
                    ? nalType is (>= 0 and <= 9) or (>= 16 and <= 24) or 35 or 39 or 40
                    : nalType is 1 or 2 or 3 or 4 or 5 or 6 or 9 or 10 or 11;
                if (keep) Write(data, CurrentChannel());
            }

            if (isIdr) result.IdrFrames++;
            result.NalUnits++;
            current.SetLength(0);
        }

        int CurrentChannel()
        {
            if (!string.IsNullOrEmpty(currentSpsHash) && spsToChannel.TryGetValue(currentSpsHash, out int channel))
                return channel;
            EnsureChannel(0);
            return 0;
        }

        void Write(ReadOnlySpan<byte> data, int channel)
        {
            EnsureChannel(channel);
            var stream = channelStreams[channel];
            if (stream is null) return;
            stream.Write(data);
        }

        void EnsureChannel(int channel)
        {
            while (channelStreams.Count <= channel)
            {
                channelStreams.Add(null);
                channelPaths.Add(null);
            }
            if (channelStreams[channel] is not null) return;

            string extension = codec == CodecKind.Hevc ? "hevc" : "h264";
            string path = Path.Combine(outputDirectory, $"channel_{channel + 1}.{extension}");
            channelStreams[channel] = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024,
                FileOptions.SequentialScan);
            channelPaths[channel] = path;
            AppLog.Info("Carved channel " + (channel + 1) + " -> " + path);
        }
    }

    private static int FindStartCode(byte[] buffer, int start, int limit, out int length)
    {
        length = 0;
        if (limit - start < 3) return -1;
        int rel = buffer.AsSpan(start, limit - start).IndexOf(StartCode3);
        if (rel < 0) return -1;
        int index = start + rel;
        if (index > start && buffer[index - 1] == 0)
        {
            length = 4;
            return index - 1;
        }
        length = 3;
        return index;
    }

    private static int StartCodeLength(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1) return 4;
        if (data.Length >= 3 && data[0] == 0 && data[1] == 0 && data[2] == 1) return 3;
        return 0;
    }

    /// <summary>
    /// Recovers length-prefixed AVCC/HVCC NAL units from truncated MP4/MOV files whose
    /// moov atom was lost or corrupted before closing. Reads sequentially inside mdat
    /// using a 2-step length-chain validator and emits standard Annex-B bitstreams.
    /// </summary>
    public async Task<NalCarvingResult> CarveMp4MdatAsync(
        string inputPath,
        string outputDirectory,
        IProgress<ProcessingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var result = new NalCarvingResult();

        await using var input = new FileStream(
            inputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            BufferSize, FileOptions.SequentialScan);

        long fileLen = input.Length;
        if (fileLen < 16) return result;

        // Locate mdat payload offset by walking top-level ISO-BMFF boxes when present.
        long scanStart = 0;
        long pos = 0;
        byte[] boxHeader = new byte[16];
        while (pos + 8 <= fileLen && pos < 64L * 1024 * 1024)
        {
            input.Position = pos;
            if (input.Read(boxHeader, 0, 8) < 8) break;
            uint size32 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(boxHeader.AsSpan(0, 4));
            string boxType = System.Text.Encoding.ASCII.GetString(boxHeader, 4, 4);
            long boxSize = size32;
            int headerLen = 8;
            if (size32 == 1 && pos + 16 <= fileLen)
            {
                if (input.Read(boxHeader, 8, 8) < 8) break;
                boxSize = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(boxHeader.AsSpan(8, 8));
                headerLen = 16;
            }
            else if (size32 == 0)
            {
                boxSize = fileLen - pos;
            }

            if (boxType == "mdat")
            {
                scanStart = pos + headerLen;
                break;
            }
            if (boxSize < headerLen || pos + boxSize > fileLen) break;
            pos += boxSize;
        }

        // Scan mdat (or entire file if mdat header was overwritten) in bounded windows.
        long offset = scanStart;
        byte[] window = ArrayPool<byte>.Shared.Rent(BufferSize);
        byte[] startCode = { 0, 0, 0, 1 };
        FileStream? outStream = null;
        string? outPath = null;
        CodecKind codec = CodecKind.Unknown;

        try
        {
            while (offset + 8 < fileLen)
            {
                cancellationToken.ThrowIfCancellationRequested();
                input.Position = offset;
                int read = await input.ReadAsync(window.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false);
                if (read < 8) break;

                int i = 0;
                int safeLimit = read - 8;
                while (i < safeLimit)
                {
                    uint len = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(window.AsSpan(i, 4));
                    if (len < 2 || len > 4 * 1024 * 1024 || offset + i + 4 + len > fileLen)
                    {
                        i++;
                        continue;
                    }

                    byte h0 = window[i + 4];
                    if ((h0 & 0x80) != 0)
                    {
                        i++;
                        continue;
                    }

                    // Validate next sequential length or IDR/SPS/PPS header to suppress false positives.
                    bool hasNextChain = false;
                    if (i + 8 + len <= read)
                    {
                        uint nextLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(window.AsSpan(i + 4 + (int)len, 4));
                        hasNextChain = nextLen >= 2 && nextLen <= 4 * 1024 * 1024 && (offset + i + 8 + len + nextLen <= fileLen);
                    }

                    int h264Type = h0 & 0x1F;
                    int hevcType = (h0 >> 1) & 0x3F;
                    bool looksH264 = h264Type is 1 or 5 or 6 or 7 or 8;
                    bool looksHevc = i + 5 < read && (window[i + 5] & 0x07) != 0 &&
                                     hevcType is (>= 0 and <= 9) or (>= 16 and <= 21) or 32 or 33 or 34 or 39;

                    if (!looksH264 && !looksHevc)
                    {
                        i++;
                        continue;
                    }

                    // Require chained framing unless we already locked codec and encounter an SPS/IDR/slice.
                    if (codec == CodecKind.Unknown && !hasNextChain)
                    {
                        i++;
                        continue;
                    }

                    if (codec == CodecKind.Unknown)
                    {
                        if ((h0 & 0x80) == 0 && i + 5 < read && (window[i + 5] & 0x07) != 0 && hevcType is 32 or 33)
                            codec = CodecKind.Hevc;
                        else if ((h0 & 0x80) == 0 && h264Type == 7)
                            codec = CodecKind.H264;
                        else if (looksHevc && !looksH264)
                            codec = CodecKind.Hevc;
                        else if (looksH264 && h264Type is 5 or 7 or 8 && !looksHevc)
                            codec = CodecKind.H264;
                        else
                        {
                            i++;
                            continue;
                        }
                    }

                    int nalType = codec == CodecKind.Hevc ? hevcType : h264Type;
                    bool keep = codec == CodecKind.Hevc
                        ? nalType is (>= 0 and <= 9) or (>= 16 and <= 21) or 32 or 33 or 34 or 39
                        : nalType is 1 or 5 or 6 or 7 or 8;

                    if (!keep)
                    {
                        i++;
                        continue;
                    }

                    if (outStream is null)
                    {
                        string ext = codec == CodecKind.Hevc ? "hevc" : "h264";
                        outPath = Path.Combine(outputDirectory, $"channel_1_mdat.{ext}");
                        outStream = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 512 * 1024, FileOptions.SequentialScan);
                    }

                    bool isIdr = codec == CodecKind.Hevc ? nalType is >= 16 and <= 21 : nalType == 5;
                    bool isSps = codec == CodecKind.Hevc ? nalType == 33 : nalType == 7;
                    bool isPps = codec == CodecKind.Hevc ? nalType == 34 : nalType == 8;

                    outStream.Write(startCode, 0, 4);
                    if (i + 4 + len <= read)
                    {
                        outStream.Write(window, i + 4, (int)len);
                    }
                    else
                    {
                        long absPayload = offset + i + 4;
                        int firstPart = read - (i + 4);
                        outStream.Write(window, i + 4, firstPart);
                        long remaining = len - firstPart;
                        byte[] spill = ArrayPool<byte>.Shared.Rent(65536);
                        try
                        {
                            input.Position = absPayload + firstPart;
                            while (remaining > 0)
                            {
                                int chunk = await input.ReadAsync(spill.AsMemory(0, (int)Math.Min(spill.Length, remaining)), cancellationToken).ConfigureAwait(false);
                                if (chunk <= 0) break;
                                outStream.Write(spill, 0, chunk);
                                remaining -= chunk;
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(spill);
                        }
                        if (isIdr) result.IdrFrames++;
                        if (isSps) result.SpsCount++;
                        if (isPps) result.PpsCount++;
                        result.NalUnits++;
                        offset = absPayload + len;
                        break;
                    }

                    if (isIdr) result.IdrFrames++;
                    if (isSps) result.SpsCount++;
                    if (isPps) result.PpsCount++;
                    result.NalUnits++;
                    i += 4 + (int)len;
                }

                if (i >= safeLimit)
                {
                    offset += i;
                }

                progress?.Report(new ProcessingProgress
                {
                    Percent = Math.Min(45, offset * 45.0 / Math.Max(1, fileLen)),
                    StatusKey = "L.Carving",
                    Detail = $"mdat NAL {result.NalUnits:N0} · IDR {result.IdrFrames:N0}"
                });
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(window);
            if (outStream is not null)
            {
                try { await outStream.FlushAsync(CancellationToken.None).ConfigureAwait(false); }
                catch { /* best effort */ }
                finally { await outStream.DisposeAsync().ConfigureAwait(false); }
            }
        }

        if (outPath is not null && File.Exists(outPath) && new FileInfo(outPath).Length > 0 && result.NalUnits > 0)
        {
            result.ChannelFiles.Add(outPath);
            result.BytesWritten = new FileInfo(outPath).Length;
            result.IsHevc = codec == CodecKind.Hevc;
        }
        return result;
    }
}
