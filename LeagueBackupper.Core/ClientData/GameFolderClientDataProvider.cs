using System.Diagnostics;
using LeagueBackupper.Core.Diagnostics;
using System.Security.Cryptography;
using LeagueBackupper.Common.Utils;
using LeagueBackupper.Core.Pipeline;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core.ClientData;

public class GameFolderClientDataProvider : ClientDataProvider
{
    private const string LeagueExeName = "League of Legends.exe";
    private string _gameFolder;
    private IClientFileFilter? _clientFileFilter;
    private readonly MD5 _md5;
    private readonly bool _combinedHash;

    public GameFolderClientDataProvider(string gameFolder, IClientFileFilter? clientFileFilter = null, bool combinedHash = false)
    {
        _gameFolder = gameFolder;
        _clientFileFilter = clientFileFilter;
        _md5 = MD5.Create();
        _combinedHash = combinedHash;
    }


    #region Overrid Method

    public override string GetClientVersion()
    {
        var clientExeFullName = GetFileFullName(LeagueExeName);
        if (!File.Exists(clientExeFullName))
        {
            throw new FileNotFoundException($"Client file:{clientExeFullName} does not exists.");
        }

        var fileVersionInfo = FileVersionInfo.GetVersionInfo(clientExeFullName);
        var clientVersion = fileVersionInfo.ProductVersion;
        return clientVersion!;
    }

    public override List<ClientFileInfo> EnumerateFiles()
    {
        List<ClientFileInfo> result = new();
        List<Tuple<string, DirectoryInfo[], FileInfo[]>> tree = OSHelper.Walk(_gameFolder);
        foreach (var (curFolder, dis, fis) in tree)
        {
            foreach (var f in fis)
            {
                var relativePath = Path.GetRelativePath(_gameFolder, f.FullName);
                if (_clientFileFilter != null && _clientFileFilter.ShouldExclude(relativePath))
                {
                    continue;
                }

                Log.Info($"EnumerateFile: {relativePath}");
                result.Add(new ClientFileInfo() { Filename = relativePath, Length = f.Length });
            }
        }

        return result;
    }

    public PatchInfo GetPatch()
    {
        Log.Info("Get Version Start...");
        MD5 md5 = MD5.Create();
        var clientVersion = GetClientVersion();
        PatchInfo patchInfo = new PatchInfo(clientVersion);
        List<Tuple<string, DirectoryInfo[], FileInfo[]>> tree = OSHelper.Walk(_gameFolder);
        foreach (var (curFolder, dis, fis) in tree)
        {
            Log.Info($"GetVersion cd:{curFolder}");
            foreach (var f in fis)
            {
                var relativePath = Path.GetRelativePath(_gameFolder, f.FullName);
                if (_clientFileFilter != null && _clientFileFilter.ShouldExclude(relativePath))
                {
                    continue;
                }

                using var fs = f.OpenRead();
                byte[] fileHash = md5.ComputeHash(fs);
                PatchFileInfo vf = new PatchFileInfo(relativePath, f.Length, Utils.GetHashString(fileHash),
                    patchInfo.PatchVersion);
                patchInfo.PatchFiles.Add(vf);
                Log.Info($"{vf}");
            }
        }

        return patchInfo;
    }

    public override Stream GetClientFileStream(string filename)
    {
        return File.OpenRead(GetFileFullName(filename));
    }

    public override byte[] GetClientFileHash(string filename)
    {
        using FileStream fileStream = File.OpenRead(GetFileFullName(filename));
        using Stream measured = PerformanceStatistics.Current?.Track(fileStream, "source.hash", GetFileFullName(filename), true) ?? fileStream;
        byte[] fileHash = _md5.ComputeHash(measured);
        return fileHash;
    }

    public override PreparedBackupFile? PrepareBackupFile(string filename, long length)
    {
        if (!_combinedHash || !filename.EndsWith(".wad.client")) return null;
        string path = GetFileFullName(filename);
        using var input = File.OpenRead(path);
        if (input.Length != length) throw new IOException("Source length changed before hashing: " + filename);
        long timestamp = File.GetLastWriteTimeUtc(path).Ticks;
        var placeholder = new PatchFileInfo(filename, length, "", "");
        var segments = MultiChunkFileDataStorage.DefaultPathDataStorager.GetWadSegments(placeholder, input);
        using var measured = PerformanceStatistics.Current?.Track(input, "source.hash", path, true);
        var prepared = CombinedFileHasher.Compute(measured ?? input, length, segments, timestamp);
        if (File.GetLastWriteTimeUtc(path).Ticks != timestamp) throw new IOException("Source changed while hashing: " + filename);
        PerformanceStatistics.Current?.Add("prepared.files");
        PerformanceStatistics.Current?.Add("prepared.fileBytes", length);
        PerformanceStatistics.Current?.Add("prepared.chunkDescriptors", prepared.Chunks.Count);
        return prepared;
    }

    #endregion

    #region Private Method

    private string GetFileFullName(string relativePath)
    {
        return Path.Combine(_gameFolder, relativePath);
    }

    #endregion
}