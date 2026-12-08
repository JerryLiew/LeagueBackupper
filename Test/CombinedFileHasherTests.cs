using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LeagueBackupper.Core;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage;
using LeagueBackupper.Core.Structure;

namespace Test;

[TestClass]
public class CombinedFileHasherTests
{
    private static string Hash(byte[] bytes) => Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
    private sealed class ShortReadStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 7));
    }

    [TestMethod]
    public void ComputesFullAndBlockHashesWithEmptyBlocksAndShortReads()
    {
        byte[] bytes = new byte[1024 * 1024 + 5]; new Random(71).NextBytes(bytes);
        using var input = new ShortReadStream(bytes);
        var result = CombinedFileHasher.Compute(input, bytes.Length,
            new (long, long, string)[] { (0, 3, "header"), (3, 0, "empty"), (3, bytes.Length - 3, "resource") });
        Assert.AreEqual(Hash(bytes), result.Hash);
        Assert.AreEqual(Hash(bytes[..3]), result.Chunks[0].Hash);
        Assert.AreEqual(Hash([]), result.Chunks[1].Hash);
        Assert.AreEqual(Hash(bytes[3..]), result.Chunks[2].Hash);
        CollectionAssert.AreEqual(new[] { "header", "empty", "resource" }, result.Kinds.ToArray());
    }

    [TestMethod]
    public void RejectsGapsOverlapsTruncationAndLengthGrowth()
    {
        Assert.ThrowsException<InvalidDataException>(() => CombinedFileHasher.Compute(new MemoryStream([1, 2]), 2, new (long, long, string)[] { (1, 1, "gap") }));
        Assert.ThrowsException<InvalidDataException>(() => CombinedFileHasher.Compute(new MemoryStream([1, 2]), 2, new (long, long, string)[] { (0, 2, "a"), (1, 1, "overlap") }));
        Assert.ThrowsException<EndOfStreamException>(() => CombinedFileHasher.Compute(new MemoryStream([1]), 2, new (long, long, string)[] { (0, 2, "a") }));
        Assert.ThrowsException<InvalidDataException>(() => CombinedFileHasher.Compute(new MemoryStream([1, 2]), 1, new (long, long, string)[] { (0, 1, "a") }));
        Assert.AreEqual(Hash([]), CombinedFileHasher.Compute(new MemoryStream(), 0, Array.Empty<(long, long, string)>()).Hash);
    }

    [TestMethod]
    public void PreparedWriterReadsOnlyNewBlocksAndPreservesDefinitionAndPayload()
    {
        string root = Path.Combine(Path.GetTempPath(), "lb-combined-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            byte[] bytes = [1, 2, 3, 4, 5, 6];
            using (var old = ZipFile.Open(Path.Combine(root, "old.zip"), ZipArchiveMode.Create))
            { using var entry = old.CreateEntry(Hash(bytes[..3]), CompressionLevel.NoCompression).Open(); entry.Write(bytes[..3]); }
            using var stats = new PerformanceStatistics("test", Path.Combine(root, "stats.json"), new());
            var prepared = CombinedFileHasher.Compute(new MemoryStream(bytes), bytes.Length,
                new (long, long, string)[] { (0, 3, "a"), (3, 3, "b") });
            var file = new PatchFileInfo("test.wad.client", bytes.Length, prepared.Hash, "new");
            var manager = new JsonPatchMultiChunkFileInfoManager(Path.Combine(root, "chunksinfo"));
            var storage = new DefaultPathDataStorager(new ZipChunkDataStorager(root), new ZippedDataBlockChecker().WithZipFile(Path.Combine(root, "old.zip")), manager);
            storage.Init(new PatchInfo("new"));
            using (var input = new MemoryStream(bytes)) storage.WritePreparedPatchFile(file, input, prepared);
            storage.Complete();
            Assert.AreEqual(3L, stats.Report.Streams.Values.Single(s => s.Category == "source.processing").ReadBytes);
            Assert.AreEqual(JsonSerializer.Serialize(prepared.Chunks), JsonSerializer.Serialize(manager.Get("new").Single().Chunks));
            using var zip = ZipFile.OpenRead(Path.Combine(root, "new.zip"));
            Assert.AreEqual(1, zip.Entries.Count);
            using var actual = zip.Entries.Single().Open(); using var output = new MemoryStream(); actual.CopyTo(output);
            CollectionAssert.AreEqual(bytes[3..], output.ToArray());
            stats.Complete();
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void PreparedWriterDetectsChangedNewBlockRatherThanWritingUnderOldHash()
    {
        string root = Path.Combine(Path.GetTempPath(), "lb-combined-bad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var prepared = CombinedFileHasher.Compute(new MemoryStream([1, 2, 3]), 3, new (long, long, string)[] { (0, 3, "a") });
            var writer = new ZipChunkDataStorager(root);
            var storage = new DefaultPathDataStorager(writer, new ZippedDataBlockChecker(), new JsonPatchMultiChunkFileInfoManager(Path.Combine(root, "chunks")));
            storage.Init(new PatchInfo("new"));
            try
            {
                Assert.ThrowsException<IOException>(() => storage.WritePreparedPatchFile(new PatchFileInfo("a.wad.client", 3, prepared.Hash, "new"), new MemoryStream([3, 2, 1]), prepared));
            }
            finally { writer.Dispose(); }
            Assert.IsFalse(File.Exists(Path.Combine(root, "chunks", "new.json")));
        }
        finally { Directory.Delete(root, true); }
    }
}