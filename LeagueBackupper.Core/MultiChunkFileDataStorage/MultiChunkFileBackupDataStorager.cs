﻿﻿﻿using System.Security.Cryptography;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Common.Utils;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.Pipeline.MultiChunkFileDataStorage;
using LeagueBackupper.Core.Structure;
using LeagueToolkit.Core.Wad;

namespace LeagueBackupper.Core.MultiChunkFileDataStorage;

public class DefaultPathDataStorager : PatchFileDataStorager
{
    private const string DataFolder = "Data";
    private const string MultiDataBlockPatchFileInfoFolder = "PatchFiles";
    private const string VersionFilesFilePath = "VersionFiles.json";
    private readonly ChunkDataStorager _chunkDataStorager;
    private readonly ChunkExistChecker _chunkExistChecker;
    private readonly PatchMultiChunkFileInfoManager _patchMultiChunkFileInfoManager;
    private readonly MD5 _md5;
    private List<MultiChunkFileInfo> _fileInfos = null!;
    private PatchInfo _curPatchInfo = null!;
    private byte[] _chunkBuffer = Array.Empty<byte>();
    private readonly IHistoricalFileLookup? _history;
    private readonly Dictionary<string, MultiChunkFileInfo> _validatedReuse = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rejectedReuse = new(StringComparer.Ordinal);

    public DefaultPathDataStorager(
        ChunkDataStorager chunkDataStorager,
        ChunkExistChecker chunkExistChecker,
        PatchMultiChunkFileInfoManager patchMultiChunkFileInfoManager, IHistoricalFileLookup? history = null)
    {
        _md5 = MD5.Create();
        _chunkDataStorager = chunkDataStorager;
        _chunkExistChecker = chunkExistChecker;
        _patchMultiChunkFileInfoManager = patchMultiChunkFileInfoManager;
        _history = history;
    }

    public override void Init(PatchInfo patchInfo)
    {
        _curPatchInfo = patchInfo;
        _chunkExistChecker.Init(patchInfo);
        _history?.Init(patchInfo);
        _validatedReuse.Clear(); _rejectedReuse.Clear();
        _chunkDataStorager.Init(patchInfo.PatchVersion);
        _fileInfos = new();
    }

    public override bool TryReusePatchFile(PatchFileInfo file)
    {
        if (_history == null) return false;
        using var timing = PerformanceStatistics.Current?.Measure("backup.reuseFileDefinition");
        if (!_validatedReuse.TryGetValue(file.Hash, out var definition))
        {
            if (_rejectedReuse.Contains(file.Hash) || !_history.TryGet(file.Hash, out definition) || definition == null)
                return false;
            bool valid = definition.Length == file.Length && definition.FileHash == file.Hash && definition.Chunks != null;
            long total = 0;
            if (valid)
            {
                foreach (var chunk in definition.Chunks!)
                {
                    if (chunk.Length < 0 || chunk.Length > file.Length - total || chunk.Offset != total ||
                        string.IsNullOrEmpty(chunk.Hash) || !_chunkExistChecker.Check(chunk.Hash))
                    { valid = false; break; }
                    total += chunk.Length;
                }
                valid &= total == file.Length;
            }
            if (!valid)
            {
                _rejectedReuse.Add(file.Hash);
                PerformanceStatistics.Current?.Add("history.rejectedDefinitions");
                return false;
            }
            _validatedReuse.Add(file.Hash, definition);
        }
        if (definition.Length != file.Length) return false;
        // Keep a complete definition in this version; never reference another JSON's lifetime.
        _fileInfos.Add(new MultiChunkFileInfo
        {
            FileHash = file.Hash, Length = file.Length,
            Chunks = definition.Chunks!.Select(c => new ChunkInfo { Hash = c.Hash, Length = c.Length, Offset = c.Offset }).ToList()
        });
        PerformanceStatistics.Current?.Add("history.reusedFiles");
        PerformanceStatistics.Current?.Add("history.reusedFileBytes", file.Length);
        PerformanceStatistics.Current?.Add("history.reusedChunkReferences", definition.Chunks.Count);
        return true;
    }

