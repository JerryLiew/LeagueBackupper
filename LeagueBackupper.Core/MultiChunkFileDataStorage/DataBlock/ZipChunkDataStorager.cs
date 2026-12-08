﻿﻿﻿using System.IO.Compression;

namespace LeagueBackupper.Core.DataBlock;

using LeagueBackupper.Core.Diagnostics;

public class ZipChunkDataStorager : ChunkDataStorager, IDisposable
{
    private ZipArchive? _zipArchive;
    private string? _zipPath;
    private Stream? _zipStream;
    private readonly string _rootFolder;
    private byte[]? _writeBuffer;

    public ZipChunkDataStorager(string rootFolder)
    {
        if (!Directory.Exists(rootFolder))
        {
            Directory.CreateDirectory(rootFolder);
        }
        _rootFolder = rootFolder;
    }

    public override void Init(string patchVersion)
    {
        _zipPath = Path.Combine(_rootFolder,$"{patchVersion}.zip");
        _zipStream = File.Create(_zipPath);
        if (PerformanceStatistics.Current is { } statistics)
            _zipStream = statistics.Track(_zipStream, "zip.write", _zipPath);
        _zipArchive = new ZipArchive(_zipStream, ZipArchiveMode.Create);
    }

    public override string Write(string hash, Stream stream)
    {
        using var timing = PerformanceStatistics.Current?.Measure("backup.zipEntryWrite");
        PerformanceStatistics.Current?.Add("zip.entriesCreated");
        if (_writeBuffer == null)
        {
            _writeBuffer = new byte[1024 * 1024];
            PerformanceStatistics.Current?.Add("allocation.zipWriteBuffers");
            PerformanceStatistics.Current?.Add("allocation.zipWriteBufferBytes", _writeBuffer.Length);
        }
        byte[] buffer = _writeBuffer;
        // string hashString = Utils.GetHashString(hash);
        ZipArchiveEntry entry = _zipArchive.CreateEntry(hash, CompressionLevel.NoCompression);
        using Stream entryStream = entry.Open();
        int readCnt = 0;
        Span<byte> buffSpan = buffer.AsSpan();
        // while ((readCnt = stream.Read(buffer, 0, buffer.Length)) > 0)
        while (true)
        {
            readCnt = stream.Read(buffSpan);
            if (readCnt == 0)
                break;
            entryStream.Write(buffer.AsSpan(0, readCnt));
        }

        // No per-entry Flush here: ZipArchive handles buffering and flushing once at
        // Stream disposal. Flushing on every small chunk causes excessive I/O.
        return _zipPath + $"/{hash}";
    }

    public override void Flush()
    {
        Dispose();
    }

    public void Dispose()
    {
        using var timing = PerformanceStatistics.Current?.Measure("backup.zipFinalize");
        _zipArchive!.Dispose();
    }
}