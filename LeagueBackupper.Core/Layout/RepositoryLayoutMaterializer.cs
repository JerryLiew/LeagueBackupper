using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage.DataBlock;
using LeagueBackupper.Core.Pack;

namespace LeagueBackupper.Core.Layout;

public static class RepositoryLayoutMaterializer
{
    private sealed record PlannedChunk(string Hash, long Length, int Container, long Offset);

    public static void Run(string source, string planPath, string destination, Action<string>? progress = null, int cacheGiB = 4)
        => RunCore(source, planPath, destination, progress, cacheGiB, null);

    internal static void RunCore(string source, string planPath, string destination, Action<string>? progress,
        int cacheGiB, Action<string>? beforePublish)
    {
        if (cacheGiB < 1 || cacheGiB > 64) throw new ArgumentOutOfRangeException(nameof(cacheGiB));
        long cacheBytes = cacheGiB * 1024L * 1024 * 1024;
        source = Path.GetFullPath(source); destination = Path.GetFullPath(destination); planPath = Path.GetFullPath(planPath);
        PackRepositoryMigration.EnsureSeparatePaths(source, destination);
        PackRepositoryMigration.EnsureSeparatePaths(source, planPath);
        PackRepositoryMigration.EnsureSeparatePaths(destination, planPath);
        if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("Destination must not exist.");
        bool isPack = PackRepositoryMigration.IsPack(source);
        if (isPack) PackRepository.RequirePack(source);
        foreach (string item in Directory.EnumerateFileSystemEntries(source, "*", SearchOption.AllDirectories))
            if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0) throw new IOException("Source contains a reparse point.");
        using var locks = new PackRepositoryMigration.SourceReadLocks(source);
        var before = PackRepositoryMigration.Snapshot(source);
        using var planLock = new FileStream(planPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        string planHash = Convert.ToHexString(SHA256.HashData(planLock));
        planLock.Position = 0;
        using var reader = new StreamReader(planLock, leaveOpen: true);
        string? header = reader.ReadLine();
        if (header != "Hash\tLength\tContainer\tOffset\tSourceContainer\tSourceOffset" &&
            header != "Hash\tLength\tContainer\tOffset\tSourceZip\tSourceOrdinalOffset")
            throw new InvalidDataException("Unexpected plan header.");
        var plan = new List<PlannedChunk>();
        var lengths = new Dictionary<string, long>(StringComparer.Ordinal);
        int container = 0; long offset = 16;
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            string[] fields = line.Split('\t');
            if (fields.Length != 6 || fields[0].Length != 32 || !fields[0].All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid plan row.");
            long length = long.Parse(fields[1], CultureInfo.InvariantCulture);
            int next = int.Parse(fields[2], CultureInfo.InvariantCulture);
            long position = long.Parse(fields[3], CultureInfo.InvariantCulture);
            if (next == container + 1 && plan.Count > 0) { container++; offset = 16; }
            if (next != container || position != offset || length < 0 || !lengths.TryAdd(fields[0], length))
                throw new InvalidDataException("Duplicate hash, non-contiguous container, or invalid offset.");
            offset = checked(offset + length);
            if (offset - 16 > cacheBytes) throw new InvalidDataException("Plan container exceeds materialization payload budget.");
            plan.Add(new PlannedChunk(fields[0], length, container, position));
        }
        if (plan.Count == 0) throw new InvalidDataException("Empty plan.");
        ChunkDataProvider provider;
        Func<string, (string Archive, long Order)> readOrder;
        if (isPack)
        {
            var pack = new PackChunkDataProvider(Path.Combine(source, "data"));
            provider = pack; readOrder = pack.GetReadOrder;
        }
        else
        {
            var zip = new ZipFilesChunkDataProvider(true, true).WithFolder(Path.Combine(source, "data"));
            provider = zip; readOrder = zip.GetReadOrder;
        }
        using var sourceProvider = provider;
        provider.Init("layout-materialization");
        var available = provider.GetAllDataBlockInfo();
        if (available.Count != lengths.Count) throw new InvalidDataException("Plan must contain every source chunk exactly once.");
        foreach (var chunk in plan)
        {
            // Entry lengths are checked against the manifest-sized input while reading;
            // the existing ZIP descriptor reports compressed size and is not used here.
            if (!provider.TryGetDataBlockInfo(chunk.Hash, out var descriptor) || (isPack && descriptor!.Size != chunk.Length))
                throw new InvalidDataException("Plan references an unknown source chunk or length mismatch.");
        }
        PackRepositoryMigration.VerifyManifests(source, lengths);
        string staging = destination + ".incomplete-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        Directory.CreateDirectory(Path.Combine(staging, "data"));
        try
        {
            foreach (string directory in new[] { "patches", "chunksinfo" })
            {
                Directory.CreateDirectory(Path.Combine(staging, directory));
                foreach (string path in Directory.GetFiles(Path.Combine(source, directory), "*.json"))
                    File.Copy(path, Path.Combine(staging, directory, Path.GetFileName(path)), false);
            }
            File.Copy(Path.Combine(source, "info.json"), Path.Combine(staging, "info.json"), false);
            using var batch = new BatchChunkDataProvider(provider, cacheBytes, readOrder);
            foreach (var group in plan.GroupBy(c => c.Container))
            {
                var definitions = group.Select(c => new ChunkInfo { Hash = c.Hash, Length = c.Length }).ToArray();
                batch.Configure(definitions);
                string path = Path.Combine(staging, "data", $"pack-{group.Key:D6}.lbp");
                progress?.Invoke($"Prefetching/writing container {group.Key + 1}/{container + 1}, {definitions.Length} chunks, {definitions.Sum(c => c.Length)} bytes");
                using (var writer = new PackFileWriter(path))
                {
                    foreach (var chunk in definitions)
                    {
                        using Stream input = chunk.Length == 0 ? Stream.Null : batch.OpenRead(chunk.Hash);
                        writer.Add(chunk.Hash, chunk.Length, input);
                        PerformanceStatistics.Current?.Add("layout.writtenChunks");
                        PerformanceStatistics.Current?.Add("layout.writtenBytes", chunk.Length);
                    }
                    writer.Complete();
                }
                progress?.Invoke($"Verifying container {group.Key + 1}/{container + 1}");
                using var pack = new PackFile(path);
                pack.VerifyPayloads();
            }
            PackRepositoryMigration.VerifyManifests(staging, lengths);
            if (!before.OrderBy(p => p.Key).SequenceEqual(PackRepositoryMigration.Snapshot(source).OrderBy(p => p.Key)))
                throw new IOException("Source changed; destination not published.");
            File.WriteAllText(Path.Combine(staging, "source-audit.json"), JsonSerializer.Serialize(before, new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(Path.Combine(staging, PackRepositoryMigration.MarkerName), JsonSerializer.Serialize(new
            {
                Format = "LeagueBackupper.Pack", Version = 1, Layout = "batch-affinity-plan", PlanSha256 = planHash,
                Source = source, UniqueChunks = plan.Count, PackCount = container + 1, VerifiedUtc = DateTimeOffset.UtcNow
            }, new JsonSerializerOptions { WriteIndented = true }));
            beforePublish?.Invoke(staging);
            if (beforePublish == null && System.Version.TryParse(JsonSerializer.Deserialize<RepoInfo>(File.ReadAllText(Path.Combine(staging, "info.json")))!.Version, out var format) && format.Major == 2)
                RepositoryStorageAnalyzer.Record(staging);
            if (!before.OrderBy(p => p.Key).SequenceEqual(PackRepositoryMigration.Snapshot(source).OrderBy(p => p.Key)))
                throw new IOException("Source changed before publication.");
            Directory.Move(staging, destination);
            progress?.Invoke($"Published verified reordered repository: {destination}");
        }
        catch (Exception exception)
        {
            throw new IOException($"Materialization failed; source unchanged by this tool; incomplete output retained: {staging}", exception);
        }
    }
}