    public override void WritePatchFile(PatchFileInfo pf, Stream clientFileStream)
    {
        PerformanceStatistics.Current?.Add(pf.Filename.EndsWith(".wad.client") ? "files.wad" : "files.other");
        // MultiDataBlockFile? exists = _patchStorageManager.GetMultiDataBlockFile(pf.Hash);
        // if (exists != null)
        // {
        //     return;
        // }

        MultiChunkFileInfo multiChunkFileInfo = new MultiChunkFileInfo();
        multiChunkFileInfo.Length = pf.Length;
        multiChunkFileInfo.FileHash = pf.Hash;
        // string extension = Path.GetExtension(pf.Path);
        var endWithWadClient = pf.Filename.EndsWith(".wad.client");
        if (endWithWadClient)
        {
            var fileInfo = ProcessWadFile(pf, clientFileStream);
            _fileInfos.Add(fileInfo);
        }
        else
        {
            string sourcePath = clientFileStream is FileStream sourceFile ? sourceFile.Name : pf.Filename;
            Stream measured = PerformanceStatistics.Current?.Track(clientFileStream, "source.processing", sourcePath, true) ?? clientFileStream;
            var fileInfo = ProcessOtherFile(pf, measured);
            _fileInfos.Add(fileInfo);
        }
    }

    public override void Complete()
    {
        _chunkDataStorager.Flush();
        _patchMultiChunkFileInfoManager.Save(_curPatchInfo.PatchVersion, _fileInfos);
    }

    public override void WritePreparedPatchFile(PatchFileInfo file, Stream input, PreparedBackupFile prepared)
    {
        if (prepared.Hash != file.Hash || prepared.Length != file.Length || input.Length != file.Length ||
            prepared.Chunks.Count != prepared.Kinds.Count) throw new InvalidDataException("Prepared backup metadata mismatch.");
        if (input is FileStream source && File.GetLastWriteTimeUtc(source.Name).Ticks != prepared.LastWriteUtcTicks)
            throw new IOException("Source changed after combined hash: " + file.Filename);
        PerformanceStatistics.Current?.Add("files.wad");
        string path = input is FileStream fs ? fs.Name : file.Filename;
        using var measured = PerformanceStatistics.Current?.Track(input, "source.processing", path, true);
        Stream dataSource = measured ?? input;
        long position = 0;
        for (int i = 0; i < prepared.Chunks.Count; i++)
        {
            var chunk = prepared.Chunks[i];
            if (chunk.Offset != position || chunk.Length < 0 || chunk.Length > file.Length - position)
                throw new InvalidDataException("Prepared chunk coverage mismatch.");
            position += chunk.Length;
            bool exists;
            using (PerformanceStatistics.Current?.Measure("backup.dedupLookup")) exists = _chunkExistChecker.Check(chunk.Hash);
            PerformanceStatistics.Current?.Chunk(prepared.Kinds[i], chunk.Length, !exists);
            if (exists) continue;
            if (chunk.Length > int.MaxValue) throw new InvalidDataException("Unsupported WAD segment length.");
            int length = (int)chunk.Length;
            if (_chunkBuffer.Length < length)
            {
                _chunkBuffer = new byte[length];
                PerformanceStatistics.Current?.Add("allocation.explicitChunkArrays");
                PerformanceStatistics.Current?.Add("allocation.explicitChunkArrayBytes", length);
            }
            if (dataSource.Position != chunk.Offset) dataSource.Seek(chunk.Offset, SeekOrigin.Begin);
            dataSource.ReadExactly(_chunkBuffer.AsSpan(0, length));
            // Validate re-read bytes: a changing source must not write under a stale hash.
            string actual;
            using (PerformanceStatistics.Current?.Measure("backup.newChunkVerifyHash"))
                actual = Convert.ToHexString(MD5.HashData(_chunkBuffer.AsSpan(0, length))).ToLowerInvariant();
            if (actual != chunk.Hash) throw new IOException("Source chunk changed after preparation.");
            using var bytes = new MemoryStream(_chunkBuffer, 0, length, writable: false);
            string url = _chunkDataStorager.Write(chunk.Hash, bytes);
            _chunkExistChecker.Add(new ChunkInfoCacheData { ChunkHash = chunk.Hash, Url = url });
        }
        if (position != file.Length) throw new InvalidDataException("Prepared chunks do not cover file.");
        _fileInfos.Add(new MultiChunkFileInfo { FileHash = file.Hash, Length = file.Length,
            Chunks = prepared.Chunks.Select(c => new ChunkInfo { Hash = c.Hash, Length = c.Length, Offset = c.Offset }).ToList() });
    }

    #region Private Method

