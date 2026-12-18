using System.Text.Json;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.Structure;

namespace LeagueBackupper.Core.Pack;

/// <summary>Reconstructible metadata, never an authority for restoring or deleting data.</summary>
public sealed class RepositoryStorageStatistics
{
    public int SchemaVersion { get; set; } = 1;
    public DateTimeOffset CalculatedUtc { get; set; }
    public long PackCount { get; set; }
    public long PackFileBytes { get; set; }
    public long UniqueChunkCount { get; set; }
    public long UniquePayloadBytes { get; set; }
    public Dictionary<string, VersionStorageStatistics> Versions { get; set; } = new(StringComparer.Ordinal);
    public long OriginalBytes => Versions.Values.Sum(v => v.OriginalBytes);
    public long FileCount => Versions.Values.Sum(v => v.FileCount);
    public long ContainerOverheadBytes => PackFileBytes - UniquePayloadBytes;
    public double? StorageRatio => OriginalBytes == 0 ? null : (double)PackFileBytes / OriginalBytes;
    public double? SpaceSavingRatio => StorageRatio is { } ratio ? 1 - ratio : null;
}

public sealed class VersionStorageStatistics
{
    public long FileCount { get; set; }
    public long OriginalBytes { get; set; }
    public long ChunkReferences { get; set; }
    public long NewChunkCount { get; set; }
    public long NewPayloadBytes { get; set; }
    public long HistoricalReusedReferences { get; set; }
    public long HistoricalReusedBytes { get; set; }
    // Reference-weighted; includes duplicates within this version, not just history.
    public long ReusedReferences => ChunkReferences - NewChunkCount;
    public long ReusedBytes => OriginalBytes - NewPayloadBytes;
    public long WithinVersionReusedReferences => ReusedReferences - HistoricalReusedReferences;
    public long WithinVersionReusedBytes => ReusedBytes - HistoricalReusedBytes;
    public double? IncrementalPayloadRatio => OriginalBytes == 0 ? null : (double)NewPayloadBytes / OriginalBytes;
}

public static class RepositoryStorageAnalyzer
{
    /// <summary>Read-only metadata scan; never reads chunk payloads or writes info.json.</summary>
    public static RepositoryStorageStatistics Analyze(string repository)
    {
        PackRepository.RequirePack(repository);
        Shared.EnsureSupportedVersion(repository);
        // Reject reparse points before enumerating/locking the source tree.
        PackRepositoryMigration.EnsureSeparatePaths(repository, Path.GetFullPath(repository) + ".statistics-path-check");
        foreach (string path in Directory.EnumerateFileSystemEntries(repository, "*", SearchOption.AllDirectories))
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Repository contains a reparse point.");
        using var locks = new PackRepositoryMigration.SourceReadLocks(repository);
        var before = PackRepositoryMigration.Snapshot(repository);
        var checker = new PackChunkExistChecker(repository);
        checker.Init(new PatchInfo("statistics"));
        if (!before.OrderBy(p => p.Key).SequenceEqual(PackRepositoryMigration.Snapshot(repository).OrderBy(p => p.Key)))
            throw new IOException("Repository changed while calculating statistics.");
        return checker.StorageStatistics!;
    }

    internal static VersionStorageStatistics AddVersion(PatchInfo patch, List<MultiChunkFileInfo> definitions,
        IReadOnlyDictionary<string, long> lengths, Dictionary<string, string> owners)
    {
        var byHash = definitions.DistinctBy(f => f.FileHash).ToDictionary(f => f.FileHash, StringComparer.Ordinal);
        var result = new VersionStorageStatistics { FileCount = patch.PatchFiles.Count };
        foreach (var file in patch.PatchFiles)
        {
            if (file.Length < 0 || !byHash.TryGetValue(file.Hash, out var definition) || definition.Length != file.Length)
                throw new InvalidDataException("Invalid file definition while calculating storage statistics.");
            result.OriginalBytes = checked(result.OriginalBytes + file.Length);
            long total = 0;
            foreach (var chunk in definition.Chunks)
            {
                if (chunk.Length < 0 || !lengths.TryGetValue(chunk.Hash, out long length) || length != chunk.Length)
                    throw new InvalidDataException("Missing chunk or length mismatch: " + chunk.Hash);
                total = checked(total + length);
                result.ChunkReferences = checked(result.ChunkReferences + 1);
                if (owners.TryGetValue(chunk.Hash, out string? owner))
                {
                    if (owner != patch.PatchVersion)
                    {
                        result.HistoricalReusedReferences = checked(result.HistoricalReusedReferences + 1);
                        result.HistoricalReusedBytes = checked(result.HistoricalReusedBytes + length);
                    }
                }
                else
                {
                    owners.Add(chunk.Hash, patch.PatchVersion);
                    result.NewChunkCount = checked(result.NewChunkCount + 1);
                    result.NewPayloadBytes = checked(result.NewPayloadBytes + length);
                }
            }
            if (total != file.Length) throw new InvalidDataException("File chunk lengths mismatch.");
        }
        return result;
    }

    internal static void RefreshPackSizes(string repository, RepositoryStorageStatistics statistics)
    {
        var files = Directory.GetFiles(Path.Combine(repository, "data"), "*.lbp");
        statistics.PackCount = files.LongLength;
        statistics.PackFileBytes = files.Sum(path => new FileInfo(path).Length);
        statistics.CalculatedUtc = DateTimeOffset.UtcNow;
    }

    internal static void Record(string repository)
    {
        var statistics = Analyze(repository);
        string path = Path.Combine(repository, "info.json");
        var info = JsonSerializer.Deserialize<RepoInfo>(File.ReadAllText(path))!;
        info.StorageStatistics = statistics;
        Optimization.OptimizationArtifacts.Write(path, info);
    }
}