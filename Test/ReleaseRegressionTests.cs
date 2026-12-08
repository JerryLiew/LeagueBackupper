using System.IO.Compression;
using System.Security.Cryptography;
using LeagueBackupper.Core;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.PatchOutput;
using LeagueBackupper.Core.Structure;

namespace Test;

[TestClass]
public class ReleaseRegressionTests
{
    private string _root = null!;
    [TestInitialize] public void Init() { _root = Path.Combine(Path.GetTempPath(), "lb-release-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_root); }
    [TestCleanup] public void Cleanup() => Directory.Delete(_root, true);

    [TestMethod]
    public void ExtractOverwriteTruncatesOldTailAndSupportsEmptyFile()
    {
        var output = new GameClientRebuilder(_root);
        string path = Path.Combine(_root, "file.bin");
        File.WriteAllBytes(path, new byte[100]);
        output.ProcessPatchFileStream(new PatchFileInfo("file.bin", 3, "", "test"), new MemoryStream([1, 2, 3]));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        output.ProcessPatchFileStream(new PatchFileInfo("file.bin", 0, "", "test"), new MemoryStream());
        Assert.AreEqual(0L, new FileInfo(path).Length);
    }

    [TestMethod]
    public void ExtractRejectsParentAndAbsoluteOutsidePaths()
    {
        var output = new GameClientRebuilder(_root);
        foreach (string name in new[] { "../escape.bin", Path.Combine(Path.GetDirectoryName(_root)!, "escape.bin") })
            Assert.ThrowsException<InvalidDataException>(() => output.ProcessPatchFileStream(new PatchFileInfo(name, 1, "", "test"), new MemoryStream([1])));
    }

    [TestMethod]
    public void OneHundredArchivesReadOnlyAndCrossArchiveBatchReconstructionWork()
    {
        string data = Path.Combine(_root, "data"); Directory.CreateDirectory(data);
        var chunks = new List<ChunkInfo>(); var expected = new List<byte>();
        for (int i = 0; i < 100; i++)
        {
            byte[] bytes = BitConverter.GetBytes(i);
            string hash = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
            string path = Path.Combine(data, i.ToString("D3") + ".zip");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            { using var entry = archive.CreateEntry(hash, CompressionLevel.NoCompression).Open(); entry.Write(bytes); }
            chunks.Insert(0, new ChunkInfo { Hash = hash, Length = bytes.Length });
            expected.InsertRange(0, bytes);
        }
        using var provider = new ZipFilesChunkDataProvider().WithFolder(data);
        // Read-share locks would reject the earlier read/write File.Open overload.
        var locks = Directory.GetFiles(data).Select(p => new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read)).ToList();
        try
        {
            provider.Init("test");
            using var batch = new BatchChunkDataProvider(provider, 32, provider.GetReadOrder);
            batch.Configure(chunks);
            using var input = new SequentialChunkStream(chunks, batch.OpenRead, expected.Count);
            using var result = new MemoryStream(); input.CopyTo(result);
            CollectionAssert.AreEqual(expected.ToArray(), result.ToArray());
        }
        finally { foreach (var file in locks) file.Dispose(); }
    }
}