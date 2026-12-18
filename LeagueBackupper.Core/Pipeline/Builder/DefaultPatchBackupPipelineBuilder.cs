using LeagueBackupper.Core.ClientData;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage;
using LeagueBackupper.Core.Pack;

namespace LeagueBackupper.Core.Pipeline;

public class DefaultPatchBackupPipelineBuilder : PatchBackupPipelineBuilder
{
    private readonly string _gameClientFolder;
    private string _patchInfoFolder;
    private string _patchDataFolder;
    private string _multiChunkFileInfoFolder;
    private readonly string _backupStorageFolder;


    public DefaultPatchBackupPipelineBuilder(string gameClientFolder, string backupStorageFolder)
    {
        _gameClientFolder = gameClientFolder;
        _backupStorageFolder = backupStorageFolder;
        _patchInfoFolder = Path.Combine(backupStorageFolder, "patches");
        _patchDataFolder = Path.Combine(backupStorageFolder, "data");
        _multiChunkFileInfoFolder = Path.Combine(backupStorageFolder, "chunksinfo");
    }

    public override PatchBackupPipeline Build()
    {
        PackRepositoryMigration.EnsureSeparatePaths(_gameClientFolder, _backupStorageFolder);
        PackRepository.ValidateBackupTarget(_backupStorageFolder);
        ClientDataProvider clientDataProvider =
            new GameFolderClientDataProvider(_gameClientFolder, new DefaultClientFileFilter());
        PatchManager patchManager = new JsonPatchManager(_patchInfoFolder, createDirectory: false);
        ChunkDataStorager chunkDataStorager = new PackChunkDataStorager(_patchDataFolder);
        ChunkExistChecker chunkExistChecker = new PackChunkExistChecker(_backupStorageFolder);
        PatchMultiChunkFileInfoManager patchMultiChunkFileInfoManager =
            new JsonPatchMultiChunkFileInfoManager(_multiChunkFileInfoFolder, createDirectory: false);
        PatchFileDataStorager dataStorager = new DefaultPathDataStorager(
            chunkDataStorager,
            chunkExistChecker,
            patchMultiChunkFileInfoManager);
        PatchBackupPipeline pipeline = new PatchBackupPipeline(
            clientDataProvider,
            patchManager,
            dataStorager,
            () => PackRepository.BeginBackup(_backupStorageFolder));
        return pipeline;
    }
}