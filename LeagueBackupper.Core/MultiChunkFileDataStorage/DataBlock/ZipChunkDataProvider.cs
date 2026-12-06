﻿﻿﻿using System.IO.Compression;
using LeagueBackupper.Core.MultiChunkFileDataStorage.DataBlock;

namespace LeagueBackupper.Core.DataBlock;

public class ZipChunkDataProvider : ChunkDataProvider, IDisposable
{
    private readonly ZipArchive _zipArchive;
    private string _zipPath;
    private Stream _zipStream;
    private readonly Dictionary<string, ZipArchiveEntry> _entryMap;

    public ZipChunkDataProvider(string zipPath)
    {
        _zipPath = zipPath;
        _zipStream = File.Open(zipPath, FileMode.Open);
        _zipArchive = new ZipArchive(_zipStream, ZipArchiveMode.Read);
        // Getting entries via ZipArchive.GetEntry() is O(N); build an O(1) lookup once.
        _entryMap = _zipArchive.Entries.ToDictionary(entry => entry.Name);
    }

    public void Dispose()
    {
        _zipStream.Dispose();
        _zipArchive.Dispose();
    }

    public override  Stream OpenRead(string hash)
    {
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