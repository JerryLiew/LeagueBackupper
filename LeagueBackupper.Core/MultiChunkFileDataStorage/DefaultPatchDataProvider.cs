using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.MultiChunkFileDataStorage.DataBlock;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core.MultiChunkFileDataStorage;

public class DefaultPatchDataProvider : PatchDataProvider
{
    private readonly PatchMultiChunkFileInfoManager _patchMultiChunkFileInfoManager = null!;
    private readonly ChunkDataProvider _chunkDataProvider;

    internal void SetSession(TransferSession? session) => _chunkDataProvider.Session = session;
    private Dictionary<string, MultiChunkFileInfo> _multiChunkFileInfos = null!;

    public DefaultPatchDataProvider(PatchMultiChunkFileInfoManager patchMultiChunkFileInfoManager,
        ChunkDataProvider chunkDataProvider)
    {
        _patchMultiChunkFileInfoManager = patchMultiChunkFileInfoManager;
        _chunkDataProvider = chunkDataProvider;
    }

    public override void Init(PatchInfo patchInfo)
    {
        List<MultiChunkFileInfo> temp;
        using (PerformanceStatistics.Current?.Measure("extract.loadChunkManifest"))
            temp = _patchMultiChunkFileInfoManager.Get(patchInfo.PatchVersion);
        IEnumerable<MultiChunkFileInfo> multiChunkFileInfos = temp.DistinctBy(info => info.FileHash);
        _multiChunkFileInfos = multiChunkFileInfos.ToDictionary(info => info.FileHash, info => info);
        _chunkDataProvider.Init(patchInfo.PatchVersion);
        if (_chunkDataProvider is BatchChunkDataProvider batch)
            batch.Configure(patchInfo.PatchFiles.SelectMany(file => _multiChunkFileInfos[file.Hash].Chunks).ToList());
    }

    public override Stream ResolvePatchFileStream(PatchFileInfo pf)
    {
        var multiChunkFileInfo = _multiChunkFileInfos[pf.Hash];
        var chunkInfos = multiChunkFileInfo.Chunks;
        PerformanceStatistics.Current?.Observe("extract.chunksPerFile", chunkInfos.Count);
        if (PerformanceStatistics.Current is { } statistics)
        {
            foreach (var chunk in chunkInfos)
            {
                statistics.Add("chunks.references");
                statistics.Observe("chunks.all", chunk.Length);
            }
        }
        return new SequentialChunkStream(chunkInfos, _chunkDataProvider.OpenRead, multiChunkFileInfo.Length);
    }

    public override void Dispose() => _chunkDataProvider.Dispose();
}