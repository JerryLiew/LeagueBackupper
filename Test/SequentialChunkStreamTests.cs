using LeagueBackupper.Core;
using LeagueBackupper.Core.MultiChunkFile;

namespace Test;

[TestClass]
public class SequentialChunkStreamTests
{
    private sealed class ProbeStream : MemoryStream
    {
        private readonly Action _closed;
        private bool _disposed;
        public ProbeStream(byte[] data, Action closed) : base(data) => _closed = closed;
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 2)]);
        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed) { _disposed = true; _closed(); }
            base.Dispose(disposing);
        }
    }

    [TestMethod]
    public void DefersOpeningHandlesShortReadsAndClosesEachChunkBeforeOpeningNext()
    {
        int active = 0, peak = 0, opens = 0;
        var chunks = new List<ChunkInfo>
        {
            new() { Hash = "empty", Length = 0 },
            new() { Hash = "a", Length = 3 },
            new() { Hash = "b", Length = 2 },
            new() { Hash = "a", Length = 3 },
            new() { Hash = "empty", Length = 0 }
        };
        using var stream = new SequentialChunkStream(chunks, hash =>
        {
            opens++; active++; peak = Math.Max(active, peak);
            return new ProbeStream(hash == "a" ? [1, 2, 3] : [4, 5], () => active--);
        }, 8);
        Assert.AreEqual(0, opens);
        Assert.AreEqual(0, stream.Read(Span<byte>.Empty));
        Assert.AreEqual(0, opens);
        byte[] result = new byte[10];
        Assert.AreEqual(8, stream.Read(result, 1, 9));
        CollectionAssert.AreEqual(new byte[] { 0, 1, 2, 3, 4, 5, 1, 2, 3, 0 }, result);
        Assert.AreEqual(8L, stream.Position);
        Assert.AreEqual(8L, stream.Length);
        Assert.AreEqual(0, stream.Read(result.AsSpan()));
        Assert.AreEqual(3, opens);
        Assert.AreEqual(1, peak);
        Assert.AreEqual(0, active);
        Assert.IsFalse(stream.CanSeek);
    }

    [TestMethod]
    public void PartialReadThenDisposeDoesNotOpenRemainingChunks()
    {
        int opens = 0, closes = 0;
        var stream = new SequentialChunkStream(new[]
        {
            new ChunkInfo { Hash = "a", Length = 3 }, new ChunkInfo { Hash = "b", Length = 3 }
        }, _ => { opens++; return new ProbeStream([1, 2, 3], () => closes++); }, 6);
        Assert.AreEqual(1, stream.Read(new byte[1]));
        stream.Dispose();
        stream.Dispose();
        Assert.AreEqual(1, opens);
        Assert.AreEqual(1, closes);
        Assert.ThrowsException<ObjectDisposedException>(() => stream.Read(new byte[1]));
    }

    [TestMethod]
    public void TruncatedChunkThrowsAndReleasesItsStream()
    {
        int closes = 0;
        using var stream = new SequentialChunkStream(new[] { new ChunkInfo { Hash = "a", Length = 3 } },
            _ => new ProbeStream([1], () => closes++), 3);
        Assert.ThrowsException<EndOfStreamException>(() => stream.Read(new byte[3]));
        Assert.AreEqual(1, closes);
    }

    [TestMethod]
    public void RejectsInvalidLengthsAndHandlesEmptyFile()
    {
        Assert.ThrowsException<InvalidDataException>(() => new SequentialChunkStream(
            new[] { new ChunkInfo { Hash = "a", Length = -1 } }, _ => Stream.Null, -1));
        Assert.ThrowsException<InvalidDataException>(() => new SequentialChunkStream(
            new[] { new ChunkInfo { Hash = "a", Length = 1 } }, _ => Stream.Null, 2));
        using var empty = new SequentialChunkStream(Array.Empty<ChunkInfo>(), _ => throw new Exception("Must not open"), 0);
        Assert.AreEqual(0, empty.Read(new byte[1]));
    }
}