using System.Security.Cryptography;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFile;

namespace LeagueBackupper.Core;

public sealed record PreparedBackupFile(string Hash, long Length, long LastWriteUtcTicks,
    IReadOnlyList<ChunkInfo> Chunks, IReadOnlyList<string> Kinds);

public static class CombinedFileHasher
{
    public static PreparedBackupFile Compute(Stream input, long length,
        IReadOnlyList<(long offset, long len, string kind)> segments, long lastWriteUtcTicks = 0)
    {
        using var timing = PerformanceStatistics.Current?.Measure("backup.combinedHash");
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var block = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = new byte[1024 * 1024];
        var chunks = new List<ChunkInfo>(); var kinds = new List<string>();
        long position = 0;
        input.Seek(0, SeekOrigin.Begin);
        foreach (var segment in segments)
        {
            if (segment.offset != position || segment.len < 0 || segment.len > length - position)
                throw new InvalidDataException("WAD segments must cover the file exactly in byte order.");
            long remaining = segment.len;
            while (remaining > 0)
            {
                int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read == 0) throw new EndOfStreamException("Source truncated during combined hashing.");
                whole.AppendData(buffer, 0, read); block.AppendData(buffer, 0, read);
                remaining -= read;
            }
            chunks.Add(new ChunkInfo { Offset = position, Length = segment.len,
                Hash = Convert.ToHexString(block.GetHashAndReset()).ToLowerInvariant() });
            kinds.Add(segment.kind); position += segment.len;
        }
        if (position != length || input.ReadByte() != -1) throw new InvalidDataException("Source length changed or invalid WAD coverage.");
        return new(Convert.ToHexString(whole.GetHashAndReset()).ToLowerInvariant(), length, lastWriteUtcTicks, chunks, kinds);
    }
}