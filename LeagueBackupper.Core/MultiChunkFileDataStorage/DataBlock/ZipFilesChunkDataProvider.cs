using System.Data;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFileDataStorage.DataBlock;

namespace LeagueBackupper.Core.DataBlock;

public class ZipFilesChunkDataProvider : ChunkDataProvider
{
    private Dictionary<string, (DataBlockInfo, string)> _zipFilePathMap = new();
    private List<string> _zipFiles = new();
    private Dictionary<string, ZipChunkDataProvider> _providerCache = new();
    private string? _previousArchive;
    private readonly ReadWindowCache? _readCache;
    private readonly Dictionary<string, long> _entryOrder = new();

    public ZipFilesChunkDataProvider(bool useReadCache = true, bool sourceOrdered = false)
    {
        if (useReadCache) _readCache = new ReadWindowCache(initialWindowSize:
            sourceOrdered ? ReadWindowCache.DefaultWindowSize : ReadWindowCache.DefaultInitialWindowSize);
    }

    public ZipFilesChunkDataProvider WithZipFiles(List<string> zipFilesName)
    {
        foreach (var file in zipFilesName)
        {
            WithZipFile(file);
        }

        return this;
    }

    public ZipFilesChunkDataProvider WithZipFile(string zipFileName)
    {
        if (_zipFiles.Contains(zipFileName))
        {
            throw new DuplicateNameException($"The zip file:{zipFileName} already exist.");
        }

        _zipFiles.Add(zipFileName);
        return this;
    }

    public ZipFilesChunkDataProvider WithFolder(string folderName)
    {
        DirectoryInfo directoryInfo = new DirectoryInfo(folderName);
        FileInfo[] fileInfos = directoryInfo.GetFiles();
        foreach (var fi in fileInfos)
        {
            WithZipFile(fi.FullName);
        }

        return this;
    }

    public override void Init(string patchVersion)
    {
        base.Init(patchVersion);
        Load();
    }

    private void Load()
    {
        using var timing = PerformanceStatistics.Current?.Measure("extract.scanZipDirectories");
        foreach (var file in _zipFiles)
        {
            using var zipProvider = new ZipChunkDataProvider(file, "zip.scan.extract");
            PerformanceStatistics.Current?.Add("repository.zipFilesScanned");
            PerformanceStatistics.Current?.Add("repository.zipFileBytes", new FileInfo(file).Length);
            var allDataBlockDescriptors = zipProvider.GetAllDataBlockInfo();
            long ordinal = 0;
            foreach (var dataBlockDescriptor in allDataBlockDescriptors)
            {
                string hashString = dataBlockDescriptor.Hash;
                _zipFilePathMap.Add(hashString, (dataBlockDescriptor, file));
                _entryOrder.Add(hashString, ordinal++);
                PerformanceStatistics.Current?.Observe("repository.entries.compressedBytes", dataBlockDescriptor.Size);
            }
        }
    }

    public override Stream OpenRead(string hash)
    {
        string path = _zipFilePathMap[hash].Item2;
        if (_previousArchive != null && _previousArchive != path)
            PerformanceStatistics.Current?.Add("zip.requestArchiveSwitches");
        _previousArchive = path;
        if (!_providerCache.TryGetValue(path, out var provider))
        {
            provider = new ZipChunkDataProvider(path, readCache: _readCache);
            _providerCache.Add(path, provider);
            PerformanceStatistics.Current?.Add("zip.providerCacheMisses");
        }
        else PerformanceStatistics.Current?.Add("zip.providerCacheHits");

        Stream stream = provider.OpenRead(hash);
        PerformanceStatistics.Current?.Add("zip.activeEntryStreams");
        if (PerformanceStatistics.Current is { } statistics)
        {
            long active = statistics.Count("zip.activeEntryStreams");
            statistics.Report.Counters["zip.peakActiveEntryStreams"] = Math.Max(active, statistics.Count("zip.peakActiveEntryStreams"));
        }
        var zipReadonlyStreamWrapper = new ReadonlyZipStreamWrapper(stream, () =>
        {
            PerformanceStatistics.Current?.Add("zip.activeEntryStreams", -1);
        });
        return zipReadonlyStreamWrapper;
    }

    public override bool TryGetDataBlockInfo(string hash, out DataBlockInfo? dataBlockInfo)
    {
        bool tryGetValue = _zipFilePathMap.TryGetValue(hash, out var valueTuple);
        dataBlockInfo = valueTuple.Item1;
        return tryGetValue;
    }


    public override List<DataBlockInfo> GetAllDataBlockInfo()
    {
        return _zipFilePathMap.Values.Select((tuple, i) => tuple.Item1).ToList();
    }

    public (string Archive, long Order) GetReadOrder(string hash) => (_zipFilePathMap[hash].Item2, _entryOrder[hash]);

    public override void Dispose()
    {
        foreach (var provider in _providerCache.Values) provider.Dispose();
        _providerCache.Clear();
    }
}