using System.IO.Compression;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFileDataStorage.DataBlock;
using LeagueBackupper.Core.Pipeline.MultiChunkFileDataStorage;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core.MultiChunkFileDataStorage;

public class ZippedDataBlockChecker : ChunkExistChecker
{
    private HashSet<string> _hashSet = new();
    private List<string> _zipFiles = new();

    public ZippedDataBlockChecker WithZipFilesFolder(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return this;
        }

        DirectoryInfo di = new DirectoryInfo(folder);
        IEnumerable<FileInfo> enumerateFiles = di.EnumerateFiles();
        foreach (var fi in enumerateFiles)
        {
            _zipFiles.Add(fi.FullName);
        }

        return this;
    }

    public ZippedDataBlockChecker WithZipFile(string zipFile)
    {
        _zipFiles.Add(zipFile);
        return this;
    }

    public override void Init(PatchInfo patchInfo)
    {
        using var timing = PerformanceStatistics.Current?.Measure("backup.scanExistingZipDirectories");
        foreach (var zipFile in _zipFiles)
        {
            using Stream fileStream = PerformanceStatistics.Current is { } statistics
                ? statistics.Track(File.OpenRead(zipFile), "zip.scan.backup", zipFile)
                : File.OpenRead(zipFile);
            using ZipArchive archive = new ZipArchive(fileStream, ZipArchiveMode.Read);
            var zipArchiveEntries = archive.Entries;
            foreach (var entry in zipArchiveEntries)
            {
                PerformanceStatistics.Current?.Observe("repository.entries", entry.Length);
                string entryName = entry.Name;
                bool add = _hashSet.Add(entryName);
            }
            PerformanceStatistics.Current?.Add("repository.zipFilesScanned");
            PerformanceStatistics.Current?.Add("repository.zipFileBytes", new FileInfo(zipFile).Length);
        }
        PerformanceStatistics.Current?.Add("repository.existingUniqueChunks", _hashSet.Count);
    }

    public override bool Check(string hash)
    {
        bool exists = _hashSet.Contains(hash);
        PerformanceStatistics.Current?.Add(exists ? "dedup.hits" : "dedup.misses");
        return exists;
    }

    public void GenerateTypeSystem(string l789456123654987841258963)
    {
        
    }
    
    public override void Add(ChunkInfoCacheData info)
    {
        _hashSet.Add(info.ChunkHash);
    }
}