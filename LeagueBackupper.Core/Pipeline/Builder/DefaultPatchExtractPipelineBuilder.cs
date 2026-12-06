using LeagueBackupper.Core.ClientData;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.Extract;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage;
using LeagueBackupper.Core.MultiChunkFileDataStorage.DataBlock;
using LeagueBackupper.Core.PatchOutput;
using LeagueBackupper.Core.Pack;

namespace LeagueBackupper.Core.Pipeline;

public class DefaultPatchExtractPipelineBuilder : PatchExtractPipelineBuilder
{
    private readonly string dstFolder;
    private string _patchInfoFolder;
    private string _chunkDataFolder;
    private string _multiChunkFileInfoFolder;
    private bool _validateOnly = false;
    private readonly bool _useReadCache;
    private readonly long _batchCacheBytes;
    private readonly int _packGapKiB;
    private readonly bool _enableExperimentalPack;
    

    public DefaultPatchExtractPipelineBuilder(string backupStorageFolder, string dst, bool validateOnly = false, bool useReadCache = true,
        long batchCacheBytes = 4L * 1024 * 1024 * 1024, int packGapKiB = 256,
        bool enableExperimentalPack = false)
    {
        dstFolder = dst;
        _patchInfoFolder = Path.Combine(backupStorageFolder, "patches");
        _chunkDataFolder = Path.Combine(backupStorageFolder, "data");
        _multiChunkFileInfoFolder = Path.Combine(backupStorageFolder, "chunksinfo");
        _validateOnly = validateOnly;
        _useReadCache = useReadCache;
        if (batchCacheBytes < 0) throw new ArgumentOutOfRangeException(nameof(batchCacheBytes));
        _batchCacheBytes = batchCacheBytes;
        _packGapKiB = packGapKiB;
        _enableExperimentalPack = enableExperimentalPack;
    }

    public override PatchExtractPipeline Build()
    {
        string repository = Path.GetDirectoryName(_chunkDataFolder)!;
        bool isPack = PackRepositoryMigration.IsPack(repository);
        if (isPack && !_enableExperimentalPack)
            throw new NotSupportedException("Experimental Pack storage is disabled. Explicitly enable it with --experimental-pack (Core: enableExperimentalPack: true).");
        if (!isPack && _enableExperimentalPack)
            throw new InvalidOperationException("Experimental Pack was requested, but this is not a Pack repository. Omit --experimental-pack for ZIP.");

        PatchManager patchManager = new JsonPatchManager(_patchInfoFolder);
        PatchMultiChunkFileInfoManager patchMultiChunkFileInfoManager =
            new JsonPatchMultiChunkFileInfoManager(_multiChunkFileInfoFolder);

        ChunkDataProvider source;
        Func<string, (string Archive, long Order)> order;
        if (isPack)
        {
            PackRepositoryMigration.ValidateMarker(repository);
            var pack = new PackChunkDataProvider(_chunkDataFolder, _packGapKiB);
            source = pack; order = pack.GetReadOrder;
        }
        else
        {
            var zip = new ZipFilesChunkDataProvider(_useReadCache, _batchCacheBytes > 0).WithFolder(_chunkDataFolder);
            source = zip; order = zip.GetReadOrder;
        }
        ChunkDataProvider chunkDataProvider = _batchCacheBytes > 0
            ? new BatchChunkDataProvider(source, _batchCacheBytes, order) : source;
        PatchDataProvider dataProvider = new DefaultPatchDataProvider(
            patchMultiChunkFileInfoManager,
            chunkDataProvider
        );
        ExtractedPatchDataProcessor extractedPatchDataProcessor = null!;
        if (_validateOnly)
        {
            extractedPatchDataProcessor = new ExtractedDataValidator();
        }
        else
        {
            extractedPatchDataProcessor = new GameClientRebuilder(dstFolder);
        }

        PatchExtractPipeline pipeline = new PatchExtractPipeline(
            dataProvider,
            patchManager,
            extractedPatchDataProcessor
        );
        return pipeline;
    }
}