    class IEC : IEqualityComparer<(long, long)>
    {
        public bool Equals((long, long) x, (long, long) y)
        {
            return x.Item1 == y.Item1 && x.Item2 == y.Item2;
        }

        public int GetHashCode((long, long) obj)
        {
            return HashCode.Combine(obj.Item1, obj.Item2);
        }
    }

    public static List<(long offset, long len, string kind)> GetWadSegments(PatchFileInfo vf, Stream stream)
    {
        WadFile wadFile;
        using (PerformanceStatistics.Current?.Measure("backup.wadParse"))
            wadFile = new WadFile(stream as FileStream);
        List<(long, long)> chunksSizeInfo = new List<(long, long)>();

        foreach (var chunk in wadFile.Chunks.Values)
        {
            long chunkDataOffset = chunk.DataOffset;
            int chunkCompressedSize = chunk.CompressedSize;
            chunksSizeInfo.Add((chunkDataOffset, chunkCompressedSize));
        }

        PerformanceStatistics.Current?.Add("wad.resourceDescriptors", chunksSizeInfo.Count);
        int descriptorCount = chunksSizeInfo.Count;
        chunksSizeInfo = chunksSizeInfo.Distinct(new IEC()).ToList();
        PerformanceStatistics.Current?.Add("wad.duplicateDescriptors", descriptorCount - chunksSizeInfo.Count);
        List<(long offset, long len, string kind)> dataBlockSegmentDef = new();
        chunksSizeInfo.Sort((left, right) =>
        {
            //确保,当offset一样时, len小的在前面,具体原因看下面的note
            int offsetCompare = left.Item1.CompareTo(right.Item1);
            return offsetCompare != 0 ? offsetCompare : left.Item2.CompareTo(right.Item2);
        });
        // for (var index = 0; index < chunksSizeInfo.Count; index++)
        // {
        //     var (offset, len) = chunksSizeInfo[index];
        //     if (index == chunksSizeInfo.Count - 1)
        //     {
        //         break;
        //     }
        //
        //     var next = chunksSizeInfo[index + 1];
        //     if (offset + len > next.Item1)
        //     {
        //         if (offset != next.Item1)
        //         {
        //             Console.WriteLine("Fatal Error!!!! chunks offset overlapped!!!");
        //         }
        //     }
        // }

        for (var index = 0; index < chunksSizeInfo.Count; index++)
        {
            var (offset, len) = chunksSizeInfo[index];
            if (index == chunksSizeInfo.Count - 1)
            {
                break;
            }

            if (offset + len > chunksSizeInfo[index + 1].Item1)
            {
                if (offset != chunksSizeInfo[index + 1].Item1)
                {
                    throw new Exception("Fatal Error!!!! chunks offset overlapped!!!");
                }
            }
        }

        if (chunksSizeInfo.Count == 0)
        {
            dataBlockSegmentDef.Add((0, vf.Length, "wad.whole"));
        }
        else
        {
            var (firstOffset, firstLen) = chunksSizeInfo[0];
            var (lastOffset, lastLen) = chunksSizeInfo.Last();
            if (firstOffset != 0)
            {
                dataBlockSegmentDef.Add((0, firstOffset, "wad.header"));
            }

            //generate data block for all chunks in this wad file.
            var count = chunksSizeInfo.Count;
            for (var index = 0; index < count; index++)
            {
                var (offset, len) = chunksSizeInfo[index];
                dataBlockSegmentDef.Add((offset, len, "wad.resource"));
                if (index < count - 1)
                {
                    var (nextChunkOffset, nextChunkLen) = chunksSizeInfo[index + 1];
                    //note:前面虽然根据offset和len进行了去重,但是有时候, 会有重复的chunk块,且两个chunk块长度不一致  例如:  连续的两个 chunk1: offset: 20 ,len: 15 ,  chunk2: offset: 20 ,len: 0(空文件). ,然后就会导致, 计算chunk2 与 chunk3 之前的gap数据时, 
                    // nextChunkOffset - offset - len 这里的len是0, 从而得到错误的结果大于0.  但是实际上应该用chunk1的offset和 len计算.
                    //  解决方案是, 排序时, 先根据offset排序, 然后根据len排序.使得长的一定在后面. 从而不会错误的添加gap数据
                    var dataLenBetweenTwoChunks = nextChunkOffset - offset - len;
                    if (dataLenBetweenTwoChunks > 0)
                    {
                        dataBlockSegmentDef.Add((offset + len, dataLenBetweenTwoChunks, "wad.gap"));
                    }
                }
            }

            var lastSegmentPos = lastOffset + lastLen;
            var lastSegmentLen = vf.Length - lastSegmentPos;
            if (lastSegmentLen != 0)
            {
                dataBlockSegmentDef.Add((lastSegmentPos, lastSegmentLen, "wad.tail"));
            }
        }

        return dataBlockSegmentDef;
    }

