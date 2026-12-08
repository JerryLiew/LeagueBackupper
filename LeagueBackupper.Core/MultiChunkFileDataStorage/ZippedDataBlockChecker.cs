using System.IO.Compression;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFileDataStorage.DataBlock;
using LeagueBackupper.Core.Pipeline.MultiChunkFileDataStorage;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core.MultiChunkFileDataStorage;

public class ZippedDataBlockChecker : ChunkExistChecker
{
    private readonly HashSet<string> _hashSet = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _chunkSourceVersion = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dependencyVersions = new(StringComparer.Ordinal);
    private readonly List<string> _zipFiles = new();

    public override IReadOnlySet<string> DependencyVersions => _dependencyVersions;

    public ZippedDataBlockChecker WithZipFilesFolder(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return this;
        }

        DirectoryInfo di = new DirectoryInfo(folder);
        IEnumerable<FileInfo> enumerateFiles = di.EnumerateFiles();
        foreach (var fi in enumerateFiles.OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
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
        _hashSet.Clear();
        _chunkSourceVersion.Clear();
        _dependencyVersions.Clear();
        using var timing = PerformanceStatistics.Current?.Measure("backup.scanExistingZipDirectories");
        foreach (var zipFile in _zipFiles)
        {
            string sourceVersion = Path.GetFileNameWithoutExtension(zipFile);
            using Stream fileStream = PerformanceStatistics.Current is { } statistics
                ? statistics.Track(File.OpenRead(zipFile), "zip.scan.backup", zipFile)
                : File.OpenRead(zipFile);
            using ZipArchive archive = new ZipArchive(fileStream, ZipArchiveMode.Read);
            var zipArchiveEntries = archive.Entries;
            foreach (var entry in zipArchiveEntries)
            {
                PerformanceStatistics.Current?.Observe("repository.entries", entry.Length);
                string entryName = entry.Name;
                if (_hashSet.Add(entryName))
                {
                    _chunkSourceVersion[entryName] = sourceVersion;
                }
            }
            PerformanceStatistics.Current?.Add("repository.zipFilesScanned");
            PerformanceStatistics.Current?.Add("repository.zipFileBytes", new FileInfo(zipFile).Length);
        }
        PerformanceStatistics.Current?.Add("repository.existingUniqueChunks", _hashSet.Count);
    }

    public override bool Check(string hash)
    {
        bool exists = _hashSet.Contains(hash);
        if (exists && _chunkSourceVersion.TryGetValue(hash, out var sourceVersion) &&
            !string.IsNullOrEmpty(sourceVersion))
        {
            _dependencyVersions.Add(sourceVersion);
        }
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