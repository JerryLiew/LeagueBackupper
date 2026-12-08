using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LeagueBackupper.Core;
using LeagueBackupper.Core.ClientData;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage;
using LeagueBackupper.Core.Structure;

namespace Test;

[TestClass]
public class BackupOptimizationTests
{
    private string _root = null!;
    private static string Hash(byte[] bytes) => Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
    [TestInitialize] public void Init() { _root = Path.Combine(Path.GetTempPath(), "lb-backup-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_root); }
    [TestCleanup] public void Cleanup() => Directory.Delete(_root, true);

    private DefaultPathDataStorager Storage(string version, bool reuse, out JsonPatchMultiChunkFileInfoManager manager, params PatchFileInfo[] files)
    {
        string data = Path.Combine(_root, "data"), definitions = Path.Combine(_root, "chunksinfo");
        Directory.CreateDirectory(data); manager = new JsonPatchMultiChunkFileInfoManager(definitions);
        var storage = new DefaultPathDataStorager(new ZipChunkDataStorager(data), new ZippedDataBlockChecker().WithZipFilesFolder(data), manager,
            reuse ? new JsonHistoricalFileLookup(definitions) : null);
        storage.Init(new PatchInfo(version) { PatchFiles = files.ToList() });
        return storage;
    }

    [TestMethod]
    public void HistoricalContentReuseKeepsFullNewManifestWithoutWritingDuplicateData()
    {
        byte[] bytes = [1, 2, 3, 4];
        var original = new PatchFileInfo("old.bin", bytes.Length, Hash(bytes), "one");
        var initial = Storage("one", false, out _, original);
        using (var input = new MemoryStream(bytes)) initial.WritePatchFile(original, input);
        initial.Complete();
        var renamed = original with { Filename = "renamed.bin", PatchVersion = "two" };
        using var session = new PerformanceStatistics("test", Path.Combine(_root, "stats.json"), new());
        var storage = Storage("two", true, out var manager, renamed);
        Assert.IsTrue(storage.TryReusePatchFile(renamed));
        Assert.IsTrue(storage.TryReusePatchFile(renamed));
        storage.Complete();
        Assert.AreEqual(2L, session.Count("history.reusedFiles"));
        Assert.AreEqual(8L, session.Count("history.reusedFileBytes"));
        var records = manager.Get("two");
        Assert.AreEqual(2, records.Count);
        Assert.AreEqual(Hash(bytes), records[0].Chunks.Single().Hash);
        Assert.AreNotSame(records[0].Chunks, records[1].Chunks);
        using var zip = ZipFile.OpenRead(Path.Combine(_root, "data", "two.zip"));
        Assert.AreEqual(0, zip.Entries.Count);
        session.Complete();
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MissingChunksOrMalformedOffsetsRejectReuseAndWriteRealContent(bool badOffset)
    {
        byte[] bytes = [1, 2, 3];
        var file = new PatchFileInfo("a.bin", 3, Hash(bytes), "two");
        string definitions = Path.Combine(_root, "chunksinfo"); Directory.CreateDirectory(definitions);
        var definition = new MultiChunkFileInfo { FileHash = file.Hash, Length = 3,
            Chunks = new() { new() { Hash = file.Hash, Offset = badOffset ? 2 : 0, Length = 3 } } };
        File.WriteAllText(Path.Combine(definitions, "one.json"), JsonSerializer.Serialize(new[] { definition }));
        if (badOffset)
        {
            string dataFolder = Path.Combine(_root, "data"); Directory.CreateDirectory(dataFolder);
            using var old = ZipFile.Open(Path.Combine(dataFolder, "old.zip"), ZipArchiveMode.Create);
            using var output = old.CreateEntry(file.Hash, CompressionLevel.NoCompression).Open();
            output.Write(bytes);
        }
        var storage = Storage("two", true, out _, file);
        Assert.IsFalse(storage.TryReusePatchFile(file));
        using (var input = new MemoryStream(bytes)) storage.WritePatchFile(file, input);
        storage.Complete();
        using var zip = ZipFile.OpenRead(Path.Combine(_root, "data", "two.zip"));
        Assert.AreEqual(badOffset ? 0 : 1, zip.Entries.Count);
        if (badOffset) return;
        using var data = zip.Entries[0].Open();
        Assert.AreEqual(file.Hash, Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant());
    }

    [TestMethod]
    public void FileHashingClosesFileAndTrackedWrapper()
    {
        string path = Path.Combine(_root, "a.bin"); File.WriteAllBytes(path, [1, 2, 3]);
        using var session = new PerformanceStatistics("test", Path.Combine(_root, "stats.json"), new());
        var provider = new GameFolderClientDataProvider(_root);
        CollectionAssert.AreEqual(MD5.HashData(new byte[] { 1, 2, 3 }), provider.GetClientFileHash("a.bin"));
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.AreEqual(1L, session.Report.Streams.Values.Single().Disposals);
        session.Complete();
    }

    [TestMethod]
    public void ReusedZipBufferWritesSmallLargeEmptyAndSmallAgainWithoutStaleBytes()
    {
        byte[] large = new byte[1024 * 1024 + 13]; new Random(29).NextBytes(large);
        byte[][] values = [[1, 2], large, [], [7]];
        using var session = new PerformanceStatistics("test", Path.Combine(_root, "stats.json"), new());
        var writer = new ZipChunkDataStorager(_root); writer.Init("test");
        foreach (byte[] bytes in values) { using var input = new MemoryStream(bytes); writer.Write(Hash(bytes), input); }
        writer.Flush();
        Assert.AreEqual(1L, session.Count("allocation.zipWriteBuffers"));
        using var zip = ZipFile.OpenRead(Path.Combine(_root, "test.zip"));
        foreach (byte[] bytes in values)
        {
            using var input = zip.GetEntry(Hash(bytes))!.Open(); using var output = new MemoryStream(); input.CopyTo(output);
            CollectionAssert.AreEqual(bytes, output.ToArray());
        }
        session.Complete();
    }
}