using System.Security.Cryptography;
using LeagueBackupper.Core;
using LeagueBackupper.Core.Extract;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage;
using LeagueBackupper.Core.Optimization;
using LeagueBackupper.Core.Pack;
using LeagueBackupper.Core.Pipeline;

namespace Test;

[TestClass]
public class PackBackupTests
{
    private string _root = null!;
    private string Repository => Path.Combine(_root, "repository");
    private static string Hash(byte[] value) => Convert.ToHexString(MD5.HashData(value)).ToLowerInvariant();

    [TestInitialize]
    public void Init()
    {
        _root = Path.Combine(Path.GetTempPath(), "lb-pack-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup] public void Cleanup() => Directory.Delete(_root, true);

    private static void Backup(string repository, string version, Dictionary<string, byte[]> files, bool corrupt = false)
    {
        var pipeline = new PatchBackupPipeline(new Client(version, files, corrupt),
            new JsonPatchManager(Path.Combine(repository, "patches"), createDirectory: false),
            new DefaultPathDataStorager(new PackChunkDataStorager(Path.Combine(repository, "data")),
                new PackChunkExistChecker(repository),
                new JsonPatchMultiChunkFileInfoManager(Path.Combine(repository, "chunksinfo"), createDirectory: false)),
            () => PackRepository.BeginBackup(repository));
        pipeline.Backup();
    }

    private void Verify(string repository, string version, Dictionary<string, byte[]> expected)
    {
        foreach (long budget in new long[] { 0, 16 })
        {
            string output = Path.Combine(_root, "output-" + Guid.NewGuid().ToString("N"));
            new DefaultPatchExtractPipelineBuilder(repository, output, batchCacheBytes: budget).Build().Extract(version);
            foreach (var pair in expected)
            {
                byte[] actual = File.ReadAllBytes(Path.Combine(output, pair.Key));
                Assert.AreEqual(pair.Value.LongLength, actual.LongLength);
                CollectionAssert.AreEqual(MD5.HashData(pair.Value), MD5.HashData(actual));
            }
            var validation = new DefaultPatchExtractPipelineBuilder(repository, "", validateOnly: true, batchCacheBytes: budget).Build();
            validation.Extract(version);
            Assert.IsTrue(((ExtractedDataValidator)validation.ExtractedPatchDataProcessor).Identical);
        }
    }

    [TestMethod]
    public void IncrementalBackupDeduplicatesAndRecordsDependenciesWithoutRewritingOldPacks()
    {
        Dictionary<string, byte[]> first = new() { ["a"] = [1, 2, 3], ["duplicate"] = [1, 2, 3], ["empty"] = [] };
        Dictionary<string, byte[]> second = new() { ["a"] = [1, 2, 3], ["new"] = [4, 5], ["empty"] = [] };
        Backup(Repository, "20", first);
        string oldPath = Path.Combine(Repository, "data", "20.lbp");
        byte[] before = File.ReadAllBytes(oldPath);
        Backup(Repository, "10", second);
        Backup(Repository, "30", new() { ["new"] = [4, 5] });
        CollectionAssert.AreEqual(before, File.ReadAllBytes(oldPath));
        Assert.AreEqual(0, Directory.GetFiles(Repository, "*.zip", SearchOption.AllDirectories).Length);
        using (var pack = new PackFile(oldPath)) Assert.AreEqual(2, pack.Entries.Count);
        using (var pack = new PackFile(Path.Combine(Repository, "data", "10.lbp")))
        {
            Assert.AreEqual(1, pack.Entries.Count);
            Assert.AreEqual(Hash([4, 5]), pack.Entries[0].Hash);
            Assert.AreEqual(2L, pack.Entries[0].Length);
        }
        using (var pack = new PackFile(Path.Combine(Repository, "data", "30.lbp"))) Assert.AreEqual(0, pack.Entries.Count);
        Shared.LoadRepoInfo(Repository);
        CollectionAssert.AreEqual(new[] { "20", "10", "30" }, Shared.RepoInfo.PatchVersions!.ToArray());
        var times = System.Text.Json.JsonSerializer.Deserialize<RepoInfo>(File.ReadAllText(Path.Combine(Repository, "info.json")))!.BackupTimesUtc!;
        CollectionAssert.AreEquivalent(new[] { "20", "10", "30" }, times.Keys.ToArray());
        Assert.IsTrue(times.Values.All(t => t.Offset == TimeSpan.Zero && t <= DateTimeOffset.UtcNow));
        CollectionAssert.AreEqual(new[] { "20" }, Shared.RepoInfo.PatchDependencies!["10"].ToArray());
        CollectionAssert.AreEqual(new[] { "10" }, Shared.RepoInfo.PatchDependencies["30"].ToArray());
        var storage = Shared.RepoInfo.StorageStatistics!;
        Assert.AreEqual(13L, storage.OriginalBytes);
        Assert.AreEqual(3L, storage.UniqueChunkCount);
        Assert.AreEqual(5L, storage.UniquePayloadBytes);
        Assert.AreEqual(3L, storage.PackCount);
        Assert.AreEqual(341L, storage.PackFileBytes);
        Assert.AreEqual(3L, storage.Versions["20"].NewPayloadBytes);
        Assert.AreEqual(3L, storage.Versions["20"].ReusedBytes);
        Assert.AreEqual(0L, storage.Versions["20"].HistoricalReusedBytes);
        Assert.AreEqual(3L, storage.Versions["20"].WithinVersionReusedBytes);
        Assert.AreEqual(2L, storage.Versions["10"].NewPayloadBytes);
        Assert.AreEqual(3L, storage.Versions["10"].ReusedBytes);
        Assert.AreEqual(3L, storage.Versions["10"].HistoricalReusedBytes);
        Assert.AreEqual(0L, storage.Versions["10"].WithinVersionReusedBytes);
        Assert.AreEqual(0L, storage.Versions["30"].NewPayloadBytes);
        Assert.AreEqual(2L, storage.Versions["30"].ReusedBytes);
        byte[] infoBefore = File.ReadAllBytes(Path.Combine(Repository, "info.json"));
        var analyzed = RepositoryStorageAnalyzer.Analyze(Repository);
        Assert.AreEqual(storage.OriginalBytes, analyzed.OriginalBytes);
        Assert.AreEqual(storage.PackFileBytes, analyzed.PackFileBytes);
        Assert.AreEqual(storage.Versions["10"].HistoricalReusedBytes, analyzed.Versions["10"].HistoricalReusedBytes);
        CollectionAssert.AreEqual(infoBefore, File.ReadAllBytes(Path.Combine(Repository, "info.json")));
        Verify(Repository, "20", first);
        Verify(Repository, "10", second);
        Assert.ThrowsException<PatchExistException>(() => Backup(Repository, "20", first));
        CollectionAssert.AreEqual(before, File.ReadAllBytes(oldPath));
    }

    [TestMethod]
    public void PackOptimizationPreservesAllVersionsAndAllowsFurtherBackup()
    {
        Dictionary<string, byte[]> first = new() { ["a"] = [1, 2, 3], ["empty"] = [] };
        Dictionary<string, byte[]> second = new() { ["a"] = [1, 2, 3], ["b"] = [4, 5] };
        Backup(Repository, "one", first);
        Backup(Repository, "two", second);
        string destination = Path.Combine(_root, "optimized");
        var before = Directory.GetFiles(Repository, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
        var state = new RepositoryOptimizer().Run(Repository, destination, Path.Combine(_root, "workspace"), new()
        {
            PerformanceStatistics = false, VerificationCacheGiB = 0,
            Analysis = new() { BudgetsGiB = [2], AffinityBudgetGiB = 2, ContainerGiB = 1 }, MaterializationCacheGiB = 1
        });
        Assert.AreEqual("success", state.Status);
        var optimizedStats = RepositoryStorageAnalyzer.Analyze(destination);
        Assert.AreEqual(8L, optimizedStats.OriginalBytes);
        Assert.AreEqual(5L, optimizedStats.UniquePayloadBytes);
        foreach (var pair in before) CollectionAssert.AreEqual(pair.Value, File.ReadAllBytes(pair.Key));
        Verify(destination, "one", first);
        Verify(destination, "two", second);
        Backup(destination, "three", new() { ["a"] = [1, 2, 3], ["b"] = [4, 5], ["c"] = [9] });
        Shared.LoadRepoInfo(destination);
        CollectionAssert.AreEqual(new[] { "one", "two" }, Shared.RepoInfo.PatchDependencies!["three"].ToArray());
        Verify(destination, "three", new() { ["a"] = [1, 2, 3], ["b"] = [4, 5], ["c"] = [9] });
    }

    [TestMethod]
    public void FailedWriteReleasesHandlesAndNeverPublishesOrRegistersPartialPack()
    {
        Backup(Repository, "one", new() { ["a"] = [1] });
        byte[] info = File.ReadAllBytes(Path.Combine(Repository, "info.json"));
        Assert.ThrowsException<InvalidDataException>(() => Backup(Repository, "bad", new() { ["bad"] = [2, 3] }, corrupt: true));
        CollectionAssert.AreEqual(info, File.ReadAllBytes(Path.Combine(Repository, "info.json")));
        Assert.IsFalse(File.Exists(Path.Combine(Repository, "data", "bad.lbp")));
        string partial = Directory.GetFiles(Path.Combine(Repository, "data"), "*.incomplete-*").Single();
        using (var exclusive = new FileStream(partial, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Backup(Repository, "two", new() { ["b"] = [4] });
        Verify(Repository, "one", new() { ["a"] = [1] });
        Verify(Repository, "two", new() { ["b"] = [4] });
    }

    [TestMethod]
    public void MissingHistoricalChunksAndConcurrentBackupAreRejected()
    {
        Backup(Repository, "one", new() { ["a"] = [1] });
        using (PackRepository.BeginBackup(Repository))
            Assert.ThrowsException<IOException>(() => PackRepository.BeginBackup(Repository));
        File.Move(Path.Combine(Repository, "data", "one.lbp"), Path.Combine(_root, "saved.lbp"));
        Assert.ThrowsException<InvalidDataException>(() => Backup(Repository, "two", new() { ["b"] = [2] }));
        Assert.IsFalse(File.Exists(Path.Combine(Repository, "data", "two.lbp")));
    }

    [TestMethod]
    public void DefaultBackupBuilderCreatesPackWithoutCallerInitialization()
    {
        string source = Path.Combine(_root, "client");
        Directory.CreateDirectory(source);
        File.Copy(typeof(RepoInfo).Assembly.Location, Path.Combine(source, "League of Legends.exe"));
        File.WriteAllBytes(Path.Combine(source, "empty"), []);
        var pipeline = new DefaultPatchBackupPipelineBuilder(source, Repository).Build();
        Assert.IsFalse(Directory.Exists(Repository));
        pipeline.Backup();
        Assert.IsTrue(PackRepositoryMigration.IsPack(Repository));
        Assert.AreEqual(1, Directory.GetFiles(Path.Combine(Repository, "data"), "*.lbp").Length);
    }

    [TestMethod]
    public void ExistingPackAndMetadataAreNeverOverwrittenAndInvalidVersionsAreRejected()
    {
        Backup(Repository, "one", new() { ["a"] = [1] });
        string path = Path.Combine(Repository, "data", "one.lbp");
        byte[] before = File.ReadAllBytes(path);
        using (var writer = new PackChunkDataStorager(Path.Combine(Repository, "data")))
        {
            Assert.ThrowsException<IOException>(() => writer.Init("one"));
            Assert.ThrowsException<InvalidDataException>(() => writer.Init("../escape"));
            File.WriteAllText(Path.Combine(Repository, "chunksinfo", "partial.json"), "[]");
            Assert.ThrowsException<IOException>(() => writer.Init("partial"));
        }
        CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
    }

    [TestMethod]
    public void InvalidHistoricalIndexPreventsAppendAndLeavesRepositoryMetadataUnchanged()
    {
        Backup(Repository, "one", new() { ["a"] = [1] });
        byte[] info = File.ReadAllBytes(Path.Combine(Repository, "info.json"));
        string packPath = Path.Combine(Repository, "data", "one.lbp");
        byte[] bytes = File.ReadAllBytes(packPath);
        bytes[^1] ^= 1;
        File.WriteAllBytes(packPath, bytes);
        Assert.ThrowsException<InvalidDataException>(() => Backup(Repository, "two", new() { ["b"] = [2] }));
        CollectionAssert.AreEqual(info, File.ReadAllBytes(Path.Combine(Repository, "info.json")));
        Assert.IsFalse(File.Exists(Path.Combine(Repository, "data", "two.lbp")));
    }

    [TestMethod]
    public void PackWriterAcceptsShortReadsAndRejectsTruncatedPayloadWithoutPublication()
    {
        byte[] expected = Enumerable.Range(0, 57).Select(i => (byte)i).ToArray();
        string data = Path.Combine(_root, "data");
        using (var writer = new PackChunkDataStorager(data))
        {
            writer.Init("short-reads");
            using var input = new ShortReadStream(expected);
            writer.Write(Hash(expected), input);
            writer.Flush();
        }
        using (var pack = new PackFile(Path.Combine(data, "short-reads.lbp"))) pack.VerifyPayloads();
        using (var writer = new PackChunkDataStorager(data))
        {
            writer.Init("truncated");
            using var input = new ShortReadStream(expected, truncate: true);
            Assert.ThrowsException<EndOfStreamException>(() => writer.Write(Hash(expected), input));
        }
        Assert.IsFalse(File.Exists(Path.Combine(data, "truncated.lbp")));
    }

    [TestMethod]
    public void EmptyRepositoryAndEmptyFileHaveUndefinedRatiosAndLegacyMetadataNeedsNoRewrite()
    {
        using (PackRepository.BeginBackup(Repository)) { }
        var empty = RepositoryStorageAnalyzer.Analyze(Repository);
        Assert.AreEqual(0L, empty.OriginalBytes);
        Assert.AreEqual(0L, empty.PackFileBytes);
        Assert.IsNull(empty.StorageRatio);
        Assert.IsNull(empty.SpaceSavingRatio);
        Backup(Repository, "empty", new() { ["empty-file"] = [] });
        string infoPath = Path.Combine(Repository, "info.json");
        var info = System.Text.Json.JsonSerializer.Deserialize<RepoInfo>(File.ReadAllText(infoPath))!;
        info.StorageStatistics = null;
        File.WriteAllText(infoPath, System.Text.Json.JsonSerializer.Serialize(info));
        byte[] before = File.ReadAllBytes(infoPath);
        var result = RepositoryStorageAnalyzer.Analyze(Repository);
        Assert.AreEqual(1L, result.UniqueChunkCount);
        Assert.AreEqual(112L, result.PackFileBytes);
        Assert.IsNull(result.StorageRatio);
        Assert.AreEqual(0L, result.Versions["empty"].NewPayloadBytes);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(infoPath));
        // Missing cached statistics never blocks appending; --no-stats is irrelevant.
        Backup(Repository, "next", new() { ["x"] = [1] });
        Shared.LoadRepoInfo(Repository);
        Assert.AreEqual(2, Shared.RepoInfo.StorageStatistics!.Versions.Count);
    }

    [TestMethod]
    public void StorageAnalysisNeverReadsPayloadAndNeverTreatsCachedStatisticsAsAuthority()
    {
        Backup(Repository, "one", new() { ["x"] = [1, 2, 3] });
        string pack = Path.Combine(Repository, "data", "one.lbp");
        using (var file = new FileStream(pack, FileMode.Open, FileAccess.ReadWrite))
        { file.Position = 16; file.WriteByte(9); }
        var statistics = RepositoryStorageAnalyzer.Analyze(Repository);
        Assert.AreEqual(3L, statistics.OriginalBytes);
        Assert.AreEqual(3L, statistics.UniquePayloadBytes);
        // The metadata analysis deliberately makes NO payload-integrity claim.
        using var fileToVerify = new PackFile(pack);
        Assert.ThrowsException<InvalidDataException>(() => fileToVerify.VerifyPayloads());
    }

    private sealed class ShortReadStream(byte[] data, bool truncate = false) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (truncate && Position >= Length / 2) return 0;
            return base.Read(buffer, offset, Math.Min(count, 1));
        }
    }

    private sealed class Client(string version, Dictionary<string, byte[]> files, bool corrupt) : ClientDataProvider
    {
        public override string GetClientVersion() => version;
        public override List<ClientFileInfo> EnumerateFiles() => files.Select(pair => new ClientFileInfo
            { Filename = pair.Key, Length = pair.Value.Length }).ToList();
        public override byte[] GetClientFileHash(string filename) => MD5.HashData(files[filename]);
        public override Stream GetClientFileStream(string filename) => new MemoryStream(corrupt ? new byte[files[filename].Length] : files[filename]);
    }
}