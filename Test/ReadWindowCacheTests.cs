using LeagueBackupper.Core;

namespace Test;

[TestClass]
public class ReadWindowCacheTests
{
    private sealed class ProbeStream : MemoryStream
    {
        public int Reads;
        public int MaxRead = int.MaxValue;
        public ProbeStream(byte[] data) : base(data) { }
        public override int Read(Span<byte> buffer)
        {
            Reads++;
            return base.Read(buffer[..Math.Min(buffer.Length, MaxRead)]);
        }
    }

    [TestMethod]
    public void SmallReadsAndSeeksReuseWindowWithoutTouchingBackingPosition()
    {
        using var inner = new ProbeStream(Enumerable.Range(0, 100).Select(i => (byte)i).ToArray());
        using var stream = new WindowedReadStream(inner, new ReadWindowCache(16, 32), true);
        Assert.AreEqual(0, inner.Reads);
        Assert.AreEqual(0, stream.Read(Span<byte>.Empty));
        Assert.AreEqual(0, stream.ReadByte());
        Assert.AreEqual(16L, inner.Position);
        stream.Position = 8;
        Assert.AreEqual(8, stream.ReadByte());
        stream.Seek(-5, SeekOrigin.Current);
        Assert.AreEqual(4, stream.ReadByte());
        Assert.AreEqual(1, inner.Reads);
        stream.Seek(-1, SeekOrigin.End);
        Assert.AreEqual(99, stream.ReadByte());
        Assert.AreEqual(-1, stream.ReadByte());
        stream.Position = 200;
        Assert.AreEqual(0, stream.Read(new byte[3]));
        Assert.ThrowsException<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
        stream.Dispose();
        Assert.IsTrue(inner.CanRead);
        Assert.ThrowsException<ObjectDisposedException>(() => stream.ReadByte());
    }

    [TestMethod]
    public void SharedBudgetEvictsOldWindowAndCanRevisitEachStream()
    {
        var cache = new ReadWindowCache(16, 16);
        using var first = new WindowedReadStream(new MemoryStream(new byte[] { 1, 2, 3 }), cache);
        using var second = new WindowedReadStream(new MemoryStream(new byte[] { 4, 5, 6 }), cache);
        Assert.AreEqual(1, first.ReadByte());
        Assert.AreEqual(4, second.ReadByte());
        Assert.AreEqual(2, first.ReadByte());
        Assert.AreEqual(5, second.ReadByte());
        Assert.AreEqual(16, cache.AllocatedBytes);
        first.Dispose();
        second.Dispose();
        Assert.AreEqual(0, cache.AllocatedBytes);
    }

    [TestMethod]
    public void RandomizedSeeksReadsAndLargeBypassesMatchOriginalBytes()
    {
        byte[] bytes = new byte[2049];
        new Random(31).NextBytes(bytes);
        using var original = new MemoryStream(bytes);
        using var stream = new WindowedReadStream(new ProbeStream(bytes) { MaxRead = 19 }, new ReadWindowCache(32, 64));
        var random = new Random(17);
        for (int i = 0; i < 2000; i++)
        {
            int position = random.Next(bytes.Length + 30);
            original.Position = position;
            stream.Position = position;
            int requested = random.Next(0, 100);
            byte[] expected = new byte[requested];
            int expectedRead = original.Read(expected);
            byte[] actual = new byte[requested];
            int total = 0, read;
            while (total < requested && (read = stream.Read(actual.AsSpan(total))) > 0) total += read;
            Assert.AreEqual(expectedRead, total);
            CollectionAssert.AreEqual(expected, actual);
            Assert.AreEqual(original.Position, stream.Position);
        }
    }
}