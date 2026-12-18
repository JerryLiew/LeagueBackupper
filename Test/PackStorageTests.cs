using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LeagueBackupper.Core;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.Pack;
using LeagueBackupper.Core.Pipeline;
using LeagueBackupper.Core.Verification;
using LeagueBackupper.Core.Structure;

namespace Test;

[TestClass]
public class PackStorageTests
{
    private string _root = null!;
    private static string Hash(byte[] bytes) => Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
    [TestInitialize] public void Init() { _root = Path.Combine(Path.GetTempPath(), "lb-pack-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_root); }
    [TestCleanup] public void Cleanup() => Directory.Delete(_root, true);

    private string CreatePack(params byte[][] payloads)
    {
        string path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".lbp");
        using var writer = new PackFileWriter(path);
        foreach (byte[] data in payloads) { using var input = new MemoryStream(data); writer.Add(Hash(data), data.Length, input); }
        writer.Complete();
        return path;
    }

    [TestMethod]
    public void PackRoundTripEmptySmallAndLargePayloads()
    {
        byte[] large = new byte[9 * 1024 * 1024 + 1]; new Random(33).NextBytes(large);
        byte[][] payloads = [[], [1, 2, 3], large];
        string path = CreatePack(payloads);
        using var pack = new PackFile(path);
        pack.VerifyPayloads();
        foreach (byte[] data in payloads)
        {
            using var input = pack.Open(pack.Entries.Single(e => e.Hash == Hash(data)));
            using var output = new MemoryStream(); input.CopyTo(output);
            CollectionAssert.AreEqual(data, output.ToArray());
        }
        using var provider = new PackChunkDataProvider(_root);
        provider.Init("test");
        var definitions = payloads.Reverse().Select(b => new ChunkInfo { Hash = Hash(b), Length = b.Length }).ToArray();
        using var batch = new BatchChunkDataProvider(provider, 16 * 1024 * 1024, provider.GetReadOrder);
        batch.Configure(definitions);
        using var reconstructed = new SequentialChunkStream(definitions, batch.OpenRead, definitions.Sum(c => c.Length));
        using var result = new MemoryStream(); reconstructed.CopyTo(result);
        CollectionAssert.AreEqual(payloads.Reverse().SelectMany(b => b).ToArray(), result.ToArray());
    }

    [TestMethod]
    public void IndexCorruptionTruncationIncompleteAndPayloadCorruptionAreDetected()
    {
        string original = CreatePack([1, 2, 3]);
        byte[] bytes = File.ReadAllBytes(original);
        foreach (int position in new[] { 0, 19, bytes.Length - 64, bytes.Length - 1 })
        {
            byte[] bad = (byte[])bytes.Clone(); bad[position] ^= 1;
            string path = Path.Combine(_root, "bad-" + position + ".lbp"); File.WriteAllBytes(path, bad);
            Assert.ThrowsException<InvalidDataException>(() => new PackFile(path));
        }
        string truncated = Path.Combine(_root, "truncated.lbp"); File.WriteAllBytes(truncated, bytes[..^1]);
        Assert.ThrowsException<InvalidDataException>(() => new PackFile(truncated));
        string incomplete = Path.Combine(_root, "incomplete.lbp");
        using (var writer = new PackFileWriter(incomplete)) { using var input = new MemoryStream([1, 2, 3]); writer.Add(Hash([1, 2, 3]), 3, input); }
        Assert.ThrowsException<InvalidDataException>(() => new PackFile(incomplete));
        byte[] corrupt = (byte[])bytes.Clone(); corrupt[16] ^= 1;
        string payload = Path.Combine(_root, "payload.lbp"); File.WriteAllBytes(payload, corrupt);
        using var file = new PackFile(payload);
        Assert.ThrowsException<InvalidDataException>(() => file.VerifyPayloads());
    }

    [TestMethod]
    public void BulkReaderMergesNearbyRangesButRespectsManifestLengths()
    {
        byte[][] data = [[1, 2], [3, 4, 5], [6, 7, 8, 9]];
        CreatePack(data);
        using var provider = new PackChunkDataProvider(_root);
        provider.Init("test");
        var received = new Dictionary<string, byte[]>();
        provider.ReadBatch(new[] { (Hash(data[0]), 2L), (Hash(data[2]), 4L) },
            (hash, offset, memory) => { Assert.AreEqual(0L, offset); received.Add(hash, memory.ToArray()); });
        CollectionAssert.AreEqual(data[0], received[Hash(data[0])]);
        CollectionAssert.AreEqual(data[2], received[Hash(data[2])]);
        Assert.ThrowsException<InvalidDataException>(() => provider.ReadBatch(new[] { (Hash(data[0]), 3L) }, (_, _, _) => { }));
    }

    [TestMethod]
    public void BatchedIndexLoadingCrossesBufferBoundaryAndKeepsChecksumValidation()
    {
        string path = Path.Combine(_root, "many.lbp");
        using (var writer = new PackFileWriter(path))
        {
            for (int i = 0; i < 33000; i++)
            {
                byte[] bytes = BitConverter.GetBytes(i);
                using var input = new MemoryStream(bytes);
                writer.Add(Hash(bytes), bytes.Length, input);
            }
            writer.Complete();
        }
        using (var pack = new PackFile(path)) Assert.AreEqual(33000, pack.Entries.Count);
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = 16 + 33000 * 4 + 32768 * 32;
            int value = file.ReadByte(); file.Position--; file.WriteByte((byte)(value ^ 1));
        }
        Assert.ThrowsException<InvalidDataException>(() => new PackFile(path));
    }

