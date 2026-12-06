using System.IO.Compression;
using System.Text.Json;
using LeagueBackupper.Core;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.Diagnostics;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage;
using LeagueBackupper.Core.Structure;

namespace Test;

[TestClass]
public class PerformanceStatisticsTests
{
    private string _root = null!;

    [TestInitialize]
    public void Init()
    {
        _root = Path.Combine(Path.GetTempPath(), "LeagueBackupper-statistics-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, true);

    [TestMethod]
    public void StreamPreservesBytesPositionsAndOwnershipAndCountsBothReadOverloads()
    {
        string report = Path.Combine(_root, "report.json");
        using var memory = new MemoryStream();
        using (var session = new PerformanceStatistics("test", report, new()))
        {
            using (var stream = session.Track(memory, "test", Path.Combine(_root, "memory"), true))
            {
                stream.Write(new byte[] { 1, 2, 3, 4 }, 0, 4);
                stream.Write(new ReadOnlySpan<byte>(new byte[] { 5, 6 }));
                stream.Seek(0, SeekOrigin.Begin);
                byte[] data = new byte[2];
                Assert.AreEqual(2, stream.Read(data, 0, 2));
                CollectionAssert.AreEqual(new byte[] { 1, 2 }, data);
                stream.Position = 4;
                Assert.AreEqual(2, stream.Read(data.AsSpan()));
                CollectionAssert.AreEqual(new byte[] { 5, 6 }, data);
                Assert.AreEqual(0, stream.Read(data.AsSpan()));
            }
            Assert.IsTrue(memory.CanRead);
            var io = session.Report.Streams.Values.Single();
            Assert.AreEqual(4L, io.ReadBytes);
            Assert.AreEqual(6L, io.WriteBytes);
            Assert.AreEqual(3L, io.ReadCalls);
            Assert.AreEqual(1L, io.NonContiguousReads);
            Assert.AreEqual(2L, io.ReadGapBytes);
            Assert.AreEqual(1L, io.Disposals);
            session.Complete();
        }
        using var json = JsonDocument.Parse(File.ReadAllText(report));
        Assert.AreEqual("success", json.RootElement.GetProperty("Status").GetString());
        Assert.IsTrue(json.RootElement.GetProperty("Samples").GetArrayLength() >= 2);
        Assert.IsNull(PerformanceStatistics.Current);
    }

    [TestMethod]
    public void SizeBucketsCoverBoundariesAndChunkOrigins()
    {
        using var session = new PerformanceStatistics("test", Path.Combine(_root, "sizes.json"), new());
        foreach (long size in new long[] { 0, 1, 256, 257, 1024, 1025, 4194304, 4194305 })
            session.Chunk("wad.resource", size, size <= 1024);
        var sizes = session.Report.Distributions["chunks.all"];
        Assert.AreEqual(8L, sizes.Count);
        Assert.AreEqual(2L, sizes.Buckets["1..256"].Count);
        Assert.AreEqual(2L, sizes.Buckets["257..1024"].Count);
        Assert.AreEqual(1L, sizes.Buckets[">4194304"].Count);
        Assert.AreEqual(5L, session.Count("chunks.new"));
        Assert.AreEqual(3L, session.Count("chunks.reused"));
        session.Complete();
    }

    [TestMethod]
    public void InstrumentedBackupKeepsZipContentsAndDeduplicationUnchanged()
    {
        string plain = Path.Combine(_root, "plain");
        string measured = Path.Combine(_root, "measured");
        BackupFiles(plain);
        using (var session = new PerformanceStatistics("backup", Path.Combine(_root, "backup.json"), new()))
        {
            BackupFiles(measured);
            Assert.AreEqual(3L, session.Count("chunks.references"));
            Assert.AreEqual(2L, session.Count("chunks.new"));
            Assert.AreEqual(1L, session.Count("chunks.reused"));
            Assert.AreEqual(2L * 1024 * 1024, session.Count("allocation.zipWriteBufferBytes"));
            Assert.IsTrue(session.Report.Streams.Values.Any(io => io.Category == "zip.write" && io.WriteBytes > 0));
            session.Complete();
        }
        using var first = ZipFile.OpenRead(Path.Combine(plain, "data", "test.zip"));
        using var second = ZipFile.OpenRead(Path.Combine(measured, "data", "test.zip"));
        Assert.AreEqual(2, first.Entries.Count);
        CollectionAssert.AreEquivalent(first.Entries.Select(e => e.Name).ToArray(), second.Entries.Select(e => e.Name).ToArray());
        foreach (var entry in first.Entries)
        {
            using var left = entry.Open();
            using var right = second.GetEntry(entry.Name)!.Open();
            using var l = new MemoryStream();
            using var r = new MemoryStream();
            left.CopyTo(l); right.CopyTo(r);
            CollectionAssert.AreEqual(l.ToArray(), r.ToArray());
        }
        Assert.AreEqual(File.ReadAllText(Path.Combine(plain, "chunks", "test.json")),
            File.ReadAllText(Path.Combine(measured, "chunks", "test.json")));
    }

    private static void BackupFiles(string root)
    {
        string data = Path.Combine(root, "data");
        Directory.CreateDirectory(data);
        var storage = new DefaultPathDataStorager(new ZipChunkDataStorager(data),
            new ZippedDataBlockChecker().WithZipFilesFolder(data),
            new JsonPatchMultiChunkFileInfoManager(Path.Combine(root, "chunks")));
        storage.Init(new PatchInfo("test"));
        foreach (var (name, bytes) in new[]
                 {
                     ("one.bin", new byte[] { 1, 2, 3 }),
                     ("two.bin", new byte[] { 1, 2, 3 }),
                     ("empty.bin", Array.Empty<byte>())
                 })
        {
            string hash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(bytes)).ToLowerInvariant();
            using var stream = new MemoryStream(bytes);
            storage.WritePatchFile(new PatchFileInfo(name, bytes.Length, hash, "test"), stream);
        }
        storage.Complete();
    }

    [TestMethod]
    public void ZipReadStatisticsPreserveInterleavedEntryReads()
    {
        string path = Path.Combine(_root, "chunks.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (string name in new[] { "a", "b" })
            {
                using var entry = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(new byte[] { 1, 2, 3, 4 });
            }
        }
        using var session = new PerformanceStatistics("extract", Path.Combine(_root, "read.json"), new());
        using (var provider = new ZipChunkDataProvider(path))
        {
            using var a = provider.OpenRead("a");
            using var b = provider.OpenRead("b");
            byte[] buffer = new byte[2];
            Assert.AreEqual(2, a.Read(buffer, 0, 2));
            Assert.AreEqual(2, b.Read(buffer, 0, 2));
            Assert.AreEqual(2, a.Read(buffer, 0, 2));
            CollectionAssert.AreEqual(new byte[] { 3, 4 }, buffer);
        }
        Assert.AreEqual(2L, session.Count("zip.entriesOpened"));
        var io = session.Report.Streams.Values.Single();
        Assert.IsTrue(io.ReadBytes > 0);
        Assert.IsTrue(io.PositionChanges > 0);
        session.Complete();
    }

    [DataTestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public void LazyZipReconstructionMatchesEagerOutputWithOneActiveEntry(bool useCache, bool compressed)
    {
        string data = Path.Combine(_root, "zipdata");
        Directory.CreateDirectory(data);
        using (var archive = ZipFile.Open(Path.Combine(data, "test.zip"), ZipArchiveMode.Create))
        {
            for (int i = 0; i < 20; i++)
            {
                using var entry = archive.CreateEntry(i.ToString(), compressed ? CompressionLevel.Optimal : CompressionLevel.NoCompression).Open();
                entry.Write(Enumerable.Repeat((byte)i, i + 1).ToArray());
            }
        }
        var chunks = Enumerable.Range(0, 20).Reverse()
            .Select(i => new ChunkInfo { Hash = i.ToString(), Length = i + 1 }).ToList();
        byte[] expected;
        using (var provider = new ZipChunkDataProvider(Path.Combine(data, "test.zip")))
        using (var output = new MemoryStream())
        {
            if (compressed)
            {
                // The legacy aggregator requires seekable entry streams; use the
                // framework's decompression path as the oracle for compressed ZIPs.
                foreach (var chunk in chunks)
                {
                    using var entry = provider.OpenRead(chunk.Hash);
                    entry.CopyTo(output);
                }
            }
            else
            {
                using var eager = new AggregatedStream(chunks.Select(c => provider.OpenRead(c.Hash)).ToList());
                eager.CopyTo(output);
            }
            expected = output.ToArray();
        }
        using var session = new PerformanceStatistics("extract", Path.Combine(_root, "lazy.json"), new());
        var lazyProvider = new ZipFilesChunkDataProvider(useCache).WithFolder(data);
        lazyProvider.Init("test");
        try
        {
            using var lazy = new SequentialChunkStream(chunks, lazyProvider.OpenRead, chunks.Sum(c => c.Length));
            using var output = new MemoryStream();
            lazy.CopyTo(output);
            CollectionAssert.AreEqual(expected, output.ToArray());
            Assert.AreEqual(1L, session.Count("zip.peakActiveEntryStreams"));
            Assert.AreEqual(0L, session.Count("zip.activeEntryStreams"));
        }
        finally
        {
            // The existing provider cache has no working Dispose. Release only in the
            // test so its temporary ZIP can be removed, without changing this benchmark.
            var field = typeof(ZipFilesChunkDataProvider).GetField("_providerCache",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            foreach (var provider in ((Dictionary<string, ZipChunkDataProvider>)field.GetValue(lazyProvider)!).Values)
                provider.Dispose();
        }
        session.Complete();
    }

    [TestMethod]
    public void FailedOperationStillWritesReportAndRestoresAmbientSession()
    {
        string report = Path.Combine(_root, "failed.json");
        using (var session = new PerformanceStatistics("test", report, new()))
        {
            session.Fail(new IOException("simulated failure"));
        }
        using var json = JsonDocument.Parse(File.ReadAllText(report));
        Assert.AreEqual("failed", json.RootElement.GetProperty("Status").GetString());
        StringAssert.Contains(json.RootElement.GetProperty("Error").GetString(), "simulated failure");
        Assert.IsNull(PerformanceStatistics.Current);
    }
}