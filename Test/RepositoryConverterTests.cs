using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LeagueBackupper.Core;
using LeagueBackupper.Core.Extract;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.Pack;
using LeagueBackupper.Core.Pipeline;
using LeagueBackupper.Core.Structure;

namespace Test;

[TestClass]
public class RepositoryConverterTests
{
    private string _root = null!;
    private string Source => Path.Combine(_root, "source");
    private string Destination => Path.Combine(_root, "destination");
    private static string Hash(byte[] value) => Convert.ToHexString(MD5.HashData(value)).ToLowerInvariant();

    [TestInitialize]
    public void Init()
    {
        _root = Path.Combine(Path.GetTempPath(), "lb-convert-" + Guid.NewGuid().ToString("N"));
        foreach (string directory in new[] { "data", "patches", "chunksinfo" }) Directory.CreateDirectory(Path.Combine(Source, directory));
        byte[][] chunks = [[1, 2, 3], [], [4, 5]];
        using (var archive = ZipFile.Open(Path.Combine(Source, "data", "historical.zip"), ZipArchiveMode.Create))
            foreach (byte[] value in chunks)
            { using var entry = archive.CreateEntry(Hash(value), CompressionLevel.Optimal).Open(); entry.Write(value); }
        foreach (string version in new[] { "20", "10" })
        {
            int[] order = version == "20" ? [0, 1, 0] : [2, 0, 2];
            byte[] expected = order.SelectMany(i => chunks[i]).ToArray();
            var patch = new PatchInfo(version) { PatchFiles = new() { new PatchFileInfo("client.bin", expected.Length, Hash(expected), version) } };
            var definition = new MultiChunkFileInfo { FileHash = Hash(expected), Length = expected.Length,
                Chunks = order.Select(i => new ChunkInfo { Hash = Hash(chunks[i]), Length = chunks[i].Length }).ToList() };
            File.WriteAllText(Path.Combine(Source, "patches", version + ".json"), JsonSerializer.Serialize(patch));
            File.WriteAllText(Path.Combine(Source, "chunksinfo", version + ".json"), JsonSerializer.Serialize(new[] { definition }));
        }
        File.WriteAllText(Path.Combine(Source, "info.json"), JsonSerializer.Serialize(new RepoInfo
            { Version = "1.0.0.0", PatchVersions = new() { "20", "10" } }));
    }

