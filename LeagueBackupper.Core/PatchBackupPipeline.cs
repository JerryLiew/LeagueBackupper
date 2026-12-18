using System.Diagnostics;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Common.Utils;
using LeagueBackupper.Core.Pipeline;
using LeagueBackupper.Core.Structure;
using LeagueToolkit.Core.Environment;

namespace LeagueBackupper.Core;

public class PatchBackupPipeline
{
    public event Action<string>? ClientVersionFetched;
    private readonly ClientDataProvider _clientDataProvider;
    private readonly PatchManager _patchManager;
    private readonly PatchFileDataStorager _patchFileDataStorager;
    private readonly Func<IDisposable>? _beginBackup;
    private Stopwatch _timeCounter = new Stopwatch();

    public PatchBackupPipeline(ClientDataProvider clientDataProvider, PatchManager patchManager,
        PatchFileDataStorager patchFileDataStorager, Func<IDisposable>? beginBackup = null)
    {
        _clientDataProvider = clientDataProvider;
        _patchManager = patchManager;
        _patchFileDataStorager = patchFileDataStorager;
        _beginBackup = beginBackup;
    }

    public void Backup() => Backup(null);

    public void Backup(TransferSession? session)
    {
        IDisposable? repositoryLock = null;
        try
        {
            session?.Start();
            repositoryLock = _beginBackup?.Invoke();
            BackupCore(session);
            session?.Complete();
        }
        catch (OperationCanceledException) when (session?.StopRequested == true)
        {
            if (_patchFileDataStorager is MultiChunkFileDataStorage.DefaultPathDataStorager storage)
                storage.AbortPendingPack();
            throw;
        }
        finally
        {
            try { (_patchFileDataStorager as IDisposable)?.Dispose(); }
            finally { repositoryLock?.Dispose(); }
        }
    }

    private void BackupCore(TransferSession? session)
    {
        using var operation = PerformanceStatistics.Current?.Measure("backup.total");
        //get client information.
        Log.Info("Start backup.");
        _timeCounter.Start();
        var clientVersion = _clientDataProvider.GetClientVersion();
        if (string.IsNullOrWhiteSpace(clientVersion) || Path.GetFileName(clientVersion) != clientVersion ||
            clientVersion.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("Invalid client version.");
        if (PerformanceStatistics.Current is { } statistics) statistics.Report.Context["version"] = clientVersion;
        ClientVersionFetched?.Invoke(clientVersion);
        Log.Info($"Client Version:{clientVersion}");
        bool exists = _patchManager.ContainsPatch(clientVersion);
        if (exists)
        {
            throw new PatchExistException(
                $"The ClientVersion: {clientVersion} already exists in version manager");
        }

        //resolve the patchInfo
        PatchInfo patchInfo = new PatchInfo(clientVersion);
        List<ClientFileInfo> clientFileInfos;
        using (PerformanceStatistics.Current?.Measure("backup.enumerate"))
            clientFileInfos = _clientDataProvider.EnumerateFiles();
        PerformanceStatistics.Current?.Add("files.input", clientFileInfos.Count);
        PerformanceStatistics.Current?.Add("files.inputBytes", clientFileInfos.Sum(info => info.Length));
        long total = session == null ? 0 : clientFileInfos.Sum(file => file.Length);
        session?.Phase(TransferPhase.Hashing, clientFileInfos.Count, total);
        using (PerformanceStatistics.Current?.Measure("backup.fullFileHash"))
        foreach (var info in clientFileInfos)
        {
            using var fileStatistics = PerformanceStatistics.Current?.File("hash:" + info.Filename, info.Length);
            Log.Info($"Compute hash:{info.Filename}");
            session?.Check();
            byte[] clientFileHash = session != null && _clientDataProvider is ClientData.GameFolderClientDataProvider game
                ? game.HashFile(info.Filename, session) : _clientDataProvider.GetClientFileHash(info.Filename);
            var hashStr = Utils.GetHashString(clientFileHash);
            patchInfo.PatchFiles.Add(new PatchFileInfo(info.Filename, info.Length, hashStr, clientVersion));
            session?.FileDone(info.Length);
        }

        session?.Phase(TransferPhase.Indexing);
        if (_patchFileDataStorager is MultiChunkFileDataStorage.DefaultPathDataStorager storage)
            storage.SetSession(session);
        using (PerformanceStatistics.Current?.Measure("backup.storageInit"))
            _patchFileDataStorager.Init(patchInfo);
        session?.Phase(TransferPhase.BackingUp, patchInfo.PatchFiles.Count, total);
        using (PerformanceStatistics.Current?.Measure("backup.processFiles"))
        foreach (var vf in patchInfo.PatchFiles)
        {
            session?.Check();
            using var fileStatistics = PerformanceStatistics.Current?.File("backup:" + vf.Filename, vf.Length);
            Log.Info($"Processing file:{vf.Filename} len:{vf.Length} hash:{vf.Hash}");
            using Stream fileStream = _clientDataProvider.GetClientFileStream(vf.Filename);
            _patchFileDataStorager.WritePatchFile(vf, fileStream);
            session?.FileDone(vf.Length);
            PerformanceStatistics.Current?.Add("files.completed");
            PerformanceStatistics.Current?.Add("files.completedBytes", vf.Length);
        }

        session?.Publish();
        using (PerformanceStatistics.Current?.Measure("backup.storageComplete"))
            _patchFileDataStorager.Complete();
        using var metadataStatistics = PerformanceStatistics.Current?.Measure("backup.recordMetadata");
        _patchManager.RecordPatch(patchInfo);
        var orderedVersions = Shared.RepoInfo.PatchVersions ?? new List<string>();
        var dependencies = _patchFileDataStorager.DependencyVersions
            .Where(version => !string.Equals(version, clientVersion, StringComparison.Ordinal) &&
                              orderedVersions.Contains(version, StringComparer.Ordinal))
            .OrderBy(version => orderedVersions.IndexOf(version))
            .ToList();
        Shared.RepoInfo.PatchDependencies ??= new Dictionary<string, List<string>>();
        Shared.RepoInfo.PatchDependencies[clientVersion] = dependencies;
        orderedVersions.Add(clientVersion);
        Shared.RepoInfo.PatchVersions = orderedVersions;
        Shared.RepoInfo.StorageStatistics = _patchFileDataStorager.StorageStatistics;
        Shared.RepoInfo.BackupTimesUtc ??= new();
        Shared.RepoInfo.BackupTimesUtc[clientVersion] = DateTimeOffset.UtcNow;
        Shared.SaveRepoInfo();
        Log.Info($"Backup Finished.TimeCost:{_timeCounter.Elapsed:mm\\mss\\s}");
    }
}