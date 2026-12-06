using LeagueBackupper.Core.ClientData;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.Extract;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage;
using LeagueBackupper.Core.MultiChunkFileDataStorage.DataBlock;
using LeagueBackupper.Core.PatchOutput;

namespace LeagueBackupper.Core.Pipeline;

public class DefaultPatchExtractPipelineBuilder : PatchExtractPipelineBuilder
{
    private readonly string dstFolder;
    private string _patchInfoFolder;
    private string _chunkDataFolder;
    private string _multiChunkFileInfoFolder;
    private bool _validateOnly = false;
    private readonly bool _useReadCache;
    

    public DefaultPatchExtractPipelineBuilder(string backupStorageFolder, string dst, bool validateOnly = false, bool useReadCache = true)
    {
        dstFolder = dst;
        _patchInfoFolder = Path.Combine(backupStorageFolder, "patches");
        _chunkDataFolder = Path.Combine(backupStorageFolder, "data");
        _multiChunkFileInfoFolder = Path.Combine(backupStorageFolder, "chunksinfo");
        _validateOnly = validateOnly;
        _useReadCache = useReadCache;
    }

    public override PatchExtractPipeline Build()
    {
        PatchManager patchManager = new JsonPatchManager(_patchInfoFolder);
        PatchMultiChunkFileInfoManager patchMultiChunkFileInfoManager =
            new JsonPatchMultiChunkFileInfoManager(_multiChunkFileInfoFolder);

        ChunkDataProvider chunkDataProvider = new ZipFilesChunkDataProvider(_useReadCache).WithFolder(_chunkDataFolder);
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