    [TestCleanup] public void Cleanup() => Directory.Delete(_root, true);

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ConversionPreservesSourceAndManifestsRebuildsDependenciesAndSupportsAppend(bool optimize)
    {
        var before = Directory.GetFiles(Source, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
        bool checkedLock = false;
        RepositoryConverter.Convert(Source, Destination, optimize, cacheGiB: 1, statistics: false, progress: _ =>
        {
            if (checkedLock || !OperatingSystem.IsWindows()) return;
            checkedLock = true;
            Assert.ThrowsException<IOException>(() => File.Open(Path.Combine(Source, "info.json"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite));
        });
        foreach (var pair in before) CollectionAssert.AreEqual(pair.Value, File.ReadAllBytes(pair.Key));
        Shared.LoadRepoInfo(Destination);
        CollectionAssert.AreEqual(new[] { "20", "10" }, Shared.RepoInfo.PatchVersions!.ToArray());
        Assert.AreEqual(0, Shared.RepoInfo.PatchDependencies!["20"].Count);
        Assert.IsNotNull(Shared.RepoInfo.StorageStatistics);
        Assert.AreEqual(13L, Shared.RepoInfo.StorageStatistics!.OriginalBytes);
        Assert.AreEqual(3L, Shared.RepoInfo.StorageStatistics.Versions["20"].NewPayloadBytes);
        Assert.AreEqual(2L, Shared.RepoInfo.StorageStatistics.Versions["10"].NewPayloadBytes);
        CollectionAssert.AreEqual(new[] { "20" }, Shared.RepoInfo.PatchDependencies["10"].ToArray());
        foreach (string directory in new[] { "patches", "chunksinfo" })
            foreach (string path in Directory.GetFiles(Path.Combine(Source, directory)))
                CollectionAssert.AreEqual(File.ReadAllBytes(path), File.ReadAllBytes(Path.Combine(Destination, directory, Path.GetFileName(path))));
        Assert.AreEqual(0, Directory.GetFiles(Destination, "*.zip", SearchOption.AllDirectories).Length);
        Assert.AreEqual(optimize, Directory.Exists(Path.Combine(Destination + ".conversion", "analysis")));
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(Destination + ".conversion", "conversion.json")));
        Assert.AreEqual("success", report.RootElement.GetProperty("Status").GetString());
        Assert.AreEqual(2, report.RootElement.GetProperty("Validation").GetProperty("VersionCount").GetInt32());
        foreach (string version in new[] { "20", "10" })
        {
            var validation = new DefaultPatchExtractPipelineBuilder(Destination, "", validateOnly: true, batchCacheBytes: 0).Build();
            validation.Extract(version);
            Assert.IsTrue(((ExtractedDataValidator)validation.ExtractedPatchDataProcessor).Identical);
        }
        // Actual default backup after conversion, including reuse of an existing block.
        string client = Path.Combine(_root, "client"); Directory.CreateDirectory(client);
        File.Copy(typeof(RepoInfo).Assembly.Location, Path.Combine(client, "League of Legends.exe"));
        File.WriteAllBytes(Path.Combine(client, "reuse.bin"), [1, 2, 3]);
        new DefaultPatchBackupPipelineBuilder(client, Destination).Build().Backup();
        Shared.LoadRepoInfo(Destination);
        Assert.AreEqual(3, Shared.RepoInfo.PatchVersions!.Count);
        CollectionAssert.AreEqual(new[] { "20" }, Shared.RepoInfo.PatchDependencies![Shared.RepoInfo.PatchVersions[^1]].ToArray());
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FullFileHashMismatchNeverPublishesEvenWhenAllChunkHashesAreValid(bool optimize)
    {
        string patchPath = Path.Combine(Source, "patches", "10.json");
        var patch = JsonSerializer.Deserialize<PatchInfo>(File.ReadAllText(patchPath))!;
        string old = patch.PatchFiles[0].Hash;
        string wrong = Hash([9]);
        File.WriteAllText(patchPath, File.ReadAllText(patchPath).Replace(old, wrong));
        string chunkPath = Path.Combine(Source, "chunksinfo", "10.json");
        File.WriteAllText(chunkPath, File.ReadAllText(chunkPath).Replace(old, wrong));
        Assert.ThrowsException<IOException>(() => RepositoryConverter.Convert(Source, Destination, optimize, cacheGiB: 1, statistics: false));
        Assert.IsFalse(Directory.Exists(Destination));
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(Destination + ".conversion", "conversion.json")));
        Assert.AreEqual("failed", report.RootElement.GetProperty("Status").GetString());
        Assert.AreEqual(1, Directory.GetDirectories(_root, "destination.incomplete-*").Length);
    }

    [TestMethod]
    public void RejectsUnsafePathsExistingOutputsMissingOrderAndUnsupportedFormats()
    {
        Assert.ThrowsException<IOException>(() => RepositoryConverter.Convert(Source, Source));
        Assert.ThrowsException<IOException>(() => RepositoryConverter.Convert(Source, Path.Combine(Source, "nested")));
        Assert.ThrowsException<IOException>(() => RepositoryConverter.Convert(Source, Destination, workspace: Path.Combine(Source, "work")));
        Directory.CreateDirectory(Destination);
        Assert.ThrowsException<IOException>(() => RepositoryConverter.Convert(Source, Destination));
        string other = Path.Combine(_root, "other");
        File.WriteAllText(Path.Combine(Source, "info.json"), "{\"Version\":\"1.0.0.0\"}");
        Assert.ThrowsException<InvalidDataException>(() => RepositoryConverter.Convert(Source, other));
        File.WriteAllText(Path.Combine(Source, "info.json"), "{\"Version\":\"2.0.0.0\",\"PatchVersions\":[\"20\",\"10\"]}");
        Assert.ThrowsException<NotSupportedException>(() => RepositoryConverter.Convert(Source, other));
        Assert.IsFalse(Directory.Exists(other));
    }

    [TestMethod]
    public void MissingAndDuplicateChunksAreRejectedBeforeCreatingWorkspace()
    {
        File.Copy(Path.Combine(Source, "data", "historical.zip"), Path.Combine(Source, "data", "duplicate.zip"));
        Assert.ThrowsException<InvalidDataException>(() => RepositoryConverter.Convert(Source, Destination));
        Assert.IsFalse(Directory.Exists(Destination + ".conversion"));
        File.Move(Path.Combine(Source, "data", "duplicate.zip"), Path.Combine(_root, "saved.zip"));
        string path = Path.Combine(Source, "chunksinfo", "10.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace(Hash([4, 5]), Hash([9])));
        Assert.ThrowsException<InvalidDataException>(() => RepositoryConverter.Convert(Source, Destination));
        Assert.IsFalse(Directory.Exists(Destination + ".conversion"));
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CorruptSourcePayloadNeverPublishesOrChangesSource(bool optimize)
    {
        string path = Path.Combine(Source, "data", "historical.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            archive.GetEntry(Hash([1, 2, 3]))!.Delete();
            using var output = archive.CreateEntry(Hash([1, 2, 3])).Open();
            output.Write(new byte[] { 9, 9, 9 });
        }
        byte[] before = File.ReadAllBytes(path);
        Assert.ThrowsException<IOException>(() => RepositoryConverter.Convert(Source, Destination, optimize, cacheGiB: 1, statistics: false));
        Assert.IsFalse(Directory.Exists(Destination));
        CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
    }

    [TestMethod]
    public void NewSourceFilesDuringConversionPreventPublication()
    {
        bool changed = false;
        Assert.ThrowsException<IOException>(() => RepositoryConverter.Convert(Source, Destination, cacheGiB: 1, statistics: false,
            progress: message =>
            {
                if (changed || !message.StartsWith("Converting ", StringComparison.Ordinal)) return;
                changed = true;
                File.WriteAllText(Path.Combine(Source, "unexpected.txt"), "external writer");
            }));
        Assert.IsTrue(changed);
        Assert.IsFalse(Directory.Exists(Destination));
    }

    [TestMethod]
    public void OrphanChunksAndExistingWorkspaceAreNotSilentlyCleanedOrOverwritten()
    {
        string workspace = Path.Combine(_root, "existing-work");
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(workspace, "keep.txt"), "keep");
        Assert.ThrowsException<IOException>(() => RepositoryConverter.Convert(Source, Destination, workspace: workspace));
        Assert.AreEqual("keep", File.ReadAllText(Path.Combine(workspace, "keep.txt")));
        using (var archive = ZipFile.Open(Path.Combine(Source, "data", "historical.zip"), ZipArchiveMode.Update))
        { using var entry = archive.CreateEntry(Hash([9])).Open(); entry.WriteByte(9); }
        Assert.ThrowsException<InvalidDataException>(() => RepositoryConverter.Convert(Source, Destination));
        Assert.IsFalse(Directory.Exists(Destination + ".conversion"));
    }

    [TestMethod]
    public void DefaultStatisticsProducePerVersionReportsWithoutLeavingActiveSession()
    {
        RepositoryConverter.Convert(Source, Destination, cacheGiB: 1);
        string validation = Path.Combine(Destination + ".conversion", "validation");
        Assert.AreEqual(2, Directory.GetFiles(validation, "*.stats.json").Length);
        Assert.IsNull(LeagueBackupper.Core.Diagnostics.PerformanceStatistics.Current);
        foreach (string path in Directory.GetFiles(validation, "*.stats.json"))
        {
            using var report = JsonDocument.Parse(File.ReadAllText(path));
            Assert.AreEqual("success", report.RootElement.GetProperty("Status").GetString());
        }
    }
}