    [DataTestMethod]
    [DataRow(16, 2)]
    [DataRow(256, 1)]
    public void ConfigurableMergeGapChangesRangesWithoutChangingOutput(int gapKiB, int expectedRanges)
    {
        byte[] a = [1, 2], unused = new byte[100 * 1024], b = [3, 4];
        CreatePack(a, unused, b);
        using var statistics = new LeagueBackupper.Core.Diagnostics.PerformanceStatistics("test", Path.Combine(_root, "stats.json"), new());
        using var provider = new PackChunkDataProvider(_root, gapKiB);
        provider.Init("test");
        var received = new Dictionary<string, byte[]>();
        provider.ReadBatch(new[] { (Hash(a), 2L), (Hash(b), 2L) },
            (hash, _, memory) => received.Add(hash, memory.ToArray()));
        CollectionAssert.AreEqual(a, received[Hash(a)]);
        CollectionAssert.AreEqual(b, received[Hash(b)]);
        Assert.AreEqual((long)expectedRanges, statistics.Count("pack.mergedRanges"));
        statistics.Complete();
    }

    [TestMethod]
    public void WriterRejectsBadHashesDuplicatesAndOverwrite()
    {
        string path = CreatePack([1]);
        Assert.ThrowsException<IOException>(() => new PackFileWriter(path));
        using var writer = new PackFileWriter(Path.Combine(_root, "writer.lbp"));
        Assert.ThrowsException<InvalidDataException>(() => writer.Add(Hash([2]), 1, new MemoryStream([1])));
        Assert.ThrowsException<InvalidOperationException>(() => writer.Complete());
    }

    private string CreateRepository(bool corrupt = false)
    {
        string root = Path.Combine(_root, "source");
        foreach (string name in new[] { "data", "patches", "chunksinfo" }) Directory.CreateDirectory(Path.Combine(root, name));
        byte[] a = [1, 2, 3], b = [4, 5];
        using (var archive = ZipFile.Open(Path.Combine(root, "data", "test.zip"), ZipArchiveMode.Create))
        {
            foreach (byte[] data in new[] { a, b, Array.Empty<byte>() })
            {
                using var output = archive.CreateEntry(Hash(data), CompressionLevel.Optimal).Open();
                output.Write(corrupt && data == a ? new byte[] { 9, 9, 9 } : data);
            }
        }
        byte[] expected = b.Concat(a).Concat(b).ToArray();
        var definition = new MultiChunkFileInfo { FileHash = Hash(expected), Length = expected.Length,
            Chunks = new() { new() { Hash = Hash(b), Length = b.Length }, new() { Hash = Hash(a), Length = a.Length }, new() { Hash = Hash(b), Length = b.Length } } };
        var patch = new PatchInfo("test") { PatchFiles = new() { new PatchFileInfo("folder/test.bin", expected.Length, Hash(expected), "test") } };
        File.WriteAllText(Path.Combine(root, "info.json"), JsonSerializer.Serialize(new RepoInfo { Version = "1.3.2.0", PatchVersions = new() { "test" } }));
        File.WriteAllText(Path.Combine(root, "patches", "test.json"), JsonSerializer.Serialize(patch));
        File.WriteAllText(Path.Combine(root, "chunksinfo", "test.json"), JsonSerializer.Serialize(new[] { definition }));
        return root;
    }

