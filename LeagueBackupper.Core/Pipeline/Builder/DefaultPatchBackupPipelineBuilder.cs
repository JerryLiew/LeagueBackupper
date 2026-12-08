using LeagueBackupper.Core.ClientData;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage;

namespace LeagueBackupper.Core.Pipeline;

public class DefaultPatchBackupPipelineBuilder : PatchBackupPipelineBuilder
{
    private readonly string _gameClientFolder;
    private string _patchInfoFolder;
    private string _patchDataFolder;
    private string _multiChunkFileInfoFolder;
    private readonly string _backupStorageFolder;
    private readonly bool _reuseHistoricalFiles;
    private readonly bool _useHistoryIndex;
    private readonly bool _combinedHash;


    public DefaultPatchBackupPipelineBuilder(string gameClientFolder, string backupStorageFolder, bool reuseHistoricalFiles = true, bool useHistoryIndex = true, bool combinedHash = true)
    {
        _gameClientFolder = gameClientFolder;
        _backupStorageFolder = backupStorageFolder;
        _reuseHistoricalFiles = reuseHistoricalFiles;
        _useHistoryIndex = useHistoryIndex;
        _combinedHash = combinedHash;
        _patchInfoFolder = Path.Combine(backupStorageFolder, "patches");
        _patchDataFolder = Path.Combine(backupStorageFolder, "data");
        _multiChunkFileInfoFolder = Path.Combine(backupStorageFolder, "chunksinfo");
    }

    public override PatchBackupPipeline Build()
    {
        if (LeagueBackupper.Core.Pack.PackRepositoryMigration.IsPack(_backupStorageFolder))
            throw new NotSupportedException("Pack v1 repositories are read-only; backup append is not supported.");
        ClientDataProvider clientDataProvider =
            new GameFolderClientDataProvider(_gameClientFolder, new DefaultClientFileFilter(), _combinedHash);
        PatchManager patchManager = new JsonPatchManager(_patchInfoFolder);
        ChunkDataStorager chunkDataStorager = new ZipChunkDataStorager(_patchDataFolder);
        ChunkExistChecker chunkExistChecker = new ZippedDataBlockChecker().WithZipFilesFolder(_patchDataFolder);
        PatchMultiChunkFileInfoManager patchMultiChunkFileInfoManager =
            new JsonPatchMultiChunkFileInfoManager(_multiChunkFileInfoFolder);
        PatchFileDataStorager dataStorager = new DefaultPathDataStorager(
            chunkDataStorager,
            chunkExistChecker,
            patchMultiChunkFileInfoManager,
            !_reuseHistoricalFiles ? null : _useHistoryIndex
                ? new IndexedHistoricalFileLookup(_multiChunkFileInfoFolder, Path.Combine(_backupStorageFolder, ".cache", "history-files-v1.json"))
                : new JsonHistoricalFileLookup(_multiChunkFileInfoFolder));
        PatchBackupPipeline pipeline = new PatchBackupPipeline(
            clientDataProvider,
            patchManager,
            dataStorager);
        return pipeline;
    }
}