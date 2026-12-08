using System.Diagnostics;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Common.Utils;
using LeagueBackupper.Core.Pipeline;
using LeagueBackupper.Core.Structure;
using LeagueToolkit.Core.Environment;

namespace LeagueBackupper.Core;

public class PatchBackupPipeline
{
    public event Action<string> ClientVersionFetched;
    private readonly ClientDataProvider _clientDataProvider;
    private readonly PatchManager _patchManager;
    private readonly PatchFileDataStorager _patchFileDataStorager;
    private Stopwatch _timeCounter = new Stopwatch();

    public PatchBackupPipeline(ClientDataProvider clientDataProvider, PatchManager patchManager,
        PatchFileDataStorager patchFileDataStorager)
    {
        _clientDataProvider = clientDataProvider;
        _patchManager = patchManager;
        _patchFileDataStorager = patchFileDataStorager;
    }

    public void Backup()
    {
        using var operation = PerformanceStatistics.Current?.Measure("backup.total");
        //get client information.
        Log.Info("Start backup.");
        _timeCounter.Start();
        var clientVersion = _clientDataProvider.GetClientVersion();
        if (PerformanceStatistics.Current is { } statistics) statistics.Report.Context["version"] = clientVersion;
        ClientVersionFetched(clientVersion);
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
        var preparedFiles = new Dictionary<string, PreparedBackupFile>(StringComparer.Ordinal);
        using (PerformanceStatistics.Current?.Measure("backup.fullFileHash"))
        foreach (var info in clientFileInfos)
        {
            using var fileStatistics = PerformanceStatistics.Current?.File("hash:" + info.Filename, info.Length);
            Log.Info($"Compute hash:{info.Filename}");
            var prepared = _clientDataProvider.PrepareBackupFile(info.Filename, info.Length);
            string hashStr;
            if (prepared == null) hashStr = Utils.GetHashString(_clientDataProvider.GetClientFileHash(info.Filename));
            else { preparedFiles.Add(info.Filename, prepared); hashStr = prepared.Hash; }
            patchInfo.PatchFiles.Add(new PatchFileInfo(info.Filename, info.Length, hashStr, clientVersion));
        }

        using (PerformanceStatistics.Current?.Measure("backup.storageInit"))
            _patchFileDataStorager.Init(patchInfo);
        using (PerformanceStatistics.Current?.Measure("backup.processFiles"))
        foreach (var vf in patchInfo.PatchFiles)
        {
            using var fileStatistics = PerformanceStatistics.Current?.File("backup:" + vf.Filename, vf.Length);
            Log.Info($"Processing file:{vf.Filename} len:{vf.Length} hash:{vf.Hash}");
            if (!_patchFileDataStorager.TryReusePatchFile(vf))
            {
                using Stream fileStream = _clientDataProvider.GetClientFileStream(vf.Filename);
                if (preparedFiles.TryGetValue(vf.Filename, out var prepared))
                    _patchFileDataStorager.WritePreparedPatchFile(vf, fileStream, prepared);
                else _patchFileDataStorager.WritePatchFile(vf, fileStream);
            }
            preparedFiles.Remove(vf.Filename);
            PerformanceStatistics.Current?.Add("files.completed");
            PerformanceStatistics.Current?.Add("files.completedBytes", vf.Length);
        }

        using (PerformanceStatistics.Current?.Measure("backup.storageComplete"))
            _patchFileDataStorager.Complete();
        using var metadataStatistics = PerformanceStatistics.Current?.Measure("backup.recordMetadata");
        _patchManager.RecordPatch(patchInfo);
        Shared.RepoInfo.PatchVersions.Add(clientVersion);
        Shared.SaveRepoInfo();
        Log.Info($"Backup Finished.TimeCost:{_timeCounter.Elapsed:mm\\mss\\s}");
    }
}