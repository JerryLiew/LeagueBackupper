﻿﻿﻿using System.IO.Compression;
using LeagueBackupper.Core.MultiChunkFileDataStorage.DataBlock;

namespace LeagueBackupper.Core.DataBlock;

using LeagueBackupper.Core.Diagnostics;

public class ZipChunkDataProvider : ChunkDataProvider, IDisposable
{
    private readonly ZipArchive _zipArchive;
    private string _zipPath;
    private Stream _zipStream;
    private readonly Dictionary<string, ZipArchiveEntry> _entryMap;

    public ZipChunkDataProvider(string zipPath, string statisticsCategory = "zip.read", ReadWindowCache? readCache = null)
    {
        using var timing = PerformanceStatistics.Current?.Measure("extract.zipProviderInit");
        _zipPath = zipPath;
        _zipStream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (readCache != null)
        {
            if (PerformanceStatistics.Current is { } physicalStatistics)
                _zipStream = physicalStatistics.Track(_zipStream, "zip.file.read", zipPath);
            _zipStream = new WindowedReadStream(_zipStream, readCache);
        }
        if (PerformanceStatistics.Current is { } statistics)
            _zipStream = statistics.Track(_zipStream, readCache == null ? statisticsCategory : "zip.logical.read", zipPath);
        _zipArchive = new ZipArchive(_zipStream, ZipArchiveMode.Read);
        // Getting entries via ZipArchive.GetEntry() is O(N); build an O(1) lookup once.
        _entryMap = _zipArchive.Entries.ToDictionary(entry => entry.Name);
        PerformanceStatistics.Current?.Add("zip.providerInitializations");
        PerformanceStatistics.Current?.Add("zip.directoryEntriesLoaded", _entryMap.Count);
    }

    public override void Dispose()
    {
        _zipArchive.Dispose();
        _zipStream.Dispose();
    }

    public override  Stream OpenRead(string hash)
    {
        using var timing = PerformanceStatistics.Current?.Measure("extract.zipEntryOpen");
        PerformanceStatistics.Current?.Add("zip.entriesOpened");
        // string hashString = Utils.GetHashString(hash);
        ZipArchiveEntry zipArchiveEntry = _entryMap[hash];
        Stream stream = zipArchiveEntry.Open();
        return stream;
    }


    public override bool TryGetDataBlockInfo(string hash, out DataBlockInfo? dataBlockInfo)
    {
        if (!_entryMap.TryGetValue(hash, out var entry))
        {
            dataBlockInfo = null;
            return false;
        }

        long entryCompressedLength = entry.CompressedLength;
        dataBlockInfo = new DataBlockInfo(hash, entryCompressedLength);
        return true;
    }

    public override List<DataBlockInfo> GetAllDataBlockInfo()
    {
        return _entryMap.Values
            .Select(entry => new DataBlockInfo(entry.Name, entry.CompressedLength))
            .ToList();
    }
}