    private MultiChunkFileInfo ProcessWadFile(PatchFileInfo vf, Stream stream)
    {
        var dataBlockSegmentDef = GetWadSegments(vf, stream);
        string sourcePath = stream is FileStream sourceFile ? sourceFile.Name : vf.Filename;
        Stream measured = PerformanceStatistics.Current?.Track(stream, "source.processing", sourcePath, true) ?? stream;
        List<ChunkInfo> dataBlockChunks = new List<ChunkInfo>();
        // dataBlockSegmentDef is sorted by offset and covers the file contiguously
        // (including inter-chunk gaps). Read the whole file once in a single
        // sequential pass instead of seeking per chunk, avoiding double reads and
        // random I/O on the backing FileStream.
        measured.Seek(0, SeekOrigin.Begin);
        foreach (var (offset, len, kind) in dataBlockSegmentDef)
        {
            if (len < 0 || len > int.MaxValue) throw new InvalidDataException("Unsupported WAD segment length.");
            int lenInt = (int)len;
            if (_chunkBuffer.Length < lenInt)
            {
                _chunkBuffer = new byte[lenInt];
                PerformanceStatistics.Current?.Add("allocation.explicitChunkArrays");
                PerformanceStatistics.Current?.Add("allocation.explicitChunkArrayBytes", lenInt);
            }
            byte[] data = _chunkBuffer;
            int readTotal = 0;
            while (readTotal < lenInt)
            {
                int readCnt = measured.Read(data, readTotal, lenInt - readTotal);
                if (readCnt <= 0)
                {
                    throw new EndOfStreamException(
                        $"Unexpected end of stream while reading chunk at offset {offset}, length {len}.");
                }

                readTotal += readCnt;
            }

            byte[] dbHash;
            using (PerformanceStatistics.Current?.Measure("backup.chunkHash"))
                dbHash = _md5.ComputeHash(data, 0, lenInt);
            string hashStr = Utils.GetHashString(dbHash);
            dataBlockChunks.Add(new ChunkInfo()
            {
                Offset = offset,
                Hash = hashStr,
                Length = len
            });
            bool exists;
            using (PerformanceStatistics.Current?.Measure("backup.dedupLookup"))
                exists = _chunkExistChecker.Check(hashStr);
            PerformanceStatistics.Current?.Chunk(kind, len, !exists);
            if (!exists)
            {
                using MemoryStream dbStream = new MemoryStream(data, 0, lenInt, writable: false);
                string url = _chunkDataStorager.Write(hashStr, dbStream);
                _chunkExistChecker.Add(new ChunkInfoCacheData() { ChunkHash = hashStr, Url = url });
            }
        }

        MultiChunkFileInfo result = new MultiChunkFileInfo();
        result.FileHash = vf.Hash;
        result.Length = vf.Length;
        result.Chunks = dataBlockChunks;
        return result;
    }

    private MultiChunkFileInfo ProcessOtherFile(PatchFileInfo vf, Stream stream)
    {
        var dataBlockInfos = new List<ChunkInfo>();
        var dataBlockInfo = new ChunkInfo()
        {
            Offset = 0, Hash = vf.Hash, Length = vf.Length
        };
        bool exists;
        using (PerformanceStatistics.Current?.Measure("backup.dedupLookup"))
            exists = _chunkExistChecker.Check(dataBlockInfo.Hash);
        PerformanceStatistics.Current?.Chunk("other", vf.Length, !exists);
        if (!exists)
        {
            stream.Seek(0, SeekOrigin.Begin);
            string url = _chunkDataStorager.Write(dataBlockInfo.Hash, stream);
            _chunkExistChecker.Add(new ChunkInfoCacheData() { ChunkHash = dataBlockInfo.Hash, Url = url });
        }

        dataBlockInfos.Add(dataBlockInfo);
        MultiChunkFileInfo result = new MultiChunkFileInfo();
        result.Chunks = dataBlockInfos;
        result.FileHash = dataBlockInfo.Hash;
        result.Length = vf.Length;
        return result;
    }

    #endregion
}