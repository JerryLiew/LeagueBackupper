using System.Text.Json;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage;
using LeagueBackupper.Core.Pipeline.MultiChunkFileDataStorage;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core.Pack;

public static class PackRepository
{
    public static void RequirePack(string repository)
    {
        if (!PackRepositoryMigration.IsPack(repository))
            throw new NotSupportedException("LeagueBackupper 2.0 uses Pack storage. ZIP repositories are not opened automatically; use explicit migrate-pack with a NEW destination.");
        PackRepositoryMigration.ValidateMarker(repository);
        if (Directory.Exists(Path.Combine(repository, "data")) &&
            Directory.EnumerateFiles(Path.Combine(repository, "data"), "*.zip").Any())
            throw new InvalidDataException("Mixed ZIP/Pack repository data is not supported.");
    }

    public static void ValidateBackupTarget(string repository)
    {
        string? current = Path.GetFullPath(repository);
        while (current != null)
        {
            if (Path.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Reparse points are not allowed for backup repositories.");
            current = Path.GetDirectoryName(current);
        }
        if (PackRepositoryMigration.IsPack(repository))
        {
            RequirePack(repository);
            Shared.EnsureSupportedVersion(repository);
        }
        else if (Directory.Exists(repository) && Directory.EnumerateFileSystemEntries(repository).Any())
            throw new NotSupportedException("Backup requires a Pack repository or a new empty directory. Existing ZIP/unmarked repositories are never converted in place.");
        if (Directory.Exists(repository))
            foreach (string path in Directory.EnumerateFileSystemEntries(repository, "*", SearchOption.AllDirectories))
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Backup repository contains a reparse point.");
    }

    public static IDisposable BeginBackup(string repository)
    {
        ValidateBackupTarget(repository);
        Directory.CreateDirectory(repository);
        var handle = new FileStream(Path.Combine(repository, "backup.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (!PackRepositoryMigration.IsPack(repository))
            {
                foreach (string name in new[] { "data", "patches", "chunksinfo" })
                    Directory.CreateDirectory(Path.Combine(repository, name));
                using (var output = new FileStream(Path.Combine(repository, "info.json"), FileMode.CreateNew))
                    JsonSerializer.Serialize(output, new RepoInfo
                    {
                        Version = RepoInfo.CurrentFormatVersion, PatchVersions = new(), PatchDependencies = new()
                    });
                using var marker = new FileStream(Path.Combine(repository, PackRepositoryMigration.MarkerName), FileMode.CreateNew);
                JsonSerializer.Serialize(marker, new { Format = "LeagueBackupper.Pack", Version = 1 });
            }
            RequirePack(repository);
            Shared.LoadRepoInfo(repository);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }
}

/// <summary>One immutable Pack per import. Incomplete output is never indexed as .lbp.</summary>
public sealed class PackChunkDataStorager(string folder) : ChunkDataStorager, IDisposable
{
    private PackFileWriter? _writer;
    private string _destination = "";
    private string _temporary = "";
    internal TransferSession? FileTransfer { get; set; }

    internal void Abort()
    {
        if (_writer == null) return;
        Dispose();
        File.Delete(_temporary);
    }

    public override void Init(string patchVersion)
    {
        if (string.IsNullOrWhiteSpace(patchVersion) || Path.GetFileName(patchVersion) != patchVersion ||
            patchVersion.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("Invalid patch version.");
        Directory.CreateDirectory(folder);
        string repository = Path.GetDirectoryName(Path.GetFullPath(folder))!;
        if (File.Exists(Path.Combine(repository, "chunksinfo", patchVersion + ".json")) ||
            File.Exists(Path.Combine(repository, "patches", patchVersion + ".json")))
            throw new IOException("Version metadata already exists; inspect interrupted imports before retrying.");
        _destination = Path.Combine(folder, patchVersion + ".lbp");
        if (File.Exists(_destination)) throw new IOException("Pack already exists; overwrite is forbidden: " + _destination);
        _temporary = _destination + ".incomplete-" + Guid.NewGuid().ToString("N");
        _writer = new PackFileWriter(_temporary);
    }

    public override string Write(string hash, Stream stream)
    {
        using var timing = PerformanceStatistics.Current?.Measure("backup.packEntryWrite");
        var writer = _writer ?? throw new InvalidOperationException("Pack writer is not initialized.");
        writer.Transfer = FileTransfer;
        writer.Add(hash, stream.Length - stream.Position, stream);
        PerformanceStatistics.Current?.Add("pack.entriesCreated");
        return _destination + "/" + hash;
    }

    public override void Flush()
    {
        using var timing = PerformanceStatistics.Current?.Measure("backup.packFinalize");
        (_writer ?? throw new InvalidOperationException("Pack writer is not initialized.")).Complete();
        Dispose();
        File.Move(_temporary, _destination, false);
    }

    public void Dispose() { _writer?.Dispose(); _writer = null; }
}

/// <summary>Pack filenames are not version identities: migration/reordering may rename them.</summary>
public sealed class PackChunkExistChecker(string repository) : ChunkExistChecker
{
    internal TransferSession? Session { get; set; }
    private readonly Dictionary<string, long> _lengths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dependencies = new(StringComparer.Ordinal);
    private long _historicalReusedReferences;
    private long _historicalReusedBytes;
    public override IReadOnlySet<string> DependencyVersions => _dependencies;
    public override RepositoryStorageStatistics? StorageStatistics { get; } = new();

    public override void Init(PatchInfo patchInfo)
    {
        _lengths.Clear(); _owners.Clear(); _dependencies.Clear();
        _historicalReusedReferences = 0;
        _historicalReusedBytes = 0;
        StorageStatistics!.Versions.Clear();
        PackRepository.RequirePack(repository);
        using var timing = PerformanceStatistics.Current?.Measure("backup.scanExistingPackDirectories");
        foreach (string path in Directory.EnumerateFiles(Path.Combine(repository, "data"), "*.lbp").Order(StringComparer.OrdinalIgnoreCase))
        {
            Session?.Check();
            using var pack = new PackFile(path);
            foreach (var entry in pack.Entries)
            {
                if (!_lengths.TryAdd(entry.Hash, entry.Length))
                    throw new InvalidDataException("Duplicate chunk in Pack repository: " + entry.Hash);
                PerformanceStatistics.Current?.Observe("repository.entries", entry.Length);
            }
            PerformanceStatistics.Current?.Add("repository.packFilesScanned");
        }
        var info = JsonSerializer.Deserialize<RepoInfo>(File.ReadAllText(Path.Combine(repository, "info.json")))!;
        var versions = info.PatchVersions ?? throw new InvalidDataException("Missing import order.");
        if (versions.Distinct(StringComparer.Ordinal).Count() != versions.Count)
            throw new InvalidDataException("Duplicate import versions.");
        // Validate all registered references before appending. Ownership is the first
        // imported version referencing a block, independent of physical container layout.
        foreach (string version in versions)
        {
            Session?.Check();
            if (string.IsNullOrWhiteSpace(version) || Path.GetFileName(version) != version || version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("Invalid import version.");
            var patch = JsonSerializer.Deserialize<PatchInfo>(File.ReadAllText(Path.Combine(repository, "patches", version + ".json")))!;
            if (patch.PatchVersion != version) throw new InvalidDataException("Patch identity mismatch.");
            var definitions = JsonSerializer.Deserialize<List<MultiChunkFileInfo>>(
                File.ReadAllText(Path.Combine(repository, "chunksinfo", version + ".json")))!;
            StorageStatistics.Versions.Add(version, RepositoryStorageAnalyzer.AddVersion(patch, definitions, _lengths, _owners));
        }
        if (_lengths.Keys.Any(hash => !_owners.ContainsKey(hash)))
            throw new InvalidDataException("Unregistered Pack chunks found. Inspect interrupted imports before appending; no existing data was overwritten.");
        PerformanceStatistics.Current?.Add("repository.existingUniqueChunks", _lengths.Count);
        StorageStatistics.UniqueChunkCount = _lengths.Count;
        StorageStatistics.UniquePayloadBytes = _lengths.Values.Sum();
        RepositoryStorageAnalyzer.RefreshPackSizes(repository, StorageStatistics);
    }

    public override void CompleteStatistics(PatchInfo patch, VersionStorageStatistics current)
    {
        current.HistoricalReusedReferences = _historicalReusedReferences;
        current.HistoricalReusedBytes = _historicalReusedBytes;
        StorageStatistics!.Versions.Add(patch.PatchVersion, current);
        StorageStatistics.UniqueChunkCount = checked(StorageStatistics.UniqueChunkCount + current.NewChunkCount);
        StorageStatistics.UniquePayloadBytes = checked(StorageStatistics.UniquePayloadBytes + current.NewPayloadBytes);
        RepositoryStorageAnalyzer.RefreshPackSizes(repository, StorageStatistics);
    }

    public override bool Check(string hash)
    {
        bool exists = _lengths.ContainsKey(hash);
        if (exists && _owners.TryGetValue(hash, out string? owner))
        {
            _dependencies.Add(owner);
            _historicalReusedReferences = checked(_historicalReusedReferences + 1);
            _historicalReusedBytes = checked(_historicalReusedBytes + _lengths[hash]);
        }
        PerformanceStatistics.Current?.Add(exists ? "dedup.hits" : "dedup.misses");
        return exists;
    }

    public override void Add(ChunkInfoCacheData info) => _lengths.TryAdd(info.ChunkHash, 0);
}