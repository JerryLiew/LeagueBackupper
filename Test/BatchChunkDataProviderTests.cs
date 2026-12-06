using LeagueBackupper.Core;
using LeagueBackupper.Core.DataBlock;
using LeagueBackupper.Core.MultiChunkFile;
using LeagueBackupper.Core.MultiChunkFileDataStorage.DataBlock;

namespace Test;

[TestClass]
public class BatchChunkDataProviderTests
{
    private sealed class Source : ChunkDataProvider
    {
        public Dictionary<string, byte[]> Data { get; } = new();
        public List<string> Opened { get; } = new();
        public bool Disposed;
        public override Stream OpenRead(string hash) { Opened.Add(hash); return new MemoryStream(Data[hash]); }
        public override bool TryGetDataBlockInfo(string hash, out DataBlockInfo? info)
        {
            info = Data.TryGetValue(hash, out var data) ? new DataBlockInfo(hash, data.Length) : null;
            return info != null;
        }
        public override List<DataBlockInfo> GetAllDataBlockInfo() => Data.Select(pair => new DataBlockInfo(pair.Key, pair.Value.Length)).ToList();
        public override void Dispose() => Disposed = true;
    }

    private static ChunkInfo Chunk(string hash, long length) => new() { Hash = hash, Length = length };

    [TestMethod]
    public void PrefetchesInSourceOrderAndDeduplicatesWithoutChangingOutput()
    {
        var source = new Source();
        source.Data.Add("a", [1, 2]); source.Data.Add("b", [3, 4, 5]); source.Data.Add("c", [6]);
        var chunks = new[] { Chunk("b", 3), Chunk("empty", 0), Chunk("a", 2), Chunk("b", 3), Chunk("c", 1) };
        using var batch = new BatchChunkDataProvider(source, 6, hash => (hash == "c" ? "z" : "a", hash[0]));
        batch.Configure(chunks);
        Assert.AreEqual(0, source.Opened.Count);
        using var stream = new SequentialChunkStream(chunks, batch.OpenRead, 9);
        using var output = new MemoryStream();
        stream.CopyTo(output);
        CollectionAssert.AreEqual(new byte[] { 3, 4, 5, 1, 2, 3, 4, 5, 6 }, output.ToArray());
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, source.Opened.ToArray());
    }

    [TestMethod]
    public void SplitsBatchesStreamsOversizedChunksAndHandlesLeadingAndTrailingEmptyChunks()
    {
        var source = new Source();
        source.Data.Add("a", [1, 2]); source.Data.Add("b", [3, 4]); source.Data.Add("big", [5, 6, 7, 8]);
        var chunks = new[] { Chunk("e", 0), Chunk("a", 2), Chunk("b", 2), Chunk("big", 4), Chunk("a", 2), Chunk("e", 0) };
        using var batch = new BatchChunkDataProvider(source, 3, hash => ("zip", hash[0]));
        batch.Configure(chunks);
        using var stream = new SequentialChunkStream(chunks, batch.OpenRead, 10);
        using var output = new MemoryStream();
        stream.CopyTo(output);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 1, 2 }, output.ToArray());
        CollectionAssert.AreEqual(new[] { "a", "b", "big", "a" }, source.Opened.ToArray());
        batch.Dispose();
        Assert.IsTrue(source.Disposed);
    }

    [TestMethod]
    public void SlabBoundariesAndReuseAcrossMultipleFilesPreserveBytes()
    {
        var source = new Source();
        byte[] data = new byte[5 * 1024 * 1024 + 3];
        new Random(19).NextBytes(data);
        source.Data.Add("large", data); source.Data.Add("small", [7, 8]);
        var first = new[] { Chunk("small", 2), Chunk("large", data.Length) };
        var second = new[] { Chunk("large", data.Length), Chunk("small", 2) };
        using var batch = new BatchChunkDataProvider(source, 6L * 1024 * 1024 + 5, hash => ("zip", hash == "large" ? 0 : 1));
        batch.Configure(first.Concat(second).ToList());
        foreach (var chunks in new[] { first, second })
        {
            using var stream = new SequentialChunkStream(chunks, batch.OpenRead, data.Length + 2);
            using var output = new MemoryStream();
            stream.CopyTo(output);
            byte[] expected = chunks.SelectMany(c => source.Data[c.Hash]).ToArray();
            CollectionAssert.AreEqual(expected, output.ToArray());
        }
        Assert.AreEqual(2, source.Opened.Count);
    }

    [TestMethod]
    public void RejectsTruncatedAndLongerThanManifestChunks()
    {
        foreach (long length in new long[] { 1, 3 })
        {
            var source = new Source(); source.Data.Add("a", [1, 2]);
            using var batch = new BatchChunkDataProvider(source, 4, _ => ("zip", 0));
            batch.Configure(new[] { Chunk("a", length) });
            if (length == 1) Assert.ThrowsException<InvalidDataException>(() => batch.OpenRead("a"));
            else Assert.ThrowsException<EndOfStreamException>(() => batch.OpenRead("a"));
        }
    }

    [TestMethod]
    public void RejectsOutOfOrderConsumerAndInvalidBudget()
    {
        var source = new Source(); source.Data.Add("a", [1]);
        Assert.ThrowsException<ArgumentOutOfRangeException>(() => new BatchChunkDataProvider(source, 0, _ => ("zip", 0)));
        using var batch = new BatchChunkDataProvider(source, 4, _ => ("zip", 0));
        batch.Configure(new[] { Chunk("a", 1) });
        Assert.ThrowsException<InvalidOperationException>(() => batch.OpenRead("b"));
    }
}