    [TestMethod]
    public void MigrationPreservesSourceBytesAndExtractsThroughPipeline()
    {
        string source = CreateRepository(), destination = Path.Combine(_root, "destination");
        var before = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
        PackRepositoryMigration.Migrate(source, destination);
        Assert.IsTrue(PackRepositoryMigration.IsPack(destination));
        foreach (var pair in before) CollectionAssert.AreEqual(pair.Value, File.ReadAllBytes(pair.Key));
        string output = Path.Combine(_root, "output");
        var pipeline = new DefaultPatchExtractPipelineBuilder(destination, output, batchCacheBytes: 16).Build();
        pipeline.Extract("test");
        CollectionAssert.AreEqual(new byte[] { 4, 5, 1, 2, 3, 4, 5 }, File.ReadAllBytes(Path.Combine(output, "folder", "test.bin")));
        Assert.ThrowsException<IOException>(() => PackRepositoryMigration.Migrate(source, destination));
        Assert.ThrowsException<NotSupportedException>(() => new DefaultPatchBackupPipelineBuilder(output, source).Build());
    }

    [TestMethod]
    public void DefaultBuilderAcceptsPackAndRejectsZipBeforeCreatingOutput()
    {
        string source = CreateRepository(), destination = Path.Combine(_root, "destination");
        // Backend gating should run before reading manifests or creating output,
        // independently of the separately tested migration publication workflow.
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, PackRepositoryMigration.MarkerName),
            "{\"Format\":\"LeagueBackupper.Pack\",\"Version\":1}");
        string output = Path.Combine(_root, "must-not-exist");
        Assert.ThrowsException<NotSupportedException>(() =>
            new DefaultPatchExtractPipelineBuilder(source, output).Build());
        Assert.ThrowsException<NotSupportedException>(() =>
            new DefaultPatchExtractPipelineBuilder(source, output, validateOnly: true).Build());
        Assert.IsFalse(Directory.Exists(output));
        new DefaultPatchExtractPipelineBuilder(destination, output, batchCacheBytes: 16).Build();
    }

    [TestMethod]
    public void MigrationHoldsReadOnlySourceLocksUntilPublication()
    {
        string source = CreateRepository(), destination = Path.Combine(_root, "destination");
        bool checkedLock = false;
        PackRepositoryMigration.Migrate(source, destination, _ =>
        {
            if (!checkedLock)
            {
                checkedLock = true;
                if (OperatingSystem.IsWindows())
                    Assert.ThrowsException<IOException>(() => File.Open(Path.Combine(source, "info.json"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
            }
        });
        Assert.IsTrue(checkedLock);
    }

    [TestMethod]
    public void MigrationRejectsNestedSameAndCorruptSourceWithoutPublishing()
    {
        string source = CreateRepository(true), destination = Path.Combine(_root, "destination");
        Assert.ThrowsException<IOException>(() => PackRepositoryMigration.Migrate(source, source));
        Assert.ThrowsException<IOException>(() => PackRepositoryMigration.Migrate(source, Path.Combine(source, "child")));
        Assert.ThrowsException<IOException>(() => PackRepositoryMigration.Migrate(source, _root));
        byte[] before = File.ReadAllBytes(Path.Combine(source, "data", "test.zip"));
        Assert.ThrowsException<IOException>(() => PackRepositoryMigration.Migrate(source, destination));
        Assert.IsFalse(Directory.Exists(destination));
        CollectionAssert.AreEqual(before, File.ReadAllBytes(Path.Combine(source, "data", "test.zip")));
        Assert.AreEqual(1, Directory.GetDirectories(_root, "destination.incomplete-*").Length);
    }

    [TestMethod]
    public void VerifyPackPathDefaultsToStructureOnlyAndCanVerifyPayload()
    {
        string good = CreatePack([1, 2, 3]);
        var report = PackIntegrityVerifier.VerifyPath(good);
        Assert.IsTrue(report.Success);
        Assert.AreEqual("1", report.Summary["packFiles"]);
        Assert.AreEqual("1", report.Summary["indexedChunks"]);
        Assert.AreEqual("structure-only", report.Summary["payloadVerification"]);

        byte[] bytes = File.ReadAllBytes(good);
        bytes[16] ^= 1;
        string bad = Path.Combine(_root, "payload-corrupt.lbp");
        File.WriteAllBytes(bad, bytes);

        var structureOnly = PackIntegrityVerifier.VerifyPath(bad);
        Assert.IsTrue(structureOnly.Success);
        Assert.AreEqual("structure-only", structureOnly.Summary["payloadVerification"]);

        var strict = PackIntegrityVerifier.VerifyPath(bad, verifyPayloads: true);
        Assert.IsFalse(strict.Success);
        Assert.AreEqual(1, strict.Issues.Count);
        Assert.AreEqual("full-md5", strict.Summary["payloadVerification"]);
    }

    [TestMethod]
    public void VerifyPackDirectoryChecksAllFilesAndReportsDuplicates()
    {
        string directory = Path.Combine(_root, "packs");
        Directory.CreateDirectory(directory);
        WritePackAt(Path.Combine(directory, "a.lbp"), [1, 2, 3]);
        WritePackAt(Path.Combine(directory, "b.lbp"), [4, 5]);

        var good = PackIntegrityVerifier.VerifyDirectory(directory);
        Assert.IsTrue(good.Success);
        Assert.AreEqual("2", good.Summary["packFiles"]);
        Assert.AreEqual("structure-only", good.Summary["payloadVerification"]);

        WritePackAt(Path.Combine(directory, "duplicate.lbp"), [1, 2, 3]);
        var duplicate = PackIntegrityVerifier.VerifyDirectory(directory);
        Assert.IsFalse(duplicate.Success);
        StringAssert.Contains(duplicate.Issues.Single().Message, "Duplicate chunk");
    }

    [TestMethod]
    public void RepositoryVerificationRunsPackCheckAndSupportsExtraChecks()
    {
        string repository = Path.Combine(_root, "pack-repository");
        Directory.CreateDirectory(Path.Combine(repository, "data"));
        File.WriteAllText(Path.Combine(repository, "info.json"),
            JsonSerializer.Serialize(new RepoInfo { Version = RepoInfo.CurrentFormatVersion, PatchVersions = new() }));
        File.WriteAllText(Path.Combine(repository, PackRepositoryMigration.MarkerName),
            JsonSerializer.Serialize(new { Format = "LeagueBackupper.Pack", Version = 1 }));
        WritePackAt(Path.Combine(repository, "data", "one.lbp"), [1, 2, 3]);

        var report = new RepositoryVerifier().Verify(repository);
        Assert.IsTrue(report.Success);
        Assert.AreEqual("1", report.Summary["pack.packFiles"]);

        var extended = new RepositoryVerifier(new IRepositoryVerificationCheck[]
        {
            new PackRepositoryVerificationCheck(),
            new FailingVerificationCheck()
        }).Verify(repository);
        Assert.IsFalse(extended.Success);
        Assert.AreEqual(1, extended.Issues.Count(issue => issue.Check == "fake"));
        Assert.IsFalse(new RepositoryVerifier().Verify(_root).Success);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void RepositoryCheckCanStopWithoutReportingSuccessOrDamage(bool deep)
    {
        using (PackRepository.BeginBackup(_root)) { }
        var path = WritePackAt(Path.Combine(_root, "data", "one.lbp"), [1, 2, 3]);
        var session = new TransferSession();
        session.ProgressChanged += p =>
        {
            if (p.Phase == TransferPhase.Verifying)
            {
                Assert.AreEqual(1, p.TotalFiles);
                Assert.IsTrue(session.TryStop());
            }
        };
        var verifier = new RepositoryVerifier([new PackRepositoryVerificationCheck(deep, session)]);
        Assert.ThrowsException<OperationCanceledException>(() => verifier.Verify(_root));
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.IsTrue(new RepositoryVerifier([new PackRepositoryVerificationCheck(deep)]).Verify(_root).Success);
    }

    private string WritePackAt(string path, params byte[][] payloads)
    {
        using var writer = new PackFileWriter(path);
        foreach (byte[] data in payloads)
        {
            using var input = new MemoryStream(data);
            writer.Add(Hash(data), data.Length, input);
        }
        writer.Complete();
        return path;
    }

    private sealed class FailingVerificationCheck : IRepositoryVerificationCheck
    {
        public string Name => "fake";

        public VerificationReport Verify(string repository, IProgress<string>? progress = null) =>
            new("repository", new[] { new VerificationIssue(Name, repository, "injected failure") },
                new Dictionary<string, string>(StringComparer.Ordinal));
    }
}