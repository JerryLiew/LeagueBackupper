using System.IO.Compression;
using System.Security.Cryptography;
using LeagueBackupper.Core.ClientData;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.Diagnostics;

namespace Test;

[TestClass]
public class BackupOptimizationTests
{
    private string _root = null!;
    private static string Hash(byte[] bytes) => Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
    [TestInitialize] public void Init() { _root = Path.Combine(Path.GetTempPath(), "lb-backup-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_root); }
    [TestCleanup] public void Cleanup() => Directory.Delete(_root, true);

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